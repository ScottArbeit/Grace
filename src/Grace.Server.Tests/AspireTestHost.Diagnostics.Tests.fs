namespace Grace.Server.TestDiagnostics

open Aspire.Hosting
open Aspire.Hosting.ApplicationModel
open Aspire.Hosting.Testing
open Azure.Messaging.ServiceBus.Administration
open Grace.Server.Tests
open Grace.Shared
open Microsoft.Extensions.Configuration
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Linq
open System.Threading.Tasks

/// Exercise startup deadlines without running Aspire or Docker.
[<TestFixture>]
type StartupDeadlineTests() =
    /// A late start must finish before disposal, even after the caller has received the failure.
    [<Test>]
    member _.LateStart() =
        task {
            let lifetime = AspireTestHost.StartupLifetime()
            let starting = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let disposed = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let start = lifetime.StartAsync(starting.Task, TimeSpan.Zero)
            Assert.That(start.IsFaulted, Is.True)
            let failure = start.Exception.InnerException
            Assert.That(failure.Message, Does.Contain("Aspire AppHost StartAsync"))

            let cleanup () =
                disposed.SetResult()
                Task.FromException<int>(failure)

            let result = lifetime.FailAsync(cleanup, TimeSpan.Zero, failure)
            Assert.That(result.IsFaulted, Is.True)
            Assert.That(result.Exception.InnerException, Is.SameAs(failure))
            Assert.That(disposed.Task.IsCompleted, Is.False)
            starting.SetResult()
            do! disposed.Task.WaitAsync(TimeSpan.FromSeconds 5.)
        }

    /// A stuck cleanup must prevent the caller from treating a startup failure as retryable.
    [<Test>]
    member _.StalledCleanup() =
        task {
            let lifetime = AspireTestHost.StartupLifetime()
            let cleanup = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
            let failure = InvalidOperationException("start failed")
            let result = lifetime.FailAsync((fun () -> cleanup.Task), TimeSpan.Zero, failure)
            Assert.That(result.IsFaulted, Is.True)
            Assert.That(result.Exception.InnerException.Message, Does.Contain("cleanup"))
            Assert.That(result.Exception.InnerException.InnerException, Is.SameAs(failure))
            cleanup.SetResult(0)
            do! lifetime.Cleanup.WaitAsync(TimeSpan.FromSeconds 5.)
        }

    /// A completed start wins even when the timer is due.
    [<Test>]
    member _.CompletedStart() = AspireTestHost.StartupLifetime().StartAsync(Task.CompletedTask, TimeSpan.Zero)

    /// A diagnostic reader can outlive the start and must release the app before disposal.
    [<Test>]
    member _.LateDiagnostics() =
        task {
            let reader = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let start = AspireTestHost.finishStartAsync Task.CompletedTask reader.Task
            Assert.That(start.IsCompleted, Is.False)
            reader.SetException(InvalidOperationException("diagnostics unavailable"))
            do! start.WaitAsync(TimeSpan.FromSeconds 5.)
        }

/// What a hosted test run's silo should advertise, read from Grace.Server's launch settings the way Grace.Server reads
/// them.
module OrleansPortExpectations =

    /// Returns the (silo, gateway) ports Grace.Server listens on under these launch settings: the ones a hosted test run
    /// sets, or Orleans' default ports when neither is set.
    let expectedOrleansPorts (launchSettings: (string * string) seq) =
        let configuration =
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions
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

            let resource = model.Resources |> Seq.find (fun resource -> resource.Name = "grace-server")

            let logger =
                Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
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

            if not (isNull configuration.Exception) then
                raise configuration.Exception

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

    /// Only confirmed creates permit deletion, even when subscription setup interrupts startup.
    [<TestCase("conflict", "create")>]
    [<TestCase("timeout", "create")>]
    [<TestCase("subscription", "create|own|grace-server|grace-server-tests|delete")>]
    [<TestCase("success", "create|own|grace-server|grace-server-tests|dispose|delete")>]
    member _.TopicCleanupRequiresConfirmedCreation(scenario: string, expected: string) =
        task {
            let calls = ResizeArray<string>()

            let failure =
                if scenario = "timeout" then
                    TimeoutException() :> exn
                else
                    InvalidOperationException(scenario) :> exn

            let admin =
                { new ServiceBusAdministrationClient() with
                    override _.CreateTopicAsync(_: CreateTopicOptions, _: Threading.CancellationToken) =
                        calls.Add("create")

                        match scenario with
                        | "conflict"
                        | "timeout" -> Task.FromException<Azure.Response<TopicProperties>>(failure)
                        | _ -> Task.FromResult<Azure.Response<TopicProperties>>(null)

                    override _.CreateSubscriptionAsync(options: CreateSubscriptionOptions, _: Threading.CancellationToken) =
                        calls.Add(options.SubscriptionName)

                        if scenario = "subscription" && options.SubscriptionName = "grace-server-tests" then
                            Task.FromException<Azure.Response<SubscriptionProperties>>(failure)
                        else
                            Task.FromResult<Azure.Response<SubscriptionProperties>>(null)
                }

            let mutable cleanup = fun () -> Task.FromResult(())

            /// Register deletion at the same boundary as fixture startup.
            let acquired () =
                calls.Add("own")
                cleanup <- fun () -> task { calls.Add("delete") }

            let mutable error = None

            try
                do! AspireTestHost.createTestServiceBusTopicAsync admin "offline" "grace-server" acquired
            with ex ->
                error <- Some ex

            /// Only a completed startup has a running host to dispose.
            let dispose () =
                task {
                    if error.IsNone then
                        calls.Add("dispose")
                }

            do! AspireTestHost.FixtureLifecycle.cleanupAsync dispose cleanup
            Assert.That(String.Join("|", calls), Is.EqualTo(expected))

            if scenario <> "success" then
                Assert.That(error.Value, Is.SameAs(failure))
        }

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

            Assert.That(error.InnerExceptions |> Seq.map (fun failure -> failure.Message), Is.EqualTo(box [| "offline failed"; "start failed" |]))
        }

    /// A restart that fails before HTTP readiness rethrows its original failure unchanged and records one cause for later
    /// fixtures, naming the phase and typed state but never the failure's own message.
    [<Test>]
    member _.RestartFailureBeforeReadinessIsRecordedWithoutItsMessage() =
        task {
            let recorded = ResizeArray<string>()
            let original = InvalidOperationException("Failed to stop resource 'grace-server-secret' with key=hidden")

            let restart (progress: AspireTestHost.RestartProgress) =
                task {
                    progress.Phase <- "stop-command"
                    return raise original
                }

            let! thrown =
                Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                    AspireTestHost.failClosedUnlessReadyAsync recorded.Add (fun () -> "state=Running") restart :> Task)

            Assert.That(thrown, Is.SameAs(original))
            Assert.That(recorded, Has.Count.EqualTo(1))
            Assert.That(recorded[0], Does.Contain("phase=stop-command"))
            Assert.That(recorded[0], Does.Contain("state=Running"))
            Assert.That(recorded[0], Does.Not.Contain("secret"))
            Assert.That(recorded[0], Does.Not.Contain("hidden"))
        }

    /// A failure reported after Grace.Server reached HTTP readiness, such as a failed offline edit, leaves the shared host
    /// usable, and a restart that succeeds records nothing.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.RestartThatReachedReadinessRecordsNothing(failsAfterReadiness: bool) =
        task {
            let recorded = ResizeArray<string>()
            let original = InvalidOperationException("offline preparation failed")

            let restart (progress: AspireTestHost.RestartProgress) =
                task {
                    progress.Ready <- true

                    if failsAfterReadiness then
                        raise original

                    return 42
                }

            if failsAfterReadiness then
                let! thrown =
                    Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                        AspireTestHost.failClosedUnlessReadyAsync recorded.Add (fun () -> "unused") restart :> Task)

                Assert.That(thrown, Is.SameAs(original))
            else
                let! result = AspireTestHost.failClosedUnlessReadyAsync recorded.Add (fun () -> "unused") restart
                Assert.That(result, Is.EqualTo(42))

            Assert.That(recorded, Is.Empty)
        }

    /// A client created while the shared host was healthy, like the namespace setup's cached Client, sends nothing once
    /// a restart leaves the host unready, and reports the recorded cause instead. Both HttpClient entry points are
    /// covered: SendAsync, and the synchronous Send that a DelegatingHandler would otherwise pass straight through.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.CachedClientRefusesToSendAfterTheSharedHostBecomesUnready(synchronous: bool) =
        task {
            let mutable unready: string option = None
            let mutable sent = 0

            let inner =
                { new Net.Http.HttpMessageHandler() with
                    override _.SendAsync(_, _) =
                        sent <- sent + 1
                        Task.FromResult(new Net.Http.HttpResponseMessage(Net.HttpStatusCode.OK))

                    override _.Send(_, _) =
                        sent <- sent + 1
                        new Net.Http.HttpResponseMessage(Net.HttpStatusCode.OK)
                }

            use client =
                new Net.Http.HttpClient(new AspireTestHost.SharedServerUnreadyGuard((fun () -> unready), inner), BaseAddress = Uri("http://127.0.0.1:1"))

            /// Sends one request through the entry point under test.
            let send () =
                let request = new Net.Http.HttpRequestMessage(Net.Http.HttpMethod.Get, "/healthz")

                if synchronous then
                    Task.FromResult(client.Send(request))
                else
                    client.SendAsync(request)

            use! healthy = send ()
            Assert.That(healthy.StatusCode, Is.EqualTo(Net.HttpStatusCode.OK))

            unready <- Some "Grace.Server restart failed before HTTP readiness: phase=stop command."
            let! refused = Assert.ThrowsAsync<InvalidOperationException>(fun () -> send () :> Task)

            Assert.That(refused.Message, Does.Contain("phase=stop command"))
            Assert.That(sent, Is.EqualTo(1), "The request after the failure must not reach the server.")
        }

    /// Hosted tests are refused before they run once the shared host is unready; tests outside the hosted namespace, and
    /// every test while the host is healthy, run normally.
    [<TestCase("Grace.Server.Tests.AccessServerTests.SomeTest", true, true)>]
    [<TestCase("Grace.Server.Tests.AccessServerTests.SomeTest", false, false)>]
    [<TestCase("Grace.Server.TestDiagnostics.AspireTestHostDiagnosticsTests.SomeTest", true, false)>]
    member _.HostedTestsAreRefusedOnlyWhileTheSharedHostIsUnready(fullName: string, unready: bool, refused: bool) =
        let reason = if unready then Some "phase=stop command" else None
        let refusal = AspireTestHost.hostedTestRefusal fullName reason
        Assert.That(refusal.IsSome, Is.EqualTo(refused))

        if refused then
            Assert.That(refusal.Value, Does.Contain("phase=stop command"))

    /// Resource state facts name only known Aspire states; any other state text is reported as "other".
    [<TestCase("Running", "state=Running")>]
    [<TestCase("Exited", "state=Exited")>]
    [<TestCase("Stopping", "state=Stopping")>]
    [<TestCase("Failed: key=hidden", "state=other")>]
    [<TestCase("", "state=none")>]
    member _.StateFactsNameOnlyKnownStates(state: string, expected: string) =
        let facts = AspireTestHost.formatStateFacts state None (Some 3) true
        Assert.That(facts, Does.StartWith(expected))
        Assert.That(facts, Does.Contain("health=none; exitCode=3; stopTimestamp=present"))
        Assert.That(facts, Does.Not.Contain("hidden"))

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
                Action(fun () ->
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
            Action(fun () ->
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
            Action(fun () ->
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
            Action(fun () ->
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

/// Covers the report on an Aspire start that doesn't finish. The resources and their states are Aspire's own, but
/// nothing is launched: the start, the logs and Docker's answer are supplied.
[<TestFixture>]
type UnfinishedStartReportTests() =

    /// The password Aspire's SQL Server resource would generate. It has no "Password=" beside it in the log.
    let sqlPassword = "synthetic;sql'password"

    let serviceBusKey = "synthetic-service-bus-key"

    let serviceBusConnection = $"Endpoint=sb://grace-validation.servicebus.windows.net/;SharedAccessKeyName=validation-policy;SharedAccessKey={serviceBusKey}"

    /// Starts a synthetic application whose start is `start`, and returns every line it reported. SQL Server has one
    /// failed health report, and `readLogs` supplies each resource's log.
    let startWithAsync
        onReport
        (health: HealthReportSnapshot)
        readLogs
        reportAfter
        (runDocker: string -> Task<AspireTestHost.ProcessResult>)
        (start: unit -> Task)
        =
        task {
            let builder = DistributedApplication.CreateBuilder(DistributedApplicationOptions(DisableDashboard = true))

            let withState (state: string) (resource: IResourceBuilder<ContainerResource>) =
                let snapshot =
                    CustomResourceSnapshot(
                        ResourceType = "Container",
                        Properties = Collections.Immutable.ImmutableArray<ResourcePropertySnapshot>.Empty,
                        State = ResourceStateSnapshot(state, null)
                    )

                // Only Aspire can set health reports through its API.
                typeof<CustomResourceSnapshot>.GetProperty("HealthReports").SetValue(snapshot, Collections.Immutable.ImmutableArray.Create health)

                resource.WithInitialState(snapshot).Resource

            let sql = builder.AddContainer("operations-sql", "synthetic") |> withState "Running"

            let server = builder.AddContainer("grace-server", "synthetic") |> withState "Waiting"

            builder.AddParameter("operations-sql-password", sqlPassword, secret = true)
            |> ignore

            use services = builder.Build()

            let notifications =
                Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ResourceNotificationService>(services.Services)

            for resource in [ sql; server ] do
                do! notifications.PublishUpdateAsync(resource, Func<_, _>(id))

            let host =
                { new Microsoft.Extensions.Hosting.IHost with
                    member _.Services = services.Services
                    member _.StartAsync _ = Task.CompletedTask
                    member _.StopAsync _ = Task.CompletedTask
                    member _.Dispose() = ()
                }

            let run: TestRun = { Id = "synthetic-run"; RemoveContainersByName = false }

            let operations: AspireTestHost.RunOperations =
                {
                    CreateTopicAsync = fun _ _ _ _ -> Task.FromException<unit>(InvalidOperationException "The report must not create a topic.")
                    RunDockerAsync = runDocker
                    DeleteTopicAsync = fun _ _ -> Task.FromException<unit>(InvalidOperationException "The report must not delete a topic.")
                }

            let reported = Collections.Concurrent.ConcurrentQueue<string>()
            // Aspire's own start needs its orchestrator, so this stands in for it.
            let app =
                { new DistributedApplication(host) with
                    override _.StartAsync _ = start ()
                }

            let started =
                AspireTestHost.startApplicationAsync
                    operations
                    (fun _ name -> readLogs name)
                    run
                    serviceBusConnection
                    reportAfter
                    (fun line ->
                        onReport line
                        reported.Enqueue line)
                    app

            let! finished = Task.WhenAny(started, Task.Delay(TimeSpan.FromSeconds 30.0))
            Assert.That(obj.ReferenceEquals(finished, started), Is.True, "The start did not finish.")
            return started, String.Join(Environment.NewLine, reported)
        }

    /// Starts a synthetic application with a plain failed health check and a log that repeats two secrets.
    let startAsync reportAfter runDocker start =
        startWithAsync
            ignore
            (HealthReportSnapshot("sql", Nullable(), "not ready", null))
            // Aspire reads a container's log through its orchestrator, so the log is supplied.
            (fun _ -> Task.FromResult [ $"SQL Server is recovering. {sqlPassword} {serviceBusKey}" ])
            reportAfter
            runDocker
            start

    /// Reports a start that finishes once Docker has answered with `result`.
    let reportAsync health log (result: AspireTestHost.ProcessResult) =
        task {
            let release = TaskCompletionSource()

            let runDocker _ =
                release.SetResult()
                Task.FromResult result

            let! started, report =
                startWithAsync ignore health (fun _ -> Task.FromResult [ log ]) (TimeSpan.FromMilliseconds 50.0) runDocker (fun () -> release.Task)

            do! started
            return report
        }

    let healthy = HealthReportSnapshot("sql", Nullable Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, null, null)

    /// Answers `docker ps` with this run's SQL Server container and a container from another run.
    let docker (_: string) =
        Task.FromResult<AspireTestHost.ProcessResult>(
            {
                ExitCode = Some 0
                StdOut = "operations-sql-synthetic-run Up 3 minutes\nredis-another-run Up 2 hours\n"
                StdErr = ""
                TimedOut = false
                Error = None
            }
        )

    /// A closed output stream must not release the application while startup is still pending.
    [<Test>]
    member _.ClosedProgressStream() =
        task {
            let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let closed _ = raise (IOException("closed"))

            let runDocker arguments =
                release.SetResult()
                docker arguments

            try
                let! started, _ = startWithAsync closed healthy (fun _ -> Task.FromResult []) TimeSpan.Zero runDocker (fun () -> release.Task)
                do! started
                Assert.That(release.Task.IsCompleted, Is.True)
            finally
                release.TrySetResult() |> ignore
        }

    /// A start that is still waiting names each resource's state, this run's containers and the log lines that say why,
    /// without a secret. It is only reported: a start that finishes afterwards still succeeds. A start that blocks its
    /// caller is reported too.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.AnUnfinishedStartIsReportedAndCanStillSucceed(blocksCaller: bool) =
        task {
            use release = new Threading.ManualResetEventSlim(false)

            let runDocker arguments =
                release.Set()
                docker arguments

            let wait () =
                if not (release.Wait(TimeSpan.FromSeconds 20.0)) then
                    failwith "Nothing was reported."

            let start () : Task =
                if blocksCaller then
                    wait ()
                    Task.CompletedTask
                else
                    Task.Run wait

            let! started, report = startAsync (TimeSpan.FromMilliseconds 50.0) runDocker start
            do! started

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(report, Does.Contain("[grace-server] State=ResourceStateSnapshot { Text = Waiting"))
                    Assert.That(report, Does.Contain("[operations-sql] State=ResourceStateSnapshot { Text = Running"))
                    Assert.That(report, Does.Contain("operations-sql-synthetic-run Up 3 minutes"))
                    Assert.That(report, Does.Not.Contain("redis-another-run"))
                    Assert.That(report, Does.Contain("SQL Server is recovering."))
                    Assert.That(report, Does.Not.Contain(sqlPassword))
                    Assert.That(report, Does.Not.Contain(serviceBusKey)))
            )
        }

    /// A start that finishes in time reports nothing, and its failure is the one the caller sees.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.AFinishedStartReportsNothing(fails: bool) =
        task {
            let start () : Task =
                if fails then
                    Task.FromException(InvalidOperationException "start failed")
                else
                    Task.CompletedTask

            let! started, report = startAsync (TimeSpan.FromMinutes 5.0) docker start

            if fails then
                let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> started)
                Assert.That(error.Message, Is.EqualTo("start failed"))
            else
                do! started

            Assert.That(report, Is.Empty)
        }

    /// A report that fails partway keeps the resource states, and the start's own failure still reaches the caller.
    [<Test>]
    member _.AFailedReportKeepsTheStatesAndTheStartFailure() =
        task {
            let release = TaskCompletionSource()

            let runDocker _ : Task<AspireTestHost.ProcessResult> =
                release.SetException(InvalidOperationException "start failed")
                invalidOp "docker failed"

            let! started, report = startAsync (TimeSpan.FromMilliseconds 50.0) runDocker (fun () -> release.Task)
            let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> started)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(error.Message, Is.EqualTo("start failed"))
                    Assert.That(report, Does.Contain("[grace-server] State=ResourceStateSnapshot { Text = Waiting"))
                    Assert.That(report, Does.Contain("InvalidOperationException")))
            )
        }

    /// A health check's own text can hold anything, so only its name and status are reported.
    [<Test>]
    member _.HealthTextIsNeverReported() =
        task {
            let health =
                HealthReportSnapshot(
                    "sql",
                    Nullable Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy,
                    $"description-canary {sqlPassword}",
                    $"exception-canary {sqlPassword}"
                )

            let! answer = docker ""
            let! report = reportAsync health "log line" answer

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(report, Does.Contain("sql=Unhealthy"))
                    Assert.That(report, Does.Contain("log line"))
                    Assert.That(report, Does.Not.Contain("description-canary"))
                    Assert.That(report, Does.Not.Contain("exception-canary"))
                    Assert.That(report, Does.Not.Contain(sqlPassword)))
            )
        }

    /// A failed `docker ps` can still print other runs' containers, so only how it failed is reported.
    [<TestCase("exit", "Docker ps exited with 17.")>]
    [<TestCase("timeout", "Docker ps timed out.")>]
    [<TestCase("start", "Docker ps could not be run.")>]
    member _.AFailedDockerListReportsNoOutput(failure: string, expected: string) =
        task {
            let! report =
                reportAsync
                    healthy
                    "log line"
                    {
                        ExitCode = if failure = "exit" then Some 17 else None
                        StdOut = "redis-another-run stdout-canary"
                        StdErr = "redis-another-run stderr-canary"
                        TimedOut = (failure = "timeout")
                        Error = if failure = "start" then Some "redis-another-run error-canary" else None
                    }

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(report, Does.Contain(expected))
                    Assert.That(report, Does.Contain("log line"))
                    Assert.That(report, Does.Not.Contain("another-run"))
                    Assert.That(report, Does.Not.Contain("canary")))
            )
        }

    /// No terminal control sequence reaches the output, and one inside a secret doesn't keep the secret from being hidden.
    [<Test>]
    member _.TerminalControlSequencesAreRemoved() =
        task {
            let health = HealthReportSnapshot("sql\u001b[31m-check", Nullable(), null, null)
            let splitSecret = serviceBusKey.Insert(9, "\u001b[0m")

            let log =
                $"\u001b[1;31mred\u001b[0m \u001b]0;title-canary\u0007bell \u001b]8;;link-canary\u001b\\link \u001bPdevice-canary\u001b\\device \u009b32mgreen \u001b(Bset \u001bcreset back\bspace over\rwrite\ttab {splitSecret}"

            let! answer = docker ""
            let! report = reportAsync health log { answer with StdOut = "operations-sql-synthetic-run Up\u001b[2J 3 minutes\n" }

            let controls =
                report
                |> Seq.filter (fun character -> Char.IsControl character && character <> '\n' && character <> '\t')
                |> Seq.map (fun character -> int character)
                |> Seq.toList

            // Only a line ending may use a carriage return.
            let controls =
                if report.Replace("\r\n", "\n").Contains '\r' then
                    controls
                else
                    controls |> List.filter ((<>) 13)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(controls, Is.Empty)
                    Assert.That(report, Does.Contain("sql-check=Unknown"))
                    Assert.That(report, Does.Contain("operations-sql-synthetic-run Up 3 minutes"))
                    Assert.That(report, Does.Contain("red bell link device green set reset backspace over"))
                    Assert.That(report, Does.Contain("write\ttab ***"))
                    Assert.That(report, Does.Not.Contain("canary"))
                    Assert.That(report, Does.Not.Contain(serviceBusKey)))
            )
        }

/// Covers a dependency, such as SQL Server, that exits while a resource waits to start. The events and states are Aspire's
/// own, published by the test. Nothing is launched, and Aspire's orchestrator never runs. So these tests show only that the
/// guard finishes or fails before a handler that the test registers after it. They don't show that a real start registers
/// Aspire's own wait after the guard, or that a real SQL Server crash fails the start.
///
/// Ways this can fail:
/// - a dependency exits after it was running but before it was healthy, and the start waits forever (Issue #1620);
/// - SQL Server is healthy, but exits before its database is, and the start waits forever;
/// - a dependency that exited before the start is waited for;
/// - the start goes on although a dependency exited;
/// - the start doesn't go on once every dependency is healthy;
/// - an unhealthy dependency stalls the start or the timeout names the wrong wait;
/// - SQL Server exits after the wait expired and the test host retries the timeout;
/// - a genuine SQL Server exit no longer gets its one retry;
/// - a resource that doesn't wait for SQL Server fails because SQL Server exited.
[<TestFixture>]
type DependencyExitDuringStartTests() =

    /// Creates a container's state. Only Aspire can set a health report or the ready event through its API.
    let snapshot (state: string) (health: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus) =
        let snapshot =
            CustomResourceSnapshot(
                ResourceType = "Container",
                Properties = Collections.Immutable.ImmutableArray<ResourcePropertySnapshot>.Empty,
                State = ResourceStateSnapshot(state, null)
            )

        let flags =
            Reflection.BindingFlags.Instance
            ||| Reflection.BindingFlags.Public
            ||| Reflection.BindingFlags.NonPublic

        let property (name: string) = typeof<CustomResourceSnapshot>.GetProperty(name, flags)
        let report = HealthReportSnapshot("check", Nullable health, null, null)
        let reports = property "HealthReports"
        reports.SetValue(snapshot, Collections.Immutable.ImmutableArray.Create report)

        if health = Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy then
            let ready = property "ResourceReadyEvent"
            ready.SetValue(snapshot, Activator.CreateInstance(ready.PropertyType, [| box Task.CompletedTask |]))

        snapshot

    let unhealthy = snapshot KnownResourceStates.Running Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy
    let healthy = snapshot KnownResourceStates.Running Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy
    let exited = snapshot KnownResourceStates.Exited Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy

    /// Announces that a resource is about to start while SQL Server and its database are in the given states. When `waits` is
    /// true, the resource calls WaitFor on the database only, as the AppHost does. Aspire then has to add the wait for SQL
    /// Server, the database's parent, or an exit of SQL Server alone goes unnoticed. `act` gets the start, a way to publish
    /// a new state by resource name, and whether the handler after the guard ran. That handler is the test's own and
    /// stands in for Aspire's wait, which isn't registered here. The last two arguments let the test check the failure
    /// the host would see if Aspire marked the resource FailedToStart and returned from StartAsync.
    let duringStartWithTimeoutAsync
        timeout
        waits
        sqlState
        databaseState
        (act: Task -> (string -> CustomResourceSnapshot -> Task) -> (unit -> bool) -> (unit -> unit) -> ResourceNotificationService -> Task<unit>)
        =
        task {
            let builder = DistributedApplication.CreateBuilder(DistributedApplicationOptions(DisableDashboard = true))
            let sql = builder.AddSqlServer("operations-sql")
            let operations = sql.AddDatabase("operations", "GraceOperations")
            let server = builder.AddContainer("grace-server", "synthetic")

            if waits then
                // F# can't pass a database's builder as the IResourceBuilder<IResource> that WaitFor takes.
                server.WaitFor(builder.CreateResourceBuilder<IResource>(operations.Resource))
                |> ignore

            let checkTimeout = AspireTestHost.guardDependencyWaits timeout builder

            let later = Collections.Concurrent.ConcurrentQueue<string>()

            builder.Eventing.Subscribe<BeforeResourceStartedEvent>(fun (event: BeforeResourceStartedEvent) (_: Threading.CancellationToken) ->
                later.Enqueue event.Resource.Name
                Task.CompletedTask)
            |> ignore

            use app = builder.Build()

            let notifications =
                Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ResourceNotificationService>(app.Services)

            let publish name state =
                let resource: IResource = if name = sql.Resource.Name then sql.Resource else operations.Resource
                notifications.PublishUpdateAsync(resource, Func<_, _>(fun _ -> state))

            do! publish "operations-sql" sqlState
            do! publish "operations" databaseState

            let start = builder.Eventing.PublishAsync(BeforeResourceStartedEvent(server.Resource, app.Services))
            do! act start publish (fun () -> not later.IsEmpty) checkTimeout notifications
        }

    /// Gives the exit and success cases more time than their own assertion deadline.
    let duringStartAsync waits sqlState databaseState (act: Task -> (string -> CustomResourceSnapshot -> Task) -> (unit -> bool) -> Task<unit>) =
        duringStartWithTimeoutAsync (TimeSpan.FromMinutes 1.0) waits sqlState databaseState (fun start publish wentOn _ _ -> act start publish wentOn)

    /// Checks that a start failed because the named dependency exited, and went no further. A start that still waits times out.
    let assertFailedAsync (exiting: string) (start: Task) (wentOn: unit -> bool) =
        task {
            let! error = Assert.ThrowsAsync<DistributedApplicationException>(fun () -> start.WaitAsync(TimeSpan.FromSeconds 30.0))
            // The quotes matter: "operations" alone is also the beginning of "operations-sql".
            Assert.That(error.Message, Does.Contain($"'{exiting}'"), "The failure must name the dependency that exited.")
            Assert.That(wentOn (), Is.False, "The start must not go on after a dependency exited.")
        }

    /// The report should name the unhealthy dependency beside Grace.Server, even when another container is unhealthy.
    [<TestCase("Starting")>]
    [<TestCase("Waiting")>]
    member _.ReportNamesTheRunningUnhealthyDependency(state: string) =
        let server = ContainerResource("grace-server")
        let sql = ContainerResource("operations-sql")
        server.Annotations.Add(WaitAnnotation(sql, WaitType.WaitUntilHealthy))

        let starting = snapshot state Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy

        let states = Map.ofList [ server.Name, starting; sql.Name, unhealthy; "unrelated", unhealthy ]

        let report = AspireTestHost.describeStartingResource states server

        Assert.That(report, Does.Contain("Health dependency [operations-sql] is Running/Unhealthy"))
        Assert.That(report, Does.Not.Contain("unrelated"))

    /// A healthy, exited or missing dependency doesn't explain this wait. Neither does a wait for start alone.
    [<Test>]
    member _.ReportOnlyNamesAnOutstandingHealthDependency() =
        let server = ContainerResource("grace-server")
        let sql = ContainerResource("operations-sql")
        server.Annotations.Add(WaitAnnotation(sql, WaitType.WaitUntilHealthy))
        server.Annotations.Add(WaitAnnotation(ContainerResource("redis"), WaitType.WaitUntilStarted))

        let starting = snapshot KnownResourceStates.Starting Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy

        let states = Map.ofList [ server.Name, starting; "redis", unhealthy ]

        for current in
            [
                states
                states.Add(sql.Name, healthy)
                states.Add(sql.Name, exited)
                states.Add(sql.Name, unhealthy).Add(server.Name, healthy)
            ] do
            Assert.That(AspireTestHost.describeStartingResource current server, Does.Not.Contain("Health dependency"))

    /// A dependency that exits while it is running but not yet healthy fails the start.
    [<TestCase("operations-sql")>]
    [<TestCase("operations")>]
    member _.AnExitBeforeHealthyFailsTheStart(exiting: string) =
        let sqlState = if exiting = "operations-sql" then unhealthy else healthy

        duringStartAsync true sqlState unhealthy (fun start publish wentOn ->
            task {
                Assert.That(start.IsCompleted, Is.False, "The start must wait for a dependency that isn't healthy yet.")
                do! publish exiting exited
                do! assertFailedAsync exiting start wentOn
            })

    /// A dependency that had already exited fails the start too. Both have exited here, and SQL Server is checked first.
    [<Test>]
    member _.AnEarlierExitFailsTheStart() = duringStartAsync true exited exited (fun start _ wentOn -> assertFailedAsync "operations-sql" start wentOn)

    /// A slow start can still succeed after repeated unhealthy reports. It must wait for both dependencies.
    [<Test>]
    member _.TheStartGoesOnOnceEveryDependencyIsHealthy() =
        duringStartWithTimeoutAsync (TimeSpan.FromMinutes 1.0) true unhealthy unhealthy (fun start publish wentOn checkTimeout _ ->
            task {
                do! publish "operations-sql" unhealthy
                do! Task.Delay(TimeSpan.FromMilliseconds 50.0)
                Assert.That(start.IsCompleted, Is.False)
                do! publish "operations-sql" healthy
                Assert.That(wentOn (), Is.False, "The database isn't healthy yet.")
                do! publish "operations" healthy
                do! start.WaitAsync(TimeSpan.FromSeconds 30.0)
                checkTimeout ()
                Assert.That(wentOn (), Is.True)
            })

    /// A resource that doesn't wait for SQL Server starts even though SQL Server exited.
    [<Test>]
    member _.AResourceWithoutTheWaitStillStarts() =
        duringStartAsync false exited exited (fun start _ wentOn ->
            task {
                do! start.WaitAsync(TimeSpan.FromSeconds 30.0)
                Assert.That(wentOn (), Is.True)
            })

    /// The deadline must stop the actual wait, identify both resources and survive a later SQL exit.
    [<TestCase("operations-sql", false)>]
    [<TestCase("operations", true)>]
    member _.AnExpiredWaitNeverRetries(dependency: string, lateExit: bool) =
        let sql = if dependency = "operations" then healthy else unhealthy

        duringStartWithTimeoutAsync (TimeSpan.FromSeconds 1.0) true sql unhealthy (fun start publish wentOn checkTimeout notifications ->
            task {
                let! error = Assert.ThrowsAsync<TimeoutException>(fun () -> start.WaitAsync(TimeSpan.FromSeconds 30.0))
                Assert.That(error.Message, Does.Contain("'grace-server'"))
                Assert.That(error.Message, Does.Contain($"'{dependency}'"))
                Assert.That(error.Message, Does.Contain("healthy"))
                Assert.That(wentOn (), Is.False)

                // Aspire can return from StartAsync with just a failed resource, without throwing the handler's error.
                let reported = Assert.Throws<TimeoutException>(fun () -> checkTimeout ())
                Assert.That(reported, Is.SameAs error)

                if lateExit then
                    do! publish "operations-sql" exited

                let mutable attempts = 0

                let attempt () =
                    task {
                        attempts <- attempts + 1
                        return AspireTestHost.raiseServerStartFailure checkTimeout notifications "server failed" (Exception())
                    }

                let! failure = Assert.ThrowsAsync<TimeoutException>(fun () -> AspireTestHost.retryOnceAfterSqlServerExitAsync attempt :> Task)
                Assert.That(failure, Is.SameAs error)
                Assert.That(attempts, Is.EqualTo 1)
            })

    /// The SQL-only host has no Grace.Server wait. A crashed parent may fail the database before the sweep,
    /// a database failure alone must surface, and a second exit must stop after disposing both attempts.
    [<TestCase(true, false)>]
    [<TestCase(true, true)>]
    [<TestCase(false, false)>]
    member _.DirectOperationsStartRetriesOnlyAnExitedSqlServer(crash: bool, repeat: bool) =
        task {
            let mutable attempts = 0
            let mutable disposed = 0
            let mutable sweeps = 0
            let failed = snapshot KnownResourceStates.FailedToStart Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy

            let attempt () =
                task {
                    Assert.That(disposed, Is.EqualTo attempts)
                    attempts <- attempts + 1
                    let failing = attempts = 1 || repeat
                    let parent = if crash && failing then exited else healthy
                    let database = if failing then failed else healthy

                    try
                        do!
                            duringStartWithTimeoutAsync (TimeSpan.FromMinutes 1.0) false parent database (fun start _ _ _ notifications ->
                                task {
                                    use deadline = new Threading.CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                                    do! AspireTestHost.startOperationsAsync notifications (fun () -> start) deadline.Token
                                    sweeps <- sweeps + 1
                                })
                    finally
                        disposed <- disposed + 1
                }

            let mutable failure = None

            try
                do! AspireTestHost.retryOnceAfterSqlServerExitAsync attempt
            with ex ->
                failure <- Some ex

            Assert.That(attempts, Is.EqualTo(if crash then 2 else 1))
            Assert.That(disposed, Is.EqualTo attempts)
            Assert.That(sweeps, Is.EqualTo(if crash && not repeat then 1 else 0))

            if repeat then
                Assert.That(failure.Value, Is.TypeOf<AspireTestHost.SqlServerExitedException>())
                Assert.That(failure.Value.InnerException, Is.TypeOf<DistributedApplicationException>())
            elif not crash then
                Assert.That(failure.Value, Is.TypeOf<DistributedApplicationException>())
            else
                Assert.That(failure.IsNone, Is.True)
        }

    /// A startup error reported after cancellation must survive even if SQL Server has already exited.
    [<Test>]
    member _.DirectOperationsStartPreservesFailureAfterCancellation() =
        duringStartWithTimeoutAsync (TimeSpan.FromMinutes 1.0) false exited unhealthy (fun start _ _ _ notifications ->
            task {
                do! start
                let failure = DistributedApplicationException("Startup failed after cancellation.")
                let cancelled = Threading.CancellationToken(true)

                let! reported =
                    Assert.ThrowsAsync<DistributedApplicationException>(fun () ->
                        AspireTestHost.startOperationsAsync notifications (fun () -> Task.FromException failure) cancelled :> Task)

                Assert.That(reported, Is.SameAs failure)
            })

    /// An observed exit during the wait still reaches the existing retry. Each attempt gets a fresh guard.
    [<Test>]
    member _.AnExitBeforeTheDeadlineStillRetriesOnce() =
        task {
            let mutable attempts = 0

            let attempt () =
                task {
                    attempts <- attempts + 1

                    do!
                        duringStartWithTimeoutAsync (TimeSpan.FromMinutes 1.0) true unhealthy unhealthy (fun start publish wentOn checkTimeout notifications ->
                            task {
                                do! publish "operations-sql" exited
                                do! assertFailedAsync "operations-sql" start wentOn
                                AspireTestHost.raiseServerStartFailure checkTimeout notifications "server failed" (Exception())
                            })

                    return failwith "The exit did not fail startup."
                }

            let! _ = Assert.ThrowsAsync<AspireTestHost.SqlServerExitedException>(fun () -> AspireTestHost.retryOnceAfterSqlServerExitAsync attempt :> Task)
            Assert.That(attempts, Is.EqualTo 2)
        }

/// Covers the logs a failed hosted start puts in its report. Real processes that only print a file or wait stand in for the
/// Docker CLI, and the server log is a file this test writes. Nothing calls Docker, Aspire or Grace.Server.
///
/// Ways this can fail:
/// - a container's log is larger than the process pipe, on stdout, stderr or both, and is reported as a timeout;
/// - a container that wrote only to stderr is reported as empty, or its stderr skips the redaction;
/// - another run's container logs are collected;
/// - a command that hangs outlives its time limit, or leaves its child process running;
/// - a command exits but leaves a child that holds its output open, and that child is neither stopped nor reported;
/// - a server log that is still open for writing, or can't be read at all, is reported as if there were none;
/// - the log tail isn't limited to its last 50 lines;
/// - the readiness timeout is reported twice, or replaces the last answer from Grace.Server.
[<TestFixture>]
type StartupFailureLogTests() =

    let mutable root = String.Empty

    let runId = "synthetic-run"

    /// Runs one shell command line through the helper that runs the Docker CLI.
    let runShellAsync (windows: string) (unix: string) (limit: TimeSpan) =
        if OperatingSystem.IsWindows() then
            // /d skips the user's AutoRun commands.
            AspireTestHost.runProcessAsync (Path.Combine(Environment.SystemDirectory, "cmd.exe")) $"/d /s /c \"{windows}\"" limit
        else
            AspireTestHost.runProcessAsync "/bin/sh" $"-c \"{unix}\"" limit

    /// Prints files the way `docker logs` prints a container's output: one to stdout, then one to stderr.
    let printAsync (stdOut: string) (stdErr: string) limit =
        runShellAsync $"type \"{stdOut}\" & type \"{stdErr}\" 1>&2" $"cat '{stdOut}'; cat '{stdErr}' 1>&2" limit

    /// Writes a file under this test's folder and returns its path.
    let write name (lines: string seq) =
        let path = Path.Combine(root, name)
        File.WriteAllLines(path, lines)
        path

    /// Names `count` lines. Each is about 1,000 characters long, so 200 of them are larger than any process pipe.
    let longLines (label: string) count =
        let padding = String('x', 1000)
        List.init count (fun index -> $"{label} line {index + 1} {padding}")

    /// Describes this run's one container from a stand-in for the Docker CLI that also lists another run's container.
    let describeContainerAsync stdOut stdErr =
        let commands = ResizeArray<string>()

        let runDockerAsync (arguments: string) limit =
            commands.Add arguments

            if arguments.StartsWith("ps ", StringComparison.Ordinal) then
                Task.FromResult<AspireTestHost.ProcessResult>
                    { ExitCode = Some 0; StdOut = $"id-own redis-{runId}\nid-other redis-another-run\n"; StdErr = ""; TimedOut = false; Error = None }
            else
                printAsync stdOut stdErr limit

        task {
            let! report = AspireTestHost.describeDockerContainersAsync runDockerAsync (Some runId)

            Assert.That(commands |> Seq.tail |> Seq.toList, Is.EqualTo<string list> [ "logs --tail 200 id-own" ])
            return report
        }

    /// Opens a log the way Grace.Server does: others may read it, but not write to it.
    let openServerLog share =
        let path = Path.Combine(root, "grace-server.log")
        new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, share))

    /// Reports whether the child that a test started has gone. On Windows it kept `held` open. Elsewhere `held` names it.
    let childStopped (held: string) =
        if OperatingSystem.IsWindows() then
            try
                use _ = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None)
                true
            with :? IOException ->
                false
        else
            try
                use child = Diagnostics.Process.GetProcessById(int (File.ReadAllText held))
                child.HasExited
            with :? ArgumentException ->
                true

    /// Creates this test's folder.
    [<SetUp>]
    member _.CreateRoot() = root <- Directory.CreateTempSubdirectory("grace-startup-logs-").FullName

    /// Deletes this test's folder. This fails on Windows if a process the test started still has a file open there.
    [<TearDown>]
    member _.DeleteRoot() = Directory.Delete(root, true)

    /// Verifies that every line of a container's output is reported when it is larger than the process pipe.
    [<TestCase(200, 0)>]
    [<TestCase(0, 200)>]
    [<TestCase(100, 100)>]
    member _.ContainerOutputLargerThanThePipeIsReported(stdOutLines: int, stdErrLines: int) =
        task {
            let expected = longLines "stdout" stdOutLines @ longLines "stderr" stdErrLines

            let stdOut = write "stdout.txt" (List.take stdOutLines expected)
            let stdErr = write "stderr.txt" (List.skip stdOutLines expected)
            let! report = describeContainerAsync stdOut stdErr

            let reported =
                report.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.filter (fun line -> line.EndsWith("xxx", StringComparison.Ordinal))

            Assert.That(report, Does.Not.Contain("timed out"))
            Assert.That(reported, Is.EqualTo(List.toArray expected))
        }

    /// Verifies that a container that wrote nothing is still reported as empty.
    [<Test>]
    member _.AContainerWithoutOutputIsReportedAsEmpty() =
        task {
            let! report = describeContainerAsync (write "stdout.txt" []) (write "stderr.txt" [])
            Assert.That(report, Does.EndWith($"Docker logs (redis-{runId}): <empty>"))
        }

    /// Verifies that a command that hangs is stopped at its time limit, together with the child process it started.
    [<Test>]
    member _.AHungCommandAndItsChildAreStopped() =
        task {
            let held = Path.Combine(root, "held.txt")
            let timer = Diagnostics.Stopwatch.StartNew()

            // The child would run for 30 seconds. On Windows it keeps the file open. Elsewhere the file names its process.
            let! result = runShellAsync $"ping -n 31 127.0.0.1 > \"{held}\"" $"sleep 30 & echo $! > '{held}'; wait" (TimeSpan.FromSeconds 2.0)

            Assert.That(result.TimedOut, Is.True)
            Assert.That(result.ExitCode, Is.EqualTo<int option> None)
            Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds 20.0))
            Assert.That(File.Exists held, Is.True, "The child never started.")

            Assert.That(Func<bool>(fun () -> childStopped held), Is.True.After(5000, 100), "The child is still running.")
        }

    /// Verifies what happens to a child whose parent has already exited, so nothing can find it through its parent. Windows
    /// stops it with the command. Elsewhere it can't be stopped safely, so the report says it is there and it ends by itself.
    [<Test>]
    member _.AChildThatOutlivesItsParentIsStoppedOrReported() =
        task {
            let held = Path.Combine(root, "held.txt")
            let timer = Diagnostics.Stopwatch.StartNew()

            // On Windows .NET still finds the direct child of a process that exited, so a second shell comes between them.
            let runDockerAsync (_: string) (_: TimeSpan) =
                runShellAsync $"cmd /d /c start /b ping -n 31 127.0.0.1 > \"{held}\"" $"sleep 12 & echo $! > '{held}'" (TimeSpan.FromSeconds 2.0)

            let! report = AspireTestHost.describeDockerContainersAsync runDockerAsync (Some runId)

            Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds 11.0), "The child held up the report.")
            Assert.That(File.Exists held, Is.True, "The child never started.")

            if OperatingSystem.IsWindows() then
                Assert.That(report, Is.EqualTo "Docker ps timed out.")
                Assert.That(Func<bool>(fun () -> childStopped held), Is.True.After(2000, 100), "The child is still running.")
            else
                Assert.That(report, Is.EqualTo "Docker ps timed out. A process it started still has its output open.")
                Assert.That(Func<bool>(fun () -> childStopped held), Is.True.After(15000, 100), "The child did not end by itself.")
        }

    /// Verifies that the end of a server log is read while the server still has it open, and that only its last 50 lines are.
    [<Test>]
    member _.AnOpenServerLogIsReported() =
        use log = openServerLog FileShare.Read

        for index in 1..60 do
            log.WriteLine $"server line {index}."

        log.Flush()

        let tail =
            AspireTestHost.FixtureDiagnostics.tryGetLatestLogTail root
            |> Option.defaultValue String.Empty

        let lines = tail.Split(Environment.NewLine) |> Array.skip 1 |> Array.toList

        Assert.That(tail, Does.StartWith("Latest Grace.Server log: "))
        Assert.That(lines, Is.EqualTo(List.init 50 (fun index -> $"server line {index + 11}.")))

    /// Verifies that a log file that can't be read is reported, rather than reported as missing.
    [<Test>]
    member _.AnUnreadableServerLogIsNotReportedAsMissing() =
        use _ = openServerLog FileShare.None

        Assert.That(AspireTestHost.FixtureDiagnostics.tryGetLatestLogTail root, Is.EqualTo(Some "The latest Grace.Server log could not be read (IOException)."))

    /// Verifies that a readiness failure gives the timeout once with Grace.Server's last answer, then the open server log
    /// and the container's stderr without their secrets. The last request is refused or is still waiting at the deadline.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.AReadinessTimeoutKeepsTheLastAnswerAndTheRedactedLogs(lastRequestHangs: bool) =
        task {
            let accountKey = "synthetic-account-key"
            use log = openServerLog FileShare.Read
            log.WriteLine $"server could not use {accountKey}"
            log.Flush()

            let env =
                Map.ofList
                    [
                        Constants.EnvironmentVariables.GraceLogDirectory, root
                        Constants.EnvironmentVariables.AzureStorageConnectionString, $"AccountName=grace;AccountKey={accountKey}"
                    ]

            let stdErr =
                write
                    "stderr.txt"
                    [
                        $"container could not use {accountKey}"
                        "login failed with Password=synthetic-password"
                    ]

            let sources: AspireTestHost.FixtureDiagnostics.HttpReadinessFailureSources =
                {
                    DescribeState = fun () -> "State=Running"
                    GetGraceServerLogsAsync = fun () -> Task.FromResult []
                    GetResourceLogSnapshotAsync = fun () -> Task.FromResult "no snapshot"
                    GetDockerDiagnosticsAsync = fun () -> describeContainerAsync (write "stdout.txt" []) stdErr
                }

            let mutable requests = 0

            let handler =
                { new Net.Http.HttpMessageHandler() with
                    override _.SendAsync(_, cancellationToken) =
                        task {
                            if lastRequestHangs && Threading.Interlocked.Increment &requests > 1 then
                                do! Task.Delay(Threading.Timeout.Infinite, cancellationToken)

                            return new Net.Http.HttpResponseMessage(Net.HttpStatusCode.ServiceUnavailable)
                        }
                }

            use client = new Net.Http.HttpClient(handler, BaseAddress = Uri "http://synthetic.invalid/")
            use deadline = new Threading.CancellationTokenSource(TimeSpan.FromSeconds 1.5)

            let wait =
                AspireTestHost.FixtureDiagnostics.waitWithReadinessDiagnosticsAsync
                    (AspireTestHost.FixtureDiagnostics.describeHttpReadinessFailureAsync sources env)
                    (fun () -> AspireTestHost.waitForGraceServerHttpReadyAsync client deadline.Token)

            let! failure = Assert.ThrowsAsync<Exception>(Func<Task>(fun () -> wait :> Task))

            let timeout = "Timed out waiting for Grace.Server HTTP readiness. Last error: Status 503 ServiceUnavailable"

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(failure.InnerException, Is.InstanceOf<TimeoutException>())
                    Assert.That(failure.InnerException.Message, Is.EqualTo timeout)
                    Assert.That(failure.Message, Does.Contain($"Error: {timeout}{Environment.NewLine}Env: "))
                    Assert.That(failure.Message, Does.Contain("server could not use ***"))
                    Assert.That(failure.Message, Does.Contain("container could not use ***"))
                    Assert.That(failure.Message, Does.Contain("login failed with Password=***"))
                    Assert.That(failure.Message, Does.Not.Contain(accountKey))
                    Assert.That(failure.Message, Does.Not.Contain("synthetic-password")))
            )
        }

/// How one synthetic cleanup differs from a plain one.
type CleanupScenario =
    {
        /// Startup failed, instead of a running host being stopped.
        FailedStartup: bool
        /// GRACE_TEST_DOCKER_CLEANUP when the run starts.
        AtStart: string
        /// GRACE_TEST_DOCKER_CLEANUP when the run is cleaned up.
        AtCleanup: string
        /// How Aspire's disposal fails: "throws" at once, "faults" asynchronously, or null when it succeeds.
        DisposeFailure: string
        /// The Docker command that exits 17: "ps", "rm", or null for neither.
        FailingDockerCommand: string
    }

/// Covers GRACE_TEST_DOCKER_CLEANUP and run-folder cleanup through the code that failed startup and normal teardown run.
/// Aspire's application and the run folder are real, but the application wraps a synthetic host, and Docker cleanup and
/// topic calls are only recorded.
[<TestFixture>]
[<NonParallelizable>]
type DockerCleanupOptOutTests() =

    let setting = "GRACE_TEST_DOCKER_CLEANUP"

    /// Every variable the startup code sets before it creates the topic.
    let startupVariables =
        [
            setting
            "GRACE_TESTING"
            "GRACE_TEST_SERVER_CLEANUP"
            "GRACE_TEST_RUN_ID"
            "ASPIRE_RESOURCE_MODE"
            Constants.EnvironmentVariables.GraceAuthOidcAuthority
            Constants.EnvironmentVariables.GraceAuthOidcAudience
            Constants.EnvironmentVariables.GraceAuthOidcCliClientId
            "grace__webhooks__outbound_urls__allow_unsafe_local_development"
        ]

    /// Runs `act`, then restores the named variables and no others.
    let restoringAsync (names: string list) (act: unit -> Task<unit>) =
        task {
            let original = names |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

            try
                do! act ()
            finally
                for name, value in original do
                    Environment.SetEnvironmentVariable(name, value)
        }

    /// Records cleanup calls, marking those made after the run folder was deleted.
    let recorder (runFolder: unit -> string) =
        let calls = ResizeArray<string>()

        calls,
        fun (call: string) ->
            let gone = if IO.Directory.Exists(runFolder ()) then "" else " [folder gone]"
            calls.Add(call + gone)

    /// Runs one cleanup path and returns its calls in order and its failure. It checks that the run folder is deleted,
    /// except when an opted-out run's disposal fails: a container may still use the Azurite data, so all of it must stay.
    let runCleanupAsync (scenario: CleanupScenario) =
        task {
            let mutable failure: exn option = None

            // An application with no resources, built only for the services Aspire's constructor reads and never started.
            use empty = DistributedApplication.CreateBuilder(DistributedApplicationOptions(DisableDashboard = true)).Build()

            use client = new Net.Http.HttpClient()
            let mutable run: TestRun = { Id = ""; RemoveContainersByName = false }

            do!
                restoringAsync [ setting ] (fun () ->
                    task {
                        Environment.SetEnvironmentVariable(setting, scenario.AtStart)
                        run <- AspireTestHost.TestRunResources.startRun ()
                        Environment.SetEnvironmentVariable(setting, scenario.AtCleanup)
                    })

            let started = run
            let runFolder = Program.GetTestRunStateRoot started.Id
            let calls, record = recorder (fun () -> runFolder)

            let host =
                { new Microsoft.Extensions.Hosting.IHost with
                    member _.Services = empty.Services
                    member _.StartAsync _ = Task.CompletedTask
                    member _.StopAsync _ = Task.CompletedTask

                    member _.Dispose() = ()
                  interface IAsyncDisposable with
                      member _.DisposeAsync() =
                          record "dispose"

                          match scenario.DisposeFailure with
                          | "throws" -> invalidOp "dispose failed"
                          | "faults" ->
                              ValueTask(
                                  task {
                                      do! Task.Yield()
                                      return invalidOp "dispose failed"
                                  }
                                  :> Task
                              )
                          | _ -> ValueTask.CompletedTask
                }

            let app = new DistributedApplication(host)

            let operations: AspireTestHost.RunOperations =
                {
                    CreateTopicAsync = fun _ _ _ _ -> Task.FromException<unit>(InvalidOperationException "Cleanup must not create a topic.")
                    RunDockerAsync =
                        fun arguments ->
                            record ("docker " + arguments.Replace(started.Id, "RUN"))
                            let command = arguments.Split(' ')[0]

                            Task.FromResult<AspireTestHost.ProcessResult>(
                                {
                                    ExitCode = Some(if command = scenario.FailingDockerCommand then 17 else 0)
                                    StdOut = $"redis-{started.Id}\nredis-another-run\n"
                                    StdErr = ""
                                    TimedOut = false
                                    Error = None
                                }
                            )
                    DeleteTopicAsync = fun connection topic -> task { record $"topic {connection}/{topic}" }
                }

            let state: TestHostState =
                {
                    App = app
                    Client = client
                    GraceServerBaseAddress = ""
                    CosmosConnectionString = ""
                    CosmosDatabaseName = ""
                    CosmosContainerName = ""
                    ServiceBusConnectionString = "synthetic"
                    ServiceBusTopic = "run-topic"
                    ServiceBusServerSubscription = ""
                    ServiceBusTestSubscription = ""
                    Run = Some started
                }

            try
                let azuriteData = IO.Path.Combine(runFolder, "azurite", "blob")

                IO.Directory.CreateDirectory(IO.Path.GetDirectoryName azuriteData) |> ignore

                IO.File.WriteAllText(azuriteData, "run data")

                do!
                    restoringAsync [ setting ] (fun () ->
                        task {
                            Environment.SetEnvironmentVariable(setting, scenario.AtCleanup)

                            try
                                if scenario.FailedStartup then
                                    let! _ =
                                        AspireTestHost.failStartupAsync
                                            operations
                                            started
                                            (Some app)
                                            (Some("synthetic", "run-topic"))
                                            (InvalidOperationException "startup failed")

                                    ()
                                else
                                    do! AspireTestHost.stopWithOperationsAsync operations state
                            with ex ->
                                failure <- Some ex
                        })

                if scenario.AtStart = "0" && not (isNull scenario.DisposeFailure) then
                    Assert.That(IO.File.Exists azuriteData, Is.True, "Azurite data must stay after an unconfirmed disposal.")
                    Assert.That(IO.File.ReadAllText azuriteData, Is.EqualTo("run data"))
                else
                    Assert.That(IO.Directory.Exists runFolder, Is.False, "The run folder must be deleted.")
            finally
                if IO.Directory.Exists runFolder then
                    IO.Directory.Delete(runFolder, true)

            return String.Join("|", calls), failure
        }

    /// Checks that cleanup reported exactly the failures the scenario caused, with a startup failure first.
    let assertFailures (scenario: CleanupScenario) (failure: exn option) =
        /// Lists the innermost failures in the order they were reported.
        let rec leaves (error: exn) =
            match error with
            | :? AggregateException as aggregate -> aggregate.InnerExceptions |> Seq.collect leaves |> Seq.toList
            | error -> [ error.Message ]

        let expected =
            [
                if scenario.FailedStartup then
                    "startup failed"
                if not (isNull scenario.DisposeFailure) then
                    "dispose failed"
                match scenario.FailingDockerCommand with
                | "ps" -> "Docker cleanup list exited with 17"
                | "rm" -> "Docker cleanup (redis-"
                | _ -> ()
            ]

        let actual = failure |> Option.map leaves |> Option.defaultValue []

        Assert.That(actual.Length, Is.EqualTo(expected.Length), String.Join("; ", actual))

        for reported, start in List.zip actual expected do
            Assert.That(reported, Does.StartWith(start))

    /// Records which attempt made each call. Calls made after that attempt's run folder was deleted are marked.
    let attemptLog () =
        let runs = ResizeArray<string>()
        let calls = ResizeArray<string>()

        /// Registers an attempt's run, creates its folder with some Azurite data, and returns the attempt's number.
        let start (runId: string) =
            if not (runs.Contains runId) then
                runs.Add runId

            let azurite = IO.Path.Combine(Program.GetTestRunStateRoot runId, "azurite")
            IO.Directory.CreateDirectory azurite |> ignore
            IO.File.WriteAllText(IO.Path.Combine(azurite, "blob"), "run data")
            runs.IndexOf runId + 1

        /// Records one attempt's call.
        let record (attempt: int) (call: string) =
            let gone =
                if IO.Directory.Exists(Program.GetTestRunStateRoot runs[attempt - 1]) then
                    ""
                else
                    " [folder gone]"

            calls.Add($"{call} {attempt}{gone}")

        runs, calls, start, record

    /// Deletes any run folder that a failed check left behind.
    let deleteRunFolders (runs: string seq) =
        for runId in runs do
            let folder = Program.GetTestRunStateRoot runId

            if IO.Directory.Exists folder then
                IO.Directory.Delete(folder, true)

    /// Runs the real startup code with synthetic topic calls. `createTopic` gets the attempt number and always fails, so no
    /// attempt builds the AppHost. Returns the calls and the failure.
    let runStartupAsync (atStart: string) (createTopic: int -> (unit -> unit) -> exn) (deleteTopic: int -> unit) =
        task {
            let runs, calls, start, record = attemptLog ()
            let topics = Dictionary<string, int>()
            let mutable failure: exn option = None

            let operations: AspireTestHost.RunOperations =
                {
                    CreateTopicAsync =
                        fun _ topic _ acquired ->
                            let attempt = start (Environment.GetEnvironmentVariable "GRACE_TEST_RUN_ID")
                            topics.Add(topic, attempt)
                            record attempt "create topic"
                            Task.FromException<unit>(createTopic attempt acquired)
                    RunDockerAsync = fun _ -> Task.FromException<AspireTestHost.ProcessResult>(InvalidOperationException "Docker must not run.")
                    DeleteTopicAsync =
                        fun _ topic ->
                            task {
                                record topics[topic] "delete topic"
                                deleteTopic topics[topic]
                            }
                }

            try
                do!
                    restoringAsync
                        ("GRACE_TEST_OPERATIONS_SQL_CONTAINER"
                         :: "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
                         :: startupVariables)
                        (fun () ->
                            task {
                                Environment.SetEnvironmentVariable(setting, atStart)
                                Environment.SetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONTAINER", "1")

                                Environment.SetEnvironmentVariable(
                                    "GRACE_TEST_SERVICEBUS_CONNECTION_STRING",
                                    "Endpoint=sb://grace-1366-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=ZmFrZQ=="
                                )

                                try
                                    let! _ = AspireTestHost.startNewHostWithOperationsAsync operations false ""
                                    ()
                                with ex ->
                                    failure <- Some ex
                            })
            finally
                deleteRunFolders runs

            return String.Join("|", calls), failure
        }

    /// Runs the retry over attempts that each get a synthetic application and fail as if SQL Server had exited. Attempt n
    /// starts with `choices[n - 1]` as GRACE_TEST_DOCKER_CLEANUP, which changes before that attempt is cleaned up.
    /// `failingStep` names the first attempt's cleanup step that fails. Returns the calls, the failure, the attempts whose
    /// folders remain, and which attempt's host was returned.
    let runAttemptsAsync (choices: string list) (failingStep: string) (secondStarts: bool) =
        task {
            let runs, calls, start, record = attemptLog ()
            let apps = ResizeArray<DistributedApplication>()
            let mutable failure: exn option = None
            let mutable returned = 0
            let mutable remaining: int list = []

            use empty = DistributedApplication.CreateBuilder(DistributedApplicationOptions(DisableDashboard = true)).Build()

            use client = new Net.Http.HttpClient()

            let attemptAsync () =
                task {
                    let attempt = runs.Count + 1
                    let choice = choices[attempt - 1]
                    Environment.SetEnvironmentVariable(setting, choice)
                    let run = AspireTestHost.TestRunResources.startRun ()
                    Environment.SetEnvironmentVariable(setting, (if choice = "0" then "1" else "0"))
                    start run.Id |> ignore
                    let fails step = attempt = 1 && failingStep = step

                    let host =
                        { new Microsoft.Extensions.Hosting.IHost with
                            member _.Services = empty.Services
                            member _.StartAsync _ = Task.CompletedTask
                            member _.StopAsync _ = Task.CompletedTask
                            member _.Dispose() = ()
                          interface IAsyncDisposable with
                              member _.DisposeAsync() =
                                  record attempt "dispose"

                                  if fails "dispose" then
                                      invalidOp "dispose failed"

                                  ValueTask.CompletedTask
                        }

                    let app = new DistributedApplication(host)
                    apps.Add app

                    let operations: AspireTestHost.RunOperations =
                        {
                            CreateTopicAsync = fun _ _ _ _ -> Task.FromException<unit>(InvalidOperationException "Cleanup must not create a topic.")
                            RunDockerAsync =
                                fun arguments ->
                                    let command = arguments.Split(' ')[0]

                                    if command = "rm" then
                                        Assert.That(arguments, Is.EqualTo($"rm -f redis-{run.Id}"))

                                    record attempt $"docker {command}"
                                    // Docker lists every attempt's container, so removing the wrong one would show.
                                    let names = runs |> Seq.map (fun runId -> $"redis-{runId}")

                                    Task.FromResult<AspireTestHost.ProcessResult>(
                                        {
                                            ExitCode = Some(if fails command then 17 else 0)
                                            StdOut = String.Join("\n", names)
                                            StdErr = ""
                                            TimedOut = false
                                            Error = None
                                        }
                                    )
                            DeleteTopicAsync =
                                fun _ topic ->
                                    task {
                                        record attempt $"delete {topic}"

                                        if fails "topic" then
                                            invalidOp "topic failed"
                                    }
                        }

                    if attempt = 2 && secondStarts then
                        return
                            {
                                App = app
                                Client = client
                                GraceServerBaseAddress = ""
                                CosmosConnectionString = ""
                                CosmosDatabaseName = ""
                                CosmosContainerName = ""
                                ServiceBusConnectionString = ""
                                ServiceBusTopic = ""
                                ServiceBusServerSubscription = ""
                                ServiceBusTestSubscription = ""
                                Run = Some run
                            }
                    else
                        return!
                            AspireTestHost.failStartupAsync
                                operations
                                run
                                (Some app)
                                (Some("synthetic", $"topic-{attempt}"))
                                (AspireTestHost.SqlServerExitedException($"SQL exit {attempt}", null))
                }

            try
                do!
                    restoringAsync [ setting ] (fun () ->
                        task {
                            try
                                let! state = AspireTestHost.retryOnceAfterSqlServerExitAsync attemptAsync
                                returned <- apps.IndexOf state.App + 1
                            with ex ->
                                failure <- Some ex
                        })

                remaining <-
                    [
                        for index in 0 .. runs.Count - 1 do
                            if IO.File.Exists(IO.Path.Combine(Program.GetTestRunStateRoot runs[index], "azurite", "blob")) then
                                index + 1
                    ]
            finally
                deleteRunFolders runs

            return String.Join("|", calls), failure, remaining, returned
        }

    /// Lists what cleaning up one attempt does when nothing in it fails.
    let cleanAttempt (attempt: int) (choice: string) =
        [
            $"dispose {attempt}"
            if choice <> "0" then
                $"docker ps {attempt}"
                $"docker rm {attempt}"
            $"delete topic-{attempt} {attempt} [folder gone]"
        ]

    /// Only a literal 0 turns name-based removal off. Every other value, like a missing one, keeps it on.
    [<TestCase("0", false)>]
    [<TestCase(null, true)>]
    [<TestCase(" ", true)>]
    [<TestCase("1", true)>]
    [<TestCase("true", true)>]
    [<TestCase("false", true)>]
    [<TestCase("no", true)>]
    [<TestCase("00", true)>]
    [<TestCase(" 0", true)>]
    [<TestCase("unknown", true)>]
    member _.OnlyLiteralZeroOptsOut(value: string, removes: bool) =
        restoringAsync [ setting ] (fun () ->
            task {
                Environment.SetEnvironmentVariable(setting, value)

                Assert.That(AspireTestHost.TestRunResources.startRun().RemoveContainersByName, Is.EqualTo(removes))
            })

    /// A run that opted out never calls Docker, even when the setting changes or is cleared before cleanup. It disposes
    /// Aspire, then deletes the run folder only if disposal succeeded, then deletes the topic either way.
    [<Test>]
    member _.OptOutHoldsForTheWholeRun
        ([<Values(true, false)>] failedStartup: bool, [<Values("0", "1", null)>] atCleanup: string, [<Values(null, "throws", "faults")>] disposeFailure: string)
        =
        task {
            let scenario = { FailedStartup = failedStartup; AtStart = "0"; AtCleanup = atCleanup; DisposeFailure = disposeFailure; FailingDockerCommand = null }

            let! calls, failure = runCleanupAsync scenario
            let folder = if isNull disposeFailure then " [folder gone]" else ""
            Assert.That(calls, Is.EqualTo("dispose|topic synthetic/run-topic" + folder))
            assertFailures scenario failure
        }

    /// A run that didn't opt out removes its own containers, and no other run's, even when the setting is 0 by cleanup or
    /// disposal fails, and then deletes its folder.
    [<Test>]
    member _.RemovalStaysOnForTheWholeRun
        (
            [<Values(true, false)>] failedStartup: bool,
            [<Values("1", null, "unknown")>] atStart: string,
            [<Values("0", null)>] atCleanup: string,
            [<Values(null, "throws")>] disposeFailure: string
        ) =
        task {
            let scenario =
                { FailedStartup = failedStartup; AtStart = atStart; AtCleanup = atCleanup; DisposeFailure = disposeFailure; FailingDockerCommand = null }

            let! calls, failure = runCleanupAsync scenario

            Assert.That(calls, Is.EqualTo("dispose|docker ps -a --format \"{{.Names}}\"|docker rm -f redis-RUN|topic synthetic/run-topic [folder gone]"))
            assertFailures scenario failure
        }

    /// A failed Docker command is reported, after any startup failure, and skips neither the run folder nor the topic.
    [<Test>]
    member _.DockerFailureStillDeletesFolderAndTopic([<Values(true, false)>] failedStartup: bool, [<Values("ps", "rm")>] failingCommand: string) =
        task {
            let scenario = { FailedStartup = failedStartup; AtStart = "1"; AtCleanup = "1"; DisposeFailure = null; FailingDockerCommand = failingCommand }
            let! calls, failure = runCleanupAsync scenario
            Assert.That(calls, Does.EndWith("|topic synthetic/run-topic [folder gone]"))
            Assert.That(calls.Contains("docker rm"), Is.EqualTo((failingCommand = "rm")))
            assertFailures scenario failure
        }

    /// Startup that fails after the run folder exists, but before Aspire returns an application, deletes the folder and
    /// any topic it acquired, never calls Docker, and raises the original failure. The startup code itself runs here. Its
    /// synthetic topic creation always fails, so it never builds the AppHost.
    [<Test>]
    member _.StartupFailureBeforeTheAppDeletesItsFolder([<Values("0", null)>] atStart: string, [<Values(true, false)>] topicAcquired: bool) =
        restoringAsync
            ("GRACE_TEST_OPERATIONS_SQL_CONTAINER"
             :: "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
             :: startupVariables)
            (fun () ->
                task {
                    let original = InvalidOperationException "setup failed"
                    let mutable runFolder = ""
                    let calls, record = recorder (fun () -> runFolder)

                    let operations: AspireTestHost.RunOperations =
                        {
                            CreateTopicAsync =
                                fun _ _ _ acquired ->
                                    runFolder <- Program.GetTestRunStateRoot(Environment.GetEnvironmentVariable "GRACE_TEST_RUN_ID")

                                    IO.Directory.CreateDirectory(IO.Path.Combine(runFolder, "azurite")) |> ignore

                                    if topicAcquired then
                                        acquired ()

                                    Task.FromException<unit> original
                            RunDockerAsync =
                                fun arguments ->
                                    record $"docker {arguments}"
                                    Task.FromException<AspireTestHost.ProcessResult>(InvalidOperationException "Docker must not run.")
                            DeleteTopicAsync = fun _ _ -> task { record "topic" }
                        }

                    Environment.SetEnvironmentVariable(setting, atStart)
                    Environment.SetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONTAINER", "1")

                    Environment.SetEnvironmentVariable(
                        "GRACE_TEST_SERVICEBUS_CONNECTION_STRING",
                        "Endpoint=sb://grace-1366-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=ZmFrZQ=="
                    )

                    try
                        let! error =
                            Assert.ThrowsAsync<InvalidOperationException>(fun () -> AspireTestHost.startNewHostWithOperationsAsync operations false "" :> Task)

                        Assert.That(error, Is.SameAs original)
                        Assert.That(IO.Directory.Exists runFolder, Is.False, "The run folder must be deleted.")
                        Assert.That(String.Join("|", calls), Is.EqualTo(if topicAcquired then "topic [folder gone]" else ""))
                    finally
                        if IO.Directory.Exists runFolder then
                            IO.Directory.Delete(runFolder, true)
                })

    /// When SQL Server exits, startup runs exactly once more with a new run and topic, after the first attempt's folder and
    /// topic are gone. An attempt deletes only a topic it acquired itself. The second failure is raised unchanged.
    [<Test>]
    member _.SqlServerExitRetriesOnceWithNewOwnership([<Values("0", null)>] atStart: string, [<Values(true, false)>] secondAcquires: bool) =
        task {
            let exits =
                [
                    for attempt in 1..3 -> AspireTestHost.SqlServerExitedException($"SQL exit {attempt}", null)
                ]

            let! calls, failure =
                runStartupAsync
                    atStart
                    (fun attempt acquired ->
                        if attempt = 1 || secondAcquires then
                            acquired ()

                        exits[attempt - 1])
                    ignore

            let second = if secondAcquires then "|delete topic 2 [folder gone]" else ""

            Assert.That(calls, Is.EqualTo("create topic 1|delete topic 1 [folder gone]|create topic 2" + second))

            Assert.That(failure.Value, Is.SameAs exits[1])
        }

    /// Startup doesn't run again when the first attempt's topic can't be deleted, or when something else failed.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.StartupRunsOnceWhenTopicCleanupFailsOrSqlServerDidNotExit(sqlServerExited: bool) =
        task {
            let original =
                if sqlServerExited then
                    AspireTestHost.SqlServerExitedException("SQL exit", null) :> exn
                else
                    InvalidOperationException "setup failed"

            let! calls, failure =
                runStartupAsync
                    "0"
                    (fun _ acquired ->
                        acquired ()
                        original)
                    (fun _ ->
                        if sqlServerExited then
                            invalidOp "topic failed")

            Assert.That(calls, Is.EqualTo("create topic 1|delete topic 1 [folder gone]"))

            if sqlServerExited then
                let reported = failure.Value :?> AggregateException
                Assert.That(reported.InnerExceptions[0], Is.SameAs original)
                Assert.That(string reported, Does.Contain("topic failed"))
            else
                Assert.That(failure.Value, Is.SameAs original)
        }

    /// Each attempt is cleaned up with its own application, containers, topic and choice. A second attempt that starts is
    /// returned, and nothing of it is cleaned up.
    [<Test>]
    member _.EachAttemptIsCleanedUpWithItsOwnChoice
        ([<Values("0", null)>] first: string, [<Values("0", null)>] second: string, [<Values(true, false)>] secondStarts: bool)
        =
        task {
            let! calls, failure, remaining, returned = runAttemptsAsync [ first; second ] null secondStarts

            let expected = cleanAttempt 1 first @ (if secondStarts then [] else cleanAttempt 2 second)

            Assert.That(calls, Is.EqualTo(String.Join("|", expected)))
            Assert.That(returned, Is.EqualTo(if secondStarts then 2 else 0))
            Assert.That(remaining, Is.EqualTo(if secondStarts then [ 2 ] else []))

            if secondStarts then
                Assert.That(failure.IsNone, Is.True)
            else
                Assert.That(failure.Value, Is.TypeOf<AspireTestHost.SqlServerExitedException>())
                Assert.That(failure.Value.Message, Is.EqualTo("SQL exit 2"))
        }

    /// Any failed cleanup step stops the retry and is reported beside the SQL Server failure. The topic is deleted either
    /// way, and the Azurite data stays only when an opted-out run's disposal failed.
    [<TestCase("0", "dispose", "dispose failed", true)>]
    [<TestCase("0", "topic", "topic failed", false)>]
    [<TestCase(null, "dispose", "dispose failed", false)>]
    [<TestCase(null, "ps", "Docker cleanup list exited with 17", false)>]
    [<TestCase(null, "rm", "exited with 17", false)>]
    [<TestCase(null, "topic", "topic failed", false)>]
    member _.FailedCleanupPreventsTheRetry(choice: string, failingStep: string, message: string, keepsData: bool) =
        task {
            let! calls, failure, remaining, _ = runAttemptsAsync [ choice; choice ] failingStep false
            Assert.That(calls, Does.Not.Contain("dispose 2"))

            Assert.That(calls, Does.EndWith("delete topic-1 1" + (if keepsData then "" else " [folder gone]")))

            Assert.That(remaining, Is.EqualTo(if keepsData then [ 1 ] else []))
            let reported = failure.Value :?> AggregateException
            Assert.That(reported.InnerExceptions[0].Message, Is.EqualTo("SQL exit 1"))
            Assert.That(string reported, Does.Contain(message))
        }

/// Covers how DebugLocal chooses between Operations SQL and local-only mode. The settings and the application are
/// synthetic. Nothing runs the AppHost, starts a resource, or reads the developer's own settings.
[<TestFixture>]
type DebugLocalOperationsSqlTests() =

    /// DebugLocal needs either a connection string or the explicit local-only setting, and refuses both together.
    [<Test>]
    member _.DebugLocalRunsWithoutOperationsSqlOnlyWhenAskedTo() =
        let connection = "Server=dev.invalid;Database=dev"
        let localOnlySetting = Constants.EnvironmentVariables.OperationsSqlLocalOnly
        Assert.That(Program.DebugLocalOperationsConnection(connection, false), Is.EqualTo connection)
        Assert.That(Program.DebugLocalOperationsConnection(null, true), Is.Null)

        for connection, localOnly in [ null, false; " ", false; connection, true ] do
            let error = Assert.Throws<InvalidOperationException>(fun () -> Program.DebugLocalOperationsConnection(connection, localOnly) |> ignore)

            Assert.That(error.Message, Does.Contain localOnlySetting)
            Assert.That(error.Message, Does.Contain Constants.EnvironmentVariables.OperationsSqlConnectionString)
            Assert.That(error.Message, Does.Not.Contain "dev.invalid")

    /// The explicit setting reaches Grace.Server without a connection string or a SQL Server resource. Without it, the
    /// configured database does.
    [<TestCase("true", null, "true")>]
    [<TestCase(null, "Server=dev.invalid;Database=dev", "false")>]
    [<TestCase("false", "Server=dev.invalid;Database=dev", "false")>]
    member _.GraceServerGetsExactlyTheChosenOperationsSqlSettings(localOnly: string, connection: string, expectedLocalOnly: string) =
        task {
            let localOnlySetting = Constants.EnvironmentVariables.OperationsSqlLocalOnly
            let connectionSetting = Constants.EnvironmentVariables.OperationsSqlConnectionString

            let settings = dict [ localOnlySetting, localOnly; connectionSetting, connection ]

            let builder = DistributedApplication.CreateBuilder(DistributedApplicationOptions(DisableDashboard = true))
            let server = builder.AddContainer("grace-server", "synthetic")
            Program.ConfigureLocalOperationsSql(builder, server, false, null, (fun name -> settings[name]))

            let variables = Dictionary<string, obj>()
            let context = EnvironmentCallbackContext(builder.ExecutionContext, server.Resource, variables, System.Threading.CancellationToken.None)

            for annotation in server.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>() do
                do! annotation.Callback.Invoke(context)

            Assert.That(string variables[localOnlySetting], Is.EqualTo expectedLocalOnly)
            Assert.That(variables.ContainsKey connectionSetting, Is.EqualTo(not (isNull connection)))

            if not (isNull connection) then
                Assert.That(string variables[connectionSetting], Is.EqualTo connection)

            Assert.That(builder.Resources |> Seq.map (fun resource -> resource.Name), Is.EqualTo [ "grace-server" ])
        }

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

    /// Model builds create real folders, even though they never start the emulators.
    let localScope = AspireTestHost.TestRunResources.localProcessScope.Value
    let otherScope = "bbbbbbbb"

    /// Names a run's owner.
    let owner scope processId : AspireTestHost.TestRunResources.RunOwner = { ProcessScope = scope; ProcessId = processId }

    /// Names what a run id says about its run.
    let identity owner startedAt : AspireTestHost.TestRunResources.RunIdentity = { Owner = owner; StartedAt = startedAt }
    let now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
    let recently = now

    /// Builds a run id; `fill` picks the GUID, so each run's id differs.
    let runId scope processId (startedAt: DateTimeOffset) (fill: char) =
        AspireTestHost.TestRunResources.newRunId (owner scope processId) startedAt (Guid(String(fill, 32)))

    let liveProcessId = Environment.ProcessId
    let liveRunId = AspireTestHost.TestRunResources.newRunId (owner localScope liveProcessId) recently (Guid.NewGuid())
    let exitedRunId = AspireTestHost.TestRunResources.newRunId (owner localScope liveProcessId) recently (Guid.NewGuid())
    let olderFormatRunId = "33333333333333333333333333333333"

    /// A live run from another process-id space whose process id isn't in use in this one.
    let otherSpaceRunId = runId otherScope 200 recently '4'

    /// A run from another process-id space that started two days ago, such as one from before WSL restarted.
    let staleOtherSpaceRunId = runId otherScope 300 (now.AddDays(-2.0)) '5'

    /// A run older than a day whose process id the OS has since given to a running process.
    let staleReusedProcessIdRunId = runId localScope liveProcessId (now.AddHours(-25.0)) '6'

    /// A run from another process-id space that started exactly a day ago.
    let dayOldOtherSpaceRunId = runId otherScope 400 (now.AddDays(-1.0)) '7'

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
        @ [ "redis"; "azurite"; "redis-cache"; "tunnel-proxy-b36a24e1" ]

    /// The container ports of the emulators that DebugLocal publishes on fixed host ports.
    let emulatorTargetPorts = set [ 6379; 10000; 10001; 10002; 8081; 1234; 5672; 5300 ]

    /// Builds the AppHost model, without starting it, from the given arguments under the given environment, and reads it
    /// with `read`.
    let readAppHostModelWithArgsAsync (args: string array) (environment: (string * string) list) (read: IDistributedApplicationTestingBuilder -> 'T) =
        task {
            // Model-only tests never need a developer's database or credentials, or inherit their local-only setting.
            let environment =
                [
                    Constants.EnvironmentVariables.OperationsSqlConnectionString, "Server=dev.invalid;Database=dev"
                    Constants.EnvironmentVariables.OperationsSqlLocalOnly, "false"
                    "GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING", "Server=test.invalid;Database=tests"
                    "GRACE_TEST_OPERATIONS_SQL_CONTAINER", null
                ]
                @ environment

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

                Grace.CLI.Tests.TestUserDirectory.requireRedirect ()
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
                    resource.Name.Replace("-" + liveRunId, String.Empty) + "/" + endpoint.Name,
                    (if endpoint.Port.HasValue then Some endpoint.Port.Value else None)))
            |> Map.ofSeq)

    /// Returns each Grace.Server and Grace.Cache resource's endpoints as (name, target port), by resource name.
    let serverAndCacheEndpointsAsync (environment: (string * string) list) =
        readAppHostModelAsync environment (fun builder ->
            builder.Resources
            |> Seq.filter (fun resource -> resource.Name = "grace-server" || resource.Name = "grace-cache")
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
                        resource.Annotations.OfType<EnvironmentCallbackAnnotation>() |> Seq.toList,
                        resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>() |> Seq.toList)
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
                        with error ->
                            failures.Add(error.GetType().Name)

                    let arguments = List<obj>()
                    let argumentContext = CommandLineArgsCallbackContext(arguments, resource, cancellation.Token)

                    for annotation in argumentCallbacks do
                        try
                            annotation.Callback.Invoke(argumentContext) |> ignore
                        with error ->
                            failures.Add(error.GetType().Name)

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
                    let resource = builder.Resources |> Seq.find (fun resource -> resource.Name = resourceName)

                    builder.ExecutionContext, resource, resource.Annotations.OfType<EnvironmentCallbackAnnotation>() |> Seq.toList)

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
    let graceServerDebugLocalEndpoints = [ "http", Some 5000; "https", Some 5001 ]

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
        Map.ofList
            [
                "redis/tcp", Some 6379
                "azurite/blob", Some 10000
                "azurite/queue", Some 10001
                "azurite/table", Some 10002
                "cosmos/emulator", Some 8081
                "cosmos/data-explorer", Some 1234
            ]

    /// The Orleans port settings Grace.Server reads.
    let orleansPortSettings =
        [
            Constants.EnvironmentVariables.OrleansSiloPort
            Constants.EnvironmentVariables.OrleansGatewayPort
        ]

    /// Reads a launch's Orleans ports as (silo, gateway).
    let orleansPortsOf (launch: Map<string, string option>) =
        launch[Constants.EnvironmentVariables.OrleansSiloPort] |> Option.map int, launch[Constants.EnvironmentVariables.OrleansGatewayPort] |> Option.map int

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

                if
                    [ 0 .. pairCount - 1 ]
                    |> List.forall (fun pair -> isUnused (pool.SiloPortBase + pair) && isUnused (pool.GatewayPortBase + pair))
                then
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

        if not (readiness.Wait(TimeSpan.FromSeconds 30.0)) || readiness.Result <> "held" then
            if not holder.HasExited then
                holder.Kill()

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
    let boundPort (socket: System.Net.Sockets.Socket) = (socket.LocalEndPoint :?> System.Net.IPEndPoint).Port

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


    /// Asks the isolated DebugLocal launcher for the plan it would start from `worktreeRoot`, without starting it. The
    /// launcher gets the test run's temporary profile, so its paths match the AppHost's.
    let isolatedLaunchPlanAsync (worktreeRoot: string) =
        task {
            let root = repositoryRoot ()
            let modulePath = System.IO.Path.Combine(root, "scripts", "DebugLocalIsolation.psm1")

            let launchSettings = System.IO.Path.Combine(root, "src", "Grace.Aspire.AppHost", "Properties", "launchSettings.json")

            let profile = System.IO.Path.GetDirectoryName(Grace.Shared.Client.UserConfiguration.getUserGraceDirectory ())

            let command =
                $"Import-Module '{modulePath}' -Force; New-IsolatedDebugLocalPlan -RepoRoot '{worktreeRoot}' -LaunchSettingsPath '{launchSettings}' -UserProfile '{profile}' | ConvertTo-Json -Depth 6 -Compress"

            let startInfo = System.Diagnostics.ProcessStartInfo("pwsh")

            for argument in [ "-NoProfile"; "-NonInteractive"; "-Command"; command ] do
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
                        element.GetProperty("ContainerNames").EnumerateArray()
                        |> Seq.map (fun name -> name.GetString())
                        |> Seq.toList
                    AddressFile = paths.GetProperty("AddressFile").GetString()
                    AzuriteData = paths.GetProperty("AzuriteData").GetString()
                    LogDirectory = paths.GetProperty("LogDirectory").GetString()
                    ServiceBusTopic = element.GetProperty("ServiceBusTopic").GetString()
                    Marker =
                        element.GetProperty("AppHostArgs").EnumerateArray()
                        |> Seq.last
                        |> fun argument -> argument.GetString()
                    Environment =
                        element.GetProperty("Environment").EnumerateObject()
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
                + parameter.GetValueAsync(System.Threading.CancellationToken.None).AsTask().Result
            with _ ->
                parameter.ValueExpression
        | :? ReferenceExpression as expression ->
            expression.ValueExpression
            + " "
            + String.Join(
                " ",
                expression.ValueProviders
                |> Seq.map (fun provider -> describeSettingValue (box provider))
            )
        | other -> string other

    /// Delete only the unique model directories created by this fixture.
    [<OneTimeTearDown>]
    member _.CleanModelDirectories() =
        TestRunFolders.remove liveRunId
        TestRunFolders.remove exitedRunId

    /// A run's teardown removes its own emulators and leaves every other run's, and DebugLocal's, in place.
    [<Test>]
    member _.TeardownRemovesOnlyTheRunsOwnContainers() =
        Assert.That(AspireTestHost.TestRunResources.ownedBy liveRunId dockerContainers, Is.EqualTo(containersFor liveRunId))

    /// A run id names its test host's process id, process-id space, and start time; any other shape names no run.
    [<Test>]
    member _.RunIdNamesItsOwnerAndStartTime() =
        let noRun: AspireTestHost.TestRunResources.RunIdentity option = None

        /// The run id format before the start time was added.
        let withoutStartTime = $"{liveProcessId}-{localScope}-1111111111111111"

        Assert.Multiple(
            Action(fun () ->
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

    /// Each run id identifies the test host that created it.
    [<Test>]
    member _.ThisTestHostOwnsTheRunsItStarts() =
        let current = AspireTestHost.TestRunResources.currentOwner ()
        let startedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())

        let parsed =
            AspireTestHost.TestRunResources.newRunId current startedAt (Guid.NewGuid())
            |> AspireTestHost.TestRunResources.tryIdentity

        Assert.Multiple(
            Action(fun () ->
                Assert.That(current.ProcessScope, Does.Match("^[0-9a-f]{8}$"))
                Assert.That(parsed, Is.EqualTo(Some(identity current startedAt)))

                Assert.That(current.ProcessId, Is.EqualTo(Environment.ProcessId)))
        )

    /// DebugLocal also sets GRACE_TESTING. Only a hosted run selects the test setting.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.LocalServerUsesThisRunsOperationsDatabase(hosted: bool) =
        task {
            let key = Constants.EnvironmentVariables.OperationsSqlConnectionString

            let environment =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", (if hosted then liveRunId else null)
                    "GRACE_TEST_FIXED_PORTS", (if hosted then null else "1")
                    "ASPIRE_RESOURCE_MODE", "Local"
                    "GRACE_TEST_OPERATIONS_SQL_CONTAINER", (if hosted then null else "1")
                ]

            let! settings = graceServerLaunchEnvironmentAsync environment [ key ]

            let expected =
                if hosted then
                    "Server=test.invalid;Database=tests"
                else
                    "Server=dev.invalid;Database=dev"

            Assert.That((settings[key] = Some expected), Is.True, "Wrong Operations SQL target")
            let! names, _ = containerNamesAndHostPortsAsync [||] environment

            Assert.That(names |> List.exists (fun name -> name.StartsWith("operations-sql")), Is.False)
        }

    /// A developer's own local-only setting must not turn off storage history in a hosted run.
    [<Test>]
    member _.HostedRunsIgnoreTheLocalOnlySetting() =
        task {
            let connection = Constants.EnvironmentVariables.OperationsSqlConnectionString
            let localOnly = Constants.EnvironmentVariables.OperationsSqlLocalOnly

            let environment =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", liveRunId
                    "ASPIRE_RESOURCE_MODE", "Local"
                    localOnly, "true"
                ]

            let! settings = graceServerLaunchEnvironmentAsync environment [ connection; localOnly ]
            Assert.That((settings[connection] = Some "Server=test.invalid;Database=tests"), Is.True, "Wrong Operations SQL database")
            Assert.That((settings[localOnly] = Some "false"), Is.True, "The hosted server got the developer's local-only setting")
        }

    /// Missing test configuration must never send hosted writes to the developer's database.
    [<Test>]
    member _.HostedSqlNeverFallsBackToDebugLocal() =
        task {
            let environment =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", liveRunId
                    "ASPIRE_RESOURCE_MODE", "Local"
                    "GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING", null
                ]

            let! failure =
                task {
                    try
                        do! readAppHostModelAsync environment (fun _ -> ())
                        return None
                    with ex ->
                        return Some ex
                }

            Assert.That(failure.IsSome, Is.True, "Hosted startup accepted a missing test SQL setting")

            // The hosted harness checks the same setting before it can create a Service Bus topic.
            let original = Environment.GetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING")
            let mode = Environment.GetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONTAINER")

            try
                Environment.SetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING", null)
                Environment.SetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONTAINER", null)
                let error = Assert.Throws<InvalidOperationException>(fun () -> Program.HostedOperationsConnection() |> ignore)
                Assert.That(error.Message, Does.Contain("GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING"))
            finally
                Environment.SetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING", original)
                Environment.SetEnvironmentVariable("GRACE_TEST_OPERATIONS_SQL_CONTAINER", mode)
        }

    /// A test run lets Aspire choose every emulator's host port, so it can't collide with another run or DebugLocal.
    [<Test>]
    member _.TestRunEmulatorsUseAspireAssignedHostPorts() =
        task {
            let! hostPorts =
                emulatorHostPortsAsync
                    [
                        "GRACE_TESTING", "1"
                        "GRACE_TEST_RUN_ID", liveRunId
                        "GRACE_TEST_FIXED_PORTS", null
                        "ASPIRE_RESOURCE_MODE", "Local"
                    ]

            Assert.That(hostPorts, Is.EqualTo(debugLocalHostPorts |> Map.map (fun _ _ -> (None: int option))))
        }

    /// GRACE_TEST_FIXED_PORTS keeps DebugLocal's fixed host ports for a test run started by hand.
    [<Test>]
    member _.FixedTestPortsKeepTheDebugLocalHostPorts() =
        task {
            let! hostPorts =
                emulatorHostPortsAsync
                    [
                        "GRACE_TESTING", "1"
                        "GRACE_TEST_RUN_ID", liveRunId
                        "GRACE_TEST_FIXED_PORTS", "1"
                        "ASPIRE_RESOURCE_MODE", "Local"
                    ]

            Assert.That(hostPorts, Is.EqualTo(debugLocalHostPorts))
        }

    /// DebugLocal, which is not a test run, keeps every emulator on its fixed host port.
    [<Test>]
    member _.DebugLocalKeepsItsFixedHostPorts() =
        task {
            let! hostPorts =
                emulatorHostPortsAsync
                    [
                        "GRACE_TESTING", null
                        "GRACE_TEST_RUN_ID", null
                        "GRACE_TEST_FIXED_PORTS", null
                        "ASPIRE_RESOURCE_MODE", "Local"
                    ]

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

            if System.IO.File.Exists addressFile then
                System.IO.File.Delete addressFile

            let! model = serverAndCacheEndpointsAsync hostedRun

            let! launch = graceServerLaunchEnvironmentAsync hostedRun [ "ASPNETCORE_URLS"; Constants.EnvironmentVariables.GraceListenAddressFile ]

            let noEndpoints: (string * int option) list = []

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(model, Is.EqualTo(Map.ofList [ "grace-server", noEndpoints ]))

                    Assert.That(
                        launch,
                        Is.EqualTo(
                            Map.ofList
                                [
                                    "ASPNETCORE_URLS", Some "http://127.0.0.1:0"
                                    Constants.EnvironmentVariables.GraceListenAddressFile, Some addressFile
                                ]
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
                serverAndCacheEndpointsAsync
                    [
                        "GRACE_TESTING", "1"
                        "GRACE_TEST_RUN_ID", liveRunId
                        "GRACE_TEST_FIXED_PORTS", "1"
                        "ASPIRE_RESOURCE_MODE", "Local"
                    ]

            Assert.Multiple(
                Action(fun () ->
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
                Action(fun () ->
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
            let names = [ "Cache__DatabasePath"; "Cache__ManagedRoot" ]

            if
                names
                |> List.exists (fun name ->
                    not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)))
                    || not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine))))
            then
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

            System.IO.Directory.CreateDirectory(emptyAppData) |> ignore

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
                    Action(fun () ->
                        Assert.That(
                            defaults,
                            Is.EqualTo(
                                Map.ofList
                                    [
                                        "Cache__DatabasePath", Some(System.IO.Path.Combine(localCacheRoot, "cache.db"))
                                        "Cache__ManagedRoot", Some(System.IO.Path.Combine(localCacheRoot, "managed"))
                                    ]
                            ),
                            "With no Cache settings, DebugLocal gives grace-cache both paths under local application data."
                        )

                        Assert.That(
                            configured,
                            Is.EqualTo(
                                Map.ofList
                                    [
                                        "Cache__DatabasePath", Some configuredDatabase
                                        "Cache__ManagedRoot", Some configuredManagedRoot
                                    ]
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
            let names = [ "Cache__DatabasePath"; "Cache__ManagedRoot" ]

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
                    Map.ofList
                        [
                            "Cache__DatabasePath", Some(System.IO.Path.Combine(runCacheRoot, "cache.db"))
                            "Cache__ManagedRoot", Some(System.IO.Path.Combine(runCacheRoot, "managed"))
                        ]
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
            Assert.Throws<InvalidOperationException>(fun () ->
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
        | Ok(standaloneDatabase, standaloneManagedRoot) ->
            let debugLocalRoot = System.IO.Path.Combine(localApplicationData, "Grace", "Cache", "DebugLocal")

            Assert.Multiple(
                Action(fun () ->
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
            Assert.Throws<InvalidOperationException>(fun () ->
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

            Utilities.writeListenAddressFile addressFile [ "https://127.0.0.1:44321"; "http://127.0.0.1:54321" ]

            let restart = Program.GetGraceServerTestListenUrl addressFile

            Assert.Multiple(
                Action(fun () ->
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

    /// Evaluate the primary first so Aspire's callback cache participates in the peer launch.
    [<Test>]
    member _.PeerReceivesLocalSettingsAfterPrimaryLaunch() =
        readAppHostModelAsync
            [
                "GRACE_TESTING", "1"
                "GRACE_TEST_RUN_ID", liveRunId
                "GRACE_TEST_FIXED_PORTS", null
                "ASPIRE_RESOURCE_MODE", "Local"
            ]
            (fun builder ->
                // Use inert settings so Aspire can resolve the entire environment without running containers.
                let primary =
                    builder
                        .CreateResourceBuilder(builder.Resources |> Seq.head)
                        .ApplicationBuilder.AddContainer("model-primary", "unused")
                        .WithEnvironment(Constants.EnvironmentVariables.DebugEnvironment, "Local")
                        .WithEnvironment(Constants.EnvironmentVariables.AzureStorageConnectionString, "UseDevelopmentStorage=true")
                        .WithEnvironment(Constants.EnvironmentVariables.AzureCosmosDBConnectionString, "model-cosmos")

                AspireTestHost.configurePeer builder primary.Resource liveRunId true

                let peer =
                    builder.Resources
                    |> Seq.find (fun resource -> resource.Name = "grace-server-peer")

                /// Gather settings the same way Aspire does before starting each process.
                let launch resource =
                    let result =
                        ExecutionConfigurationBuilder
                            .Create(resource)
                            .WithEnvironmentVariablesConfig()
                            .BuildAsync(
                                builder.ExecutionContext,
                                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                                Threading.CancellationToken.None
                            )
                            .GetAwaiter()
                            .GetResult()

                    if not (isNull result.Exception) then
                        raise result.Exception

                    result.EnvironmentVariables
                    |> Seq.map (fun pair -> pair.Key, string pair.Value)
                    |> Map.ofSeq

                let original = launch primary.Resource
                let forwarded = launch peer

                for key in
                    [
                        Constants.EnvironmentVariables.DebugEnvironment
                        Constants.EnvironmentVariables.AzureStorageConnectionString
                        Constants.EnvironmentVariables.AzureCosmosDBConnectionString
                    ] do
                    Assert.That(forwarded.ContainsKey key && forwarded[key] = original[key], Is.True, key))

    /// Exercises the actual AppHost callbacks without starting either server or allocating emulator endpoints.
    [<Test>]
    member _.PeerSharesStorageAndClusterButOwnsItsListeners() =
        task {
            let environment =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", liveRunId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            let! primary, peer =
                readAppHostModelAsync environment (fun builder ->
                    let primary = builder.Resources |> Seq.find (fun resource -> resource.Name = "grace-server")

                    let configure enabled = AspireTestHost.configurePeer builder (primary :?> IResourceWithEnvironment) liveRunId enabled
                    configure false

                    Assert.That(
                        builder.Resources
                        |> Seq.exists (fun resource -> resource.Name = "grace-server-peer"),
                        Is.False
                    )

                    configure true

                    let peer =
                        builder.Resources
                        |> Seq.find (fun resource -> resource.Name = "grace-server-peer")

                    let launch (resource: IResource) =
                        use cancellation = new System.Threading.CancellationTokenSource()
                        let variables = Dictionary<string, obj>()
                        let context = EnvironmentCallbackContext(builder.ExecutionContext, resource, variables, cancellation.Token)

                        for annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>() do
                            annotation.Callback.Invoke(context) |> ignore

                        cancellation.Cancel()

                        variables |> Seq.map (fun pair -> pair.Key, string pair.Value) |> Map.ofSeq

                    let first = launch peer
                    let file = first[Constants.EnvironmentVariables.GraceListenAddressFile]
                    let endpoint = "http://127.0.0.1:54322"

                    Assert.That(file, Is.EqualTo(Program.GetGraceServerListenAddressFile(liveRunId) + ".peer"))

                    Assert.That(System.IO.File.Exists file, Is.False)

                    try
                        Utilities.writeListenAddressFile file [ endpoint ]
                        let restarted = launch peer
                        Assert.That(restarted["ASPNETCORE_URLS"], Is.EqualTo(endpoint))

                        for key in orleansPortSettings do
                            Assert.That(restarted[key], Is.EqualTo(first[key]))

                        let original = launch primary
                        Assert.That(original["ASPNETCORE_URLS"], Is.EqualTo("http://127.0.0.1:0"))
                        original, first
                    finally
                        System.IO.File.Delete file)

            for key in
                [
                    Constants.EnvironmentVariables.OrleansClusterId
                    Constants.EnvironmentVariables.OrleansServiceId
                    Constants.EnvironmentVariables.AzureStorageConnectionString
                    Constants.EnvironmentVariables.AzureCosmosDBDatabaseName
                    Constants.EnvironmentVariables.LibrariesTokenSecret
                ] do
                Assert.That(not (String.IsNullOrWhiteSpace primary[key]) && primary[key] = peer[key], Is.True, key)

            for key in
                orleansPortSettings
                @ [
                    Constants.EnvironmentVariables.GraceListenAddressFile
                    Constants.EnvironmentVariables.GraceLogDirectory
                ] do
                Assert.That(peer[key], Is.Not.EqualTo(primary[key]), key)

            for key in [ "TEMP"; "TMP"; "TMPDIR" ] do
                Assert.That(peer[key], Is.Not.EqualTo(primary[key]))
                Assert.That(System.IO.Directory.Exists peer[key], Is.True)
                Assert.That(peer[key], Is.EqualTo(peer["TEMP"]))

            Assert.That(peer["ASPNETCORE_URLS"], Is.EqualTo("http://127.0.0.1:0"))

            Assert.That(
                OrleansPortExpectations.expectedOrleansPorts (Map.toSeq peer),
                Is.Not.EqualTo(OrleansPortExpectations.expectedOrleansPorts (Map.toSeq primary))
            )
        }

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
                Action(fun () ->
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
                Action(fun () ->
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

        let holder = claimPortsInAnotherProcess [ pool.SiloPortBase; pool.GatewayPortBase + 1 ]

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
                Action(fun () ->
                    Assert.That(heldPorts, Is.EqualTo(pairOf pool 2), "Pairs with a silo or gateway port another process holds are skipped.")
                    Assert.That(besidePorts, Is.EqualTo(pairOf pool 3), "A pair this process holds is skipped too.")
                    Assert.That(portsOf afterExit, Is.EqualTo(pairOf pool 0), "The pair is free once the process holding it exits."))
            )
        finally
            if not holder.HasExited then
                holder.Kill()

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
                Action(fun () ->
                    Assert.That(reuseBusy, Is.False, "A port an SO_REUSEADDR listener holds isn't free.")
                    Assert.That(ipv6Busy, Is.False, "A port an IPv6-only listener holds isn't free.")
                    Assert.That(skippingPorts, Is.EqualTo(pairOf pool 2), "Pairs with a port another listener uses are skipped.")
                    Assert.That(portsOf unbindable, Is.EqualTo(pairOf pool 1), "A pair with a port this machine won't bind is skipped.")
                    Assert.That(portsOf none, Is.EqualTo(None: (int * int) option)))
            )
        finally
            [ siloSharer; gatewaySharer; reuseOnly; ipv6Only ]
            |> List.iter (fun socket -> socket.Dispose())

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

        Assert.Throws<InvalidOperationException>(fun () -> claimPortsInAnotherProcess [ pool.GatewayPortBase; pool.SiloPortBase ] |> ignore)
        |> ignore

    /// Grace.Server uses the Orleans ports a hosted test run sets, keeps Orleans' defaults when neither is set, and
    /// stops at startup when only one is set or a value isn't a usable port.
    [<Test>]
    member _.GraceServerReadsBothOrleansPortsOrNeither() =
        let configuration (settings: (string * string) list) =
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions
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
            Action(fun () ->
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

        let alone = Grace.Server.Program.describeSharedOrleansPorts [ endpoint advertised 11112; endpoint advertised 30001; other ] 11112 30001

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
            Action(fun () ->
                Assert.That(alone, Is.Empty)
                Assert.That(sharedGateway.Length, Is.EqualTo 1, $"%A{sharedGateway}")

                Assert.That(sharedGateway |> List.forall (fun message -> message.Contains "30001"), Is.True, $"%A{sharedGateway}")

                Assert.That(sharedOnAnotherAddress.Length, Is.EqualTo 1, $"%A{sharedOnAnotherAddress}")

                Assert.That(sharedOnAnotherAddress |> List.forall (fun message -> message.Contains "11112"), Is.True, $"%A{sharedOnAnotherAddress}"))
        )

    /// A silo set up by Grace.Server's useOrleansPorts listens on its silo and gateway ports on loopback only, whatever
    /// network adapters this machine has, starts when it holds its ports alone, and stops at startup, naming the port,
    /// when another listener shares its gateway port. It runs a real silo in this process with in-memory membership
    /// and no Grace storage.
    [<Test>]
    member _.ASiloSetUpWithGraceServerPortsStopsWhenAnotherListenerSharesItsPort() =
        task {
            Assume.That(System.Net.Sockets.Socket.OSSupportsIPv6, Is.True, "This machine has no IPv6.")
            let pool, poolGuard = freeTestPool ()
            use _poolGuard = poolGuard

            /// The addresses this machine listens on for the silo and gateway ports, as "port address".
            let listenersOn (siloPort: int) (gatewayPort: int) =
                System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                |> Seq.filter (fun listener -> listener.Port = siloPort || listener.Port = gatewayPort)
                |> Seq.map (fun listener -> listener.Port, listener.Address)
                |> Seq.toList

            /// Starts a silo on the pair's ports with Grace.Server's port setup, then stops it, and returns the
            /// startup failure, if any, and the addresses holding its ports once its silo port is bound.
            let startSiloAsync (siloPort: int) (gatewayPort: int) =
                task {
                    let host =
                        Microsoft.Extensions.Hosting.OrleansSiloGenericHostExtensions
                            .UseOrleans(
                                Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder(),
                                Action<Orleans.Hosting.ISiloBuilder>(fun siloBuilder ->
                                    Orleans.Hosting.CoreHostingExtensions.UseDevelopmentClustering(
                                        siloBuilder,
                                        System.Net.IPEndPoint(System.Net.IPAddress.Loopback, siloPort)
                                    )
                                    |> ignore

                                    Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions.Configure<Orleans.Configuration.ClusterOptions>(
                                        siloBuilder.Services,
                                        Action<Orleans.Configuration.ClusterOptions>(fun options ->
                                            options.ClusterId <- $"grace-port-check-{gatewayPort}"
                                            options.ServiceId <- "grace-port-check")
                                    )
                                    |> ignore

                                    Grace.Server.Program.useOrleansPorts siloBuilder siloPort gatewayPort)
                            )
                            .Build()

                    // A silo that doesn't listen where membership expects it never finishes joining, so startup is bounded.
                    use timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 30.0)

                    try
                        try
                            let startup = host.StartAsync(timeout.Token)

                            while not startup.IsCompleted
                                  && not (
                                      listenersOn siloPort gatewayPort
                                      |> List.exists (fun (port, _) -> port = siloPort)
                                  ) do
                                do! Task.Delay 50

                            let boundWhileStarting = listenersOn siloPort gatewayPort

                            try
                                do! startup
                                let bound = listenersOn siloPort gatewayPort
                                do! host.StopAsync()
                                return None, bound
                            with ex ->
                                return Some ex, boundWhileStarting
                        with ex ->
                            return Some ex, []
                    finally
                        host.Dispose()
                }

            let! alone, aloneListeners = startSiloAsync pool.SiloPortBase pool.GatewayPortBase
            let sharer = listenOnIPv6Only (pool.GatewayPortBase + 1)

            let! shared, _ =
                task {
                    try
                        return! startSiloAsync (pool.SiloPortBase + 1) (pool.GatewayPortBase + 1)
                    finally
                        sharer.Dispose()
                }

            let failure = shared |> Option.map (fun ex -> ex.ToString()) |> Option.defaultValue ""

            let offLoopback =
                aloneListeners
                |> List.filter (fun (_, address) -> not (System.Net.IPAddress.IsLoopback address))

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(offLoopback, Is.Empty, $"The silo listens off loopback: %A{aloneListeners}")

                    Assert.That(
                        aloneListeners |> List.map fst |> List.distinct |> List.sort,
                        Is.EqualTo [ pool.SiloPortBase; pool.GatewayPortBase ],
                        "The silo listens on both its silo and gateway ports."
                    )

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
                Action(fun () ->
                    Assert.That(firstLaunch, Is.EqualTo(System.IO.Path.Combine(Program.LocalStateRoot, "azurite")))
                    Assert.That(secondLaunch, Is.EqualTo(firstLaunch)))
            )
        }

    /// A hosted test run keeps its Azurite data in its own run folder, apart from DebugLocal and other runs.
    [<Test>]
    member _.TestRunKeepsItsAzuriteDataInItsRunFolder() =
        task {
            let! dataFolder =
                azuriteDataFolderAsync
                    [
                        "GRACE_TESTING", "1"
                        "GRACE_TEST_RUN_ID", liveRunId
                        "GRACE_TEST_FIXED_PORTS", null
                        "ASPIRE_RESOURCE_MODE", "Local"
                    ]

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
                    Constants.EnvironmentVariables.OperationsSqlConnectionString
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
                    Action(fun () ->
                        Assert.That(
                            (setting Constants.EnvironmentVariables.OperationsSqlConnectionString launchA = Some "Server=dev.invalid;Database=dev"),
                            Is.True
                        )

                        Assert.That(planA.RunId, Is.Not.EqualTo planB.RunId)
                        Assert.That(planA.Marker, Is.EqualTo(Program.IsolatedRunArgumentPrefix + planA.RunId))
                        Assert.That(namesA, Is.EquivalentTo planA.ContainerNames, "A stop removes the containers the AppHost creates.")
                        Assert.That(namesB, Is.EquivalentTo planB.ContainerNames, "A stop removes the containers the AppHost creates.")

                        Assert.That(namesA |> List.filter (fun name -> List.contains name namesB), Is.Empty)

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
                TestRunFolders.remove planA.RunId
                TestRunFolders.remove planB.RunId
        }

    [<Test>]
    member _.BuildingAnIsolatedModelKeepsTheParentHostedTestSetting() =
        task {
            let alias = "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
            let original = Environment.GetEnvironmentVariable alias

            let runId = "wt-" + Guid.NewGuid().ToString("N").Substring(0, 12)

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
                TestRunFolders.remove runId
        }

    /// An isolated stack's Service Bus connection string is a setting of its Grace.Server alone: no other resource's
    /// environment or arguments, and no parameter, carries it. Once the AppHost has read it, neither name the launcher
    /// could use is left in the AppHost's environment, which Aspire's orchestrator copies to every process it starts,
    /// the build it coordinates for Grace.Server included. The AppHost runs without the Aspire dashboard, which would
    /// otherwise list Grace.Server's settings.
    [<Test>]
    member _.IsolatedStackGivesTheServiceBusKeyToGraceServerAlone() =
        task {
            let runId = "wt-" + Guid.NewGuid().ToString("N").Substring(0, 12)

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
                    Action(fun () ->
                        Assert.That(settings |> List.map (fun (resource, _, _) -> resource.Name), Does.Contain "grace-server")

                        Assert.That(
                            settings
                            |> List.filter (fun (resource, _, failures) -> resource.Name = "grace-server" && not (List.isEmpty failures)),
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
                TestRunFolders.remove runId
        }

    /// Grace.Server, launched as an isolated stack's Grace.Server, sends nothing to Azure Monitor even when its
    /// configuration, user secrets included, holds a connection string and tries to turn the off switch back off. A
    /// default DebugLocal launch keeps its configuration fallback. Every value here is synthetic.
    [<Test>]
    member _.IsolatedGraceServerSendsNothingToAzureMonitorWhateverItsConfigurationSays() =
        task {
            let runId = "wt-" + Guid.NewGuid().ToString("N").Substring(0, 12)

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

            /// Grace.Server's configuration from its environment and its user secrets. Both carry the synthetic
            /// connection string, and the user secrets also say Azure Monitor is not disabled. They come last here so
            /// that nothing overrides them, although Grace.Server itself lets the environment win.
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
                | Some(Some value) -> value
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
                let! debugLocal = graceServerLaunchEnvironmentAsync debugLocalProfile [ Constants.EnvironmentVariables.AzureMonitorDisabled ]

                Assert.Multiple(
                    Action(fun () ->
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
                TestRunFolders.remove runId
        }

    /// DebugLocal's Grace.Server sends traces to the endpoint Aspire gives it for the dashboard. An endpoint set through
    /// grace:otlp_endpoint wins, including a blank one, which turns the export off. A hosted test run doesn't use the
    /// endpoint Aspire's test host picks, because a developer's own collector may listen there. An isolated stack exports
    /// nothing, even with an endpoint configured.
    [<Test>]
    member _.LocalTracesGoToTheAspireDashboardUnlessConfigured() =
        task {
            let runId = "wt-" + Guid.NewGuid().ToString("N").Substring(0, 12)

            let configuredEndpoint = "http://collector.invalid:4317"

            /// A test run's launch with the given run id and grace:otlp_endpoint.
            let testRun runId configured =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                    "grace__otlp_endpoint", configured
                ]

            /// DebugLocal's launch with the given grace:otlp_endpoint.
            let debugLocalRun configured = debugLocalProfile @ [ "grace__otlp_endpoint", configured ]

            /// The endpoint Grace.Server exports traces to, and the one Aspire gave it.
            let endpointsAsync args environment =
                task {
                    let! settings = graceServerLaunchEnvironmentWithArgsAsync args environment [ "OTLP_ENDPOINT_URL"; "OTEL_EXPORTER_OTLP_ENDPOINT" ]

                    return settings["OTLP_ENDPOINT_URL"], settings["OTEL_EXPORTER_OTLP_ENDPOINT"]
                }

            try
                let! debugLocal, aspireChoice = endpointsAsync [||] (debugLocalRun null)
                let! configured, _ = endpointsAsync [||] (debugLocalRun configuredEndpoint)
                let! blank, _ = endpointsAsync [||] (debugLocalRun " ")
                let! hosted, _ = endpointsAsync [||] (testRun liveRunId null)

                let! isolated, _ = endpointsAsync [| Program.IsolatedRunArgumentPrefix + runId |] (testRun runId configuredEndpoint)

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(aspireChoice.IsSome, Is.True)
                        Assert.That(debugLocal, Is.EqualTo aspireChoice)
                        Assert.That(configured, Is.EqualTo(Some configuredEndpoint))
                        Assert.That(blank, Is.EqualTo(Some " "))
                        Assert.That(hosted, Is.EqualTo(Some "http://localhost:18889"))
                        Assert.That(isolated, Is.EqualTo(Some Program.UnsetValue)))
                )
            finally
                TestRunFolders.remove runId
        }

    /// Only an isolated DebugLocal launch runs the AppHost without the Aspire dashboard, and only with its own run id.
    [<Test>]
    member _.OnlyAnIsolatedLaunchRunsWithoutTheDashboard() =
        let marker = Program.IsolatedRunArgumentPrefix + "wt-000000001258"

        Assert.Multiple(
            Action(fun () ->
                Assert.That(Program.CreateBuilderOptions([| marker |]).DisableDashboard, Is.True)

                Assert.That(Program.CreateBuilderOptions([| "--other"; marker |]).Args, Is.EqualTo([| "--other"; marker |]))

                Assert.That(Program.CreateBuilderOptions([||]).DisableDashboard, Is.False, "DebugLocal keeps its dashboard.")

                Assert.That(Program.CreateBuilderOptions([| Program.IsolatedRunArgumentPrefix |]).DisableDashboard, Is.False)

                Assert.That(Program.GetIsolatedRunId([| marker |]), Is.EqualTo "wt-000000001258")
                Assert.That(Program.GetIsolatedRunId([| "--grace-isolated-run-idx=wt-1" |]), Is.Null))
        )

    /// An isolated launch whose marker names another run than GRACE_TEST_RUN_ID stops before it builds a model.
    [<Test>]
    member _.AnIsolatedLaunchMustBeItsOwnRun() =
        task {
            let runId = "wt-" + Guid.NewGuid().ToString("N").Substring(0, 12)

            let launch =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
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
                            let! _ = readAppHostModelWithArgsAsync [| Program.IsolatedRunArgumentPrefix + "wt-000000001258" |] launch (fun _ -> ())

                            return None
                        with error ->
                            return Some(string error)
                    finally
                        Console.SetOut original
                }

            TestRunFolders.remove runId
            Assert.That(failure, Is.Not.EqualTo(None: string option))
            Assert.That(console.ToString(), Does.Contain "An isolated DebugLocal stack runs only")
        }

    /// A run with its own run id hands Grace.Server only the Service Bus settings its launcher supplied, and never the
    /// developer's namespace or the default topic, so two stacks can't receive each other's events. Its model never
    /// takes a connection string from the developer's settings: the hosted harness adds its own, and an isolated stack's
    /// Grace.Server gets only the one its launcher hands the AppHost.
    /// The DebugLocal profile keeps resolving the developer's own settings.
    [<Test>]
    member _.RunScopedServiceBusNeverFallsBackToTheDevelopersSettings() =
        task {
            let runId = "wt-" + Guid.NewGuid().ToString("N").Substring(0, 12)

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
                    Action(fun () ->
                        Assert.That(
                            isolated,
                            Is.EqualTo(
                                Map.ofList
                                    [
                                        Constants.EnvironmentVariables.AzureServiceBusConnectionString, None
                                        Constants.EnvironmentVariables.AzureServiceBusNamespace, Some ""
                                        Constants.EnvironmentVariables.AzureServiceBusTopic, Some "grace-test-1258"
                                        Constants.EnvironmentVariables.AzureServiceBusSubscription, Some "grace-server"
                                    ]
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
                TestRunFolders.remove runId
        }
