namespace Grace.Server

open Azure.Core
open Azure.Identity
open Azure.Storage
open Azure.Storage.Blobs
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.AzureEnvironment
open Grace.Shared.Constants
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.ObjectPool
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Linq
open System.Net.Http
open System.Net.Sockets
open System.Reflection
open System.Security.Cryptography.X509Certificates
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Diagnostics
open Microsoft.AspNetCore.Hosting
open Orleans.Serialization
open System.Net.Security
open Microsoft.AspNetCore.SignalR

/// Contains Grace Server application context behavior and supporting helpers.
module ApplicationContext =

    let mutable private configuration: IConfiguration = null
    let Configuration () : IConfiguration = configuration
    let mutable private log: ILogger = null

    /// Global dictionary of timing information for each request.
    let timings = ConcurrentDictionary<CorrelationId, List<Timing>>()

    /// Orleans client instance for the application.
    let mutable grainFactory: IGrainFactory = null
    //let orleansClient = ServiceCollection().FirstOrDefault(fun service -> service.ServiceType = typeof<IGrainFactory>).ImplementationInstance :?> IGrainFactory

    let mutable serviceProvider: IServiceProvider = null

    /// Actor state storage provider instance
    let mutable actorStateStorageProvider: ActorStateStorageProvider = ActorStateStorageProvider.Unknown

    /// Logger factory instance
    let mutable loggerFactory: ILoggerFactory = null

    /// Grace Server's universal .NET memory cache
    let mutable memoryCache: IMemoryCache = null

    /// CosmosDB container instance (set during startup).
    let mutable cosmosContainer: Container = null

    /// Pub-sub settings for the application.
    let mutable pubSubSettings: GracePubSubSettings = GracePubSubSettings.Empty

    let private defaultAzureCredential = lazy (DefaultAzureCredential())

    /// Sets the Application global configuration.
    let setConfiguration (config: IConfiguration) =
        let buildInfo = BuildInfo.fromAssembly (Assembly.GetExecutingAssembly())

        logToConsole $"Grace Server build: {buildInfo.InformationalVersion}."

        configuration <- config
    //configuration.AsEnumerable() |> Seq.iter (fun kvp -> logToConsole $"{kvp.Key}: {kvp.Value}")

    /// Whether this server creates contributor-owned Branches and private PromotionSets. Off until startup reads
    /// `grace__visibility__contributor_owned_work_enabled` as `true` (Issue #1248). Tests turn it on.
    let mutable private contributorOwnedWorkEnabled = false

    /// Returns the contributor-owned work setting this server read at startup.
    let ContributorOwnedWorkEnabled () = contributorOwnedWorkEnabled

    /// Parses the contributor-owned work setting: absent or blank is off; otherwise `true` or `false` in any case.
    let parseContributorOwnedWorkEnabled (configured: string) =
        if String.IsNullOrWhiteSpace configured then
            Ok false
        else
            match Boolean.TryParse(configured.Trim()) with
            | true, enabled -> Ok enabled
            | _ -> Error $"Configuration '{EnvironmentVariables.GraceContributorOwnedWorkEnabled}' must be true or false."

    /// Reads the contributor-owned work setting once, at startup. A malformed value stops the server.
    let loadContributorOwnedWorkEnabled () =
        let configured =
            if isNull configuration then
                null
            else
                configuration[getConfigKey EnvironmentVariables.GraceContributorOwnedWorkEnabled]

        match parseContributorOwnedWorkEnabled configured with
        | Ok enabled ->
            contributorOwnedWorkEnabled <- enabled
            let state = if enabled then "enabled" else "not enabled"
            logToConsole $"Contributor-owned work is {state} on this server."
        | Error error -> invalidOp error

    /// Sets the Orleans client (IGrainFactory instance) for the application.
    let setOrleansClient client =
        grainFactory <- client
        setOrleansClient grainFactory

    /// Sets the ActorStateStorageProvider for the application.
    let setActorStateStorageProvider actorStateStorage =
        actorStateStorageProvider <- actorStateStorage
        logToConsole $"In ApplicationContext.Server.setActorStateStorageProvider: Setting actor state storage provider to {actorStateStorageProvider}."
        setActorStateStorageProvider actorStateStorageProvider

    /// Sets the ILoggerFactory for the application.
    let setLoggerFactory logFactory =
        loggerFactory <- logFactory
        log <- loggerFactory.CreateLogger("ApplicationContext.Server")
        setLoggerFactory loggerFactory

    /// Writes pub sub settings onto the current response or server state.
    let setPubSubSettings settings =
        pubSubSettings <- settings
        setPubSubSettings settings

    /// Holds information about each Azure Storage Account used by the application.
    type StorageAccount = { StorageAccountName: string; StorageAccountConnectionString: string }

    let mutable sharedKeyCredential: StorageSharedKeyCredential = null
    let mutable grpcPortListener: TcpListener = null
    let secondsToDelayReminderProcessing = 30.0

    let useManagedIdentity = AzureEnvironment.useManagedIdentity

    if not useManagedIdentity then
        let storageKey = Environment.GetEnvironmentVariable(EnvironmentVariables.AzureStorageKey)

        if not (String.IsNullOrWhiteSpace storageKey) then
            sharedKeyCredential <- StorageSharedKeyCredential(DefaultObjectStorageAccount, storageKey)

    let defaultObjectStorageProvider = ObjectStorageProvider.AzureBlobStorage

    let cosmosClientOptions =
        CosmosClientOptions(ApplicationName = "Grace.Server", LimitToEndpoint = false, UseSystemTextJsonSerializerWithOptions = Constants.JsonSerializerOptions)

    /// Gets try get config value data needed by the server flow.
    let private tryGetConfigValue (config: IConfiguration) (name: string) =
        if isNull config then
            None
        else
            let value = config[getConfigKey name]
            if String.IsNullOrWhiteSpace value then None else Some(value.Trim())

    /// Gets try get cosmos connection string data needed by the server flow.
    let private tryGetCosmosConnectionString (config: IConfiguration) = tryGetConfigValue config EnvironmentVariables.AzureCosmosDBConnectionString

    let isGraceTesting =
        match Environment.GetEnvironmentVariable(EnvironmentVariables.GraceTesting) with
        | null -> false
        | value ->
            value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)

    let isLocalDebugEnvironment =
        match Environment.GetEnvironmentVariable EnvironmentVariables.DebugEnvironment with
        | null -> false
        | value -> value.Equals("Local", StringComparison.OrdinalIgnoreCase)

    /// Determines whether local endpoint.
    let private isLocalEndpoint (config: IConfiguration) =
        match tryGetCosmosConnectionString config with
        | Some value ->
            value.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            || value.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase)
        | None -> false

    /// Implements apply local emulator settings for the server request pipeline.
    let private applyLocalEmulatorSettings (config: IConfiguration) =
        let useLocalEmulatorSettings =
            not useManagedIdentity
            && (isGraceTesting
                || isLocalDebugEnvironment
                || isLocalEndpoint config)

        if useLocalEmulatorSettings then
            // The CosmosDB emulator uses a self-signed certificate, and, by default, HttpClient will refuse
            //   to connect over https: if the certificate can't be traced back to a root.
            // These settings allow Grace Server to access the CosmosDB Emulator by bypassing TLS.
            cosmosClientOptions.HttpClientFactory <-
                fun () ->
                    let handler = new HttpClientHandler()
                    handler.ServerCertificateCustomValidationCallback <- HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                    new HttpClient(handler, disposeHandler = true)

            cosmosClientOptions.ServerCertificateCustomValidationCallback <- Func<X509Certificate2, X509Chain, SslPolicyErrors, bool>(fun _ _ _ -> true)

            // During debugging, we might want to see the responses.
            cosmosClientOptions.EnableContentResponseOnWrite <- true

            // When using the CosmosDB Emulator, these settings help with connectivity.
            cosmosClientOptions.LimitToEndpoint <- true
            cosmosClientOptions.ConnectionMode <- ConnectionMode.Gateway

        useLocalEmulatorSettings

    /// Resolves resolve setting data from request or repository state.
    let private resolveSetting (config: IConfiguration) (name: string) =
        match tryGetConfigValue config name with
        | Some value -> value
        | None -> invalidOp $"Configuration value '{getConfigKey name}' must be set."

    /// Extracts a named segment from an Azure-style connection string.
    let private tryGetConnectionStringSegment segmentName (connectionString: string) =
        if String.IsNullOrWhiteSpace(connectionString) then
            None
        else
            connectionString.Split([| ';' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.tryPick (fun segment ->
                let idx = segment.IndexOf('=')

                if idx <= 0 then
                    None
                else
                    let key = segment.Substring(0, idx).Trim()
                    let value = segment.Substring(idx + 1).Trim()

                    if
                        key.Equals(segmentName, StringComparison.OrdinalIgnoreCase)
                        && not (String.IsNullOrWhiteSpace(value))
                    then
                        Some value
                    else
                        None)

    /// Normalizes a Service Bus namespace value for managed-identity clients and diagnostics.
    let private normalizeServiceBusNamespace (value: string) =
        let trimmed = value.Trim()

        let withoutScheme =
            if trimmed.StartsWith("sb://", StringComparison.OrdinalIgnoreCase) then
                trimmed.Substring(5)
            else
                trimmed

        let normalizedNamespace = withoutScheme.Trim().TrimEnd('/')

        if normalizedNamespace.Contains(".") then
            normalizedNamespace
        else
            $"{normalizedNamespace}.servicebus.windows.net"

    /// Resolves the Service Bus namespace from the explicit namespace setting or connection string endpoint.
    let private resolveServiceBusFullyQualifiedNamespace (serviceBusConnectionString: string) =
        match Environment.GetEnvironmentVariable EnvironmentVariables.AzureServiceBusNamespace with
        | value when not (String.IsNullOrWhiteSpace(value)) -> Some(normalizeServiceBusNamespace value)
        | _ ->
            serviceBusConnectionString
            |> tryGetConnectionStringSegment "Endpoint"
            |> Option.map normalizeServiceBusNamespace

    /// Sets multiple values for the application. In functional programming, a global construct like this is used instead of dependency injection.
    let configurePubSubSettings () =
        let rawSystem = Environment.GetEnvironmentVariable EnvironmentVariables.GracePubSubSystem

        let system =
            match rawSystem with
            | null -> GracePubSubSystem.UnknownPubSubProvider
            | value when value.Equals("AzureEventHubs", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.AzureEventHubs
            | value when value.Equals("AzureServiceBus", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.AzureServiceBus
            | value when value.Equals("AWS_SQS", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.AwsSqs
            | value when value.Equals("AWS-SQS", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.AwsSqs
            | value when value.Equals("AWS", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.AwsSqs
            | value when value.Equals("AWS SQS", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.AwsSqs
            | value when value.Equals("GCP", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.GoogleCloudPubSub
            | value when value.Equals("GOOGLE_CLOUD_PUBSUB", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.GoogleCloudPubSub
            | value when value.Equals("GOOGLECLOUDPUBSUB", StringComparison.OrdinalIgnoreCase) -> GracePubSubSystem.GoogleCloudPubSub
            | _ -> GracePubSubSystem.UnknownPubSubProvider

        let azureServiceBusSettings =
            if system = GracePubSubSystem.AzureServiceBus then
                let serviceBusConnectionString = Environment.GetEnvironmentVariable EnvironmentVariables.AzureServiceBusConnectionString

                let topic = Environment.GetEnvironmentVariable EnvironmentVariables.AzureServiceBusTopic

                if String.IsNullOrWhiteSpace(topic) then
                    invalidOp
                        $"Environment variable '{EnvironmentVariables.AzureServiceBusTopic}' must be set when {EnvironmentVariables.GracePubSubSystem} is {GracePubSubSystem.AzureServiceBus}."

                let subscription = Environment.GetEnvironmentVariable EnvironmentVariables.AzureServiceBusSubscription

                if String.IsNullOrWhiteSpace(subscription) then
                    invalidOp
                        $"Environment variable '{EnvironmentVariables.AzureServiceBusSubscription}' must be set when {EnvironmentVariables.GracePubSubSystem} is {GracePubSubSystem.AzureServiceBus}."

                let useManagedIdentity = AzureEnvironment.useManagedIdentityForServiceBus

                if
                    not useManagedIdentity
                    && String.IsNullOrWhiteSpace(serviceBusConnectionString)
                then
                    invalidOp
                        $"Environment variable '{EnvironmentVariables.AzureServiceBusConnectionString}' must be set when {EnvironmentVariables.GracePubSubSystem} is {GracePubSubSystem.AzureServiceBus} and you're not using a managed identity."

                let fullyQualifiedNamespace =
                    resolveServiceBusFullyQualifiedNamespace serviceBusConnectionString
                    |> Option.defaultWith (fun () ->
                        invalidOp
                            $"Environment variable '{EnvironmentVariables.AzureServiceBusNamespace}' or an Endpoint segment in '{EnvironmentVariables.AzureServiceBusConnectionString}' must be set when {EnvironmentVariables.GracePubSubSystem} is {GracePubSubSystem.AzureServiceBus}.")

                Some
                    {
                        ConnectionString =
                            if String.IsNullOrEmpty(serviceBusConnectionString) then
                                String.Empty
                            else
                                serviceBusConnectionString
                        FullyQualifiedNamespace = fullyQualifiedNamespace
                        TopicName = topic
                        SubscriptionName = subscription
                        UseManagedIdentity = useManagedIdentity
                    }
            else
                None

        { System = system; AzureServiceBus = azureServiceBusSettings }

    /// Shows a Service Bus namespace in diagnostics as its host and optional port only. The namespace keeps whatever the
    /// connection string's Endpoint held after its scheme, so user information, path, query, and fragment are dropped.
    /// A value with a control character, one that doesn't parse to a DNS name or IP address with a port from 1 to 65535,
    /// a host that isn't plain ASCII of at most 253 characters, or a host the URI or IDN rules reject while it is read,
    /// shows a fixed placeholder instead of any of its text.
    let describeServiceBusNamespace (fullyQualifiedNamespace: string) =
        let placeholder = "<not a host name>"

        if
            String.IsNullOrEmpty(fullyQualifiedNamespace)
            || fullyQualifiedNamespace
               |> Seq.exists Char.IsControl
        then
            placeholder
        else
            // A parsed URI can still fail when its host is read: IdnHost throws UriFormatException for a name the IDN
            // mapping rejects, such as one with U+FF20. Only these URI, IDN, and conversion failures show the
            // placeholder; their messages are never shown, and any other exception still propagates.
            try
                match Uri.TryCreate($"sb://{fullyQualifiedNamespace}", UriKind.Absolute) with
                | true, uri when
                    (uri.HostNameType = UriHostNameType.Dns
                     || uri.HostNameType = UriHostNameType.IPv4
                     || uri.HostNameType = UriHostNameType.IPv6)
                    && uri.Port <> 0
                    ->
                    // IdnHost spells a DNS name in ASCII; Host spells an IPv6 address in brackets without its zone.
                    let host = if uri.HostNameType = UriHostNameType.IPv6 then uri.Host else uri.IdnHost

                    let plainHost =
                        host.Length <= 253
                        && host
                           |> Seq.forall (fun c ->
                               Char.IsAsciiLetterOrDigit(c)
                               || ".-:[]".Contains(c))

                    if not plainHost then placeholder
                    elif uri.Port > 0 then $"{host}:{uri.Port}"
                    else host
                | _ -> placeholder
            with
            | :? FormatException
            | :? ArgumentException
            | :? InvalidOperationException -> placeholder

    /// Checks a Service Bus entity name against Azure's naming rules: ASCII letters, digits, periods, hyphens, and
    /// underscores, plus slashes where allowed, starting and ending with a letter or digit, up to a maximum length.
    let private isServiceBusEntityName (maxLength: int) (allowSlash: bool) (name: string) =
        not (String.IsNullOrEmpty(name))
        && name.Length <= maxLength
        && Char.IsAsciiLetterOrDigit(name[0])
        && Char.IsAsciiLetterOrDigit(name[name.Length - 1])
        && name
           |> Seq.forall (fun c ->
               Char.IsAsciiLetterOrDigit(c)
               || c = '.'
               || c = '-'
               || c = '_'
               || (allowSlash && c = '/'))

    /// Shows a Service Bus topic name in diagnostics when it meets Azure's topic naming rule (1 to 260 characters, slashes
    /// allowed), or a fixed placeholder instead of any of its text.
    let describeServiceBusTopic (topic: string) =
        if isServiceBusEntityName 260 true topic then
            topic
        else
            "<not a valid topic name>"

    /// Shows a Service Bus subscription name in diagnostics when it meets Azure's subscription naming rule (1 to 50
    /// characters, no slashes), or a fixed placeholder instead of any of its text.
    let describeServiceBusSubscription (subscription: string) =
        if isServiceBusEntityName 50 false subscription then
            subscription
        else
            "<not a valid subscription name>"

    /// Describes Grace pub-sub for startup output from a fixed list of operational fields: the provider's case name, the
    /// namespace, the topic and subscription when they meet Azure's naming rules, and the authentication mode. Every
    /// field is projected or replaced by fixed text, so the line is safe wherever startup output goes, including hosted
    /// test logs and their failure tails.
    ///
    /// The namespace shows its host and port only for managed identity, where it is the configured namespace the client
    /// connects to and no connection string is set. With connection-string authentication the client connects to the
    /// Endpoint the Azure SDK parses from the connection string, and the namespace setting is derived from that
    /// credential, so the summary shows fixed text and reads neither the namespace nor the connection string.
    let describePubSubSettings (settings: GracePubSubSettings) =
        match settings.AzureServiceBus with
        | Some serviceBus ->
            let authentication, serviceBusNamespace =
                if serviceBus.UseManagedIdentity then
                    "managed identity", describeServiceBusNamespace serviceBus.FullyQualifiedNamespace
                else
                    "connection string", "<not shown for connection-string authentication>"

            $"Grace pub-sub: provider {getDiscriminatedUnionCaseName settings.System}; namespace {serviceBusNamespace}; topic {describeServiceBusTopic serviceBus.TopicName}; subscription {describeServiceBusSubscription serviceBus.SubscriptionName}; authentication {authentication}."
        | None -> $"Grace pub-sub: provider {getDiscriminatedUnionCaseName settings.System}."

    /// Reads Grace pub-sub settings and writes their startup summary. The caller installs the settings unchanged.
    let loadPubSubSettings () =
        let settings = configurePubSubSettings ()
        logToConsole (describePubSubSettings settings)
        settings

    /// Handles the Grace Server set request.
    let Set () =
        task {
            try
                if isNull configuration then
                    invalidOp "Configuration must be set before initializing ApplicationContext."

                let emulatorConfigured = applyLocalEmulatorSettings configuration

                let cosmosDatabaseName = resolveSetting configuration EnvironmentVariables.AzureCosmosDBDatabaseName
                let cosmosContainerName = resolveSetting configuration EnvironmentVariables.AzureCosmosDBContainerName

                let cosmosClient =
                    if useManagedIdentity then
                        let endpoint =
                            AzureEnvironment.tryGetCosmosEndpointUri ()
                            |> Option.defaultWith (fun () -> invalidOp "Azure Cosmos DB endpoint must be configured when using a managed identity.")

                        new CosmosClient(endpoint.AbsoluteUri, defaultAzureCredential.Value, cosmosClientOptions)
                    else
                        let cosmosDbConnectionString = resolveSetting configuration EnvironmentVariables.AzureCosmosDBConnectionString
                        new CosmosClient(cosmosDbConnectionString, cosmosClientOptions)

                let database = cosmosClient.GetDatabase(cosmosDatabaseName)
                cosmosContainer <- database.GetContainer(cosmosContainerName)

                logToConsole $"Using CosmosDB database '{cosmosDatabaseName}' and container '{cosmosContainer.Id}'."

                // Inject things into Actor Services.
                setCosmosClient cosmosClient
                Grace.Actors.Context.localEmulatorClient <- if emulatorConfigured then cosmosClient else null
                setCosmosContainer cosmosContainer
                setTimings timings

                configurePubSubSettings () |> setPubSubSettings

                logToConsole "Grace Server is ready."
            with
            | ex -> logToConsole ($"{ex.ToStringDemystified()}")
        }
        :> Task
