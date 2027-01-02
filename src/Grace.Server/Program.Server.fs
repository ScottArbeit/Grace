namespace Grace.Server

open Azure.Core
open Azure.Data.Tables
open Azure.Identity
open Azure.Storage.Blobs
open dotenv.net
open Grace.Actors.Interfaces
open Grace.Server.ApplicationContext
open Grace.Shared
open Grace.Shared.AzureEnvironment
open Grace.Shared.Constants
open Grace.Types.Common
open Grace.Shared.Utilities
open MessagePack
open Microsoft.AspNetCore
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Options
open Orleans
open Orleans.Clustering.AzureStorage
open Orleans.Hosting
open Orleans.Configuration
open Orleans.Persistence
open Orleans.Persistence.Cosmos
open Orleans.Runtime
open Orleans.Serialization
open Orleans.Storage
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Linq
open System.Net.Http
open System.Net.Security
open System.Security.Cryptography.X509Certificates
open System.Security.Authentication
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Grace.Actors
open Microsoft.AspNetCore.Builder
open System.Diagnostics
open System.Globalization
open Azure.Storage

/// Contains Grace Server orleans fsharp fix behavior and supporting helpers.
module OrleansFsharpFix =
    // Grace.Orleans.CodeGen is the name of the C# codegen project.
    [<assembly: Orleans.ApplicationPartAttribute("Grace.Orleans.CodeGen")>]
    do ()

/// Configures the shared actor store independently of the Library stores.
module internal ActorStorage =
    /// Build the actor store serializer without opening a connection.
    let clientOptions () =
        CosmosClientOptions(
            ApplicationName = "Grace.Server",
            LimitToEndpoint = false,
            UseSystemTextJsonSerializerWithOptions = Grace.Actors.BranchStorage.options
        )

    /// Observe both executor overloads before Orleans replaces the SDK exception with text.
    let configureSizeDiagnostics (options: CosmosGrainStorageOptions) =
        let inner = options.OperationExecutor

        options.OperationExecutor <-
            { new ICosmosOperationExecutor with
                member _.ExecuteOperation<'Arg, 'Result>(operation: Func<'Arg, Task<'Result>>, arg: 'Arg) =
                    DirectoryVersionWrite.execute (fun () -> inner.ExecuteOperation(operation, arg))

                member _.ExecuteOperation<'Arg, 'Result>(operation: Func<'Arg, Task<'Result>>, arg: 'Arg, cancellationToken: CancellationToken) =
                    DirectoryVersionWrite.execute (fun () -> inner.ExecuteOperation(operation, arg, cancellationToken))
            }

/// Contains Grace Server program behavior and supporting helpers.
module Program =

    /// Bind the receipt to the configured deployment without putting configuration values in the Blob name.
    let internal completionScope (configuration: IConfiguration) =
        let values =
            [|
                EnvironmentVariables.OrleansServiceId
                EnvironmentVariables.OrleansClusterId
                EnvironmentVariables.AzureCosmosDBDatabaseName
                EnvironmentVariables.AzureCosmosDBContainerName
            |]
            |> Array.map (fun key -> configuration[getConfigKey key])

        if values |> Array.exists String.IsNullOrWhiteSpace then
            invalidOp "Missing Recompute completion scope."

        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(values)
        |> System.Security.Cryptography.SHA256.HashData
        |> Convert.ToHexString

    /// Use only the existing private ZIP container. Do not create a container or change access on shutdown.
    let private saveCompletion (configuration: IConfiguration) (token: CancellationToken) (instance: Guid) =
        task {
            let name = configuration[getConfigKey EnvironmentVariables.ZipFileContainerName]

            if String.IsNullOrWhiteSpace name then
                invalidOp "Missing Recompute completion container."

            let container = Grace.Actors.Context.blobServiceClient.GetBlobContainerClient(name)
            let receipt = Grace.Actors.RecomputeCompletion.Receipt(completionScope configuration, instance)

            /// A write which lost its reply may have succeeded. Never replace the old object.
            let create (path: string) (body: string) =
                let options =
                    Azure.Storage.Blobs.Models.BlobUploadOptions(Conditions = Azure.Storage.Blobs.Models.BlobRequestConditions(IfNoneMatch = Azure.ETag.All))

                container.GetBlobClient(path).UploadAsync(BinaryData(body), options, token) :> Task

            /// A missing or inaccessible record leaves completion unconfirmed.
            let read (path: string) =
                task {
                    let! response = container.GetBlobClient(path).DownloadContentAsync(token)
                    return Some(response.Value.Content.ToString())
                }

            let! confirmed = receipt.Confirm(create, read)

            if not confirmed then
                invalidOp "Could not confirm Recompute completion."
        }
        :> Task

    /// Stop after the subscriber drains and before Orleans stops. Wait only within the host's shutdown budget.
    type private CompletionService(configuration: IConfiguration, logger: ILogger<CompletionService>) =
        let registry = Grace.Actors.RecomputeCompletion.registry

        interface IHostedService with
            member _.StartAsync _ =
                Grace.Actors.RecomputeCompletion.confirmed <-
                    fun instance ->
                        let receipt = Grace.Actors.RecomputeCompletion.Receipt(completionScope configuration, instance)

                        receipt.Exists(fun path ->
                            task {
                                let name = configuration[getConfigKey EnvironmentVariables.ZipFileContainerName]
                                let container = Grace.Actors.Context.blobServiceClient.GetBlobContainerClient(name)
                                let! response = container.GetBlobClient(path).DownloadContentAsync()
                                return Some(response.Value.Content.ToString())
                            })

                Task.CompletedTask

            member _.StopAsync token =
                task {
                    try
                        do! registry.Complete(saveCompletion configuration token, token)
                    with ex ->
                        logger.LogWarning(ex, "Recompute shutdown completion remains unconfirmed.")
                }
                :> Task

    /// Library Control requires exactly one /PartitionKey path.
    let internal validateScalarCosmosPartitionKey containerName (paths: IReadOnlyList<string>) =
        if
            isNull paths
            || paths.Count <> 1
            || not (String.Equals(paths[0], "/PartitionKey", StringComparison.Ordinal))
        then
            let actual = if isNull paths then "unavailable" else String.Join(", ", paths)

            raise (
                OrleansConfigurationException(
                    $"Cosmos container '{containerName}' requires the single partition-key path /PartitionKey. Actual paths: {actual}."
                )
            )

    /// Represents file logger used by Grace Server APIs and background services.
    type FileLogger(name: string, minLevel: LogLevel, writer: StreamWriter, scopeProvider: unit -> IExternalScopeProvider) =
        let emptyScope =
            { new IDisposable with
                /// Releases the no-op logger scope used before real logging is configured.
                member _.Dispose() = ()
            }

        interface ILogger with
            /// Keeps early startup logging disabled until the configured logger factory is available.
            member _.IsEnabled level = level >= minLevel

            /// Returns a no-op logging scope for early startup logger calls.
            member _.BeginScope<'TState>(state: 'TState) : IDisposable =
                match scopeProvider () with
                | null -> emptyScope
                | provider -> provider.Push(state)

            /// Ignores early startup log entries before the configured logger factory is available.
            member _.Log<'TState>(level: LogLevel, eventId: EventId, state: 'TState, ex: exn, formatter: Func<'TState, exn, string>) =
                if level >= minLevel && not (isNull formatter) then
                    let message = formatter.Invoke(state, ex)

                    let scopes =
                        match scopeProvider () with
                        | null -> String.Empty
                        | provider ->
                            let items = ResizeArray<string>()
                            provider.ForEachScope((fun scope _ -> items.Add(scope.ToString())), ())

                            if items.Count = 0 then
                                String.Empty
                            else
                                let connector = " => "
                                $" [Scope: {String.Join(connector, items)}]"

                    let exceptionText = if isNull ex then String.Empty else Environment.NewLine + ex.ToString()

                    lock writer (fun () ->
                        writer.WriteLine($"{DateTime.UtcNow:O} [{level}] {name}: {message}{scopes}{exceptionText}")
                        writer.Flush())

    /// Represents file logger provider used by Grace Server APIs and background services.
    type FileLoggerProvider(filePath: string, minLevel: LogLevel) =
        let fileStream =
            try
                new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)
            with :? IOException ->
                raise (InvalidOperationException($"Log file '{filePath}' already exists; refusing to overwrite."))

        let writer = new StreamWriter(fileStream)
        let mutable scopeProvider: IExternalScopeProvider = new LoggerExternalScopeProvider()

        do writer.AutoFlush <- true

        interface ILoggerProvider with
            /// Creates deferred loggers that resolve their real logger after the factory is assigned.
            member _.CreateLogger(categoryName) = new FileLogger(categoryName, minLevel, writer, (fun () -> scopeProvider)) :> ILogger
            /// Disposes the configured logger factory once the provider is torn down.
            member _.Dispose() = writer.Dispose()

        interface ISupportExternalScope with
            /// Accepts the external scope provider required by the `ILoggerProvider` contract.
            member _.SetScopeProvider(provider) =
                scopeProvider <-
                    match provider with
                    | null -> new LoggerExternalScopeProvider() :> IExternalScopeProvider
                    | _ -> provider

    let private defaultAzureCredential = lazy (DefaultAzureCredential())

    // Load environment variables from .env file, if it exists.
    let envPaths =
        [|
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".env") // during debug
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".env")
        |] // during debug

    for envPath in envPaths do
        let path = Path.GetFullPath(envPath)
        logToConsole $"Checking for .env file at {path}."

        if File.Exists(path) then
            logToConsole $"Loading environment variables from {path}."
            DotEnv.Load(DotEnvOptions(envFilePaths = [| path |], ignoreExceptions = true))

    /// Reads the Orleans silo and gateway ports a hosted test run assigns. Without them the silo keeps Orleans' default
    /// ports, as DebugLocal and deployed servers do. Setting only one, or a value that isn't a port, stops startup.
    let tryGetOrleansPorts (configuration: IConfiguration) =
        let read name =
            match configuration[getConfigKey name] with
            | value when String.IsNullOrWhiteSpace value -> None
            | value ->
                match Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
                | true, port when port >= 1 && port <= 65535 -> Some port
                | _ -> invalidOp $"{name} must be a port number from 1 to 65535, not '{value}'."

        match read EnvironmentVariables.OrleansSiloPort, read EnvironmentVariables.OrleansGatewayPort with
        | Some siloPort, Some gatewayPort when siloPort = gatewayPort ->
            invalidOp $"{EnvironmentVariables.OrleansSiloPort} and {EnvironmentVariables.OrleansGatewayPort} must be different ports."
        | Some siloPort, Some gatewayPort -> Some(siloPort, gatewayPort)
        | None, None -> None
        | _ -> invalidOp $"Set both {EnvironmentVariables.OrleansSiloPort} and {EnvironmentVariables.OrleansGatewayPort}, or neither."

    /// Describes each Orleans port that this silo doesn't hold alone. Orleans listens with
    /// SO_REUSEADDR, so on Windows a second silo starts on a port another silo holds without an error, and the first
    /// silo gets the connections, including clients of the second silo's cluster. Exactly one listener on a port means
    /// this silo holds it alone.
    let describeSharedOrleansPorts (listeners: System.Net.IPEndPoint seq) (siloPort: int) (gatewayPort: int) =
        [ "silo", siloPort; "gateway", gatewayPort ]
        |> List.choose (fun (name, port) ->
            match listeners |> Seq.filter (fun listener -> listener.Port = port) |> Seq.length with
            | 1 -> None
            | count -> Some $"Orleans {name} port {port} has {count} listeners on this machine")

    /// Binds the configured silo and gateway ports to loopback and stops startup if another listener shares either port.
    /// The AppHost supplies a leased port pair for hosted tests whose single-silo clusters stay on this machine.
    let useOrleansPorts (siloBuilder: ISiloBuilder) (siloPort: int) (gatewayPort: int) =
        siloBuilder
            .Configure<EndpointOptions>(fun (options: EndpointOptions) ->
                options.AdvertisedIPAddress <- System.Net.IPAddress.Loopback
                options.SiloPort <- siloPort
                options.GatewayPort <- gatewayPort)
            // Orleans binds both ports before the Active stage, where startup tasks run by default.
            .AddStartupTask(fun _ _ ->
                let listeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()

                match describeSharedOrleansPorts listeners siloPort gatewayPort with
                | [] -> Task.CompletedTask
                | shared ->
                    invalidOp (
                        String.Join("; ", shared)
                        + ". Another process shares the port, so clients of this cluster could reach another one. Stop the process listening on it."
                    ))
        |> ignore

    /// Chooses the blob container for saved diffs: the configured name, or `diffs` when it is missing or blank. The
    /// environment variable needs no separate read, because environment variables are the last configuration source.
    /// DiffBlobGrainStorage creates the container when it first writes a diff, so startup doesn't.
    let internal getDiffContainerName (configuration: IConfiguration) =
        let configuredDiffContainerName = configuration[getConfigKey EnvironmentVariables.DiffContainerName]

        if String.IsNullOrWhiteSpace configuredDiffContainerName then
            "diffs"
        else
            configuredDiffContainerName

    /// Configures and builds the generic host for the Grace server application.
    let createHostBuilder (args: string[]) (configuration: IConfiguration) =
        let storageEndpoints = AzureEnvironment.storageEndpoints

        let azureStorageConnectionString =
            match storageEndpoints.ConnectionString with
            | Some value -> value
            | None -> Environment.GetEnvironmentVariable EnvironmentVariables.AzureStorageConnectionString

        let azureCosmosDBConnectionString =
            match AzureEnvironment.cosmosConnectionString with
            | Some value -> value
            | None -> Environment.GetEnvironmentVariable EnvironmentVariables.AzureCosmosDBConnectionString

        let hasAzureStorageConnectionString = not <| String.IsNullOrWhiteSpace azureStorageConnectionString

        let debugEnvironment = configuration[getConfigKey EnvironmentVariables.DebugEnvironment]
        let isLocalDebug = String.Equals(debugEnvironment, "Local", StringComparison.OrdinalIgnoreCase)
        let isAzureDebug = String.Equals(debugEnvironment, "Azure", StringComparison.OrdinalIgnoreCase)

        let orleansClusterId = configuration[getConfigKey EnvironmentVariables.OrleansClusterId]
        let orleansServiceId = configuration[getConfigKey EnvironmentVariables.OrleansServiceId]
        let orleansPorts = tryGetOrleansPorts configuration

        /// Lowers Azure Table retry timeouts during local or Azure debug runs so Orleans startup fails quickly.
        let createTableClientOptions () =
            let options = TableClientOptions()

            if isLocalDebug || isAzureDebug then
                options.Retry.Mode <- RetryMode.Fixed
                options.Retry.Delay <- TimeSpan.FromMilliseconds(200.0)
                options.Retry.MaxDelay <- TimeSpan.FromSeconds(1.0)
                options.Retry.MaxRetries <- 1
                options.Retry.NetworkTimeout <- TimeSpan.FromSeconds(5.0)

            options

        /// Implements wait for azure table ready for the server request pipeline.
        let waitForAzureTableReady (client: TableServiceClient) =
            match AzureEnvironment.debugEnvironment with
            | Some value when value.Equals("Local", StringComparison.OrdinalIgnoreCase) ->
                let sw = Stopwatch.StartNew()
                let timeout = TimeSpan.FromSeconds(60.0)
                let delay = TimeSpan.FromSeconds(1.0)

                /// Implements rec for the server request pipeline.
                let rec poll attempt =
                    try
                        client.GetProperties() |> ignore
                        logToConsole $"Azure Table endpoint ready after {attempt} attempt(s)."
                    with ex ->
                        if sw.Elapsed >= timeout then
                            logToConsole $"Azure Table endpoint was not ready after {timeout.TotalSeconds} seconds: {ex.Message}"
                            reraise ()
                        else
                            Thread.Sleep(delay)
                            poll (attempt + 1)

                poll 0
            | _ -> ()

        /// Waits for local provisioning and checks the primary and Library Control layouts before Orleans can write state.
        let waitForCosmosReady (client: CosmosClient) databaseName containerName primary scalar =
            let local =
                AzureEnvironment.debugEnvironment
                |> Option.exists (fun value -> value.Equals("Local", StringComparison.OrdinalIgnoreCase))

            if local || primary || scalar then
                let sw = Stopwatch.StartNew()
                let timeout = TimeSpan.FromSeconds(60.0)
                let delay = TimeSpan.FromSeconds(1.0)

                /// Repeats the container probe while the local emulator finishes starting its query extension.
                let rec poll attempt =
                    try
                        use response = client.GetContainer(databaseName, containerName).ReadContainerStreamAsync().GetAwaiter().GetResult()

                        response.EnsureSuccessStatusCode() |> ignore

                        if primary || scalar then
                            use metadata = JsonDocument.Parse(response.Content)
                            let key = metadata.RootElement.GetProperty("partitionKey")

                            let paths =
                                key.GetProperty("paths").EnumerateArray()
                                |> Seq.map (fun path -> path.GetString())
                                |> Seq.toArray

                            if scalar then
                                validateScalarCosmosPartitionKey containerName paths
                            elif
                                paths <> [| "/PartitionKey"; "/PartitionKey2"; "/PartitionKey3" |]
                                || key.GetProperty("kind").GetString() <> "MultiHash"
                                || key.GetProperty("version").GetInt32() <> 2
                            then
                                invalidOp
                                    $"Cosmos container {containerName} requires MultiHash v2 on /PartitionKey, /PartitionKey2, /PartitionKey3 in order. Select a fresh container."

                        logToConsole $"Cosmos DB container '{containerName}' ready after {attempt} attempt(s)."
                    with
                    | :? OrleansConfigurationException
                    | :? InvalidOperationException -> reraise ()
                    | ex ->
                        if not local || sw.Elapsed >= timeout then
                            logToConsole $"Cosmos DB endpoint was not ready after {timeout.TotalSeconds} seconds: {ex.Message}"
                            reraise ()
                        else
                            Thread.Sleep(delay)
                            poll (attempt + 1)

                poll 0

        let logDirectory =
            let directoryValue = Environment.GetEnvironmentVariable EnvironmentVariables.GraceLogDirectory

            if String.IsNullOrWhiteSpace directoryValue then
                invalidOp $"Environment variable '{EnvironmentVariables.GraceLogDirectory}' must be set to a writable directory for log files."

            let fullPath = Path.GetFullPath(directoryValue)
            Directory.CreateDirectory(fullPath) |> ignore
            fullPath

        let logFileName =
            getCurrentInstant().ToString("yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture)
            + ".log"

        let logFilePath = Path.Combine(logDirectory, logFileName)
        let fileLoggerProvider = new FileLoggerProvider(logFilePath, LogLevel.Debug)

        logToConsole $"Grace Server logs will be written to {logFilePath}"

        /// Applies the shared Cosmos client and fixed HPK-depth configuration to one Orleans storage purpose.
        let configureCosmosGrainStorage containerName partitionKeyLevelCount (options: CosmosGrainStorageOptions) =
            options.ContainerName <- containerName
            options.DatabaseName <- configuration[getConfigKey EnvironmentVariables.AzureCosmosDBDatabaseName]
            options.PartitionKeyLevelCount <- partitionKeyLevelCount
            options.IsResourceCreationEnabled <- false

            options.ConfigureCosmosClient(fun (serviceProvider: IServiceProvider) ->
                let client = serviceProvider.GetRequiredService<CosmosClient>()
                waitForCosmosReady client options.DatabaseName options.ContainerName false (partitionKeyLevelCount = 1)
                ValueTask.FromResult(client))

        /// Registers one parameterized document-id provider without creating a type per partition depth.
        let registerLibraryDocumentProvider (siloBuilder: ISiloBuilder) name depth =
            siloBuilder.Services.AddKeyedSingleton<IDocumentIdProvider>(
                name,
                Func<IServiceProvider, obj, IDocumentIdProvider>(fun serviceProvider _ ->
                    LibraryPersistence.GraceDocumentIdProvider(serviceProvider.GetRequiredService<IOptions<ClusterOptions>>(), depth) :> IDocumentIdProvider)
            )
            |> ignore

        let hostBuilder = Host.CreateDefaultBuilder(args)

        hostBuilder
            .UseContentRoot(Directory.GetCurrentDirectory())
            .UseOrleans(fun siloBuilder ->
                registerLibraryDocumentProvider siloBuilder LibraryPersistence.ControlStorageName 1
                registerLibraryDocumentProvider siloBuilder LibraryPersistence.ChangesStorageName 2
                registerLibraryDocumentProvider siloBuilder LibraryPersistence.CurrentStorageName 2
                registerLibraryDocumentProvider siloBuilder LibraryPersistence.ReceiptsStorageName 3
                registerLibraryDocumentProvider siloBuilder LibraryPersistence.BaselinesStorageName 3

                siloBuilder
                    .Configure<ClusterMembershipOptions>(fun (options: ClusterMembershipOptions) ->
                        options.DefunctSiloExpiration <- TimeSpan.FromMinutes(5.0)
                        options.DefunctSiloCleanupPeriod <- TimeSpan.FromMinutes(1.0)

                        if isLocalDebug || isAzureDebug then
                            options.IAmAliveTablePublishTimeout <- TimeSpan.FromSeconds(5.0)
                            options.NumMissedTableIAmAliveLimit <- 1
                            options.TableRefreshTimeout <- TimeSpan.FromSeconds(5.0)
                            options.DeathVoteExpirationTimeout <- TimeSpan.FromSeconds(15.0)
                            options.DefunctSiloExpiration <- TimeSpan.FromSeconds(15.0)
                            options.DefunctSiloCleanupPeriod <- TimeSpan.FromSeconds(5.0))
                    .Configure<ClusterOptions>(fun (options: ClusterOptions) ->
                        options.ClusterId <- orleansClusterId
                        options.ServiceId <- orleansServiceId)
                    .Configure<SiloOptions>(fun (options: SiloOptions) -> options.SiloName <- $"Silo-{orleansServiceId}")
                    .Configure<SiloMessagingOptions>(fun (options: SiloMessagingOptions) -> options.ResponseTimeout <- TimeSpan.FromSeconds(60.0))
                    .Configure<ClientMessagingOptions>(fun (options: ClientMessagingOptions) -> options.ResponseTimeout <- TimeSpan.FromSeconds(60.0))
                    .Configure<GrainCollectionOptions>(fun (options: GrainCollectionOptions) ->
                        options.CollectionAge <- TimeSpan.FromMinutes(15.0)

                        options.ClassSpecificCollectionAge[$"{(typeof<GrainRepository.GrainRepositoryActor>).FullName}"] <- TimeSpan.FromMinutes(5.0))
                    .UseAzureStorageClustering(fun (options: AzureStorageClusteringOptions) ->
                        logToConsole
                            $"Orleans clustering using Azure Tables at {storageEndpoints.TableEndpoint}; account {storageEndpoints.AccountName}; debug env {debugEnvironment}; storage connection string present {hasAzureStorageConnectionString}; managed identity {AzureEnvironment.useManagedIdentity}; managed identity for storage {AzureEnvironment.useManagedIdentityForStorage}."

                        let tableClientOptions = createTableClientOptions ()

                        let tableServiceClient =
                            if AzureEnvironment.useManagedIdentityForStorage then
                                TableServiceClient(storageEndpoints.TableEndpoint, defaultAzureCredential.Value, tableClientOptions)
                            else if String.IsNullOrWhiteSpace azureStorageConnectionString then
                                invalidOp "Azure Storage connection string must be configured for clustering when managed identity is disabled."
                            else
                                TableServiceClient(azureStorageConnectionString, tableClientOptions)

                        waitForAzureTableReady tableServiceClient

                        options.TableServiceClient <- tableServiceClient)
                    .AddGraceActorStorage(
                        (fun (options: CosmosGrainStorageOptions) ->
                            options.PartitionKeyLevelCount <- 3
                            ActorStorage.configureSizeDiagnostics options
                            options.ContainerName <- configuration[getConfigKey EnvironmentVariables.AzureCosmosDBContainerName]
                            options.DatabaseName <- configuration[getConfigKey EnvironmentVariables.AzureCosmosDBDatabaseName]

                            logToConsole
                                $"Configuring Cosmos DB grain storage with database '{options.DatabaseName}' and container '{options.ContainerName}'."

                            // Keep the item, without its state, when a grain clears its state. ArtifactActor refuses to create
                            // an Artifact again when it finds the ETag of a cleared item, so deleting items here would let a
                            // delayed Create reuse the ArtifactId. False is also the provider's default.
                            options.DeleteStateOnClear <- false

                            // All Cosmos DB resources should be created prior to starting Grace.
                            options.IsResourceCreationEnabled <- false

                            options.ConfigureCosmosClient(fun (serviceProvider: IServiceProvider) ->
                                let cosmosClientOptions = ActorStorage.clientOptions ()

                                // If we're doing local debugging, and not using managed identity, we assume we're using the Cosmos DB emulator.
                                // The emulator uses a self-signed certificate, so we need to bypass certificate validation.

                                if isLocalDebug && not <| AzureEnvironment.useManagedIdentityForCosmos then
                                    cosmosClientOptions.LimitToEndpoint <- true
                                    cosmosClientOptions.ConnectionMode <- ConnectionMode.Gateway
                                    cosmosClientOptions.EnableContentResponseOnWrite <- true

                                    cosmosClientOptions.ServerCertificateCustomValidationCallback <-
                                        Func<X509Certificate2, X509Chain, SslPolicyErrors, bool>(fun _ _ _ -> true)

                                    cosmosClientOptions.HttpClientFactory <-
                                        fun () ->
                                            logToConsole "Creating custom HttpClient for Cosmos DB."

                                            let handler = new HttpClientHandler()

                                            handler.ServerCertificateCustomValidationCallback <-
                                                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator

                                            new HttpClient(handler, disposeHandler = true)

                                let cosmosClient =
                                    if AzureEnvironment.useManagedIdentityForCosmos then
                                        let endpoint =
                                            AzureEnvironment.tryGetCosmosEndpointUri ()
                                            |> Option.defaultWith (fun () ->
                                                invalidOp "Azure Cosmos DB endpoint must be configured when using a managed identity.")

                                        new CosmosClient(endpoint.AbsoluteUri, defaultAzureCredential.Value, cosmosClientOptions)
                                    else
                                        if String.IsNullOrWhiteSpace azureCosmosDBConnectionString then
                                            invalidOp "Cosmos DB connection string must be configured when managed identity is disabled."

                                        new CosmosClient(azureCosmosDBConnectionString, cosmosClientOptions)

                                waitForCosmosReady cosmosClient options.DatabaseName options.ContainerName true false
                                ValueTask.FromResult(cosmosClient)))
                    )
                    .AddCosmosGrainStorage(
                        LibraryPersistence.ControlStorageName,
                        fun options -> configureCosmosGrainStorage LibraryPersistence.ControlContainerName 1 options
                    )
                    .AddCosmosGrainStorage(
                        LibraryPersistence.ChangesStorageName,
                        fun options -> configureCosmosGrainStorage LibraryPersistence.ChangesContainerName 2 options
                    )
                    .AddCosmosGrainStorage(
                        LibraryPersistence.CurrentStorageName,
                        fun options -> configureCosmosGrainStorage LibraryPersistence.CurrentContainerName 2 options
                    )
                    .AddCosmosGrainStorage(
                        LibraryPersistence.ReceiptsStorageName,
                        fun options -> configureCosmosGrainStorage LibraryPersistence.ReceiptsContainerName 3 options
                    )
                    .AddCosmosGrainStorage(
                        LibraryPersistence.BaselinesStorageName,
                        fun options -> configureCosmosGrainStorage LibraryPersistence.BaselinesContainerName 3 options
                    )
                    .AddActivityPropagation()

                |> ignore

                match orleansPorts with
                | Some(siloPort, gatewayPort) ->
                    logToConsole $"Orleans silo port {siloPort} and gateway port {gatewayPort}, set by the hosted test run."
                    useOrleansPorts siloBuilder siloPort gatewayPort
                | None -> ()

                let diffContainerName = getDiffContainerName configuration

                siloBuilder.Services.AddKeyedSingleton<IGrainStorage>(
                    GraceDiffStorage,
                    Func<IServiceProvider, obj, IGrainStorage>(fun _ _ -> DiffBlobGrainStorage(Context.blobServiceClient, diffContainerName))
                )
                |> ignore

                siloBuilder.AddMemoryGrainStorage(GraceInMemoryStorage) |> ignore

                siloBuilder.Services.AddSerializer(fun serializerBuilder ->
                    serializerBuilder.AddJsonSerializer(
                        isSupported =
                            (fun _type ->
                                not <| String.IsNullOrEmpty(_type.Namespace)
                                && _type.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                        jsonSerializerOptions = Constants.JsonSerializerOptions
                    )
                    |> ignore)
                |> ignore)
            .ConfigureServices(fun services ->
                services.AddHostedService<CompletionService>(fun provider ->
                    CompletionService(configuration, provider.GetRequiredService<ILogger<CompletionService>>()))
                |> ignore)
            .ConfigureLogging(fun logConfig ->
                logConfig.SetMinimumLevel(LogLevel.Debug).AddFilter("Orleans", LogLevel.Information).AddFilter("Orleans.Providers", LogLevel.Debug)
                |> ignore

                logConfig.AddProvider(fileLoggerProvider) |> ignore

                logConfig.AddOpenTelemetry(fun openTelemetryOptions -> openTelemetryOptions.IncludeScopes <- true)
                |> ignore)
            .ConfigureWebHostDefaults(fun webBuilder ->
                webBuilder
                    .UseStartup<Application.Startup>()
                    .UseKestrel(fun kestrelServerOptions ->
                        kestrelServerOptions.ConfigureEndpointDefaults(fun listenOptions -> listenOptions.Protocols <- HttpProtocols.Http1AndHttp2)

                        kestrelServerOptions.ConfigureHttpsDefaults(fun options ->
                            options.SslProtocols <- SslProtocols.Tls12 ||| SslProtocols.Tls13
#if DEBUG
                            options.AllowAnyClientCertificate()
#endif
                        ))
                |> ignore)
            .Build()

    /// Registers Grace Server's configuration sources on `builder`: appsettings, then user secrets, then environment
    /// variables. Later sources win. User secrets are registered only when `environment`, the value of
    /// ASPNETCORE_ENVIRONMENT, is Development. Environment variables override them so that a hosted test run or isolated
    /// stack keeps the resources Aspire gave it. The caller supplies the user secrets and environment variable sources,
    /// so a test can use made-up ones.
    let internal addConfigurationSources
        (addUserSecrets: IConfigurationBuilder -> IConfigurationBuilder)
        (addEnvironmentVariables: IConfigurationBuilder -> IConfigurationBuilder)
        (environment: string)
        (builder: IConfigurationBuilder)
        =
        builder.AddJsonFile("appsettings.json", true, true) // Load appsettings.json
        |> ignore

        if not <| String.IsNullOrWhiteSpace(environment) then
            builder.AddJsonFile($"appsettings.{environment}.json", true, true) // Load environment-specific settings
            |> ignore

        if String.Equals(environment, Environments.Development, StringComparison.OrdinalIgnoreCase) then
            addUserSecrets builder |> ignore

        addEnvironmentVariables builder

    /// Adds the user secrets file for Grace Server's own user secrets ID. The type names the assembly that holds the ID.
    /// Without it, .NET looks in its own core library and silently loads nothing.
    let internal addUserSecrets (builder: IConfigurationBuilder) = builder.AddUserSecrets<Application.Startup>()

    /// Builds the configuration Grace Server starts with, from the real user secrets and environment variables.
    let private buildConfiguration (environment: string) =
        let addEnvironmentVariables (builder: IConfigurationBuilder) = builder.AddEnvironmentVariables()

        let builder = addConfigurationSources addUserSecrets addEnvironmentVariables environment (ConfigurationBuilder())
        builder.Build()

    /// Starts the Grace Server host process.
    let private startServer args =
        (task {
            try
                logToConsole "----------------------------- Starting Grace Server ------------------------------"

                // Build the configuration
                let configuration = buildConfiguration (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"))

                // Store the configuration in memory cache for easy access throughout the application.
                use configurationEntry = memoryCache.CreateEntry(MemoryCache.GraceConfiguration)
                configurationEntry.Value <- configuration
                configurationEntry.Priority <- CacheItemPriority.NeverRemove
                configurationEntry.Dispose()

                logToConsole "Configuration settings saved in memory cache."

                use host = createHostBuilder args configuration

                // A process started on port 0 records the port it bound, so whoever started it can reach it.
                match configuration[EnvironmentVariables.GraceListenAddressFile] with
                | path when not (String.IsNullOrWhiteSpace path) ->
                    host.Services
                        .GetRequiredService<IHostApplicationLifetime>()
                        .ApplicationStarted.Register(fun () ->
                            let addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses

                            writeListenAddressFile path addresses)
                    |> ignore
                | _ -> ()

                // Placing some much-used services into ApplicationContext where they're easy to find.
                Context.setHostServiceProvider host.Services

                let orleansClient = host.Services.GetService(typeof<IGrainFactory>) :?> IGrainFactory
                ApplicationContext.setOrleansClient orleansClient

                let loggerFactory = host.Services.GetService(typeof<ILoggerFactory>) :?> ILoggerFactory
                ApplicationContext.setLoggerFactory loggerFactory

                // Dump out configuration settings at startup for debugging purposes.
                //logToConsole "Configuration settings:"
                //for pair in config.AsEnumerable() do
                //    logToConsole $"  {pair.Key} = {pair.Value}"

                do! host.RunAsync()

                return 0 // Return an integer exit code
            with ex ->
                logToConsole $"Fatal error starting Grace Server.{Environment.NewLine}{ex.ToStringDemystified()}"
                return -1
        })
            .Result

    /// Starts Grace Server, or adds the request and 200 schemas of its routes to an OpenAPI document and exits.
    [<EntryPoint>]
    let main args =
        match args with
        | [| "--describe-api"; inputPath; outputPath |] ->
            PublishedApi.offlineSettings |> List.iter Environment.SetEnvironmentVariable

            PublishedApi.describeFile (Application.Startup(ConfigurationBuilder().Build()).Endpoints) inputPath outputPath
        | _ when args |> Array.contains "--describe-api" ->
            eprintfn "Usage: Grace.Server --describe-api <input.json> <output.json>"
            1
        | _ -> startServer args
