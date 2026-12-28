namespace Grace.Shared

open NodaTime
open MessagePack
open MessagePack.FSharp
open MessagePack.NodaTime
open MessagePack.Resolvers
open Microsoft.Extensions.Caching.Memory
open Microsoft.FSharp.Reflection
open NodaTime.Serialization.SystemTextJson
open Polly
open Polly.Contrib.WaitAndRetry
open System
open System.IO
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.RegularExpressions
open System.Collections.Generic
open System.Threading.Tasks

/// Contains constants helpers.
module Constants =

    /// The universal serialization options for F#-specific data types in Grace.
    ///
    /// See https://github.com/Tarmil/FSharp.SystemTextJson/blob/master/docs/Customizing.md for more information about these options.
    let private jsonFSharpOptions =
        JsonFSharpOptions
            .Default()
            .WithAllowNullFields(true)
            .WithUnionFieldsName("value")
            .WithUnionTagNamingPolicy(JsonNamingPolicy.CamelCase)
            .WithUnionTagCaseInsensitive(true)
            .WithUnionEncoding(
                JsonUnionEncoding.ExternalTag
                ||| JsonUnionEncoding.UnwrapFieldlessTags
                ||| JsonUnionEncoding.UnwrapSingleFieldCases
                ||| JsonUnionEncoding.UnwrapSingleCaseUnions
                ||| JsonUnionEncoding.NamedFields
            )
            .WithUnwrapOption(true)

    /// The universal JSON serialization options for Grace.
    let public JsonSerializerOptions = JsonSerializerOptions()
    JsonSerializerOptions.Converters.Add(JsonFSharpConverter(jsonFSharpOptions))
    JsonSerializerOptions.Converters.Add(JsonStringEnumConverter(JsonNamingPolicy.CamelCase))
    JsonSerializerOptions.AllowTrailingCommas <- true
    JsonSerializerOptions.DefaultBufferSize <- 64 * 1024
    JsonSerializerOptions.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingDefault // JsonSerializerOptions.IgnoreNullValues is deprecated. This is the new way to say it.
    JsonSerializerOptions.IncludeFields <- true // Include fields in serialization. This is important for F# records and discriminated unions.
    JsonSerializerOptions.IndentSize <- 2
    JsonSerializerOptions.MaxDepth <- 64 // Default is 64, and I'm assuming this setting would need to change if there were a directory depth greater than 64 in a repo.
    JsonSerializerOptions.NumberHandling <- JsonNumberHandling.AllowReadingFromString
    JsonSerializerOptions.PropertyNameCaseInsensitive <- true // Case sensitivity is from the 1970's. We should let it go.
    //JsonSerializerOptions.PropertyNamingPolicy <- JsonNamingPolicy.CamelCase
    JsonSerializerOptions.ReadCommentHandling <- JsonCommentHandling.Skip
    JsonSerializerOptions.ReferenceHandler <- ReferenceHandler.IgnoreCycles
    JsonSerializerOptions.RespectNullableAnnotations <- true
    JsonSerializerOptions.UnknownTypeHandling <- JsonUnknownTypeHandling.JsonElement
    JsonSerializerOptions.WriteIndented <- true

    JsonSerializerOptions.ConfigureForNodaTime(NodaTime.DateTimeZoneProviders.Tzdb)
    |> ignore

    /// The universal MessagePack serialization options for Grace.
    let messagePackSerializerOptions =
        MessagePackSerializerOptions
            .Standard
            .WithResolver(
                CompositeResolver.Create(
                    [|
                        // 1) Generated formatters (classes like Grace_Types_Types.DirectoryVersionFormatter1)
                        //GeneratedResolver.Instance
                        // 2) F# helpers for records/DUs
                        FSharpResolver.Instance
                        // 3) NodaTime formatters (Instant, LocalDate, etc.)
                        NodatimeResolver.Instance
                        // 4) Final fallback
                        StandardResolver.Instance
                    |]
                )
            )
            .WithCompression(MessagePackCompression.Lz4BlockArray)
            .WithSecurity(MessagePackSecurity.UntrustedData)

    /// Attempts to locate the union type from a runtime instance, even when the
    /// value is represented by the compiler-generated nested case type.
    let private tryGetUnionType (runtimeType: Type) =
        /// Repeats a text fragment to build fixed-width console separators.
        let rec loop currentType =
            if isNull currentType then None
            elif FSharpType.IsUnion currentType then Some currentType
            else loop currentType.DeclaringType

        loop runtimeType

    /// Converts both the type name and case name of a discriminated union to a string.
    ///
    /// Example: Animal.Dog -> "Animal.Dog"
    let getDiscriminatedUnionFullName (x: 'T) =
        let runtimeType = x.GetType()

        match tryGetUnionType runtimeType with
        | Some unionType ->
            let (case, _) = FSharpValue.GetUnionFields(x, unionType)
            $"{unionType.Name}.{case.Name}"
        | None -> runtimeType.Name

    /// Converts just the case name of a discriminated union to a string.
    ///
    /// Example: Animal.Dog -> "Dog"
    let getDiscriminatedUnionCaseName (x: 'T) =
        let runtimeType = x.GetType()

        match tryGetUnionType runtimeType with
        | Some unionType ->
            let (case, _) = FSharpValue.GetUnionFields(x, unionType)
            $"{case.Name}"
        | None -> runtimeType.Name

    /// The name of the Grace System user.
    [<Literal>]
    let GraceSystemUser = "gracesystem"

    /// The name of the storage service for Actor storage. This should be a document database.
    [<Literal>]
    let GraceActorStorage = "actorstorage"

    /// The name of the storage service for in-memory actors.
    [<Literal>]
    let GraceInMemoryStorage = "in-memory"

    /// The name of the service for Grace object storage.
    [<Literal>]
    let GraceDiffStorage = "gracediffstorage"

    /// The name of the service for Grace event pub/sub.
    [<Literal>]
    let GracePubSubService = "graceevents"

    /// The name of the Orleans stream provider to publish to.
    [<Literal>]
    let GraceEventStreamProvider = "graceeventstreamprovider"

    /// The name of the event topic to publish to.
    [<Literal>]
    let GraceEventStreamTopic = "graceeventstream"

    /// The name of the directory that holds Grace information in a repository.
    [<Literal>]
    let GraceConfigDirectory = ".grace"

    /// The name of the directory that holds locally-cached files in a repository.
    [<Literal>]
    let GraceObjectsDirectory = "objects"

    /// The name of Grace's configuration file.
    [<Literal>]
    let GraceConfigFileName = "graceconfig.json"

    /// The directory name of Grace's DirectoryVersion cache directory.
    [<Literal>]
    let GraceDirectoryVersionCacheName = "directoryVersions"

    /// The folder name to use in object storage for directory version contents .zip files.
    [<Literal>]
    let GraceZipFilesFolderName = "Grace-ZipFiles"

    /// The name of the file that holds the file specifications to ignore.
    [<Literal>]
    let GraceIgnoreFileName = ".graceignore"

    /// The name of the file that holds the current local index for Grace.
    [<Literal>]
    let GraceLocalStateDbFileName = "grace-local.db"

    /// The name of the file that holds the current local index for Grace.
    [<Literal>]
    let GraceObjectCacheFile = GraceLocalStateDbFileName

    /// The default branch name for new repositories.
    [<Literal>]
    let InitialBranchName = "main"

    /// The configuration version number used by this release of Grace.
    let CurrentConfigurationVersion = "0.1"

    /// The configuration version number used by this release of Grace.
    [<Literal>]
    let ServerApiVersionHeaderKey = "X-Api-Version"

    /// The request header that identifies the Grace client type.
    [<Literal>]
    let ClientTypeHeaderKey = "X-Grace-Client-Type"

    /// The request header that identifies the Grace client version.
    [<Literal>]
    let ClientVersionHeaderKey = "X-Grace-Client-Version"

    /// The best-effort delivery header that identifies one live Grace Watch process.
    [<Literal>]
    let WatchProcessIdHeaderKey = "X-Grace-Watch-Process-Id"

    /// The response header that exposes SDK lifecycle status for recognized Grace clients.
    [<Literal>]
    let SdkLifecycleStatusHeaderKey = "X-Grace-Client-Support-Status"

    /// The response header that advertises when support ends for recognized Grace clients.
    [<Literal>]
    let SdkLifecycleUnsupportedAfterHeaderKey = "X-Grace-Client-Unsupported-After"

    /// The response header that advertises the minimum supported SDK client version.
    [<Literal>]
    let SdkLifecycleMinimumVersionHeaderKey = "X-Grace-Client-Min-Version"

    /// The response header that advertises the recommended SDK client version.
    [<Literal>]
    let SdkLifecycleRecommendedVersionHeaderKey = "X-Grace-Client-Recommended-Version"

    /// The response header that advertises a user-facing SDK update destination.
    [<Literal>]
    let SdkLifecycleUpdateUrlHeaderKey = "X-Grace-Client-Update-Url"

    /// Environment variables used by Grace.
    module EnvironmentVariables =
        /// The environment variable that contains the Application Insights connection string.
        [<Literal>]
        let ApplicationInsightsConnectionString = "grace__applicationinsightsconnectionstring"

        /// The environment variable that, when true, stops Grace.Server from sending telemetry to Azure Monitor.
        /// Grace.Server reads it only from its process environment.
        [<Literal>]
        let AzureMonitorDisabled = "grace__azure_monitor__disabled"

        /// The environment variable that contains the Azure Cosmos DB Connection String.
        [<Literal>]
        let AzureCosmosDBConnectionString = "grace__azurecosmosdb__connectionstring"

        /// The environment variable that contains the name of the CosmosDB container to use for Grace.
        [<Literal>]
        let AzureCosmosDBContainerName = "grace__azurecosmosdb__container_name"

        /// The environment variable that contains the name of the CosmosDB database to use for Grace.
        [<Literal>]
        let AzureCosmosDBDatabaseName = "grace__azurecosmosdb__database_name"

        /// The environment variable that contains the base64 HMAC key protecting Library cursors and grants.
        [<Literal>]
        let LibrariesTokenSecret = "grace__libraries__token_secret"

        /// The environment variable that exposes the Cosmos DB endpoint when using managed identity.
        [<Literal>]
        let AzureCosmosDBEndpoint = "grace__azurecosmosdb__endpoint"

        /// The environment variable that contains the Azure Storage Connection String.
        [<Literal>]
        let AzureStorageConnectionString = "grace__azure_storage__connectionstring"

        /// The environment variable that overrides the Azure Storage account name used for managed identity.
        [<Literal>]
        let AzureStorageAccountName = "grace__azure_storage__account_name"

        /// The environment variable that overrides the Azure Storage endpoint suffix (default: core.windows.net).
        [<Literal>]
        let AzureStorageEndpointSuffix = "grace__azure_storage__endpoint_suffix"

        /// The environment variable that contains the Azure Storage Key.
        [<Literal>]
        let AzureStorageKey = "grace__azure_storage__key"

        /// The environment variable that contains the Grace server Uri. The Uri MUST include a port number,
        /// and MUST NOT include a trailing slash.
        [<Literal>]
        let GraceServerUri = "GRACE_SERVER_URI"

        /// The environment variable naming a file where Grace.Server or Grace.Cache records the HTTP addresses it bound
        /// once it starts. Hosted tests set it so the process can bind port 0 and still be reached.
        [<Literal>]
        let GraceListenAddressFile = "GRACE_LISTEN_ADDRESS_FILE"

        /// The environment variable that contains a Grace personal access token
        /// for non-interactive authentication.
        [<Literal>]
        let GraceToken = "GRACE_TOKEN"

        /// The environment variable that overrides the local token file path.
        [<Literal>]
        let GraceTokenFile = "GRACE_TOKEN_FILE"

        /// External authentication settings for Auth0 / OIDC.
        [<Literal>]
        let GraceAuthOidcAuthority = "grace__auth__oidc__authority"

        /// External authentication settings for Auth0 / OIDC.
        [<Literal>]
        let GraceAuthOidcAudience = "grace__auth__oidc__audience"

        /// External authentication settings for Auth0 / OIDC CLI application.
        [<Literal>]
        let GraceAuthOidcCliClientId = "grace__auth__oidc__cli_client_id"

        /// External authentication settings for Auth0 / OIDC CLI application.
        [<Literal>]
        let GraceAuthOidcCliRedirectPort = "grace__auth__oidc__cli_redirect_port"

        /// External authentication settings for Auth0 / OIDC CLI application.
        [<Literal>]
        let GraceAuthOidcCliScopes = "grace__auth__oidc__cli_scopes"

        /// External authentication settings for Auth0 / OIDC machine-to-machine auth.
        [<Literal>]
        let GraceAuthOidcM2mClientId = "grace__auth__oidc__m2m_client_id"

        /// External authentication settings for Auth0 / OIDC machine-to-machine auth.
        [<Literal>]
        let GraceAuthOidcM2mClientSecret = "grace__auth__oidc__m2m_client_secret"

        /// External authentication settings for Auth0 / OIDC machine-to-machine auth.
        [<Literal>]
        let GraceAuthOidcM2mScopes = "grace__auth__oidc__m2m_scopes"

        /// Deprecated: External authentication settings for Microsoft (MSA + Entra).
        [<Literal>]
        let GraceAuthMicrosoftClientId = "grace__auth__microsoft__client_id"

        /// Deprecated: External authentication settings for Microsoft (MSA + Entra).
        [<Literal>]
        let GraceAuthMicrosoftClientSecret = "grace__auth__microsoft__client_secret"

        /// Deprecated: External authentication settings for Microsoft (MSA + Entra).
        [<Literal>]
        let GraceAuthMicrosoftTenantId = "grace__auth__microsoft__tenant_id"

        /// Deprecated: External authentication settings for Microsoft (MSA + Entra).
        [<Literal>]
        let GraceAuthMicrosoftAuthority = "grace__auth__microsoft__authority"

        /// Deprecated: External authentication settings for Microsoft (MSA + Entra).
        [<Literal>]
        let GraceAuthMicrosoftApiScope = "grace__auth__microsoft__api_scope"

        /// Deprecated: External authentication settings for Microsoft (MSA + Entra).
        [<Literal>]
        let GraceAuthMicrosoftCliClientId = "grace__auth__microsoft__cli_client_id"

        /// Default PAT lifetime in days.
        [<Literal>]
        let GraceAuthPatDefaultLifetimeDays = "grace__auth__pat__default_lifetime_days"

        /// Maximum PAT lifetime in days.
        [<Literal>]
        let GraceAuthPatMaxLifetimeDays = "grace__auth__pat__max_lifetime_days"

        /// Allows PATs with no expiry when set to true.
        [<Literal>]
        let GraceAuthPatAllowNoExpiry = "grace__auth__pat__allow_no_expiry"

        /// Semicolon-delimited list of user principals that should be bootstrapped as SystemAdmin.
        [<Literal>]
        let GraceAuthzBootstrapSystemAdminUsers = "grace__authz__bootstrap__system_admin_users"

        /// Semicolon-delimited list of group principals that should be bootstrapped as SystemAdmin.
        [<Literal>]
        let GraceAuthzBootstrapSystemAdminGroups = "grace__authz__bootstrap__system_admin_groups"

        /// The name of the container in object storage that holds memoized RecursiveDirectoryVersions.
        [<Literal>]
        let DirectoryVersionContainerName = "grace__azure_storage__directoryversion_container_name"

        /// The name of the container in object storage that holds cached Diff contents.
        [<Literal>]
        let DiffContainerName = "grace__azure_storage__diff_container_name"

        /// The name of the container in object storage that holds memoized RecursiveDirectoryVersions.
        [<Literal>]
        let ZipFileContainerName = "grace__azure_storage__zipfile_container_name"

        /// The environment variable that contains the maximum number of reminders that each Grace instance should retrieve from the database and publish for processing.
        [<Literal>]
        let GraceReminderBatchSize = "grace__reminder__batch__size"

        /// The environment variable that contains how many seconds each Grace instance waits between checks for due reminders.
        [<Literal>]
        let GraceReminderIntervalSeconds = "grace__reminder__interval__seconds"

        /// The most steps (one file or child link handled or verified) one DirectoryVersion reclaim delivery takes; positive.
        [<Literal>]
        let GraceReclaimBatchSize = "grace__reclaim__batch_size"

        /// Limits Unicode scalar values accepted for one immutable work-item text object.
        [<Literal>]
        let GraceTextContentMaxCharacters = "grace__text_content__max_characters"

        /// Lets Grace.Server create contributor-owned Branches and private PromotionSets. Read once at startup; off unless
        /// `true`. Temporary: the change that opens Visibility after the Issue #655 audit deletes it.
        [<Literal>]
        let GraceContributorOwnedWorkEnabled = "grace__visibility__contributor_owned_work_enabled"

        /// The environment variable that contains the name of the Orleans cluster to use.
        [<Literal>]
        let OrleansClusterId = "grace__orleans__clusterid"

        /// The environment variable that contains the name of the Orleans service to use.
        [<Literal>]
        let OrleansServiceId = "grace__orleans__serviceid"

        /// The environment variable that holds the port the Orleans silo listens on for other silos. Hosted test runs
        /// set it with OrleansGatewayPort; without both, the silo uses Orleans' default.
        [<Literal>]
        let OrleansSiloPort = "grace__orleans__siloport"

        /// The environment variable that holds the port the Orleans silo listens on for clients. Hosted test runs set it
        /// with OrleansSiloPort; without both, the silo uses Orleans' default.
        [<Literal>]
        let OrleansGatewayPort = "grace__orleans__gatewayport"

        /// The environment variable that contains the Redis host name.
        [<Literal>]
        let RedisHost = "grace__redis__host"

        /// The environment variable that selects the Redis credential path.
        [<Literal>]
        let RedisAuthenticationMode = "grace__redis__authentication_mode"

        /// The environment variable that contains the Redis port number.
        [<Literal>]
        let RedisPort = "grace__redis__port"

        /// The environment variable that enables certificate-validated TLS for Redis.
        [<Literal>]
        let RedisTls = "grace__redis__tls"

        /// The environment variable that contains the Redis ACL username.
        [<Literal>]
        let RedisUsername = "grace__redis__username"

        /// The environment variable that contains the Redis ACL password.
        [<Literal>]
        let RedisPassword = "grace__redis__password"

        /// The environment variable that contains the Base64-encoded PEM certificate for the Redis custom trust root.
        [<Literal>]
        let RedisCaCertificate = "grace__redis__ca_certificate"

        /// The environment variable that selects the pub-sub provider.
        [<Literal>]
        let GracePubSubSystem = "grace__pubsub__system"

        /// Azure Service Bus connection string
        [<Literal>]
        let AzureServiceBusConnectionString = "grace__azure_service_bus__connectionstring"

        /// Azure Service Bus fully qualified namespace (e.g., sb://foo.servicebus.windows.net ).
        [<Literal>]
        let AzureServiceBusNamespace = "grace__azure_service_bus__namespace"

        /// Azure Service Bus topic name for Grace events.
        [<Literal>]
        let AzureServiceBusTopic = "grace__azure_service_bus__topic"

        /// Azure Service Bus subscription name for Grace events.
        [<Literal>]
        let AzureServiceBusSubscription = "grace__azure_service_bus__subscription"

        /// Dedicated Service Bus topic for scheduled webhook retries.
        [<Literal>]
        let WebhookRetryTopic = "grace__azure_service_bus__webhook_retry_topic"

        /// Shared Grace Server subscription on the retry topic.
        [<Literal>]
        let WebhookRetrySubscription = "grace__azure_service_bus__webhook_retry_subscription"

        /// AWS SQS queue URL placeholder for future support.
        [<Literal>]
        let AwsSqsQueueUrl = "grace__aws_sqs__queue_url"

        /// AWS region for SQS (future use).
        [<Literal>]
        let AwsRegion = "grace__aws_sqs__region"

        /// The environment variable that contains the debug environment flag.
        [<Literal>]
        let DebugEnvironment = "grace__debug_environment"

        /// Google Cloud Pub/Sub project identifier (future use).
        [<Literal>]
        let GooglePubSubProjectId = "grace__gcp__projectid"

        /// Google Cloud Pub/Sub topic name (future use).
        [<Literal>]
        let GooglePubSubTopic = "grace__gcp__topic"

        /// Google Cloud Pub/Sub subscription name (future use).
        [<Literal>]
        let GooglePubSubSubscription = "grace__gcp__subscription"

        /// The environment variable that contains the directory for Grace Server log files.
        [<Literal>]
        let GraceLogDirectory = "grace__log_directory"

        /// Enables Grace test-host features and local TestAuth mode when set to "1" or "true".
        [<Literal>]
        let GraceTesting = "GRACE_TESTING"

        /// Identifies an isolated hosted test run for disposable emulator state and logs.
        [<Literal>]
        let GraceTestRunId = "GRACE_TEST_RUN_ID"

        /// Keeps fixed emulator host ports during a manually started hosted test run.
        [<Literal>]
        let GraceTestFixedPorts = "GRACE_TEST_FIXED_PORTS"

        /// Selects the Aspire SQL Server container for hosted tests when set to "1".
        [<Literal>]
        let GraceTestOperationsSqlContainer = "GRACE_TEST_OPERATIONS_SQL_CONTAINER"

        /// Loopback gate port used by hosted tests to synchronize pre-append or cache-redemption races.
        [<Literal>]
        let GraceTestDescriptionClearPreAppendPort = "GRACE_TEST_DESCRIPTION_CLEAR_PRE_APPEND_PORT"

        /// Trace output file path for local-state SQLite connection diagnostics.
        [<Literal>]
        let GraceLocalStateDbTracePath = "GRACE_LOCALSTATE_DB_TRACE_PATH"

        /// Enables tracing of open local-state SQLite connections when non-empty.
        [<Literal>]
        let GraceLocalStateDbTraceOpen = "GRACE_LOCALSTATE_DB_TRACE_OPEN"

        /// SQL Server connection string for the GraceOperations database.
        [<Literal>]
        let OperationsSqlConnectionString = "grace__operations__sql__connectionstring"

        /// Set to "true" to run a local development server without Operations SQL. It then keeps no storage history.
        [<Literal>]
        let OperationsSqlLocalOnly = "grace__operations__sql__local_only"

    /// The default CacheControl header for object storage.
    [<Literal>]
    let BlobCacheControl = "public,max-age=86400,no-transform"

    /// The expiration time for a Shared Access Signature token, in minutes.
    let SharedAccessSignatureExpiration = 15.0

    /// The default maximum number of reminders to return in list queries.
    [<Literal>]
    let DefaultReminderMaxCount = 100

    /// The path that indicates the root directory of the repository.
    [<Literal>]
    let RootDirectoryPath = "."

    /// The key for the HttpContext metadata value that holds the CorrelationId for this transaction.
    [<Literal>]
    let CorrelationId = "correlationId"

    /// The property name for the CurrentCommand being handled by a grain.
    [<Literal>]
    let CurrentCommandProperty = "currentCommand"

    /// The property name for the ActorName being handled by a grain.
    [<Literal>]
    let ActorNameProperty = "actorName"

    /// The header name for a W3C trace.
    [<Literal>]
    let Traceparent = "traceparent"

    /// The header name for W3C trace state.
    [<Literal>]
    let Tracestate = "tracestate"

    /// The key for the HttpRequest and HttpResponse header that holds the CorrelationId for this transaction.
    [<Literal>]
    let CorrelationIdHeaderKey = "X-Correlation-Id"

    /// <summary>
    /// Validates that a string is a valid Grace object name.
    ///
    /// Regex: ^[A-Za-z][A-Za-z0-9\-]{1,63}\z
    ///
    /// A valid object name in Grace has between 2 and 64 characters, has a letter for the first character ([A-Za-z]), and letters, numbers, or a dash (-) for the rest ([A-Za-z0-9\-_]{1,63}).
    ///
    /// It ends with \z because $ also matches just before a final newline in .NET.
    ///
    /// See https://regexper.com for a diagram.
    /// </summary>
    let GraceNameRegex =
        new Regex(
            "^[A-Za-z][A-Za-z0-9\-]{1,63}\z",
            RegexOptions.CultureInvariant
            ||| RegexOptions.Compiled,
            TimeSpan.FromSeconds(1.0)
        )
    // Note: The timeout value of 1s is a crazy big maximum time; matching against this should take less than 1ms.

    /// Validates that a string is a full or partial valid SHA-256 hash value, between 2 and 64 hexadecimal characters.
    ///
    /// Regex: ^[0-9a-fA-F]{2,64}\z
    let Sha256Regex =
        new Regex(
            "^[0-9a-fA-F]{2,64}\z",
            RegexOptions.CultureInvariant
            ||| RegexOptions.Compiled,
            TimeSpan.FromSeconds(1.0)
        )

    /// Validates that a string is a lowercase full SHA-256 hash value.
    ///
    /// Regex: ^[0-9a-f]{64}\z
    let Sha256FullHashRegex =
        new Regex(
            "^[0-9a-f]{64}\z",
            RegexOptions.CultureInvariant
            ||| RegexOptions.Compiled,
            TimeSpan.FromSeconds(1.0)
        )

    /// Validates that a string is a full or partial valid BLAKE3 hash value, between 2 and 64 hexadecimal characters.
    ///
    /// Regex: ^[0-9a-fA-F]{2,64}\z
    let Blake3HashPrefixRegex =
        new Regex(
            "^[0-9a-fA-F]{2,64}\z",
            RegexOptions.CultureInvariant
            ||| RegexOptions.Compiled,
            TimeSpan.FromSeconds(1.0)
        )

    /// Validates that a string is a lowercase full BLAKE3 hash value.
    ///
    /// Regex: ^[0-9a-f]{64}\z
    let Blake3FullHashRegex =
        new Regex(
            "^[0-9a-f]{64}\z",
            RegexOptions.CultureInvariant
            ||| RegexOptions.Compiled,
            TimeSpan.FromSeconds(1.0)
        )

    /// The backoff policy used by Grace for server requests.
    let backoffWithJitter = Backoff.DecorrelatedJitterBackoffV2(medianFirstRetryDelay = (TimeSpan.FromSeconds(0.25)), retryCount = 7, fastFirst = false)

    /// An exponential retry policy, with backoffs starting at 0.25s, and retrying 8 times.
    let DefaultRetryPolicy =
        Policy
            .Handle<Exception>(fun ex -> ex.GetType() <> typeof<KeyNotFoundException>)
            .WaitAndRetry(backoffWithJitter)

    /// An exponential retry policy, with backoffs starting at 0.25s, and retrying 8 times.
    let DefaultAsyncRetryPolicy =
        Policy
            .Handle<Exception>(fun ex -> ex.GetType() <> typeof<KeyNotFoundException>)
            .WaitAndRetryAsync(backoffWithJitter)

    let private fileCopyBackoff = Backoff.LinearBackoff(initialDelay = (TimeSpan.FromSeconds(1.0)), retryCount = 16, factor = 1.5, fastFirst = false)

    /// A linear retry policy for copying files locally, with backoffs starting at 1s and retrying 16 times.
    // This retry policy helps with large files. `grace watch` will see that the file is arriving, but if that file takes longer to be written than the next tick,
    // we get an IOException when we try to compute the Sha256Hash and copy it to the object directory. This policy allows us to wait until the file is complete.
    let DefaultFileCopyRetryPolicy =
        Policy
            .Handle<IOException>(fun ex -> ex.GetType() <> typeof<KeyNotFoundException>)
            .WaitAndRetry(fileCopyBackoff)

    /// Grace's global settings for Parallel.ForEach/ForEachAsync expressions; sets MaxDegreeofParallelism to maximize performance.
    // I'm choosing a higher-than-usual number here because these parallel loops are used in code where most of the time is spent on network
    //   and disk traffic - and therefore Task<'T> - and we can run lots of them simultaneously.
    let ParallelOptions = ParallelOptions(MaxDegreeOfParallelism = Environment.ProcessorCount * 1)

    /// Limits how many items a Grace Server loop processes at once when each item mostly waits on Azure Storage.
    // The number is fixed because the server's container has less than one CPU, which .NET reports as one processor, and
    //   ProcessorCount would then run these loops one item at a time. Loops that mostly use CPU, or hold a lot of memory for
    //   each item, use ParallelOptions instead.
    let ServerStorageParallelOptions = System.Threading.Tasks.ParallelOptions(MaxDegreeOfParallelism = 16)

    /// Limits how many child DirectoryVersions the recursive read processes at once. Each child runs the same loop on its own children.
    // The limit multiplies at every level, so it stays small on every machine: four at a time in a tree five levels deep would
    //   allow 1,024 DirectoryVersions at once, enough to use up a small Cosmos DB database's throughput and the SDK's retries.
    let NestedServerStorageParallelOptions = System.Threading.Tasks.ParallelOptions(MaxDegreeOfParallelism = 2)

    /// Default directory size magic value.
    let InitialDirectorySize = int64 -1

    /// The default root branch Id for a repository. Value: 38EC9A98-00B0-4FA3-8CC5-ACFB04E445A7.
    let DefaultParentBranchId = Guid("38EC9A98-00B0-4FA3-8CC5-ACFB04E445A7") // There's nothing special about this Guid. I just generated it one day.

    /// A special Grace Event Actor Id used for publishing events in Grace.Server. Value: 63097EF4-9D67-4CFB-8010-938484668E4A.
    let GraceEventActorId = Guid("63097EF4-9D67-4CFB-8010-938484668E4A") // There's nothing special about this Guid. I just generated it one day.

    /// The name of the inter-process communication file used by grace watch to share status with other invocations of Grace.
    [<Literal>]
    let IpcFileName = "graceWatchStatus.json"

    /// The name of the file that a running `grace watch` holds open.
    [<Literal>]
    let WatchLockFileName = "graceWatch.lock"

    /// The name of the file to let `grace watch` know that `grace rebase` or `grace switch` is underway.
    [<Literal>]
    let UpdateInProgressFileName = "graceUpdateInProgress.txt"

    /// The custom alphabet to use when generating a NanoId for a CorrelationId. This alphabet is URL-safe. Consists of "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz._-".
    [<Literal>]
    let CorrelationIdAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz._-"

    /// The default value for a timestamp during record construction. Equal to 2000-01-01T00:00:00Z.
    let DefaultTimestamp = Instant.FromDateTimeUtc(DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc))

    /// The default name of the account in object storage that holds Grace objects.
    [<Literal>]
    let DefaultObjectStorageAccount = "gracevcsdevelopment"

    /// The default server-owned StoragePool for shared local/Azurite CAS placement.
    [<Literal>]
    let DefaultStoragePoolId = "default"

    /// The default container for StoragePool-scoped CAS objects.
    [<Literal>]
    let DefaultCasStorageContainerName = "grace-cas"

    /// The default object-key prefix inside the CAS storage container.
    [<Literal>]
    let DefaultCasStoragePrefix = ""

    /// Values used with Grace's MemoryCache.
    module MemoryCache =
        /// A special Guid value that means "false" or "we know there's no value here". Used in places where the cache entry value is a Guid.
        let EntityDoesNotExistGuid = Guid("27F21D8A-DA1D-4C73-8773-4AA5A5712612") // There's nothing special about this Guid. I just generated it one day.

        /// A special Guid value that means "false" or "we know there's no value here". Used in places where the cache entry value is a Guid.
        let EntityDoesNotExist = box EntityDoesNotExistGuid

        /// The default value to store in Grace's MemoryCache when an entity is known to exist. This is a one-character string because MemoryCache values are Objects, and a const string doesn't require boxing.
        [<Literal>]
        let Exists = "y"

        /// The default value to store in Grace's MemoryCache when a value is known not to exist. This is a one-character string because MemoryCache values are Objects, and a const string doesn't require boxing.
        [<Literal>]
        let DoesNotExist = "n"

        /// The key name for Grace's configuration in the MemoryCache.
        [<Literal>]
        let GraceConfiguration = "GraceConfiguration"

        /// The default expiration time for a memory cache entry, in minutes.
#if DEBUG
        let DefaultExpirationTime = TimeSpan.FromMinutes(2.0)
#else
        let DefaultExpirationTime = TimeSpan.FromMinutes(2.0)
#endif

//let DefaultMemoryCacheEntryOptions = MemoryCacheEntryOptions().SetAbsoluteExpiration(DefaultExpirationTime)

/// Contains results helpers.
module Results =
    let Ok = 0
    let Exception = -1
    let FileNotFound = -2
    let ConfigurationFileNotFound = -3
    let InvalidConfigurationFile = -4
    let NotParsed = -98
    let CommandNotFound = -99
    let ThisShouldNeverHappen = -999
