extern alias Shared;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Redis;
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
using System.Text.Json;
using static Grace.Types.Common;
using static Shared::Grace.Shared.Constants;

public partial class Program
{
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
    private const string OperationsSqlConnectionStringSettingName = "grace__operations__sql__connectionstring";
    internal const string DebugAzureBootstrapModeEnvironmentVariable = "GRACE_DEBUGAZURE_BOOTSTRAP_MODE";
    internal const string DebugAzureBootstrapUserIdEnvironmentVariable = "GRACE_DEBUGAZURE_BOOTSTRAP_USER_ID";
    internal const string DebugAzureBootstrapModeSuppress = "Suppress";
    internal const string DebugAzureBootstrapModeExactUser = "ExactUser";

    internal sealed record AuthorizationBootstrapSettings(string? Users, string? Groups);

    /// <summary>Holds local emulator data, logs, and config for DebugLocal and test runs.</summary>
    internal static string LocalStateRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grace", "aspire");

    /// <summary>Holds a folder of disposable state for each test run.</summary>
    internal static string TestRunsRoot => Path.Combine(LocalStateRoot, "test-runs");

    /// <summary>Holds one test run's disposable state, such as its Azurite data, apart from every other run's.</summary>
    internal static string GetTestRunStateRoot(string runId) => Path.Combine(TestRunsRoot, runId);

    /// <summary>Holds a folder of Grace.Server logs for each test run.</summary>
    internal static string TestRunLogsRoot => Path.Combine(LocalStateRoot, "logs", "test-runs");

    /// <summary>Holds one test run's Grace.Server logs, so its failure diagnostics read its own newest log.</summary>
    internal static string GetTestRunLogDirectory(string runId) => Path.Combine(TestRunLogsRoot, runId);

    /// <summary>Names the file where a test run's Grace.Server records the address it bound.</summary>
    internal static string GetGraceServerListenAddressFile(string runId) =>
        Path.Combine(GetTestRunStateRoot(runId), "grace-server.address");

    /// <summary>Gives a test run's Grace.Server port 0 at its first launch, and the port that launch bound at every
    /// later launch, so a restart keeps the address the test host already uses.</summary>
    internal static string GetGraceServerTestListenUrl(string listenAddressFile)
    {
        var recorded = Shared::Grace.Shared.Utilities.tryReadListenAddress(listenAddressFile);
        var port = FSharpOption<Uri>.get_IsSome(recorded) ? recorded.Value.Port : 0;
        return "http://127.0.0.1:" + port;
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

            IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

            // Run-mode switch:
            //   - Local (default): containers/emulators for Azurite, Cosmos emulator, ServiceBus emulator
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
                Environment.GetEnvironmentVariable("GRACE_TESTING") is string testValue
                && (testValue.Equals("1", StringComparison.OrdinalIgnoreCase)
                    || testValue.Equals("true", StringComparison.OrdinalIgnoreCase));
            var runSuffix = isTestRun
                ? (Environment.GetEnvironmentVariable("GRACE_TEST_RUN_ID") ?? Guid.NewGuid().ToString("N"))
                : null;
            // Only the hosted test harness supplies GRACE_TEST_RUN_ID, and only its runs get disposable per-run folders.
            // DebugLocal also sets GRACE_TESTING, and it must keep reusing the same Azurite data and log folder.
            var testRunId = isTestRun && Environment.GetEnvironmentVariable("GRACE_TEST_RUN_ID") is { Length: > 0 } suppliedRunId
                ? suppliedRunId
                : null;
            static bool IsTruthy(string? value) =>
                !string.IsNullOrWhiteSpace(value)
                && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("yes", StringComparison.OrdinalIgnoreCase));
            var skipServiceBus = isTestRun && IsTruthy(Environment.GetEnvironmentVariable("GRACE_TEST_SKIP_SERVICEBUS"));
            var useFixedTestPorts = isTestRun && IsTruthy(Environment.GetEnvironmentVariable("GRACE_TEST_FIXED_PORTS"));
            var pubSubSystem = skipServiceBus ? "UnknownPubSubProvider" : "AzureServiceBus";

            // A test run lets Aspire pick each emulator's host port, so runs from other worktrees, and DebugLocal, can
            // run beside it. GRACE_TEST_FIXED_PORTS keeps the DebugLocal ports for a test run started by hand.
            int? HostPort(int port) => isTestRun && !useFixedTestPorts ? null : port;

            // Redis: keep local container for both run modes (Local + Azure debug), and even in publish mode if you like.
            var redisContainerName = runSuffix is null ? "redis" : $"redis-{runSuffix}";
            var redis = builder.AddContainer("redis", "redis", "8.6.3")
                .WithContainerName(redisContainerName)
                //.WithLifetime(ContainerLifetime.Session)
                .WithEnvironment("ACCEPT_EULA", "Y")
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
                var otlpEndpoint = configuration["grace:otlp_endpoint"] ?? "http://localhost:18889";
                var stateRoot = LocalStateRoot;
                var logDirectory =
                    testRunId is null ? Path.Combine(stateRoot, "logs") : GetTestRunLogDirectory(testRunId);

                Directory.CreateDirectory(stateRoot);
                Directory.CreateDirectory(logDirectory);

                // Hosted test runs don't host Grace.Cache: no test uses it, and the tests that need a cache start their
                // own on port 0. Without Cache__DatabasePath it would exit at startup, and with it, runs from separate
                // worktrees would share one cache database. A GRACE_TEST_FIXED_PORTS run keeps it, as before.
                IResourceBuilder<Aspire.Hosting.Dotnet.DotnetProjectResource>? graceCache = null;
                if (testRunId is null || useFixedTestPorts)
                {
                    var cacheTargetPort = GetAvailableTcpPort();
                    var cacheUrl = "http://127.0.0.1:" + cacheTargetPort;
                    graceCache = builder.AddDotnetProject("grace-cache", "..\\Grace.Cache\\Grace.Cache.fsproj")
                        .WithEnvironment("ASPNETCORE_URLS", cacheUrl)
                        .WithHttpEndpoint(targetPort: cacheTargetPort, name: "http");
                    var forwardedCacheKeys = new List<string>();
                    AddOptionalEnvironment(graceCache, configuration, "Cache__DatabasePath", forwardedCacheKeys);
                    AddOptionalEnvironment(graceCache, configuration, "Cache__ManagedRoot", forwardedCacheKeys);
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
                    .WithEnvironment("OTLP_ENDPOINT_URL", otlpEndpoint)
                    .WithEnvironment(EnvironmentVariables.ApplicationInsightsConnectionString, configuration[getConfigKey(EnvironmentVariables.ApplicationInsightsConnectionString)] ?? string.Empty)
                    .WithEnvironment(EnvironmentVariables.DirectoryVersionContainerName, "directoryversions")
                    .WithEnvironment(EnvironmentVariables.DiffContainerName, "diffs")
                    .WithEnvironment(EnvironmentVariables.ZipFileContainerName, "zipfiles")
                    .WithEnvironment(EnvironmentVariables.OrleansClusterId, orleansClusterId)
                    .WithEnvironment(EnvironmentVariables.OrleansServiceId, orleansServiceId)
                    .WithEnvironment(EnvironmentVariables.GracePubSubSystem, pubSubSystem)
                    .AsHttp2Service()
                    .WithOtlpExporter();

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
                        testRunId is null ? Path.Combine(stateRoot, "azurite") : Path.Combine(GetTestRunStateRoot(testRunId), "azurite");
                    var cosmosCertPath = Path.Combine(stateRoot, "cosmos-cert");
                    var serviceBusConfigPath = Path.Combine(stateRoot, "servicebus");

                Directory.CreateDirectory(azuriteDataPath);
                Directory.CreateDirectory(cosmosCertPath);
                Directory.CreateDirectory(serviceBusConfigPath);

                var serviceBusTopicName =
                    ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusTopic)
                    ?? Constants.GraceEventStreamTopic;
                var serviceBusSubscriptionName =
                    ResolveSetting(configuration, EnvironmentVariables.AzureServiceBusSubscription)
                    ?? "grace-server";

                // Create Service Bus emulator config (when enabled for tests)
                string? serviceBusConfigFile = null;
                if (!skipServiceBus)
                {
                    serviceBusConfigFile = Path.Combine(
                        serviceBusConfigPath,
                        $"config_{Process.GetCurrentProcess().Id}_{Guid.NewGuid():N}.json");
                    CreateServiceBusConfiguration(serviceBusConfigFile, configuration);
                }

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
                    var azuriteBlobHostAndPort = azuriteBlobEndpoint.Property(EndpointProperty.HostAndPort);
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
                    _ = cosmosDatabase.AddContainer(cosmosDbContainerName, "/PartitionKey");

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

                    if (!skipServiceBus)
                    {
                        // Service Bus emulator
                        var serviceBusSqlPassword = configuration["grace:azure_service_bus:sqlpassword"] ?? "SqlIsAwesome1!";
                        var serviceBusConfigFilePath =
                            serviceBusConfigFile ?? throw new InvalidOperationException("Service Bus config file was not created.");

                        var serviceBusSqlResourceName = runSuffix is null ? "servicebus-sql" : $"servicebus-sql-{runSuffix}";
                        var serviceBusSql = builder.AddContainer(serviceBusSqlResourceName, "mcr.microsoft.com/mssql/server", "2022-latest")
                            .WithContainerName(serviceBusSqlResourceName)
                            .WithEnvironment("ACCEPT_EULA", "Y")
                            .WithEnvironment("MSSQL_SA_PASSWORD", serviceBusSqlPassword)
                            //.WithLifetime(ContainerLifetime.Session)
                            .WithEndpoint(targetPort: 1433, name: "sql", scheme: "tcp");
                        if (isTestRun)
                        {
                            serviceBusSql.WithEnvironment("MSSQL_MEMORY_LIMIT_MB", "1024");
                        }
                        else
                        {
                            var memoryLimit = configuration["grace:azure_service_bus:sqlmemory"];
                            if (!string.IsNullOrWhiteSpace(memoryLimit))
                            {
                                serviceBusSql.WithEnvironment("MSSQL_MEMORY_LIMIT_MB", memoryLimit);
                            }
                        }
                        if (isTestRun)
                        {
                            serviceBusSql.WithLifetime(ContainerLifetime.Session);
                        }

                        var serviceBusSqlEndpoint = serviceBusSql.GetEndpoint("sql");

                        var serviceBusEmulatorResourceName = runSuffix is null ? "servicebus-emulator" : $"servicebus-emulator-{runSuffix}";
                        var serviceBusEmulator = builder.AddContainer(serviceBusEmulatorResourceName, "mcr.microsoft.com/azure-messaging/servicebus-emulator", "latest")
                            .WithContainerName(serviceBusEmulatorResourceName)
                            .WithParentRelationship(serviceBusSql)
                            .WithEnvironment("ACCEPT_EULA", "Y")
                            .WithEnvironment("MSSQL_SA_PASSWORD", serviceBusSqlPassword)
                            .WithEnvironment("SQL_SERVER", serviceBusSqlResourceName)
                            .WithEnvironment("SQL_WAIT_INTERVAL", "10")
                            //.WithLifetime(ContainerLifetime.Session)
                            .WithBindMount(serviceBusConfigFilePath, "/ServiceBus_Emulator/ConfigFiles/Config.json")
                            .WithEndpoint(targetPort: 5672, port: HostPort(5672), name: "amqp", scheme: "amqp")
                            .WithEndpoint(targetPort: 5300, port: HostPort(5300), name: "management", scheme: "http");
                        if (isTestRun)
                        {
                            serviceBusEmulator.WithLifetime(ContainerLifetime.Session);
                        }

                        var serviceBusAmqpEndpoint = serviceBusEmulator.GetEndpoint("amqp");
                        var serviceBusHostAndPort = serviceBusAmqpEndpoint.Property(EndpointProperty.HostAndPort);

                        graceServer
                            .WithParentRelationship(serviceBusEmulator)
                            .WithEnvironment(
                                EnvironmentVariables.AzureServiceBusConnectionString,
                                ReferenceExpression.Create(
                                    $"Endpoint=sb://{serviceBusHostAndPort};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;"
                                )
                            )
                            .WithEnvironment(EnvironmentVariables.AzureServiceBusNamespace, "sbemulatorns")
                            .WithEnvironment(EnvironmentVariables.AzureServiceBusTopic, serviceBusTopicName)
                            .WithEnvironment(EnvironmentVariables.AzureServiceBusSubscription, serviceBusSubscriptionName);

                        graceServer.WithEnvironment(async context =>
                        {
                            var sqlEndpoint = await serviceBusSqlEndpoint.GetValueAsync(context.CancellationToken);
                            var sqlEndpointUri = new Uri(sqlEndpoint ?? throw new InvalidOperationException("Operations SQL endpoint was not allocated."));
                            var sqlDataSource = BuildSqlTcpDataSource(sqlEndpointUri.Host, sqlEndpointUri.Port);
                            context.EnvironmentVariables[OperationsSqlConnectionStringSettingName] =
                                $"Server={sqlDataSource};Initial Catalog=GraceOperations;User ID=sa;Password={serviceBusSqlPassword};TrustServerCertificate=True;Encrypt=False;";
                        });
                    }
                    else
                    {
                        Console.WriteLine("Skipping Service Bus emulator for this test run (GRACE_TEST_SKIP_SERVICEBUS=1).");
                    }

                    Console.WriteLine("Grace.Server DebugLocal environment configured:");
                    var fixedPorts = HostPort(cosmosGatewayHostPort) is not null;
                    Console.WriteLine(fixedPorts ? "  - Azurite at http://localhost:10000-10002" : "  - Azurite, Cosmos, and Service Bus on Aspire-assigned host ports");
                    Console.WriteLine($"  - Azurite data at {azuriteDataPath}");
                    if (fixedPorts)
                    {
                        Console.WriteLine("  - Cosmos emulator at http://localhost:8081");
                    }
                    if (!skipServiceBus)
                    {
                        if (fixedPorts)
                        {
                            Console.WriteLine("  - Service Bus emulator at amqp://localhost:5672");
                        }
                        Console.WriteLine($"  - Service Bus config at {serviceBusConfigFile}");
                    }
                    Console.WriteLine("  - Aspire dashboard at http://localhost:18888");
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
                _ = cosmosDatabase.AddContainer(configuration[getConfigKey(EnvironmentVariables.AzureCosmosDBContainerName)] ?? "grace-events", "/PartitionKey");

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

                var otlpEndpoint = configuration["grace:otlp_endpoint"] ?? "http://localhost:18889";
                var publishLogDirectory = configuration["grace:log_directory"] ?? "/tmp/grace-logs";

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

    internal static string BuildSqlTcpDataSource(object host, object port)
    {
        var hostValue = Convert.ToString(host)?.Trim();
        var portValue = Convert.ToString(port)?.Trim();

        if (string.IsNullOrWhiteSpace(hostValue))
        {
            throw new ArgumentException("SQL host is required.", nameof(host));
        }

        if (string.IsNullOrWhiteSpace(portValue))
        {
            throw new ArgumentException("SQL port is required.", nameof(port));
        }

        var normalizedHost = hostValue.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)
            ? hostValue.Substring(4)
            : hostValue;

        if (normalizedHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || normalizedHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = IPAddress.Loopback.ToString();
        }

        return $"tcp:{normalizedHost},{portValue}";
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
        IList<string> forwardedKeys)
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

    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = null
    };

    /// <summary>
    /// Creates the Service Bus Emulator configuration file with namespace, topics, and subscriptions.
    /// </summary>
    private static void CreateServiceBusConfiguration(string configFilePath, IConfiguration configuration)
    {
        var topicName =
            ResolveSetting(configuration, Constants.EnvironmentVariables.AzureServiceBusTopic)
            ?? Constants.GraceEventStreamTopic;
        var subscriptionName =
            ResolveSetting(configuration, Constants.EnvironmentVariables.AzureServiceBusSubscription)
            ?? "grace-server";
        var testSubscriptionName = $"{subscriptionName}-tests";

        var config = new
        {
            UserConfig = new
            {
                Namespaces = new[]
                {
                    new
                    {
                        Name = "sbemulatorns",
                        Queues = Array.Empty<object>(),
                        Topics = new object[]
                        {
                            new
                            {
                                Name = topicName,
                                Properties = new
                                {
                                    DefaultMessageTimeToLive = "PT1H",
                                    DuplicateDetectionHistoryTimeWindow = "PT20S",
                                    RequiresDuplicateDetection = false
                                },
                                Subscriptions = new[]
                                {
                                    new
                                    {
                                        Name = subscriptionName,
                                        Properties = new
                                        {
                                            DeadLetteringOnMessageExpiration = false,
                                            DefaultMessageTimeToLive = "PT1H",
                                            LockDuration = "PT1M",
                                            MaxDeliveryCount = 10,
                                            ForwardDeadLetteredMessagesTo = "",
                                            ForwardTo = "",
                                            RequiresSession = false
                                        },
                                        Rules = Array.Empty<object>()
                                    },
                                    new
                                    {
                                        Name = testSubscriptionName,
                                        Properties = new
                                        {
                                            DeadLetteringOnMessageExpiration = false,
                                            DefaultMessageTimeToLive = "PT1H",
                                            LockDuration = "PT1M",
                                            MaxDeliveryCount = 10,
                                            ForwardDeadLetteredMessagesTo = "",
                                            ForwardTo = "",
                                            RequiresSession = false
                                        },
                                        Rules = Array.Empty<object>()
                                    }
                                }
                            }
                        }
                    }
                },
                Logging = new
                {
                    Type = "Console"
                }
            }
        };

        var json = JsonSerializer.Serialize(config, jsonOptions);
        var existingJson = File.Exists(configFilePath) ? File.ReadAllText(configFilePath) : null;
        if (existingJson != json)
        {
            Console.WriteLine($"Creating Service Bus Emulator config at {configFilePath}:\n{json}");
            File.WriteAllText(configFilePath, json);
        }
    }
}
