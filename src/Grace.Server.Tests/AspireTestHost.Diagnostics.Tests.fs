namespace Grace.Server.TestDiagnostics

open Aspire.Hosting.ApplicationModel
open Aspire.Hosting.Testing
open Grace.Server.Tests
open Grace.Shared
open Microsoft.Extensions.Configuration
open NUnit.Framework
open System
open System.Collections.Generic
open System.Linq
open System.Threading.Tasks

/// What a hosted test run's silo should advertise, read from Grace.Server's launch settings the way Grace.Server reads
/// them.
module OrleansPortExpectations =

    /// Returns the (silo, gateway) ports Grace.Server listens on under these launch settings: the ones a hosted test run
    /// sets, or Orleans' default ports when neither is set.
    let expectedOrleansPorts (launchSettings: (string * string) seq) =
        let configuration =
            Microsoft
                .Extensions
                .Configuration
                .MemoryConfigurationBuilderExtensions
                .AddInMemoryCollection(
                    Microsoft.Extensions.Configuration.ConfigurationBuilder(),
                    launchSettings
                    |> Seq.map (fun (name, value) -> KeyValuePair<string, string>(Utilities.getConfigKey name, value))
                )
                .Build()

        Grace.Server.Program.tryGetOrleansPorts configuration
        |> Option.defaultValue (Orleans.Configuration.EndpointOptions.DEFAULT_SILO_PORT, Orleans.Configuration.EndpointOptions.DEFAULT_GATEWAY_PORT)

    /// Reads the Orleans port settings the AppHost gave a running application's Grace.Server, and nothing else from
    /// its launch settings, so a test never leases ports of its own to learn what the silo should use.
    let graceServerOrleansPortSettingsAsync (app: Aspire.Hosting.DistributedApplication) =
        task {
            let model = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<DistributedApplicationModel>(app.Services)

            let resource =
                model.Resources
                |> Seq.find (fun resource -> resource.Name = "grace-server")

            let logger =
                Microsoft
                    .Extensions
                    .DependencyInjection
                    .ServiceProviderServiceExtensions
                    .GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(app.Services)
                    .CreateLogger("OrleansPortExpectations")

            let! configuration =
                ExecutionConfigurationBuilder
                    .Create(resource)
                    .WithEnvironmentVariablesConfig()
                    .BuildAsync(
                        Aspire.Hosting.DistributedApplicationExecutionContext(Aspire.Hosting.DistributedApplicationOperation.Run),
                        logger,
                        Threading.CancellationToken.None
                    )

            if not (isNull configuration.Exception) then raise configuration.Exception

            return
                configuration.EnvironmentVariables
                |> Seq.filter (fun setting ->
                    setting.Key = Constants.EnvironmentVariables.OrleansSiloPort
                    || setting.Key = Constants.EnvironmentVariables.OrleansGatewayPort)
                |> Seq.map (fun setting -> setting.Key, string setting.Value)
                |> Seq.toList
        }

/// Covers aspire test host diagnostics scenarios.
[<TestFixture>]
type AspireTestHostDiagnosticsTests() =

    /// Recovers the server after offline preparation fails and retains the preparation error for reporting after readiness.
    [<Test>]
    member _.OfflinePreparationFailureStillStartsServer() =
        task {
            let calls = ResizeArray<string>()

            /// Injects a missing-document failure at the offline edit boundary.
            let prepare () =
                task {
                    calls.Add("prepare")
                    return invalidOp "missing document"
                }

            /// Records the required recovery attempt after the failed edit.
            let start () = task { calls.Add("start") }
            let! error = AspireTestHost.prepareStoppedServerAndRecoverAsync prepare start
            Assert.That(calls, Is.EqualTo(box [| "prepare"; "start" |]))
            Assert.That(error.Value.Message, Is.EqualTo("missing document"))
        }

    /// Reports both failures when offline preparation and the subsequent server start fail.
    [<Test>]
    member _.OfflinePreparationAndStartFailuresAreBothReported() =
        /// Injects the original offline failure.
        let prepare () = task { return invalidOp "offline failed" }
        /// Injects failure of the recovery attempt.
        let start () = task { return invalidOp "start failed" }

        task {
            let! error = Assert.ThrowsAsync<AggregateException>(Func<Task>(fun () -> AspireTestHost.prepareStoppedServerAndRecoverAsync prepare start :> Task))

            Assert.That(
                error.InnerExceptions
                |> Seq.map (fun failure -> failure.Message),
                Is.EqualTo(
                    box [| "offline failed"
                           "start failed" |]
                )
            )
        }

    /// Verifies isolated lifecycle cleanup attempts every step and preserves both failures.
    [<Test>]
    member _.IsolatedLifecycleCleanupAttemptsEveryStepAndPreservesFailures() =
        let calls = ResizeArray<string>()

        let disposeAsync () =
            task {
                calls.Add("dispose")
                invalidOp "dispose failed"
            }

        let cleanupAsync () =
            task {
                calls.Add("docker")
                invalidOp "docker cleanup failed"
            }

        let operation = Func<Task>(fun () -> AspireTestHost.FixtureLifecycle.cleanupAsync disposeAsync cleanupAsync :> Task)

        task {
            let! error = Assert.ThrowsAsync<AggregateException>(operation)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(String.Join("|", calls), Is.EqualTo("dispose|docker"))
                    Assert.That(error.InnerExceptions, Has.Count.EqualTo(2))
                    Assert.That(error.InnerExceptions[0].Message, Is.EqualTo("dispose failed"))
                    Assert.That(error.InnerExceptions[1].Message, Is.EqualTo("docker cleanup failed")))
            )
        }

    /// Verifies a nonzero Docker command result is rejected as a cleanup failure.
    [<Test>]
    member _.DockerCleanupCommandFailureIsRejected() =
        let result: AspireTestHost.ProcessResult = { ExitCode = Some 17; StdOut = ""; StdErr = "daemon rejected cleanup"; TimedOut = false; Error = None }

        let error =
            Assert.Throws<InvalidOperationException>(
                Action(fun () -> AspireTestHost.FixtureLifecycle.requireProcessSuccess "docker rm -f test-container" result)
            )

        Assert.Multiple(
            Action (fun () ->
                Assert.That(error.Message, Does.Contain("docker rm -f test-container exited with 17"))
                Assert.That(error.Message, Does.Contain("daemon rejected cleanup")))
        )

    /// Verifies the redacts connection string secrets but keeps actionable endpoints scenario.
    [<Test>]
    member _.RedactsConnectionStringSecretsButKeepsActionableEndpoints() =
        let cosmos =
            AspireTestHost.FixtureDiagnostics.redactCosmosConnectionString "AccountEndpoint=https://localhost:8081/;AccountKey=cosmos-secret;Version=1;"

        let storage =
            AspireTestHost.FixtureDiagnostics.redactStorageConnectionString
                "DefaultEndpointsProtocol=http;AccountName=gracevcsdevelopment;AccountKey=storage-secret;BlobEndpoint=http://127.0.0.1:10000/gracevcsdevelopment;"

        let serviceBus =
            AspireTestHost.FixtureDiagnostics.describeServiceBusEndpoint
                "Endpoint=sb://grace-validation.servicebus.windows.net/; SharedAccessKeyName=validation; SharedAccessKey=service-bus-secret;"

        Assert.Multiple(
            Action (fun () ->
                Assert.That(cosmos, Does.Contain("AccountEndpoint=https://localhost:8081/"))
                Assert.That(cosmos, Does.Contain("AccountKey=***"))
                Assert.That(cosmos, Does.Not.Contain("cosmos-secret"))
                Assert.That(storage, Does.Contain("BlobEndpoint=http://127.0.0.1:10000/gracevcsdevelopment"))
                Assert.That(storage, Does.Contain("AccountKey=***"))
                Assert.That(storage, Does.Not.Contain("storage-secret"))
                Assert.That(serviceBus, Is.EqualTo("sb://grace-validation.servicebus.windows.net"))
                Assert.That(serviceBus, Does.Not.Contain("service-bus-secret")))
        )

    /// Verifies the format env diagnostics uses selected redacted values only scenario.
    [<Test>]
    member _.FormatEnvDiagnosticsUsesSelectedRedactedValuesOnly() =
        let env =
            [
                Constants.EnvironmentVariables.GraceLogDirectory, "C:\\Temp\\GraceLogs"
                Constants.EnvironmentVariables.AzureCosmosDBConnectionString, "AccountEndpoint=https://localhost:8081/;AccountKey=cosmos-secret;"
                Constants.EnvironmentVariables.AzureStorageConnectionString, "DefaultEndpointsProtocol=http;AccountName=grace;AccountKey=storage-secret;"
                Constants.EnvironmentVariables.AzureServiceBusConnectionString,
                "Endpoint=sb://grace-validation.servicebus.windows.net/; SharedAccessKeyName=validation; SharedAccessKey=service-bus-secret;"
                "unrelated_secret", "must-not-appear"
            ]
            |> Map.ofList

        let diagnostics = AspireTestHost.FixtureDiagnostics.formatEnvDiagnostics env

        Assert.Multiple(
            Action (fun () ->
                Assert.That(diagnostics, Does.Contain($"{Constants.EnvironmentVariables.GraceLogDirectory}=C:\\Temp\\GraceLogs"))

                Assert.That(
                    diagnostics,
                    Does.Contain($"{Constants.EnvironmentVariables.AzureCosmosDBConnectionString}=AccountEndpoint=https://localhost:8081/;AccountKey=***")
                )

                Assert.That(
                    diagnostics,
                    Does.Contain(
                        $"{Constants.EnvironmentVariables.AzureStorageConnectionString}=DefaultEndpointsProtocol=http;AccountName=grace;AccountKey=***"
                    )
                )

                Assert.That(diagnostics, Does.Contain("ServiceBusEndpoint=sb://grace-validation.servicebus.windows.net"))

                Assert.That(diagnostics, Does.Not.Contain("cosmos-secret"))
                Assert.That(diagnostics, Does.Not.Contain("storage-secret"))
                Assert.That(diagnostics, Does.Not.Contain("service-bus-secret"))
                Assert.That(diagnostics, Does.Not.Contain("unrelated_secret"))
                Assert.That(diagnostics, Does.Not.Contain("must-not-appear")))
        )

    /// Verifies the missing startup keys name required cosmos storage and service bus sources scenario.
    [<Test>]
    member _.MissingStartupKeysNameRequiredCosmosStorageAndServiceBusSources() =
        let env =
            [
                Constants.EnvironmentVariables.AzureCosmosDBConnectionString, "AccountEndpoint=https://localhost:8081/;AccountKey=cosmos-secret;"
                Constants.EnvironmentVariables.AzureCosmosDBDatabaseName, "grace-dev"
                Constants.EnvironmentVariables.AzureStorageConnectionString, "DefaultEndpointsProtocol=http;AccountName=grace;AccountKey=storage-secret;"
                Constants.EnvironmentVariables.AzureServiceBusTopic, "graceeventstream"
            ]
            |> Map.ofList

        let missing = AspireTestHost.FixtureDiagnostics.getMissingStartupKeys env
        let diagnostics = AspireTestHost.FixtureDiagnostics.formatEnvDiagnostics env

        let expectedMissing =
            [|
                Constants.EnvironmentVariables.AzureCosmosDBContainerName
                Constants.EnvironmentVariables.AzureServiceBusConnectionString
                Constants.EnvironmentVariables.AzureServiceBusSubscription
            |]

        Assert.Multiple(
            Action (fun () ->
                Assert.That(String.Join("|", missing), Is.EqualTo(String.Join("|", expectedMissing)))
                Assert.That(diagnostics, Does.Contain("AccountKey=***"))
                Assert.That(diagnostics, Does.Not.Contain("cosmos-secret"))
                Assert.That(diagnostics, Does.Not.Contain("storage-secret")))
        )

    /// Verifies ordinary resource health progress keeps the startup wording scenario.
    [<Test>]
    member _.ResourceHealthProgressKeepsOrdinaryStartupWording() =
        let startMessage = AspireTestHost.FixtureDiagnostics.formatResourceHealthWaitStartMessage "azurite" None
        let healthyMessage = AspireTestHost.FixtureDiagnostics.formatResourceHealthWaitHealthyMessage "azurite" None

        Assert.Multiple(
            Action (fun () ->
                Assert.That(startMessage, Is.EqualTo("waiting for resource 'azurite' to become healthy."))
                Assert.That(healthyMessage, Is.EqualTo("resource 'azurite' is healthy."))
                Assert.That(startMessage, Does.Not.Contain("restart"))
                Assert.That(healthyMessage, Does.Not.Contain("restart")))
        )

    /// Verifies deliberate Grace.Server restart progress identifies the test operation scenario.
    [<Test>]
    member _.ResourceHealthProgressNamesIntentionalGraceServerRestartContext() =
        let context = "RestartDurabilityServer.DurableActorStateRehydratesAcrossGraceServerProjectRestart"
        let startMessage = AspireTestHost.FixtureDiagnostics.formatResourceHealthWaitStartMessage "grace-server" (Some context)
        let healthyMessage = AspireTestHost.FixtureDiagnostics.formatResourceHealthWaitHealthyMessage "grace-server" (Some context)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(startMessage, Does.Contain("intentional Grace.Server restart"))
                Assert.That(startMessage, Does.Contain(context))
                Assert.That(startMessage, Does.Contain("waiting for resource 'grace-server' to become healthy"))
                Assert.That(healthyMessage, Does.Contain("recovered after intentional Grace.Server restart"))
                Assert.That(healthyMessage, Does.Contain(context)))
        )

    /// Verifies restart context does not relabel non Grace.Server resource waits scenario.
    [<Test>]
    member _.ResourceHealthProgressDoesNotRelabelNonGraceServerResourcesAsRestarts() =
        let startMessage = AspireTestHost.FixtureDiagnostics.formatResourceHealthWaitStartMessage "azurite" (Some "RestartDurability")
        let healthyMessage = AspireTestHost.FixtureDiagnostics.formatResourceHealthWaitHealthyMessage "azurite" (Some "RestartDurability")

        Assert.Multiple(
            Action (fun () ->
                Assert.That(startMessage, Is.EqualTo("waiting for resource 'azurite' to become healthy."))
                Assert.That(healthyMessage, Is.EqualTo("resource 'azurite' is healthy."))
                Assert.That(startMessage, Does.Not.Contain("Grace.Server restart"))
                Assert.That(healthyMessage, Does.Not.Contain("Grace.Server restart")))
        )

/// What `start-debuglocal.ps1 -Isolated` would launch from one worktree, as its launcher reports it.
type IsolatedLaunchPlan =
    {
        RunId: string
        ContainerNames: string list
        AddressFile: string
        AzuriteData: string
        LogDirectory: string
        ServiceBusTopic: string
        /// The argument that marks the AppHost as this run's isolated stack.
        Marker: string
        Environment: (string * string) list
    }

/// Covers how a test run keeps its containers, host ports, and local state apart from other runs on the same machine.
[<TestFixture>]
[<NonParallelizable>]
type TestRunIsolationTests() =

    /// The process-id space of the test host doing the cleanup, and the one a test host in WSL would have.
    let localScope = "aaaaaaaa"
    let otherScope = "bbbbbbbb"

    /// Names a run's owner.
    let owner scope processId : AspireTestHost.TestRunResources.RunOwner = { ProcessScope = scope; ProcessId = processId }

    /// Names what a run id says about its run.
    let identity owner startedAt : AspireTestHost.TestRunResources.RunIdentity = { Owner = owner; StartedAt = startedAt }
    /// When cleanup runs, and when the recent runs started.
    let now = DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)
    let recently = now.AddHours(-1.0)

    /// Builds a run id; `fill` picks the GUID, so each run's id differs.
    let runId scope processId (startedAt: DateTimeOffset) (fill: char) =
        AspireTestHost.TestRunResources.newRunId (owner scope processId) startedAt (Guid(String(fill, 32)))

    let liveProcessId = 100
    let liveRunId = runId localScope liveProcessId recently '1'
    let exitedRunId = runId localScope 200 recently '2'
    let olderFormatRunId = "33333333333333333333333333333333"

    /// A live run from another process-id space whose process id isn't in use in this one.
    let otherSpaceRunId = runId otherScope 200 recently '4'

    /// A run from another process-id space that started two days ago, such as one from before WSL restarted.
    let staleOtherSpaceRunId = runId otherScope 300 (now.AddDays(-2.0)) '5'

    /// A run older than a day whose process id the OS has since given to a running process.
    let staleReusedProcessIdRunId = runId localScope liveProcessId (now.AddHours(-25.0)) '6'

    /// A run from another process-id space that started exactly `maxRunAge` ago.
    let dayOldOtherSpaceRunId = runId otherScope 400 (now - AspireTestHost.TestRunResources.maxRunAge) '7'

    /// Treats only the live run's test host as running in this process-id space.
    let isProcessAlive processId = processId = liveProcessId

    /// Judges owners the way the test host in `localScope` does.
    let mayBeRunning = AspireTestHost.TestRunResources.mayBeRunning localScope isProcessAlive

    /// Judges runs the way the test host in `localScope` does at `now`.
    let hasFinished = AspireTestHost.TestRunResources.hasFinished mayBeRunning now

    /// The runs startup should remove: one whose owner exited, and two older than a day.
    let finishedRunIds =
        [
            exitedRunId
            staleOtherSpaceRunId
            staleReusedProcessIdRunId
        ]

    /// Names every emulator container the AppHost creates for one run.
    let containersFor runId =
        AspireTestHost.TestRunResources.containerPrefixes
        |> List.map (fun prefix -> $"{prefix}-{runId}")

    /// What `docker ps -a` lists while another worktree's run is live: three runs' emulators, DebugLocal's
    /// unsuffixed containers, and containers Grace doesn't own.
    let dockerContainers =
        containersFor liveRunId
        @ containersFor exitedRunId
          @ containersFor olderFormatRunId
            @ containersFor otherSpaceRunId
              @ containersFor staleOtherSpaceRunId
                @ containersFor staleReusedProcessIdRunId
                  @ containersFor dayOldOtherSpaceRunId
                    @ [
                        "redis"
                        "azurite"
                        "redis-cache"
                        "tunnel-proxy-b36a24e1"
                    ]

    /// The container ports of the emulators that DebugLocal publishes on fixed host ports.
    let emulatorTargetPorts =
        set [ 6379
              10000
              10001
              10002
              8081
              1234
              5672
              5300 ]

    /// Builds the AppHost model, without starting it, from the given arguments under the given environment, and reads it
    /// with `read`.
    let readAppHostModelWithArgsAsync (args: string array) (environment: (string * string) list) (read: IDistributedApplicationTestingBuilder -> 'T) =
        task {
            // The isolated AppHost clears both names in this process, even if the caller did not set them for the model.
            let originals =
                [
                    Constants.EnvironmentVariables.AzureServiceBusConnectionString
                    "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
                ]
                @ (environment |> List.map fst)
                |> List.distinct
                |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

            try
                environment
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

                use! builder = DistributedApplicationTestingBuilder.CreateAsync<Projects.Grace_Aspire_AppHost>(args, System.Threading.CancellationToken.None)
                return read builder
            finally
                originals
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))
        }

    /// Builds the AppHost model, without starting it, under the given environment, and reads it with `read`.
    let readAppHostModelAsync (environment: (string * string) list) (read: IDistributedApplicationTestingBuilder -> 'T) =
        readAppHostModelWithArgsAsync [||] environment read

    /// Returns each emulator endpoint's host port by name, with the run id left out of the name.
    let emulatorHostPortsAsync (environment: (string * string) list) =
        readAppHostModelAsync environment (fun builder ->
            builder.Resources
            |> Seq.collect (fun resource ->
                resource.Annotations.OfType<EndpointAnnotation>()
                |> Seq.filter (fun endpoint ->
                    endpoint.TargetPort.HasValue
                    && emulatorTargetPorts.Contains endpoint.TargetPort.Value)
                |> Seq.map (fun endpoint ->
                    resource.Name.Replace("-" + liveRunId, String.Empty)
                    + "/"
                    + endpoint.Name,
                    (if endpoint.Port.HasValue then Some endpoint.Port.Value else None)))
            |> Map.ofSeq)

    /// Returns each Grace.Server and Grace.Cache resource's endpoints as (name, target port), by resource name.
    let serverAndCacheEndpointsAsync (environment: (string * string) list) =
        readAppHostModelAsync environment (fun builder ->
            builder.Resources
            |> Seq.filter (fun resource ->
                resource.Name = "grace-server"
                || resource.Name = "grace-cache")
            |> Seq.map (fun resource ->
                resource.Name,
                resource.Annotations.OfType<EndpointAnnotation>()
                |> Seq.map (fun endpoint -> endpoint.Name, (if endpoint.TargetPort.HasValue then Some endpoint.TargetPort.Value else None))
                |> Seq.sortBy fst
                |> Seq.toList)
            |> Map.ofSeq)

    /// Runs every environment and argument callback of each resource for its first launch and returns what they set, by
    /// resource name. Callbacks that wait for endpoint allocation never finish in a model that hasn't started, so this
    /// reads what the others set and then cancels the waiting ones.
    let launchSettingsOfEveryResourceAsync (args: string array) (environment: (string * string) list) =
        task {
            let! model =
                readAppHostModelWithArgsAsync args environment (fun builder ->
                    builder.ExecutionContext,
                    builder.Resources
                    |> Seq.map (fun resource ->
                        resource,
                        resource.Annotations.OfType<EnvironmentCallbackAnnotation>()
                        |> Seq.toList,
                        resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>()
                        |> Seq.toList)
                    |> Seq.toList)

            let executionContext, resources = model
            use cancellation = new System.Threading.CancellationTokenSource()

            let settings =
                resources
                |> List.map (fun (resource: IResource, environmentCallbacks, argumentCallbacks) ->
                    let variables = Dictionary<string, obj>()
                    let context = EnvironmentCallbackContext(executionContext, resource, variables, cancellation.Token)

                    // A callback that needs the running app's services can't run here; whatever it set before failing
                    // is still read, and the test names the resource.
                    let failures = List<string>()

                    for annotation in environmentCallbacks do
                        try
                            annotation.Callback.Invoke(context) |> ignore
                        with
                        | error -> failures.Add(error.GetType().Name)

                    let arguments = List<obj>()
                    let argumentContext = CommandLineArgsCallbackContext(arguments, resource, cancellation.Token)

                    for annotation in argumentCallbacks do
                        try
                            annotation.Callback.Invoke(argumentContext)
                            |> ignore
                        with
                        | error -> failures.Add(error.GetType().Name)

                    resource,
                    (variables
                     |> Seq.map (fun pair -> pair.Value)
                     |> Seq.append arguments
                     |> Seq.toList),
                    Seq.toList failures)

            cancellation.Cancel()
            return settings
        }

    /// Runs a resource's environment callbacks for its first launch and returns the named variables' values. Callbacks
    /// that wait for endpoint allocation never finish in a model that hasn't started, so this reads what the others set
    /// and then cancels the waiting ones.
    let resourceLaunchEnvironmentWithArgsAsync (resourceName: string) (args: string array) (environment: (string * string) list) (names: string list) =
        task {
            let! callbacks =
                readAppHostModelWithArgsAsync args environment (fun builder ->
                    let resource =
                        builder.Resources
                        |> Seq.find (fun resource -> resource.Name = resourceName)

                    builder.ExecutionContext,
                    resource,
                    resource.Annotations.OfType<EnvironmentCallbackAnnotation>()
                    |> Seq.toList)

            let executionContext, resource, annotations = callbacks
            use cancellation = new System.Threading.CancellationTokenSource()
            let variables = Dictionary<string, obj>()
            let context = EnvironmentCallbackContext(executionContext, resource, variables, cancellation.Token)

            for annotation in annotations do
                annotation.Callback.Invoke(context) |> ignore

            let values =
                names
                |> List.map (fun name ->
                    name,
                    (match variables.TryGetValue name with
                     | true, value -> Some(string value)
                     | _ -> None))
                |> Map.ofList

            cancellation.Cancel()
            return values
        }

    /// Runs a resource's environment callbacks for its first launch, with no AppHost arguments.
    let resourceLaunchEnvironmentAsync (resourceName: string) (environment: (string * string) list) (names: string list) =
        resourceLaunchEnvironmentWithArgsAsync resourceName [||] environment names

    /// Runs Grace.Server's environment callbacks for its first launch, with the given AppHost arguments.
    let graceServerLaunchEnvironmentWithArgsAsync (args: string array) (environment: (string * string) list) (names: string list) =
        resourceLaunchEnvironmentWithArgsAsync "grace-server" args environment names

    /// Runs Grace.Server's environment callbacks for its first launch and returns the named variables' values.
    let graceServerLaunchEnvironmentAsync (environment: (string * string) list) (names: string list) =
        graceServerLaunchEnvironmentWithArgsAsync [||] environment names

    /// The endpoints DebugLocal gives Grace.Server: http on 5000 and https on 5001.
    let graceServerDebugLocalEndpoints =
        [
            "http", Some 5000
            "https", Some 5001
        ]

    /// Returns the host folder bound to Azurite's /data.
    let azuriteDataFolderAsync (environment: (string * string) list) =
        readAppHostModelAsync environment (fun builder ->
            builder.Resources
            |> Seq.filter (fun resource -> resource.Name.StartsWith("azurite", StringComparison.Ordinal))
            |> Seq.collect (fun resource -> resource.Annotations.OfType<ContainerMountAnnotation>())
            |> Seq.filter (fun mount -> mount.Target = "/data")
            |> Seq.exactlyOne
            |> fun mount -> mount.Source)

    /// The environment the DebugLocal launch profile sets: GRACE_TESTING for local authentication, fixed ports, and no
    /// run id.
    let debugLocalProfile =
        [
            "GRACE_TESTING", "1"
            "GRACE_TEST_RUN_ID", null
            "GRACE_TEST_FIXED_PORTS", "1"
            "ASPIRE_RESOURCE_MODE", "Local"
        ]

    /// The host port DebugLocal gives each emulator endpoint, which the AppHost wires into Grace.Server by name.
    let debugLocalHostPorts =
        Map.ofList [ "redis/tcp", Some 6379
                     "azurite/blob", Some 10000
                     "azurite/queue", Some 10001
                     "azurite/table", Some 10002
                     "cosmos/emulator", Some 8081
                     "cosmos/data-explorer", Some 1234 ]

    /// The Orleans port settings Grace.Server reads.
    let orleansPortSettings =
        [
            Constants.EnvironmentVariables.OrleansSiloPort
            Constants.EnvironmentVariables.OrleansGatewayPort
        ]

    /// Reads a launch's Orleans ports as (silo, gateway).
    let orleansPortsOf (launch: Map<string, string option>) =
        launch[Constants.EnvironmentVariables.OrleansSiloPort]
        |> Option.map int,
        launch[Constants.EnvironmentVariables.OrleansGatewayPort]
        |> Option.map int

    /// Finds a small pool of port pairs below the dynamic port range and outside the hosted-run pool, whose ports no
    /// listener uses and no other process has claimed, so a test can lease from it without meeting a real run's lease.
    /// Returns the pool and its guard: a claim on a port no pair uses, which keeps every other test process, such as
    /// another worktree running these diagnostics at the same time, off the pool until the test disposes it.
    let freeTestPool () =
        let pairCount = 4

        let isUnused port =
            Program.IsPortFreeToBind port
            && (match Program.TryClaimPortToken port with
                | null -> false
                | token ->
                    token.Dispose()
                    true)

        seq { 20000..100..28900 }
        |> Seq.pick (fun siloPortBase ->
            // Claim the guard first, so no other test process checks or uses this pool until the guard is disposed.
            match Program.TryClaimPortToken(siloPortBase + 99) with
            | null -> None
            | guard ->
                let pool = Program.OrleansPortPool(siloPortBase, siloPortBase + 50, pairCount)

                if [ 0 .. pairCount - 1 ]
                   |> List.forall (fun pair ->
                       isUnused (pool.SiloPortBase + pair)
                       && isUnused (pool.GatewayPortBase + pair)) then
                    TestContext.Out.WriteLine(
                        $"Scratch pool: silo ports from {pool.SiloPortBase}, gateway ports from {pool.GatewayPortBase}, guard port {siloPortBase + 99}."
                    )

                    Some(pool, guard)
                else
                    guard.Dispose()
                    None)

    /// Reads a lease as (silo, gateway), or None when no pair was free.
    let portsOf (lease: Program.OrleansPortLease) = if isNull (box lease) then None else Some(lease.SiloPort, lease.GatewayPort)

    /// Reads the pool's pair `pair` as (silo, gateway).
    let pairOf (pool: Program.OrleansPortPool) pair = Some(pool.SiloPortBase + pair, pool.GatewayPortBase + pair)

    /// Starts another process that claims port numbers the way another test run's lease does, and returns once it
    /// holds them all. If the process can't claim every port, or doesn't say it holds them within 30 seconds, this
    /// stops it and fails.
    let claimPortsInAnotherProcess (ports: int list) =
        let startInfo = System.Diagnostics.ProcessStartInfo("pwsh")
        startInfo.ArgumentList.Add "-NoProfile"
        startInfo.ArgumentList.Add "-NonInteractive"
        startInfo.ArgumentList.Add "-Command"

        startInfo.ArgumentList.Add(
            // A failed bind skips the rest of the try block, so 'held' is written only once every port is bound.
            $"try {{ $tokens = foreach ($port in @({String.Join(',', ports)})) {{ "
            + "$token = [System.Net.Sockets.Socket]::new('InterNetwork', 'Dgram', 'Udp'); "
            + "$token.Bind([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $port)); $token }; "
            + "[Console]::Out.WriteLine('held'); [Console]::Out.Flush() } catch { exit 3 }; "
            + "[Console]::In.ReadLine() | Out-Null"
        )

        startInfo.RedirectStandardInput <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.UseShellExecute <- false
        let holder = System.Diagnostics.Process.Start startInfo
        let readiness = holder.StandardOutput.ReadLineAsync()

        if
            not (readiness.Wait(TimeSpan.FromSeconds 30.0))
            || readiness.Result <> "held"
        then
            if not holder.HasExited then holder.Kill()
            holder.WaitForExit(5000) |> ignore
            let exitCode = if holder.HasExited then string holder.ExitCode else "none, still running"
            holder.Dispose()
            invalidOp $"The other process didn't claim ports %A{ports}; its exit code is {exitCode}."

        holder

    /// Listens on an IPv4 loopback port with SO_REUSEADDR, as an Orleans silo does.
    let listenWithReuseAddress (port: int) =
        let socket =
            new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp
            )

        socket.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true)
        socket.Bind(System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port))
        socket.Listen()
        socket

    /// Listens on the IPv6 loopback port only, which doesn't stop a process from binding the same IPv4 port.
    let listenOnIPv6Only (port: int) =
        let socket =
            new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetworkV6,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp
            )

        socket.DualMode <- false
        socket.Bind(System.Net.IPEndPoint(System.Net.IPAddress.IPv6Loopback, port))
        socket.Listen()
        socket

    /// Returns the port of a socket bound to port 0.
    let boundPort (socket: System.Net.Sockets.Socket) =
        (socket.LocalEndPoint :?> System.Net.IPEndPoint)
            .Port

    /// Reads a launch's set values as (name, value) launch settings.
    let launchSettingsOf (launch: Map<string, string option>) =
        launch
        |> Map.toSeq
        |> Seq.choose (fun (name, value) -> value |> Option.map (fun value -> name, value))

    /// A fake Service Bus connection string with the shape of the test namespace's. It names no real namespace or key.
    let fakeServiceBusConnectionString = "Endpoint=sb://grace-1258-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=ZmFrZQ=="

    /// The Service Bus settings Grace.Server reads.
    let serviceBusSettings =
        [
            Constants.EnvironmentVariables.AzureServiceBusConnectionString
            Constants.EnvironmentVariables.AzureServiceBusNamespace
            Constants.EnvironmentVariables.AzureServiceBusTopic
            Constants.EnvironmentVariables.AzureServiceBusSubscription
        ]

    /// Removes the state and log folders that building a run's AppHost model creates.
    let removeRunFolders (runId: string) =
        for folder in
            [
                Program.GetTestRunStateRoot runId
                Program.GetTestRunLogDirectory runId
            ] do
            if System.IO.Directory.Exists folder then
                System.IO.Directory.Delete(folder, true)

    /// The checkout these tests run from: the nearest folder above the test binaries that holds `.git`.
    let repositoryRoot () =
        let rec find (folder: System.IO.DirectoryInfo) =
            if isNull folder then
                failwith "Could not find the repository root above the test binaries."
            elif
                System.IO.Directory.Exists(System.IO.Path.Combine(folder.FullName, ".git"))
                || System.IO.File.Exists(System.IO.Path.Combine(folder.FullName, ".git"))
            then
                folder.FullName
            else
                find folder.Parent

        find (System.IO.DirectoryInfo(AppContext.BaseDirectory))


    /// Asks the isolated DebugLocal launcher for the plan it would start from `worktreeRoot`, without starting it.
    let isolatedLaunchPlanAsync (worktreeRoot: string) =
        task {
            let root = repositoryRoot ()
            let modulePath = System.IO.Path.Combine(root, "scripts", "DebugLocalIsolation.psm1")

            let launchSettings = System.IO.Path.Combine(root, "src", "Grace.Aspire.AppHost", "Properties", "launchSettings.json")

            let command =
                $"Import-Module '{modulePath}' -Force; New-IsolatedDebugLocalPlan -RepoRoot '{worktreeRoot}' -LaunchSettingsPath '{launchSettings}' | ConvertTo-Json -Depth 6 -Compress"

            let startInfo = System.Diagnostics.ProcessStartInfo("pwsh")

            for argument in
                [
                    "-NoProfile"
                    "-NonInteractive"
                    "-Command"
                    command
                ] do
                startInfo.ArgumentList.Add argument

            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            use launcher = System.Diagnostics.Process.Start startInfo
            let output = launcher.StandardOutput.ReadToEndAsync()
            let errors = launcher.StandardError.ReadToEndAsync()
            do! launcher.WaitForExitAsync()
            let! output = output
            let! errors = errors

            if launcher.ExitCode <> 0 then
                failwith $"The isolated DebugLocal launcher couldn't plan a launch from '{worktreeRoot}': {errors}"

            use plan = System.Text.Json.JsonDocument.Parse(output)
            let element = plan.RootElement
            let paths = element.GetProperty("Paths")

            return
                {
                    RunId = element.GetProperty("RunId").GetString()
                    ContainerNames =
                        element
                            .GetProperty("ContainerNames")
                            .EnumerateArray()
                        |> Seq.map (fun name -> name.GetString())
                        |> Seq.toList
                    AddressFile = paths.GetProperty("AddressFile").GetString()
                    AzuriteData = paths.GetProperty("AzuriteData").GetString()
                    LogDirectory = paths.GetProperty("LogDirectory").GetString()
                    ServiceBusTopic = element.GetProperty("ServiceBusTopic").GetString()
                    Marker =
                        element
                            .GetProperty("AppHostArgs")
                            .EnumerateArray()
                        |> Seq.last
                        |> fun argument -> argument.GetString()
                    Environment =
                        element
                            .GetProperty("Environment")
                            .EnumerateObject()
                        |> Seq.map (fun setting ->
                            setting.Name,
                            (if setting.Value.ValueKind = System.Text.Json.JsonValueKind.Null then
                                 null
                             else
                                 setting.Value.GetString()))
                        |> Seq.toList
                }
        }

    /// Returns every container name and every endpoint host port the AppHost model asks for.
    let containerNamesAndHostPortsAsync (args: string array) (environment: (string * string) list) =
        readAppHostModelWithArgsAsync args environment (fun builder ->
            let names =
                builder.Resources
                |> Seq.collect (fun resource -> resource.Annotations.OfType<ContainerNameAnnotation>())
                |> Seq.map (fun annotation -> annotation.Name)
                |> Seq.sort
                |> Seq.toList

            let hostPorts =
                builder.Resources
                |> Seq.collect (fun resource ->
                    resource.Annotations.OfType<EndpointAnnotation>()
                    |> Seq.choose (fun endpoint ->
                        if endpoint.Port.HasValue then
                            Some($"{resource.Name}/{endpoint.Name}", endpoint.Port.Value)
                        else
                            None))
                |> Seq.toList

            names, hostPorts)

    /// Describes a launch setting's value, with a parameter's own value in place of the parameter.
    let rec describeSettingValue (value: obj) =
        match value with
        | null -> ""
        | :? string as text -> text
        | :? ParameterResource as parameter ->
            try
                parameter.ValueExpression
                + " "
                + parameter
                    .GetValueAsync(
                        System.Threading.CancellationToken.None
                    )
                    .AsTask()
                    .Result
            with
            | _ -> parameter.ValueExpression
        | :? ReferenceExpression as expression ->
            expression.ValueExpression
            + " "
            + String.Join(
                " ",
                expression.ValueProviders
                |> Seq.map (fun provider -> describeSettingValue (box provider))
            )
        | other -> string other

    /// A run's teardown removes its own emulators and leaves every other run's, and DebugLocal's, in place.
    [<Test>]
    member _.TeardownRemovesOnlyTheRunsOwnContainers() =
        Assert.That(AspireTestHost.TestRunResources.ownedBy liveRunId dockerContainers, Is.EqualTo(containersFor liveRunId))

    /// Startup removes only containers whose run has finished: its test host exited, or it started more than a day ago.
    /// A recent run's containers stay when it's live or from another process-id space, and so do containers named in
    /// the older format, which can't say whether their run is still going.
    [<Test>]
    member _.StartupRemovesOnlyContainersWhoseRunFinished() =
        Assert.That(AspireTestHost.TestRunResources.orphanedContainers hasFinished dockerContainers, Is.EqualTo(finishedRunIds |> List.collect containersFor))

    /// Startup sweeps both kinds of run folder, the run's disposable state and its Grace.Server logs, and removes only
    /// the folders of runs that have finished.
    [<Test>]
    member _.StartupRemovesOnlyRunFoldersWhoseRunFinished() =
        let scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"grace-run-folders-{Guid.NewGuid():N}")
        let stateRoot = System.IO.Path.Combine(scratch, "test-runs")
        let logsRoot = System.IO.Path.Combine(scratch, "logs")

        let runIds =
            [
                liveRunId
                exitedRunId
                olderFormatRunId
                otherSpaceRunId
                staleOtherSpaceRunId
                staleReusedProcessIdRunId
                dayOldOtherSpaceRunId
            ]

        try
            for root in [ stateRoot; logsRoot ] do
                for runId in runIds do
                    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, runId))
                    |> ignore

            let orphaned =
                AspireTestHost.orphanedRunFolders
                    hasFinished
                    [
                        stateRoot
                        logsRoot
                        System.IO.Path.Combine(scratch, "missing")
                    ]

            let roots = AspireTestHost.runFolderRoots ()

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        orphaned,
                        Is.EquivalentTo(
                            [
                                for root in [ stateRoot; logsRoot ] do
                                    for finished in finishedRunIds -> System.IO.Path.Combine(root, finished)
                            ]
                        )
                    )

                    Assert.That(roots, Does.Contain(System.IO.Path.GetDirectoryName(Program.GetTestRunStateRoot liveRunId)))
                    Assert.That(roots, Does.Contain(System.IO.Path.GetDirectoryName(Program.GetTestRunLogDirectory liveRunId))))
            )
        finally
            System.IO.Directory.Delete(scratch, true)

    /// A run from another process-id space, such as a WSL test host seen from Windows, is never judged by a process id
    /// that means something else here, even when that process id isn't in use locally.
    [<Test>]
    member _.StartupLeavesRunsFromAnotherProcessIdSpace() =
        Assert.Multiple(
            Action (fun () ->
                Assert.That(AspireTestHost.TestRunResources.isOrphaned hasFinished otherSpaceRunId, Is.False)
                Assert.That(AspireTestHost.TestRunResources.isOrphaned hasFinished exitedRunId, Is.True))
        )

    /// A run older than a day counts as finished even when its owner can't be checked, because it's from another
    /// process-id space or its process id now belongs to a running process. A run exactly a day old doesn't yet.
    [<Test>]
    member _.RunsOlderThanADayCountAsFinished() =
        Assert.Multiple(
            Action (fun () ->
                Assert.That(AspireTestHost.TestRunResources.isOrphaned hasFinished staleOtherSpaceRunId, Is.True)
                Assert.That(AspireTestHost.TestRunResources.isOrphaned hasFinished staleReusedProcessIdRunId, Is.True)
                Assert.That(AspireTestHost.TestRunResources.isOrphaned hasFinished dayOldOtherSpaceRunId, Is.False)
                Assert.That(AspireTestHost.TestRunResources.isOrphaned hasFinished liveRunId, Is.False))
        )

    /// A run id names its test host's process id, process-id space, and start time; any other shape names no run.
    [<Test>]
    member _.RunIdNamesItsOwnerAndStartTime() =
        let noRun: AspireTestHost.TestRunResources.RunIdentity option = None

        /// The run id format before the start time was added.
        let withoutStartTime = $"{liveProcessId}-{localScope}-1111111111111111"

        Assert.Multiple(
            Action (fun () ->
                Assert.That(AspireTestHost.TestRunResources.tryIdentity liveRunId, Is.EqualTo(Some(identity (owner localScope liveProcessId) recently)))

                Assert.That(
                    AspireTestHost.TestRunResources.tryIdentity staleOtherSpaceRunId,
                    Is.EqualTo(Some(identity (owner otherScope 300) (now.AddDays(-2.0))))
                )

                Assert.That(AspireTestHost.TestRunResources.tryIdentity olderFormatRunId, Is.EqualTo(noRun))
                Assert.That(AspireTestHost.TestRunResources.tryIdentity withoutStartTime, Is.EqualTo(noRun))
                Assert.That(AspireTestHost.TestRunResources.tryIdentity $"cache-{olderFormatRunId}", Is.EqualTo(noRun)))
        )

    /// The longest container name a run gets, from the longest prefix and process id, stays within Aspire's 64-character
    /// resource name limit.
    [<Test>]
    member _.LongestRunIdFitsAspireResourceNames() =
        let longestRunId = AspireTestHost.TestRunResources.newRunId (owner localScope Int32.MaxValue) now (Guid.NewGuid())

        let longestName =
            AspireTestHost.TestRunResources.containerPrefixes
            |> List.map (fun prefix -> $"{prefix}-{longestRunId}")
            |> List.maxBy String.length

        Assert.That(longestName.Length, Is.LessThanOrEqualTo(64))

    /// This test host names itself in its run id, and from here it counts as running.
    [<Test>]
    member _.ThisTestHostOwnsTheRunsItStarts() =
        let current = AspireTestHost.TestRunResources.currentOwner ()
        let startedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())

        let parsed =
            AspireTestHost.TestRunResources.newRunId current startedAt (Guid.NewGuid())
            |> AspireTestHost.TestRunResources.tryIdentity

        Assert.Multiple(
            Action (fun () ->
                Assert.That(current.ProcessScope, Does.Match("^[0-9a-f]{8}$"))
                Assert.That(parsed, Is.EqualTo(Some(identity current startedAt)))

                Assert.That(
                    parsed
                    |> Option.exists AspireTestHost.TestRunResources.localRunHasFinished,
                    Is.False
                ))
        )

    /// The test host's own process counts as running, and a process id that isn't in use counts as exited.
    [<Test>]
    member _.ProcessLivenessReflectsTheOperatingSystem() =
        Assert.Multiple(
            Action (fun () ->
                Assert.That(AspireTestHost.TestRunResources.isProcessAlive Environment.ProcessId, Is.True)
                Assert.That(AspireTestHost.TestRunResources.isProcessAlive Int32.MaxValue, Is.False))
        )

    /// Both local launch modes must give Grace.Server a database from this AppHost, even with an ambient setting.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.LocalServerUsesThisRunsOperationsDatabase(hosted: bool) =
        task {
            let key = Constants.EnvironmentVariables.OperationsSqlConnectionString

            let environment =
                [
                    "GRACE_TESTING", (if hosted then "1" else null)
                    "GRACE_TEST_RUN_ID", (if hosted then liveRunId else null)
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                    key, "Server=ambient.invalid;Database=unrelated"
                ]

            let! settings = graceServerLaunchEnvironmentAsync environment [ key ]
            Assert.That(settings[key].IsSome, Is.True, "Missing Operations SQL on Grace.Server")
            let! names, ports = containerNamesAndHostPortsAsync [||] environment
            let expected = if hosted then $"operations-sql-{liveRunId}" else "operations-sql"

            if OperatingSystem.IsWindows()
               && Runtime.InteropServices.RuntimeInformation.OSArchitecture = Runtime.InteropServices.Architecture.Arm64 then
                Assert.That(names, Does.Not.Contain expected)
            else
                Assert.That(names, Does.Contain expected)

            Assert.That(
                ports
                |> List.exists (fun (name, _) -> name.StartsWith("operations-sql/")),
                Is.False
            )

            Assert.That(settings[key].Value, Is.Not.EqualTo "Server=ambient.invalid;Database=unrelated")
        }

    /// A test run lets Aspire choose every emulator's host port, so it can't collide with another run or DebugLocal.
    [<Test>]
    member _.TestRunEmulatorsUseAspireAssignedHostPorts() =
        task {
            let! hostPorts =
                emulatorHostPortsAsync [ "GRACE_TESTING", "1"
                                         "GRACE_TEST_RUN_ID", liveRunId
                                         "GRACE_TEST_FIXED_PORTS", null
                                         "ASPIRE_RESOURCE_MODE", "Local" ]

            Assert.That(
                hostPorts,
                Is.EqualTo(
                    debugLocalHostPorts
                    |> Map.map (fun _ _ -> (None: int option))
                )
            )
        }

    /// GRACE_TEST_FIXED_PORTS keeps DebugLocal's fixed host ports for a test run started by hand.
    [<Test>]
    member _.FixedTestPortsKeepTheDebugLocalHostPorts() =
        task {
            let! hostPorts =
                emulatorHostPortsAsync [ "GRACE_TESTING", "1"
                                         "GRACE_TEST_RUN_ID", liveRunId
                                         "GRACE_TEST_FIXED_PORTS", "1"
                                         "ASPIRE_RESOURCE_MODE", "Local" ]

            Assert.That(hostPorts, Is.EqualTo(debugLocalHostPorts))
        }

    /// DebugLocal, which is not a test run, keeps every emulator on its fixed host port.
    [<Test>]
    member _.DebugLocalKeepsItsFixedHostPorts() =
        task {
            let! hostPorts =
                emulatorHostPortsAsync [ "GRACE_TESTING", null
                                         "GRACE_TEST_RUN_ID", null
                                         "GRACE_TEST_FIXED_PORTS", null
                                         "ASPIRE_RESOURCE_MODE", "Local" ]

            Assert.That(hostPorts, Is.EqualTo(debugLocalHostPorts))
        }

    /// A hosted test run hands Grace.Server no port: it has no Aspire endpoint, whose proxy would need a port chosen
    /// before Grace.Server starts, its first launch binds port 0 and records the port in the run's address file, and
    /// the run hosts no Grace.Cache.
    [<Test>]
    member _.TestRunGivesGraceServerNoPortChosenAheadOfBinding() =
        task {
            let hostedRun =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", liveRunId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            let addressFile = Program.GetGraceServerListenAddressFile liveRunId

            if System.IO.File.Exists addressFile then System.IO.File.Delete addressFile

            let! model = serverAndCacheEndpointsAsync hostedRun

            let! launch =
                graceServerLaunchEnvironmentAsync
                    hostedRun
                    [
                        "ASPNETCORE_URLS"
                        Constants.EnvironmentVariables.GraceListenAddressFile
                    ]

            let noEndpoints: (string * int option) list = []

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(model, Is.EqualTo(Map.ofList [ "grace-server", noEndpoints ]))

                    Assert.That(
                        launch,
                        Is.EqualTo(
                            Map.ofList [ "ASPNETCORE_URLS", Some "http://127.0.0.1:0"
                                         Constants.EnvironmentVariables.GraceListenAddressFile, Some addressFile ]
                        )
                    ))
            )
        }

    /// GRACE_TEST_FIXED_PORTS keeps Grace.Server on DebugLocal's ports for a test run started by hand, and keeps its
    /// hosted Grace.Cache.
    [<Test>]
    member _.FixedTestPortsKeepGraceServerOnTheDebugLocalPorts() =
        task {
            let! model =
                serverAndCacheEndpointsAsync [ "GRACE_TESTING", "1"
                                               "GRACE_TEST_RUN_ID", liveRunId
                                               "GRACE_TEST_FIXED_PORTS", "1"
                                               "ASPIRE_RESOURCE_MODE", "Local" ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(model["grace-server"], Is.EqualTo(graceServerDebugLocalEndpoints))

                    Assert.That(
                        model.TryFind "grace-cache"
                        |> Option.exists (List.exists (fun (name, targetPort) -> name = "http" && targetPort.IsSome)),
                        Is.True
                    ))
            )
        }

    /// The DebugLocal profile keeps Grace.Server on ports 5000 and 5001 and hosts Grace.Cache with an http port.
    [<Test>]
    member _.DebugLocalKeepsGraceServerAndCachePorts() =
        task {
            let! model = serverAndCacheEndpointsAsync debugLocalProfile

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(model["grace-server"], Is.EqualTo(graceServerDebugLocalEndpoints))

                    Assert.That(
                        model["grace-cache"]
                        |> List.exists (fun (name, targetPort) -> name = "http" && targetPort.IsSome),
                        Is.True
                    ))
            )
        }

    /// A DebugLocal run with no Cache settings gives Grace.Cache its two required paths in DebugLocal's own folder under
    /// the user's local application data, so it starts instead of exiting; two configured paths are used as given.
    [<Test>]
    member _.DebugLocalGivesGraceCacheItsRequiredPaths() =
        task {
            let names =
                [
                    "Cache__DatabasePath"
                    "Cache__ManagedRoot"
                ]

            if names
               |> List.exists (fun name ->
                   not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)))
                   || not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine)))) then
                Assert.Ignore("This machine sets a Cache path outside the process, so the default can't be observed.")

            let localCacheRoot =
                System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                    "Grace",
                    "Cache",
                    "DebugLocal"
                )

            // The AppHost also reads its user secrets, which may set the Cache paths on a developer's machine. An empty
            // APPDATA hides them from this model read on Windows, so the default is what's observed.
            let emptyAppData = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"grace-cache-appdata-{Guid.NewGuid():N}")

            System.IO.Directory.CreateDirectory(emptyAppData)
            |> ignore

            try
                let! defaults =
                    resourceLaunchEnvironmentAsync
                        "grace-cache"
                        (debugLocalProfile
                         @ [
                             "APPDATA", emptyAppData
                             "Cache__DatabasePath", null
                             "Cache__ManagedRoot", null
                         ])
                        names

                let configuredRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "grace-cache-configured")
                let configuredDatabase = System.IO.Path.Combine(configuredRoot, "cache.db")
                let configuredManagedRoot = System.IO.Path.Combine(configuredRoot, "managed")

                let! configured =
                    resourceLaunchEnvironmentAsync
                        "grace-cache"
                        (debugLocalProfile
                         @ [
                             "APPDATA", emptyAppData
                             "Cache__DatabasePath", configuredDatabase
                             "Cache__ManagedRoot", configuredManagedRoot
                         ])
                        names

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(
                            defaults,
                            Is.EqualTo(
                                Map.ofList [ "Cache__DatabasePath", Some(System.IO.Path.Combine(localCacheRoot, "cache.db"))
                                             "Cache__ManagedRoot", Some(System.IO.Path.Combine(localCacheRoot, "managed")) ]
                            ),
                            "With no Cache settings, DebugLocal gives grace-cache both paths under local application data."
                        )

                        Assert.That(
                            configured,
                            Is.EqualTo(
                                Map.ofList [ "Cache__DatabasePath", Some configuredDatabase
                                             "Cache__ManagedRoot", Some configuredManagedRoot ]
                            ),
                            "Both configured Cache paths are used as given."
                        ))
                )
            finally
                System.IO.Directory.Delete(emptyAppData, true)
        }

    /// A GRACE_TEST_FIXED_PORTS run hosts Grace.Cache with its storage in the run's own state folder, so it never uses
    /// DebugLocal's cache or another run's, even when Cache paths are configured.
    [<Test>]
    member _.FixedTestPortsKeepGraceCacheStorageInTheRunFolder() =
        task {
            let names =
                [
                    "Cache__DatabasePath"
                    "Cache__ManagedRoot"
                ]

            let configuredDatabase = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "grace-cache-configured", "cache.db")

            let! launch =
                resourceLaunchEnvironmentAsync
                    "grace-cache"
                    [
                        "GRACE_TESTING", "1"
                        "GRACE_TEST_RUN_ID", liveRunId
                        "GRACE_TEST_FIXED_PORTS", "1"
                        "ASPIRE_RESOURCE_MODE", "Local"
                        "Cache__DatabasePath", configuredDatabase
                        "Cache__ManagedRoot", null
                    ]
                    names

            let runCacheRoot = System.IO.Path.Combine(Program.GetTestRunStateRoot liveRunId, "cache")

            Assert.That(
                launch,
                Is.EqualTo(
                    Map.ofList [ "Cache__DatabasePath", Some(System.IO.Path.Combine(runCacheRoot, "cache.db"))
                                 "Cache__ManagedRoot", Some(System.IO.Path.Combine(runCacheRoot, "managed")) ]
                ),
                "A fixed-port test run keeps grace-cache's storage in its own run folder."
            )
        }

    /// DebugLocal's default Cache paths are absolute: with no usable local application data folder, the AppHost stops
    /// with a clear reason instead of handing Grace.Cache a path relative to wherever it starts.
    [<TestCase("")>]
    [<TestCase("relative-folder")>]
    member _.DebugLocalCacheDefaultNeedsAnAbsoluteLocalApplicationDataFolder(localApplicationData: string) =
        let failure =
            Assert.Throws<InvalidOperationException> (fun () ->
                Program.GetGraceCacheStoragePaths(null, null, null, localApplicationData)
                |> ignore)

        Assert.That(failure.Message, Does.Contain("local application data folder is unavailable"))

    /// DebugLocal's default Cache folder is its own, apart from the one a standalone `dotnet run` of Grace.Cache uses, so
    /// both can run as one user at once without one owning the other's database.
    [<Test>]
    member _.DebugLocalAndStandaloneCacheDefaultsDiffer() =
        let localApplicationData = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"grace-cache-lad-{Guid.NewGuid():N}")
        let debugLocal = Program.GetGraceCacheStoragePaths(null, null, null, localApplicationData)
        let debugLocalDatabase, debugLocalManagedRoot = debugLocal.ToTuple()

        match Grace.Cache.Host.resolveStoragePaths (fun _ -> null) Grace.Cache.Host.LocalLaunchProfile localApplicationData with
        | Ok (standaloneDatabase, standaloneManagedRoot) ->
            let debugLocalRoot = System.IO.Path.Combine(localApplicationData, "Grace", "Cache", "DebugLocal")

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        debugLocal.ToTuple(),
                        Is.EqualTo((System.IO.Path.Combine(debugLocalRoot, "cache.db"), System.IO.Path.Combine(debugLocalRoot, "managed")))
                    )

                    Assert.That(standaloneDatabase, Is.Not.EqualTo(debugLocalDatabase), "The two defaults use different databases.")

                    Assert.That(standaloneManagedRoot, Is.Not.EqualTo(debugLocalManagedRoot), "The two defaults use different managed roots."))
            )
        | Error message -> Assert.Fail(message)

    /// DebugLocal refuses one Cache path without the other, because the database records which ZIPs its managed root
    /// holds; a new database beside an old managed root would see files it has no record of.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.DebugLocalRefusesHalfAConfiguredCachePair(databasePathOnly: bool) =
        let localApplicationData = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"grace-cache-lad-{Guid.NewGuid():N}")

        let failure =
            Assert.Throws<InvalidOperationException> (fun () ->
                (if databasePathOnly then
                     Program.GetGraceCacheStoragePaths(null, "db-path", null, localApplicationData)
                 else
                     Program.GetGraceCacheStoragePaths(null, null, "managed-path", localApplicationData))
                |> ignore)

        Assert.That(failure.Message, Does.Contain("Set both Cache__DatabasePath and Cache__ManagedRoot, or neither"))

    /// Configured DebugLocal Cache paths are used as given, without needing local application data.
    [<Test>]
    member _.DebugLocalConfiguredCachePathsNeedNoDefault() =
        let configured = Program.GetGraceCacheStoragePaths(null, "db-path", "managed-path", "")
        Assert.That(configured.ToTuple(), Is.EqualTo(("db-path", "managed-path")))

    /// A test run's Grace.Server asks for port 0 until it records the port it bound, and then asks for that port again,
    /// so a restart keeps the address the test host uses.
    [<Test>]
    member _.TestRunGraceServerBindsPortZeroThenKeepsItsPort() =
        let folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"grace-listen-address-{Guid.NewGuid():N}")
        let addressFile = System.IO.Path.Combine(folder, "grace-server.address")

        try
            let firstLaunch = Program.GetGraceServerTestListenUrl addressFile

            Utilities.writeListenAddressFile
                addressFile
                [
                    "https://127.0.0.1:44321"
                    "http://127.0.0.1:54321"
                ]

            let restart = Program.GetGraceServerTestListenUrl addressFile

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(firstLaunch, Is.EqualTo("http://127.0.0.1:0"))
                    Assert.That(restart, Is.EqualTo("http://127.0.0.1:54321"))
                    Assert.That(Utilities.tryReadListenAddress addressFile, Is.EqualTo(Some(Uri("http://127.0.0.1:54321"))))

                    Assert.That(
                        Program.GetGraceServerListenAddressFile liveRunId,
                        Is.EqualTo(System.IO.Path.Combine(Program.GetTestRunStateRoot liveRunId, "grace-server.address"))
                    ))
            )
        finally
            if System.IO.Directory.Exists folder then
                System.IO.Directory.Delete(folder, true)

    /// Two hosted test runs get different Orleans silo and gateway ports from the run pool, and a run that launches
    /// Grace.Server again, as a restart does, gets the same ports, so its membership row keeps the run's address. The
    /// ports a hosted test expects the silo to advertise come from those launch settings.
    [<Test>]
    member _.HostedTestRunsGetTheirOwnOrleansPortsAndKeepThemAcrossLaunches() =
        task {
            let hostedRun runId =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            let! firstLaunch = graceServerLaunchEnvironmentAsync (hostedRun liveRunId) orleansPortSettings
            let! restart = graceServerLaunchEnvironmentAsync (hostedRun liveRunId) orleansPortSettings
            let! otherRun = graceServerLaunchEnvironmentAsync (hostedRun exitedRunId) orleansPortSettings

            let siloPort, gatewayPort = orleansPortsOf firstLaunch
            let otherSiloPort, otherGatewayPort = orleansPortsOf otherRun
            let pool = Program.OrleansTestPortPool

            let inPool first port =
                port
                |> Option.exists (fun port -> port >= first && port < first + pool.PairCount)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(inPool pool.SiloPortBase siloPort, Is.True, $"silo port {siloPort}")
                    Assert.That(inPool pool.GatewayPortBase gatewayPort, Is.True, $"gateway port {gatewayPort}")
                    Assert.That(restart, Is.EqualTo firstLaunch, "A second launch of the run keeps its ports.")
                    Assert.That(otherSiloPort, Is.Not.EqualTo siloPort, "Another run gets another silo port.")
                    Assert.That(otherGatewayPort, Is.Not.EqualTo gatewayPort, "Another run gets another gateway port.")
                    Assert.That(inPool pool.SiloPortBase otherSiloPort, Is.True, $"other silo port {otherSiloPort}")
                    Assert.That(inPool pool.GatewayPortBase otherGatewayPort, Is.True, $"other gateway port {otherGatewayPort}")

                    Assert.That(
                        OrleansPortExpectations.expectedOrleansPorts (launchSettingsOf firstLaunch),
                        Is.EqualTo((Option.get siloPort, Option.get gatewayPort)),
                        "A hosted test expects the ports in the run's launch settings."
                    ))
            )
        }

    /// DebugLocal and a GRACE_TEST_FIXED_PORTS test run set no Orleans ports, so their silo keeps Orleans' defaults,
    /// and a hosted test of a fixed-port run expects those defaults.
    [<Test>]
    member _.DebugLocalAndFixedPortTestRunsKeepOrleansDefaultPorts() =
        task {
            let! debugLocal = graceServerLaunchEnvironmentAsync debugLocalProfile orleansPortSettings

            let! fixedPortRun =
                graceServerLaunchEnvironmentAsync
                    [
                        "GRACE_TESTING", "1"
                        "GRACE_TEST_RUN_ID", liveRunId
                        "GRACE_TEST_FIXED_PORTS", "1"
                        "ASPIRE_RESOURCE_MODE", "Local"
                    ]
                    orleansPortSettings

            let noPorts: int option * int option = None, None

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(orleansPortsOf debugLocal, Is.EqualTo noPorts)
                    Assert.That(orleansPortsOf fixedPortRun, Is.EqualTo noPorts)

                    Assert.That(
                        OrleansPortExpectations.expectedOrleansPorts (launchSettingsOf fixedPortRun),
                        Is.EqualTo((11111, 30000)),
                        "A hosted test of a fixed-port run expects Orleans' default ports."
                    ))
            )
        }

    /// A pair whose silo or gateway port another process has claimed, as another test run's lease does, isn't leased,
    /// nor is one this process holds, and the pairs are free once that process exits, even without releasing them, as
    /// when a run crashes.
    [<Test>]
    member _.APortPairAnotherProcessHoldsIsSkippedUntilThatProcessExits() =
        let pool, poolGuard = freeTestPool ()
        use _poolGuard = poolGuard

        let holder =
            claimPortsInAnotherProcess [ pool.SiloPortBase
                                         pool.GatewayPortBase + 1 ]

        try
            let whileHeld = Program.TryLeaseOrleansPorts(pool, (fun _ -> true))
            let besideIt = Program.TryLeaseOrleansPorts(pool, (fun _ -> true))
            let heldPorts = portsOf whileHeld
            let besidePorts = portsOf besideIt
            whileHeld.Dispose()
            besideIt.Dispose()

            holder.Kill()
            holder.WaitForExit()
            use afterExit = Program.TryLeaseOrleansPorts(pool, (fun _ -> true))

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(heldPorts, Is.EqualTo(pairOf pool 2), "Pairs with a silo or gateway port another process holds are skipped.")
                    Assert.That(besidePorts, Is.EqualTo(pairOf pool 3), "A pair this process holds is skipped too.")
                    Assert.That(portsOf afterExit, Is.EqualTo(pairOf pool 0), "The pair is free once the process holding it exits."))
            )
        finally
            if not holder.HasExited then holder.Kill()
            holder.Dispose()

    /// A port with a listener on any address isn't free, which is the rule Grace.Server checks at startup: an IPv4
    /// listener with SO_REUSEADDR, as an Orleans silo has, and an IPv6-only listener, neither of which stops a plain
    /// IPv4 bind. A lease skips pairs with such a port, and a pair with a port this machine won't bind, and finds no
    /// pair when no port is free.
    [<Test>]
    member _.ALeaseSkipsPortsAnotherListenerUsesOrThisMachineWontBind() =
        Assume.That(System.Net.Sockets.Socket.OSSupportsIPv6, Is.True, "This machine has no IPv6.")
        let pool, poolGuard = freeTestPool ()
        use _poolGuard = poolGuard
        let siloSharer = listenWithReuseAddress pool.SiloPortBase
        let gatewaySharer = listenOnIPv6Only (pool.GatewayPortBase + 1)
        let reuseOnly = listenWithReuseAddress 0
        let ipv6Only = listenOnIPv6Only 0

        try
            let reusePort = boundPort reuseOnly
            let ipv6Port = boundPort ipv6Only
            let reuseBusy = Program.IsPortFreeToBind reusePort
            let ipv6Busy = Program.IsPortFreeToBind ipv6Port
            use skipping = Program.TryLeaseOrleansPorts(pool, Func<int, bool> Program.IsPortFreeToBind)
            let skippingPorts = portsOf skipping
            skipping.Dispose()
            use unbindable = Program.TryLeaseOrleansPorts(pool, (fun port -> port <> pool.SiloPortBase))
            let none = Program.TryLeaseOrleansPorts(pool, (fun _ -> false))

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(reuseBusy, Is.False, "A port an SO_REUSEADDR listener holds isn't free.")
                    Assert.That(ipv6Busy, Is.False, "A port an IPv6-only listener holds isn't free.")
                    Assert.That(skippingPorts, Is.EqualTo(pairOf pool 2), "Pairs with a port another listener uses are skipped.")
                    Assert.That(portsOf unbindable, Is.EqualTo(pairOf pool 1), "A pair with a port this machine won't bind is skipped.")
                    Assert.That(portsOf none, Is.EqualTo(None: (int * int) option)))
            )
        finally
            [
                siloSharer
                gatewaySharer
                reuseOnly
                ipv6Only
            ]
            |> List.iter (fun socket -> socket.Dispose())

    /// A port with no listener that this machine lets a process bind is free.
    [<Test>]
    member _.APortWithNoListenerIsFree() =
        let pool, poolGuard = freeTestPool ()
        use _poolGuard = poolGuard
        Assert.That(Program.IsPortFreeToBind pool.SiloPortBase, Is.True)

    /// A scratch pool's guard keeps every other test process off the pool, so two test processes running these
    /// diagnostics at once, such as two worktrees', never lease from the same pool. A second pool asked for while the
    /// first is held is a different one.
    [<Test>]
    member _.ScratchPoolsHeldAtTheSameTimeAreDifferent() =
        let first, firstGuard = freeTestPool ()
        use _firstGuard = firstGuard
        let second, secondGuard = freeTestPool ()
        use _secondGuard = secondGuard
        Assert.That(second.SiloPortBase, Is.Not.EqualTo first.SiloPortBase, "A held scratch pool isn't handed out again.")

    /// Another process that can't claim every port it's asked to doesn't report that it holds them, so a test can't
    /// mistake it for another run's lease. The first port is free and the second is taken, so the process gets as far
    /// as one bind before it fails.
    [<Test>]
    member _.AnotherProcessThatCannotClaimEveryPortDoesNotReportHoldingThem() =
        let pool, poolGuard = freeTestPool ()
        use _poolGuard = poolGuard
        use taken = Program.TryClaimPortToken pool.SiloPortBase
        Assert.That(taken, Is.Not.Null, "This test must hold the port first.")

        Assert.Throws<InvalidOperationException> (fun () ->
            claimPortsInAnotherProcess [ pool.GatewayPortBase
                                         pool.SiloPortBase ]
            |> ignore)
        |> ignore

    /// Grace.Server uses the Orleans ports a hosted test run sets, keeps Orleans' defaults when neither is set, and
    /// stops at startup when only one is set or a value isn't a usable port.
    [<Test>]
    member _.GraceServerReadsBothOrleansPortsOrNeither() =
        let configuration (settings: (string * string) list) =
            Microsoft
                .Extensions
                .Configuration
                .MemoryConfigurationBuilderExtensions
                .AddInMemoryCollection(
                    Microsoft.Extensions.Configuration.ConfigurationBuilder(),
                    settings
                    |> List.map (fun (name, value) -> KeyValuePair<string, string>(Utilities.getConfigKey name, value))
                )
                .Build()
            :> Microsoft.Extensions.Configuration.IConfiguration

        let read settings = Grace.Server.Program.tryGetOrleansPorts (configuration settings)
        let silo = Constants.EnvironmentVariables.OrleansSiloPort
        let gateway = Constants.EnvironmentVariables.OrleansGatewayPort

        Assert.Multiple(
            Action (fun () ->
                Assert.That(read [ silo, "11112"; gateway, "30001" ], Is.EqualTo(Some(11112, 30001)))
                Assert.That(read [], Is.EqualTo(None: (int * int) option))

                for settings in
                    [
                        [ silo, "11112" ]
                        [ gateway, "30001" ]
                        [ silo, "eleven"; gateway, "30001" ]
                        [ silo, "0"; gateway, "30001" ]
                        [ silo, "11112"; gateway, "65536" ]
                        [ silo, "30001"; gateway, "30001" ]
                    ] do
                    Assert.Throws<InvalidOperationException>((fun () -> read settings |> ignore), $"%A{settings}")
                    |> ignore)
        )

    /// Grace.Server finds an Orleans port that another listener on this machine also holds, which is how a second silo
    /// on the same port looks once Orleans has bound it, and finds nothing when each port has one listener.
    [<Test>]
    member _.GraceServerFindsAnOrleansPortAnotherListenerShares() =
        let advertised = System.Net.IPAddress.Parse "100.64.0.1"
        let endpoint (address: System.Net.IPAddress) (port: int) = System.Net.IPEndPoint(address, port)
        let other = endpoint (System.Net.IPAddress.Parse "127.0.0.1") 5000

        let alone =
            Grace.Server.Program.describeSharedOrleansPorts
                [
                    endpoint advertised 11112
                    endpoint advertised 30001
                    other
                ]
                11112
                30001

        let sharedGateway =
            Grace.Server.Program.describeSharedOrleansPorts
                [
                    endpoint advertised 11112
                    endpoint advertised 30001
                    endpoint advertised 30001
                ]
                11112
                30001

        let sharedOnAnotherAddress =
            Grace.Server.Program.describeSharedOrleansPorts
                [
                    endpoint advertised 11112
                    endpoint System.Net.IPAddress.IPv6Any 11112
                    endpoint advertised 30001
                ]
                11112
                30001

        Assert.Multiple(
            Action (fun () ->
                Assert.That(alone, Is.Empty)
                Assert.That(sharedGateway.Length, Is.EqualTo 1, $"%A{sharedGateway}")

                Assert.That(
                    sharedGateway
                    |> List.forall (fun message -> message.Contains "30001"),
                    Is.True,
                    $"%A{sharedGateway}"
                )

                Assert.That(sharedOnAnotherAddress.Length, Is.EqualTo 1, $"%A{sharedOnAnotherAddress}")

                Assert.That(
                    sharedOnAnotherAddress
                    |> List.forall (fun message -> message.Contains "11112"),
                    Is.True,
                    $"%A{sharedOnAnotherAddress}"
                ))
        )

    /// A silo set up by Grace.Server's useOrleansPorts starts when it holds its ports alone, and stops at startup,
    /// naming the port, when another listener shares its gateway port. It runs a real silo in this process on loopback
    /// with in-memory membership and no Grace storage.
    [<Test>]
    member _.ASiloSetUpWithGraceServerPortsStopsWhenAnotherListenerSharesItsPort() =
        task {
            Assume.That(System.Net.Sockets.Socket.OSSupportsIPv6, Is.True, "This machine has no IPv6.")
            let pool, poolGuard = freeTestPool ()
            use _poolGuard = poolGuard

            /// Starts a silo on the pair's ports with Grace.Server's port setup, then stops it, and returns the
            /// startup failure, if any.
            let startSiloAsync (siloPort: int) (gatewayPort: int) =
                task {
                    let host =
                        Microsoft
                            .Extensions
                            .Hosting
                            .OrleansSiloGenericHostExtensions
                            .UseOrleans(
                                Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder(),
                                Action<Orleans.Hosting.ISiloBuilder> (fun siloBuilder ->
                                    Orleans.Hosting.CoreHostingExtensions.UseDevelopmentClustering(
                                        siloBuilder,
                                        System.Net.IPEndPoint(System.Net.IPAddress.Loopback, siloPort)
                                    )
                                    |> ignore

                                    Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions.Configure<Orleans.Configuration.EndpointOptions>(
                                        siloBuilder.Services,
                                        Action<Orleans.Configuration.EndpointOptions> (fun options ->
                                            options.AdvertisedIPAddress <- System.Net.IPAddress.Loopback)
                                    )
                                    |> ignore

                                    Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions.Configure<Orleans.Configuration.ClusterOptions>(
                                        siloBuilder.Services,
                                        Action<Orleans.Configuration.ClusterOptions> (fun options ->
                                            options.ClusterId <- $"grace-port-check-{gatewayPort}"
                                            options.ServiceId <- "grace-port-check")
                                    )
                                    |> ignore

                                    Grace.Server.Program.useOrleansPorts siloBuilder siloPort gatewayPort)
                            )
                            .Build()

                    try
                        try
                            do! host.StartAsync()
                            do! host.StopAsync()
                            return None
                        with
                        | ex -> return Some ex
                    finally
                        host.Dispose()
                }

            let! alone = startSiloAsync pool.SiloPortBase pool.GatewayPortBase
            let sharer = listenOnIPv6Only (pool.GatewayPortBase + 1)

            let! shared =
                task {
                    try
                        return! startSiloAsync (pool.SiloPortBase + 1) (pool.GatewayPortBase + 1)
                    finally
                        sharer.Dispose()
                }

            let failure =
                shared
                |> Option.map (fun ex -> ex.ToString())
                |> Option.defaultValue ""

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(alone |> Option.map (fun ex -> ex.ToString()), Is.EqualTo(None: string option), "A silo that holds its ports alone starts.")
                    Assert.That(shared.IsSome, Is.True, "A silo whose gateway port another listener shares must not start.")
                    Assert.That(failure, Does.Contain $"Orleans gateway port {pool.GatewayPortBase + 1} has 2 listeners", failure))
            )
        }

    /// The DebugLocal profile reuses one Azurite data folder across launches, so a restart keeps its blobs.
    [<Test>]
    member _.DebugLocalProfileKeepsItsAzuriteDataAcrossLaunches() =
        task {
            let! firstLaunch = azuriteDataFolderAsync debugLocalProfile
            let! secondLaunch = azuriteDataFolderAsync debugLocalProfile

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(firstLaunch, Is.EqualTo(System.IO.Path.Combine(Program.LocalStateRoot, "azurite")))
                    Assert.That(secondLaunch, Is.EqualTo(firstLaunch)))
            )
        }

    /// A hosted test run keeps its Azurite data in its own run folder, apart from DebugLocal and other runs.
    [<Test>]
    member _.TestRunKeepsItsAzuriteDataInItsRunFolder() =
        task {
            let! dataFolder =
                azuriteDataFolderAsync [ "GRACE_TESTING", "1"
                                         "GRACE_TEST_RUN_ID", liveRunId
                                         "GRACE_TEST_FIXED_PORTS", null
                                         "ASPIRE_RESOURCE_MODE", "Local" ]

            Assert.That(dataFolder, Is.EqualTo(System.IO.Path.Combine(Program.GetTestRunStateRoot liveRunId, "azurite")))
        }

    /// Isolated DebugLocal launches from two worktrees on one machine give their stacks different container names,
    /// Orleans identities and ports, Azurite data, logs, request-log folders, Grace.Server addresses, and Service Bus
    /// topics, and ask for no fixed host port, so neither can take the other's, the default stack's, or LM Studio's port
    /// 1234. Neither sends telemetry to a sink another stack shares. The containers a stop removes are exactly the ones
    /// the AppHost creates for the run.
    [<Test>]
    member _.IsolatedLaunchesFromTwoWorktreesShareNothing() =
        task {
            let scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"grace-1258-{Guid.NewGuid():N}")
            let! planA = isolatedLaunchPlanAsync (System.IO.Path.Combine(scratch, "worktree-a"))
            let! planB = isolatedLaunchPlanAsync (System.IO.Path.Combine(scratch, "worktree b"))

            /// The AppHost's environment for a launch: the plan, plus the connection string the launcher adds.
            let launchEnvironment (plan: IsolatedLaunchPlan) =
                plan.Environment
                @ [
                    Constants.EnvironmentVariables.AzureServiceBusConnectionString, fakeServiceBusConnectionString
                ]

            let launchSettings =
                orleansPortSettings
                @ serviceBusSettings
                  @ [
                      Constants.EnvironmentVariables.OrleansClusterId
                      Constants.EnvironmentVariables.OrleansServiceId
                      Constants.EnvironmentVariables.GraceListenAddressFile
                      Constants.EnvironmentVariables.GraceLogDirectory
                      Constants.EnvironmentVariables.ApplicationInsightsConnectionString
                      "ASPNETCORE_URLS"
                      "OTLP_ENDPOINT_URL"
                      "TEMP"
                      "TMP"
                  ]

            try
                let! namesA, hostPortsA = containerNamesAndHostPortsAsync [| planA.Marker |] (launchEnvironment planA)
                let! namesB, hostPortsB = containerNamesAndHostPortsAsync [| planB.Marker |] (launchEnvironment planB)
                let! launchA = graceServerLaunchEnvironmentWithArgsAsync [| planA.Marker |] (launchEnvironment planA) launchSettings
                let! launchB = graceServerLaunchEnvironmentWithArgsAsync [| planB.Marker |] (launchEnvironment planB) launchSettings
                let! azuriteA = azuriteDataFolderAsync (launchEnvironment planA)
                let! azuriteB = azuriteDataFolderAsync (launchEnvironment planB)

                let noHostPorts: (string * int) list = []
                let setting name (launch: Map<string, string option>) = launch[name]

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(planA.RunId, Is.Not.EqualTo planB.RunId)
                        Assert.That(planA.Marker, Is.EqualTo(Program.IsolatedRunArgumentPrefix + planA.RunId))
                        Assert.That(namesA, Is.EquivalentTo planA.ContainerNames, "A stop removes the containers the AppHost creates.")
                        Assert.That(namesB, Is.EquivalentTo planB.ContainerNames, "A stop removes the containers the AppHost creates.")

                        Assert.That(
                            namesA
                            |> List.filter (fun name -> List.contains name namesB),
                            Is.Empty
                        )

                        Assert.That(hostPortsA, Is.EqualTo noHostPorts, "Worktree A asks for no fixed host port.")
                        Assert.That(hostPortsB, Is.EqualTo noHostPorts, "Worktree B asks for no fixed host port.")

                        for name in
                            [
                                Constants.EnvironmentVariables.OrleansClusterId
                                Constants.EnvironmentVariables.OrleansServiceId
                                Constants.EnvironmentVariables.OrleansSiloPort
                                Constants.EnvironmentVariables.OrleansGatewayPort
                                Constants.EnvironmentVariables.GraceLogDirectory
                                Constants.EnvironmentVariables.AzureServiceBusTopic
                                "TEMP"
                            ] do
                            Assert.That(setting name launchA, Is.Not.EqualTo(setting name launchB), $"{name} differs between worktrees.")

                        Assert.That(setting Constants.EnvironmentVariables.OrleansClusterId launchA, Is.EqualTo(Some $"local-test-{planA.RunId}"))
                        Assert.That(setting Constants.EnvironmentVariables.GraceListenAddressFile launchA, Is.EqualTo(Some planA.AddressFile))
                        Assert.That(setting Constants.EnvironmentVariables.GraceListenAddressFile launchB, Is.EqualTo(Some planB.AddressFile))
                        Assert.That(setting Constants.EnvironmentVariables.GraceLogDirectory launchA, Is.EqualTo(Some planA.LogDirectory))
                        Assert.That(setting "ASPNETCORE_URLS" launchA, Is.EqualTo(Some "http://127.0.0.1:0"))
                        Assert.That(azuriteA, Is.EqualTo planA.AzuriteData)
                        Assert.That(azuriteB, Is.EqualTo planB.AzuriteData)
                        Assert.That(setting Constants.EnvironmentVariables.AzureServiceBusTopic launchA, Is.EqualTo(Some planA.ServiceBusTopic))
                        Assert.That(setting Constants.EnvironmentVariables.AzureServiceBusSubscription launchA, Is.EqualTo(Some "grace-server"))
                        Assert.That(setting Constants.EnvironmentVariables.AzureServiceBusNamespace launchA, Is.EqualTo(Some ""))

                        Assert.That(
                            setting Constants.EnvironmentVariables.AzureServiceBusConnectionString launchA,
                            Is.EqualTo(Some fakeServiceBusConnectionString),
                            "Grace.Server gets, as its own setting, the connection string the launcher handed the AppHost."
                        )

                        // Grace.Server writes its W3C request logs under TEMP, sends traces to OTLP_ENDPOINT_URL, and sends
                        // metrics to Azure Monitor when it has a connection string. An isolated stack's go nowhere shared.
                        Assert.That(setting "TEMP" launchA, Is.EqualTo(Some(Program.GetIsolatedRunTempDirectory planA.RunId)))
                        Assert.That(setting "TMP" launchA, Is.EqualTo(setting "TEMP" launchA))
                        Assert.That(setting "OTLP_ENDPOINT_URL" launchA, Is.EqualTo(Some Program.UnsetValue))
                        Assert.That(setting Constants.EnvironmentVariables.ApplicationInsightsConnectionString launchA, Is.EqualTo(Some Program.UnsetValue))

                        Assert.That(
                            String.IsNullOrWhiteSpace Program.UnsetValue
                            && Program.UnsetValue <> String.Empty,
                            Is.True,
                            "Windows keeps the value, and Grace.Server reads it as unset."
                        ))
                )
            finally
                removeRunFolders planA.RunId
                removeRunFolders planB.RunId
        }

    [<Test>]
    member _.BuildingAnIsolatedModelKeepsTheParentHostedTestSetting() =
        task {
            let alias = "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
            let original = Environment.GetEnvironmentVariable alias

            let runId =
                "wt-"
                + Guid.NewGuid().ToString("N").Substring(0, 12)

            let marker = Program.IsolatedRunArgumentPrefix + runId

            let settings =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "ASPIRE_RESOURCE_MODE", "Local"
                    Constants.EnvironmentVariables.AzureServiceBusConnectionString, fakeServiceBusConnectionString
                    Constants.EnvironmentVariables.AzureServiceBusTopic, "grace-test-1258"
                ]

            try
                Environment.SetEnvironmentVariable(alias, "synthetic-hosted-test-value")
                do! readAppHostModelWithArgsAsync [| marker |] settings ignore
                Assert.That(Environment.GetEnvironmentVariable alias = "synthetic-hosted-test-value", Is.True)
            finally
                Environment.SetEnvironmentVariable(alias, original)
                removeRunFolders runId
        }

    /// An isolated stack's Service Bus connection string is a setting of its Grace.Server alone: no other resource's
    /// environment or arguments, and no parameter, carries it. Once the AppHost has read it, neither name the launcher
    /// could use is left in the AppHost's environment, which Aspire's orchestrator copies to every process it starts,
    /// the build it coordinates for Grace.Server included. The AppHost runs without the Aspire dashboard, which would
    /// otherwise list Grace.Server's settings.
    [<Test>]
    member _.IsolatedStackGivesTheServiceBusKeyToGraceServerAlone() =
        task {
            let runId = "wt-000000001258"
            let marker = Program.IsolatedRunArgumentPrefix + runId

            let isolatedLaunch =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                    Constants.EnvironmentVariables.AzureServiceBusConnectionString, fakeServiceBusConnectionString
                    "GRACE_TEST_SERVICEBUS_CONNECTION_STRING", fakeServiceBusConnectionString
                    Constants.EnvironmentVariables.AzureServiceBusTopic, "grace-test-1258"
                ]

            try
                let! settings = launchSettingsOfEveryResourceAsync [| marker |] isolatedLaunch

                let! parameters =
                    readAppHostModelWithArgsAsync [| marker |] isolatedLaunch (fun builder ->
                        builder.Resources.OfType<ParameterResource>()
                        |> Seq.map (fun parameter -> describeSettingValue (box parameter))
                        |> Seq.toList)

                let! namesLeftInAppHost =
                    readAppHostModelWithArgsAsync [| marker |] isolatedLaunch (fun _ ->
                        [
                            Constants.EnvironmentVariables.AzureServiceBusConnectionString
                            "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
                        ]
                        |> List.filter (fun name -> not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable name))))

                let carriers =
                    settings
                    |> List.collect (fun (resource, values, _) ->
                        values
                        |> List.map describeSettingValue
                        |> List.filter (fun value ->
                            value.Contains(fakeServiceBusConnectionString, StringComparison.Ordinal)
                            || value.Contains("SharedAccessKey", StringComparison.OrdinalIgnoreCase))
                        |> List.map (fun _ -> resource.Name))

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(
                            settings
                            |> List.map (fun (resource, _, _) -> resource.Name),
                            Does.Contain "grace-server"
                        )

                        Assert.That(
                            settings
                            |> List.filter (fun (resource, _, failures) ->
                                resource.Name = "grace-server"
                                && not (List.isEmpty failures)),
                            Is.Empty,
                            "Every Grace.Server callback ran, so every Grace.Server setting was read."
                        )

                        Assert.That(
                            carriers,
                            Is.EqualTo([ "grace-server" ]),
                            "One Grace.Server setting carries the Service Bus connection string, and no other resource's does."
                        )

                        Assert.That(namesLeftInAppHost, Is.Empty, "The AppHost's environment keeps neither Service Bus connection string name.")

                        Assert.That(
                            parameters
                            |> List.filter (fun value -> value.Contains("SharedAccessKey", StringComparison.OrdinalIgnoreCase)),
                            Is.Empty,
                            "No parameter carries the Service Bus connection string."
                        ))
                )
            finally
                removeRunFolders runId
        }

    /// Grace.Server, launched as an isolated stack's Grace.Server, sends nothing to Azure Monitor even when its
    /// configuration, user secrets included, holds a connection string and tries to turn the off switch back off. A
    /// default DebugLocal launch keeps its configuration fallback. Every value here is synthetic.
    [<Test>]
    member _.IsolatedGraceServerSendsNothingToAzureMonitorWhateverItsConfigurationSays() =
        task {
            let runId = "wt-000000001259"
            let marker = Program.IsolatedRunArgumentPrefix + runId

            let syntheticConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000001258;IngestionEndpoint=https://grace-1258-synthetic.invalid/"

            let isolatedLaunch =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                    Constants.EnvironmentVariables.ApplicationInsightsConnectionString, syntheticConnectionString
                ]

            /// Grace.Server's configuration: its environment, then user secrets, which win. Both carry the synthetic
            /// connection string, and the user secrets also say Azure Monitor is not disabled.
            let configuration =
                ConfigurationBuilder()
                    .AddInMemoryCollection(
                        [
                            KeyValuePair<string, string>("Grace:ApplicationInsightsConnectionString", syntheticConnectionString)
                        ]
                    )
                    .AddInMemoryCollection(
                        [
                            KeyValuePair<string, string>("Grace:ApplicationInsightsConnectionString", syntheticConnectionString)
                            KeyValuePair<string, string>(Constants.EnvironmentVariables.AzureMonitorDisabled, "false")
                            KeyValuePair<string, string>("grace:azure_monitor:disabled", "false")
                        ]
                    )
                    .Build()

            let processEnvironment (launch: Map<string, string option>) name =
                match launch.TryFind name with
                | Some (Some value) -> value
                | _ -> null

            try
                let! isolated =
                    graceServerLaunchEnvironmentWithArgsAsync
                        [| marker |]
                        isolatedLaunch
                        [
                            Constants.EnvironmentVariables.ApplicationInsightsConnectionString
                            Constants.EnvironmentVariables.AzureMonitorDisabled
                        ]

                // The default launch's own Application Insights value is never read here; its process has none.
                let! debugLocal =
                    graceServerLaunchEnvironmentAsync
                        debugLocalProfile
                        [
                            Constants.EnvironmentVariables.AzureMonitorDisabled
                        ]

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(
                            Grace.Server.Application.resolveAzureMonitorConnectionString (processEnvironment isolated) configuration,
                            Is.Empty,
                            "An isolated Grace.Server sends nothing to Azure Monitor, whatever its configuration says."
                        )

                        Assert.That(debugLocal[Constants.EnvironmentVariables.AzureMonitorDisabled], Is.EqualTo(None: string option))

                        Assert.That(
                            Grace.Server.Application.resolveAzureMonitorConnectionString (processEnvironment debugLocal) configuration,
                            Is.EqualTo syntheticConnectionString,
                            "A default DebugLocal Grace.Server still falls back to its configuration."
                        ))
                )
            finally
                removeRunFolders runId
        }

    /// Only an isolated DebugLocal launch runs the AppHost without the Aspire dashboard, and only with its own run id.
    [<Test>]
    member _.OnlyAnIsolatedLaunchRunsWithoutTheDashboard() =
        let marker =
            Program.IsolatedRunArgumentPrefix
            + "wt-000000001258"

        Assert.Multiple(
            Action (fun () ->
                Assert.That(
                    Program
                        .CreateBuilderOptions(
                            [| marker |]
                        )
                        .DisableDashboard,
                    Is.True
                )

                Assert.That(
                    Program
                        .CreateBuilderOptions(
                            [| "--other"; marker |]
                        )
                        .Args,
                    Is.EqualTo([| "--other"; marker |])
                )

                Assert.That(
                    Program
                        .CreateBuilderOptions(
                            [||]
                        )
                        .DisableDashboard,
                    Is.False,
                    "DebugLocal keeps its dashboard."
                )

                Assert.That(
                    Program
                        .CreateBuilderOptions(
                            [| Program.IsolatedRunArgumentPrefix |]
                        )
                        .DisableDashboard,
                    Is.False
                )

                Assert.That(Program.GetIsolatedRunId([| marker |]), Is.EqualTo "wt-000000001258")
                Assert.That(Program.GetIsolatedRunId([| "--grace-isolated-run-idx=wt-1" |]), Is.Null))
        )

    /// An isolated launch whose marker names another run than GRACE_TEST_RUN_ID stops before it builds a model.
    [<Test>]
    member _.AnIsolatedLaunchMustBeItsOwnRun() =
        task {
            let launch =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", "wt-000000001259"
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            // The AppHost reports why it stopped on its console and exits without building a model.
            let console = new System.IO.StringWriter()
            let original = Console.Out
            Console.SetOut console

            let! failure =
                task {
                    try
                        try
                            let! _ =
                                readAppHostModelWithArgsAsync
                                    [|
                                        Program.IsolatedRunArgumentPrefix
                                        + "wt-000000001258"
                                    |]
                                    launch
                                    (fun _ -> ())

                            return None
                        with
                        | error -> return Some(string error)
                    finally
                        Console.SetOut original
                }

            removeRunFolders "wt-000000001259"
            Assert.That(failure, Is.Not.EqualTo(None: string option))
            Assert.That(console.ToString(), Does.Contain "An isolated DebugLocal stack runs only")
        }

    /// The hosted test harness's orphan cleanup never takes an isolated stack's containers: a `wt-` run id names no
    /// test host, so the harness can't judge it finished, however it judges runs.
    [<Test>]
    member _.HostedOrphanCleanupLeavesIsolatedStacks() =
        let isolatedRunId = "wt-0123456789ab"
        let everyRunHasFinished (_: AspireTestHost.TestRunResources.RunIdentity) = true
        let isolatedContainers = containersFor isolatedRunId

        Assert.Multiple(
            Action (fun () ->
                Assert.That(AspireTestHost.TestRunResources.isOrphaned everyRunHasFinished isolatedRunId, Is.False)
                Assert.That(AspireTestHost.TestRunResources.orphanedContainers everyRunHasFinished isolatedContainers, Is.Empty)

                Assert.That(
                    AspireTestHost.TestRunResources.orphanedContainers everyRunHasFinished (isolatedContainers @ containersFor exitedRunId),
                    Is.EqualTo(containersFor exitedRunId)
                ))
        )

    /// A run with its own run id hands Grace.Server only the Service Bus settings its launcher supplied, and never the
    /// developer's namespace or the default topic, so two stacks can't receive each other's events. Its model never
    /// takes a connection string from the developer's settings: the hosted harness adds its own, and an isolated stack's
    /// Grace.Server gets only the one its launcher hands the AppHost.
    /// The DebugLocal profile keeps resolving the developer's own settings.
    [<Test>]
    member _.RunScopedServiceBusNeverFallsBackToTheDevelopersSettings() =
        task {
            let runId = "wt-000000001258"

            let developerServiceBus =
                [
                    Constants.EnvironmentVariables.AzureServiceBusConnectionString, fakeServiceBusConnectionString
                    Constants.EnvironmentVariables.AzureServiceBusNamespace, "developer-namespace"
                    Constants.EnvironmentVariables.AzureServiceBusTopic, "grace-test-1258"
                    Constants.EnvironmentVariables.AzureServiceBusSubscription, "grace-server"
                ]

            let isolatedRun =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            let withoutTopic =
                developerServiceBus
                |> List.map (fun (name, value) ->
                    if name = Constants.EnvironmentVariables.AzureServiceBusTopic then
                        name, null
                    else
                        name, value)

            try
                let! isolated = graceServerLaunchEnvironmentAsync (isolatedRun @ developerServiceBus) serviceBusSettings
                let! isolatedWithoutTopic = graceServerLaunchEnvironmentAsync (isolatedRun @ withoutTopic) serviceBusSettings
                let! debugLocal = graceServerLaunchEnvironmentAsync (debugLocalProfile @ developerServiceBus) serviceBusSettings

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(
                            isolated,
                            Is.EqualTo(
                                Map.ofList [ Constants.EnvironmentVariables.AzureServiceBusConnectionString, None
                                             Constants.EnvironmentVariables.AzureServiceBusNamespace, Some ""
                                             Constants.EnvironmentVariables.AzureServiceBusTopic, Some "grace-test-1258"
                                             Constants.EnvironmentVariables.AzureServiceBusSubscription, Some "grace-server" ]
                            )
                        )

                        Assert.That(
                            isolatedWithoutTopic[Constants.EnvironmentVariables.AzureServiceBusTopic],
                            Is.EqualTo(None: string option),
                            "A run without a topic of its own gets none, not the shared default."
                        )

                        Assert.That(debugLocal[Constants.EnvironmentVariables.AzureServiceBusNamespace], Is.EqualTo(Some "developer-namespace"))
                        Assert.That(debugLocal[Constants.EnvironmentVariables.AzureServiceBusTopic], Is.EqualTo(Some "grace-test-1258")))
                )
            finally
                removeRunFolders runId
        }

    /// Startup keeps going when it can't remove an orphan, for example because another run's startup is removing the
    /// same one, and still tries every other orphan.
    [<Test>]
    member _.StartupKeepsGoingWhenAnotherRunIsRemovingTheSameOrphan() =
        task {
            let attempted = List<string>()

            /// Fails one Redis removal the way Docker does when another client's removal of it is in progress.
            let remove (name: string) : Task<AspireTestHost.ProcessResult> =
                task {
                    attempted.Add name

                    if name = $"redis-{exitedRunId}" then
                        return
                            {
                                ExitCode = Some 1
                                StdOut = ""
                                StdErr = $"Error response from daemon: removal of container {name} is already in progress"
                                TimedOut = false
                                Error = None
                            }
                    else
                        return { ExitCode = Some 0; StdOut = name; StdErr = ""; TimedOut = false; Error = None }
                }

            let! failures = AspireTestHost.TestRunResources.removeOrphanedContainersAsync remove hasFinished dockerContainers

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(attempted, Is.EqualTo(finishedRunIds |> List.collect containersFor))
                    Assert.That(failures, Has.Length.EqualTo(1))
                    Assert.That(failures[0], Does.Contain("already in progress")))
            )
        }
