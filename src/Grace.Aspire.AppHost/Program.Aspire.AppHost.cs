extern alias Shared;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Grace.Shared;
using static Grace.Shared.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.FSharp.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using static Grace.Types.Common;
using static Shared::Grace.Shared.Constants;

public partial class Program
{
    /// <summary>Scope, persisted state type and grain key for the primary store.</summary>
    internal static readonly string[] PrimaryPaths = ["/PartitionKey", "/PartitionKey2", "/PartitionKey3"];

    /// <summary>Both Reminder sweep directions use the same timestamp and document id index.</summary>
    internal static void AddReminderIndex(Microsoft.Azure.Cosmos.ContainerProperties properties)
    {
        properties.IndexingPolicy.CompositeIndexes.Add([
            new() { Path = "/_ts", Order = Microsoft.Azure.Cosmos.CompositePathSortOrder.Ascending },
            new() { Path = "/id", Order = Microsoft.Azure.Cosmos.CompositePathSortOrder.Ascending }
        ]);
    }

    /// <summary>Defines the fixed Library Cosmos containers and their ordered hierarchical partition-key paths.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> LibraryContainers =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["grace-library-control"] = ["/PartitionKey"],
            ["grace-library-changes"] = ["/PartitionKey", "/PartitionKey2"],
            ["grace-library-current"] = ["/PartitionKey", "/PartitionKey2"],
            ["grace-library-receipts"] = ["/PartitionKey", "/PartitionKey2", "/PartitionKey3"],
            ["grace-library-baselines"] = ["/PartitionKey", "/PartitionKey2", "/PartitionKey3"]
        };
    private const string AspireResourceModeEnvVar = "ASPIRE_RESOURCE_MODE";
    private const string AspireResourceModeLocal = "Local";
    private const string AspireResourceModeAzure = "Azure";
    private const string GraceEventTopicResourceName = "grace-event-topic";
    private const string GraceEventSubscriptionResourceName = "grace-event-subscription";
    private const string OperationsSqlConnectionStringSettingName = EnvironmentVariables.OperationsSqlConnectionString;
    private const string OperationsSqlLocalOnlySettingName = EnvironmentVariables.OperationsSqlLocalOnly;
    internal const string DebugAzureBootstrapModeEnvironmentVariable = "GRACE_DEBUGAZURE_BOOTSTRAP_MODE";
    internal const string DebugAzureBootstrapUserIdEnvironmentVariable = "GRACE_DEBUGAZURE_BOOTSTRAP_USER_ID";
    internal const string DebugAzureBootstrapModeSuppress = "Suppress";
    internal const string DebugAzureBootstrapModeExactUser = "ExactUser";

    internal sealed record AuthorizationBootstrapSettings(string? Users, string? Groups);

    /// <summary>Holds local emulator data, logs, and config for DebugLocal and test runs, in the per-user .grace
    /// directory. Hosted tests replace that directory with a temporary one.</summary>
    internal static string LocalStateRoot =>
        Path.Combine(Shared::Grace.Shared.Client.UserConfiguration.getUserGraceDirectory(), "aspire");

    /// <summary>Holds a folder of disposable state for each test run.</summary>
    internal static string TestRunsRoot => Path.Combine(LocalStateRoot, "test-runs");

    /// <summary>Holds one test run's disposable state, such as its Azurite data, apart from every other run's.</summary>
    internal static string GetTestRunStateRoot(string runId) => Path.Combine(TestRunsRoot, runId);

    /// <summary>Returns the host directory mounted as Azurite data for one test run.</summary>
    internal static string GetTestRunAzuriteDirectory(string runId) => Path.Combine(GetTestRunStateRoot(runId), "azurite");

    /// <summary>Holds the Cosmos emulator certificates under the selected Aspire profile.</summary>
    internal static string CosmosCertificateDirectory => Path.Combine(LocalStateRoot, "cosmos-cert");

    /// <summary>Holds a folder of Grace.Server logs for each test run.</summary>
    internal static string TestRunLogsRoot => Path.Combine(LocalStateRoot, "logs", "test-runs");

    /// <summary>Holds one test run's Grace.Server logs, so its failure diagnostics read its own newest log.</summary>
    internal static string GetTestRunLogDirectory(string runId) => Path.Combine(TestRunLogsRoot, runId);

    /// <summary>Names the file where a test run's Grace.Server records the address it bound.</summary>
    internal static string GetGraceServerListenAddressFile(string runId) =>
        Path.Combine(GetTestRunStateRoot(runId), "grace-server.address");

    /// <summary>The argument `start-debuglocal.ps1 -Isolated` passes, with the run id after it, to mark a worktree's
    /// isolated DebugLocal stack.</summary>
    internal const string IsolatedRunArgumentPrefix = "--grace-isolated-run-id=";

    /// <summary>Returns the run id an isolated DebugLocal launch passed, or null for every other launch.</summary>
    internal static string? GetIsolatedRunId(string[] args) =>
        args.LastOrDefault(argument => argument.StartsWith(IsolatedRunArgumentPrefix, StringComparison.Ordinal)) is { } marked
        && marked.Length > IsolatedRunArgumentPrefix.Length
            ? marked[IsolatedRunArgumentPrefix.Length..]
            : null;

    /// <summary>Builds the AppHost's options. An isolated DebugLocal stack runs without the Aspire dashboard: Grace.Server
    /// gets the test namespace's Service Bus connection string, and the dashboard would show it among Grace.Server's
    /// environment variables.</summary>
    internal static DistributedApplicationOptions CreateBuilderOptions(string[] args) =>
        new() { Args = args, DisableDashboard = GetIsolatedRunId(args) is not null };

    /// <summary>The names under which an isolated stack's launcher can hand this process the test namespace's Service
    /// Bus connection string.</summary>
    private static readonly string[] IsolatedServiceBusConnectionStringSettings =
        [EnvironmentVariables.AzureServiceBusConnectionString, "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"];

    /// <summary>Returns the Service Bus connection string an isolated stack's launcher handed this process, and removes
    /// every name it could have used from this process's environment. Aspire's orchestrator copies that environment to
    /// every process it starts, the build it coordinates for Grace.Server and the container runtime's commands included,
    /// so the string reaches Grace.Server only as Grace.Server's own setting.</summary>
    internal static string? TakeIsolatedServiceBusConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(EnvironmentVariables.AzureServiceBusConnectionString);

        foreach (var name in IsolatedServiceBusConnectionStringSettings)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        return connectionString;
    }

    /// <summary>Holds an isolated DebugLocal stack's TEMP folder, where its Grace.Server writes its request logs.</summary>
    internal static string GetIsolatedRunTempDirectory(string runId) => Path.Combine(GetTestRunStateRoot(runId), "temp");

    /// <summary>A value Grace.Server reads as unset. Windows drops an empty environment variable, and the process would
    /// then inherit the developer's own value.</summary>
    internal const string UnsetValue = " ";

    /// <summary>Gives a test run's Grace.Server port 0 at its first launch, and the port that launch bound at every
    /// later launch, so a restart keeps the address the test host already uses.</summary>
    internal static string GetGraceServerTestListenUrl(string listenAddressFile)
    {
        var recorded = Shared::Grace.Shared.Utilities.tryReadListenAddress(listenAddressFile);
        var port = FSharpOption<Uri>.get_IsSome(recorded) ? recorded.Value.Port : 0;
        return "http://127.0.0.1:" + port;
    }

    /// <summary>Chooses the hosted Grace.Cache's database path and managed root. A test run keeps them in its own state
    /// folder, so it never shares a cache with DebugLocal or another run. DebugLocal uses both configured paths, or with
    /// neither a Grace/Cache/DebugLocal folder under local application data, which must be an absolute path. That
    /// folder is apart from a standalone `dotnet run`'s, so both can run at once. One path without the other is refused,
    /// because the database records which ZIPs the managed root holds.</summary>
    internal static (string DatabasePath, string ManagedRoot) GetGraceCacheStoragePaths(
        string? testRunId,
        string? configuredDatabasePath,
        string? configuredManagedRoot,
        string localApplicationData)
    {
        if (testRunId is not null)
        {
            var runCacheRoot = Path.Combine(GetTestRunStateRoot(testRunId), "cache");
            return (Path.Combine(runCacheRoot, "cache.db"), Path.Combine(runCacheRoot, "managed"));
        }

        var hasDatabasePath = !string.IsNullOrWhiteSpace(configuredDatabasePath);
        var hasManagedRoot = !string.IsNullOrWhiteSpace(configuredManagedRoot);

        if (hasDatabasePath && hasManagedRoot)
        {
            return (configuredDatabasePath!, configuredManagedRoot!);
        }

        if (hasDatabasePath || hasManagedRoot)
        {
            throw new InvalidOperationException(
                "Set both Cache__DatabasePath and Cache__ManagedRoot, or neither: the database and its managed root stay paired.");
        }

        if (string.IsNullOrWhiteSpace(localApplicationData) || !Path.IsPathFullyQualified(localApplicationData))
        {
            throw new InvalidOperationException(
                "Grace.Cache needs Cache__DatabasePath and Cache__ManagedRoot: the local application data folder is "
                + "unavailable, so there is no default.");
        }

        var localRoot = Path.Combine(localApplicationData, "Grace", "Cache", "DebugLocal");
        return (Path.Combine(localRoot, "cache.db"), Path.Combine(localRoot, "managed"));
    }

    /// <summary>A range of Orleans silo and gateway port pairs: pair i is silo port SiloPortBase + i and gateway port
    /// GatewayPortBase + i.</summary>
    internal sealed record OrleansPortPool(int SiloPortBase, int GatewayPortBase, int PairCount);

    /// <summary>The port pairs hosted test runs lease. The silo ports start above Orleans' default silo port and the
    /// gateway ports above its default gateway port, which DebugLocal keeps, and both end below the OS's dynamic port
    /// range, so a run's own outbound connections can't take one of its ports.</summary>
    internal static readonly OrleansPortPool OrleansTestPortPool = new(11112, 30001, 800);

    /// <summary>A hosted test run's Orleans silo and gateway ports. The lease holds a loopback UDP socket bound to each
    /// port number. A bound port is exclusive across every process and account on the machine, so no other test run
    /// leases the pair, and the OS frees it when the process exits, so a run that crashes frees its pair. No datagram
    /// is ever sent or read, and the TCP ports Orleans binds are separate from these UDP ports.</summary>
    internal sealed class OrleansPortLease(int siloPort, int gatewayPort, Socket siloToken, Socket gatewayToken) : IDisposable
    {
        internal int SiloPort { get; } = siloPort;
        internal int GatewayPort { get; } = gatewayPort;

        public void Dispose()
        {
            siloToken.Dispose();
            gatewayToken.Dispose();
        }
    }

    /// <summary>Claims a port number for this process by binding a loopback UDP socket to it without sharing, or
    /// returns null when another socket holds it.</summary>
    internal static Socket? TryClaimPortToken(int port)
    {
        var token = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Without this, Windows lets a later socket that sets SO_REUSEADDR bind the same port.
                token.ExclusiveAddressUse = true;
            }
            else
            {
                token.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            }

            token.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return token;
        }
        catch (SocketException)
        {
            token.Dispose();
            return null;
        }
    }

    /// <summary>Leases the first pair in the pool whose port numbers no other process has claimed and whose two TCP
    /// ports are free, or returns null when there is none.</summary>
    internal static OrleansPortLease? TryLeaseOrleansPorts(OrleansPortPool pool, Func<int, bool> isFree)
    {
        for (var pair = 0; pair < pool.PairCount; pair++)
        {
            var siloPort = pool.SiloPortBase + pair;
            var gatewayPort = pool.GatewayPortBase + pair;

            // Claim first, then check, so no other test run can take either port between the check and the lease.
            var siloToken = TryClaimPortToken(siloPort);
            if (siloToken is null)
            {
                continue;
            }

            var gatewayToken = TryClaimPortToken(gatewayPort);
            if (gatewayToken is not null && isFree(siloPort) && isFree(gatewayPort))
            {
                return new OrleansPortLease(siloPort, gatewayPort, siloToken, gatewayToken);
            }

            gatewayToken?.Dispose();
            siloToken.Dispose();
        }

        return null;
    }

    /// <summary>Reports whether a silo could hold the TCP port alone now. The port must have no listener on any
    /// address, which is the rule Grace.Server checks at startup, and this machine must let a process bind it, which
    /// skips ports the OS reserves (Windows excludes some ranges for Hyper-V). It doesn't claim the port: the lease
    /// keeps other test runs off it, and Grace.Server stops at startup if it finds another listener on it.</summary>
    internal static bool IsPortFreeToBind(int port)
    {
        var listeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        foreach (var listener in listeners)
        {
            if (listener.Port == port)
            {
                return false;
            }
        }

        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Each test run's Orleans port lease, by run id, held until the process exits.</summary>
    private static readonly Dictionary<string, OrleansPortLease> orleansPortLeases = new(StringComparer.Ordinal);

    /// <summary>Returns the run's Orleans port pair, leasing one the first time the run asks. A later launch of the
    /// run's Grace.Server, such as a restart, gets the same pair, so the address in its membership row stays the
    /// run's.</summary>
    internal static OrleansPortLease GetOrleansPortLease(string runId)
    {
        lock (orleansPortLeases)
        {
            if (!orleansPortLeases.TryGetValue(runId, out var lease))
            {
                var pool = OrleansTestPortPool;
                lease = TryLeaseOrleansPorts(pool, IsPortFreeToBind)
                    ?? throw new InvalidOperationException(
                        $"No Orleans port pair is free for this test run: other runs hold, or other listeners use, all "
                        + $"{pool.PairCount} pairs from silo port {pool.SiloPortBase} and gateway port {pool.GatewayPortBase}.");
                orleansPortLeases[runId] = lease;
            }

            return lease;
        }
    }

    /// <summary>
    /// Returns DebugLocal's Operations SQL connection string, or null when the developer asked to run without Operations SQL.
    /// Setting neither or both is an error, so a missing connection string never turns storage history off by itself.
    /// </summary>
    internal static string? DebugLocalOperationsConnection(string? connection, bool localOnly)
    {
        var configured = !string.IsNullOrWhiteSpace(connection);
        if (configured == localOnly)
        {
            throw new InvalidOperationException(
                $"DebugLocal needs exactly one of these settings: {OperationsSqlConnectionStringSettingName}, or {OperationsSqlLocalOnlySettingName}=true to run without storage history.");
        }

        return configured ? connection : null;
    }

    /// <summary>
    /// Gives a local Grace.Server its Operations SQL settings, and adds a SQL Server container only for a hosted run that asks for one.
    /// `resolveSetting` looks up the developer's settings, and a hosted run never calls it.
    /// </summary>
    internal static void ConfigureLocalOperationsSql<T>(
        IDistributedApplicationBuilder builder,
        IResourceBuilder<T> graceServer,
        bool hosted,
        string? testRunId,
        Func<string, string?> resolveSetting)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        var localOnly = !hosted && IsTruthy(resolveSetting(OperationsSqlLocalOnlySettingName));
        var connection = hosted
            ? HostedOperationsConnection()
            : DebugLocalOperationsConnection(resolveSetting(OperationsSqlConnectionStringSettingName), localOnly);
        // Always set, so a hosted server can't inherit the developer's choice.
        graceServer.WithEnvironment(OperationsSqlLocalOnlySettingName, localOnly ? "true" : "false");

        if (localOnly)
        {
            Console.WriteLine("Grace.Server runs without Operations SQL and keeps no storage history.");
        }
        else if (connection is null)
        {
            var operations = builder.AddSqlServer("operations-sql")
                .WithImageTag("2025-latest")
                .WithContainerName($"operations-sql-{testRunId}")
                .WithLifetime(ContainerLifetime.Session)
                .AddDatabase("operations", "GraceOperations");
            graceServer
                .WithEnvironment(OperationsSqlConnectionStringSettingName, operations.Resource.ConnectionStringExpression)
                .WaitFor(operations);
        }
        else
        {
            graceServer.WithEnvironment(OperationsSqlConnectionStringSettingName, connection);
        }
    }

    /// <summary>Returns whether a setting's text turns it on.</summary>
    private static bool IsTruthy(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>Hosted validation must choose its own SQL target before creating any external resources.</summary>
    internal static string? HostedOperationsConnection()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariables.GraceTestOperationsSqlContainer) == "1")
            return null;

        const string name = "GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING";
        var connection = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException($"Set {name} to the SQL Server 2025 test database connection string.");

        return connection;
    }

    /// <summary>Starts the AppHost and returns its exit code. It returns rather than calling Environment.Exit, because
    /// Aspire's test builder runs Main inside the test process, where Environment.Exit would end the test run.</summary>
    private static int Main(string[] args)
    {
        try
        {
            var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development";

            var configuration = new ConfigurationBuilder()
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
                .AddJsonFile($"appsettings.{environmentName}.json", optional: true, reloadOnChange: true)
                .AddUserSecrets(typeof(Program).Assembly, optional: true)
                .AddEnvironmentVariables()
                .Build();

            var isolatedRunId = GetIsolatedRunId(args);
            var isolatedServiceBusConnectionString = isolatedRunId is null ? null : TakeIsolatedServiceBusConnectionString();
            IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(CreateBuilderOptions(args));

            // Run-mode switch:
            //   - Local (default): Azurite, Cosmos emulator, Redis and Operations SQL with Azure Service Bus
            //   - Azure: debug locally, but use real Azure resources (connection strings from config/env/user-secrets)
            var resourceMode =
                Environment.GetEnvironmentVariable(AspireResourceModeEnvVar)
                ?? configuration[$"grace:{AspireResourceModeEnvVar}"]
                ?? AspireResourceModeLocal;

            var isRunMode = builder.ExecutionContext.IsRunMode;
            var isPublishMode = builder.ExecutionContext.IsPublishMode;
            Console.WriteLine($"Aspire execution context: Run={isRunMode}; Publish={isPublishMode}.");
            var isAzureDebugRun =
                isRunMode &&
                resourceMode.Equals(AspireResourceModeAzure, StringComparison.OrdinalIgnoreCase);
            var isTestRun =
                Environment.GetEnvironmentVariable(EnvironmentVariables.GraceTesting) is string testValue
                && (testValue.Equals("1", StringComparison.OrdinalIgnoreCase)
                    || testValue.Equals("true", StringComparison.OrdinalIgnoreCase));
            var runSuffix = isTestRun
                ? (Environment.GetEnvironmentVariable(EnvironmentVariables.GraceTestRunId) ?? Guid.NewGuid().ToString("N"))
                : null;
            // Hosted tests and isolated DebugLocal stacks supply GRACE_TEST_RUN_ID for disposable per-run state.
            // Default DebugLocal also sets GRACE_TESTING but reuses its Azurite data and logs.
            var testRunId = isTestRun && Environment.GetEnvironmentVariable(EnvironmentVariables.GraceTestRunId) is { Length: > 0 } suppliedRunId
                ? suppliedRunId
                : null;
            var useFixedTestPorts = isTestRun && IsTruthy(Environment.GetEnvironmentVariable(EnvironmentVariables.GraceTestFixedPorts));
            if (isolatedRunId is not null && (isPublishMode || isAzureDebugRun || testRunId != isolatedRunId || useFixedTestPorts))
            {
                throw new InvalidOperationException(
                    $"An isolated DebugLocal stack runs only in Local mode with GRACE_TESTING=1, GRACE_TEST_RUN_ID={isolatedRunId}, and no GRACE_TEST_FIXED_PORTS. Start it with: pwsh ./scripts/start-debuglocal.ps1 -Isolated");
            }

            const string pubSubSystem = "AzureServiceBus";

            // A test run lets Aspire pick each emulator's host port, so runs from other worktrees, and DebugLocal, can
            // run beside it. GRACE_TEST_FIXED_PORTS keeps the DebugLocal ports for a test run started by hand.
            int? HostPort(int port) => isTestRun && !useFixedTestPorts ? null : port;

            // Redis: keep local container for both run modes (Local + Azure debug), and even in publish mode if you like.
            var redisContainerName = runSuffix is null ? "redis" : $"redis-{runSuffix}";
            var redis = builder.AddContainer("redis", "redis", "latest")
                .WithContainerName(redisContainerName)
                //.WithLifetime(ContainerLifetime.Session)
                .WithEndpoint(targetPort: 6379, port: HostPort(6379), name: "tcp", scheme: "tcp");
            var redisEndpoint = redis.GetEndpoint("tcp");
            if (isTestRun)
            {
                redis.WithLifetime(ContainerLifetime.Session);
            }

            if (!isPublishMode)
            {
                // =========================
                // RUN MODE (debug / local)
                // =========================

                // Common settings for local debugging
                // Grace.Server sends traces to grace:otlp_endpoint, or else to the endpoint Aspire picks for its dashboard.
                // A hosted test run has no dashboard, and Aspire's test host would pick port 4317, where a developer's own
                // collector may listen, so a hosted run keeps a different port.
                var fixedOtlpEndpoint = configuration["grace:otlp_endpoint"] ?? (testRunId is null ? null : "http://localhost:18889");
                var otlpEndpoint = fixedOtlpEndpoint ?? "chosen by Aspire for its dashboard";
                var stateRoot = LocalStateRoot;
                var logDirectory =
                    testRunId is null ? Path.Combine(stateRoot, "logs") : GetTestRunLogDirectory(testRunId);

                Directory.CreateDirectory(stateRoot);
                Directory.CreateDirectory(logDirectory);

                // Hosted test runs don't host Grace.Cache: no test uses it, and the tests that need a cache start their
                // own on port 0. A GRACE_TEST_FIXED_PORTS run keeps it, with its storage in the run's own folder, so no
                // test run shares a cache database with DebugLocal or with another run.
                IResourceBuilder<Aspire.Hosting.Dotnet.DotnetProjectResource>? graceCache = null;
                if (testRunId is null || useFixedTestPorts)
                {
                    var cacheTargetPort = GetAvailableTcpPort();
                    var cacheUrl = "http://127.0.0.1:" + cacheTargetPort;
                    graceCache = builder.AddDotnetProject("grace-cache", "..\\Grace.Cache\\Grace.Cache.fsproj")
                        .WithEnvironment("ASPNETCORE_URLS", cacheUrl)
                        .WithHttpEndpoint(targetPort: cacheTargetPort, name: "http");
                    var forwardedCacheKeys = new List<string>();
                    var (cacheDatabasePath, cacheManagedRoot) = GetGraceCacheStoragePaths(
                        testRunId,
                        ResolveSetting(configuration, "Cache__DatabasePath"),
                        ResolveSetting(configuration, "Cache__ManagedRoot"),
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));
                    AddOptionalEnvironment(graceCache, "Cache__DatabasePath", cacheDatabasePath, forwardedCacheKeys);
                    AddOptionalEnvironment(graceCache, "Cache__ManagedRoot", cacheManagedRoot, forwardedCacheKeys);
                    AddOptionalEnvironment(graceCache, configuration, "GRACE_CACHE_MAX_CONCURRENT_FILLS", forwardedCacheKeys);
                    LogForwardedSettings("Grace.Cache local settings", forwardedCacheKeys);
                }

                // These get set in both Local and Azure-debug runs.
                var orleansClusterId = configuration[getConfigKey(EnvironmentVariables.OrleansClusterId)] ?? "local";
                var orleansServiceId = configuration[getConfigKey(EnvironmentVariables.OrleansServiceId)] ?? "grace-dev";

                if (isTestRun && runSuffix is not null)
                {
                    orleansClusterId = $"{orleansClusterId}-test-{runSuffix}";
                    orleansServiceId = $"{orleansServiceId}-test-{runSuffix}";
                }

                Console.WriteLine($"Using Orleans ClusterId='{orleansClusterId}' and ServiceId='{orleansServiceId}'.");

                var graceServer = builder.AddDotnetProject("grace-server", "..\\Grace.Server\\Grace.Server.fsproj")
                    .WithParentRelationship(redis)
                    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
                    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
                    .WithEnvironment(EnvironmentVariables.ApplicationInsightsConnectionString, configuration[getConfigKey(EnvironmentVariables.ApplicationInsightsConnectionString)] ?? string.Empty)
                    .WithEnvironment(EnvironmentVariables.DirectoryVersionContainerName, "directoryversions")
                    .WithEnvironment(EnvironmentVariables.DiffContainerName, "diffs")
                    .WithEnvironment(EnvironmentVariables.ZipFileContainerName, "zipfiles")
                    .WithEnvironment(EnvironmentVariables.OrleansClusterId, orleansClusterId)
                    .WithEnvironment(EnvironmentVariables.OrleansServiceId, orleansServiceId)
                    .WithEnvironment(EnvironmentVariables.GracePubSubSystem, pubSubSystem)
                    .AsHttp2Service()
                    .WithOtlpExporter()
                    .WithEnvironment(context =>
                    {
                        // Grace.Server reads its trace endpoint from OTLP_ENDPOINT_URL. WithOtlpExporter, above, has
                        // already set the dashboard's endpoint, whose port the launch profile chooses.
                        context.EnvironmentVariables["OTLP_ENDPOINT_URL"] =
                            fixedOtlpEndpoint ?? context.EnvironmentVariables["OTEL_EXPORTER_OTLP_ENDPOINT"];
                    });

                if (isTestRun && !useFixedTestPorts && runSuffix is not null)
                {
                    // Orleans listens with SO_REUSEADDR, so two silos on one port both start and a client can reach
                    // the other run's silo. Each test run leases its own silo and gateway ports. DebugLocal and
                    // GRACE_TEST_FIXED_PORTS runs keep Orleans' defaults.
                    var orleansPorts = GetOrleansPortLease(runSuffix);
                    graceServer
                        .WithEnvironment(EnvironmentVariables.OrleansSiloPort, orleansPorts.SiloPort.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .WithEnvironment(EnvironmentVariables.OrleansGatewayPort, orleansPorts.GatewayPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    Console.WriteLine($"Using Orleans silo port {orleansPorts.SiloPort} and gateway port {orleansPorts.GatewayPort}.");
                }

                // Hosted tests wait on physical deletion and attachment cleanup, which take one reminder pass per step.
                // A five-second pass keeps those waits short. DebugLocal, its isolated stacks, and deployments keep the
                // 60-second default.
                if (testRunId is not null && isolatedRunId is null)
                {
                    graceServer.WithEnvironment(EnvironmentVariables.GraceReminderIntervalSeconds, "5");
                }

                // Hosted tests also need a private request-log directory on a shared machine.
                if (testRunId is not null && isolatedRunId is null)
                {
                    var testTemp = GetIsolatedRunTempDirectory(testRunId);
                    Directory.CreateDirectory(testTemp);
                    graceServer.WithEnvironment("TEMP", testTemp).WithEnvironment("TMP", testTemp).WithEnvironment("TMPDIR", testTemp);
                }

                if (isolatedRunId is not null)
                {
                    // An isolated stack shares no telemetry sink with another stack: no dashboard collects its traces,
                    // it sends none to Azure Monitor, and it writes its request logs under its own TEMP folder.
                    // Grace.Server falls back to its configuration, user secrets included, for an unset Application
                    // Insights connection string; the Azure Monitor off switch is read from the process environment only.
                    var runTemp = GetIsolatedRunTempDirectory(isolatedRunId);
                    Directory.CreateDirectory(runTemp);
                    graceServer
                        .WithEnvironment("OTLP_ENDPOINT_URL", UnsetValue)
                        .WithEnvironment(EnvironmentVariables.ApplicationInsightsConnectionString, UnsetValue)
                        .WithEnvironment(EnvironmentVariables.AzureMonitorDisabled, "true")
                        .WithEnvironment("TEMP", runTemp)
                        .WithEnvironment("TMP", runTemp);
                    otlpEndpoint = "none: an isolated stack exports no traces";
                }

                graceCache?
                    .WithReference(graceServer)
                    .WithEnvironment("GRACE_SERVER_URI", graceServer.GetEndpoint("http"));

                var forwardedAuthKeys = new List<string>();
                AddOptionalEnvironment(graceServer, configuration, EnvironmentVariables.GraceAuthOidcAuthority, forwardedAuthKeys);
                AddOptionalEnvironment(graceServer, configuration, EnvironmentVariables.GraceAuthOidcAudience, forwardedAuthKeys);
                var authorizationBootstrapSettings = ResolveAuthorizationBootstrapSettings(configuration, isAzureDebugRun);
                AddOptionalEnvironment(
                    graceServer,
                    EnvironmentVariables.GraceAuthzBootstrapSystemAdminUsers,
                    authorizationBootstrapSettings.Users,
                    forwardedAuthKeys);
                AddOptionalEnvironment(
                    graceServer,
                    EnvironmentVariables.GraceAuthzBootstrapSystemAdminGroups,
                    authorizationBootstrapSettings.Groups,
                    forwardedAuthKeys);
                LogForwardedSettings("Grace.Server auth settings", forwardedAuthKeys);

                if (testRunId is not null && !useFixedTestPorts)
                {
                    // Grace.Server binds port 0, so the OS picks the port at bind time and nothing can take it first.
                    // It records the port it bound for the test host, and a restart binds that same port again so
                    // the test host's address stays valid. Aspire's proxy needs the port up front, so there's no
                    // Aspire endpoint here.
                    var listenAddressFile = GetGraceServerListenAddressFile(testRunId);
                    graceServer
                        .WithEnvironment(EnvironmentVariables.GraceListenAddressFile, listenAddressFile)
                        .WithEnvironment(context =>
                        {
                            context.EnvironmentVariables["ASPNETCORE_URLS"] = GetGraceServerTestListenUrl(listenAddressFile);
                        });
                }
                else if (isTestRun && !useFixedTestPorts)
                {
                    var graceTargetPort = GetAvailableTcpPort();

                    graceServer
                        .WithHttpEndpoint(targetPort: graceTargetPort, name: "http")
                        .WithEnvironment("ASPNETCORE_URLS", "http://127.0.0.1:" + graceTargetPort);
                }
                else
                {
                    graceServer
                        .WithEnvironment("ASPNETCORE_URLS", "https://+:5001;http://+:5000")
                        .WithEnvironment(EnvironmentVariables.GraceServerUri, "http://localhost:5000")
                        .WithHttpEndpoint(targetPort: 5000, name: "http")
                        .WithHttpsEndpoint(targetPort: 5001, name: "https");
                }

                if (!isAzureDebugRun)
                {
                    // -------------------------
                    // DebugLocal (default): containers/emulators
                    // -------------------------
                    Console.WriteLine("Configuring Grace.Server for DebugLocal with local emulators.");
                    // Both DebugLocal launchers set GRACE_TESTING. The isolated launcher also supplies a run id.
                    var hosted = testRunId is not null && isolatedRunId is null;
                    ConfigureLocalOperationsSql(builder, graceServer, hosted, testRunId, name => ResolveSetting(configuration, name));

                    graceServer.WithEnvironment(async context =>
                    {
                        var endpoint = await redisEndpoint.GetValueAsync(context.CancellationToken);
                        if (string.IsNullOrWhiteSpace(endpoint))
                        {
                            throw new InvalidOperationException("Aspire did not allocate the local Redis endpoint.");
                        }

                        var endpointUri = new Uri(endpoint);
                        context.EnvironmentVariables[EnvironmentVariables.RedisHost] = endpointUri.Host;
                        context.EnvironmentVariables[EnvironmentVariables.RedisPort] = endpointUri.Port.ToString();
                    });
                    var azuriteDataPath =
                        testRunId is null ? Path.Combine(stateRoot, "azurite") : GetTestRunAzuriteDirectory(testRunId);
                    var cosmosCertPath = CosmosCertificateDirectory;

                Directory.CreateDirectory(azuriteDataPath);
                Directory.CreateDirectory(cosmosCertPath);

                    var azuriteContainerName = runSuffix is null ? "azurite" : $"azurite-{runSuffix}";
                    var azurite = builder.AddContainer("azurite", "mcr.microsoft.com/azure-storage/azurite", "latest")
                        .WithContainerName(azuriteContainerName)
                        .WithArgs(
                            "azurite",
                            "--skipApiVersionCheck",
                            "--blobHost", "0.0.0.0",
                            "--queueHost", "0.0.0.0",
                            "--tableHost", "0.0.0.0")
                        .WithBindMount(azuriteDataPath, "/data")
                        //.WithLifetime(ContainerLifetime.Session)
                        .WithEnvironment("AZURITE_ACCOUNTS", "gracevcsdevelopment:Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==")
                        .WithEndpoint(targetPort: 10000, port: HostPort(10000), name: "blob", scheme: "http")
                        .WithEndpoint(targetPort: 10001, port: HostPort(10001), name: "queue", scheme: "http")
                        .WithEndpoint(targetPort: 10002, port: HostPort(10002), name: "table", scheme: "http");
                    if (isTestRun)
                    {
                        azurite.WithLifetime(ContainerLifetime.Session);
                    }
                    var azuriteBlobEndpoint = azurite.GetEndpoint("blob");
                    var azuriteQueueEndpoint = azurite.GetEndpoint("queue");
                    var azuriteTableEndpoint = azurite.GetEndpoint("table");
                    // On dynamic ports the Blob SDK needs an IP address to keep the Azurite account and container in the path.
                    var azuriteBlobHostAndPort = testRunId is not null && !useFixedTestPorts
                        ? ReferenceExpression.Create($"127.0.0.1:{azuriteBlobEndpoint.Property(EndpointProperty.Port)}")
                        : ReferenceExpression.Create($"{azuriteBlobEndpoint.Property(EndpointProperty.HostAndPort)}");
                    var azuriteQueueHostAndPort = azuriteQueueEndpoint.Property(EndpointProperty.HostAndPort);
                    var azuriteTableHostAndPort = azuriteTableEndpoint.Property(EndpointProperty.HostAndPort);

                    // Cosmos emulator
                    var cosmosDatabaseName = configuration[getConfigKey(EnvironmentVariables.AzureCosmosDBDatabaseName)] ?? "grace-dev";
                    var cosmosDbContainerName = configuration[getConfigKey(EnvironmentVariables.AzureCosmosDBContainerName)] ?? "grace-events";
                    const int cosmosGatewayHostPort = 8081;

#pragma warning disable ASPIRECOSMOSDB001
                    var cosmosEmulatorContainerName = runSuffix is null ? "cosmosdb-emulator" : $"cosmosdb-emulator-{runSuffix}";
                    var cosmos = builder.AddAzureCosmosDB("cosmos")
                        .RunAsEmulator(emulator =>
                        {
                            emulator
                                .WithContainerName(cosmosEmulatorContainerName)
                                //.WithLifetime(ContainerLifetime.Session)
                                .WithEnvironment("ACCEPT_EULA", "Y")
                                .WithEnvironment("AZURE_COSMOS_EMULATOR_PARTITION_COUNT", "10")
                                .WithEnvironment("AZURE_COSMOS_EMULATOR_ENABLE_DATA_PERSISTENCE", "false")
                                .WithEnvironment("AZURE_COSMOS_EMULATOR_IP_ADDRESS_OVERRIDE", "127.0.0.1")
                                .WithEnvironment("ENABLE_OTLP_EXPORTER", "true")
                                .WithEnvironment("LOG_LEVEL", "info")
                                .WithArgs("--protocol", "https")
                                .WithDataExplorer(HostPort(1234))
                                .WithGatewayPort(HostPort(cosmosGatewayHostPort));

                            if (isTestRun)
                            {
                                emulator.WithLifetime(ContainerLifetime.Session);
                            }
                        });
#pragma warning restore ASPIRECOSMOSDB001

                    var cosmosDatabase = cosmos.AddCosmosDatabase(cosmosDatabaseName);
                    AddReminderIndex(cosmosDatabase.AddContainer(cosmosDbContainerName, PrimaryPaths).Resource.ContainerProperties);

                    foreach (var libraryContainer in LibraryContainers)
                    {
                        _ = cosmosDatabase.AddContainer(libraryContainer.Key, libraryContainer.Value);
                    }

                    var cosmosConnStr = cosmos.Resource.ConnectionStringExpression;
                    var libraryTokenSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

                    graceServer
                        .WithParentRelationship(azurite)
                        .WithParentRelationship(cosmos)
                        .WithEnvironment(
                            EnvironmentVariables.AzureStorageConnectionString,
                            ReferenceExpression.Create(
                                $"DefaultEndpointsProtocol=http;AccountName=gracevcsdevelopment;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://{azuriteBlobHostAndPort}/gracevcsdevelopment;QueueEndpoint=http://{azuriteQueueHostAndPort}/gracevcsdevelopment;TableEndpoint=http://{azuriteTableHostAndPort}/gracevcsdevelopment;")
                        )
                        .WithEnvironment(EnvironmentVariables.AzureStorageKey,
                            "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==")
                        .WithEnvironment(EnvironmentVariables.AzureCosmosDBConnectionString, cosmosConnStr)
                        .WithEnvironment(EnvironmentVariables.AzureCosmosDBDatabaseName, cosmosDatabaseName)
                        .WithEnvironment(EnvironmentVariables.AzureCosmosDBContainerName, cosmosDbContainerName)
                        .WithEnvironment(EnvironmentVariables.LibrariesTokenSecret, libraryTokenSecret)
                        .WithEnvironment(EnvironmentVariables.GraceLogDirectory, logDirectory)
                        .WithEnvironment(EnvironmentVariables.DebugEnvironment, "Local");

                    if (testRunId is not null && !useFixedTestPorts)
                    {
                        // A run with its own run id, a hosted test run or an isolated DebugLocal stack, takes Service
                        // Bus only from its launcher: a topic only that run uses, and the test namespace's connection
                        // string. It never falls back to user secrets, a default topic, or the developer's namespace,
                        // so two stacks on one machine can't receive each other's events. The connection string is a
                        // setting of Grace.Server alone: the hosted harness adds it to Grace.Server itself, and an
                        // isolated stack's Grace.Server gets the one its launcher handed this process.
                        graceServer.WithEnvironment(EnvironmentVariables.AzureServiceBusNamespace, string.Empty);
                        // Isolated launchers own only the run's event topic. Never inherit a shared retry subscription.
                        graceServer.WithEnvironment(EnvironmentVariables.WebhookRetryTopic, string.Empty);
                        graceServer.WithEnvironment(EnvironmentVariables.WebhookRetrySubscription, string.Empty);
                        AddOptionalEnvironment(graceServer, EnvironmentVariables.AzureServiceBusConnectionString, isolatedServiceBusConnectionString, null);
                        AddOptionalEnvironment(graceServer, EnvironmentVariables.AzureServiceBusTopic, Environment.GetEnvironmentVariable(EnvironmentVariables.AzureServiceBusTopic), null);
                        AddOptionalEnvironment(graceServer, EnvironmentVariables.AzureServiceBusSubscription, Environment.GetEnvironmentVariable(EnvironmentVariables.AzureServiceBusSubscription), null);
                    }
                    else
                    {
                        graceServer
                            .WithEnvironment(EnvironmentVariables.AzureServiceBusConnectionString, ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusConnectionString))
                            .WithEnvironment(EnvironmentVariables.AzureServiceBusNamespace, ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusNamespace))
                            .WithEnvironment(EnvironmentVariables.AzureServiceBusTopic, ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusTopic) ?? Constants.GraceEventStreamTopic)
                            .WithEnvironment(EnvironmentVariables.AzureServiceBusSubscription, ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusSubscription) ?? "grace-server");
                        AddOptionalEnvironment(graceServer, EnvironmentVariables.WebhookRetryTopic, ResolveSetting(configuration, EnvironmentVariables.WebhookRetryTopic), null);
                        AddOptionalEnvironment(graceServer, EnvironmentVariables.WebhookRetrySubscription, ResolveSetting(configuration, EnvironmentVariables.WebhookRetrySubscription), null);
                    }
                    Console.WriteLine("Grace.Server DebugLocal environment configured:");
                    var fixedPorts = HostPort(cosmosGatewayHostPort) is not null;
                    Console.WriteLine(fixedPorts ? "  - Azurite at http://localhost:10000-10002" : "  - Azurite and Cosmos on Aspire-assigned host ports");
                    Console.WriteLine($"  - Azurite data at {azuriteDataPath}");
                    if (fixedPorts)
                    {
                        Console.WriteLine("  - Cosmos emulator at http://localhost:8081");
                    }
                    Console.WriteLine(testRunId is not null && !useFixedTestPorts
                        ? $"  - Service Bus: Azure, this run's topic '{Environment.GetEnvironmentVariable(EnvironmentVariables.AzureServiceBusTopic) ?? "<none supplied>"}'."
                        : "  - Service Bus: Azure.");
                    Console.WriteLine(isolatedRunId is null ? "  - Aspire dashboard at http://localhost:18888" : "  - No Aspire dashboard: an isolated stack runs without one.");
                    Console.WriteLine($"  - OTLP endpoint {otlpEndpoint}");
                }
                else
                {
                    // -------------------------
                    // DebugAzure: still run locally under debugger, but use REAL Azure resources
                    // -------------------------

                    Console.WriteLine("Configuring Grace.Server for DebugAzure with real Azure resources.");
                    var azureStorageConnectionString = ResolveSetting(configuration, EnvironmentVariables.AzureStorageConnectionString);
                    var azureStorageAccountName = ResolveSetting(configuration, EnvironmentVariables.AzureStorageAccountName);

                    if (!string.IsNullOrWhiteSpace(azureStorageAccountName))
                    {
                        // An explicitly selected account must not be displaced by an old user-level connection string.
                        azureStorageConnectionString = null;
                        Console.WriteLine($"Using Azure Storage account: {azureStorageAccountName}.");
                    }
                    else if (!string.IsNullOrWhiteSpace(azureStorageConnectionString))
                    {
                        Console.WriteLine("Using Azure Storage connection string from configuration.");
                    }
                    else
                    {
                        azureStorageAccountName = GetRequiredSetting(configuration, EnvironmentVariables.AzureStorageAccountName);
                    }

                    var cosmosdbEndpoint = GetRequiredSetting(configuration, EnvironmentVariables.AzureCosmosDBEndpoint);
                    Console.WriteLine($"Using Cosmos DB endpoint: {cosmosdbEndpoint}.");

                    var cosmosDatabaseName = GetRequiredSetting(configuration, EnvironmentVariables.AzureCosmosDBDatabaseName);
                    var cosmosContainerName = GetRequiredSetting(configuration, EnvironmentVariables.AzureCosmosDBContainerName);
                    var libraryTokenSecret = GetRequiredSetting(configuration, EnvironmentVariables.LibrariesTokenSecret);
                    var serviceBusConnectionString = ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusConnectionString);
                    var serviceBusNamespace = ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusNamespace);
                    if (string.IsNullOrWhiteSpace(serviceBusConnectionString) && string.IsNullOrWhiteSpace(serviceBusNamespace))
                    {
                        throw new InvalidOperationException(
                            $"DebugAzure requires '{EnvironmentVariables.AzureServiceBusConnectionString}' or '{EnvironmentVariables.AzureServiceBusNamespace}' for Grace events.");
                    }
                    var serviceBusTopic = ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusTopic);
                    var serviceBusSubscription = ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusSubscription);
                    var operationsSqlConnectionString = GetRequiredSetting(configuration, OperationsSqlConnectionStringSettingName);
                    var redisHost = ResolveSetting(configuration, EnvironmentVariables.RedisHost);
                    var redisPort = ResolveSetting(configuration, EnvironmentVariables.RedisPort);
                    var redisTls = ResolveSetting(configuration, EnvironmentVariables.RedisTls);
                    var redisUsername = ResolveSetting(configuration, EnvironmentVariables.RedisUsername);
                    var redisPassword = ResolveSetting(configuration, EnvironmentVariables.RedisPassword);
                    var redisCaCertificate = ResolveSetting(configuration, EnvironmentVariables.RedisCaCertificate);

                    if (!string.IsNullOrWhiteSpace(redisHost))
                    {
                        if (!IsTruthy(redisTls)
                            || string.IsNullOrWhiteSpace(redisPort)
                            || string.IsNullOrWhiteSpace(redisUsername)
                            || string.IsNullOrWhiteSpace(redisPassword)
                            || string.IsNullOrWhiteSpace(redisCaCertificate))
                        {
                            throw new InvalidOperationException(
                                "DebugAzure Redis requires explicit TLS, port, ACL username, password, and CA settings.");
                        }
                    }

                    graceServer
                        .WithEnvironment(OperationsSqlConnectionStringSettingName, operationsSqlConnectionString)
                        .WithEnvironment(OperationsSqlLocalOnlySettingName, "false")
                        .WithEnvironment(EnvironmentVariables.AzureStorageAccountName, azureStorageAccountName)
                        .WithEnvironment(EnvironmentVariables.AzureStorageConnectionString, azureStorageConnectionString)
                        .WithEnvironment(EnvironmentVariables.AzureCosmosDBEndpoint, cosmosdbEndpoint)
                        .WithEnvironment(EnvironmentVariables.AzureCosmosDBDatabaseName, cosmosDatabaseName)
                        .WithEnvironment(EnvironmentVariables.AzureCosmosDBContainerName, cosmosContainerName)
                        .WithEnvironment(EnvironmentVariables.LibrariesTokenSecret, libraryTokenSecret)
                        .WithEnvironment(EnvironmentVariables.AzureServiceBusConnectionString, serviceBusConnectionString)
                        .WithEnvironment(EnvironmentVariables.AzureServiceBusNamespace, serviceBusNamespace)
                        .WithEnvironment(EnvironmentVariables.AzureServiceBusTopic, serviceBusTopic)
                        .WithEnvironment(EnvironmentVariables.AzureServiceBusSubscription, serviceBusSubscription)
                        .WithEnvironment(EnvironmentVariables.WebhookRetryTopic, ResolveSetting(configuration, EnvironmentVariables.WebhookRetryTopic))
                        .WithEnvironment(EnvironmentVariables.WebhookRetrySubscription, ResolveSetting(configuration, EnvironmentVariables.WebhookRetrySubscription))
                        .WithEnvironment(EnvironmentVariables.RedisHost, redisHost ?? "127.0.0.1")
                        .WithEnvironment(EnvironmentVariables.RedisPort, redisPort ?? "6379")
                        .WithEnvironment(EnvironmentVariables.RedisTls, redisTls)
                        .WithEnvironment(EnvironmentVariables.RedisUsername, redisUsername)
                        .WithEnvironment(EnvironmentVariables.RedisPassword, redisPassword)
                        .WithEnvironment(EnvironmentVariables.RedisCaCertificate, redisCaCertificate)
                        .WithEnvironment(EnvironmentVariables.GraceLogDirectory, logDirectory)
                        .WithEnvironment(EnvironmentVariables.DebugEnvironment, "Azure");

                    Console.WriteLine("Grace.Server DebugAzure environment configured (no emulators started):");
                    Console.WriteLine("  - Azure Storage: using DefaultAzureCredential.");
                    Console.WriteLine("  - Azure Cosmos: using DefaultAzureCredential.");
                    Console.WriteLine("  - Azure Service Bus: using DefaultAzureCredential.");
                    Console.WriteLine(string.IsNullOrWhiteSpace(redisHost)
                        ? "  - Redis: using the local unauthenticated container."
                        : "  - Redis: using the TLS-authenticated infrastructure lab endpoint.");
                    Console.WriteLine("  - Aspire dashboard at http://localhost:18888");
                    Console.WriteLine($"  - OTLP endpoint {otlpEndpoint}");
                }
            }
            else
            {
                // =========================
                // PUBLISH MODE (deployment model)
                // =========================

                var cosmos = builder.AddAzureCosmosDB("cosmos");
                var cosmosDatabase = cosmos.AddCosmosDatabase(configuration[getConfigKey(EnvironmentVariables.AzureCosmosDBDatabaseName)] ?? "grace-dev");
                var primaryName = configuration[getConfigKey(EnvironmentVariables.AzureCosmosDBContainerName)] ?? "grace-events";
                AddReminderIndex(cosmosDatabase.AddContainer(primaryName, PrimaryPaths).Resource.ContainerProperties);
                cosmos.ConfigureInfrastructure(infrastructure =>
                {
                    var primary = infrastructure.GetProvisionableResources()
                        .OfType<Azure.Provisioning.CosmosDB.CosmosDBSqlContainer>()
                        .Single(container => container.Resource.ContainerName.Value == primaryName);
                    primary.Resource.IndexingPolicy.IncludedPaths.Add(new Azure.Provisioning.CosmosDB.CosmosDBIncludedPath { Path = "/*" });
                    Azure.Provisioning.BicepList<Azure.Provisioning.CosmosDB.CosmosDBCompositePath> paths = [
                        new Azure.Provisioning.CosmosDB.CosmosDBCompositePath { Path = "/_ts", Order = Azure.Provisioning.CosmosDB.CompositePathSortOrder.Ascending },
                        new Azure.Provisioning.CosmosDB.CosmosDBCompositePath { Path = "/id", Order = Azure.Provisioning.CosmosDB.CompositePathSortOrder.Ascending }
                    ];
                    primary.Resource.IndexingPolicy.CompositeIndexes.Add(paths);
                });

                foreach (var libraryContainer in LibraryContainers)
                {
                    _ = cosmosDatabase.AddContainer(libraryContainer.Key, libraryContainer.Value);
                }

                var storage = builder.AddAzureStorage("storage");
                var blobStorage = storage.AddBlobContainer("directoryversions");
                var diffStorage = storage.AddBlobContainer("diffs");
                var zipStorage = storage.AddBlobContainer("zipfiles");

                var serviceBus = builder.AddAzureServiceBus("servicebus");
                var serviceBusTopicName =
                    configuration[getConfigKey(EnvironmentVariables.AzureServiceBusTopic)]
                    ?? Constants.GraceEventStreamTopic;
                var graceEventSubscriptionName =
                    configuration[getConfigKey(EnvironmentVariables.AzureServiceBusSubscription)]
                    ?? "grace-server";
                _ = serviceBus.AddServiceBusTopic(GraceEventTopicResourceName, serviceBusTopicName)
                    .AddServiceBusSubscription(GraceEventSubscriptionResourceName, graceEventSubscriptionName);
                const string retryTopic = "gracewebhookretries";
                const string retrySubscription = "grace-server";
                _ = serviceBus.AddServiceBusTopic("grace-webhook-retry-topic", retryTopic)
                    .AddServiceBusSubscription("grace-webhook-retry-subscription", retrySubscription);

                var otlpEndpoint = configuration["grace:otlp_endpoint"] ?? "http://localhost:18889";
                var publishLogDirectory = configuration["grace:log_directory"] ?? "/tmp/grace-logs";
                // The publisher must bind this secret to the existing vault. Never embed a developer key in the manifest.
                var webhookEncryptionKey = builder.AddParameter("webhook-encryption-key", secret: true);

                var graceServer = builder.AddDotnetProject("grace-server", "..\\Grace.Server\\Grace.Server.fsproj")
                    .WithReference(cosmosDatabase)
                    .WithReference(blobStorage)
                    .WithReference(diffStorage)
                    .WithReference(zipStorage)
                    .WithReference(serviceBus)
                    .WithParentRelationship(redis)
                    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Production")
                    .WithEnvironment("DOTNET_ENVIRONMENT", "Production")
                    .WithEnvironment("OTLP_ENDPOINT_URL", otlpEndpoint)
                    .WithEnvironment(EnvironmentVariables.ApplicationInsightsConnectionString, configuration[getConfigKey(EnvironmentVariables.ApplicationInsightsConnectionString)] ?? string.Empty)
                    .WithEnvironment(EnvironmentVariables.GraceServerUri, configuration[getConfigKey(EnvironmentVariables.GraceServerUri)] ?? "https://localhost:5001")
                    .WithEnvironment(EnvironmentVariables.AzureCosmosDBDatabaseName, configuration[getConfigKey(EnvironmentVariables.AzureCosmosDBDatabaseName)] ?? "grace-dev")
                    .WithEnvironment(EnvironmentVariables.AzureCosmosDBContainerName, configuration[getConfigKey(EnvironmentVariables.AzureCosmosDBContainerName)] ?? "grace-events")
                    .WithEnvironment(EnvironmentVariables.LibrariesTokenSecret, configuration[getConfigKey(EnvironmentVariables.LibrariesTokenSecret)] ?? string.Empty)
                    .WithEnvironment("Grace__Webhooks__EncryptionKey", webhookEncryptionKey)
                    .WithEnvironment(EnvironmentVariables.DirectoryVersionContainerName, "directoryversions")
                    .WithEnvironment(EnvironmentVariables.DiffContainerName, "diffs")
                    .WithEnvironment(EnvironmentVariables.ZipFileContainerName, "zipfiles")
                    .WithEnvironment(EnvironmentVariables.RedisHost, "localhost")
                    .WithEnvironment(EnvironmentVariables.RedisPort, "6379")
                    .WithEnvironment(EnvironmentVariables.OrleansClusterId, configuration[getConfigKey(EnvironmentVariables.OrleansClusterId)] ?? "production")
                    .WithEnvironment(EnvironmentVariables.OrleansServiceId, configuration[getConfigKey(EnvironmentVariables.OrleansServiceId)] ?? "grace-prod")
                    .WithEnvironment(EnvironmentVariables.GracePubSubSystem, pubSubSystem)
                    .WithEnvironment(EnvironmentVariables.AzureServiceBusTopic, serviceBusTopicName)
                    .WithEnvironment(EnvironmentVariables.AzureServiceBusSubscription, configuration[getConfigKey(EnvironmentVariables.AzureServiceBusSubscription)] ?? "grace-server")
                    .WithEnvironment(EnvironmentVariables.GraceLogDirectory, publishLogDirectory)
                    .WithEnvironment(EnvironmentVariables.GraceAuthOidcAuthority, configuration[EnvironmentVariables.GraceAuthOidcAuthority])
                    .WithEnvironment(EnvironmentVariables.GraceAuthOidcAudience, configuration[EnvironmentVariables.GraceAuthOidcAudience])
                    .WithEnvironment(EnvironmentVariables.GraceAuthOidcCliClientId, configuration[EnvironmentVariables.GraceAuthOidcCliClientId])
                    .WithHttpEndpoint(targetPort: 5000, name: "http")
                    .WithHttpsEndpoint(targetPort: 5001, name: "https")
                    .AsHttp2Service()
                    .WithOtlpExporter();

                var forwardedAuthKeys = new List<string>();
                AddOptionalEnvironment(graceServer, configuration, EnvironmentVariables.GraceAuthOidcAuthority, forwardedAuthKeys);
                AddOptionalEnvironment(graceServer, configuration, EnvironmentVariables.GraceAuthOidcAudience, forwardedAuthKeys);
                var authorizationBootstrapSettings = ResolveAuthorizationBootstrapSettings(configuration, false);
                AddOptionalEnvironment(
                    graceServer,
                    EnvironmentVariables.GraceAuthzBootstrapSystemAdminUsers,
                    authorizationBootstrapSettings.Users,
                    forwardedAuthKeys);
                AddOptionalEnvironment(
                    graceServer,
                    EnvironmentVariables.GraceAuthzBootstrapSystemAdminGroups,
                    authorizationBootstrapSettings.Groups,
                    forwardedAuthKeys);
                LogForwardedSettings("Grace.Server auth settings", forwardedAuthKeys);

                Console.WriteLine("Grace.Server publish/production environment configured (Azure resources with MI by default).");
                Console.WriteLine("  - Redis remains local container");
                Console.WriteLine($"  - OTLP endpoint {otlpEndpoint}");
            }

            // Build + run with exit logging (normal + error) and elapsed time.
            using var appHost = builder.Build();
            var loggerFactory = appHost.Services.GetService(typeof(ILoggerFactory)) as ILoggerFactory
                                ?? LoggerFactory.Create(lb => lb.AddSimpleConsole());
            var logger = loggerFactory.CreateLogger("Grace.Aspire.AppHost");
            var sw = Stopwatch.StartNew();

            try
            {
                appHost.Run();
                sw.Stop();
                logger.LogInformation("Aspire host exited normally. elapsedMs={Elapsed}", sw.ElapsedMilliseconds);
                return 0;
            }
            catch (Exception ex)
            {
                sw.Stop();
                logger.LogError(ex, "Aspire host terminated with error. elapsedMs={Elapsed}", sw.ElapsedMilliseconds);
                return 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error starting Aspire host: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            return 1;
        }
    }

    internal static string? ResolveSetting(IConfiguration configuration, string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            value = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            value = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            value = configuration[name];
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            var key = Shared::Grace.Shared.Utilities.getConfigKey(name);
            value = configuration[key];
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string GetRequiredSetting(IConfiguration configuration, string name)
    {
        var value = ResolveSetting(configuration, name);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var key = Shared::Grace.Shared.Utilities.getConfigKey(name);
        throw new InvalidOperationException(
            $"Missing required setting '{name}' (or '{key}') for DebugAzure.");
    }

    private static void AddOptionalEnvironment<T>(
        IResourceBuilder<T> resource,
        IConfiguration configuration,
        string name,
        IList<string> forwardedKeys)
        where T : IResourceWithEnvironment
    {
        AddOptionalEnvironment(resource, name, ResolveSetting(configuration, name), forwardedKeys);
    }

    private static void AddOptionalEnvironment<T>(
        IResourceBuilder<T> resource,
        string name,
        string? value,
        IList<string>? forwardedKeys)
        where T : IResourceWithEnvironment
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            resource.WithEnvironment(name, value);
            forwardedKeys?.Add(name);
        }
    }

    internal static AuthorizationBootstrapSettings ResolveAuthorizationBootstrapSettings(
        IConfiguration configuration,
        bool allowDebugAzureOverride)
    {
        if (allowDebugAzureOverride)
        {
            var mode = Environment.GetEnvironmentVariable(DebugAzureBootstrapModeEnvironmentVariable);

            if (DebugAzureBootstrapModeSuppress.Equals(mode, StringComparison.Ordinal))
            {
                return new AuthorizationBootstrapSettings(null, null);
            }

            if (DebugAzureBootstrapModeExactUser.Equals(mode, StringComparison.Ordinal))
            {
                var exactUserId = Environment.GetEnvironmentVariable(DebugAzureBootstrapUserIdEnvironmentVariable);
                if (string.IsNullOrWhiteSpace(exactUserId) || exactUserId.Contains(';'))
                {
                    throw new InvalidOperationException(
                        $"{DebugAzureBootstrapModeExactUser} mode requires exactly one non-empty bootstrap user ID.");
                }

                return new AuthorizationBootstrapSettings(exactUserId, null);
            }

            if (!string.IsNullOrWhiteSpace(mode))
            {
                throw new InvalidOperationException($"Unsupported DebugAzure bootstrap mode '{mode}'.");
            }
        }

        return new AuthorizationBootstrapSettings(
            ResolveSetting(configuration, EnvironmentVariables.GraceAuthzBootstrapSystemAdminUsers),
            ResolveSetting(configuration, EnvironmentVariables.GraceAuthzBootstrapSystemAdminGroups));
    }

    private static void LogForwardedSettings(string label, IList<string> forwardedKeys)
    {
        if (forwardedKeys is { Count: > 0 })
        {
            Console.WriteLine($"{label}: {string.Join(", ", forwardedKeys)}.");
        }
        else
        {
            Console.WriteLine($"{label}: none detected.");
        }
    }

    private static int GetAvailableTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
