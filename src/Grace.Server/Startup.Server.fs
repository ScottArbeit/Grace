namespace Grace.Server

#nowarn "44"

open Asp.Versioning
open Asp.Versioning.ApiExplorer
open Azure.Core
open Azure.Identity
open Azure.Monitor.OpenTelemetry.Exporter
open Giraffe
open Giraffe.EndpointRouting
open Grace.Actors
open Grace.Shared
open Grace.Shared.AzureEnvironment
open Grace.Shared.Utilities
open Grace.Server
open Grace.Server.Middleware
open Grace.Server.ReminderService
open Grace.Server.Security
open Grace.Server.Security.TestAuth
open Grace.Shared.Parameters
open Grace.Shared.Parameters.Library
open Grace.Types.Automation
open Grace.Types.Common
open Grace.Types.Authorization
open Grace.Types.PersonalAccessToken
open Grace.Types.Library
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.JwtBearer
open Microsoft.AspNetCore.Authorization
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.HttpLogging
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.ResponseCompression
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Hosting.Internal
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Microsoft.OpenApi
open NodaTime
open OpenTelemetry
open OpenTelemetry.Exporter
open OpenTelemetry.Instrumentation.AspNetCore
open OpenTelemetry.Metrics
open OpenTelemetry.Resources
open OpenTelemetry.Trace
open Orleans
open Orleans.Persistence.Cosmos
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open Swashbuckle.AspNetCore.Swagger
open System
open System.Reflection
open System.Text.Json
open System.Collections.Generic
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Text
open System.Threading
open System.Threading.Tasks
open FSharpPlus
open System.Net.Http
open System.Net.Security
open System.Security.Cryptography.X509Certificates
open Microsoft.IdentityModel.Tokens
open System.Security.Claims

/// Contains Grace Server application behavior and supporting helpers.
module Application =

    /// Encode the counter clock as Unix seconds and nanoseconds within the second without rounding across UTC days.
    let internal storageChangeJson (batch: RepositoryStorageMeter.ChangeBatch) =
        batch
        |> List.map (fun (id, change) ->
            {|
                StoragePoolId = id.StoragePoolId
                ManifestAddress = id.ManifestAddress
                Revision = id.Revision
                LogicalBytesDelta = change.LogicalBytesDelta
                RecordedAtSeconds = change.RecordedAt.ToUnixTimeSeconds()
                RecordedAtNanoseconds = change.RecordedAt.InUtc().NanosecondOfSecond
            |})
        |> System.Text.Json.JsonSerializer.Serialize

    /// Refuses local-only mode on a deployed server, which must keep storage history, and beside a connection string,
    /// where one of the two settings must be a mistake. DebugAzure is Development too, but only local runs set GRACE_TESTING.
    let internal validateOperationsSqlLocalOnly (isDevelopment: bool) (isTesting: bool) (connectionString: string) =
        let localOnly = Constants.EnvironmentVariables.OperationsSqlLocalOnly

        if not (isDevelopment && isTesting) then
            invalidOp $"{localOnly} works only on a local development server. Every other server requires Operations SQL."

        if not (String.IsNullOrWhiteSpace connectionString) then
            invalidOp $"Set {localOnly} or {Constants.EnvironmentVariables.OperationsSqlConnectionString}, not both."

    /// Stands in for the Operations SQL writer in local-only mode. The meter still applies each change to its current total
    /// and its counters release it, but no history is kept, so storage history is Unknown and never zero. Logs once.
    let internal skipStorageHistory (log: ILogger) : RepositoryStorageMeter.RecordChanges =
        let logged = ref 0

        fun _ _ _ ->
            if Interlocked.Exchange(logged, 1) = 0 then
                log.LogWarning(
                    "{CurrentInstant}: Node: {HostName}; Local-only mode is on, so this server keeps no storage history. Storage history is Unknown, not zero.",
                    getCurrentInstantExtended (),
                    getMachineName
                )

            Task.CompletedTask

    /// Selects how the storage meter records changes. Only the explicit local-only setting skips Operations SQL, and it is
    /// checked here, before the server starts. A missing connection string never turns it on. Recording a change then fails
    /// and is retried.
    let internal selectRecordChanges
        (configuration: IConfiguration)
        (isDevelopment: bool)
        (isTesting: bool)
        : ILoggerFactory -> RepositoryStorageMeter.RecordChanges
        =
        let connectionString = configuration[getConfigKey Constants.EnvironmentVariables.OperationsSqlConnectionString]

        if configuration.GetValue<bool>(getConfigKey Constants.EnvironmentVariables.OperationsSqlLocalOnly) then
            validateOperationsSqlLocalOnly isDevelopment isTesting connectionString
            fun loggerFactory -> skipStorageHistory (loggerFactory.CreateLogger("RepositoryStorageMeter.Server"))
        else
            let storageChanges = Grace.Operations.Data.OperationsStorageChanges(connectionString)

            let recordChanges: RepositoryStorageMeter.RecordChanges =
                fun ct repositoryId batch -> storageChanges.RecordAsync(repositoryId, storageChangeJson batch, ct) :> Task

            fun _ -> recordChanges

    /// Waits until a local Cosmos sentinel write and its cleanup have both completed successfully.
    let internal waitForLocalCosmosWriteReadiness
        maxAttempts
        (writeSentinel: CancellationToken -> Task)
        (deleteSentinel: CancellationToken -> Task)
        (delay: CancellationToken -> Task)
        (log: ILogger)
        (ct: CancellationToken)
        =
        task {
            let mutable attempt = 0
            let mutable writeConfirmed = false
            let mutable ready = false
            let mutable lastFailure: exn = null

            while not ready && attempt < maxAttempts do
                ct.ThrowIfCancellationRequested()
                attempt <- attempt + 1

                try
                    if not writeConfirmed then
                        do! writeSentinel ct
                        writeConfirmed <- true

                    do! deleteSentinel ct
                    writeConfirmed <- false
                    ready <- true
                with ex ->
                    lastFailure <- ex
                    log.LogWarning("Cosmos DB container write probe not ready, retry {Try}...", attempt)

                    if attempt < maxAttempts then
                        do! delay ct

            if not ready then
                return raise (TimeoutException("Cosmos DB container did not become write-ready in time.", lastFailure))
        }

    /// Picks the Azure Monitor connection string, or an empty string when Grace.Server sends nothing to Azure Monitor.
    /// The off switch is read only from the process environment, so no configuration source, user secrets
    /// included, can turn Azure Monitor back on.
    let resolveAzureMonitorConnectionString (getEnvironmentVariable: string -> string) (configuration: IConfiguration) =
        let isTruthy (value: string) =
            not (String.IsNullOrWhiteSpace value)
            && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase))

        if isTruthy (getEnvironmentVariable Constants.EnvironmentVariables.AzureMonitorDisabled) then
            String.Empty
        else
            let connectionString = getEnvironmentVariable Constants.EnvironmentVariables.ApplicationInsightsConnectionString

            if String.IsNullOrWhiteSpace connectionString then
                configuration["Grace:ApplicationInsightsConnectionString"]
            else
                connectionString

    /// Describes Grace Server in every trace and metric it exports. The service name is the same as Grace Server's
    /// resource name in the Aspire AppHost.
    let describeTelemetryResource (attributes: IEnumerable<KeyValuePair<string, obj>>) (resourceBuilder: ResourceBuilder) =
        resourceBuilder.AddService("grace-server").AddTelemetrySdk().AddAttributes(attributes)

    /// Chooses which replies to compress. The framework would compress every JSON reply, even one so small that
    /// compressing it costs more time than it saves. This compresses a reply only when its length is known and is at
    /// least 1 KB. Every Grace route sends its length with its JSON. The exception is the short reply to an unsupported
    /// client version. A route that returns a secret is never compressed, whatever its length.
    type JsonReplyCompression(services: IServiceProvider, options: IOptions<ResponseCompressionOptions>) =
        inherit ResponseCompressionProvider(services, options)

        /// Routes whose replies can hold an access token, a signed link, or a webhook's address and signing key. A new
        /// route that returns one of these belongs here too. Matching ignores case, as Grace's routes do.
        static let routesWithSecrets =
            [|
                PathString "/approval"
                PathString "/artifact"
                PathString "/authenticate/token"
                PathString "/cache"
                PathString "/directory/getZipFile"
                PathString "/libraries/content"
                PathString "/storage"
                PathString "/webhook"
                PathString "/work/attachments"
            |]

        /// Decides, when a reply writes its first byte, whether to compress it.
        override _.ShouldCompressResponse(context: HttpContext) =
            let length = context.Response.ContentLength

            length.HasValue
            && length.Value >= 1024L
            && not (
                routesWithSecrets
                |> Array.exists (fun route -> context.Request.Path.StartsWithSegments(route, StringComparison.OrdinalIgnoreCase))
            )
            && base.ShouldCompressResponse context

    /// Represents cosmos warmup used by Grace Server APIs and background services.
    type CosmosWarmup(cosmosClient: CosmosClient, configuration: IConfiguration, log: ILogger<CosmosWarmup>) =
        interface IHostedService with
            /// Starts the host service after configuration bootstrap has completed.
            member _.StartAsync(ct: CancellationToken) : Task =
                log.LogInformation("Waiting for Cosmos DB emulator to be ready...")

                let debugEnvironment = configuration[getConfigKey Constants.EnvironmentVariables.DebugEnvironment]
                let isLocal = String.Equals(debugEnvironment, "Local", StringComparison.OrdinalIgnoreCase)

                if isLocal then
                    let databaseName = configuration[getConfigKey Constants.EnvironmentVariables.AzureCosmosDBDatabaseName]
                    let containerName = configuration[getConfigKey Constants.EnvironmentVariables.AzureCosmosDBContainerName]

                    if
                        String.IsNullOrWhiteSpace(databaseName)
                        || String.IsNullOrWhiteSpace(containerName)
                    then
                        invalidOp "Local Cosmos DB database and container names are required for write-readiness probing."

                    let container = cosmosClient.GetContainer(databaseName, containerName)
                    let sentinelId = $"grace-write-readiness-{Guid.NewGuid():N}"

                    let sentinelPartitionKey = PartitionKeyBuilder().Add(sentinelId).Add("Readiness").Add(sentinelId).Build()

                    let sentinel = Dictionary<string, obj>()
                    sentinel["id"] <- sentinelId
                    sentinel["PartitionKey"] <- sentinelId
                    sentinel["PartitionKey2"] <- "Readiness"
                    sentinel["PartitionKey3"] <- sentinelId
                    sentinel["kind"] <- "grace-cosmos-write-readiness"

                    /// Confirms the configured local Cosmos container accepts a durable item write.
                    let writeSentinel probeCt =
                        task {
                            let! _ = cosmosClient.ReadAccountAsync()

                            let! _ = container.UpsertItemAsync(sentinel, sentinelPartitionKey, cancellationToken = probeCt)

                            return ()
                        }
                        :> Task

                    /// Removes the local readiness sentinel, accepting confirmed absence after an uncertain delete response.
                    let deleteSentinel probeCt =
                        task {
                            try
                                let! _ = container.DeleteItemAsync<Dictionary<string, obj>>(sentinelId, sentinelPartitionKey, cancellationToken = probeCt)

                                return ()
                            with :? CosmosException as ex when ex.StatusCode = System.Net.HttpStatusCode.NotFound ->
                                // A previous delete may have committed before its response was lost.
                                // NotFound confirms that cleanup is complete.
                                return ()

                        }
                        :> Task

                    waitForLocalCosmosWriteReadiness 120 writeSentinel deleteSentinel (fun probeCt -> Task.Delay(250, probeCt)) log ct :> Task
                else

                    /// Implements rec for the server request pipeline.
                    let rec loop i =
                        task {
                            if i > 120 || ct.IsCancellationRequested then
                                log.LogError("Cosmos DB emulator was not ready in time.")
                                return ()
                            else
                                try
                                    let! _ = cosmosClient.ReadAccountAsync()
                                    log.LogInformation("Cosmos DB emulator ready.")
                                    return ()
                                with ex ->
                                    log.LogWarning("Cosmos DB emulator not ready, retry {Try}...", i)
                                    do! Task.Delay(1000, ct)
                                    return! loop (i + 1)
                        }

                    loop 1 :> Task

            /// Stops the host service during graceful server shutdown.
            member _.StopAsync(_ct: CancellationToken) : Task = Task.CompletedTask

    let private defaultAzureCredential = lazy (DefaultAzureCredential())

    /// Represents startup used by Grace Server APIs and background services.
    type Startup(configuration: IConfiguration) =

        do
            ApplicationContext.setConfiguration configuration
            ApplicationContext.loadContributorOwnedWorkEnabled ()

            ApplicationContext.loadPubSubSettings () |> ApplicationContext.setPubSubSettings

        let graceServerVersion = BuildInfo.fromAssembly(Assembly.GetExecutingAssembly()).InformationalVersion

        /// Authorizes a repository route against the repository's recorded owner and organization, without reading it.
        /// ValidateIds puts a repository in GraceIds only after confirming that its recorded owner and organization match
        /// the request, from the repository's record or from a cache entry keyed by all three. A warm request therefore
        /// makes no Orleans call to be authorized. `/repository/create`, the one route where ValidateIds takes the
        /// request's repository ID as given, authorizes against the organization instead.
        let repositoryResourceFromContext (context: HttpContext) =
            task {
                let graceIds = Services.getGraceIds context
                return Resource.Repository(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId)
            }

        /// Implements artifact repository permission from query for the server request pipeline.
        let artifactRepositoryPermissionFromQuery (context: HttpContext) =
            task {
                let correlationId = Services.getCorrelationId context

                /// Gets try get query guid data needed by the server flow.
                let tryGetQueryGuid queryParameterName =
                    match context.Request.Query.TryGetValue queryParameterName with
                    | true, values when values.Count > 0 && not (String.IsNullOrWhiteSpace values[0]) ->
                        let mutable parsed = Guid.Empty

                        if Guid.TryParse(values[0], &parsed) && parsed <> Guid.Empty then
                            Ok parsed
                        else
                            Error(GraceError.Create $"{queryParameterName} must be a non-empty GUID." correlationId)
                    | _ -> Error(GraceError.Create $"{queryParameterName} is required." correlationId)

                match tryGetQueryGuid "ownerId", tryGetQueryGuid "organizationId", tryGetQueryGuid "repositoryId" with
                | Ok ownerId, Ok organizationId, Ok repositoryId ->
                    return Ok(Operation.RepositoryRead, Resource.Repository(ownerId, organizationId, repositoryId))
                | Error error, _, _
                | _, Error error, _
                | _, _, Error error -> return Error error
            }

        /// Implements owner resource from context for the server request pipeline.
        let ownerResourceFromContext (context: HttpContext) =
            task {
                let graceIds = Services.getGraceIds context
                return Resource.Owner graceIds.OwnerId
            }

        /// Implements organization resource from context for the server request pipeline.
        let organizationResourceFromContext (context: HttpContext) =
            task {
                let graceIds = Services.getGraceIds context
                return Resource.Organization(graceIds.OwnerId, graceIds.OrganizationId)
            }

        /// Implements branch resource from context for the server request pipeline.
        let branchResourceFromContext (context: HttpContext) =
            task {
                let graceIds = Services.getGraceIds context
                return Resource.Branch(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId, graceIds.BranchId)
            }

        /// Implements upload path resources from context for the server request pipeline.
        let uploadPathResourcesFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Storage.GetUploadMetadataForFilesParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let graceIds = Services.getGraceIds context

                return StorageAuthorizationResources.uploadMetadataResources graceIds.OwnerId graceIds.OrganizationId graceIds.RepositoryId parameters
            }

        /// Builds authorization resources for issuing upload URIs.
        let uploadUriResourcesFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Storage.GetUploadUriParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let graceIds = Services.getGraceIds context

                return StorageAuthorizationResources.uploadUriResources graceIds.OwnerId graceIds.OrganizationId graceIds.RepositoryId parameters
            }

        /// Implements download path resource from context for the server request pipeline.
        let downloadPathResourceFromContext (context: HttpContext) =
            task {
                let graceIds = Services.getGraceIds context

                match! StorageDownloadRequestBinding.bindGetDownloadUriParameters context (Services.getCorrelationId context) with
                | Error error -> return Error error
                | Ok parameters ->
                    return
                        Ok(
                            Operation.PathRead,
                            StorageAuthorizationResources.downloadUriResource graceIds.OwnerId graceIds.OrganizationId graceIds.RepositoryId parameters
                        )
            }

        /// Implements annotate path resource from context for the server request pipeline.
        let annotatePathResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Branch.AnnotateParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let correlationId = Services.getCorrelationId context

                if Object.ReferenceEquals(parameters, null) then
                    return Error(GraceError.Create "Annotate parameters must not be null." correlationId)
                elif String.IsNullOrWhiteSpace parameters.Path then
                    return Error(GraceError.Create "Annotation Path must be a relative file path." correlationId)
                else
                    let graceIds = Services.getGraceIds context
                    let normalizedPath = normalizeFilePath parameters.Path
                    return Ok(Operation.PathRead, Resource.Path(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId, normalizedPath))
            }

        /// Implements invalid content block address error for the server request pipeline.
        let invalidContentBlockAddressError correlationId =
            GraceError.Create "ContentBlockAddress must be a 64-character hexadecimal BLAKE3 value." correlationId

        /// Validates validate content block address for resource inputs before server processing continues.
        let validateContentBlockAddressForResource correlationId contentBlockAddress =
            match ContentAddress.tryNormalizeBlake3Address contentBlockAddress with
            | Some normalizedAddress -> Ok normalizedAddress
            | None -> Error(invalidContentBlockAddressError correlationId)

        /// Implements content block upload path resource from context for the server request pipeline.
        let contentBlockUploadPathResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Storage.GetContentBlockUploadUriParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let correlationId = Services.getCorrelationId context
                let graceIds = Services.getGraceIds context

                match validateContentBlockAddressForResource correlationId parameters.ContentBlockAddress with
                | Error error -> return Error error
                | Ok contentBlockAddress ->
                    parameters.ContentBlockAddress <- contentBlockAddress

                    return
                        Ok(
                            Operation.PathWrite,
                            StorageAuthorizationResources.contentBlockUploadResource graceIds.OwnerId graceIds.OrganizationId graceIds.RepositoryId parameters
                        )
            }

        /// Implements content block download path resource from context for the server request pipeline.
        let contentBlockDownloadPathResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Storage.GetContentBlockDownloadUriParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let correlationId = Services.getCorrelationId context
                let graceIds = Services.getGraceIds context

                match validateContentBlockAddressForResource correlationId parameters.ContentBlockAddress with
                | Error error -> return Error error
                | Ok contentBlockAddress ->
                    parameters.ContentBlockAddress <- contentBlockAddress

                    match
                        StorageAuthorizationResources.tryContentBlockDownloadResource
                            correlationId
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters
                    with
                    | Error error -> return Error error
                    | Ok resource -> return Ok(Operation.PathRead, resource)
            }

        /// Implements upload session path resource from context for the server request pipeline.
        let uploadSessionPathResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Storage.UploadSessionStorageParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let graceIds = Services.getGraceIds context

                return StorageAuthorizationResources.uploadSessionResource graceIds.OwnerId graceIds.OrganizationId graceIds.RepositoryId parameters
            }

        /// Handles the Grace Server compose handlers request.
        let composeHandlers (first: HttpHandler) (second: HttpHandler) : HttpHandler = fun next context -> first (second next) context

        /// Handles the Grace Server require system admin request.
        let requireSystemAdmin: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.SystemAdmin (fun _ -> task { return Resource.System })

        /// Handles the Grace Server require system operate or admin request.
        let requireSystemOperateOrAdmin: HttpHandler =
            AuthorizationMiddleware.requiresAnyPermission [ Operation.SystemAdmin; Operation.SystemOperate ] (fun _ -> task { return Resource.System })

        /// Handles the Grace Server require owner admin request.
        let requireOwnerAdmin: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.OwnerAdmin ownerResourceFromContext

        /// Handles the Grace Server require owner write or admin request.
        let requireOwnerWriteOrAdmin: HttpHandler =
            AuthorizationMiddleware.requiresAnyPermission [ Operation.OwnerAdmin; Operation.OwnerWrite ] ownerResourceFromContext

        /// Handles the Grace Server require owner read request.
        let requireOwnerRead: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.OwnerRead ownerResourceFromContext

        /// Requires OrganizationAdmin on the organization the request names. ValidateIds resolves an organization by its ID without checking its owner, and inherited permissions come from
        /// the owner the request names, so this wrapper first confirms that owner is the one Grace recorded for the
        /// organization. That costs one Organization actor read per request.
        let requireOrganizationAdmin: HttpHandler =
            AuthorizationMiddleware.requiresPermissionOnRecordedScope Operation.OrganizationAdmin organizationResourceFromContext (fun context resource ->
                AuthorizationMiddleware.organizationRecordedUnderRequestOwner
                    (fun organizationId -> Grace.Actors.Services.getRecordedOrganizationOwner organizationId (Services.getCorrelationId context))
                    resource)

        /// Handles the Grace Server require organization write or admin request.
        let requireOrganizationWriteOrAdmin: HttpHandler =
            AuthorizationMiddleware.requiresAnyPermission [ Operation.OrganizationAdmin; Operation.OrganizationWrite ] organizationResourceFromContext

        /// Handles the Grace Server require organization read request.
        let requireOrganizationRead: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.OrganizationRead organizationResourceFromContext

        /// Handles the Grace Server require repository admin request.
        let requireRepositoryAdmin: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.RepositoryAdmin repositoryResourceFromContext

        /// Handles the Grace Server require repository write or admin request.
        let requireRepositoryWriteOrAdmin: HttpHandler =
            AuthorizationMiddleware.requiresAnyPermission [ Operation.RepositoryAdmin; Operation.RepositoryWrite ] repositoryResourceFromContext

        /// Handles the Grace Server require repository read request.
        let requireRepositoryRead: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.RepositoryRead repositoryResourceFromContext

        /// Requires the whole-root ZIP rule on the Repository the request names.
        let requireWholeRootRead: HttpHandler = AuthorizationMiddleware.requiresWholeRootRead repositoryResourceFromContext

        /// Handles the Grace Server require repository write request.
        let requireRepositoryWrite: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.RepositoryWrite repositoryResourceFromContext

        /// Requires repository-scoped library read permission.
        let requireLibraryRead: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.LibraryRead repositoryResourceFromContext

        /// Requires repository-scoped library write permission.
        let requireLibraryWrite: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.LibraryWrite repositoryResourceFromContext

        /// Handles the Grace Server require artifact repository read request.
        let requireArtifactRepositoryRead: HttpHandler = AuthorizationMiddleware.requiresPermissionResolved artifactRepositoryPermissionFromQuery

        /// Requires BranchAdmin for a command on a Branch the caller can observe; a hidden Branch answers as missing (#1251).
        let requireBranchAdmin: HttpHandler =
            composeHandlers Branch.HiddenBranchCommandAsMissing (AuthorizationMiddleware.requiresPermission Operation.BranchAdmin branchResourceFromContext)

        /// Requires BranchWrite or BranchAdmin for a command on a Branch the caller can observe; a hidden Branch answers as
        /// missing (#1251).
        let requireBranchWriteOrAdmin: HttpHandler =
            composeHandlers
                Branch.HiddenBranchCommandAsMissing
                (AuthorizationMiddleware.requiresAnyPermission [ Operation.BranchAdmin; Operation.BranchWrite ] branchResourceFromContext)

        /// Handles the Grace Server require branch read request.
        let requireBranchRead: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.BranchRead branchResourceFromContext

        /// Requires BranchWrite for a command on a Branch the caller can observe; a hidden Branch answers as missing (#1251).
        let requireBranchWrite: HttpHandler =
            composeHandlers Branch.HiddenBranchCommandAsMissing (AuthorizationMiddleware.requiresPermission Operation.BranchWrite branchResourceFromContext)

        /// Implements approval policy resource from context for the server request pipeline.
        let approvalPolicyResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Approval.ApprovalPolicyParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let scope = ApprovalCommon.scopeFromPolicyParameters parameters
                return ApprovalCommon.resourceFromApprovalScope scope
            }

        /// Implements approval request list resource from context for the server request pipeline.
        let approvalRequestListResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Approval.ApprovalRequestParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let scope = ApprovalRequest.resolveRequestLookupScope context parameters
                return ApprovalCommon.resourceFromApprovalScope scope
            }

        /// Implements webhook rule resource from context for the server request pipeline.
        let webhookRuleResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Webhook.WebhookRuleParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let scope = WebhookCommon.scopeFromRuleParameters parameters
                return WebhookCommon.resourceFromWebhookScope scope
            }

        /// Implements webhook delivery list resource from context for the server request pipeline.
        let webhookDeliveryListResourceFromContext (context: HttpContext) =
            task {
                context.Request.EnableBuffering()
                let! parameters = context.BindJsonAsync<Webhook.WebhookDeliveryParameters>()

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let scope = WebhookCommon.scopeFromDeliveryParameters parameters
                return WebhookCommon.resourceFromWebhookScope scope
            }

        /// Handles the Grace Server require approval policy manage request.
        let requireApprovalPolicyManage: HttpHandler =
            AuthorizationMiddleware.requiresPermission Operation.ApprovalPolicyManage approvalPolicyResourceFromContext

        /// Handles the Grace Server require approval policy show request.
        let requireApprovalPolicyShow: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalPolicy.resolveStoredPolicyForManage<Approval.ShowApprovalPolicyParameters>

        /// Handles the Grace Server require approval policy update request.
        let requireApprovalPolicyUpdate: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalPolicy.resolveStoredPolicyForManage<Approval.UpdateApprovalPolicyParameters>

        /// Handles the Grace Server require approval policy enable request.
        let requireApprovalPolicyEnable: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalPolicy.resolveStoredPolicyForManage<Approval.EnableApprovalPolicyParameters>

        /// Handles the Grace Server require approval policy disable request.
        let requireApprovalPolicyDisable: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalPolicy.resolveStoredPolicyForManage<Approval.DisableApprovalPolicyParameters>

        /// Handles the Grace Server require approval policy delete request.
        let requireApprovalPolicyDelete: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalPolicy.resolveStoredPolicyForManage<Approval.DeleteApprovalPolicyParameters>

        /// Handles the Grace Server require approval request read request.
        let requireApprovalRequestRead: HttpHandler =
            AuthorizationMiddleware.requiresPermission Operation.ApprovalRequestRead approvalRequestListResourceFromContext

        /// Handles the Grace Server require approval request show request.
        let requireApprovalRequestShow: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalRequest.resolveStoredRequestForRead<Approval.ShowApprovalRequestParameters>

        /// Handles the Grace Server require approval request history request.
        let requireApprovalRequestHistory: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalRequest.resolveStoredRequestForRead<Approval.ApprovalRequestHistoryParameters>

        /// Handles the Grace Server require approval request approve request.
        let requireApprovalRequestApprove: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalRequest.resolveStoredRequestForRespond<Approval.ApproveApprovalRequestParameters>

        /// Handles the Grace Server require approval request reject request.
        let requireApprovalRequestReject: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved ApprovalRequest.resolveStoredRequestForRespond<Approval.RejectApprovalRequestParameters>

        /// Handles the Grace Server require webhook rule manage request.
        let requireWebhookRuleManage: HttpHandler = AuthorizationMiddleware.requiresPermission Operation.WebhookManage webhookRuleResourceFromContext

        /// Handles the Grace Server require webhook rule show request.
        let requireWebhookRuleShow: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved WebhookRule.resolveStoredRuleForManage<Webhook.ShowWebhookRuleParameters>

        /// Handles the Grace Server require webhook rule update request.
        let requireWebhookRuleUpdate: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved WebhookRule.resolveStoredRuleForManage<Webhook.UpdateWebhookRuleParameters>

        /// Handles the Grace Server require webhook rule enable request.
        let requireWebhookRuleEnable: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved WebhookRule.resolveStoredRuleForManage<Webhook.EnableWebhookRuleParameters>

        /// Handles the Grace Server require webhook rule disable request.
        let requireWebhookRuleDisable: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved WebhookRule.resolveStoredRuleForManage<Webhook.DisableWebhookRuleParameters>

        /// Handles the Grace Server require webhook rule delete request.
        let requireWebhookRuleDelete: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved WebhookRule.resolveStoredRuleForManage<Webhook.DeleteWebhookRuleParameters>

        /// Handles the Grace Server require webhook rule test request.
        let requireWebhookRuleTest: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved WebhookRule.resolveStoredRuleForManage<Webhook.TestWebhookRuleParameters>

        /// Handles the Grace Server require webhook delivery read request.
        let requireWebhookDeliveryRead: HttpHandler =
            AuthorizationMiddleware.requiresPermission Operation.WebhookDeliveryRead webhookDeliveryListResourceFromContext

        /// Handles the Grace Server require webhook delivery show request.
        let requireWebhookDeliveryShow: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved WebhookDelivery.resolveStoredDeliveryForRead<Webhook.ShowWebhookDeliveryParameters>

        /// Only a live Branch belonging to the request's Repository can authorize the upload.
        let uploadBranchExists context branchId =
            task {
                let ids = Services.getGraceIds context
                let correlationId = Services.getCorrelationId context
                let actor = Grace.Actors.Extensions.ActorProxy.Branch.CreateActorProxy branchId ids.RepositoryId correlationId
                let! branch = actor.Get correlationId

                return
                    branch.BranchId = branchId
                    && branch.RepositoryId = ids.RepositoryId
                    && branch.OwnerId = ids.OwnerId
                    && branch.OrganizationId = ids.OrganizationId
                    && branch.DeletedAt.IsNone
            }

        /// Handles the Grace Server require path write request.
        let requirePathWrite: HttpHandler =
            AuthorizationMiddleware.requiresPermissions Operation.PathWrite uploadPathResourcesFromContext
            |> StorageAuthorizationResources.requireUploadScope uploadBranchExists

        /// Handles the Grace Server require path write for upload uri request.
        let requirePathWriteForUploadUri: HttpHandler =
            AuthorizationMiddleware.requiresPermissions Operation.PathWrite uploadUriResourcesFromContext
            |> StorageAuthorizationResources.requireUploadScope uploadBranchExists

        /// Handles the Grace Server require path read request.
        let requirePathRead: HttpHandler = AuthorizationMiddleware.requiresPermissionResolved downloadPathResourceFromContext

        /// Handles the Grace Server require annotate path read request.
        let requireAnnotatePathRead: HttpHandler = AuthorizationMiddleware.requiresPermissionResolved annotatePathResourceFromContext

        /// Handles the Grace Server require path write for content block upload uri request.
        let requirePathWriteForContentBlockUploadUri: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved contentBlockUploadPathResourceFromContext
            |> StorageAuthorizationResources.requireUploadScope uploadBranchExists

        /// Handles the Grace Server require path read for content block download uri request.
        let requirePathReadForContentBlockDownloadUri: HttpHandler =
            AuthorizationMiddleware.requiresPermissionResolved contentBlockDownloadPathResourceFromContext

        /// Handles the Grace Server require path write for upload session request.
        let requirePathWriteForUploadSession: HttpHandler =
            AuthorizationMiddleware.requiresPermission Operation.PathWrite uploadSessionPathResourceFromContext
            |> StorageAuthorizationResources.requireUploadScope uploadBranchExists

        let activeAgentSessionsByAgentKey = ConcurrentDictionary<string, AgentSessionInfo>()
        let activeAgentSessionsBySessionId = ConcurrentDictionary<string, string>()
        let agentSessionOperationCache = ConcurrentDictionary<string, AgentSessionOperationResult>()
        let bootstrappedAgentKeys = ConcurrentDictionary<string, byte>()

        /// Parses try parse guid input into the server model.
        let tryParseGuid (value: string) =
            let mutable parsed = Guid.Empty

            if
                String.IsNullOrWhiteSpace value |> not
                && Guid.TryParse(value, &parsed)
                && parsed <> Guid.Empty
            then
                Some parsed
            else
                Option.None

        /// Resolves resolve repository id data from request or repository state.
        let resolveRepositoryId (graceIds: GraceIds) (repositoryIdFromParameters: string) =
            if graceIds.RepositoryId <> RepositoryId.Empty then
                graceIds.RepositoryId
            else
                repositoryIdFromParameters
                |> tryParseGuid
                |> Option.defaultValue RepositoryId.Empty

        /// Normalizes normalize operation id data for stable server comparisons.
        let normalizeOperationId (operationId: string) (operationName: string) (correlationId: CorrelationId) =
            if String.IsNullOrWhiteSpace operationId then
                $"{operationName}-{correlationId}"
            else
                operationId.Trim()

        /// Normalizes normalize session source data for stable server comparisons.
        let normalizeSessionSource (source: string) = if String.IsNullOrWhiteSpace source then "cli" else source.Trim()

        /// Converts server authentication data into agent key.
        let toAgentKey (repositoryId: RepositoryId) (agentId: string) =
            if repositoryId = RepositoryId.Empty || String.IsNullOrWhiteSpace agentId then
                String.Empty
            else
                $"{repositoryId:N}:{agentId.Trim().ToLowerInvariant()}"

        /// Normalizes normalize replay identity data for stable server comparisons.
        let normalizeReplayIdentity (identity: string) =
            if String.IsNullOrWhiteSpace identity then
                "unknown"
            else
                identity.Trim().ToLowerInvariant()

        /// Converts server authentication data into replay key.
        let toReplayKey (repositoryId: RepositoryId) (identity: string) (operationId: string) =
            $"{repositoryId:N}|{normalizeReplayIdentity identity}|{normalizeReplayIdentity operationId}"

        /// Writes agent session parameters from grace ids onto the current response or server state.
        let setAgentSessionParametersFromGraceIds (graceIds: GraceIds) (parameters: Common.AgentSessionParameters) =
            if graceIds.OwnerId <> OwnerId.Empty then
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OwnerName <- $"{graceIds.OwnerName}"

            if graceIds.OrganizationId <> OrganizationId.Empty then
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.OrganizationName <- $"{graceIds.OrganizationName}"

            if graceIds.RepositoryId <> RepositoryId.Empty then
                parameters.RepositoryId <- graceIds.RepositoryIdString
                parameters.RepositoryName <- $"{graceIds.RepositoryName}"

        /// Captures the persisted agent-session result, including operation id and idempotent replay status.
        let createOperationResult (session: AgentSessionInfo) (message: string) (operationId: string) (wasReplay: bool) =
            { AgentSessionOperationResult.Default with Session = session; Message = message; OperationId = operationId; WasIdempotentReplay = wasReplay }

        /// Adds repository and request-supplied scope identifiers to the event metadata for an agent-session command.
        let buildAgentSessionMetadata
            (context: HttpContext)
            (repositoryId: RepositoryId)
            (parameters: Common.AgentSessionParameters)
            (session: AgentSessionInfo)
            =
            let metadata = Services.createMetadata context

            if repositoryId <> RepositoryId.Empty then
                metadata.Properties[nameof RepositoryId] <- $"{repositoryId}"

            if String.IsNullOrWhiteSpace parameters.OwnerId |> not then
                metadata.Properties[nameof OwnerId] <- parameters.OwnerId

            if String.IsNullOrWhiteSpace parameters.OrganizationId |> not then
                metadata.Properties[nameof OrganizationId] <- parameters.OrganizationId

            if String.IsNullOrWhiteSpace session.AgentId |> not then
                metadata.Properties["ActorId"] <- session.AgentId

            if String.IsNullOrWhiteSpace session.SessionId |> not then
                metadata.Properties["SessionId"] <- session.SessionId

            metadata

        /// Implements emit agent session event for the server request pipeline.
        let emitAgentSessionEvent
            (context: HttpContext)
            (eventType: AutomationEventType)
            (metadata: EventMetadata)
            (operationResult: AgentSessionOperationResult)
            =
            task {
                match EventingPublisher.tryCreateAgentSessionEnvelope eventType metadata operationResult with
                | Some envelope -> do! Notification.routeAutomationEvent context.RequestServices envelope
                | None -> ()
            }

        /// Gets try get active session by agent key data needed by the server flow.
        let tryGetActiveSessionByAgentKey (agentKey: string) =
            match activeAgentSessionsByAgentKey.TryGetValue(agentKey) with
            | true, session when session.LifecycleState = AgentSessionLifecycleState.Active -> Some(agentKey, session)
            | _ -> Option.None

        /// Attempts to remove session by agent key and returns an option or result instead of throwing.
        let tryRemoveSessionByAgentKey (agentKey: string) =
            let mutable removedSession = AgentSessionInfo.Default

            activeAgentSessionsByAgentKey.TryRemove(agentKey, &removedSession) |> ignore

        /// Attempts to remove session lookup and returns an option or result instead of throwing.
        let tryRemoveSessionLookup (sessionId: string) =
            let mutable removedAgentKey = String.Empty

            activeAgentSessionsBySessionId.TryRemove(sessionId, &removedAgentKey) |> ignore

        /// Resolves try resolve active session data from request or repository state.
        let tryResolveActiveSession (repositoryId: RepositoryId) (agentId: string) (sessionId: string) (workItemIdOrNumber: string) =
            let repositoryPrefix = $"{repositoryId:N}:"

            if String.IsNullOrWhiteSpace sessionId |> not then
                match activeAgentSessionsBySessionId.TryGetValue(sessionId) with
                | true, agentKey when agentKey.StartsWith(repositoryPrefix, StringComparison.OrdinalIgnoreCase) -> tryGetActiveSessionByAgentKey agentKey
                | _ -> Option.None
            elif String.IsNullOrWhiteSpace agentId |> not then
                let agentKey = toAgentKey repositoryId agentId
                tryGetActiveSessionByAgentKey agentKey
            elif String.IsNullOrWhiteSpace workItemIdOrNumber |> not then
                activeAgentSessionsByAgentKey
                |> Seq.tryPick (fun keyValue ->
                    if
                        keyValue.Key.StartsWith(repositoryPrefix, StringComparison.OrdinalIgnoreCase)
                        && keyValue.Value.LifecycleState = AgentSessionLifecycleState.Active
                        && keyValue.Value.WorkItemIdOrNumber.Equals(workItemIdOrNumber, StringComparison.OrdinalIgnoreCase)
                    then
                        Some(keyValue.Key, keyValue.Value)
                    else
                        Option.None)
            else
                Option.None

        /// Handles the Grace Server start agent session request.
        let startAgentSession: HttpHandler =
            fun (_next: HttpFunc) (context: HttpContext) ->
                task {
                    let graceIds = Services.getGraceIds context
                    let correlationId = Services.getCorrelationId context

                    let! parameters = context |> Services.parse<Common.StartAgentSessionParameters>

                    setAgentSessionParametersFromGraceIds graceIds (parameters :> Common.AgentSessionParameters)

                    if String.IsNullOrWhiteSpace parameters.AgentId then
                        return!
                            context
                            |> Services.result400BadRequest (GraceError.Create "AgentId is required to start an agent session." correlationId)
                    elif String.IsNullOrWhiteSpace parameters.WorkItemIdOrNumber then
                        return!
                            context
                            |> Services.result400BadRequest (GraceError.Create "WorkItemIdOrNumber is required to start an agent session." correlationId)
                    else
                        let repositoryId = resolveRepositoryId graceIds parameters.RepositoryId

                        if repositoryId = RepositoryId.Empty then
                            return!
                                context
                                |> Services.result400BadRequest (GraceError.Create "RepositoryId is required to start an agent session." correlationId)
                        else
                            let operationId = normalizeOperationId parameters.OperationId "start" correlationId
                            let replayKey = toReplayKey repositoryId parameters.AgentId operationId

                            match agentSessionOperationCache.TryGetValue(replayKey) with
                            | true, replayResult ->
                                let replay = { replayResult with WasIdempotentReplay = true }

                                return! context |> Services.result200Ok (GraceReturnValue.Create replay correlationId)
                            | _ ->
                                let agentKey = toAgentKey repositoryId parameters.AgentId
                                let source = normalizeSessionSource parameters.Source

                                match tryGetActiveSessionByAgentKey agentKey with
                                | Some(_, existingSession) ->
                                    if existingSession.WorkItemIdOrNumber.Equals(parameters.WorkItemIdOrNumber, StringComparison.OrdinalIgnoreCase) then
                                        let replayResult =
                                            createOperationResult existingSession "Work session is already active for this work item." operationId true

                                        agentSessionOperationCache[replayKey] <- replayResult

                                        return!
                                            context
                                            |> Services.result200Ok (GraceReturnValue.Create replayResult correlationId)
                                    else
                                        let graceError =
                                            GraceError.Create
                                                ($"An active session already exists for work item '{existingSession.WorkItemIdOrNumber}'. Stop it before starting another.")
                                                correlationId

                                        return! context |> Services.result400BadRequest graceError
                                | None ->
                                    let now = getCurrentInstant ()

                                    let newSession =
                                        { AgentSessionInfo.Default with
                                            SessionId =
                                                (if String.IsNullOrWhiteSpace parameters.OperationId then
                                                     Guid.NewGuid().ToString("N")
                                                 else
                                                     parameters.OperationId.Trim())
                                            AgentId = parameters.AgentId
                                            AgentDisplayName = parameters.AgentDisplayName
                                            WorkItemIdOrNumber = parameters.WorkItemIdOrNumber
                                            PromotionSetId = parameters.PromotionSetId
                                            Source = source
                                            LifecycleState = AgentSessionLifecycleState.Active
                                            StartedAt = Some now
                                            LastUpdatedAt = Some now
                                        }

                                    activeAgentSessionsByAgentKey[agentKey] <- newSession
                                    activeAgentSessionsBySessionId[newSession.SessionId] <- agentKey

                                    let operationResult = createOperationResult newSession "Agent work session started." operationId false

                                    agentSessionOperationCache[replayKey] <- operationResult

                                    let metadata = buildAgentSessionMetadata context repositoryId (parameters :> Common.AgentSessionParameters) newSession

                                    do! emitAgentSessionEvent context AutomationEventType.AgentWorkStarted metadata operationResult

                                    if bootstrappedAgentKeys.TryAdd(agentKey, 0uy) then
                                        do! emitAgentSessionEvent context AutomationEventType.AgentBootstrapped metadata operationResult

                                    return!
                                        context
                                        |> Services.result200Ok (GraceReturnValue.Create operationResult correlationId)
                }

        /// Handles the Grace Server stop agent session request.
        let stopAgentSession: HttpHandler =
            fun (_next: HttpFunc) (context: HttpContext) ->
                task {
                    let graceIds = Services.getGraceIds context
                    let correlationId = Services.getCorrelationId context

                    let! parameters = context |> Services.parse<Common.StopAgentSessionParameters>

                    setAgentSessionParametersFromGraceIds graceIds (parameters :> Common.AgentSessionParameters)

                    let repositoryId = resolveRepositoryId graceIds parameters.RepositoryId

                    if repositoryId = RepositoryId.Empty then
                        return!
                            context
                            |> Services.result400BadRequest (GraceError.Create "RepositoryId is required to stop an agent session." correlationId)
                    else
                        let operationId = normalizeOperationId parameters.OperationId "stop" correlationId

                        let replayIdentity =
                            if String.IsNullOrWhiteSpace parameters.AgentId |> not then
                                parameters.AgentId
                            elif String.IsNullOrWhiteSpace parameters.SessionId |> not then
                                parameters.SessionId
                            elif String.IsNullOrWhiteSpace parameters.WorkItemIdOrNumber |> not then
                                parameters.WorkItemIdOrNumber
                            else
                                "unknown"

                        let replayKey = toReplayKey repositoryId replayIdentity operationId

                        match agentSessionOperationCache.TryGetValue(replayKey) with
                        | true, replayResult ->
                            let replay = { replayResult with WasIdempotentReplay = true }

                            return! context |> Services.result200Ok (GraceReturnValue.Create replay correlationId)
                        | _ ->
                            match tryResolveActiveSession repositoryId parameters.AgentId parameters.SessionId parameters.WorkItemIdOrNumber with
                            | Some(agentKey, activeSession) ->
                                if
                                    String.IsNullOrWhiteSpace parameters.WorkItemIdOrNumber |> not
                                    && not
                                       <| activeSession.WorkItemIdOrNumber.Equals(parameters.WorkItemIdOrNumber, StringComparison.OrdinalIgnoreCase)
                                then
                                    return!
                                        context
                                        |> Services.result400BadRequest (
                                            GraceError.Create
                                                ($"Active session targets work item '{activeSession.WorkItemIdOrNumber}', but stop requested '{parameters.WorkItemIdOrNumber}'.")
                                                correlationId
                                        )
                                else
                                    let now = getCurrentInstant ()

                                    let stoppedSession =
                                        { activeSession with
                                            LifecycleState = AgentSessionLifecycleState.Stopped
                                            LastUpdatedAt = Some now
                                            StoppedAt = Some now
                                        }

                                    tryRemoveSessionByAgentKey agentKey
                                    tryRemoveSessionLookup activeSession.SessionId

                                    let stopMessage =
                                        if String.IsNullOrWhiteSpace parameters.StopReason then
                                            "Agent work session stopped."
                                        else
                                            $"Agent work session stopped: {parameters.StopReason}"

                                    let operationResult = createOperationResult stoppedSession stopMessage operationId false

                                    agentSessionOperationCache[replayKey] <- operationResult

                                    let metadata = buildAgentSessionMetadata context repositoryId (parameters :> Common.AgentSessionParameters) stoppedSession

                                    do! emitAgentSessionEvent context AutomationEventType.AgentWorkStopped metadata operationResult

                                    return!
                                        context
                                        |> Services.result200Ok (GraceReturnValue.Create operationResult correlationId)
                            | None ->
                                let now = getCurrentInstant ()

                                let inactiveSession =
                                    { AgentSessionInfo.Default with
                                        SessionId = parameters.SessionId
                                        AgentId = parameters.AgentId
                                        AgentDisplayName = parameters.AgentDisplayName
                                        WorkItemIdOrNumber = parameters.WorkItemIdOrNumber
                                        Source = "cli"
                                        LifecycleState = AgentSessionLifecycleState.Inactive
                                        LastUpdatedAt = Some now
                                        StoppedAt = Some now
                                    }

                                let operationResult =
                                    createOperationResult inactiveSession "No active session matched this request. Nothing to stop." operationId true

                                agentSessionOperationCache[replayKey] <- operationResult

                                return!
                                    context
                                    |> Services.result200Ok (GraceReturnValue.Create operationResult correlationId)
                }

        /// Handles the Grace Server get agent session status request.
        let getAgentSessionStatus: HttpHandler =
            fun (_next: HttpFunc) (context: HttpContext) ->
                task {
                    let graceIds = Services.getGraceIds context
                    let correlationId = Services.getCorrelationId context

                    let! parameters = context |> Services.parse<Common.GetAgentSessionStatusParameters>

                    setAgentSessionParametersFromGraceIds graceIds (parameters :> Common.AgentSessionParameters)

                    let repositoryId = resolveRepositoryId graceIds parameters.RepositoryId

                    if repositoryId = RepositoryId.Empty then
                        return!
                            context
                            |> Services.result400BadRequest (GraceError.Create "RepositoryId is required to get agent session status." correlationId)
                    else
                        let now = getCurrentInstant ()

                        let result =
                            match tryResolveActiveSession repositoryId parameters.AgentId parameters.SessionId parameters.WorkItemIdOrNumber with
                            | Some(_, activeSession) ->
                                createOperationResult
                                    activeSession
                                    "Active agent session found."
                                    (normalizeOperationId String.Empty "status" correlationId)
                                    false
                            | None ->
                                let inactiveSession =
                                    { AgentSessionInfo.Default with
                                        SessionId = parameters.SessionId
                                        AgentId = parameters.AgentId
                                        AgentDisplayName = parameters.AgentDisplayName
                                        WorkItemIdOrNumber = parameters.WorkItemIdOrNumber
                                        LifecycleState = AgentSessionLifecycleState.Inactive
                                        LastUpdatedAt = Some now
                                    }

                                createOperationResult
                                    inactiveSession
                                    "No active agent session matched this request."
                                    (normalizeOperationId String.Empty "status" correlationId)
                                    false

                        return! context |> Services.result200Ok (GraceReturnValue.Create result correlationId)
                }

        /// Handles the Grace Server get active agent session request.
        let getActiveAgentSession: HttpHandler =
            fun (_next: HttpFunc) (context: HttpContext) ->
                task {
                    let graceIds = Services.getGraceIds context
                    let correlationId = Services.getCorrelationId context

                    let! parameters = context |> Services.parse<Common.GetActiveAgentSessionParameters>

                    setAgentSessionParametersFromGraceIds graceIds (parameters :> Common.AgentSessionParameters)

                    let repositoryId = resolveRepositoryId graceIds parameters.RepositoryId

                    if repositoryId = RepositoryId.Empty then
                        return!
                            context
                            |> Services.result400BadRequest (GraceError.Create "RepositoryId is required to get the active agent session." correlationId)
                    else
                        let now = getCurrentInstant ()

                        let result =
                            match tryResolveActiveSession repositoryId parameters.AgentId String.Empty parameters.WorkItemIdOrNumber with
                            | Some(_, activeSession) ->
                                createOperationResult
                                    activeSession
                                    "Active agent session found."
                                    (normalizeOperationId String.Empty "active" correlationId)
                                    false
                            | None ->
                                let inactiveSession =
                                    { AgentSessionInfo.Default with
                                        AgentId = parameters.AgentId
                                        AgentDisplayName = parameters.AgentDisplayName
                                        WorkItemIdOrNumber = parameters.WorkItemIdOrNumber
                                        LifecycleState = AgentSessionLifecycleState.Inactive
                                        LastUpdatedAt = Some now
                                    }

                                createOperationResult
                                    inactiveSession
                                    "No active agent session matched this request."
                                    (normalizeOperationId String.Empty "active" correlationId)
                                    false

                        return! context |> Services.result200Ok (GraceReturnValue.Create result correlationId)
                }

        /// Handles the Grace Server list active agent sessions request.
        let listActiveAgentSessions: HttpHandler =
            fun (_next: HttpFunc) (context: HttpContext) ->
                task {
                    let graceIds = Services.getGraceIds context
                    let correlationId = Services.getCorrelationId context

                    let! parameters = context |> Services.parse<Common.ListActiveAgentSessionsParameters>

                    setAgentSessionParametersFromGraceIds graceIds (parameters :> Common.AgentSessionParameters)

                    let repositoryId = resolveRepositoryId graceIds parameters.RepositoryId

                    if repositoryId = RepositoryId.Empty then
                        return!
                            context
                            |> Services.result400BadRequest (GraceError.Create "RepositoryId is required to list active agent sessions." correlationId)
                    else
                        let repositoryPrefix = $"{repositoryId:N}:"

                        let maximumSessionCount =
                            if parameters.MaximumSessionCount <= 0 then
                                25
                            else
                                parameters.MaximumSessionCount

                        let sessions =
                            activeAgentSessionsByAgentKey
                            |> Seq.filter (fun keyValue ->
                                keyValue.Key.StartsWith(repositoryPrefix, StringComparison.OrdinalIgnoreCase)
                                && keyValue.Value.LifecycleState = AgentSessionLifecycleState.Active)
                            |> Seq.map (fun keyValue -> keyValue.Value)
                            |> Seq.sortByDescending (fun session ->
                                match session.LastUpdatedAt with
                                | Some instant -> instant.ToUnixTimeTicks()
                                | None -> Int64.MinValue)
                            |> Seq.truncate maximumSessionCount
                            |> Seq.toList

                        let result =
                            { AgentSessionListResult.Default with
                                Sessions = sessions
                                Count = sessions.Length
                                Message = $"Found {sessions.Length} active agent session(s)."
                            }

                        return! context |> Services.result200Ok (GraceReturnValue.Create result correlationId)
                }

        let endpoints =
            [
                GET
                    [
                        route
                            "/"
                            (warbler (fun _ ->
                                htmlString
                                    $"<h1>Hello From Grace Server {graceServerVersion}!</h1><br/><p>The current server time is: {getCurrentInstantExtended ()}.</p>"))
                        |> addMetadata (AllowAnonymousAttribute())
                        route
                            "/healthz"
                            (warbler (fun _ ->
                                htmlString $"<h1>Grace server seems healthy!</h1><br/><p>The current server time is: {getCurrentInstantExtended ()}.</p>"))
                        |> addMetadata (AllowAnonymousAttribute())
                    ]
                PUT []
                subRoute
                    "/approval/policy"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireApprovalPolicyManage ApprovalPolicy.Create)
                                |> addMetadata typeof<Approval.CreateApprovalPolicyParameters>

                                route "/list" (composeHandlers requireApprovalPolicyManage ApprovalPolicy.List)
                                |> addMetadata typeof<Approval.ListApprovalPoliciesParameters>

                                route "/show" (composeHandlers requireApprovalPolicyShow ApprovalPolicy.Show)
                                |> addMetadata typeof<Approval.ShowApprovalPolicyParameters>

                                route "/update" (composeHandlers requireApprovalPolicyUpdate ApprovalPolicy.Update)
                                |> addMetadata typeof<Approval.UpdateApprovalPolicyParameters>

                                route "/enable" (composeHandlers requireApprovalPolicyEnable ApprovalPolicy.Enable)
                                |> addMetadata typeof<Approval.EnableApprovalPolicyParameters>

                                route "/disable" (composeHandlers requireApprovalPolicyDisable ApprovalPolicy.Disable)
                                |> addMetadata typeof<Approval.DisableApprovalPolicyParameters>

                                route "/delete" (composeHandlers requireApprovalPolicyDelete ApprovalPolicy.Delete)
                                |> addMetadata typeof<Approval.DeleteApprovalPolicyParameters>

                                route "/evaluate" (composeHandlers requireApprovalPolicyManage ApprovalPolicy.Evaluate)
                                |> addMetadata typeof<Approval.EvaluateApprovalPolicyParameters>
                            ]
                    ]
                subRoute
                    "/approval/request"
                    [
                        POST
                            [
                                route "/list" (composeHandlers requireApprovalRequestRead ApprovalRequest.List)
                                |> addMetadata typeof<Approval.ListApprovalRequestsParameters>

                                route "/_seedGenerated" ApprovalRequest.SeedGenerated
                                |> addMetadata typeof<Approval.SeedGeneratedApprovalRequestParameters>

                                route "/show" (composeHandlers requireApprovalRequestShow ApprovalRequest.Show)
                                |> addMetadata typeof<Approval.ShowApprovalRequestParameters>

                                route "/approve" (composeHandlers requireApprovalRequestApprove ApprovalRequest.Approve)
                                |> addMetadata typeof<Approval.ApproveApprovalRequestParameters>

                                route "/reject" (composeHandlers requireApprovalRequestReject ApprovalRequest.Reject)
                                |> addMetadata typeof<Approval.RejectApprovalRequestParameters>

                                route "/history" (composeHandlers requireApprovalRequestHistory ApprovalRequest.History)
                                |> addMetadata typeof<Approval.ApprovalRequestHistoryParameters>
                            ]
                    ]
                subRoute
                    "/webhook/rule"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireWebhookRuleManage WebhookRule.Create)
                                |> addMetadata typeof<Webhook.CreateWebhookRuleParameters>

                                route "/list" (composeHandlers requireWebhookRuleManage WebhookRule.List)
                                |> addMetadata typeof<Webhook.ListWebhookRulesParameters>

                                route "/show" (composeHandlers requireWebhookRuleShow WebhookRule.Show)
                                |> addMetadata typeof<Webhook.ShowWebhookRuleParameters>

                                route "/update" (composeHandlers requireWebhookRuleUpdate WebhookRule.Update)
                                |> addMetadata typeof<Webhook.UpdateWebhookRuleParameters>

                                route "/enable" (composeHandlers requireWebhookRuleEnable WebhookRule.Enable)
                                |> addMetadata typeof<Webhook.EnableWebhookRuleParameters>

                                route "/disable" (composeHandlers requireWebhookRuleDisable WebhookRule.Disable)
                                |> addMetadata typeof<Webhook.DisableWebhookRuleParameters>

                                route "/delete" (composeHandlers requireWebhookRuleDelete WebhookRule.Delete)
                                |> addMetadata typeof<Webhook.DeleteWebhookRuleParameters>

                                route "/test" (composeHandlers requireWebhookRuleTest WebhookRule.Test)
                                |> addMetadata typeof<Webhook.TestWebhookRuleParameters>
                            ]
                    ]
                subRoute
                    "/webhook/delivery"
                    [
                        POST
                            [
                                route "/list" (composeHandlers requireWebhookDeliveryRead WebhookDelivery.List)
                                |> addMetadata typeof<Webhook.ListWebhookDeliveriesParameters>

                                route "/show" (composeHandlers requireWebhookDeliveryShow WebhookDelivery.Show)
                                |> addMetadata typeof<Webhook.ShowWebhookDeliveryParameters>
                            ]
                    ]
                subRoute
                    "/branch"
                    [
                        POST
                            [
                                route "/assign" (composeHandlers requireBranchWriteOrAdmin Branch.Assign)
                                |> addMetadata typeof<Branch.AssignParameters>

                                route "/annotate" (composeHandlers requireBranchRead (composeHandlers requireAnnotatePathRead Branch.Annotate))
                                |> addMetadata typeof<Branch.AnnotateParameters>

                                (route "/checkpoint" (composeHandlers requireBranchWriteOrAdmin Branch.Checkpoint)
                                 |> addMetadata typeof<Branch.CreateReferenceParameters>)

                                route "/commit" (composeHandlers requireBranchWriteOrAdmin Branch.Commit)
                                |> addMetadata typeof<Branch.CreateReferenceParameters>

                                route "/create" (composeHandlers requireRepositoryWriteOrAdmin Branch.Create)
                                |> addMetadata typeof<Branch.CreateBranchParameters>

                                route "/createExternal" (composeHandlers requireBranchWriteOrAdmin Branch.CreateExternal)
                                |> addMetadata typeof<Branch.CreateReferenceParameters>

                                route "/delete" (composeHandlers requireBranchAdmin Branch.Delete)
                                |> addMetadata typeof<Branch.DeleteBranchParameters>

                                route "/enableAssign" (composeHandlers requireBranchAdmin Branch.EnableAssign)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/enableAutoRebase" (composeHandlers requireBranchAdmin Branch.EnableAutoRebase)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/enableCheckpoint" (composeHandlers requireBranchAdmin Branch.EnableCheckpoint)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/enableCommit" (composeHandlers requireBranchAdmin Branch.EnableCommit)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/enableExternal" (composeHandlers requireBranchAdmin Branch.EnableExternal)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/enablePromotion" (composeHandlers requireBranchAdmin Branch.EnablePromotion)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/enableSave" (composeHandlers requireBranchAdmin Branch.EnableSave)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/enableTag" (composeHandlers requireBranchAdmin Branch.EnableTag)
                                |> addMetadata typeof<Branch.EnableFeatureParameters>

                                route "/setPromotionMode" (composeHandlers requireBranchAdmin Branch.SetPromotionMode)
                                |> addMetadata typeof<Branch.SetPromotionModeParameters>

                                route "/get" (composeHandlers requireBranchRead Branch.Get)
                                |> addMetadata typeof<Branch.GetBranchParameters>

                                route "/getEvents" Branch.GetEvents
                                |> addMetadata typeof<Branch.GetBranchParameters>

                                route "/getConnect" (composeHandlers requireRepositoryRead (composeHandlers requireBranchRead Branch.GetConnect))
                                |> addMetadata typeof<Branch.GetReferenceMaterializationBoundaryParameters>

                                route "/getReferenceMaterializationBoundary" (composeHandlers requireBranchRead Branch.GetReferenceMaterializationBoundary)
                                |> addMetadata typeof<Branch.GetReferenceMaterializationBoundaryParameters>

                                route "/resolveReferenceEventBoundary" (composeHandlers requireBranchRead Branch.ResolveReferenceEventBoundary)
                                |> addMetadata typeof<Branch.ResolveReferenceEventBoundaryParameters>

                                route "/replayReferenceEvents" (composeHandlers requireBranchRead Branch.ReplayReferenceEvents)
                                |> addMetadata typeof<Branch.ReplayReferenceEventsParameters>

                                route "/getExternals" Branch.GetExternals
                                |> addMetadata typeof<Branch.GetReferenceParameters>

                                route "/getCheckpoints" Branch.GetCheckpoints
                                |> addMetadata typeof<Branch.GetBranchParameters>

                                route "/getCommits" Branch.GetCommits
                                |> addMetadata typeof<Branch.GetBranchParameters>

                                route "/getDiffsForReferenceType" Branch.GetDiffsForReferenceType
                                |> addMetadata typeof<Branch.GetDiffsForReferenceTypeParameters>

                                route "/getParentBranch" Branch.GetParentBranch
                                |> addMetadata typeof<Branch.GetBranchParameters>

                                route "/getPromotions" Branch.GetPromotions
                                |> addMetadata typeof<Branch.GetReferenceParameters>

                                route "/getRecursiveSize" Branch.GetRecursiveSize
                                |> addMetadata typeof<Branch.ListContentsParameters>

                                route "/getReference" Branch.GetReference
                                |> addMetadata typeof<Branch.GetReferenceParameters>

                                route "/getReferences" Branch.GetReferences
                                |> addMetadata typeof<Branch.GetReferencesParameters>

                                route "/getSaves" Branch.GetSaves
                                |> addMetadata typeof<Branch.GetReferenceParameters>

                                route "/getTags" Branch.GetTags
                                |> addMetadata typeof<Branch.GetReferenceParameters>

                                route "/getVersion" Branch.GetVersion
                                |> addMetadata typeof<Branch.GetBranchVersionParameters>

                                route "/listContents" Branch.ListContents
                                |> addMetadata typeof<Branch.ListContentsParameters>

                                route "/promote" (composeHandlers requireBranchWriteOrAdmin Branch.Promote)
                                |> addMetadata typeof<Branch.CreateReferenceParameters>

                                route "/rebase" (composeHandlers requireBranchWrite Branch.Rebase)
                                |> addMetadata typeof<Branch.RebaseParameters>

                                route "/revealReference" (composeHandlers requireBranchWriteOrAdmin Branch.RevealReference)
                                |> addMetadata typeof<Branch.RevealReferenceParameters>

                                route "/save" (composeHandlers requireBranchWriteOrAdmin Branch.Save)
                                |> addMetadata typeof<Branch.CreateReferenceParameters>

                                route "/tag" (composeHandlers requireBranchWriteOrAdmin Branch.Tag)
                                |> addMetadata typeof<Branch.CreateReferenceParameters>

                                route "/updateParentBranch" (composeHandlers requireBranchAdmin Branch.UpdateParentBranch)
                                |> addMetadata typeof<Branch.UpdateParentBranchParameters>
                            ]
                    ]
                subRoute
                    "/diff"
                    [
                        POST
                            [
                                route "/getDiff" (composeHandlers requireRepositoryRead Diff.GetDiff)
                                |> addMetadata typeof<Diff.GetDiffParameters>

                                route "/getDiffBySha256Hash" (composeHandlers requireRepositoryRead Diff.GetDiffBySha256Hash)
                                |> addMetadata typeof<Diff.GetDiffBySha256HashParameters>

                                route "/getDiffByBlake3Hash" (composeHandlers requireRepositoryRead Diff.GetDiffByBlake3Hash)
                                |> addMetadata typeof<Diff.GetDiffByBlake3HashParameters>

                                route "/populate" (composeHandlers requireRepositoryRead Diff.Populate)
                                |> addMetadata typeof<Diff.PopulateParameters>
                            ]
                    ]
                subRoute
                    "/cache"
                    [
                        GET
                            [
                                route "/artifact-grant-validation-key" Cache.GetArtifactGrantValidationKey
                                |> addMetadata (AllowAnonymousAttribute())
                            ]
                        POST
                            [
                                route "/prepareDirectoryVersionZip" Cache.PrepareDirectoryVersionZip
                                |> addMetadata typeof<Grace.Shared.Parameters.Cache.PrepareDirectoryVersionZipParameters>

                                route "/redeemDirectoryVersionZipFill" Cache.RedeemDirectoryVersionZipFill
                                |> addMetadata typeof<Grace.Shared.Parameters.Cache.RedeemDirectoryVersionZipFillParameters>
                                |> addMetadata (AllowAnonymousAttribute())
                            ]
                    ]
                subRoute
                    "/directory"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireRepositoryRead DirectoryVersion.Create)
                                |> addMetadata typeof<DirectoryVersion.CreateParameters>

                                route "/get" (composeHandlers requireRepositoryRead DirectoryVersion.Get)
                                |> addMetadata typeof<DirectoryVersion.GetParameters>

                                route "/getByDirectoryIds" (composeHandlers requireRepositoryRead DirectoryVersion.GetByDirectoryIds)
                                |> addMetadata typeof<DirectoryVersion.GetByDirectoryIdsParameters>

                                route "/getBySha256Hash" (composeHandlers requireRepositoryRead DirectoryVersion.GetBySha256Hash)
                                |> addMetadata typeof<DirectoryVersion.GetBySha256HashParameters>

                                route "/getByBlake3Hash" (composeHandlers requireRepositoryRead DirectoryVersion.GetByBlake3Hash)
                                |> addMetadata typeof<DirectoryVersion.GetByBlake3HashParameters>

                                route "/getDirectoryVersionsRecursive" (composeHandlers requireRepositoryRead DirectoryVersion.GetDirectoryVersionsRecursive)
                                |> addMetadata typeof<DirectoryVersion.GetParameters>

                                route "/getZipFile" (composeHandlers requireWholeRootRead DirectoryVersion.GetZipFile)
                                |> addMetadata typeof<DirectoryVersion.GetZipFileParameters>

                                route "/saveDirectoryVersions" (composeHandlers requireRepositoryRead DirectoryVersion.SaveDirectoryVersions)
                                |> addMetadata typeof<DirectoryVersion.SaveDirectoryVersionsParameters>
                            ]
                    ]
                subRoute "/notifications" [ GET [] ]
                subRoute
                    "/organization"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireOwnerWriteOrAdmin Organization.Create)
                                |> addMetadata typeof<Organization.CreateOrganizationParameters>

                                route "/delete" (composeHandlers requireOrganizationAdmin Organization.Delete)
                                |> addMetadata typeof<Organization.DeleteOrganizationParameters>

                                route "/get" (composeHandlers requireOrganizationRead Organization.Get)
                                |> addMetadata typeof<Organization.GetOrganizationParameters>

                                route "/listRepositories" Organization.ListRepositories
                                |> addMetadata typeof<Organization.GetOrganizationParameters>

                                route "/setDescription" Organization.SetDescription
                                |> addMetadata typeof<Organization.SetOrganizationDescriptionParameters>

                                route "/setName" (composeHandlers requireOrganizationAdmin Organization.SetName)
                                |> addMetadata typeof<Organization.SetOrganizationNameParameters>

                                route "/setSearchVisibility" Organization.SetSearchVisibility
                                |> addMetadata typeof<Organization.SetOrganizationSearchVisibilityParameters>

                                route "/setType" Organization.SetType
                                |> addMetadata typeof<Organization.SetOrganizationTypeParameters>

                                route "/undelete" (composeHandlers requireOrganizationAdmin Organization.Undelete)
                                |> addMetadata typeof<Organization.UndeleteOrganizationParameters>
                            ]
                    ]
                subRoute
                    "/owner"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireSystemOperateOrAdmin Owner.Create)
                                |> addMetadata typeof<Owner.CreateOwnerParameters>

                                route "/delete" (composeHandlers requireOwnerAdmin Owner.Delete)
                                |> addMetadata typeof<Owner.DeleteOwnerParameters>

                                route "/get" (composeHandlers requireOwnerRead Owner.Get)
                                |> addMetadata typeof<Owner.GetOwnerParameters>

                                route "/listOrganizations" Owner.ListOrganizations
                                |> addMetadata typeof<Owner.GetOwnerParameters>

                                route "/setDescription" Owner.SetDescription
                                |> addMetadata typeof<Owner.SetOwnerDescriptionParameters>

                                route "/setName" (composeHandlers requireOwnerAdmin Owner.SetName)
                                |> addMetadata typeof<Owner.SetOwnerNameParameters>

                                route "/setSearchVisibility" Owner.SetSearchVisibility
                                |> addMetadata typeof<Owner.SetOwnerSearchVisibilityParameters>

                                route "/setType" Owner.SetType
                                |> addMetadata typeof<Owner.SetOwnerTypeParameters>

                                route "/undelete" (composeHandlers requireOwnerAdmin Owner.Undelete)
                                |> addMetadata typeof<Owner.UndeleteOwnerParameters>
                            ]
                    ]
                subRoute
                    "/agent"
                    [
                        POST
                            [
                                route "/session/start" (composeHandlers requireRepositoryWrite startAgentSession)
                                |> addMetadata typeof<Grace.Shared.Parameters.Common.StartAgentSessionParameters>

                                route "/session/stop" (composeHandlers requireRepositoryWrite stopAgentSession)
                                |> addMetadata typeof<Grace.Shared.Parameters.Common.StopAgentSessionParameters>

                                route "/session/status" (composeHandlers requireRepositoryRead getAgentSessionStatus)
                                |> addMetadata typeof<Grace.Shared.Parameters.Common.GetAgentSessionStatusParameters>

                                route "/session/active" (composeHandlers requireRepositoryRead getActiveAgentSession)
                                |> addMetadata typeof<Grace.Shared.Parameters.Common.GetActiveAgentSessionParameters>

                                route "/session/listActive" (composeHandlers requireRepositoryRead listActiveAgentSessions)
                                |> addMetadata typeof<Grace.Shared.Parameters.Common.ListActiveAgentSessionsParameters>
                            ]
                    ]
                subRoute
                    "/work"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireRepositoryWriteOrAdmin WorkItem.Create)
                                |> addMetadata typeof<WorkItem.CreateWorkItemParameters>

                                route "/get" (composeHandlers requireRepositoryRead WorkItem.Get)
                                |> addMetadata typeof<WorkItem.GetWorkItemParameters>

                                route "/update" (composeHandlers requireRepositoryWrite WorkItem.Update)
                                |> addMetadata typeof<WorkItem.UpdateWorkItemParameters>

                                route "/description/set" (composeHandlers requireRepositoryWrite WorkItem.SetDescription)
                                |> addMetadata typeof<WorkItem.SetWorkItemDescriptionParameters>

                                route "/description/clear" (composeHandlers requireRepositoryWrite WorkItem.ClearDescription)
                                |> addMetadata typeof<WorkItem.ClearWorkItemDescriptionParameters>

                                route "/add-summary" (composeHandlers requireRepositoryWrite WorkItem.AddSummary)
                                |> addMetadata typeof<WorkItem.AddSummaryParameters>

                                route "/link/reference" (composeHandlers requireRepositoryWrite WorkItem.LinkReference)
                                |> addMetadata typeof<WorkItem.LinkReferenceParameters>

                                route "/link/artifact" (composeHandlers requireRepositoryWrite WorkItem.LinkArtifact)
                                |> addMetadata typeof<WorkItem.LinkArtifactParameters>

                                route "/link/promotion-set" (composeHandlers requireRepositoryWrite WorkItem.LinkPromotionSet)
                                |> addMetadata typeof<WorkItem.LinkPromotionSetParameters>

                                route "/links/list" (composeHandlers requireRepositoryRead WorkItem.GetLinks)
                                |> addMetadata typeof<WorkItem.GetWorkItemLinksParameters>

                                route "/attachments/list" (composeHandlers requireRepositoryRead WorkItem.ListAttachments)
                                |> addMetadata typeof<WorkItem.ListWorkItemAttachmentsParameters>

                                route "/attachments/show" (composeHandlers requireRepositoryRead WorkItem.ShowAttachment)
                                |> addMetadata typeof<WorkItem.ShowWorkItemAttachmentParameters>

                                route "/attachments/download" (composeHandlers requireRepositoryRead WorkItem.DownloadAttachment)
                                |> addMetadata typeof<WorkItem.DownloadWorkItemAttachmentParameters>

                                route "/attachments/delete" (composeHandlers requireRepositoryWrite WorkItem.DeleteAttachment)
                                |> addMetadata typeof<WorkItem.DeleteWorkItemAttachmentParameters>

                                route "/attachments/undelete" (composeHandlers requireRepositoryWrite WorkItem.UndeleteAttachment)
                                |> addMetadata typeof<WorkItem.UndeleteWorkItemAttachmentParameters>

                                route "/links/remove/reference" (composeHandlers requireRepositoryWrite WorkItem.RemoveReferenceLink)
                                |> addMetadata typeof<WorkItem.RemoveReferenceLinkParameters>

                                route "/links/remove/promotion-set" (composeHandlers requireRepositoryWrite WorkItem.RemovePromotionSetLink)
                                |> addMetadata typeof<WorkItem.RemovePromotionSetLinkParameters>

                                route "/links/remove/artifact" (composeHandlers requireRepositoryWrite WorkItem.RemoveArtifactLink)
                                |> addMetadata typeof<WorkItem.RemoveArtifactLinkParameters>

                                route "/links/remove/artifact-type" (composeHandlers requireRepositoryWrite WorkItem.RemoveArtifactTypeLinks)
                                |> addMetadata typeof<WorkItem.RemoveArtifactTypeLinksParameters>
                            ]
                    ]
                subRoute
                    "/policy"
                    [
                        POST
                            [
                                route "/current" Policy.GetCurrent
                                |> addMetadata typeof<Policy.GetPolicyParameters>

                                route "/acknowledge" Policy.Acknowledge
                                |> addMetadata typeof<Policy.AcknowledgePolicyParameters>

                                route "/_seedSnapshot" Policy.SeedSnapshot
                                |> addMetadata typeof<Policy.SeedPolicySnapshotParameters>
                            ]
                    ]
                subRoute
                    "/review"
                    [
                        POST
                            [
                                route "/notes" Review.GetNotes
                                |> addMetadata typeof<Review.GetReviewNotesParameters>

                                route "/candidate/resolve" Review.ResolveCandidateIdentity
                                |> addMetadata typeof<Review.ResolveCandidateIdentityParameters>

                                route "/candidate/get" Review.GetCandidate
                                |> addMetadata typeof<Review.CandidateProjectionParameters>

                                route "/candidate/required-actions" Review.GetCandidateRequiredActions
                                |> addMetadata typeof<Review.CandidateProjectionParameters>

                                route "/candidate/attestations" Review.GetCandidateAttestations
                                |> addMetadata typeof<Review.CandidateProjectionParameters>

                                route "/report/get" Review.GetReviewReport
                                |> addMetadata typeof<Review.CandidateProjectionParameters>

                                route "/candidate/retry" Review.RetryCandidate
                                |> addMetadata typeof<Review.CandidateProjectionParameters>

                                route "/candidate/cancel" Review.CancelCandidate
                                |> addMetadata typeof<Review.CandidateProjectionParameters>

                                route "/candidate/gate-rerun" Review.RerunCandidateGate
                                |> addMetadata typeof<Review.CandidateGateRerunParameters>

                                route "/checkpoint" Review.Checkpoint
                                |> addMetadata typeof<Review.ReviewCheckpointParameters>

                                route "/resolve" Review.ResolveFinding
                                |> addMetadata typeof<Review.ResolveFindingParameters>
                            ]
                    ]
                subRoute
                    "/queue"
                    [
                        POST
                            [
                                route "/status" Queue.Status |> addMetadata typeof<Queue.QueueStatusParameters>

                                route "/enqueue" Queue.Enqueue |> addMetadata typeof<Queue.EnqueueParameters>

                                route "/pause" Queue.Pause |> addMetadata typeof<Queue.QueueActionParameters>

                                route "/resume" Queue.Resume |> addMetadata typeof<Queue.QueueActionParameters>

                                route "/dequeue" Queue.Dequeue
                                |> addMetadata typeof<Queue.PromotionSetActionParameters>
                            ]
                    ]
                subRoute
                    "/promotion-set"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireRepositoryWriteOrAdmin PromotionSet.Create)
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.CreatePromotionSetParameters>

                                route "/get" PromotionSet.Get
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.GetPromotionSetParameters>

                                route "/get-events" PromotionSet.GetEvents
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.GetPromotionSetEventsParameters>

                                route "/update-input-promotions" PromotionSet.UpdateInputPromotions
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters>

                                route "/recompute" PromotionSet.Recompute
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.RecomputePromotionSetParameters>

                                route "/apply" PromotionSet.Apply
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.ApplyPromotionSetParameters>

                                routef "/%O/resolve-conflicts" PromotionSet.ResolveConflicts
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.ResolvePromotionSetConflictsParameters>

                                route "/delete" PromotionSet.Delete
                                |> addMetadata typeof<Grace.Shared.Parameters.PromotionSet.DeletePromotionSetParameters>
                            ]
                    ]
                subRoute
                    "/validation-set"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireRepositoryWriteOrAdmin ValidationSet.Create)
                                |> addMetadata typeof<Grace.Shared.Parameters.Validation.CreateValidationSetParameters>

                                route "/get" ValidationSet.Get
                                |> addMetadata typeof<Grace.Shared.Parameters.Validation.GetValidationSetParameters>

                                route "/list" (composeHandlers requireRepositoryRead ValidationSet.List)
                                |> addMetadata typeof<Grace.Shared.Parameters.Validation.ListValidationSetsParameters>

                                route "/update" ValidationSet.Update
                                |> addMetadata typeof<Grace.Shared.Parameters.Validation.UpdateValidationSetParameters>

                                route "/delete" ValidationSet.Delete
                                |> addMetadata typeof<Grace.Shared.Parameters.Validation.DeleteValidationSetParameters>
                            ]
                    ]
                subRoute
                    "/validation-result"
                    [
                        POST
                            [
                                route "/record" (composeHandlers requireRepositoryWriteOrAdmin ValidationResult.Record)
                                |> addMetadata typeof<Grace.Shared.Parameters.Validation.RecordValidationResultParameters>
                            ]
                    ]
                subRoute
                    "/artifact"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireRepositoryWriteOrAdmin Artifact.Create)
                                |> addMetadata typeof<Grace.Shared.Parameters.Artifact.CreateArtifactParameters>
                            ]

                        GET
                            [
                                routef "/%O/download-uri" (fun artifactId -> composeHandlers requireArtifactRepositoryRead (Artifact.GetDownloadUri artifactId))
                            ]
                    ]
                subRoute
                    "/libraries"
                    [
                        POST
                            [
                                route "/catalog/get" (composeHandlers requireRepositoryRead Library.GetCatalog)
                                |> addMetadata typeof<GetLibraryCatalogParameters>

                                route "/list" (composeHandlers requireLibraryRead Library.ListLibraries)
                                |> addMetadata typeof<ListLibrariesParameters>

                                route "/add" (composeHandlers requireRepositoryAdmin Library.AddLibrary)
                                |> addMetadata typeof<AddLibraryParameters>

                                route "/remove" (composeHandlers requireRepositoryAdmin Library.RemoveLibrary)
                                |> addMetadata typeof<RemoveLibraryParameters>

                                route "/bootstrap/start" (composeHandlers requireLibraryRead Library.StartBootstrap)
                                |> addMetadata typeof<StartLibraryBootstrapParameters>

                                route "/bootstrap/continue" (composeHandlers requireLibraryRead Library.ContinueBootstrap)
                                |> addMetadata typeof<ContinueLibraryBootstrapParameters>

                                route "/changes/get" (composeHandlers requireLibraryRead Library.GetChanges)
                                |> addMetadata typeof<GetLibraryChangesParameters>

                                route "/changes/submit" (composeHandlers requireLibraryWrite Library.SubmitChange)
                                |> addMetadata typeof<SubmitLibraryChangeParameters>

                                route "/content/prepare" (composeHandlers requireLibraryWrite Library.PrepareContent)
                                |> addMetadata typeof<PrepareLibraryContentParameters>

                                route "/content/read" (composeHandlers requireLibraryRead Library.PrepareContentRead)
                                |> addMetadata typeof<PrepareLibraryContentReadParameters>

                                route "/status/get" (composeHandlers requireLibraryRead Library.GetStatus)
                                |> addMetadata typeof<GetLibraryStatusParameters>
                            ]

                        GET
                            [
                                routef "/content/%s" Library.DownloadContent
                                |> addMetadata (AllowAnonymousAttribute())
                            ]
                    ]
                subRoute
                    "/repository"
                    [
                        POST
                            [
                                route "/create" (composeHandlers requireOrganizationWriteOrAdmin Repository.Create)
                                |> addMetadata typeof<Repository.CreateRepositoryParameters>

                                route "/delete" (composeHandlers requireRepositoryAdmin Repository.Delete)
                                |> addMetadata typeof<Repository.DeleteRepositoryParameters>

                                route "/exists" Repository.Exists
                                |> addMetadata typeof<Repository.RepositoryParameters>

                                route "/get" (composeHandlers requireRepositoryRead Repository.Get)
                                |> addMetadata typeof<Repository.RepositoryParameters>

                                route "/getBranches" Repository.GetBranches
                                |> addMetadata typeof<Repository.GetBranchesParameters>

                                route "/getBranchesByBranchId" Repository.GetBranchesByBranchId
                                |> addMetadata typeof<Repository.GetBranchesByBranchIdParameters>

                                route "/getReferencesByReferenceId" (composeHandlers requireRepositoryRead Repository.GetReferencesByReferenceId)
                                |> addMetadata typeof<Repository.GetReferencesByReferenceIdParameters>

                                route "/isEmpty" Repository.IsEmpty
                                |> addMetadata typeof<Repository.IsEmptyParameters>

                                route "/setAllowsLargeFiles" Repository.SetAllowsLargeFiles
                                |> addMetadata typeof<Repository.SetAllowsLargeFilesParameters>

                                route "/setAnonymousAccess" (composeHandlers requireRepositoryAdmin Repository.SetAnonymousAccess)
                                |> addMetadata typeof<Repository.SetAnonymousAccessParameters>

                                route "/setCheckpointDays" (composeHandlers requireRepositoryAdmin Repository.SetCheckpointDays)
                                |> addMetadata typeof<Repository.SetCheckpointDaysParameters>

                                route "/setDiffCacheDays" (composeHandlers requireRepositoryAdmin Repository.SetDiffCacheDays)
                                |> addMetadata typeof<Repository.SetDiffCacheDaysParameters>

                                route "/setDirectoryVersionCacheDays" (composeHandlers requireRepositoryAdmin Repository.SetDirectoryVersionCacheDays)
                                |> addMetadata typeof<Repository.SetDirectoryVersionCacheDaysParameters>

                                route "/setDefaultServerApiVersion" Repository.SetDefaultServerApiVersion
                                |> addMetadata typeof<Repository.SetDefaultServerApiVersionParameters>

                                route "/setConflictResolutionPolicy" Repository.SetConflictResolutionPolicy
                                |> addMetadata typeof<Repository.SetConflictResolutionPolicyParameters>

                                route "/setDescription" (composeHandlers requireRepositoryAdmin Repository.SetDescription)
                                |> addMetadata typeof<Repository.SetRepositoryDescriptionParameters>

                                route "/setLogicalDeleteDays" (composeHandlers requireRepositoryAdmin Repository.SetLogicalDeleteDays)
                                |> addMetadata typeof<Repository.SetLogicalDeleteDaysParameters>

                                route "/setName" Repository.SetName
                                |> addMetadata typeof<Repository.SetRepositoryNameParameters>

                                route "/setRecordSaves" Repository.SetRecordSaves
                                |> addMetadata typeof<Repository.RecordSavesParameters>

                                route "/setSaveDays" (composeHandlers requireRepositoryAdmin Repository.SetSaveDays)
                                |> addMetadata typeof<Repository.SetSaveDaysParameters>

                                route "/setStatus" (composeHandlers requireRepositoryAdmin Repository.SetStatus)
                                |> addMetadata typeof<Repository.SetRepositoryStatusParameters>

                                route "/setVisibility" (composeHandlers requireRepositoryAdmin Repository.SetVisibility)
                                |> addMetadata typeof<Repository.SetRepositoryVisibilityParameters>

                                route "/undelete" (composeHandlers requireRepositoryAdmin Repository.Undelete)
                                |> addMetadata typeof<Repository.UndeleteRepositoryParameters>
                            ]
                    ]
                subRoute
                    "/storage"
                    [
                        POST
                            [
                                route "/getUploadMetadataForFiles" (composeHandlers requirePathWrite Storage.GetUploadMetadataForFiles)
                                |> addMetadata typeof<Storage.GetUploadMetadataForFilesParameters>

                                route "/discoverContentBlocks" (composeHandlers requireRepositoryRead Storage.DiscoverContentBlocks)
                                |> addMetadata typeof<Storage.DiscoverContentBlocksParameters>

                                route "/startManifestUploadSession" (composeHandlers requirePathWriteForUploadSession Storage.StartManifestUploadSession)
                                |> addMetadata typeof<Storage.StartManifestUploadSessionParameters>

                                route "/issueDedupeDiscovery" (composeHandlers requirePathWriteForUploadSession Storage.IssueDedupeDiscovery)
                                |> addMetadata typeof<Storage.IssueDedupeDiscoveryParameters>

                                route "/claimReuseRanges" (composeHandlers requirePathWriteForUploadSession Storage.ClaimReuseRanges)
                                |> addMetadata typeof<Storage.ClaimReuseRangesParameters>

                                route "/registerContentBlockUpload" (composeHandlers requirePathWriteForUploadSession Storage.RegisterContentBlockUpload)
                                |> addMetadata typeof<Storage.RegisterContentBlockUploadParameters>

                                route "/confirmContentBlockUpload" (composeHandlers requirePathWriteForUploadSession Storage.ConfirmContentBlockUpload)
                                |> addMetadata typeof<Storage.ConfirmContentBlockUploadParameters>

                                route "/finalizeManifestUpload" (composeHandlers requirePathWriteForUploadSession Storage.FinalizeManifestUpload)
                                |> addMetadata typeof<Storage.FinalizeManifestUploadParameters>

                                route "/getDownloadUri" (composeHandlers requirePathRead Storage.GetDownloadUri)
                                |> addMetadata typeof<Storage.GetDownloadUriParameters>

                                route "/getContentBlockUploadUri" (composeHandlers requirePathWriteForContentBlockUploadUri Storage.GetContentBlockUploadUri)
                                |> addMetadata typeof<Storage.GetContentBlockUploadUriParameters>

                                route
                                    "/getContentBlockDownloadUri"
                                    (composeHandlers requirePathReadForContentBlockDownloadUri Storage.GetContentBlockDownloadUri)
                                |> addMetadata typeof<Storage.GetContentBlockDownloadUriParameters>

                                route "/getUploadUri" (composeHandlers requirePathWriteForUploadUri Storage.GetUploadUris)
                                |> addMetadata typeof<Storage.GetUploadUriParameters>
                            ]
                    ]
                subRoute
                    "/authorize"
                    [
                        POST
                            [
                                route "/grant-role" Access.GrantRole
                                |> addMetadata typeof<Access.GrantRoleParameters>

                                route "/revoke-role" Access.RevokeRole
                                |> addMetadata typeof<Access.RevokeRoleParameters>

                                route "/list-role-assignments" Access.ListRoleAssignments
                                |> addMetadata typeof<Access.ListRoleAssignmentsParameters>

                                route "/show" Access.ShowRoleAssignments
                                |> addMetadata typeof<Access.ShowRoleAssignmentsParameters>

                                route "/upsert-path-permission" Access.UpsertPathPermission
                                |> addMetadata typeof<Access.UpsertPathPermissionParameters>

                                route "/remove-path-permission" Access.RemovePathPermission
                                |> addMetadata typeof<Access.RemovePathPermissionParameters>

                                route "/list-path-permissions" Access.ListPathPermissions
                                |> addMetadata typeof<Access.ListPathPermissionsParameters>

                                route "/check-permission" Access.CheckPermission
                                |> addMetadata typeof<Access.CheckPermissionParameters>
                            ]
                        GET [ route "/list-roles" Access.ListRoles ]
                    ]
                subRoute
                    "/authenticate"
                    [
                        GET
                            [
                                route "/me" Auth.Me
                                route "/oidc/config" (Auth.OidcConfig configuration)
                                |> addMetadata (AllowAnonymousAttribute())
                                route "/login" Auth.Login |> addMetadata (AllowAnonymousAttribute())
                                routef "/login/%s" (fun providerId -> Auth.LoginProvider providerId)
                                |> addMetadata (AllowAnonymousAttribute())
                                route "/logout" Auth.Logout
                            ]
                        POST
                            [
                                route "/token/create" (Auth.TokenCreate configuration)
                                |> addMetadata typeof<Auth.CreatePersonalAccessTokenParameters>
                                route "/token/list" (Auth.TokenList configuration)
                                |> addMetadata typeof<Auth.ListPersonalAccessTokensParameters>
                                route "/token/revoke" (Auth.TokenRevoke configuration)
                                |> addMetadata typeof<Auth.RevokePersonalAccessTokenParameters>
                            ]
                    ]
                subRoute
                    "/reminder"
                    [
                        POST
                            [
                                route "/list" Reminder.List
                                |> addMetadata typeof<Reminder.ListRemindersParameters>

                                route "/get" Reminder.Get |> addMetadata typeof<Reminder.GetReminderParameters>

                                route "/delete" Reminder.Delete
                                |> addMetadata typeof<Reminder.DeleteReminderParameters>

                                route "/updateTime" Reminder.UpdateTime
                                |> addMetadata typeof<Reminder.UpdateReminderTimeParameters>

                                route "/reschedule" Reminder.Reschedule
                                |> addMetadata typeof<Reminder.RescheduleReminderParameters>

                                route "/create" (composeHandlers requireRepositoryWriteOrAdmin Reminder.Create)
                                |> addMetadata typeof<Reminder.CreateReminderParameters>
                            ]
                    ]
                subRoute "/usage" [ GET [ route "/storage" StorageUsage.GetStorage ] ]
                subRoute
                    "/admin"
                    [
                        POST
                            [
                                route "/directory-version-size/diagnose" (composeHandlers requireSystemAdmin DirectoryVersion.DiagnoseSize)
                                |> addMetadata typeof<Repository.GetRepositoryParameters>

                                route "/text-content-size/diagnose" (composeHandlers requireSystemAdmin WorkItem.DiagnoseTextContentSize)
                                |> addMetadata typeof<Repository.GetRepositoryParameters>

                                route "/artifact-size/diagnose" (composeHandlers requireSystemAdmin Artifact.DiagnoseSize)
                                |> addMetadata typeof<Repository.GetRepositoryParameters>

                                route "/library-content-size/diagnose" (composeHandlers requireSystemAdmin Library.DiagnoseContentSize)
                                |> addMetadata typeof<Repository.GetRepositoryParameters>

                                route "/manifest-contribution/diagnose" (composeHandlers requireSystemAdmin ManifestContributionDiagnosis.Diagnose)
                                |> addMetadata typeof<ManifestContributionDiagnosis.DiagnoseManifestContributionParameters>

                                // Without a registered body type, ValidateIds can't look up the Repository before this permission check.
                                // The handler makes the deleted-Repository check itself.
                                route "/manifest-contribution/compare" (composeHandlers requireSystemAdmin ManifestHolderComparison.Compare)

                                route "/manifest-contribution/repair" (composeHandlers requireSystemAdmin ManifestContributionRepair.Repair)
#if DEBUG
                                route "/deleteAllFromCosmosDB" (composeHandlers requireSystemAdmin Storage.DeleteAllFromCosmosDB)
                                route "/deleteAllRemindersFromCosmosDB" (composeHandlers requireSystemAdmin Storage.DeleteAllRemindersFromCosmosDB)
#endif
                            ]
                    ]
            ]

        let notFoundHandler = "Not Found" |> text |> RequestErrors.notFound

        let mutable currentWorkingSet = String.Empty
        let mutable maxWorkingSet = String.Empty
        let mutable lastMetricsUpdateTime = Instant.MinValue
        let mutable threadCount = String.Empty

        /// Implements enrich telemetry for the server request pipeline.
        let enrichTelemetry (activity: Activity) (request: HttpRequest) = //(eventName: string) (obj: Object) =
            let currentProcess = Process.GetCurrentProcess()
            let context = request.HttpContext

            if (lastMetricsUpdateTime + Duration.FromSeconds 10.0) < getCurrentInstant () then
                currentWorkingSet <- currentProcess.WorkingSet64.ToString("N0")
                maxWorkingSet <- currentProcess.PeakWorkingSet64.ToString("N0")
                lastMetricsUpdateTime <- getCurrentInstant ()
                threadCount <- currentProcess.Threads.Count.ToString("N0")

            let user = context.User

            if user.Identity.IsAuthenticated then
                activity
                    .AddTag("enduser.id", Security.TelemetryEnrichment.safeEndUserId user)
                    .AddTag("enduser.claims", Security.TelemetryEnrichment.safeClaimsTag user)
                |> ignore

            activity
                .AddTag("working_set", currentWorkingSet)
                .AddTag("max_working_set", maxWorkingSet)
                .AddTag("thread_count", threadCount)
                .AddTag("http.client_ip", context.Connection.RemoteIpAddress)
                .AddTag("enduser.is_authenticated", user.Identity.IsAuthenticated)
            |> ignore

        /// Registers Grace services, authentication, Orleans, storage, and hosted background workers.
        member _.ConfigureServices(services: IServiceCollection) =
            let mutable configurationObj: obj = null

            if
                not
                <| memoryCache.TryGetValue(Constants.MemoryCache.GraceConfiguration, &configurationObj)
            then
                invalidOp "Grace configuration not found in memory cache."

            let configuration = configurationObj :?> IConfigurationRoot

            match TextContentStorage.getMaximumCharacters () with
            | Ok _ -> ()
            | Error error -> invalidOp error

            match Grace.Actors.DirectoryVersion.parseReclaimBatchSize configuration[getConfigKey Constants.EnvironmentVariables.GraceReclaimBatchSize] with
            | Ok batchSize -> Grace.Actors.Context.setReclaimBatchSize batchSize
            | Error error -> invalidOp error

            let azureMonitorConnectionString = resolveAzureMonitorConnectionString Environment.GetEnvironmentVariable configuration

            ApplicationContext.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb

            // OpenTelemetry trace attribute specifications: https://github.com/open-telemetry/opentelemetry-specification/tree/main/specification/trace/semantic_conventions
            let globalOpenTelemetryAttributes = Dictionary<string, obj>()
            globalOpenTelemetryAttributes.Add("host.name", Environment.MachineName)
            globalOpenTelemetryAttributes.Add("process.pid", Environment.ProcessId)

            globalOpenTelemetryAttributes.Add("process.starttime", Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("u"))

            globalOpenTelemetryAttributes.Add("process.executable.name", Process.GetCurrentProcess().ProcessName)
            globalOpenTelemetryAttributes.Add("process.runtime.version", System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription)

            let openApiInfo = new OpenApiInfo()
            openApiInfo.Description <- "Grace is a version control system. Code and documentation can be found at https://gracevcs.com."
            openApiInfo.Title <- "Grace Server API"
            openApiInfo.Version <- "v0.2"
            openApiInfo.Contact <- new OpenApiContact()
            openApiInfo.Contact.Name <- "Scott Arbeit"
            openApiInfo.Contact.Email <- "scott.arbeit@outlook.com"
            openApiInfo.Contact.Url <- Uri("https://gracevcs.com")

            // Telemetry configuration
            let tracingOtlpEndpoint = Environment.GetEnvironmentVariable("OTLP_ENDPOINT_URL")
            let otel = services.AddOpenTelemetry()

            otel
                .ConfigureResource(fun resourceBuilder ->
                    resourceBuilder
                    |> describeTelemetryResource globalOpenTelemetryAttributes
                    |> ignore)

                .WithMetrics(fun metricsBuilder ->
                    metricsBuilder
                        .AddAspNetCoreInstrumentation()
                        .AddMeter("Microsoft.AspNetCore.Hosting")
                        .AddMeter("Microsoft.AspNetCore.Server.Kestrel")
                        .AddMeter(ManifestContributionTelemetry.InstrumentationName)
                        .AddPrometheusExporter(fun prometheusOptions -> prometheusOptions.ScrapeEndpointPath <- "/metrics")
                    |> ignore

                    if not <| String.IsNullOrWhiteSpace(azureMonitorConnectionString) then
                        logToConsole "OpenTelemetry: Configuring Azure Monitor metrics exporter"

                        metricsBuilder.AddAzureMonitorMetricExporter(fun options -> options.ConnectionString <- azureMonitorConnectionString)
                        |> ignore)
                .WithTracing(fun traceBuilder ->
                    traceBuilder.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddSource(ManifestContributionTelemetry.InstrumentationName)
                    |> ignore

                    if not <| String.IsNullOrWhiteSpace(tracingOtlpEndpoint) then
                        logToConsole $"OpenTelemetry: Configuring OTLP exporter to {tracingOtlpEndpoint}"

                        traceBuilder.AddOtlpExporter(fun options -> options.Endpoint <- Uri(tracingOtlpEndpoint))
                        |> ignore

                    if not <| String.IsNullOrWhiteSpace(azureMonitorConnectionString) then
                        logToConsole "OpenTelemetry: Configuring Azure Monitor trace exporter"

                        traceBuilder.AddAzureMonitorTraceExporter(fun options -> options.ConnectionString <- azureMonitorConnectionString)
                        |> ignore)
            |> ignore

            let isTesting =
                match Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting) with
                | null -> false
                | value ->
                    value.Equals("1", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("yes", StringComparison.OrdinalIgnoreCase)

            let oidcConfig = ExternalAuthConfig.tryGetOidcConfig configuration
            let hasOidc = oidcConfig |> Option.isSome

            let authBuilder =
                services.AddAuthentication(fun options ->
                    options.DefaultScheme <- "GraceAuth"
                    options.DefaultChallengeScheme <- "GraceAuth")

            let schemeBuilder =
                authBuilder
                    .AddPolicyScheme(
                        "GraceAuth",
                        "GraceAuth",
                        fun options ->
                            options.ForwardDefaultSelector <-
                                fun context ->
                                    let authorization = context.Request.Headers.Authorization.ToString()

                                    let testUserId = context.Request.Headers[TestAuth.UserIdHeader].ToString()

                                    AuthSchemeSelection.selectScheme isTesting hasOidc authorization testUserId
                    )
                    .AddScheme<AuthenticationSchemeOptions, PersonalAccessTokenAuth.PersonalAccessTokenAuthHandler>(
                        PersonalAccessTokenAuth.SchemeName,
                        fun _ -> ()
                    )

            if isTesting then
                schemeBuilder.AddScheme<AuthenticationSchemeOptions, GraceTestAuthHandler>(TestAuth.SchemeName, (fun _ -> ()))
                |> ignore
            else
                schemeBuilder |> ignore

            match oidcConfig with
            | Some config ->
                authBuilder.AddJwtBearer(
                    JwtBearerDefaults.AuthenticationScheme,
                    fun options ->
                        options.Authority <- config.Authority
                        options.Audience <- config.Audience

                        options.TokenValidationParameters <-
                            TokenValidationParameters(
                                ValidateIssuer = true,
                                ValidateAudience = true,
                                NameClaimType = "name",
                                RoleClaimType = "roles",
                                ValidAudience = config.Audience
                            )
                )
                |> ignore
            | None -> ()

            services.AddAuthorization(fun options -> options.FallbackPolicy <- AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            |> ignore

            services.AddTransient<IClaimsTransformation, GraceClaimsTransformation>()
            |> ignore

            services.AddSingleton<IGracePermissionEvaluator, GracePermissionEvaluator>()
            |> ignore

            services.AddSingleton<IBranchScopeRoleReader, BranchScopeRoleReader>() |> ignore

            services.AddSingleton<Func<RepositoryId, LibraryWriteAuthorization, CancellationToken, Task<PermissionCheckResult>>>(
                Func<IServiceProvider, Func<RepositoryId, LibraryWriteAuthorization, CancellationToken, Task<PermissionCheckResult>>>(fun serviceProvider ->
                    let evaluator = serviceProvider.GetRequiredService<IGracePermissionEvaluator>()

                    let libraryAuthorizationLog = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("LibraryWriteAuthorization.Server")

                    // The Library actor refuses any write that is not Allowed. A check that cannot run is refused with the
                    // unavailable message, which the Library routes answer as a retryable 503.
                    Func<RepositoryId, LibraryWriteAuthorization, CancellationToken, Task<PermissionCheckResult>>(fun repositoryId authorization _ ->
                        task {
                            match!
                                evaluator.CheckAsync(
                                    authorization.Principals |> Array.toList,
                                    authorization.EffectiveClaims |> Set.ofArray,
                                    Operation.LibraryWrite,
                                    Resource.Repository(authorization.OwnerId, authorization.OrganizationId, repositoryId)
                                )
                            with
                            | Decided decision -> return decision
                            | CouldNotEvaluate ex ->
                                libraryAuthorizationLog.LogWarning(
                                    ex,
                                    "{CurrentInstant}: Node: {HostName}; RepositoryId: {RepositoryId}; Library write authorization could not be evaluated.",
                                    getCurrentInstantExtended (),
                                    getMachineName,
                                    repositoryId
                                )

                                return Denied PermissionEvaluation.UnavailableMessage
                        }))
            )
            |> ignore

            // Only JSON is compressed. Server-sent events must arrive as they are written, and Library content is served
            // as stored. JsonReplyCompression also leaves out the routes that return secrets. The sizes of many
            // compressed replies can reveal what they contain to a site that makes a signed-in browser send the requests
            // (the BREACH attack). Grace's callers sign in with a header, which another site can't make a browser send.
            // Before adding cookies, reconsider compressing every reply that holds private data.
            services
                .AddSingleton<IResponseCompressionProvider, JsonReplyCompression>()
                .AddResponseCompression(fun options ->
                    options.EnableForHttps <- true
                    options.MimeTypes <- [ "application/json" ]
                    // Grace's own client accepts Zstandard. Gzip is for clients that don't.
                    options.Providers.Add<ZstandardCompressionProvider>()
                    options.Providers.Add<GzipCompressionProvider>())
                .Configure<ZstandardCompressionProviderOptions>(fun (options: ZstandardCompressionProviderOptions) ->
                    options.CompressionOptions <- ZstandardCompressionOptions(Quality = 1))
            |> ignore

            services.AddW3CLogging(fun options ->
                options.FileName <- "Grace.Server.log-"

                let tempPath =
                    match Environment.GetEnvironmentVariable("TEMP") with
                    | value when not (String.IsNullOrWhiteSpace value) -> value
                    | _ -> Path.GetTempPath()

                options.LogDirectory <- Path.Combine(tempPath, "Grace.Server.Logs"))
            |> ignore

            services
                .AddHostedService<CosmosWarmup>()
                .AddGiraffe()
                // Next line adds the Json serializer that Giraffe uses internally.
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                .AddSingleton<IPartitionKeyProvider, GracePartitionKeyProvider>()
                .AddSingleton<IApprovalPolicySnapshotResolver, PromotionSet.ApprovalPolicySnapshotResolver>()
                .AddRouting()
                .AddLogging()
                .AddHostedService<ReminderService>()
                .AddHostedService<Notification.Subscriber.GraceEventSubscriptionService>()
                .AddSingleton<WebhookDispatch.IOutboundWebhookTransport, WebhookDispatch.HttpOutboundWebhookTransport>()
                .AddHostedService<WebhookRetryHostedService>()
                .AddHttpLogging()
                .AddOrleans(fun siloBuilder ->
                    siloBuilder.Services.AddSerializer(fun serializerBuilder -> serializerBuilder.AddNodaTimeSerializers() |> ignore)
                    |> ignore)
            |> ignore

            services.AddSingleton<CosmosClient>(fun _ ->
                let cosmosConnectionString = configuration.GetValue<string>(getConfigKey Constants.EnvironmentVariables.AzureCosmosDBConnectionString)
                let debugEnvironment = configuration.GetValue<string>(getConfigKey Constants.EnvironmentVariables.DebugEnvironment)
                let isLocal = String.Equals(debugEnvironment, "Local", StringComparison.OrdinalIgnoreCase)
                let options = CosmosClientOptions()
                options.ApplicationName <- "Grace.Server"
                options.LimitToEndpoint <- false
                options.UseSystemTextJsonSerializerWithOptions <- Grace.Actors.BranchStorage.options

                if isLocal && not <| AzureEnvironment.useManagedIdentityForCosmos then
                    options.LimitToEndpoint <- true
                    options.ConnectionMode <- ConnectionMode.Gateway
                    options.EnableContentResponseOnWrite <- true
                    options.ServerCertificateCustomValidationCallback <- Func<X509Certificate2, X509Chain, SslPolicyErrors, bool>(fun _ _ _ -> true)

                    options.HttpClientFactory <-
                        fun () ->
                            let httpHandler = new HttpClientHandler()
                            httpHandler.ServerCertificateCustomValidationCallback <- HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                            new HttpClient(httpHandler, disposeHandler = true)

                if AzureEnvironment.useManagedIdentityForCosmos then
                    let endpoint =
                        AzureEnvironment.tryGetCosmosEndpointUri ()
                        |> Option.defaultWith (fun () -> invalidOp "Azure Cosmos DB endpoint must be configured when using a managed identity.")

                    new CosmosClient(endpoint.AbsoluteUri, defaultAzureCredential.Value, options)
                else
                    if String.IsNullOrWhiteSpace cosmosConnectionString then
                        invalidOp "Azure Cosmos DB connection string is required when managed identity is disabled."

                    new CosmosClient(cosmosConnectionString, options))
            |> ignore

            let libraryTokenSecret = configuration.GetValue<string>(getConfigKey Constants.EnvironmentVariables.LibrariesTokenSecret)

            if String.IsNullOrWhiteSpace libraryTokenSecret then
                invalidOp "A library token secret is required."

            let libraryTokenKey =
                try
                    Convert.FromBase64String libraryTokenSecret
                with :? FormatException ->
                    invalidOp "The library token secret must be valid base64."

            if libraryTokenKey.Length < 32 then
                invalidOp "The library token secret must decode to at least 32 bytes."

            services.AddSingleton<byte array>(libraryTokenKey) |> ignore

            let isDevelopment = String.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase)

            let recordChanges = selectRecordChanges configuration isDevelopment isTesting

            services.AddSingleton<RepositoryStorageMeter.RecordChanges>(
                Func<IServiceProvider, RepositoryStorageMeter.RecordChanges>(fun serviceProvider ->
                    recordChanges (serviceProvider.GetRequiredService<ILoggerFactory>()))
            )
            |> ignore

            services.AddSingleton<IRepositoryCounterRecentResult>(fun serviceProvider ->
                let redisHost = configuration.GetValue<string>(getConfigKey Constants.EnvironmentVariables.RedisHost)

                let redisPort = configuration.GetValue<int>(getConfigKey Constants.EnvironmentVariables.RedisPort)
                let redisTls = configuration.GetValue<bool>(getConfigKey Constants.EnvironmentVariables.RedisTls)
                let redisAuthenticationMode = configuration[getConfigKey Constants.EnvironmentVariables.RedisAuthenticationMode]

                if String.IsNullOrWhiteSpace redisHost then
                    RepositoryCounterRecentResult.UnavailableRepositoryCounterRecentResult() :> IRepositoryCounterRecentResult
                else
                    let effectivePort = if redisPort > 0 then redisPort else 6379

                    let loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>()
                    let redisLog = loggerFactory.CreateLogger("RepositoryCounterRecentResult.Server")

                    match RepositoryCounterRecentResult.selectAuthenticationMode redisAuthenticationMode redisTls with
                    | RepositoryCounterRecentResult.RedisAuthenticationMode.MicrosoftEntra ->
                        new RepositoryCounterRecentResult.RedisRepositoryCounterRecentResult(
                            redisHost,
                            effectivePort,
                            defaultAzureCredential.Value,
                            loggerFactory,
                            redisLog
                        )
                        :> IRepositoryCounterRecentResult
                    | RepositoryCounterRecentResult.RedisAuthenticationMode.AclTls ->
                        let redisUsername = configuration[getConfigKey Constants.EnvironmentVariables.RedisUsername]
                        let redisPassword = configuration[getConfigKey Constants.EnvironmentVariables.RedisPassword]
                        let encodedCaCertificate = configuration[getConfigKey Constants.EnvironmentVariables.RedisCaCertificate]

                        if
                            String.IsNullOrWhiteSpace redisUsername
                            || String.IsNullOrWhiteSpace redisPassword
                            || String.IsNullOrWhiteSpace encodedCaCertificate
                        then
                            invalidOp "Redis TLS requires an ACL username, password, and custom CA certificate."

                        let caCertificatePem = encodedCaCertificate |> Convert.FromBase64String |> Encoding.UTF8.GetString

                        new RepositoryCounterRecentResult.RedisRepositoryCounterRecentResult(
                            redisHost,
                            effectivePort,
                            redisUsername,
                            redisPassword,
                            caCertificatePem,
                            redisLog
                        )
                        :> IRepositoryCounterRecentResult
                    | RepositoryCounterRecentResult.RedisAuthenticationMode.Unauthenticated ->
                        new RepositoryCounterRecentResult.RedisRepositoryCounterRecentResult(redisHost, effectivePort, redisLog)
                        :> IRepositoryCounterRecentResult)
            |> ignore

            services.AddHostedService<RepositoryCounterRecentResult.RedisRepositoryCounterRecentResultWarmup>()
            |> ignore

            services.AddSingleton<IExactRelationshipStore>(fun _ ->
                ManifestContributionAccounting.CosmosExactRelationshipStore(ApplicationContext.cosmosContainer) :> IExactRelationshipStore)
            |> ignore

            let apiVersioningBuilder =
                services.AddApiVersioning(fun options ->
                    options.ReportApiVersions <- true
                    options.DefaultApiVersion <- ApiVersion(ApiContractVersion.CurrentReleasedDate)
                    options.AssumeDefaultVersionWhenUnspecified <- true
                    // Use whatever reader you want
                    options.ApiVersionReader <-
                        ApiVersionReader.Combine(
                            new UrlSegmentApiVersionReader(),
                            new HeaderApiVersionReader(Constants.ServerApiVersionHeaderKey),
                            new MediaTypeApiVersionReader(Constants.ServerApiVersionHeaderKey)
                        ))

            apiVersioningBuilder.AddApiExplorer(fun options ->
                // add the versioned api explorer, which also adds IApiVersionDescriptionProvider service
                // note: the specified format code will format the version as "'v'major[.minor][-status]"
                options.GroupNameFormat <- "'v'VVV"
                options.DefaultApiVersion <- ApiVersion(ApiContractVersion.CurrentReleasedDate)
                options.AssumeDefaultVersionWhenUnspecified <- true
                options.ApiVersionParameterSource <- HeaderApiVersionReader(Constants.ServerApiVersionHeaderKey)

                // note: this option is only necessary when versioning by url segment. the SubstitutionFormat
                // can also be used to control the format of the API version in route templates
                options.SubstituteApiVersionInUrl <- true)
            |> ignore

            services
                .AddSignalR(fun options -> options.EnableDetailedErrors <- true)
                //.AddStackExchangeRedis(
                //    "localhost:6379",
                //    fun options ->
                //        options.Configuration.ChannelPrefix <- StackExchange.Redis.RedisChannel.Literal("grace-server")
                //        options.Configuration.AbortOnConnectFail <- false
                //)
                .AddJsonProtocol(fun options -> options.PayloadSerializerOptions <- Constants.JsonSerializerOptions)
            |> ignore

            services.AddSingleton<ReviewModels.IReviewModelProvider>(fun _ -> ReviewModels.createProvider configuration)
            |> ignore

            services.AddSingleton<Grace.Types.PromotionSetConflictModel.IConflictResolutionModelProvider>(fun _ ->
                Grace.Types.PromotionSetConflictModel.createProvider configuration)
            |> ignore

            logToConsole $"Exiting ConfigureServices."

        // List all services to the log.
        //services |> Seq.iter (fun service -> logToConsole $"Service: {service.ServiceType}.")

        /// Builds the ASP.NET Core middleware and endpoint pipeline for Grace Server.
        member _.Configure(app: IApplicationBuilder, env: IWebHostEnvironment) =
            if env.IsDevelopment() then
                app.UseDeveloperExceptionPage() |> ignore

            app
                //.UseMiddleware<FakeMiddleware>()
                .UseMiddleware<HttpSecurityHeadersMiddleware>()
                .UseW3CLogging()
                .UseMiddleware<CorrelationIdMiddleware>()
                .UseMiddleware<LogRequestHeadersMiddleware>()
                .UseResponseCompression()
                .UseStaticFiles()
                .UseMiddleware<ApiVersionAliasMiddleware>()
                .UseMiddleware<SdkLifecycleMiddleware>()
                .UseRouting()
                .UseAuthentication()
                .UseMiddleware<LogAuthorizationFailureMiddleware>()
                .UseAuthorization()
                .Use(
                    Func<HttpContext, RequestDelegate, Task>(fun (context: HttpContext) (next: RequestDelegate) ->
                        task {
                            let gateDecision =
                                MetricsAuthorization.decideBeforePermissionCheck context.Request.Path (PrincipalMapper.tryGetUserId context.User)

                            match gateDecision with
                            | PassThrough -> return! next.Invoke(context)
                            | RequirePermissionCheck ->
                                let includeReason = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting) = "1"
                                let principals = PrincipalMapper.getPrincipals context.User
                                let claims = PrincipalMapper.getEffectiveClaims context.User
                                let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
                                let! permissionEvaluation = evaluator.CheckAsync(principals, claims, Operation.SystemAdmin, Resource.System)

                                match permissionEvaluation with
                                | CouldNotEvaluate ex ->
                                    AuthorizationMiddleware.logPermissionUnavailable context Operation.SystemAdmin "System" ex
                                    context.Response.StatusCode <- StatusCodes.Status503ServiceUnavailable
                                    do! context.Response.WriteAsync(PermissionEvaluation.UnavailableMessage)
                                | Decided permissionDecision ->
                                    let finalDecision = MetricsAuthorization.decideAfterPermissionCheck includeReason permissionDecision

                                    match finalDecision with
                                    | PassThrough -> return! next.Invoke(context)
                                    | RejectRequest(statusCode, message) ->
                                        context.Response.StatusCode <- statusCode
                                        do! context.Response.WriteAsync(message)
                                    | RequirePermissionCheck -> invalidOp "Metrics authorization produced an unexpected repeated permission check."
                            | RejectRequest(statusCode, message) ->
                                context.Response.StatusCode <- statusCode
                                do! context.Response.WriteAsync(message)
                        }
                        :> Task)
                )
                .UseStatusCodePages()
                //.UseMiddleware<TimingMiddleware>()
                .UseMiddleware<ValidateIdsMiddleware>()
                // A handler that lets a failure escape still answers the retryable 503 when a visibility check could not run.
                .Use(AuthorizationMiddleware.answerUnavailableVisibilityChecks)
                .UseEndpoints(fun endpointBuilder ->
                    // Add Giraffe (Web API) endpoints
                    endpointBuilder.MapGiraffeEndpoints(endpoints)

                    // Add Prometheus scraping endpoint
                    endpointBuilder.MapPrometheusScrapingEndpoint() |> ignore

                    // Add SignalR hub endpoints
                    endpointBuilder.MapHub<Notification.NotificationHub>("/notifications") |> ignore)

                // If we get here, we didn't find a route.
                .UseGiraffe(notFoundHandler)

            // Set the global ApplicationContext.
            ApplicationContext.serviceProvider <- app.ApplicationServices
            ApplicationContext.Set().Wait()

            logToConsole $"Grace Server started successfully."
