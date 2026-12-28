namespace Grace.Actors

open Azure
open Azure.Core
open Azure.Identity
open Azure.Messaging.ServiceBus
open Azure.Storage
open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Azure.Storage.Blobs.Specialized
open Azure.Storage.Sas
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Actors.Timing
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.AzureEnvironment
open Grace.Shared.Constants
open Grace.Types.Branch
open Grace.Types.DirectoryVersion
open Grace.Types.Events
open Grace.Types.Library
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.Organization
open Grace.Types.Owner
open Grace.Types.Common
open Grace.Types.Validation
open Grace.Types.UploadSession
open Grace.Types.Visibility
open Grace.Types.Usage
open Grace.Shared.Utilities
open Microsoft.Azure.Cosmos
open Microsoft.Azure.Cosmos.Linq
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Logging
open NodaTime
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Linq
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Net.Security
open System.Text
open System.Text.Json
open System.Threading.Tasks
open System.Threading
open System
open Microsoft.Extensions.DependencyInjection
open System.Runtime.Serialization
open System.Reflection
open Microsoft.Azure.Amqp
open Azure.Core.Amqp

/// Checks a save or Reference create runs on the DirectoryVersions it read, on the server. A DirectoryVersion is missing
/// when its actor holds no state, or condemned when DeletedAt is set; either way a new save must not reference it.
module MissingDirectoryVersionChecks =
    /// Reports whether a DirectoryVersion state read cannot be referenced by a new save or Reference.
    let isMissingOrCondemned (directoryVersionDto: DirectoryVersionDto) =
        directoryVersionDto.DirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty
        || directoryVersionDto.DeletedAt.IsSome

    /// Returns the DirectoryVersionIds that the root or a DirectoryVersion in a recursive traversal declares as a
    /// child, but that the traversal does not hold, or holds condemned. An empty array means the traversal is
    /// complete. It checks only the traversal it is given: a stale but complete cached traversal, or a deletion after
    /// the read, is not caught here.
    let inTraversal (root: DirectoryVersion) (traversal: DirectoryVersionDto seq) : DirectoryVersionId array =
        let held = System.Collections.Generic.Dictionary<DirectoryVersionId, DirectoryVersionDto>()

        for directoryVersionDto in traversal do
            let directoryVersionId = directoryVersionDto.DirectoryVersion.DirectoryVersionId

            if directoryVersionId <> DirectoryVersionId.Empty then
                held[directoryVersionId] <- directoryVersionDto

        // A missing or condemned entry declares nothing trustworthy, so only present entries add declared children.
        let declaring =
            Seq.append
                [ root ]
                (held.Values
                 |> Seq.filter (fun directoryVersionDto -> not (isMissingOrCondemned directoryVersionDto))
                 |> Seq.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion))

        declaring
        |> Seq.collect (fun directoryVersion -> directoryVersion.Directories)
        |> Seq.filter (fun childId ->
            childId <> DirectoryVersionId.Empty
            && match held.TryGetValue childId with
               | true, childDto -> isMissingOrCondemned childDto
               | _ -> true)
        |> Seq.distinct
        |> Seq.toArray

/// Groups Orleans actor helpers for services keys, proxies, state, or workflow transitions.
module Services =
    /// Wraps server grace index records exchanged by actor queries or projections.
    type ServerGraceIndex = Dictionary<RelativePath, DirectoryVersion>
    /// Wraps owner id record records exchanged by actor queries or projections.
    type OwnerIdRecord = { OwnerId: string }
    /// Wraps organization id record records exchanged by actor queries or projections.
    type OrganizationIdRecord = { organizationId: string }
    /// Wraps repository id record records exchanged by actor queries or projections.
    type RepositoryIdRecord = { repositoryId: string }
    /// Wraps branch id record records exchanged by actor queries or projections.
    type BranchIdRecord = { branchId: string }

    /// Wraps organization dto value records exchanged by actor queries or projections.
    type OrganizationDtoValue() =
        /// Stores the service query value returned from Orleans storage.
        member val public value = OrganizationDto.Default with get, set

    /// Wraps repository dto value records exchanged by actor queries or projections.
    type RepositoryDtoValue() =
        /// Stores the service query value returned from Orleans storage.
        member val public value = RepositoryDto.Default with get, set

    /// Wraps branch dto value records exchanged by actor queries or projections.
    type BranchDtoValue() =
        /// Stores the service query value returned from Orleans storage.
        member val public value = BranchDto.Default with get, set

    /// Wraps branch id value records exchanged by actor queries or projections.
    type BranchIdValue() =
        /// Stores the branch id returned from service lookup storage.
        member val public branchId = BranchId.Empty with get, set

    /// Wraps actor id value records exchanged by actor queries or projections.
    type ActorIdValue() =
        /// Stores the Orleans grain identifier used by custom storage adapters.
        member val public id = String.Empty with get, set

    /// Wraps owner event value records exchanged by actor queries or projections.
    type OwnerEventValue() =
        /// Stores the actor state payload returned from Orleans storage.
        member val public State: OwnerEvent array = Array.Empty<OwnerEvent>() with get, set

    /// Wraps organization event value records exchanged by actor queries or projections.
    type OrganizationEventValue() =
        /// Stores the actor state payload returned from Orleans storage.
        member val public State: OrganizationEvent array = Array.Empty<OrganizationEvent>() with get, set

    /// Wraps repository event value records exchanged by actor queries or projections.
    type RepositoryEventValue() =
        /// Stores the actor state payload returned from Orleans storage.
        member val public State: RepositoryEvent array = Array.Empty<RepositoryEvent>() with get, set

    /// Wraps branch event value records exchanged by actor queries or projections.
    type BranchEventValue() =
        /// Stores the actor state payload returned from Orleans storage.
        member val public State: BranchEvent array = Array.Empty<BranchEvent>() with get, set

    /// Wraps reference event value records exchanged by actor queries or projections.
    type ReferenceEventValue() =
        /// Stores the actor state payload returned from Orleans storage.
        member val public State: ReferenceEvent array = Array.Empty<ReferenceEvent>() with get, set

    /// Wraps directory version event value records exchanged by actor queries or projections.
    type DirectoryVersionEventValue() =
        /// Stores the actor state payload returned from Orleans storage.
        member val public State: DirectoryVersionEvent array = Array.Empty<DirectoryVersionEvent>() with get, set

    /// Wraps directory version value records exchanged by actor queries or projections.
    type DirectoryVersionValue() =
        /// Stores the service query value returned from Orleans storage.
        member val public value = DirectoryVersion.Default with get, set

    /// Wraps reminder value records exchanged by actor queries or projections.
    type ReminderValue() =
        /// Stores the reminder payload returned from reminder lookup storage.
        member val public Reminder: ReminderDto = ReminderDto.Default with get, set

    /// Dictionary for caching blob container clients
    let containerClients = new ConcurrentDictionary<string, BlobContainerClient>()

    /// Shared key credential for Azure Storage when available.
    let private sharedKeyCredential =
        lazy
            AzureEnvironment.storageAccountKey
            |> Option.map (fun accountKey -> StorageSharedKeyCredential(AzureEnvironment.storageEndpoints.AccountName, accountKey))

    /// Coordinates normalize local azurite blob uri logic for the Services workflow.
    let private normalizeLocalAzuriteBlobUri (accountName: string) (blobUri: Uri) =
        let accountPathPrefix = $"/{accountName}/"

        if
            blobUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && blobUri.AbsolutePath.StartsWith(accountPathPrefix, StringComparison.OrdinalIgnoreCase)
        then
            let builder = UriBuilder(blobUri)
            builder.Host <- IPAddress.Loopback.ToString()
            builder.Uri
        else
            blobUri

    /// Coordinates shard blob host for configured host logic for the Services workflow.
    let internal shardBlobHostForConfiguredHost (accountName: string) (configuredHost: string) =
        let firstDot = configuredHost.IndexOf('.')

        if firstDot > 0
           && configuredHost
               .Substring(firstDot)
                  .IndexOf(".blob.", StringComparison.OrdinalIgnoreCase)
              >= 0 then
            $"{accountName}{configuredHost.Substring(firstDot)}"
        else
            $"{accountName}.blob.core.windows.net"

    /// Coordinates shard blob endpoint uri logic for the Services workflow.
    let private shardBlobEndpointUri (accountName: string) (containerAndObjectPath: string) =
        let configuredEndpoint = AzureEnvironment.storageEndpoints.BlobEndpoint

        if accountName.Equals(AzureEnvironment.storageEndpoints.AccountName, StringComparison.OrdinalIgnoreCase) then
            Uri($"{configuredEndpoint.AbsoluteUri.TrimEnd('/')}/{containerAndObjectPath.TrimStart('/')}")
            |> normalizeLocalAzuriteBlobUri accountName
        else
            UriBuilder(
                configuredEndpoint.Scheme,
                shardBlobHostForConfiguredHost accountName configuredEndpoint.Host,
                -1,
                containerAndObjectPath.TrimStart('/')
            )
                .Uri

    /// Coordinates storage shared key credential for shard logic for the Services workflow.
    let private storageSharedKeyCredentialForShard (shard: StoragePoolRouting.StorageShard) =
        if StoragePoolRouting.sharedKeyCanSignShard shard then
            sharedKeyCredential.Value
        else
            None

    /// Coordinates cas user delegation sas signing account name logic for the Services workflow.
    let internal casUserDelegationSasSigningAccountName (route: StoragePoolRouting.StoragePoolRoute) = route.Shard.StorageAccountName

    /// Builds blob container client from endpoint data needed by Services workflows.
    let private createBlobContainerClientFromEndpoint containerName =
        if AzureEnvironment.useManagedIdentityForStorage then
            Context.blobServiceClient.GetBlobContainerClient(containerName)
        else
            match sharedKeyCredential.Value with
            | Some credential ->
                let containerUri =
                    Uri($"{AzureEnvironment.storageEndpoints.BlobEndpoint.AbsoluteUri.TrimEnd('/')}/{containerName}")
                    |> normalizeLocalAzuriteBlobUri AzureEnvironment.storageEndpoints.AccountName

                BlobContainerClient(containerUri, credential)
            | None -> Context.blobServiceClient.GetBlobContainerClient(containerName)

    /// Builds blob container client for shard data needed by Services workflows.
    let private createBlobContainerClientForShard (shard: StoragePoolRouting.StorageShard) =
        let containerUri = shardBlobEndpointUri shard.StorageAccountName $"{shard.StorageContainerName}"

        if AzureEnvironment.useManagedIdentityForStorage then
            BlobContainerClient(containerUri, DefaultAzureCredential())
        else
            match storageSharedKeyCredentialForShard shard with
            | Some credential -> BlobContainerClient(containerUri, credential)
            | None -> BlobContainerClient(containerUri)

    /// Logger instance for the Services.Actor module.
    let private log = loggerFactory.CreateLogger("Services.Actor")

    /// Wraps version hash prefix resolution t records exchanged by actor queries or projections.
    type VersionHashPrefixResolution<'T> =
        | NoMatches
        | UniqueMatch of 'T
        | AmbiguousMatches of 'T array

    let internal maxVersionHashPrefixResolutionMatches = 2

    /// Resolves version hash prefix matches data required by the Services workflow.
    let internal resolveVersionHashPrefixMatches<'T> (matches: seq<'T>) : VersionHashPrefixResolution<'T> =
        let boundedMatches =
            matches
            |> Seq.truncate maxVersionHashPrefixResolutionMatches
            |> Seq.toArray

        match boundedMatches.Length with
        | 0 -> NoMatches
        | 1 -> UniqueMatch boundedMatches[0]
        | _ -> AmbiguousMatches boundedMatches

    /// Attempts to load unique version hash prefix match data and returns None when it is unavailable.
    let internal tryGetUniqueVersionHashPrefixMatch<'T> (resolution: VersionHashPrefixResolution<'T>) =
        match resolution with
        | UniqueMatch value -> Some value
        | NoMatches
        | AmbiguousMatches _ -> None

    /// Coordinates hash matches prefix logic for the Services workflow.
    let private hashMatchesPrefix (hashPrefix: string) (candidateHash: string) =
        not (String.IsNullOrWhiteSpace candidateHash)
        && candidateHash.StartsWith(hashPrefix, StringComparison.OrdinalIgnoreCase)

    /// Resolves scoped version hash prefix data required by the Services workflow.
    let internal resolveScopedVersionHashPrefix<'T> (hashPrefix: string) (getHash: 'T -> string) (matches: seq<'T>) : VersionHashPrefixResolution<'T> =
        let normalizedPrefix = hashPrefix.Trim()

        matches
        |> Seq.filter (fun candidate ->
            let candidateHash = getHash candidate

            hashMatchesPrefix normalizedPrefix candidateHash)
        |> resolveVersionHashPrefixMatches

    let internal resolveScopedVersionHashPrefixes<'T>
        (sha256HashPrefix: string)
        (getSha256Hash: 'T -> string)
        (blake3HashPrefix: string)
        (getBlake3Hash: 'T -> string)
        (matches: seq<'T>)
        : VersionHashPrefixResolution<'T>
        =
        let normalizedSha256HashPrefix = sha256HashPrefix.Trim()
        let normalizedBlake3HashPrefix = blake3HashPrefix.Trim()

        matches
        |> Seq.filter (fun candidate ->
            hashMatchesPrefix normalizedSha256HashPrefix (getSha256Hash candidate)
            && hashMatchesPrefix normalizedBlake3HashPrefix (getBlake3Hash candidate))
        |> resolveVersionHashPrefixMatches

    /// Coordinates is root directory version logic for the Services workflow.
    let private isRootDirectoryVersion (directoryVersion: DirectoryVersion) =
        directoryVersion.RelativePath = Constants.RootDirectoryPath
        || directoryVersion.RelativePath = RelativePath "/"

    let private defaultAzureCredential = lazy (DefaultAzureCredential())

    let private serviceBusClient =
        lazy
            let settings = pubSubSettings.AzureServiceBus.Value

            if settings.UseManagedIdentity then
                let fullyQualifiedNamespace =
                    if not (String.IsNullOrWhiteSpace settings.FullyQualifiedNamespace) then
                        settings.FullyQualifiedNamespace
                    else
                        AzureEnvironment.tryGetServiceBusFullyQualifiedNamespace ()
                        |> Option.defaultWith (fun () -> invalidOp "Azure Service Bus namespace is required for managed identity.")

                logToConsole $"Creating ServiceBusClient with Managed Identity for namespace: {fullyQualifiedNamespace}."
                ServiceBusClient(fullyQualifiedNamespace, defaultAzureCredential.Value)
            else
                logToConsole "Creating ServiceBusClient with connection string."
                ServiceBusClient(settings.ConnectionString)

    let private serviceBusSender = lazy (serviceBusClient.Value.CreateSender(pubSubSettings.AzureServiceBus.Value.TopicName))

    let private exactServiceBusSenders = ConcurrentDictionary<string, ServiceBusSender>(StringComparer.Ordinal)

    /// Sends one Library wake with a stable message identity, so the broker can drop the duplicate a repair may send.
    /// Wakes are advisory; clients poll anyway. Does nothing when Azure Service Bus isn't the configured transport.
    let sendLibraryWake (messageId: string) (graceEvent: GraceEvent) (metadata: EventMetadata) (cancellationToken: CancellationToken) =
        task {
            match pubSubSettings.System, pubSubSettings.AzureServiceBus with
            | GracePubSubSystem.AzureServiceBus, Some settings ->
                let message = ServiceBusMessage(BinaryData(JsonSerializer.SerializeToUtf8Bytes(graceEvent, Constants.JsonSerializerOptions)))
                message.ContentType <- "application/json"
                message.Subject <- "GraceEvent"
                message.CorrelationId <- metadata.CorrelationId
                message.MessageId <- messageId
                message.ApplicationProperties[ "graceEventType" ] <- getDiscriminatedUnionFullName graceEvent

                for property in
                    metadata.Properties
                    |> Seq.sortBy (fun property -> property.Key) do
                    message.ApplicationProperties[ property.Key ] <- property.Value

                let sender = exactServiceBusSenders.GetOrAdd(settings.TopicName, (fun topicName -> serviceBusClient.Value.CreateSender topicName))
                do! sender.SendMessageAsync(message, cancellationToken)
            | GracePubSubSystem.AzureServiceBus, None -> log.LogWarning("Azure Service Bus is selected without settings; the Library wake cannot be sent.")
            | GracePubSubSystem.UnknownPubSubProvider, _ -> ()
            | otherSystem, _ -> log.LogWarning("Grace pub-sub system {System} cannot send Library wakes.", getDiscriminatedUnionCaseName otherSystem)
        }
        :> Task

    /// Lets a hosted test make Service Bus refuse a Branch delete's LogicalDeleted event, so the Branch's
    /// physical-deletion reminder is tried against a delete whose event never reached the subscriber (#1405). It applies
    /// only while GRACE_TESTING is "1", only to the repositories a test names, and only to the first sends of each such
    /// event in this server process; later sends of that event go through. Each delete counts separately, and a
    /// restarted server counts from zero.
    module BranchDeletionSendFault =

        /// Names the test-only setting that picks the repositories whose Branch LogicalDeleted sends are refused: IDs
        /// separated by ";", each optionally followed by "@" and how many sends of each event to refuse.
        [<Literal>]
        let RepositoryIdVariable = "GRACE_TEST_BRANCH_DELETION_SEND_FAULT_REPOSITORY_ID"

        /// How many sends of each event are refused when the setting names no count: the delete's own send and the first
        /// resend.
        [<Literal>]
        let DefaultRefusedSends = 2

        /// The text logged for each refused send, so a hosted test can confirm the fault fired.
        [<Literal>]
        let RefusedMarker = "Branch deletion send fault: refused"

        /// The repositories a hosted test named, each with how many sends of each event to refuse.
        let private faultRepositories =
            lazy
                (if Environment.GetEnvironmentVariable(Grace.Shared.Constants.EnvironmentVariables.GraceTesting) = "1" then
                     (Environment.GetEnvironmentVariable RepositoryIdVariable
                      |> Option.ofObj
                      |> Option.defaultValue String.Empty)
                         .Split(
                             ';',
                             StringSplitOptions.RemoveEmptyEntries
                             ||| StringSplitOptions.TrimEntries
                         )
                     |> Array.choose (fun entry ->
                         let parts = entry.Split('@')

                         match Guid.TryParse parts[0] with
                         | true, repositoryId ->
                             let count =
                                 if parts.Length > 1 then
                                     Int32.Parse(parts[1], Globalization.CultureInfo.InvariantCulture)
                                 else
                                     DefaultRefusedSends

                             Some($"{repositoryId}", count)
                         | _ -> None)
                     |> Map.ofArray
                 else
                     Map.empty)

        /// How many sends of each event, by CorrelationId, this process has refused.
        let private refused = ConcurrentDictionary<CorrelationId, int>()

        /// Throws what a send that Service Bus never accepted throws after the SDK's retries, for the named repository's
        /// Branch LogicalDeleted events, the first times each is sent. Does nothing for every other send.
        let throwIfRefused (graceEvent: GraceEvent) (metadata: EventMetadata) =
            match graceEvent with
            | GraceEvent.BranchEvent { Event = BranchEventType.LogicalDeleted _ } when not faultRepositories.Value.IsEmpty ->
                let refusedSends =
                    match metadata.Properties.TryGetValue(nameof RepositoryId) with
                    | true, value ->
                        match Guid.TryParse value with
                        | true, repositoryId -> faultRepositories.Value.TryFind $"{repositoryId}"
                        | _ -> None
                    | _ -> None

                match refusedSends with
                | Some refusedSends ->
                    let attempt = refused.AddOrUpdate(metadata.CorrelationId, 1, (fun _ count -> count + 1))

                    if attempt <= refusedSends then
                        log.LogWarning(
                            "{CurrentInstant}: {Marker} {Attempt} of {RefusedSends}; CorrelationId: {CorrelationId}.",
                            getCurrentInstantExtended (),
                            RefusedMarker,
                            attempt,
                            refusedSends,
                            metadata.CorrelationId
                        )

                        raise (ServiceBusException("Test fault: Service Bus refused the send.", ServiceBusFailureReason.ServiceCommunicationProblem))
                | None -> ()
            | _ -> ()

    /// Publishes a GraceEvent to the configured pub-sub system and reports whether Azure Service Bus accepted it. A
    /// failed or dropped publish is logged and answers false; it never throws.
    let tryPublishGraceEvent (graceEvent: GraceEvent) (metadata: EventMetadata) =
        task {
            match pubSubSettings.System with
            | GracePubSubSystem.AzureServiceBus ->
                match pubSubSettings.AzureServiceBus with
                | Some sbSettings ->
                    try
                        let payload = JsonSerializer.SerializeToUtf8Bytes(graceEvent, Constants.JsonSerializerOptions)
                        let message = ServiceBusMessage(payload)
                        message.ContentType <- "application/json"
                        message.Subject <- "GraceEvent"
                        message.CorrelationId <- metadata.CorrelationId
                        message.MessageId <- $"{metadata.CorrelationId}-{getCurrentInstant().ToUnixTimeMilliseconds()}" //Guid.NewGuid().ToString("N")
                        message.ApplicationProperties[ "graceEventType" ] <- getDiscriminatedUnionFullName graceEvent

                        for kvp in metadata.Properties do
                            message.ApplicationProperties[ kvp.Key ] <- kvp.Value

                        BranchDeletionSendFault.throwIfRefused graceEvent metadata
                        do! serviceBusSender.Value.SendMessageAsync(message)

                        log.LogInformation(
                            "{CurrentInstant}: Published GraceEvent via Azure Service Bus. CorrelationId: {CorrelationId}; EventType: {EventType}.",
                            getCurrentInstantExtended (),
                            metadata.CorrelationId,
                            getDiscriminatedUnionCaseName graceEvent
                        )

                        return true
                    with
                    | ex ->
                        log.LogError(
                            ex,
                            "{CurrentInstant}: Failed publishing GraceEvent via Azure Service Bus. CorrelationId: {CorrelationId}; EventType: {EventType}.",
                            getCurrentInstantExtended (),
                            metadata.CorrelationId,
                            getDiscriminatedUnionCaseName graceEvent
                        )

                        return false
                | None ->
                    log.LogWarning(
                        "Azure Service Bus selected but settings were not provided; dropping GraceEvent {EventType}.",
                        getDiscriminatedUnionCaseName graceEvent
                    )

                    return false
            | GracePubSubSystem.UnknownPubSubProvider ->
                log.LogDebug(
                    "Pub-sub system disabled; dropping GraceEvent {EventType} with CorrelationId: {CorrelationId}.",
                    getDiscriminatedUnionCaseName graceEvent,
                    metadata.CorrelationId
                )

                return false
            | otherSystem ->
                log.LogWarning(
                    "Grace pub-sub system {System} not yet implemented; dropping GraceEvent {EventType} with CorrelationId: {CorrelationId}.",
                    getDiscriminatedUnionCaseName otherSystem,
                    getDiscriminatedUnionCaseName graceEvent,
                    metadata.CorrelationId
                )

                return false
        }

    /// Publishes a GraceEvent to the configured pub-sub system. A failed or dropped publish is logged, not thrown.
    let publishGraceEvent (graceEvent: GraceEvent) (metadata: EventMetadata) =
        task {
            let! _ = tryPublishGraceEvent graceEvent metadata
            ()
        }
        :> Task

    /// Custom QueryRequestOptions that requests Index Metrics only in DEBUG build.
    let queryRequestOptions = QueryRequestOptions()
#if DEBUG
    queryRequestOptions.PopulateIndexMetrics <- true
#endif

    /// The first page's options for readers that want only the newest qualifying Reference, which is nearly always among
    /// the first few rows.
    let private latestReferenceFirstPageOptions =
        let options = queryRequestOptions.ShallowCopy() :?> QueryRequestOptions
        options.MaxItemCount <- Nullable 10
        options

    /// Copy paging and diagnostics settings and route by the Repository and Reference prefix shared by these queries.
    let internal routeToRepositoryPartition (options: QueryRequestOptions) (repositoryId: RepositoryId) =
        let routed = options.ShallowCopy() :?> QueryRequestOptions

        routed.PartitionKey <-
            PartitionKeyBuilder()
                .Add(string repositoryId)
                .Add(StateName.Reference)
                .Build()

        routed

    /// Reads every page of the Repository's Branch scopes that hold a role for one of the caller's principals.
    let internal readBranchIdsForPrincipalsWith
        (container: Container)
        (options: QueryRequestOptions)
        (repositoryId: RepositoryId)
        (principals: Grace.Types.Authorization.Principal list)
        (cancellationToken: CancellationToken)
        =
        task {
            cancellationToken.ThrowIfCancellationRequested()

            let principalIds principalType =
                principals
                |> Seq.choose (fun principal ->
                    if principal.PrincipalType = principalType then
                        Some principal.PrincipalId
                    else
                        None)
                |> Seq.distinct
                |> Seq.toArray

            let query =
                QueryDefinition(
                    """
                    SELECT VALUE c.PartitionKey3
                    FROM c
                    WHERE c.PartitionKey = @repositoryId
                        AND c.PartitionKey2 = @stateName
                        AND STARTSWITH(c.PartitionKey3, 'branch:')
                        AND EXISTS (
                            SELECT VALUE a
                            FROM a IN c.State.Assignments
                            WHERE (a.Principal.PrincipalType = 'user' AND ARRAY_CONTAINS(@userIds, a.Principal.PrincipalId))
                                OR (a.Principal.PrincipalType = 'group' AND ARRAY_CONTAINS(@groupIds, a.Principal.PrincipalId))
                                OR (a.Principal.PrincipalType = 'service' AND ARRAY_CONTAINS(@serviceIds, a.Principal.PrincipalId))
                        )
                    """
                )
                    .WithParameter("@repositoryId", string repositoryId)
                    .WithParameter("@stateName", StateName.AccessControl)
                    .WithParameter("@userIds", principalIds Grace.Types.Authorization.PrincipalType.User)
                    .WithParameter("@groupIds", principalIds Grace.Types.Authorization.PrincipalType.Group)
                    .WithParameter("@serviceIds", principalIds Grace.Types.Authorization.PrincipalType.Service)

            let routed = options.ShallowCopy() :?> QueryRequestOptions

            routed.PartitionKey <-
                PartitionKeyBuilder()
                    .Add(string repositoryId)
                    .Add(StateName.AccessControl)
                    .Build()

            use iterator = container.GetItemQueryIterator<string>(query, requestOptions = routed)
            let branchIds = HashSet<BranchId>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync(cancellationToken)

                for scopeKey in page.Resource do
                    match scopeKey.Split(':') with
                    | [| "branch"; _; _; scopeRepositoryId; scopeBranchId |] ->
                        match Guid.TryParse scopeRepositoryId, Guid.TryParse scopeBranchId with
                        | (true, actualRepositoryId), (true, branchId) when
                            actualRepositoryId = repositoryId
                            && branchId <> Guid.Empty
                            ->
                            branchIds.Add branchId |> ignore
                        | _ -> invalidOp "AccessControl query returned an invalid Branch scope for the Repository."
                    | _ -> invalidOp "AccessControl query returned an invalid Branch scope."

            cancellationToken.ThrowIfCancellationRequested()
            return Set.ofSeq branchIds
        }

    /// Finds Branch-scoped grants for the caller without activating AccessControl actors.
    let readBranchIdsForPrincipals repositoryId principals cancellationToken =
        match actorStateStorageProvider with
        | AzureCosmosDb -> readBranchIdsForPrincipalsWith cosmosContainer queryRequestOptions repositoryId principals cancellationToken
        | _ -> invalidOp "Reading Branch grants by principal requires Cosmos DB actor storage."


    /// Gets an Azure Blob Storage container client for the container that holds the object files for the given repository.
    let getContainerClient (repositoryDto: RepositoryDto) correlationId =
        task {
            let containerName = $"{repositoryDto.RepositoryId}"
            let key = $"Con:{repositoryDto.StorageAccountName}-{containerName}"

            let! blobContainerClient =
                memoryCache.GetOrCreateAsync(
                    key,
                    fun cacheEntry ->
                        task {
                            let blobContainerClient = createBlobContainerClientFromEndpoint containerName
                            let ownerActorProxy = Owner.CreateActorProxy repositoryDto.OwnerId CorrelationId.Empty
                            let! ownerDto = ownerActorProxy.Get correlationId
                            let organizationActorProxy = Organization.CreateActorProxy repositoryDto.OrganizationId CorrelationId.Empty
                            let! organizationDto = organizationActorProxy.Get correlationId
                            let metadata = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) :> IDictionary<string, string>
                            metadata[nameof OwnerId] <- $"{repositoryDto.OwnerId}"
                            metadata[nameof OwnerName] <- $"{ownerDto.OwnerName}"
                            metadata[nameof OrganizationId] <- $"{repositoryDto.OrganizationId}"
                            metadata[nameof OrganizationName] <- $"{organizationDto.OrganizationName}"
                            metadata[nameof RepositoryId] <- $"{repositoryDto.RepositoryId}"
                            metadata[nameof RepositoryName] <- $"{repositoryDto.RepositoryName}"

                            let! azureResponse =
                                blobContainerClient.CreateIfNotExistsAsync(publicAccessType = Models.PublicAccessType.None, metadata = metadata)

                            // This cacheEntry can (and should) last for longer than Grace's default expiration time.
                            // StorageAccountNames and container names are stable.
                            // However, we don't want to clog up memoryCache for too long with each client.
                            // Aiming for a good balance, so keeping it for 10 minutes seems reasonable.
                            cacheEntry.AbsoluteExpiration <- DateTimeOffset.UtcNow.Add(TimeSpan.FromMinutes(10.0))

                            return blobContainerClient
                        }
                )

            return blobContainerClient
        }

    /// Deletes one repository-scoped artifact blob idempotently and reports whether bytes existed.
    let deleteArtifactBlobIfExists (repositoryDto: RepositoryDto) (blobPath: string) correlationId =
        task {
            try
                let! containerClient = getContainerClient repositoryDto correlationId
                let blobClient = containerClient.GetBlobClient(blobPath)
                let! deleted = blobClient.DeleteIfExistsAsync()
                return Ok deleted.Value
            with
            | ex -> return Error(GraceError.Create $"Artifact payload could not be deleted from object storage: {ex.Message}" correlationId)
        }

    /// Gets an Azure Blob Storage client instance for the given repository and file version.
    let getAzureBlobClient (repositoryDto: RepositoryDto) (blobName: string) (correlationId: CorrelationId) =
        task {
            //logToConsole $"* In getAzureBlobClient; repositoryId: {repositoryDto.RepositoryId}; fileVersion: {fileVersion.RelativePath}."
            let! containerClient = getContainerClient repositoryDto correlationId

            return containerClient.GetBlockBlobClient blobName
        }

    /// Resolves repository storage pool route data required by the Services workflow.
    let resolveRepositoryStoragePoolRoute repositoryDto correlationId = StoragePoolRouting.resolveRepositoryRoute repositoryDto correlationId

    /// Resolves upload session storage pool route data required by the Services workflow.
    let resolveUploadSessionStoragePoolRoute repositoryId storagePoolId correlationId =
        StoragePoolRouting.resolveStoragePoolRouteForStoragePoolId repositoryId storagePoolId correlationId

    /// Returns cas container client data from Services storage or actor state.
    let getCasContainerClient (shard: StoragePoolRouting.StorageShard) correlationId =
        task {
            match StoragePoolRouting.validateShard correlationId shard with
            | Error error -> return Error error
            | Ok () ->
                let key = $"CasCon:{shard.StorageAccountName}-{shard.StorageContainerName}"

                let! blobContainerClient =
                    memoryCache.GetOrCreateAsync(
                        key,
                        fun cacheEntry ->
                            task {
                                let blobContainerClient = createBlobContainerClientForShard shard
                                let! _ = blobContainerClient.CreateIfNotExistsAsync(publicAccessType = Models.PublicAccessType.None)
                                cacheEntry.AbsoluteExpiration <- DateTimeOffset.UtcNow.Add(TimeSpan.FromMinutes(10.0))
                                return blobContainerClient
                            }
                    )

                return Ok blobContainerClient
        }

    /// Returns azure content block client data from Services storage or actor state.
    let getAzureContentBlockClient (route: StoragePoolRouting.StoragePoolRoute) (contentBlockAddress: ContentBlockAddress) correlationId =
        task {
            let objectKey = StoragePoolRouting.objectKeyInShard route.Shard (StorageKeys.contentBlockObjectKey contentBlockAddress)

            match! getCasContainerClient route.Shard correlationId with
            | Error error -> return Error error
            | Ok containerClient -> return Ok(containerClient.GetBlockBlobClient objectKey)
        }

    /// Returns azure content block client for placement data from Services storage or actor state.
    let getAzureContentBlockClientForPlacement (placement: Grace.Types.ContentBlockMetadata.ContentBlockStoragePlacement) correlationId =
        task {
            let shard: StoragePoolRouting.StorageShard =
                { StorageAccountName = placement.StorageAccountName; StorageContainerName = placement.StorageContainerName; ObjectKeyPrefix = String.Empty }

            match! getCasContainerClient shard correlationId with
            | Error error -> return Error error
            | Ok containerClient -> return Ok(containerClient.GetBlockBlobClient placement.ObjectKey)
        }

    /// Implements content block payload validation error for staged and existing content blocks.
    let private contentBlockPayloadValidationError contentBlockAddress error correlationId =
        GraceError.Create $"ContentBlock payload for {contentBlockAddress} is invalid: {error}." correlationId

    /// Implements decode content block payload for staged and existing content blocks.
    let decodeContentBlockPayload contentBlockAddress (payload: byte array) correlationId =
        match ContentBlockFormat.decode payload with
        | Error error -> Error(contentBlockPayloadValidationError contentBlockAddress error correlationId)
        | Ok decodedBlock ->
            match ContentBlockFormat.validateAddress contentBlockAddress decodedBlock with
            | Error error -> Error(contentBlockPayloadValidationError contentBlockAddress error correlationId)
            | Ok () -> Ok decodedBlock

    /// Implements content block payloads are equivalent for staged and existing content blocks.
    let private contentBlockPayloadsAreEquivalent (expected: ContentBlockFormat.DecodedContentBlock) (actual: ContentBlockFormat.DecodedContentBlock) =
        expected.Address = actual.Address
        && expected.Payload.SequenceEqual(actual.Payload)
        && expected.Chunks.Length = actual.Chunks.Length
        && Array.forall2
            (fun (expectedChunk: ContentBlockFormat.ContentBlockChunk) (actualChunk: ContentBlockFormat.ContentBlockChunk) ->
                expectedChunk.LogicalOffset = actualChunk.LogicalOffset
                && expectedChunk.PhysicalOffset = actualChunk.PhysicalOffset
                && expectedChunk.Length = actualChunk.Length
                && expectedChunk.Address = actualChunk.Address
                && expectedChunk.Bytes.SequenceEqual(actualChunk.Bytes))
            expected.Chunks
            actual.Chunks

    /// Read the bytes and version together for staging and conditional creation conflicts.
    let readContentBlockPayloadFromPlacement (placement: Grace.Types.ContentBlockMetadata.ContentBlockStoragePlacement) correlationId =
        task {
            try
                match! getAzureContentBlockClientForPlacement placement correlationId with
                | Error error -> return Error error
                | Ok blobClient ->
                    let! downloadResult = blobClient.DownloadContentAsync()
                    return Ok(downloadResult.Value.Content.ToArray(), Some(downloadResult.Value.Details.ETag.ToString()))
            with
            | :? RequestFailedException as ex ->
                return Error(GraceError.Create $"ContentBlock payload could not be read from object storage: {ex.Message}" correlationId)
        }

    /// Determines whether existing blob conflict.
    let private isExistingBlobConflict (ex: RequestFailedException) =
        ex.Status = int HttpStatusCode.Conflict
        || ex.Status = int HttpStatusCode.PreconditionFailed
        || String.Equals(ex.ErrorCode, "BlobAlreadyExists", StringComparison.OrdinalIgnoreCase)

    /// Create once under the session's hold. An existing block is shared only after checking its contents.
    let materializeValidatedContentBlock (confirmation: ConfirmBlockUploaded) (checkExpiry: unit -> Task<bool>) correlationId =
        task {
            let placement = confirmation.StoragePlacement
            let address = confirmation.ContentBlockAddress

            match! getAzureContentBlockClientForPlacement placement correlationId with
            | Error error -> return Error error
            | Ok client ->
                use stream = new MemoryStream(confirmation.Payload, writable = false)
                let options = BlobUploadOptions(Conditions = BlobRequestConditions(IfNoneMatch = ETag.All))

                let! expired = checkExpiry ()

                if expired then
                    return Error(GraceError.Create "UploadSession expired before ContentBlock creation." correlationId)
                else
                    try
                        let! uploaded = client.UploadAsync(stream, options)
                        return Ok { placement with ETag = Some(uploaded.Value.ETag.ToString()) }
                    with
                    | :? RequestFailedException as ex when isExistingBlobConflict ex ->
                        match! readContentBlockPayloadFromPlacement placement correlationId with
                        | Error error -> return Error error
                        | Ok (existing, tag) ->
                            match decodeContentBlockPayload address existing correlationId, decodeContentBlockPayload address confirmation.Payload correlationId
                                with
                            | Error error, _ ->
                                return
                                    Error(
                                        GraceError.Create
                                            $"Existing final ContentBlock {address} is invalid and cannot be treated as a successful upload: {error.Error}"
                                            correlationId
                                    )
                            | _, Error error -> return Error error
                            | Ok previous, Ok staged when not (contentBlockPayloadsAreEquivalent previous staged) ->
                                return
                                    Error(GraceError.Create $"Existing final ContentBlock {address} does not match the staged validated payload." correlationId)
                            | Ok _, Ok _ -> return Ok { placement with ETag = tag }
                    | :? RequestFailedException as ex ->
                        return Error(GraceError.Create $"ContentBlock payload could not be materialized to final CAS storage: {ex.Message}" correlationId)
        }

    /// Returns content block staging object key data from Services storage or actor state.
    let getContentBlockStagingObjectKey (repositoryId: RepositoryId) (uploadSessionId: UploadSessionId) (contentBlockAddress: ContentBlockAddress) =
        $"staging/repositories/{repositoryId}/upload-sessions/{uploadSessionId:N}/content-blocks/{contentBlockAddress}"

    let getContentBlockStagingPlacement
        (route: StoragePoolRouting.StoragePoolRoute)
        (repositoryId: RepositoryId)
        (uploadSessionId: UploadSessionId)
        (contentBlockAddress: ContentBlockAddress)
        eTag
        =
        StoragePoolRouting.storagePlacementForObjectKey route.Shard (getContentBlockStagingObjectKey repositoryId uploadSessionId contentBlockAddress) eTag

    /// Deletes azure content block placement if exists data from Services storage.
    let deleteAzureContentBlockPlacementIfExists (placement: Grace.Types.ContentBlockMetadata.ContentBlockStoragePlacement) correlationId =
        task {
            try
                match! getAzureContentBlockClientForPlacement placement correlationId with
                | Error error -> return Error error
                | Ok blobClient ->
                    let! deleted = blobClient.DeleteIfExistsAsync()
                    return Ok deleted.Value
            with
            | :? RequestFailedException as ex ->
                return Error(GraceError.Create $"ContentBlock payload could not be deleted from object storage: {ex.Message}" correlationId)
        }

    /// Deletes upload session staging payloads for route data from Services storage.
    let deleteUploadSessionStagingPayloadsForRoute (route: StoragePoolRouting.StoragePoolRoute) (session: UploadSessionDto) correlationId =
        task {
            if session.UploadSessionId = UploadSessionId.Empty
               || session.RepositoryId = RepositoryId.Empty
               || isNull session.BlockUploadIntents
               || session.BlockUploadIntents.Length = 0 then
                return Ok 0
            else
                let distinctAddresses =
                    session.BlockUploadIntents
                    |> Array.choose (fun intent ->
                        if
                            isNull (box intent)
                            || String.IsNullOrWhiteSpace intent.ContentBlockAddress
                        then
                            None
                        else
                            Some intent.ContentBlockAddress)
                    |> Array.distinct

                let mutable deletedCount = 0
                let mutable firstError = None
                let mutable index = 0

                while index < distinctAddresses.Length
                      && firstError.IsNone do
                    let placement = getContentBlockStagingPlacement route session.RepositoryId session.UploadSessionId distinctAddresses[index] None

                    match! deleteAzureContentBlockPlacementIfExists placement correlationId with
                    | Ok deleted -> if deleted then deletedCount <- deletedCount + 1
                    | Error error -> firstError <- Some error

                    index <- index + 1

                match firstError with
                | Some error -> return Error error
                | None -> return Ok deletedCount
        }

    /// Deletes upload session staging payloads data from Services storage.
    let deleteUploadSessionStagingPayloads (session: UploadSessionDto) correlationId =
        task {
            if session.UploadSessionId = UploadSessionId.Empty
               || session.RepositoryId = RepositoryId.Empty
               || isNull session.BlockUploadIntents
               || session.BlockUploadIntents.Length = 0 then
                return Ok 0
            else
                match resolveUploadSessionStoragePoolRoute session.RepositoryId session.StoragePoolId correlationId with
                | Error error -> return Error error
                | Ok route -> return! deleteUploadSessionStagingPayloadsForRoute route session correlationId
        }

    /// Returns azure blob client for file version data from Services storage or actor state.
    let getAzureBlobClientForFileVersion (repositoryDto: RepositoryDto) (fileVersion: FileVersion) (correlationId: CorrelationId) =
        task {
            let blobName = StorageKeys.wholeFileContentObjectKey fileVersion
            return! getAzureBlobClient repositoryDto blobName correlationId
        }

    /// Returns readable whole file content object key data from Services storage or actor state.
    let private getReadableWholeFileContentObjectKey (repositoryDto: RepositoryDto) (fileVersion: FileVersion) (correlationId: CorrelationId) =
        task { return StorageKeys.wholeFileContentObjectKey fileVersion }

    /// Returns readable azure blob client for file version data from Services storage or actor state.
    let getReadableAzureBlobClientForFileVersion (repositoryDto: RepositoryDto) (fileVersion: FileVersion) (correlationId: CorrelationId) =
        task {
            let! blobName = getReadableWholeFileContentObjectKey repositoryDto fileVersion correlationId
            return! getAzureBlobClient repositoryDto blobName correlationId
        }

    /// Creates a full URI for a specific file version.
    let private createAzureBlobSasUri (repositoryDto: RepositoryDto) (blobName: string) (permission: BlobSasPermissions) (correlationId: CorrelationId) =
        task {
            let! blobContainerClient = getContainerClient repositoryDto correlationId

            let blobUri =
                Uri($"{blobContainerClient.Uri.AbsoluteUri.TrimEnd('/')}/{blobName}")
                |> normalizeLocalAzuriteBlobUri AzureEnvironment.storageEndpoints.AccountName

            let blobSasBuilder =
                BlobSasBuilder(
                    permissions = permission,
                    expiresOn = DateTimeOffset.UtcNow.Add(TimeSpan.FromMinutes(SharedAccessSignatureExpiration)),
                    StartsOn = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(15.0)),
                    BlobContainerName = blobContainerClient.Name,
                    BlobName = blobName,
                    Resource = "b"
                )

            let! sasUri =
                if AzureEnvironment.useManagedIdentityForStorage then
                    task {
                        // For managed identity, we need to get a user delegation key first
                        let blobServiceClient = blobContainerClient.GetParentBlobServiceClient()

                        let userDelegationKeyOptions =
                            BlobGetUserDelegationKeyOptions(
                                DateTimeOffset.UtcNow.Add(TimeSpan.FromMinutes(SharedAccessSignatureExpiration)),
                                StartsOn = DateTimeOffset.UtcNow
                            )

                        let! userDelegationKey = blobServiceClient.GetUserDelegationKeyAsync(userDelegationKeyOptions)

                        let sasQueryParameters = blobSasBuilder.ToSasQueryParameters(userDelegationKey.Value, blobServiceClient.AccountName)
                        return Uri($"{blobUri}?{sasQueryParameters}")
                    }
                else
                    task {
                        match sharedKeyCredential.Value with
                        | Some credential ->
                            let fullUriBlobClient = BlobClient(blobUri, credential)

                            // Let the SDK parse path-style Azurite container/blob names from the full URI.
                            let fullUriBlobSasBuilder =
                                BlobSasBuilder(
                                    permissions = permission,
                                    expiresOn = blobSasBuilder.ExpiresOn,
                                    StartsOn = blobSasBuilder.StartsOn,
                                    Resource = "b"
                                )

                            return fullUriBlobClient.GenerateSasUri(fullUriBlobSasBuilder)
                        | None ->
                            let blobClient = blobContainerClient.GetBlobClient blobName

                            if blobClient.CanGenerateSasUri then
                                return blobClient.GenerateSasUri(blobSasBuilder)
                            else
                                return
                                    raise (
                                        InvalidOperationException(
                                            "Azure Blob shared key is not configured and the current blob client cannot generate SAS. Configure grace__azure_storage__key, include AccountKey in grace__azure_storage__connectionstring, or enable managed identity for storage."
                                        )
                                    )
                    }

            return UriWithSharedAccessSignature($"{sasUri}")
        }

    let createAzureContentBlockSasUriForObjectKey
        (route: StoragePoolRouting.StoragePoolRoute)
        (objectKey: string)
        (permission: BlobSasPermissions)
        (correlationId: CorrelationId)
        =
        task {
            match StoragePoolRouting.validateShard correlationId route.Shard with
            | Error error -> return Error error
            | Ok () when
                not AzureEnvironment.useManagedIdentityForStorage
                && not (StoragePoolRouting.sharedKeyCanSignShard route.Shard)
                ->
                return
                    Error(
                        GraceError.Create
                            $"StorageShard '{route.Shard.StorageAccountName}/{route.Shard.StorageContainerName}' cannot be signed with the configured shared-key account '{AzureEnvironment.storageEndpoints.AccountName}'. Configure managed identity for cross-account CAS SAS."
                            correlationId
                    )
            | Ok () ->
                match! getCasContainerClient route.Shard correlationId with
                | Error error -> return Error error
                | Ok blobContainerClient ->
                    let blobUri = shardBlobEndpointUri route.Shard.StorageAccountName $"{route.Shard.StorageContainerName}/{objectKey}"

                    let blobSasBuilder =
                        BlobSasBuilder(
                            permissions = permission,
                            expiresOn = DateTimeOffset.UtcNow.Add(TimeSpan.FromMinutes(SharedAccessSignatureExpiration)),
                            StartsOn = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(15.0)),
                            BlobContainerName = blobContainerClient.Name,
                            BlobName = objectKey,
                            Resource = "b"
                        )

                    let! sasUri =
                        if AzureEnvironment.useManagedIdentityForStorage then
                            task {
                                let blobServiceClient = blobContainerClient.GetParentBlobServiceClient()

                                let userDelegationKeyOptions =
                                    BlobGetUserDelegationKeyOptions(
                                        DateTimeOffset.UtcNow.Add(TimeSpan.FromMinutes(SharedAccessSignatureExpiration)),
                                        StartsOn = DateTimeOffset.UtcNow
                                    )

                                let! userDelegationKey = blobServiceClient.GetUserDelegationKeyAsync(userDelegationKeyOptions)

                                let sasQueryParameters =
                                    blobSasBuilder.ToSasQueryParameters(userDelegationKey.Value, casUserDelegationSasSigningAccountName route)

                                return Uri($"{blobUri}?{sasQueryParameters}")
                            }
                        else
                            task {
                                match storageSharedKeyCredentialForShard route.Shard with
                                | Some credential ->
                                    let fullUriBlobClient = BlobClient(blobUri, credential)

                                    let fullUriBlobSasBuilder =
                                        BlobSasBuilder(
                                            permissions = permission,
                                            expiresOn = blobSasBuilder.ExpiresOn,
                                            StartsOn = blobSasBuilder.StartsOn,
                                            Resource = "b"
                                        )

                                    return fullUriBlobClient.GenerateSasUri(fullUriBlobSasBuilder)
                                | None ->
                                    let blobClient = blobContainerClient.GetBlobClient objectKey

                                    if blobClient.CanGenerateSasUri then
                                        return blobClient.GenerateSasUri(blobSasBuilder)
                                    else
                                        return
                                            raise (
                                                InvalidOperationException(
                                                    "Azure Blob shared key is not configured and the current blob client cannot generate SAS. Configure grace__azure_storage__key, include AccountKey in grace__azure_storage__connectionstring, or enable managed identity for storage."
                                                )
                                            )
                            }

                    return Ok(UriWithSharedAccessSignature($"{sasUri}"))
        }

    let createAzureContentBlockSasUri
        (route: StoragePoolRouting.StoragePoolRoute)
        (contentBlockAddress: ContentBlockAddress)
        (permission: BlobSasPermissions)
        (correlationId: CorrelationId)
        =
        let objectKey = StoragePoolRouting.objectKeyInShard route.Shard (StorageKeys.contentBlockObjectKey contentBlockAddress)
        createAzureContentBlockSasUriForObjectKey route objectKey permission correlationId

    let azureBlobReadPermissions = BlobSasPermissions.Read

    /// Gets a full Uri, including shared access signature, for reading from the object storage provider.
    let getUriWithReadSharedAccessSignature (repositoryDto: RepositoryDto) (blobName: string) (correlationId: CorrelationId) =
        task {
            match repositoryDto.ObjectStorageProvider with
            | AzureBlobStorage ->
                let! sas = createAzureBlobSasUri repositoryDto blobName azureBlobReadPermissions correlationId
                return sas
            | AWSS3 -> return UriWithSharedAccessSignature(String.Empty)
            | GoogleCloudStorage -> return UriWithSharedAccessSignature(String.Empty)
            | ObjectStorageProvider.Unknown -> return UriWithSharedAccessSignature(String.Empty)
        }

    /// Gets a full Uri, including shared access signature, for reading from the object storage provider.
    let getUriWithReadSharedAccessSignatureForFileVersion (repositoryDto: RepositoryDto) (fileVersion: FileVersion) (correlationId: CorrelationId) =
        task {
            let! blobName = getReadableWholeFileContentObjectKey repositoryDto fileVersion correlationId
            return! getUriWithReadSharedAccessSignature repositoryDto blobName correlationId
        }

    /// The permissions we need to create, write, read, or tag blobs.
    let azureBlobWritePermissions =
        (BlobSasPermissions.Create
         ||| BlobSasPermissions.Write
         ||| BlobSasPermissions.Tag
         ||| BlobSasPermissions.Read)

    let azureBlobCreatePermissions =
        (BlobSasPermissions.Create
         ||| BlobSasPermissions.Write)

    /// Gets a full Uri, including shared access signature, for writing from the object storage provider.
    let getUriWithWriteSharedAccessSignature (repositoryDto: RepositoryDto) (blobName: string) (correlationId: CorrelationId) =
        task {
            match repositoryDto.ObjectStorageProvider with
            | AWSS3 -> return UriWithSharedAccessSignature(String.Empty)
            | AzureBlobStorage ->
                let! sas = createAzureBlobSasUri repositoryDto blobName azureBlobWritePermissions correlationId
                return sas
            | GoogleCloudStorage -> return UriWithSharedAccessSignature(String.Empty)
            | ObjectStorageProvider.Unknown -> return UriWithSharedAccessSignature(String.Empty)
        }

    /// Gets a full Uri, including shared access signature, for creating a new blob without granting overwrite permission.
    let getUriWithCreateSharedAccessSignature (repositoryDto: RepositoryDto) (blobName: string) (correlationId: CorrelationId) =
        task {
            match repositoryDto.ObjectStorageProvider with
            | AWSS3 -> return UriWithSharedAccessSignature(String.Empty)
            | AzureBlobStorage ->
                let! sas = createAzureBlobSasUri repositoryDto blobName azureBlobCreatePermissions correlationId
                return sas
            | GoogleCloudStorage -> return UriWithSharedAccessSignature(String.Empty)
            | ObjectStorageProvider.Unknown -> return UriWithSharedAccessSignature(String.Empty)
        }

    /// Gets a full Uri, including shared access signature, for writing from the object storage provider.
    let getUriWithWriteSharedAccessSignatureForFileVersion (repositoryDto: RepositoryDto) (fileVersion: FileVersion) (correlationId: CorrelationId) =
        task {
            let blobName = StorageKeys.wholeFileContentObjectKey fileVersion
            return! getUriWithWriteSharedAccessSignature repositoryDto blobName correlationId
        }

    /// Checks whether an owner name exists in the system.
    let ownerNameExists (ownerName: string) cacheResultIfNotFound (correlationId: CorrelationId) =
        task {
            let ownerNameActorProxy = OwnerName.CreateActorProxy ownerName correlationId

            match! ownerNameActorProxy.GetOwnerId correlationId with
            | Some ownerId -> return true
            | None ->
                // Check if the owner name exists in the database.
                // If it does, we need to add it to the memoryCache, and store the ownerId in the OwnerNameActor.
                // If it does not, we need to add it to the memoryCache with a false value.
                // We have to call into Actor storage to get the OwnerId.
                match actorStateStorageProvider with
                | Unknown -> return false
                | AzureCosmosDb ->
                    let owners = List<OwnerDto>()

                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE (STRINGEQUALS(c.State[0].Event.created.ownerName, @ownerName, true)
                                OR STRINGEQUALS(c.State[0].Event.setName.ownerName, @ownerName, true))
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            """
                        )
                            .WithParameter("@ownerName", ownerName)
                            .WithParameter("@grainType", StateName.Owner)
                            .WithParameter("@partitionKey", StateName.Owner)

                    let iterator =
                        DefaultRetryPolicy.Execute (fun () ->
                            cosmosContainer.GetItemQueryIterator<OwnerEventValue>(queryDefinition, requestOptions = queryRequestOptions))

                    while iterator.HasMoreResults do
                        let! result = iterator.ReadNextAsync()
                        let ownersThatMatchName = result.Resource

                        ownersThatMatchName
                        |> Seq.iter (fun eventsForOneOwner ->
                            let ownerDto =
                                eventsForOneOwner.State
                                |> Seq.fold (fun ownerDto ownerEvent -> ownerDto |> OwnerDto.UpdateDto ownerEvent) OwnerDto.Default

                            owners.Add(ownerDto))

                    let ownerWithName =
                        owners.FirstOrDefault(
                            (fun owner -> String.Equals(owner.OwnerName, ownerName, StringComparison.InvariantCultureIgnoreCase)),
                            OwnerDto.Default
                        )

                    if String.IsNullOrEmpty(ownerWithName.OwnerName) then
                        logToConsole $"Did not find ownerId using OwnerName {ownerName}. cacheResultIfNotFound: {cacheResultIfNotFound}."
                        // We didn't find the OwnerId, so add this OwnerName to the MemoryCache and indicate that we have already checked.
                        //use newCacheEntry =
                        //    memoryCache.CreateEntry(
                        //        $"OwN:{ownerName}",
                        //        Value = MemoryCache.EntityDoesNotExist,
                        //        AbsoluteExpirationRelativeToNow = MemoryCache.DefaultExpirationTime
                        //    )
                        return false
                    else
                        // Add this OwnerName and OwnerId to the MemoryCache.
                        memoryCache.CreateOwnerNameEntry ownerName ownerWithName.OwnerId
                        memoryCache.CreateOwnerIdEntry ownerWithName.OwnerId MemoryCache.Exists

                        // Set the OwnerId in the OwnerName actor.
                        do! ownerNameActorProxy.SetOwnerId ownerWithName.OwnerId correlationId
                        return true
                | MongoDB -> return false

        }

    /// Checks whether an organization has been deleted by querying the actor, and updates the MemoryCache with the result.
    let ownerIsDeleted (ownerId: string) correlationId =
        task {
            let ownerGuid = OwnerId.Parse(ownerId)
            let ownerActorProxy = Owner.CreateActorProxy ownerGuid correlationId

            let! isDeleted = ownerActorProxy.IsDeleted correlationId

            if isDeleted then
                memoryCache.CreateDeletedOwnerIdEntry ownerGuid MemoryCache.DoesNotExist
                return Some ownerId
            else
                memoryCache.CreateDeletedOwnerIdEntry ownerGuid MemoryCache.Exists
                return None
        }

    /// Checks whether an owner exists by querying the actor, and updates the MemoryCache with the result.
    let ownerExists (ownerId: string) correlationId =
        task {
            // Call the Owner actor to check if the owner exists.
            let ownerGuid = Guid.Parse(ownerId)
            let ownerActorProxy = Owner.CreateActorProxy ownerGuid correlationId

            let! exists = ownerActorProxy.Exists correlationId

            if exists then
                // Add this OwnerId to the MemoryCache.
                memoryCache.CreateOwnerIdEntry ownerGuid MemoryCache.Exists
                return Some ownerId
            else
                return None
        }

    /// Gets the OwnerId by checking for the existence of OwnerId if provided, or searching by OwnerName.
    let resolveOwnerId (ownerId: string) (ownerName: string) (correlationId: CorrelationId) =
        task {
            let mutable ownerGuid = Guid.Empty

            if
                not <| String.IsNullOrEmpty(ownerId)
                && Guid.TryParse(ownerId, &ownerGuid)
            then
                // Check if we have this owner id in MemoryCache.
                match memoryCache.GetOwnerIdEntry ownerGuid with
                | Some value ->
                    match value with
                    | MemoryCache.Exists -> return Some ownerId
                    | MemoryCache.DoesNotExist -> return None
                    | _ -> return! ownerExists ownerId correlationId
                | None -> return! ownerExists ownerId correlationId
            elif String.IsNullOrEmpty(ownerName) then
                // We have no OwnerId or OwnerName to resolve.
                return None
            else
                // Check if we have this owner name in MemoryCache.
                match memoryCache.GetOwnerNameEntry ownerName with
                | Some ownerGuid ->
                    // We have already checked and the owner exists.
                    memoryCache.CreateOwnerIdEntry ownerGuid MemoryCache.Exists
                    return Some $"{ownerGuid}"
                | None ->
                    // Check if we have an active OwnerName actor with a cached result.
                    let ownerNameActorProxy = OwnerName.CreateActorProxy ownerName correlationId

                    match! ownerNameActorProxy.GetOwnerId correlationId with
                    | Some ownerId ->
                        // Add this OwnerName and OwnerId to the MemoryCache.
                        memoryCache.CreateOwnerNameEntry ownerName ownerId
                        memoryCache.CreateOwnerIdEntry ownerGuid MemoryCache.Exists

                        return Some $"{ownerId}"
                    | None ->
                        let! nameExists = ownerNameExists ownerName true correlationId

                        if nameExists then
                            // We have already checked and the owner exists.
                            match memoryCache.GetOwnerNameEntry ownerName with
                            | Some ownerGuid -> return Some $"{ownerGuid}"
                            | None -> // This should never happen, because we just populated the cache in ownerNameExists.
                                return None
                        else
                            // The owner name does not exist.
                            return None
        }

    /// Checks whether an organization is deleted by querying the actor, and updates the MemoryCache with the result.
    let organizationIsDeleted (organizationId: string) correlationId =
        task {
            let organizationGuid = Guid.Parse(organizationId)
            let organizationActorProxy = Organization.CreateActorProxy organizationGuid correlationId

            let! isDeleted = organizationActorProxy.IsDeleted correlationId

            let organizationGuid = OrganizationId.Parse(organizationId)

            if isDeleted then
                memoryCache.CreateDeletedOrganizationIdEntry organizationGuid MemoryCache.DoesNotExist
                return Some organizationId
            else
                memoryCache.CreateDeletedOrganizationIdEntry organizationGuid MemoryCache.Exists
                return None
        }

    /// Checks whether an organization exists by querying the actor, and updates the MemoryCache with the result.
    let organizationExists (organizationId: string) correlationId =
        task {
            // Call the Organization actor to check if the organization exists.
            let organizationGuid = Guid.Parse(organizationId)
            let organizationActorProxy = Organization.CreateActorProxy organizationGuid correlationId

            let! exists = organizationActorProxy.Exists correlationId

            if exists then
                // Add this OrganizationId to the MemoryCache.
                memoryCache.CreateOrganizationIdEntry (OrganizationId.Parse(organizationId)) MemoryCache.Exists
                return Some organizationId
            else
                return None
        }

    /// Cosmos can return an empty page with a continuation even for TOP 1.
    let internal firstQueryRow hasMore (readPage: unit -> Task<seq<'T>>) =
        task {
            let mutable found = None

            while found.IsNone && hasMore () do
                let! page = readPage ()
                found <- Seq.tryHead page

            return found
        }

    /// Stop after the first row or the final empty page.
    let private firstStoredRow (iterator: FeedIterator<'T>) =
        firstQueryRow
            (fun () -> iterator.HasMoreResults)
            (fun () ->
                task {
                    let! page = iterator.ReadNextAsync()
                    return page.Resource
                })

    /// Looks up an organization name under an owner, past the MemoryCache: in its OrganizationName actor, then in storage,
    ///   and publishes what it finds. Callers hold the name's gate; see resolveOrganizationId.
    let private lookupOrganizationIdByName (ownerId: OwnerId) (organizationName: string) (correlationId: CorrelationId) =
        task {
            // Check if we have an active OrganizationName actor with a cached result.
            let organizationNameActorProxy = OrganizationName.CreateActorProxy ownerId organizationName correlationId

            match! organizationNameActorProxy.GetOrganizationId correlationId with
            | Some organizationId ->
                // Add this OrganizationName and OrganizationId to the MemoryCache.
                memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationId
                memoryCache.CreateOrganizationIdEntry organizationId MemoryCache.Exists
                return Some $"{organizationId}"
            | None ->
                // We have to call into Actor storage to get the OrganizationId.
                match actorStateStorageProvider with
                | Unknown -> return None
                | AzureCosmosDb ->
                    let queryDefinition =
                        QueryDefinition(
                            """
                                SELECT c.State[0].Event.created.organizationId AS OrganizationId
                                FROM c
                                WHERE STRINGEQUALS(c.State[0].Event.created.organizationName, @organizationName, true)
                                    AND STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                    AND c.PartitionKey2 = @grainType
                                    AND c.PartitionKey = @partitionKey
                                """
                        )
                            .WithParameter("@organizationName", organizationName)
                            .WithParameter("@ownerId", ownerId)
                            .WithParameter("@grainType", StateName.Organization)
                            .WithParameter("@partitionKey", StateName.Organization)

                    use iterator = DefaultRetryPolicy.Execute(fun () -> cosmosContainer.GetItemQueryIterator<OrganizationIdRecord>(queryDefinition))

                    let! row = firstStoredRow iterator

                    match row with
                    | None -> return None
                    | Some value ->
                        let organizationId = value.organizationId

                        if String.IsNullOrEmpty(organizationId) then
                            // We didn't find the OrganizationId. The miss isn't cached; see resolveOrganizationId.
                            return None
                        else
                            // Add this OrganizationName and OrganizationId to the MemoryCache.
                            let organizationGuid = Guid.Parse(organizationId)
                            memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationGuid
                            memoryCache.CreateOrganizationIdEntry organizationGuid MemoryCache.Exists

                            do! organizationNameActorProxy.SetOrganizationId organizationGuid correlationId
                            return Some organizationId
                | MongoDB -> return None
        }

    /// Gets the OrganizationId by either returning OrganizationId if provided, or searching by OrganizationName.
    let resolveOrganizationId (ownerId: OwnerId) (organizationId: string) (organizationName: string) (correlationId: CorrelationId) =
        task {
            let mutable organizationGuid = Guid.Empty

            if
                not <| String.IsNullOrEmpty(organizationId)
                && Guid.TryParse(organizationId, &organizationGuid)
            then
                match memoryCache.GetOrganizationIdEntry organizationGuid with
                | Some value ->
                    match value with
                    | MemoryCache.Exists -> return Some organizationId
                    | MemoryCache.DoesNotExist -> return None
                    | _ -> return! organizationExists organizationId correlationId
                | None -> return! organizationExists organizationId correlationId
            elif String.IsNullOrEmpty(organizationName) then
                // We have no OrganizationId or OrganizationName to resolve.
                return None
            else
                // Check if we have this organization name in MemoryCache.
                // Only names that exist are cached. A miss isn't, so a lookup that overlaps a create can't leave the new
                //   organization's name cached as missing.
                match memoryCache.GetOrganizationNameEntry ownerId organizationName with
                | Some organizationGuid ->
                    memoryCache.CreateOrganizationIdEntry organizationGuid MemoryCache.Exists
                    return Some $"{organizationGuid}"
                | None ->
                    // Hold the name's gate from the lookup through publishing, so a physical deletion of this name can't
                    //   run between them and have its ID published again after its cleanup.
                    return!
                        lookupUnderNameGate
                            nameLookupGate
                            [
                                organizationNameKey ownerId organizationName
                            ]
                            (fun () ->
                                task {
                                    // Another lookup may have published this name while this one waited.
                                    match memoryCache.GetOrganizationNameEntry ownerId organizationName with
                                    | Some organizationGuid -> return Some $"{organizationGuid}"
                                    | None -> return! lookupOrganizationIdByName ownerId organizationName correlationId
                                })
        }

    /// Reads the owner and organization Grace recorded for a repository, from the repository's own record. None means no
    /// repository has this ID. A read that fails throws instead, so callers can tell it apart from "not found".
    let getRecordedRepositoryScope (repositoryId: RepositoryId) correlationId =
        task {
            let repositoryActorProxy = Repository.CreateActorProxy repositoryId correlationId
            let! repository = repositoryActorProxy.Get correlationId

            match repository.UpdatedAt with
            | Some _ -> return Some(repository.OwnerId, repository.OrganizationId)
            | None -> return None
        }

    /// Reads the owner Grace recorded for an organization, from the organization's own record. None means no
    /// organization has this ID. A read that fails throws instead, so callers can tell it apart from "not found".
    let getRecordedOrganizationOwner (organizationId: OrganizationId) correlationId =
        task {
            let organizationActorProxy = Organization.CreateActorProxy organizationId correlationId
            let! organization = organizationActorProxy.Get correlationId

            match organization.UpdatedAt with
            | Some _ -> return Some organization.OwnerId
            | None -> return None
        }

    /// Checks whether a repository has been deleted by querying the actor, and updates the MemoryCache with the result
    ///   unless a delete or undelete cleared it since this lookup began (#1220).
    let repositoryIsDeleted (repositoryId: string) correlationId =
        task {
            // Call the Repository actor to check if the repository is deleted.
            let repositoryGuid = Guid.Parse(repositoryId)

            // Read before asking the actor, so an answer from before a committed change is never published after it.
            let observed = deletedRepositoryGeneration.Read()
            let repositoryActorProxy = Repository.CreateActorProxy repositoryGuid correlationId

            let! isDeleted = repositoryActorProxy.IsDeleted correlationId

            if isDeleted then
                deletedRepositoryGeneration.TryPublish(memoryCache, repositoryGuid, observed, MemoryCache.DoesNotExist)
                |> ignore

                return Some repositoryId
            else
                deletedRepositoryGeneration.TryPublish(memoryCache, repositoryGuid, observed, MemoryCache.Exists)
                |> ignore

                return None
        }

    /// Checks whether a repository exists under this owner and organization, by comparing them with the ones Grace
    /// recorded for it, and caches a match. A repository recorded elsewhere answers the same as one that doesn't exist.
    let repositoryExists (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: string) correlationId =
        task {
            let repositoryGuid = Guid.Parse(repositoryId)

            match! getRecordedRepositoryScope repositoryGuid correlationId with
            | Some (recordedOwnerId, recordedOrganizationId) when
                recordedOwnerId = ownerId
                && recordedOrganizationId = organizationId
                ->
                memoryCache.CreateRepositoryIdEntry ownerId organizationId repositoryGuid MemoryCache.Exists
                return Some repositoryGuid
            | _ -> return None
        }

    /// Looks up a repository name under an owner and organization, past the MemoryCache: in its RepositoryName actor, then
    ///   in storage, and publishes what it finds. Callers hold the name's gate; see resolveRepositoryId.
    let private lookupRepositoryIdByName (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryName: string) (correlationId: CorrelationId) =
        task {
            // Check if we have an active RepositoryName actor with a cached result.
            let repositoryNameActorProxy = RepositoryName.CreateActorProxy ownerId organizationId repositoryName correlationId

            match! repositoryNameActorProxy.GetRepositoryId correlationId with
            | Some repositoryId ->
                memoryCache.CreateRepositoryNameEntry ownerId organizationId repositoryName repositoryId
                memoryCache.CreateRepositoryIdEntry ownerId organizationId repositoryId MemoryCache.Exists
                return Some repositoryId
            | None ->
                // We have to call into Actor storage to get the RepositoryId.
                match actorStateStorageProvider with
                | Unknown -> return None
                | AzureCosmosDb ->
                    let queryDefinition =
                        QueryDefinition(
                            """
                                SELECT c.State[0].Event.created.repositoryId AS RepositoryId
                                FROM c
                                WHERE STRINGEQUALS(c.State[0].Event.created.repositoryName, @repositoryName, true)
                                    AND STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)
                                    AND STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                    AND c.PartitionKey2 = @grainType
                               """
                        )
                            .WithParameter("@repositoryName", repositoryName)
                            .WithParameter("@organizationId", organizationId)
                            .WithParameter("@ownerId", ownerId)
                            .WithParameter("@grainType", StateName.Repository)

                    let iterator = cosmosContainer.GetItemQueryIterator<RepositoryIdRecord>(queryDefinition)
                    let mutable repositoryIdString = String.Empty

                    // The query searches every partition, and Cosmos can answer it with empty pages before the
                    // page that holds the match, so read until a match or the last page.
                    while String.IsNullOrEmpty(repositoryIdString)
                          && iterator.HasMoreResults do
                        let! currentResultSet = iterator.ReadNextAsync()

                        repositoryIdString <-
                            currentResultSet
                                .FirstOrDefault(
                                    { repositoryId = String.Empty }
                                )
                                .repositoryId

                    if String.IsNullOrEmpty(repositoryIdString) then
                        // We didn't find the RepositoryId. The miss isn't cached; see resolveRepositoryId.
                        return None
                    else
                        // Add this RepositoryName and RepositoryId to the MemoryCache.
                        let repositoryId = Guid.Parse(repositoryIdString)
                        memoryCache.CreateRepositoryNameEntry ownerId organizationId repositoryName repositoryId
                        memoryCache.CreateRepositoryIdEntry ownerId organizationId repositoryId MemoryCache.Exists

                        // Set the RepositoryId in the RepositoryName actor.
                        do! repositoryNameActorProxy.SetRepositoryId repositoryId correlationId
                        return Some repositoryId
                | MongoDB -> return None
        }

    /// Gets the RepositoryId by returning RepositoryId if provided, or searching by RepositoryName within the provided owner and organization.
    let resolveRepositoryId (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: string) (repositoryName: string) (correlationId: CorrelationId) =
        task {
            let mutable repositoryGuid = Guid.Empty

            if
                not <| String.IsNullOrEmpty(repositoryId)
                && Guid.TryParse(repositoryId, &repositoryGuid)
            then
                match memoryCache.GetRepositoryIdEntry ownerId organizationId repositoryGuid with
                | Some value ->
                    match value with
                    | MemoryCache.Exists -> return Some repositoryGuid
                    | MemoryCache.DoesNotExist -> return None
                    | _ -> return! repositoryExists ownerId organizationId repositoryId correlationId
                | None -> return! repositoryExists ownerId organizationId repositoryId correlationId
            elif String.IsNullOrEmpty(repositoryName) then
                // We don't have a RepositoryId or RepositoryName, so we can't resolve the RepositoryId.
                return None
            else
                // Only names that exist are cached. A miss isn't, so a lookup that overlaps a create can't leave the new
                //   repository's name cached as missing.
                match memoryCache.GetRepositoryNameEntry ownerId organizationId repositoryName with
                | Some repositoryGuid ->
                    // We have already checked and the repository exists.
                    memoryCache.CreateRepositoryIdEntry ownerId organizationId repositoryGuid MemoryCache.Exists
                    return Some repositoryGuid
                | None ->
                    // Hold the name's gate from the lookup through publishing, so a physical deletion of this name can't
                    //   run between them and have its ID published again after its cleanup.
                    return!
                        lookupUnderNameGate
                            nameLookupGate
                            [
                                repositoryNameKey ownerId organizationId repositoryName
                            ]
                            (fun () ->
                                task {
                                    // Another lookup may have published this name while this one waited.
                                    match memoryCache.GetRepositoryNameEntry ownerId organizationId repositoryName with
                                    | Some repositoryGuid -> return Some repositoryGuid
                                    | None -> return! lookupRepositoryIdByName ownerId organizationId repositoryName correlationId
                                })
        }

    /// Checks whether a branch has been deleted by querying the actor, and updates the MemoryCache with the result.
    let branchIsDeleted (branchId: string) repositoryId correlationId =
        task {
            let branchGuid = Guid.Parse(branchId)
            let branchActorProxy = Branch.CreateActorProxy branchGuid repositoryId correlationId

            let! isDeleted = branchActorProxy.IsDeleted correlationId

            if isDeleted then
                memoryCache.CreateDeletedBranchIdEntry branchGuid MemoryCache.DoesNotExist
                return Some branchId
            else
                memoryCache.CreateDeletedBranchIdEntry branchGuid MemoryCache.Exists
                return None
        }

    /// Checks whether a branch exists by querying the actor, and updates the MemoryCache with the result.
    let branchExists (branchId: BranchId) repositoryId correlationId =
        task {
            // Call the Branch actor to check if the branch exists.
            let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
            let! exists = branchActorProxy.Exists correlationId

            if exists then
                // Add this BranchId to the MemoryCache.
                memoryCache.CreateBranchIdEntry branchId MemoryCache.Exists
                return Some branchId
            else
                return None
        }

    /// Gets the BranchId by returning BranchId if provided, or searching by BranchName within the provided repository.
    let resolveBranchId ownerId organizationId (repositoryId: RepositoryId) branchIdString branchName (correlationId: CorrelationId) =
        task {
            let mutable branchGuid = Guid.Empty

            if
                not <| String.IsNullOrEmpty(branchIdString)
                && Guid.TryParse(branchIdString, &branchGuid)
            then
                // We have a BranchId, so check if it exists.
                match memoryCache.GetBranchIdEntry branchGuid with
                | Some value ->
                    match value with
                    | MemoryCache.Exists -> return Some branchGuid
                    | MemoryCache.DoesNotExist -> return None
                    | _ -> return! branchExists branchGuid repositoryId correlationId
                | None -> return! branchExists branchGuid repositoryId correlationId
            elif String.IsNullOrEmpty(branchName) then
                // We don't have a BranchId or BranchName, so we can't resolve the BranchId.
                return None
            else
                // Hold the same gate as physical deletion through the storage read and both cache writes.
                use! held = nameLookupGate.AcquireAsync [ branchNameKey (string repositoryId) branchName ]

                match memoryCache.GetBranchNameEntry(repositoryId, branchName) with
                | Some branchGuid ->
                    // We have a cached result.
                    if branchGuid.Equals(Constants.MemoryCache.EntityDoesNotExist) then
                        // We have already checked and the branch does not exist.
                        return None
                    else
                        // We have already checked and the branch exists.
                        return Some branchGuid
                | None ->
                    // The BranchName was not in the MemoryCache on this node, but we may have it in a BranchName actor.
                    let branchNameActorProxy = BranchName.CreateActorProxy repositoryId branchName correlationId

                    match! branchNameActorProxy.GetBranchId correlationId with
                    | Some branchId ->
                        // We have an active BranchName actor with the BranchId cached.
                        memoryCache.CreateBranchNameEntry(repositoryId, branchName, branchId)
                        memoryCache.CreateBranchIdEntry branchId MemoryCache.Exists
                        return Some branchId
                    | None ->
                        // The BranchName actor was not active, so we have to search the database.
                        match actorStateStorageProvider with
                        | Unknown -> return None
                        | AzureCosmosDb ->
                            let queryDefinition =
                                QueryDefinition(
                                    """
                                    SELECT c.State[0].Event.created.branchId AS BranchId
                                    FROM c
                                    WHERE STRINGEQUALS(c.State[0].Event.created.branchName, @branchName, true)
                                        AND STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)
                                        AND STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                        AND c.PartitionKey2 = @grainType
                                        AND c.PartitionKey = @partitionKey
                                    """
                                )
                                    .WithParameter("@branchName", branchName)
                                    .WithParameter("@organizationId", organizationId)
                                    .WithParameter("@ownerId", ownerId)
                                    .WithParameter("@grainType", StateName.Branch)
                                    .WithParameter("@partitionKey", repositoryId)

                            use iterator = DefaultRetryPolicy.Execute(fun () -> cosmosContainer.GetItemQueryIterator<BranchIdRecord>(queryDefinition))

                            let! row = firstStoredRow iterator

                            match row with
                            | None -> return None
                            | Some value ->
                                let branchId = value.branchId

                                if String.IsNullOrEmpty(branchId) then
                                    // We didn't find the BranchId.
                                    return None
                                else
                                    // Add this BranchName and BranchId to the MemoryCache.
                                    branchGuid <- Guid.Parse(branchId)

                                    // Add this BranchName and BranchId to the MemoryCache.
                                    memoryCache.CreateBranchNameEntry(repositoryId, branchName, branchGuid)
                                    memoryCache.CreateBranchIdEntry branchGuid MemoryCache.Exists

                                    // Set the BranchId in the BranchName actor.
                                    do! branchNameActorProxy.SetBranchId branchGuid correlationId
                                    //logToConsole $"BranchName actor was not active. BranchName: {branchName}; BranchId: {branchGuid}."
                                    return Some branchGuid
                        | MongoDB -> return None
        }

    /// Exclude children with more logical deletes than undeletes before Cosmos applies TOP.
    let private childVisibilityClause (undeletedCondition: string) includeDeletedEntities =
        if includeDeletedEntities then
            String.Empty
        else
            $"""
            AND (
            (SELECT VALUE COUNT(1)
                FROM c JOIN e in c.State
                WHERE IS_DEFINED(e.Event.logicalDeleted)) <=
            (SELECT VALUE COUNT(1)
                FROM c JOIN e in c.State
                WHERE {undeletedCondition})
            )
            """

    /// Preserve the existing Branch queries, including child discovery during Branch deletion.
    let includeDeletedEntitiesClause includeDeletedEntities = childVisibilityClause "IS_DEFINED(e.Event.undeleted)" includeDeletedEntities

    /// Organization and Repository store the fieldless Undeleted case as the string "undeleted".
    let private organizationOrRepositoryClause includeDeletedEntities = childVisibilityClause "e.Event = 'undeleted'" includeDeletedEntities

    /// Gets a list of organizations for the specified owner.
    let getOrganizations (ownerId: OwnerId) (maxCount: int) includeDeleted =
        task {
            let organizations = List<OrganizationDto>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    try
                        let queryDefinition =
                            QueryDefinition(
                                $"""
                                SELECT TOP @maxCount c.State
                                FROM c
                                WHERE STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                    AND c.PartitionKey2 = @grainType
                                    AND c.PartitionKey = @partitionKey
                                    {organizationOrRepositoryClause includeDeleted}
                                """
                            )
                                .WithParameter("@maxCount", maxCount)
                                .WithParameter("@ownerId", ownerId)
                                .WithParameter("@grainType", StateName.Organization)
                                .WithParameter("@partitionKey", StateName.Organization)

                        let iterator = cosmosContainer.GetItemQueryIterator<OrganizationEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            let! results = iterator.ReadNextAsync()

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let eventsForAllOrganizations = results.Resource

                            eventsForAllOrganizations
                            |> Seq.iter (fun eventsForOneOrganization ->
                                let organizationDto =
                                    eventsForOneOrganization.State
                                    |> Seq.fold
                                        (fun organizationDto organizationEvent ->
                                            organizationDto
                                            |> OrganizationDto.UpdateDto organizationEvent)
                                        OrganizationDto.Default

                                organizations.Add(organizationDto))

                        if (indexMetrics.Length >= 2)
                           && (requestCharge.Length >= 2)
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        logToConsole $"Got an exception."
                        logToConsole $"{ExceptionResponse.Create ex}"
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            return
                organizations
                    .OrderBy(fun o -> o.OrganizationName)
                    .ToArray()
        }

    /// Checks the current name of each Organization under this Owner, including logically deleted Organizations.
    let organizationNameIsUnique<'T> (ownerId: string) (organizationName: string) (correlationId: CorrelationId) =
        task {
            match actorStateStorageProvider with
            | Unknown -> return Ok false
            | AzureCosmosDb ->
                try
                    // The first event identifies the Owner, but later NameSet events can replace the created name.
                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            """
                        )
                            .WithParameter("@ownerId", ownerId)
                            .WithParameter("@grainType", StateName.Organization)
                            .WithParameter("@partitionKey", StateName.Organization)

                    let options = queryRequestOptions.ShallowCopy() :?> QueryRequestOptions

                    options.PartitionKey <-
                        PartitionKeyBuilder()
                            .Add(StateName.Organization)
                            .Add(StateName.Organization)
                            .Build()

                    use iterator = cosmosContainer.GetItemQueryIterator<OrganizationEventValue>(queryDefinition, requestOptions = options)
                    let mutable held = false

                    while not held && iterator.HasMoreResults do
                        let! page = iterator.ReadNextAsync()

                        held <-
                            page.Resource
                            |> Seq.exists (fun history ->
                                let current =
                                    history.State
                                    |> Array.fold (fun dto event -> OrganizationDto.UpdateDto event dto) OrganizationDto.Default

                                String.Equals(current.OrganizationName, organizationName, StringComparison.OrdinalIgnoreCase))

                    return Ok(not held)
                with
                | ex -> return Error $"{ExceptionResponse.Create ex}"
            | MongoDB -> return Ok false
        }

    /// Decides whether any of an organization's repositories holds a name, comparing each repository's current name
    /// (folded from all its events, so a rename counts) without regard to case. A logically deleted repository still
    /// holds its name until its record is permanently erased, so undeleting it can never collide (#1219, decision 7).
    /// A rename passes the renamed repository as excludedRepositoryId, so its own name or a case-only variant is free.
    let internal repositoryNameIsHeld
        (excludedRepositoryId: RepositoryId option)
        (repositoryName: string)
        (repositoryEventHistories: RepositoryEvent array seq)
        =
        repositoryEventHistories
        |> Seq.exists (fun repositoryEvents ->
            let repositoryDto =
                repositoryEvents
                |> Array.fold
                    (fun repositoryDto repositoryEvent ->
                        repositoryDto
                        |> RepositoryDto.UpdateDto repositoryEvent)
                    RepositoryDto.Default

            Some repositoryDto.RepositoryId
            <> excludedRepositoryId
            && String.Equals(repositoryDto.RepositoryName, repositoryName, StringComparison.OrdinalIgnoreCase))

    /// Checks whether no repository in the organization other than excludedRepositoryId holds the specified name.
    let private repositoryNameIsUniqueExcept
        (excludedRepositoryId: RepositoryId option)
        (ownerId: string)
        (organizationId: string)
        (repositoryName: string)
        (correlationId: CorrelationId)
        =
        task {
            match actorStateStorageProvider with
            | Unknown -> return Ok false
            | AzureCosmosDb ->
                try
                    let repositoryEventHistories = List<RepositoryEvent array>()

                    // Reads every repository the organization has, deleted ones included, because a stored record's first
                    // event holds only its created name; the current name is known only after folding all its events.
                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)
                                AND STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                AND c.PartitionKey2 = @grainType
                            """
                        )
                            .WithParameter("@organizationId", organizationId)
                            .WithParameter("@ownerId", ownerId)
                            .WithParameter("@grainType", StateName.Repository)

                    let iterator = cosmosContainer.GetItemQueryIterator<RepositoryEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                    while iterator.HasMoreResults do
                        let! result = iterator.ReadNextAsync()

                        result.Resource
                        |> Seq.iter (fun eventsForOneRepository -> repositoryEventHistories.Add(eventsForOneRepository.State))

                    return Ok(not (repositoryNameIsHeld excludedRepositoryId repositoryName repositoryEventHistories))
                with
                | ex -> return Error $"{ExceptionResponse.Create ex}"
            | MongoDB -> return Ok false
        }

    /// Checks that no repository in the organization holds the name a new repository would take.
    let repositoryNameIsUnique<'T> (ownerId: string) (organizationId: string) (repositoryName: string) (correlationId: CorrelationId) =
        repositoryNameIsUniqueExcept None ownerId organizationId repositoryName correlationId

    /// Checks that no other repository in the organization holds the name a repository is being renamed to, so a
    /// repository can be renamed to its own name or a case-only variant of it.
    let repositoryNameIsUniqueForRename
        (repositoryId: RepositoryId)
        (ownerId: string)
        (organizationId: string)
        (repositoryName: string)
        (correlationId: CorrelationId)
        =
        repositoryNameIsUniqueExcept (Some repositoryId) ownerId organizationId repositoryName correlationId

    /// Gets a list of repositories for the specified organization.
    let getRepositories (ownerId: OwnerId) (organizationId: OrganizationId) (maxCount: int) includeDeleted =
        task {
            let repositories = List<RepositoryDto>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    try
                        let queryDefinition =
                            QueryDefinition(
                                $"""
                                SELECT TOP @maxCount c.State
                                FROM c
                                WHERE STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)
                                    AND STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                    {organizationOrRepositoryClause includeDeleted}
                                    AND c.PartitionKey2 = @grainType
                                """
                            )
                                .WithParameter("@ownerId", ownerId)
                                .WithParameter("@organizationId", organizationId)
                                .WithParameter("@maxCount", maxCount)
                                .WithParameter("@grainType", StateName.Repository)

                        let iterator = cosmosContainer.GetItemQueryIterator<RepositoryEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            let! results = iterator.ReadNextAsync()

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let eventsForAllRepositories = results.Resource

                            eventsForAllRepositories
                            |> Seq.iter (fun eventsForOneRepository ->
                                let repositoryDto =
                                    eventsForOneRepository.State
                                    |> Array.fold
                                        (fun repositoryDto repositoryEvent ->
                                            repositoryDto
                                            |> RepositoryDto.UpdateDto repositoryEvent)
                                        RepositoryDto.Default

                                repositories.Add(repositoryDto))

                        if (indexMetrics.Length >= 2)
                           && (requestCharge.Length >= 2)
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        logToConsole $"Got an exception."
                        logToConsole $"{ExceptionResponse.Create ex}"
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            return
                repositories
                    .OrderBy(fun r -> r.RepositoryName)
                    .ToArray()
        }

    /// Coordinates is not deleted reference logic for the Services workflow.
    let internal isNotDeletedReference (referenceDto: ReferenceDto) = referenceDto.DeletedAt.IsNone

    /// Coordinates has promotion set terminal link logic for the Services workflow.
    let internal hasPromotionSetTerminalLink (referenceDto: ReferenceDto) =
        referenceDto.Links
        |> Seq.exists (fun link ->
            match link with
            | ReferenceLinkType.PromotionSetTerminal _ -> true
            | _ -> false)

    /// Checks whether a reference is a PromotionSet intermediate step that cannot become branch/base authority.
    let internal hasPromotionSetIntermediateLink (referenceDto: ReferenceDto) =
        referenceDto.Links
        |> Seq.exists (fun link ->
            match link with
            | ReferenceLinkType.IncludedInPromotionSet _ -> true
            | _ -> false)

    /// Checks whether a promotion reference was created as a direct branch promotion rather than a PromotionSet step.
    let internal isDirectBranchPromotionReference (referenceDto: ReferenceDto) =
        referenceDto.ReferenceType = ReferenceType.Promotion
        && not (hasPromotionSetIntermediateLink referenceDto)
        && not (hasPromotionSetTerminalLink referenceDto)

    /// Checks whether a promotion reference is allowed to participate in branch/base fallback.
    let internal isEffectivePromotionBaseCandidate (referenceDto: ReferenceDto) =
        isDirectBranchPromotionReference referenceDto
        || hasPromotionSetTerminalLink referenceDto

    /// Attempts to load latest not deleted reference data and returns None when it is unavailable.
    let internal tryGetLatestNotDeletedReference (references: seq<ReferenceDto>) = references |> Seq.tryFind isNotDeletedReference

    /// Attempts to load latest effective promotion reference data and returns None when it is unavailable.
    let internal tryGetLatestEffectivePromotionReference (references: seq<ReferenceDto>) =
        references
        |> Seq.tryFind (fun referenceDto ->
            isNotDeletedReference referenceDto
            && referenceDto.ReferenceType = ReferenceType.Promotion
            && isEffectivePromotionBaseCandidate referenceDto)

    /// Checks whether a terminal promotion reference can publish normal branch/base authority.
    let internal terminalPromotionCanPublishBranchAuthority (referenceDto: ReferenceDto) =
        isEffectivePromotionBaseCandidate referenceDto
        && (referenceDto.Visibility = ResourceVisibility.Public
            || referenceDto.Ownership = ResourceOwnership.RepositoryOwned)

    /// Checks whether a PromotionSet may build on a Promotion. Every set builds on what its receiving Branch publishes, so
    /// the Branch and the set agree on the current Promotion. A private contributor-owned set can also build on its own
    /// creator's private Promotions.
    let internal terminalPromotionVisibleToPromotionSet (promotionSetDto: Grace.Types.PromotionSet.PromotionSetDto) (referenceDto: ReferenceDto) =
        terminalPromotionCanPublishBranchAuthority referenceDto
        || (isEffectivePromotionBaseCandidate referenceDto
            && promotionSetDto.Visibility = ResourceVisibility.Private
            && promotionSetDto.Ownership = ResourceOwnership.ContributorOwned
            && promotionSetDto.CreatorUserId.IsSome
            && referenceDto.CreatorUserId = promotionSetDto.CreatorUserId)

    /// Attempts to load latest effective promotion reference visible to the supplied PromotionSet workflow.
    let internal tryGetLatestEffectivePromotionReferenceForPromotionSet
        (promotionSetDto: Grace.Types.PromotionSet.PromotionSetDto)
        (references: seq<ReferenceDto>)
        =
        references
        |> Seq.tryFind (fun referenceDto ->
            isNotDeletedReference referenceDto
            && terminalPromotionVisibleToPromotionSet promotionSetDto referenceDto)

    /// Checks each retained document and returns direct content identities using the current storage layout.
    let private directoryVersionDeclarations
        (validateManifest: CorrelationId -> FileVersion -> FileManifest -> Result<unit, GraceError>)
        (scope: UsageScope)
        correlationId
        (row: DirectoryVersionEventValue)
        =
        if isNull (box row)
           || isNull row.State
           || row.State.Length = 0 then
            raise (InvalidDataException "DirectoryVersion source is missing Created data.")

        let created =
            row.State
            |> Array.choose (fun event ->
                match event.Event with
                | DirectoryVersionEventType.Created directory -> Some directory
                | _ -> None)

        if created.Length <> 1
           || (match row.State[0].Event with
               | DirectoryVersionEventType.Created _ -> false
               | _ -> true) then
            raise (InvalidDataException "DirectoryVersion source must start with exactly one Created event.")

        let directory =
            (row.State
             |> Array.fold (fun dto event -> DirectoryVersionDto.UpdateDto event dto) DirectoryVersionDto.Default)
                .DirectoryVersion

        if isNull (box directory)
           || directory.DirectoryVersionId = Guid.Empty
           || directory.CreatedAt = Constants.DefaultTimestamp
           || directory.OwnerId <> scope.OwnerId
           || directory.OrganizationId <> scope.OrganizationId
           || directory.RepositoryId <> scope.RepositoryId
           || isNull directory.Files then
            raise (InvalidDataException "DirectoryVersion source is incomplete or does not match the requested scope.")

        directory.Files
        |> Seq.map (fun file ->
            if
                isNull (box file)
                || file.Size < 0L
                || String.IsNullOrWhiteSpace file.RelativePath
                || not (ContentAddress.isValidAddress file.Sha256Hash)
                || not (ContentAddress.isValidAddress file.Blake3Hash)
                || isNull (box file.ContentReference)
            then
                raise (InvalidDataException "DirectoryVersion contains an invalid file declaration.")

            match file.ContentReference.ReferenceType, file.ContentReference.Manifest with
            | FileContentReferenceType.WholeFileContent, None ->
                struct ("whole", string scope.RepositoryId, StorageKeys.wholeFileContentObjectKey file), file.Size
            | FileContentReferenceType.FileManifest, Some manifest ->
                match validateManifest correlationId file manifest with
                | Error error -> raise (InvalidDataException error.Error)
                | Ok () -> struct ("manifest", manifest.StoragePoolId, manifest.ManifestAddress), manifest.Size
            | _ -> raise (InvalidDataException "DirectoryVersion contains an inconsistent content reference."))

    /// Counts distinct declarations to exhaustion, using the existing manifest validator and caller cancellation.
    let internal enumerateDirectoryVersionSizeWith
        validateManifest
        (readPage: CancellationToken -> Task<DirectoryVersionEventValue array * bool>)
        (scope: UsageScope)
        correlationId
        (cancellationToken: CancellationToken)
        =
        task {
            let started = getCurrentInstant ()
            let values = Dictionary<struct (string * string * string), int64>()
            let mutable total = 0L
            let mutable more = true

            while more do
                cancellationToken.ThrowIfCancellationRequested()

                let! rows, hasMore = readPage cancellationToken

                let mutable index = 0

                while index < rows.Length do
                    cancellationToken.ThrowIfCancellationRequested()

                    use entries =
                        (directoryVersionDeclarations validateManifest scope correlationId rows[index])
                            .GetEnumerator()

                    while entries.MoveNext() do
                        cancellationToken.ThrowIfCancellationRequested()

                        let key, size = entries.Current

                        match values.TryGetValue key with
                        | true, previous when previous <> size -> raise (InvalidDataException "Content declarations disagree about logical length.")
                        | true, _ -> ()
                        | false, _ ->
                            total <- Checked.op_Addition total size
                            values.Add(key, size)

                    index <- index + 1

                more <- hasMore

            cancellationToken.ThrowIfCancellationRequested()

            return total, int64 values.Count, started, getCurrentInstant ()
        }

    /// Requires persisted declaration fields while honoring the serializer's omitted Size encoding for zero-length files.
    let internal decodeDirectoryVersionSizeDocument (document: JsonElement) =
        /// Requires fields that carry scope and content declarations on the persisted wire shape.
        let requireFields (names: string list) (element: JsonElement) =
            names
            |> List.iter (fun name ->
                let mutable value = Unchecked.defaultof<JsonElement>

                if
                    element.ValueKind <> JsonValueKind.Object
                    || not (element.TryGetProperty(name, &value))
                then
                    raise (InvalidDataException $"DirectoryVersion source is missing required field '{name}'."))

        requireFields [ "State" ] document
        let state = document.GetProperty "State"

        if state.ValueKind <> JsonValueKind.Array
           || state.GetArrayLength() = 0 then
            raise (InvalidDataException "DirectoryVersion source is missing Created data.")

        let first = state[0]
        requireFields [ "Event" ] first
        requireFields [ "created" ] (first.GetProperty "Event")
        let created = first.GetProperty("Event").GetProperty("created")

        requireFields
            [
                "DirectoryVersionId"
                "OwnerId"
                "OrganizationId"
                "RepositoryId"
                "CreatedAt"
                "Files"
            ]
            created

        let files = created.GetProperty "Files"

        if files.ValueKind <> JsonValueKind.Array then
            raise (InvalidDataException "DirectoryVersion source must contain direct file declarations.")

        files.EnumerateArray()
        |> Seq.iter (fun file ->
            requireFields
                [
                    "RelativePath"
                    "Sha256Hash"
                    "Blake3Hash"
                    "ContentReference"
                ]
                file

            requireFields [ "ReferenceType"; "Manifest" ] (file.GetProperty "ContentReference")
            let mutable size = Unchecked.defaultof<JsonElement>
            let mutable bytes = 0L

            if
                file.TryGetProperty("Size", &size)
                && (size.ValueKind <> JsonValueKind.Number
                    || not (size.TryGetInt64(&bytes)))
            then
                raise (InvalidDataException "DirectoryVersion file Size must be an integer or omitted for zero."))

        try
            JsonSerializer.Deserialize<DirectoryVersionEventValue>(document.GetRawText(), Constants.JsonSerializerOptions)
        with
        | :? JsonException as error -> raise (InvalidDataException("DirectoryVersion source could not be decoded.", error))

    /// Enumerates only the configured repository partition and DirectoryVersion grain without provisioning storage.
    let internal readDirectoryVersionSizeFromContainer (container: Container) validateManifest (scope: UsageScope) correlationId cancellationToken =
        task {
            let query =
                QueryDefinition("SELECT c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey")
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.DirectoryVersion)
                    .WithParameter("@partitionKey", string scope.RepositoryId)

            let options = QueryRequestOptions(MaxItemCount = 256)
            use iterator = container.GetItemQueryIterator<JsonElement>(query, requestOptions = options)

            return!
                enumerateDirectoryVersionSizeWith
                    validateManifest
                    (fun token ->
                        task {
                            let! page = iterator.ReadNextAsync token

                            return
                                page.Resource
                                |> Seq.map decodeDirectoryVersionSizeDocument
                                |> Seq.toArray,
                                iterator.HasMoreResults
                        })
                    scope
                    correlationId
                    cancellationToken
        }

    /// Selects the configured actor storage provider before acquiring its container for a declaration scan.
    let internal readDirectoryVersionSizeWith provider getContainer validateManifest scope correlationId (cancellationToken: CancellationToken) =
        task {
            match provider with
            | AzureCosmosDb ->
                cancellationToken.ThrowIfCancellationRequested()
                return! readDirectoryVersionSizeFromContainer (getContainer ()) validateManifest scope correlationId cancellationToken
            | MongoDB
            | Unknown -> return raise (NotSupportedException "DirectoryVersion size diagnosis is not supported by the configured actor state storage provider.")
        }

    /// Reads declarations through Grace's current provider selection and the caller's existing manifest validation.
    let readDirectoryVersionSize validateManifest scope correlationId cancellationToken =
        readDirectoryVersionSizeWith actorStateStorageProvider (fun () -> cosmosContainer) validateManifest scope correlationId cancellationToken

    /// Preserves explicit null options while rejecting missing declaration fields on the current persisted wire shape.
    let internal decodeTextContentSizeDocument (document: JsonElement) =
        /// Requires fields whose absence could hide a scope or retained reference.
        let requireFields (names: string list) (element: JsonElement) =
            names
            |> List.iter (fun name ->
                let mutable value = Unchecked.defaultof<JsonElement>

                if
                    element.ValueKind <> JsonValueKind.Object
                    || not (element.TryGetProperty(name, &value))
                then
                    raise (InvalidDataException $"WorkItem source is missing required field '{name}'."))

        /// Checks the actual description encoding, where a clear retains its identity and writes TextContent as null.
        let requireDescription allowNull (description: JsonElement) =
            if description.ValueKind = JsonValueKind.Null then
                if not allowNull then
                    raise (InvalidDataException "WorkItem description event is missing its description.")
            else
                requireFields [ "DescriptionId"; "TextContent" ] description
                let content = description.GetProperty "TextContent"

                if content.ValueKind <> JsonValueKind.Null then
                    requireFields
                        [
                            "TextContentId"
                            "Blake3Hash"
                            "Utf8ByteLength"
                        ]
                        content

        requireFields [ "State" ] document
        let state = document.GetProperty "State"

        if state.ValueKind <> JsonValueKind.Array
           || state.GetArrayLength() = 0 then
            raise (InvalidDataException "WorkItem source is missing Created data.")

        state.EnumerateArray()
        |> Seq.iter (fun item ->
            requireFields [ "Event" ] item
            let event = item.GetProperty "Event"

            if event.ValueKind <> JsonValueKind.Object then
                raise (InvalidDataException "WorkItem event must identify its case.")

            let mutable payload = Unchecked.defaultof<JsonElement>

            if event.TryGetProperty("created", &payload) then
                requireFields
                    [
                        "workItemId"
                        "ownerId"
                        "organizationId"
                        "repositoryId"
                        "description"
                    ]
                    payload

                requireDescription true (payload.GetProperty "description")
            elif
                event.TryGetProperty("descriptionSet", &payload)
                || event.TryGetProperty("descriptionCleared", &payload)
            then
                requireDescription false payload)

        try
            JsonSerializer.Deserialize<Grace.Types.WorkItem.WorkItemEvent array>(state.GetRawText(), Grace.Shared.Constants.JsonSerializerOptions)
        with
        | :? JsonException as error -> raise (InvalidDataException("WorkItem source could not be decoded.", error))

    /// Validates the document's Created authority and returns all retained description references, including superseded content.
    let private textContentDeclarations (scope: UsageScope) (events: Grace.Types.WorkItem.WorkItemEvent array) =
        if isNull events || events.Length = 0 then
            raise (InvalidDataException "WorkItem source is missing Created data.")

        let mutable createdCount = 0

        events
        |> Array.iter (fun event ->
            match event.Event with
            | Grace.Types.WorkItem.WorkItemEventType.Created _ -> createdCount <- createdCount + 1
            | _ -> ())

        if createdCount <> 1 then
            raise (InvalidDataException "WorkItem source must contain exactly one Created event.")

        match events[0].Event with
        | Grace.Types.WorkItem.WorkItemEventType.Created (workItemId, _, ownerId, organizationId, repositoryId, _, _) when
            workItemId <> Guid.Empty
            && ownerId = scope.OwnerId
            && organizationId = scope.OrganizationId
            && repositoryId = scope.RepositoryId
            ->
            ()
        | _ -> raise (InvalidDataException "WorkItem source must start with Created in the requested scope.")

        events
        |> Seq.choose (fun event ->
            match event.Event with
            | Grace.Types.WorkItem.WorkItemEventType.Created (_, _, _, _, _, _, description) -> description
            | Grace.Types.WorkItem.WorkItemEventType.DescriptionSet description ->
                if
                    isNull (box description)
                    || description.TextContent.IsNone
                then
                    raise (InvalidDataException "A retained description set is missing its TextContent reference.")

                Some description
            | Grace.Types.WorkItem.WorkItemEventType.DescriptionCleared description -> Some description
            | _ -> None)
        |> Seq.map (fun description ->
            if
                isNull (box description)
                || description.DescriptionId = Guid.Empty
            then
                raise (InvalidDataException "WorkItem source contains an invalid description identity.")

            description.TextContent)

    /// Produces a quantity only after every scoped event page is exhausted; cancellation discards the attempt.
    let internal enumerateTextContentSizeWith
        (readPage: CancellationToken -> Task<Grace.Types.WorkItem.WorkItemEvent array array * bool>)
        (scope: UsageScope)
        (cancellationToken: CancellationToken)
        =
        task {
            let started = getCurrentInstant ()
            let distinct = Dictionary<Guid, Grace.Types.TextContent.TextContent>()
            let mutable total = 0L
            let mutable more = true

            while more do
                cancellationToken.ThrowIfCancellationRequested()

                let! rows, hasMore = readPage cancellationToken
                let mutable index = 0

                while index < rows.Length do
                    cancellationToken.ThrowIfCancellationRequested()

                    use entries =
                        (textContentDeclarations scope rows[index])
                            .GetEnumerator()

                    while entries.MoveNext() do
                        cancellationToken.ThrowIfCancellationRequested()

                        match entries.Current with
                        | None -> ()
                        | Some content ->
                            if
                                isNull (box content)
                                || content.TextContentId = Guid.Empty
                                || content.Utf8ByteLength <= 0L
                                || not (ContentAddress.isValidAddress content.Blake3Hash)
                            then
                                raise (InvalidDataException "WorkItem source contains an invalid TextContent declaration.")

                            match distinct.TryGetValue content.TextContentId with
                            | true, previous when previous <> content ->
                                raise (InvalidDataException "TextContent declarations disagree about one immutable identity.")
                            | true, _ -> ()
                            | false, _ ->
                                total <- Checked.op_Addition total content.Utf8ByteLength
                                distinct.Add(content.TextContentId, content)

                    index <- index + 1

                more <- hasMore

            cancellationToken.ThrowIfCancellationRequested()

            return total, int64 distinct.Count, started, getCurrentInstant ()
        }

    /// Reads the configured WorkItem partition without provisioning storage, reading blobs or materializing content.
    let internal readTextContentSizeFromContainer (container: Container) (scope: UsageScope) cancellationToken =
        task {
            let query =
                QueryDefinition("SELECT c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey")
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.WorkItem)
                    .WithParameter("@partitionKey", string scope.RepositoryId)

            let options = QueryRequestOptions(MaxItemCount = 256)
            use iterator = container.GetItemQueryIterator<JsonElement>(query, requestOptions = options)

            return!
                enumerateTextContentSizeWith
                    (fun token ->
                        task {
                            let! page = iterator.ReadNextAsync token

                            return
                                page.Resource
                                |> Seq.map decodeTextContentSizeDocument
                                |> Seq.toArray,
                                iterator.HasMoreResults
                        })
                    scope
                    cancellationToken
        }

    /// Selects actor storage before acquiring a container for retained TextContent declarations.
    let internal readTextContentSizeWith provider getContainer scope (cancellationToken: CancellationToken) =
        task {
            match provider with
            | AzureCosmosDb ->
                cancellationToken.ThrowIfCancellationRequested()
                return! readTextContentSizeFromContainer (getContainer ()) scope cancellationToken
            | MongoDB
            | Unknown -> return raise (NotSupportedException "TextContent size diagnosis is not supported by the configured actor state storage provider.")
        }

    /// Reads retained declarations through the configured actor storage provider until exhaustion, cancellation or failure.
    let readTextContentSize scope cancellationToken = readTextContentSizeWith actorStateStorageProvider (fun () -> cosmosContainer) scope cancellationToken

    /// Requires current snapshot fields that determine declaration quantity and immutable source identity.
    let internal decodeArtifactSizeDocument (document: JsonElement) =
        /// Checks field presence before typed deserialization can apply defaults.
        let require (name: string) (element: JsonElement) =
            let mutable value = Unchecked.defaultof<JsonElement>

            if
                element.ValueKind <> JsonValueKind.Object
                || not (element.TryGetProperty(name, &value))
            then
                raise (InvalidDataException "Artifact source is missing a required field.")

            value

        let state = require "State" document

        if state.ValueKind <> JsonValueKind.Array then
            raise (InvalidDataException "Artifact State must be an array.")

        for snapshot in state.EnumerateArray() do
            for name in
                [
                    "ArtifactId"
                    "OwnerId"
                    "OrganizationId"
                    "RepositoryId"
                ] do
                let value = require name snapshot
                let mutable id = Guid.Empty

                if value.ValueKind <> JsonValueKind.String
                   || not (value.TryGetGuid(&id))
                   || id = Guid.Empty then
                    raise (InvalidDataException "Artifact source identity is invalid.")

            for name in [ "Size"; "CreatedAtUnixTimeTicks" ] do
                let value = require name snapshot
                let mutable number = 0L

                if value.ValueKind <> JsonValueKind.Number
                   || not (value.TryGetInt64(&number))
                   || (name = "Size" && number < 0L) then
                    raise (InvalidDataException "Artifact declaration is invalid.")

            for name in [ "Event"; "BlobPath" ] do
                let value = require name snapshot

                if
                    value.ValueKind <> JsonValueKind.String
                    || String.IsNullOrWhiteSpace(value.GetString())
                then
                    raise (InvalidDataException "Artifact source identity is invalid.")

        try
            JsonSerializer.Deserialize<Grace.Types.Artifact.ArtifactEvent array>(state.GetRawText(), Constants.JsonSerializerOptions)
        with
        | :? JsonException as error -> raise (InvalidDataException("Artifact source could not be decoded.", error))

    /// Projects one surviving stream and rejects a change of identity or scope inside it.
    let internal projectArtifactSize (scope: UsageScope) (events: Grace.Types.Artifact.ArtifactEvent array) =
        if isNull events then raise (InvalidDataException "Artifact State is missing.")

        if events.Length = 0 then
            None
        else
            let first = events[0]

            if first.Event
               <> Grace.Types.Artifact.ArtifactEventNames.Created then
                raise (InvalidDataException "Artifact stream must start with Created.")

            let mutable projected = Grace.Types.Artifact.ArtifactMetadata.Default

            for index in 0 .. events.Length - 1 do
                let snapshot = events[index]

                if snapshot.ArtifactId = Guid.Empty
                   || snapshot.ArtifactId <> first.ArtifactId
                   || snapshot.OwnerId <> scope.OwnerId
                   || snapshot.OrganizationId <> scope.OrganizationId
                   || snapshot.RepositoryId <> scope.RepositoryId
                   || snapshot.BlobPath <> first.BlobPath
                   || snapshot.CreatedAtUnixTimeTicks
                      <> first.CreatedAtUnixTimeTicks
                   || snapshot.Size < 0L then
                    raise (InvalidDataException "Artifact stream identity or scope conflicts.")

                if
                    not
                        (
                            List.contains
                                snapshot.Event
                                [
                                    Grace.Types.Artifact.ArtifactEventNames.Created
                                    Grace.Types.Artifact.ArtifactEventNames.LogicalDeleted
                                    Grace.Types.Artifact.ArtifactEventNames.Undeleted
                                    Grace.Types.Artifact.ArtifactEventNames.BlobDeleted
                                    Grace.Types.Artifact.ArtifactEventNames.WorkItemLinkRemoved
                                ]
                        )
                    || (index > 0
                        && snapshot.Event = Grace.Types.Artifact.ArtifactEventNames.Created)
                then
                    raise (InvalidDataException "Artifact event order is invalid.")

                try
                    projected <- Grace.Types.Artifact.ArtifactMetadata.UpdateDto snapshot projected
                with
                | :? ArgumentException as error -> raise (InvalidDataException("Artifact snapshot contains an invalid metadata value.", error))

            Some projected

    /// Reads to exhaustion and returns no partial quantity when a provider or cancellation fails.
    let internal enumerateArtifactSizeWith
        (readPage: CancellationToken -> Task<Grace.Types.Artifact.ArtifactEvent array array * bool>)
        (scope: UsageScope)
        (token: CancellationToken)
        =
        task {
            let started = getCurrentInstant ()
            let distinct = Dictionary<Guid, Grace.Types.Artifact.ArtifactMetadata>()
            let mutable total = 0L
            let mutable more = true

            while more do
                token.ThrowIfCancellationRequested()

                let! rows, hasMore = readPage token
                token.ThrowIfCancellationRequested()

                for row in rows do
                    token.ThrowIfCancellationRequested()

                    match projectArtifactSize scope row with
                    | None -> ()
                    | Some artifact ->
                        match distinct.TryGetValue artifact.ArtifactId with
                        | true, previous ->
                            if previous.Size <> artifact.Size
                               || previous.BlobPath <> artifact.BlobPath
                               || previous.CreatedAt <> artifact.CreatedAt then
                                raise (InvalidDataException "Repeated Artifact identity conflicts.")
                        | _ ->
                            total <- Checked.op_Addition total artifact.Size
                            distinct.Add(artifact.ArtifactId, artifact)

                more <- hasMore

            token.ThrowIfCancellationRequested()

            return total, int64 distinct.Count, started, getCurrentInstant ()
        }

    /// Recognizes the item the Orleans Cosmos provider keeps after `ClearStateAsync`: no `State` property, and exactly the
    /// identity the provider writes for that Artifact. The query has already matched both partition values.
    /// `providerDocumentId` returns the provider's own document id for an Artifact.
    let private isClearedArtifactDocument (providerDocumentId: ArtifactId -> string) (document: JsonElement) =
        /// Requires one top-level string to equal the provider's value exactly.
        let matches (name: string) (expected: string) =
            let mutable value = Unchecked.defaultof<JsonElement>

            document.TryGetProperty(name, &value)
            && value.ValueKind = JsonValueKind.String
            && String.Equals(value.GetString(), expected, StringComparison.Ordinal)

        let mutable value = Unchecked.defaultof<JsonElement>
        let mutable artifactId = Guid.Empty

        document.ValueKind = JsonValueKind.Object
        && not (document.TryGetProperty("State", &value))
        && document.TryGetProperty("PartitionKey3", &value)
        && value.ValueKind = JsonValueKind.String
        && Guid.TryParse(value.GetString(), &artifactId)
        && artifactId <> Guid.Empty
        && matches "PartitionKey3" (artifactId.ToString "N")
        && matches "GrainType" Grace.Actors.Constants.StateName.Artifact
        && matches "id" (providerDocumentId artifactId)

    /// Queries every Artifact document in the existing repository partition. Records that cleanup cleared hold no events;
    /// the selected identity tells them from items that are missing their `State`.
    let internal readArtifactSizeFromContainer (container: Container) providerDocumentId (scope: UsageScope) cancellationToken =
        task {
            let query =
                QueryDefinition(
                    "SELECT c.id, c.GrainType, c.PartitionKey3, c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey"
                )
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.Artifact)
                    .WithParameter("@partitionKey", string scope.RepositoryId)

            let options = QueryRequestOptions(MaxItemCount = 256)
            use iterator = container.GetItemQueryIterator<JsonElement>(query, requestOptions = options)

            return!
                enumerateArtifactSizeWith
                    (fun token ->
                        task {
                            let! page = iterator.ReadNextAsync token
                            token.ThrowIfCancellationRequested()

                            return
                                page.Resource
                                |> Seq.map (fun document ->
                                    if isClearedArtifactDocument providerDocumentId document then
                                        Array.empty
                                    else
                                        decodeArtifactSizeDocument document)
                                |> Seq.toArray,
                                iterator.HasMoreResults
                        })
                    scope
                    cancellationToken
        }

    /// Selects actor storage before acquiring a container for retained Artifact declarations.
    let internal readArtifactSizeWith provider getContainer providerDocumentId scope (cancellationToken: CancellationToken) =
        task {
            match provider with
            | AzureCosmosDb ->
                cancellationToken.ThrowIfCancellationRequested()
                return! readArtifactSizeFromContainer (getContainer ()) providerDocumentId scope cancellationToken
            | MongoDB
            | Unknown -> return raise (NotSupportedException "Artifact size diagnosis is not supported by the configured actor state storage provider.")
        }

    /// Reads retained Artifact declarations through the configured provider until exhaustion, cancellation or failure.
    let readArtifactSize providerDocumentId scope cancellationToken =
        readArtifactSizeWith actorStateStorageProvider (fun () -> cosmosContainer) providerDocumentId scope cancellationToken

    /// Returns root directory version by directory version id data from Services storage or actor state.
    let internal getRootDirectoryVersionByDirectoryVersionId (repositoryId: RepositoryId) (directoryVersionId: DirectoryVersionId) correlationId =
        task {
            let mutable directoryVersion = DirectoryVersion.Default

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT TOP 1 c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.DirectoryVersionId, @directoryVersionId, true)
                                AND (
                                    STRINGEQUALS(c.State[0].Event.created.RelativePath, @rootRelativePath, true)
                                    OR STRINGEQUALS(c.State[0].Event.created.RelativePath, @slashRootRelativePath, true)
                                )
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Event.created.CreatedAt DESC
                            """
                        )
                            .WithParameter("@directoryVersionId", $"{directoryVersionId}")
                            .WithParameter("@rootRelativePath", Constants.RootDirectoryPath)
                            .WithParameter("@slashRootRelativePath", RelativePath "/")
                            .WithParameter("@grainType", StateName.DirectoryVersion)
                            .WithParameter("@partitionKey", repositoryId)

                    let iterator = cosmosContainer.GetItemQueryIterator<DirectoryVersionEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                    while iterator.HasMoreResults
                          && directoryVersion.DirectoryVersionId = DirectoryVersionId.Empty do
                        let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                        indexMetrics.Append($"{results.IndexMetrics}, ")
                        |> ignore

                        requestCharge.Append($"{results.RequestCharge:F3}, ")
                        |> ignore

                        let eventsForAllDirectories = results.Resource |> Seq.toArray
                        let mutable index = 0

                        while index < eventsForAllDirectories.Length
                              && directoryVersion.DirectoryVersionId = DirectoryVersionId.Empty do
                            let directoryVersionDto =
                                eventsForAllDirectories[index].State
                                |> Array.fold
                                    (fun directoryVersionDto directoryEvent ->
                                        directoryVersionDto
                                        |> DirectoryVersionDto.UpdateDto directoryEvent)
                                    DirectoryVersionDto.Default

                            directoryVersion <- directoryVersionDto.DirectoryVersion
                            index <- index + 1

                    if (indexMetrics.Length >= 2)
                       && (requestCharge.Length >= 2)
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            if directoryVersion.DirectoryVersionId
               <> DirectoryVersionId.Empty then
                return Some directoryVersion
            else
                return None
        }

    /// Projects persisted reference events without modifying their hash contract.
    let internal projectReferenceEvents referenceEvents =
        task {
            return
                referenceEvents
                |> Array.fold (fun current referenceEvent -> current |> ReferenceDto.UpdateDto referenceEvent) ReferenceDto.Default
        }

    /// Reads one query's results a page at a time; production wraps a Cosmos FeedIterator, and tests supply pages directly.
    type internal ReferencePageSource =
        {
            /// Reports whether another page remains.
            HasMoreResults: unit -> bool
            /// Reads and projects the next page.
            ReadNextAsync: unit -> Task<ReferenceDto array>
        }

    /// Wraps a Cosmos Reference query iterator, projecting each page and recording its metrics.
    let internal referencePageSource (iterator: FeedIterator<ReferenceEventValue>) (readPage: unit -> Task<FeedResponse<ReferenceEventValue>>) =
        {
            HasMoreResults = fun () -> iterator.HasMoreResults
            ReadNextAsync =
                fun () ->
                    task {
                        let! results = readPage ()
                        let rows = results.Resource |> Seq.toArray
                        let references = Array.zeroCreate<ReferenceDto> rows.Length

                        for index in 0 .. rows.Length - 1 do
                            let! referenceDto = projectReferenceEvents rows[index].State
                            references[index] <- referenceDto

                        return references
                    }
        }

    /// Opens a Reference query in Cosmos as a page source; readPage reads one page and records the reader's metrics.
    let internal openReferenceQuery
        (repositoryId: RepositoryId)
        (readPage: FeedIterator<ReferenceEventValue> -> Task<FeedResponse<ReferenceEventValue>>)
        (queryDefinition: QueryDefinition)
        =
        let iterator =
            cosmosContainer.GetItemQueryIterator<ReferenceEventValue>(
                queryDefinition,
                requestOptions = routeToRepositoryPartition queryRequestOptions repositoryId
            )

        referencePageSource iterator (fun () -> readPage iterator)

    /// Opens a newest-first Reference query for a reader that stops once it has its answer. The first page is small. If the
    /// reader needs more, for example past a long run of deleted Saves, the query continues from the first page's
    /// continuation token at the default page size, so a long run doesn't cost one request for every ten rows.
    let internal openLatestReferenceQuery
        (repositoryId: RepositoryId)
        (readPage: FeedIterator<ReferenceEventValue> -> Task<FeedResponse<ReferenceEventValue>>)
        (queryDefinition: QueryDefinition)
        =
        let iterator =
            ref (
                cosmosContainer.GetItemQueryIterator<ReferenceEventValue>(
                    queryDefinition,
                    requestOptions = routeToRepositoryPartition latestReferenceFirstPageOptions repositoryId
                )
            )

        let isFirstPage = ref true
        let firstPageToken = ref String.Empty

        /// Reads the next page, reopening the query at the default page size before the second one.
        let readNextPage () =
            task {
                if isFirstPage.Value then
                    let! results = readPage iterator.Value
                    isFirstPage.Value <- false
                    firstPageToken.Value <- results.ContinuationToken
                    return results
                else
                    if not (String.IsNullOrEmpty firstPageToken.Value) then
                        iterator.Value <-
                            cosmosContainer.GetItemQueryIterator<ReferenceEventValue>(
                                queryDefinition,
                                continuationToken = firstPageToken.Value,
                                requestOptions = routeToRepositoryPartition queryRequestOptions repositoryId
                            )

                        firstPageToken.Value <- String.Empty

                    return! readPage iterator.Value
            }

        { referencePageSource iterator.Value readNextPage with HasMoreResults = fun () -> iterator.Value.HasMoreResults }

    /// Reads every page a source has, so a boundary second is never cut short by page size.
    let internal readAllReferencePagesAsync (source: ReferencePageSource) =
        task {
            let references = List<ReferenceDto>()

            while source.HasMoreResults() do
                let! page = source.ReadNextAsync()
                references.AddRange(page)

            return references.ToArray()
        }

    /// The whole second a Reference was created in; stored timestamp text orders chronologically between different seconds.
    let internal recordedSecond (referenceDto: ReferenceDto) = referenceDto.CreatedAt.ToUnixTimeSeconds()

    /// Formats a whole second exactly as the first 19 characters of the stored Metadata.Timestamp text.
    let internal recordedSecondPrefix (unixSeconds: int64) =
        NodaTime
            .Text
            .InstantPattern
            .CreateWithInvariantCulture("uuuu'-'MM'-'dd'T'HH':'mm':'ss")
            .Format(Instant.FromUnixTimeSeconds(unixSeconds))

    /// Reports whether one Reference is newer than another, breaking exact recorded-time ties by ReferenceId.
    let internal isNewerReference (candidate: ReferenceDto) (current: ReferenceDto) =
        candidate.CreatedAt > current.CreatedAt
        || (candidate.CreatedAt = current.CreatedAt
            && candidate.ReferenceId > current.ReferenceId)

    /// Orders References newest first by recorded creation time, breaking exact ties by ReferenceId so results are deterministic.
    let internal sortNewestFirst (references: ReferenceDto seq) =
        references
            .OrderByDescending(fun referenceDto -> referenceDto.CreatedAt)
            .ThenByDescending(fun referenceDto -> referenceDto.ReferenceId)
            .ToArray()

    /// Selects the newest maxCount References for a bounded reader, then keeps the ones the reader returns, oldest first.
    ///
    /// The top source is TOP @maxCount ORDER BY the stored timestamp text DESC. Cosmos orders that text chronologically between
    /// different seconds, but not always within one second: NodaTime trims trailing fractional zeros, so a value whose text is
    /// a prefix of a later value's sorts after it. The top rows therefore hold every matching Reference from seconds newer than
    /// the oldest second they reach (the boundary second), but may hold the wrong ones from the boundary second itself. When the
    /// top read is full, the boundary source reads every matching Reference in that second, across all its pages, and the newest
    /// maxCount are chosen from the top rows and boundary rows together.
    let internal selectNewestReferencesAsync
        (maxCount: int)
        (keep: ReferenceDto -> bool)
        (topSource: ReferencePageSource)
        (boundarySource: string -> ReferencePageSource)
        =
        task {
            let! top = readAllReferencePagesAsync topSource

            let! selected =
                if maxCount <= 0 || top.Length < maxCount then
                    // Fewer rows than the limit means the top read already returned every match.
                    Task.FromResult top
                else
                    task {
                        let boundarySecond = top |> Array.map recordedSecond |> Array.min
                        let! boundary = readAllReferencePagesAsync (boundarySource (recordedSecondPrefix boundarySecond))

                        // The boundary read only adds rows: every top row stays a candidate, so a row the boundary read no
                        // longer returns (for example, physically deleted in between) still fills the limit as it would have
                        // in a single read. Boundary rows come first so a Reference read by both keeps its later-read state.
                        return
                            Seq.append boundary top
                            |> Seq.distinctBy (fun referenceDto -> referenceDto.ReferenceId)
                            |> sortNewestFirst
                            |> Array.truncate maxCount
                    }

            // Callers receive the selected References oldest first, as they always have.
            return
                selected
                    .Where(keep)
                    .OrderBy(fun referenceDto -> referenceDto.CreatedAt)
                    .ThenBy(fun referenceDto -> referenceDto.ReferenceId)
                    .ToArray()
        }

    /// Finds the newest Reference that qualifies, reading a source ordered by the stored timestamp text DESC.
    ///
    /// The first qualifying row fixes the boundary second. Rows from that second can be out of order in the text, so reading
    /// continues through every page until a row from an older second (or the end) shows the boundary second is exhausted.
    /// Pages are read only while no qualifying row has been found or the boundary second may continue, and qualifies runs
    /// only for a row that would be newer than the current answer.
    let internal findNewestQualifyingReferenceWithAsync (qualifies: ReferenceDto -> Task<bool>) (source: ReferencePageSource) =
        task {
            let mutable newest: ReferenceDto option = None
            let mutable boundarySecond = Int64.MaxValue
            let mutable finished = false

            while not finished && source.HasMoreResults() do
                let! page = source.ReadNextAsync()
                let mutable index = 0

                while not finished && index < page.Length do
                    let referenceDto = page[index]

                    if newest.IsSome
                       && recordedSecond referenceDto < boundarySecond then
                        finished <- true
                    else
                        let couldBeNewest =
                            match newest with
                            | Some current -> isNewerReference referenceDto current
                            | None -> true

                        if couldBeNewest then
                            let! qualified = qualifies referenceDto

                            if qualified then
                                newest <- Some referenceDto
                                boundarySecond <- min boundarySecond (recordedSecond referenceDto)

                    index <- index + 1

            return newest
        }

    /// Finds the newest Reference that passes a synchronous rule; see findNewestQualifyingReferenceWithAsync.
    let internal findNewestQualifyingReferenceAsync (qualifies: ReferenceDto -> bool) (source: ReferencePageSource) =
        findNewestQualifyingReferenceWithAsync (fun referenceDto -> Task.FromResult(qualifies referenceDto)) source

    /// Finds the newest qualifying Reference of each given type in one source of mixed types, ordered by the stored
    /// timestamp text DESC. Each type follows findNewestQualifyingReferenceWithAsync's rule: its first qualifying row fixes
    /// its boundary second, and the type is settled once a row from an older second shows that second is exhausted.
    /// Pages are read only while some type is unsettled, so a type with no qualifying row reads the source to its end.
    let internal findNewestQualifyingReferenceOfEachTypeAsync
        (qualifies: ReferenceDto -> bool)
        (referenceTypes: ReferenceType array)
        (source: ReferencePageSource)
        =
        task {
            let newest = Dictionary<ReferenceType, ReferenceDto>()
            let boundarySeconds = Dictionary<ReferenceType, int64>()

            let isSettled rowSecond referenceType =
                match boundarySeconds.TryGetValue referenceType with
                | true, boundarySecond -> rowSecond < boundarySecond
                | false, _ -> false

            let mutable finished = referenceTypes.Length = 0

            while not finished && source.HasMoreResults() do
                let! page = source.ReadNextAsync()
                let mutable index = 0

                while not finished && index < page.Length do
                    let referenceDto = page[index]
                    let rowSecond = recordedSecond referenceDto

                    if
                        referenceTypes
                        |> Array.forall (isSettled rowSecond)
                    then
                        finished <- true
                    elif
                        referenceTypes
                        |> Array.contains referenceDto.ReferenceType
                        && not (isSettled rowSecond referenceDto.ReferenceType)
                    then
                        let couldBeNewest =
                            match newest.TryGetValue referenceDto.ReferenceType with
                            | true, current -> isNewerReference referenceDto current
                            | false, _ -> true

                        if couldBeNewest && qualifies referenceDto then
                            newest[referenceDto.ReferenceType] <- referenceDto

                            boundarySeconds[referenceDto.ReferenceType] <- match boundarySeconds.TryGetValue referenceDto.ReferenceType with
                                                                           | true, boundarySecond -> min boundarySecond rowSecond
                                                                           | false, _ -> rowSecond

                    index <- index + 1

            return newest :> IReadOnlyDictionary<ReferenceType, ReferenceDto>
        }

    /// Finds the newest qualifying Reference of each given type in a source that ends after its newest maxCount rows, and
    /// returns the types those rows don't settle. Fewer rows than maxCount are every row there is, so they settle every
    /// type, including one with no qualifying row. Otherwise a type is settled only by a Reference from a later second than
    /// the oldest row: the limit may have cut that second short, and an older Reference of a type not found may exist.
    let internal findNewestReferenceOfEachTypeWithinLimitAsync
        (maxCount: int)
        (qualifies: ReferenceDto -> bool)
        (referenceTypes: ReferenceType array)
        (source: ReferencePageSource)
        =
        task {
            let! rows = readAllReferencePagesAsync source
            let unread = ref (rows.Length > 0)

            let rowsRead =
                {
                    HasMoreResults = fun () -> unread.Value
                    ReadNextAsync =
                        fun () ->
                            unread.Value <- false
                            Task.FromResult rows
                }

            let! newest = findNewestQualifyingReferenceOfEachTypeAsync qualifies referenceTypes rowsRead

            if rows.Length < maxCount then
                return newest, Array.empty
            else
                let oldestSecond = rows |> Array.map recordedSecond |> Array.min

                let settled =
                    newest
                    |> Seq.filter (fun (KeyValue (_, referenceDto)) -> recordedSecond referenceDto > oldestSecond)
                    |> Dictionary<ReferenceType, ReferenceDto>

                return
                    settled :> IReadOnlyDictionary<ReferenceType, ReferenceDto>,
                    referenceTypes
                    |> Array.filter (fun referenceType -> not (settled.ContainsKey referenceType))
        }

    /// Gets a list of references that match a provided SHA-256 hash.
    let getReferencesBySha256Hash (repositoryId: RepositoryId) (branchId: BranchId) (sha256Hash: Sha256Hash) (maxCount: int) =
        task {
            match actorStateStorageProvider with
            | Unknown -> return Array.empty<ReferenceDto>
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                        task {
                            let! results = iterator.ReadNextAsync()

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            return results
                        }

                    let topQuery =
                        QueryDefinition(
                            """
                            SELECT TOP @maxCount c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND STARTSWITH(c.State[0].Event.created.Sha256Hash, @sha256Hash, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Metadata.Timestamp DESC
                            """
                        )
                            .WithParameter("@maxCount", maxCount)
                            .WithParameter("@sha256Hash", sha256Hash)
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)

                    let boundaryQuery (boundarySecond: string) =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND STARTSWITH(c.State[0].Event.created.Sha256Hash, @sha256Hash, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                                AND STARTSWITH(c.State[0].Metadata.Timestamp, @boundarySecond, false)
                            """
                        )
                            .WithParameter("@sha256Hash", sha256Hash)
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)
                            .WithParameter("@boundarySecond", boundarySecond)

                    let! references =
                        selectNewestReferencesAsync maxCount isNotDeletedReference (openReferenceQuery repositoryId readPage topQuery) (fun boundarySecond ->
                            openReferenceQuery repositoryId readPage (boundaryQuery boundarySecond))

                    if (indexMetrics.Length >= 2)
                       && (requestCharge.Length >= 2)
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore

                    return references
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> return Array.empty<ReferenceDto>
        }

    /// Resolves a reference by its SHA-256 hash.
    let getReferenceResolutionBySha256Hash (repositoryId: RepositoryId) (branchId: BranchId) (sha256Hash: Sha256Hash) =
        task {
            let! references = getReferencesBySha256Hash repositoryId branchId sha256Hash maxVersionHashPrefixResolutionMatches
            return resolveScopedVersionHashPrefix sha256Hash (fun (referenceDto: ReferenceDto) -> referenceDto.Sha256Hash) references
        }

    /// Gets a reference by its SHA-256 hash.
    let getReferenceBySha256Hash (repositoryId: RepositoryId) (branchId: BranchId) (sha256Hash: Sha256Hash) =
        task {
            let! resolution = getReferenceResolutionBySha256Hash repositoryId branchId sha256Hash
            return tryGetUniqueVersionHashPrefixMatch resolution
        }

    /// Gets a list of references for a given branch.
    let getReferences (repositoryId: RepositoryId) (branchId: BranchId) (maxCount: int) (correlationId: CorrelationId) =
        task {
            match actorStateStorageProvider with
            | Unknown -> return Array.empty<ReferenceDto>
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                        task {
                            addTiming TimingFlag.BeforeStorageQuery "getReferences" correlationId
                            let! results = iterator.ReadNextAsync()

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            return results
                        }

                    let topQuery =
                        QueryDefinition(
                            """
                            SELECT TOP @maxCount c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Metadata.Timestamp DESC
                            """
                        )
                            .WithParameter("@maxCount", maxCount)
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)

                    let boundaryQuery (boundarySecond: string) =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                                AND STARTSWITH(c.State[0].Metadata.Timestamp, @boundarySecond, false)
                            """
                        )
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)
                            .WithParameter("@boundarySecond", boundarySecond)

                    let! references =
                        selectNewestReferencesAsync
                            maxCount
                            (fun _ -> true)
                            (openReferenceQuery repositoryId readPage topQuery)
                            (fun boundarySecond -> openReferenceQuery repositoryId readPage (boundaryQuery boundarySecond))

                    if indexMetrics.Length >= 2
                       && requestCharge.Length >= 2
                       && Activity.Current <> null then
                        Activity.Current.SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                        |> ignore

                        Activity.Current.SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore

                    return references
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> return Array.empty<ReferenceDto>
        }

    /// Wraps document identifier records exchanged by actor queries or projections.
    type DocumentIdentifier() =
        /// Stores the Orleans grain identifier used by custom storage adapters.
        member val id = String.Empty with get, set
        /// Stores the Orleans grain partition key used to colocate persisted actor state.
        member val PartitionKey = String.Empty with get, set

        member val PartitionKey2 = String.Empty with get, set
        member val PartitionKey3 = String.Empty with get, set

    /// Deletes all documents from CosmosDb.
    ///
    /// **** This method is implemented only in Debug configuration. It is a no-op in Release configuration. ****
    let deleteAllFromCosmosDBThatMatch (queryDefinition: QueryDefinition) =
        task {
#if DEBUG
            let failed = List<string>()

            try
                let itemRequestOptions =
                    ItemRequestOptions(AddRequestHeaders = fun headers -> headers.Add(Constants.CorrelationIdHeaderKey, "deleteAllFromCosmosDBThatMatch"))

                let mutable totalRecordsDeleted = 0
                let overallStartTime = getCurrentInstant ()
                let deleteQueryRequestOptions = queryRequestOptions.ShallowCopy() :?> QueryRequestOptions
                deleteQueryRequestOptions.MaxItemCount <- 1000

                logToConsole
                    $"cosmosContainer.Id: {cosmosContainer.Id}; cosmosContainer.Database.Id: {cosmosContainer.Database.Id}; cosmosContainer.Database.Client.Endpoint: {cosmosContainer.Database.Client.Endpoint}."

                let iterator = cosmosContainer.GetItemQueryIterator<DocumentIdentifier>(queryDefinition, requestOptions = deleteQueryRequestOptions)

                while iterator.HasMoreResults do
                    let batchStartTime = getCurrentInstant ()
                    let! batchResults = iterator.ReadNextAsync()
                    let mutable totalRequestCharge = 0L

                    //logToConsole $"In Services.deleteAllFromCosmosDB(): Current batch size: {batchResults.Resource.Count()}."

                    do!
                        Parallel.ForEachAsync(
                            batchResults,
                            (fun document ct ->
                                ValueTask(
                                    task {
                                        use! deleteResponse =
                                            cosmosContainer.DeleteItemStreamAsync(
                                                document.id,
                                                PartitionKeyBuilder()
                                                    .Add(document.PartitionKey)
                                                    .Add(document.PartitionKey2)
                                                    .Add(document.PartitionKey3)
                                                    .Build(),
                                                itemRequestOptions,
                                                ct
                                            )

                                        if deleteResponse.IsSuccessStatusCode then
                                            log.LogInformation(
                                                "Succeeded to delete document {DocumentId}. StatusCode: {statusCode}.",
                                                document.id,
                                                deleteResponse.StatusCode
                                            )
                                        else
                                            lock failed (fun () -> failed.Add(document.id))

                                            log.LogError(
                                                "Failed to delete document {DocumentId}. StatusCode: {statusCode}; Error: {ErrorMessage}.",
                                                document.id,
                                                deleteResponse.StatusCode,
                                                deleteResponse.ErrorMessage
                                            )

                                    }
                                ))
                        )

                //let duration_s = getCurrentInstant().Minus(batchStartTime).TotalSeconds
                //let overall_duration_s = getCurrentInstant().Minus(overallStartTime).TotalSeconds
                //let rps = float (batchResults.Resource.Count()) / duration_s
                //totalRecordsDeleted <- totalRecordsDeleted + batchResults.Resource.Count()
                //let overallRps = float totalRecordsDeleted / overall_duration_s

                //logToConsole
                //    $"In Services.deleteAllFromCosmosDBThatMatch(): batch duration (s): {duration_s:F3}; batch requests/second: {rps:F3}; failed.Count: {failed.Count}; totalRequestCharge: {float totalRequestCharge / 1000.0:F2}; totalRecordsDeleted: {totalRecordsDeleted}; overall duration (m): {overall_duration_s / 60.0:F3}; overall requests/second: {overallRps:F3}."

                return failed
            with
            | ex ->
                failed.Add((ExceptionResponse.Create ex).``exception``)
                return failed
#else
            return List<string>([ "Not implemented" ])
#endif
        }

    /// Deletes all documents from CosmosDB.
    ///
    /// **** This method is implemented only in Debug configuration. It is a no-op in Release configuration. ****
    let deleteAllFromCosmosDb () =
        task {
#if DEBUG
            let queryDefinition = QueryDefinition("""SELECT c.id, c.PartitionKey, c.PartitionKey2, c.PartitionKey3 FROM c""")
            return! deleteAllFromCosmosDBThatMatch queryDefinition
#else
            return List<string>([ "Not implemented" ])
#endif
        }

    /// Deletes all Reminders from CosmosDB.
    ///
    /// **** This method is implemented only in Debug configuration. It is a no-op in Release configuration. ****
    let deleteAllRemindersFromCosmosDb () =
        task {
#if DEBUG
            let queryDefinition =
                QueryDefinition(
                    """SELECT c.id, c.PartitionKey, c.PartitionKey2, c.PartitionKey3 FROM c WHERE c.PartitionKey = @type AND c.PartitionKey2 = @type"""
                )
                    .WithParameter("@type", StateName.Reminder)

            return! deleteAllFromCosmosDBThatMatch queryDefinition
#else
            return List<string>([ "Not implemented" ])
#endif
        }

    /// Gets a list of references of a given ReferenceType for a branch.
    let getReferencesByType (referenceType: ReferenceType) (repositoryId: RepositoryId) (branchId: BranchId) (maxCount: int) (correlationId: CorrelationId) =
        task {
            match actorStateStorageProvider with
            | Unknown -> return Array.empty<ReferenceDto>
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                        task {
                            addTiming TimingFlag.BeforeStorageQuery "getReferencesByType" correlationId
                            let! results = iterator.ReadNextAsync()
                            addTiming TimingFlag.AfterStorageQuery "getReferencesByType" correlationId

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            return results
                        }

                    let topQuery =
                        QueryDefinition(
                            """
                            SELECT TOP @maxCount c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Metadata.Timestamp DESC
                            """
                        )
                            .WithParameter("@maxCount", maxCount)
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@referenceType", getDiscriminatedUnionCaseName referenceType)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)

                    let boundaryQuery (boundarySecond: string) =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                                AND STARTSWITH(c.State[0].Metadata.Timestamp, @boundarySecond, false)
                            """
                        )
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@referenceType", getDiscriminatedUnionCaseName referenceType)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)
                            .WithParameter("@boundarySecond", boundarySecond)

                    let! references =
                        selectNewestReferencesAsync
                            maxCount
                            (fun _ -> true)
                            (openReferenceQuery repositoryId readPage topQuery)
                            (fun boundarySecond -> openReferenceQuery repositoryId readPage (boundaryQuery boundarySecond))

                    if indexMetrics.Length >= 2
                       && requestCharge.Length >= 2
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore

                    return references
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> return Array.empty<ReferenceDto>
        }

    let getPromotions = getReferencesByType ReferenceType.Promotion
    let getCommits = getReferencesByType ReferenceType.Commit
    let getCheckpoints = getReferencesByType ReferenceType.Checkpoint
    let getSaves = getReferencesByType ReferenceType.Save

    /// Gets the latest reference for a given ReferenceType in a branch.
    let getLatestReferenceByReferenceTypes (referenceTypes: ReferenceType array) (repositoryId: RepositoryId) (branchId: BranchId) =
        task {
            if referenceTypes.Length = 0 then
                // No type to read: an empty result, and no query. ConcurrentDictionary rejects a zero concurrency level.
                return Dictionary<ReferenceType, ReferenceDto>() :> IReadOnlyDictionary<ReferenceType, ReferenceDto>
            else
                let referenceDtos = ConcurrentDictionary<ReferenceType, ReferenceDto>(referenceTypes.Length, referenceTypes.Length)

                match actorStateStorageProvider with
                | Unknown -> ()
                | AzureCosmosDb ->
                    // Collect per-task metrics in thread-safe bags to avoid concurrent mutation of a single StringBuilder.
                    let indexMetricsBag = ConcurrentBag<string>()
                    let requestChargeBag = ConcurrentBag<string>()

                    try
                        // Run queries in parallel; each task adds metrics to the concurrent bags.
                        do!
                            Parallel.ForEachAsync(
                                referenceTypes,
                                Constants.ParallelOptions,
                                (fun referenceType ct ->
                                    ValueTask(
                                        task {
                                            let queryDefinition =
                                                QueryDefinition(
                                                    """
                                                    SELECT c.State
                                                    FROM c
                                                    WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                                        AND STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType, true)
                                                        AND c.PartitionKey2 = @grainType
                                                        AND c.PartitionKey = @partitionKey
                                                    ORDER BY c.State[0].Metadata.Timestamp DESC
                                                    """
                                                )
                                                    .WithParameter("@branchId", branchId)
                                                    .WithParameter("@referenceType", getDiscriminatedUnionCaseName referenceType)
                                                    .WithParameter("@grainType", StateName.Reference)
                                                    .WithParameter("@partitionKey", repositoryId)

                                            let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                                                task {
                                                    let! results = iterator.ReadNextAsync()
                                                    // Save metrics into concurrent bags (thread-safe).
                                                    indexMetricsBag.Add(results.IndexMetrics)
                                                    requestChargeBag.Add($"{results.RequestCharge:F3}")
                                                    return results
                                                }

                                            let! latestReference =
                                                findNewestQualifyingReferenceAsync
                                                    isNotDeletedReference
                                                    (openLatestReferenceQuery repositoryId readPage queryDefinition)

                                            match latestReference with
                                            | Some referenceDto ->
                                                referenceDtos.TryAdd(referenceType, referenceDto)
                                                |> ignore
                                            | None -> ()
                                        }
                                    ))
                            )

                        // Merge collected metrics after parallel work and set Activity tags.
                        let indexMetricsSb = stringBuilderPool.Get()
                        let requestChargeSb = stringBuilderPool.Get()

                        try
                            for m in indexMetricsBag do
                                indexMetricsSb.Append($"{m}, ") |> ignore

                            for r in requestChargeBag do
                                requestChargeSb.Append($"{r}, ") |> ignore

                            if (indexMetricsSb.Length >= 2)
                               && (requestChargeSb.Length >= 2)
                               && Activity.Current <> null then
                                Activity
                                    .Current
                                    .SetTag("indexMetrics", $"{indexMetricsSb.Remove(indexMetricsSb.Length - 2, 2)}")
                                    .SetTag("requestCharge", $"{requestChargeSb.Remove(requestChargeSb.Length - 2, 2)}")
                                |> ignore
                        finally
                            stringBuilderPool.Return(indexMetricsSb)
                            stringBuilderPool.Return(requestChargeSb)
                    finally
                        ()
                | MongoDB -> ()

                return referenceDtos :> IReadOnlyDictionary<ReferenceType, ReferenceDto>
        }

    /// Gets the newest live Reference of each given type in a branch through one query over all of them, newest first, and
    /// the types the query didn't settle. An empty type list opens no query.
    ///
    /// With a maxCount, the query reads at most that many References, and the caller must read the unsettled types another
    /// way. Without one, it reads pages until each type's newest is settled and leaves none unsettled, so a type with no
    /// live Reference reads every Reference of the given types on the branch.
    let getLatestReferenceOfEachTypeInOneQuery (maxCount: int option) (referenceTypes: ReferenceType array) (repositoryId: RepositoryId) (branchId: BranchId) =
        task {
            match actorStateStorageProvider with
            | AzureCosmosDb when referenceTypes.Length > 0 ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                        task {
                            let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            return results
                        }

                    // Stored ReferenceType casing differs from the case name ("save"), so each type compares case-insensitively.
                    let typeFilter =
                        referenceTypes
                        |> Array.mapi (fun index _ -> $"STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType{index}, true)")
                        |> String.concat " OR "

                    let limit = if maxCount.IsSome then "TOP @maxCount " else String.Empty

                    let scopedDefinition =
                        QueryDefinition(
                            $"""
                            SELECT {limit}c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND ({typeFilter})
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Metadata.Timestamp DESC
                            """
                        )
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)

                    let queryDefinition =
                        referenceTypes
                        |> Array.indexed
                        |> Array.fold
                            (fun (definition: QueryDefinition) (index, referenceType) ->
                                definition.WithParameter($"@referenceType{index}", getDiscriminatedUnionCaseName referenceType))
                            scopedDefinition

                    let! latestReferences =
                        match maxCount with
                        | Some maxCount ->
                            findNewestReferenceOfEachTypeWithinLimitAsync
                                maxCount
                                isNotDeletedReference
                                referenceTypes
                                (openReferenceQuery repositoryId readPage (queryDefinition.WithParameter("@maxCount", maxCount)))
                        | None ->
                            task {
                                let! newest =
                                    findNewestQualifyingReferenceOfEachTypeAsync
                                        isNotDeletedReference
                                        referenceTypes
                                        (openReferenceQuery repositoryId readPage queryDefinition)

                                return newest, Array.empty
                            }

                    if (indexMetrics.Length >= 2)
                       && (requestCharge.Length >= 2)
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore

                    return latestReferences
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | _ -> return (Dictionary<ReferenceType, ReferenceDto>() :> IReadOnlyDictionary<ReferenceType, ReferenceDto>), Array.empty
        }

    /// Gets the latest reference for a given ReferenceType in a branch.
    let getLatestReferenceByType (referenceType: ReferenceType) (repositoryId: RepositoryId) (branchId: BranchId) =
        task {
            match actorStateStorageProvider with
            | Unknown -> return None
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                        task {
                            let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            return results
                        }

                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Metadata.Timestamp DESC
                            """
                        )
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@referenceType", getDiscriminatedUnionCaseName referenceType)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)

                    let! latestReference =
                        findNewestQualifyingReferenceAsync isNotDeletedReference (openLatestReferenceQuery repositoryId readPage queryDefinition)

                    if (indexMetrics.Length >= 2)
                       && (requestCharge.Length >= 2)
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore

                    return latestReference
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> return None
        }

    /// Gets the latest promotion from a branch using a caller-supplied authority predicate.
    let getLatestPromotionByPredicate (repositoryId: RepositoryId) (branchId: BranchId) referenceIsVisible =
        task {
            match actorStateStorageProvider with
            | Unknown -> return None
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                        task {
                            let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            return results
                        }

                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Metadata.Timestamp DESC
                            """
                        )
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@referenceType", getDiscriminatedUnionCaseName ReferenceType.Promotion)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)

                    let! latestPromotion =
                        findNewestQualifyingReferenceAsync
                            (fun referenceDto ->
                                isNotDeletedReference referenceDto
                                && referenceIsVisible referenceDto)
                            (openLatestReferenceQuery repositoryId readPage queryDefinition)

                    if (indexMetrics.Length >= 2)
                       && (requestCharge.Length >= 2)
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore

                    return latestPromotion
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> return None
        }

    /// Gets the latest terminal promotion that can publish branch/base authority.
    let getLatestPromotion (repositoryId: RepositoryId) (branchId: BranchId) =
        getLatestPromotionByPredicate repositoryId branchId terminalPromotionCanPublishBranchAuthority

    /// The most Promotion References findLatestPromotion reads in one page.
    let internal promotionPageSize = 100

    /// Opens a branch's Promotions newest first, in pages of at most promotionPageSize rows from the repository's
    /// partition, and returns what search finds in them; search reads only the pages it needs.
    let internal findLatestPromotion (search: ReferencePageSource -> Task<ReferenceDto option>) (repositoryId: RepositoryId) (branchId: BranchId) =
        task {
            match actorStateStorageProvider with
            | Unknown -> return None
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                        task {
                            let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            return results
                        }

                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                                AND STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Metadata.Timestamp DESC
                            """
                        )
                            .WithParameter("@branchId", branchId)
                            .WithParameter("@referenceType", getDiscriminatedUnionCaseName ReferenceType.Promotion)
                            .WithParameter("@grainType", StateName.Reference)
                            .WithParameter("@partitionKey", repositoryId)

                    let requestOptions = routeToRepositoryPartition (QueryRequestOptions(MaxItemCount = promotionPageSize)) repositoryId
#if DEBUG
                    requestOptions.PopulateIndexMetrics <- true
#endif
                    use iterator = cosmosContainer.GetItemQueryIterator<ReferenceEventValue>(queryDefinition, requestOptions = requestOptions)

                    let! latestPromotion = search (referencePageSource iterator (fun () -> readPage iterator))

                    if (indexMetrics.Length >= 2)
                       && (requestCharge.Length >= 2)
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore

                    return latestPromotion
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> return None
        }

    /// Gets the latest commit from a branch.
    let getLatestCommit = getLatestReferenceByType ReferenceType.Commit

    /// Gets the latest checkpoint from a branch.
    let getLatestCheckpoint = getLatestReferenceByType ReferenceType.Checkpoint

    /// Gets the latest rebase from a branch.
    let getLatestRebase = getLatestReferenceByType ReferenceType.Rebase

    /// Runs one Repository-scoped Reference query and projects every matching Reference's stored events with `project`,
    /// deleted References included, so the caller decides what a deletion means.
    let private queryReferences
        (repositoryId: RepositoryId)
        (project: ReferenceEvent array -> Task<'T>)
        (queryDefinition: QueryDefinition)
        (timingName: string)
        (correlationId: CorrelationId)
        =
        task {
            let references = List<'T>()

            match actorStateStorageProvider with
            | Unknown
            | MongoDB -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let iterator =
                        cosmosContainer.GetItemQueryIterator<ReferenceEventValue>(
                            queryDefinition,
                            requestOptions = routeToRepositoryPartition queryRequestOptions repositoryId
                        )

                    while iterator.HasMoreResults do
                        addTiming TimingFlag.BeforeStorageQuery timingName correlationId
                        let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())
                        addTiming TimingFlag.AfterStorageQuery timingName correlationId

                        indexMetrics.Append($"{results.IndexMetrics}, ")
                        |> ignore

                        requestCharge.Append($"{results.RequestCharge:F3}, ")
                        |> ignore

                        let eventsForAllReferences = results.Resource |> Seq.toArray
                        let mutable index = 0

                        while index < eventsForAllReferences.Length do
                            let! projected = project eventsForAllReferences[index].State
                            references.Add(projected)
                            index <- index + 1

                    if indexMetrics.Length >= 2
                       && requestCharge.Length >= 2
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)

            return references.ToArray()
        }

    /// Runs one Repository-scoped Reference query and projects every matching Reference, deleted ones included, so the
    /// caller decides what a deletion means.
    let private queryReferenceDtos (repositoryId: RepositoryId) (queryDefinition: QueryDefinition) (timingName: string) (correlationId: CorrelationId) =
        queryReferences repositoryId projectReferenceEvents queryDefinition timingName correlationId

    /// Projects one Reference's stored events together with the CorrelationId of the request that created it, read from
    /// its Created event's metadata.
    let internal projectReferenceWithCreatedCorrelationId (referenceEvents: ReferenceEvent array) =
        task {
            let! referenceDto = projectReferenceEvents referenceEvents

            let createdCorrelationId =
                if referenceEvents.Length = 0 then
                    String.Empty
                else
                    referenceEvents[0].Metadata.CorrelationId

            return referenceDto, createdCorrelationId
        }

    /// Gets a branch's References of the given types created at or after `createdAtOrAfter`, an ExtendedIso timestamp
    /// prefix compared as a string the way Cosmos stores it, each with the CorrelationId of the request that created it.
    /// Watch replay passes the cursor's whole second, because NodaTime trims trailing zeros and string order inside one
    /// second can differ from time order. Deleted References are returned; the caller filters them and sorts on the
    /// parsed creation time.
    let getReferencesCreatedAtOrAfter
        (referenceTypes: ReferenceType array)
        (repositoryId: RepositoryId)
        (branchId: BranchId)
        (createdAtOrAfter: string)
        (correlationId: CorrelationId)
        =
        // Stored ReferenceType casing differs from the case name ("save"), so each type compares case-insensitively.
        let typeFilter =
            referenceTypes
            |> Array.mapi (fun index _ -> $"STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType{index}, true)")
            |> String.concat " OR "

        let scopedDefinition =
            QueryDefinition(
                $"""
                SELECT c.State
                FROM c
                WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                    AND ({typeFilter})
                    AND c.State[0].Metadata.Timestamp >= @createdAtOrAfter
                    AND c.PartitionKey2 = @grainType
                    AND c.PartitionKey = @partitionKey
                """
            )
                .WithParameter("@branchId", branchId)
                .WithParameter("@createdAtOrAfter", createdAtOrAfter)
                .WithParameter("@grainType", StateName.Reference)
                .WithParameter("@partitionKey", repositoryId)

        let queryDefinition =
            referenceTypes
            |> Array.indexed
            |> Array.fold
                (fun (definition: QueryDefinition) (index, referenceType) ->
                    definition.WithParameter($"@referenceType{index}", getDiscriminatedUnionCaseName referenceType))
                scopedDefinition

        queryReferences repositoryId projectReferenceWithCreatedCorrelationId queryDefinition "getReferencesCreatedAtOrAfter" correlationId

    /// Gets a branch's References whose root is the given DirectoryVersion, deleted ones included.
    let getReferencesByDirectoryVersionId
        (repositoryId: RepositoryId)
        (branchId: BranchId)
        (directoryVersionId: DirectoryVersionId)
        (correlationId: CorrelationId)
        =
        let queryDefinition =
            QueryDefinition(
                """
                SELECT c.State
                FROM c
                WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                    AND STRINGEQUALS(c.State[0].Event.created.DirectoryId, @directoryVersionId, true)
                    AND c.PartitionKey2 = @grainType
                    AND c.PartitionKey = @partitionKey
                """
            )
                .WithParameter("@branchId", branchId)
                .WithParameter("@directoryVersionId", $"{directoryVersionId}")
                .WithParameter("@grainType", StateName.Reference)
                .WithParameter("@partitionKey", repositoryId)

        queryReferenceDtos repositoryId queryDefinition "getReferencesByDirectoryVersionId" correlationId

    /// Gets a branch's References whose root hashes start with every prefix given, deleted ones included. At least one
    /// prefix must be given; an empty one doesn't filter. A Reference records the hashes of its root DirectoryVersion, which
    /// the Reference actor checks when it creates the Reference and which never change, so this finds every Reference whose
    /// root matches without reading the branch's other References.
    let getReferencesByRootHashPrefix
        (repositoryId: RepositoryId)
        (branchId: BranchId)
        (sha256Hash: Sha256Hash)
        (blake3Hash: Blake3Hash)
        (correlationId: CorrelationId)
        =
        let hashFilters =
            [|
                "Sha256Hash", "@sha256Hash", string sha256Hash
                "Blake3Hash", "@blake3Hash", string blake3Hash
            |]
            |> Array.filter (fun (_, _, prefix) -> not (String.IsNullOrEmpty prefix))

        if hashFilters.Length = 0 then
            invalidArg (nameof sha256Hash) "At least one hash prefix is required."

        let hashFilter =
            hashFilters
            |> Array.map (fun (property, parameter, _) -> $"STARTSWITH(c.State[0].Event.created.{property}, {parameter}, true)")
            |> String.concat " AND "

        let scopedDefinition =
            QueryDefinition(
                $"""
                SELECT c.State
                FROM c
                WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                    AND {hashFilter}
                    AND c.PartitionKey2 = @grainType
                    AND c.PartitionKey = @partitionKey
                """
            )
                .WithParameter("@branchId", branchId)
                .WithParameter("@grainType", StateName.Reference)
                .WithParameter("@partitionKey", repositoryId)

        let queryDefinition =
            hashFilters
            |> Array.fold (fun (definition: QueryDefinition) (_, parameter, prefix) -> definition.WithParameter(parameter, prefix)) scopedDefinition

        queryReferenceDtos repositoryId queryDefinition "getReferencesByRootHashPrefix" correlationId

    /// Counts the storage work one request's DirectoryVersion visibility check does, so the request can log it. The
    /// storage helpers below add their queries, pages, rows and request charge; the server adds its actor reads.
    type DirectoryVersionReachabilityWork() =
        /// DirectoryVersions the walk visited, the requested ones included.
        member val DirectoryVersionsVisited = 0 with get, set
        /// Parent queries run while walking up from the requested DirectoryVersions.
        member val ParentQueries = 0 with get, set
        /// Pages those parent queries read.
        member val ParentPages = 0 with get, set
        /// Parent ids those pages returned.
        member val ParentRows = 0 with get, set
        /// Reference queries run on the walked DirectoryVersions.
        member val ReferenceQueries = 0 with get, set
        /// Pages those Reference queries read.
        member val ReferencePages = 0 with get, set
        /// References those pages returned.
        member val ReferenceRows = 0 with get, set
        /// Hash-prefix candidate queries run.
        member val HashQueries = 0 with get, set
        /// Pages those hash queries read.
        member val HashPages = 0 with get, set
        /// DirectoryVersions those pages returned.
        member val HashRows = 0 with get, set
        /// Branch event reads made to confirm a candidate.
        member val BranchReads = 0 with get, set
        /// Stock Branch projection reads, BranchActor.Get, made to accept a confirmed candidate.
        member val BranchProjectionReads = 0 with get, set
        /// Reference actor reads made to confirm a candidate.
        member val ReferenceReads = 0 with get, set
        /// Request units Cosmos DB reported for the queries above. The emulator charges a flat amount per operation.
        member val RequestCharge = 0.0 with get, set

    /// Selects which References on the walked DirectoryVersions a Reference query returns.
    type ReferenceRootFilter =
        /// Every Reference.
        | AllReferences
        /// Every Reference except those whose stored facts say exactly ContributorOwned and Private, that were never
        /// revealed and whose creator is not the caller. Those are the only References a caller can't observe without
        /// RepositoryAdmin or a Branch-scope role. A fact stored in any other form keeps the Reference, so the filter
        /// only ever returns more rows than it needs, never fewer.
        | ObservableWithoutBranchAuthority of callerUserId: UserId option
        /// References created on one of the Branches.
        | OnBranches of branchIds: BranchId array

    /// Builds a query routed to one Repository-scoped state partition by the two leading key components, which every
    /// Repository-scoped actor document carries.
    let private routeToRepositoryState (repositoryId: RepositoryId) (stateName: string) =
        let routed = queryRequestOptions.ShallowCopy() :?> QueryRequestOptions

        routed.PartitionKey <-
            PartitionKeyBuilder()
                .Add(string repositoryId)
                .Add(stateName)
                .Build()

        routed

    /// Names one query parameter per value, as `@prefix0, @prefix1, ...`, and adds the values to the query.
    let private addListParameters (queryDefinition: QueryDefinition) (prefix: string) (values: string array) =
        values
        |> Array.iteri (fun index value ->
            queryDefinition.WithParameter($"@{prefix}{index}", value)
            |> ignore)

    /// The parameter list text `addListParameters` fills.
    let private parameterList (prefix: string) (count: int) = String.Join(", ", Array.init count (fun index -> $"@{prefix}{index}"))

    /// Reads a query a page at a time, handing each page to `visit` until `visit` returns true or no page remains. It
    /// checks `cancellationToken` before every page and passes it to the read, so an aborted request stops between pages
    /// and mid-read instead of reading on. A failed or cancelled read raises after any earlier page was visited, so a
    /// caller never decides on part of a query. Returns whether `visit` stopped the read.
    let internal readPagesUntilAsync
        (hasMoreResults: unit -> bool)
        (readNextAsync: CancellationToken -> Task<'Page>)
        (visit: 'Page -> Task<bool>)
        (cancellationToken: CancellationToken)
        =
        task {
            let mutable stopped = false

            while not stopped && hasMoreResults () do
                cancellationToken.ThrowIfCancellationRequested()
                let! page = readNextAsync cancellationToken
                let! visited = visit page
                stopped <- visited

            return stopped
        }

    /// Reads one Cosmos DB page under the default retry policy, which stops retrying once `cancellationToken` is
    /// cancelled.
    let private readCosmosPageAsync (iterator: FeedIterator<'T>) (cancellationToken: CancellationToken) =
        DefaultAsyncRetryPolicy.ExecuteAsync((fun token -> iterator.ReadNextAsync(token)), cancellationToken)

    /// Lists the DirectoryVersions whose Directories name any of `childIds`: the exact parent edges that
    /// GetRecursiveDirectoryVersions follows downward. It reads every page. A failed or cancelled page raises, so no
    /// caller decides on part of the parents.
    let readParentDirectoryVersionIds
        (repositoryId: RepositoryId)
        (childIds: DirectoryVersionId array)
        (work: DirectoryVersionReachabilityWork)
        (correlationId: CorrelationId)
        (cancellationToken: CancellationToken)
        =
        task {
            match actorStateStorageProvider with
            | AzureCosmosDb ->
                let arms =
                    childIds
                    |> Array.mapi (fun index _ -> $"ARRAY_CONTAINS(c.State[0].Event.created.Directories, @child{index})")
                    |> String.concat " OR "

                let queryDefinition =
                    QueryDefinition(
                        $"""
                        SELECT VALUE c.State[0].Event.created.DirectoryVersionId
                        FROM c
                        WHERE c.PartitionKey = @partitionKey
                            AND c.PartitionKey2 = @grainType
                            AND ({arms})
                        """
                    )
                        .WithParameter("@partitionKey", repositoryId)
                        .WithParameter("@grainType", StateName.DirectoryVersion)

                addListParameters queryDefinition "child" (childIds |> Array.map string)
                work.ParentQueries <- work.ParentQueries + 1
                let parents = List<DirectoryVersionId>()

                use iterator =
                    cosmosContainer.GetItemQueryIterator<string>(
                        queryDefinition,
                        requestOptions = routeToRepositoryState repositoryId StateName.DirectoryVersion
                    )

                let visit (page: FeedResponse<string>) =
                    work.ParentPages <- work.ParentPages + 1
                    work.ParentRows <- work.ParentRows + page.Count
                    work.RequestCharge <- work.RequestCharge + page.RequestCharge

                    for text in page.Resource do
                        match Guid.TryParse text with
                        | true, parentId -> parents.Add parentId
                        | _ -> invalidOp "A DirectoryVersion query returned a row without a DirectoryVersionId."

                    Task.FromResult false

                let readPage token =
                    task {
                        addTiming TimingFlag.BeforeStorageQuery "readParentDirectoryVersionIds" correlationId
                        let! page = readCosmosPageAsync iterator token
                        addTiming TimingFlag.AfterStorageQuery "readParentDirectoryVersionIds" correlationId
                        return page
                    }

                let! _ = readPagesUntilAsync (fun () -> iterator.HasMoreResults) readPage visit cancellationToken
                return parents.ToArray()
            | storageProvider -> return invalidOp $"Can't walk DirectoryVersion parents with actor state storage provider {storageProvider}."
        }

    /// Reads the References whose root is one of `directoryIds`, a page at a time, handing each projected page to `visit`
    /// until `visit` returns true. Deleted References are included, so the caller decides what a deletion means. A failed
    /// or cancelled page raises. Returns whether `visit` stopped the read.
    let scanReferencesOnDirectoryVersions
        (repositoryId: RepositoryId)
        (directoryIds: DirectoryVersionId array)
        (filter: ReferenceRootFilter)
        (visit: ReferenceDto array -> Task<bool>)
        (work: DirectoryVersionReachabilityWork)
        (correlationId: CorrelationId)
        (cancellationToken: CancellationToken)
        =
        task {
            match actorStateStorageProvider with
            | AzureCosmosDb ->
                let properties = "c.State[0].Metadata.Properties"

                let filterText =
                    match filter with
                    | AllReferences -> String.Empty
                    | ObservableWithoutBranchAuthority callerUserId ->
                        let notCallers =
                            match callerUserId with
                            | Some _ -> $"AND NOT (IS_STRING({properties}.InheritedCreatorUserId) AND {properties}.InheritedCreatorUserId = @callerUserId)"
                            | None -> String.Empty

                        $"""
                        AND NOT (
                            IS_STRING({properties}.InheritedOwnership)
                            AND STRINGEQUALS({properties}.InheritedOwnership, 'ContributorOwned', true)
                            AND IS_STRING({properties}.InheritedVisibility)
                            AND STRINGEQUALS({properties}.InheritedVisibility, 'Private', true)
                            AND NOT EXISTS (SELECT VALUE e FROM e IN c.State WHERE IS_DEFINED(e.Event.revealed))
                            {notCallers}
                        )
                        """
                    | OnBranches branchIds ->
                        let branchParameters = parameterList "branch" branchIds.Length
                        $"AND c.State[0].Event.created.BranchId IN ({branchParameters})"

                let queryDefinition =
                    QueryDefinition(
                        $"""
                        SELECT c.State
                        FROM c
                        WHERE c.PartitionKey = @partitionKey
                            AND c.PartitionKey2 = @grainType
                            AND c.State[0].Event.created.DirectoryId IN ({parameterList "directory" directoryIds.Length})
                            {filterText}
                        """
                    )
                        .WithParameter("@partitionKey", repositoryId)
                        .WithParameter("@grainType", StateName.Reference)

                addListParameters queryDefinition "directory" (directoryIds |> Array.map string)

                match filter with
                | ObservableWithoutBranchAuthority (Some callerUserId) ->
                    queryDefinition.WithParameter("@callerUserId", callerUserId)
                    |> ignore
                | OnBranches branchIds -> addListParameters queryDefinition "branch" (branchIds |> Array.map string)
                | _ -> ()

                work.ReferenceQueries <- work.ReferenceQueries + 1

                use iterator =
                    cosmosContainer.GetItemQueryIterator<ReferenceEventValue>(
                        queryDefinition,
                        requestOptions = routeToRepositoryPartition queryRequestOptions repositoryId
                    )

                let visitPage (page: FeedResponse<ReferenceEventValue>) =
                    task {
                        work.ReferencePages <- work.ReferencePages + 1
                        work.ReferenceRows <- work.ReferenceRows + page.Count
                        work.RequestCharge <- work.RequestCharge + page.RequestCharge
                        let rows = page.Resource |> Seq.toArray
                        let references = Array.zeroCreate<ReferenceDto> rows.Length

                        for index in 0 .. rows.Length - 1 do
                            let! referenceDto = projectReferenceEvents rows[index].State
                            references[index] <- referenceDto

                        return! visit references
                    }

                let readPage token =
                    task {
                        addTiming TimingFlag.BeforeStorageQuery "scanReferencesOnDirectoryVersions" correlationId
                        let! page = readCosmosPageAsync iterator token
                        addTiming TimingFlag.AfterStorageQuery "scanReferencesOnDirectoryVersions" correlationId
                        return page
                    }

                return! readPagesUntilAsync (fun () -> iterator.HasMoreResults) readPage visitPage cancellationToken
            | storageProvider -> return invalidOp $"Can't read References by root with actor state storage provider {storageProvider}."
        }

    /// Reads every DirectoryVersion whose hash field starts with `hashPrefix`, case-insensitively, a page at a time, handing
    /// each page to `visit` until `visit` returns true. A failed or cancelled page raises.
    let scanDirectoryVersionsByHashPrefix
        (repositoryId: RepositoryId)
        (hashFieldName: string)
        (hashPrefix: string)
        (visit: DirectoryVersion array -> Task<bool>)
        (work: DirectoryVersionReachabilityWork)
        (correlationId: CorrelationId)
        (cancellationToken: CancellationToken)
        =
        task {
            match actorStateStorageProvider with
            | AzureCosmosDb ->
                let queryDefinition =
                    QueryDefinition(
                        $"""
                        SELECT c.State
                        FROM c
                        WHERE c.PartitionKey = @partitionKey
                            AND c.PartitionKey2 = @grainType
                            AND STARTSWITH(c.State[0].Event.created.{hashFieldName}, @hashPrefix, true)
                        """
                    )
                        .WithParameter("@partitionKey", repositoryId)
                        .WithParameter("@grainType", StateName.DirectoryVersion)
                        .WithParameter("@hashPrefix", hashPrefix)

                work.HashQueries <- work.HashQueries + 1

                use iterator =
                    cosmosContainer.GetItemQueryIterator<DirectoryVersionEventValue>(
                        queryDefinition,
                        requestOptions = routeToRepositoryState repositoryId StateName.DirectoryVersion
                    )

                let visitPage (page: FeedResponse<DirectoryVersionEventValue>) =
                    work.HashPages <- work.HashPages + 1
                    work.HashRows <- work.HashRows + page.Count
                    work.RequestCharge <- work.RequestCharge + page.RequestCharge

                    let directoryVersions =
                        page.Resource
                        |> Seq.map (fun row ->
                            (row.State
                             |> Array.fold
                                 (fun dto directoryEvent ->
                                     dto
                                     |> DirectoryVersionDto.UpdateDto directoryEvent)
                                 DirectoryVersionDto.Default)
                                .DirectoryVersion)
                        |> Seq.toArray

                    visit directoryVersions

                let readPage token =
                    task {
                        addTiming TimingFlag.BeforeStorageQuery "scanDirectoryVersionsByHashPrefix" correlationId
                        let! page = readCosmosPageAsync iterator token
                        addTiming TimingFlag.AfterStorageQuery "scanDirectoryVersionsByHashPrefix" correlationId
                        return page
                    }

                let! _ = readPagesUntilAsync (fun () -> iterator.HasMoreResults) readPage visitPage cancellationToken
                return ()
            | storageProvider -> return invalidOp $"Can't read DirectoryVersions by hash with actor state storage provider {storageProvider}."
        }

    /// Gets the stored events of every Reference on a branch, deleted or not, so a caller can tell which delete deleted
    /// each one (#1405).
    let getReferenceHistories (repositoryId: RepositoryId) (branchId: BranchId) (correlationId: CorrelationId) =
        let queryDefinition =
            QueryDefinition(
                """
                SELECT c.State
                FROM c
                WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)
                    AND c.PartitionKey2 = @grainType
                    AND c.PartitionKey = @partitionKey
                """
            )
                .WithParameter("@branchId", branchId)
                .WithParameter("@grainType", StateName.Reference)
                .WithParameter("@partitionKey", repositoryId)

        queryReferences repositoryId returnTask queryDefinition "getReferenceHistories" correlationId

    /// Resolves persisted branch identities through BranchActor.Get so every public query uses the normalized projection contract.
    let private getPublicBranchDtos (repositoryId: RepositoryId) (branchIds: IEnumerable<BranchId>) correlationId =
        task {
            let branches = ConcurrentDictionary<BranchId, BranchDto>()

            do!
                Parallel.ForEachAsync(
                    branchIds,
                    (fun branchId ct ->
                        ValueTask(
                            task {
                                let actorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
                                let! branchDto = actorProxy.Get correlationId
                                branches[branchDto.BranchId] <- branchDto
                            }
                        ))
                )

            return branches.Values.ToArray()
        }

    /// Folds a Branch's persisted events as BranchActor activation does, without the latest-Reference rebuild that
    /// BranchActor.Get may run first. Created records identity and ownership. Visibility also follows VisibilitySet and
    /// Revealed.
    /// The latest Reference slots and UpdatedAt can lag Get and must not be read.
    let foldPersistedBranchEvents (branchEvents: BranchEvent seq) =
        branchEvents
        |> Seq.fold (fun branchDto branchEvent -> branchDto |> BranchDto.UpdateDto branchEvent) BranchDto.Default

    /// Reports whether a repository has a branch that isn't deleted, reading at most one document from the repository's
    /// partition. Unlike getBranches, a failed read raises instead of answering "none", so a caller that permits something
    /// only when there's no live branch fails closed (#1220).
    let repositoryHasLiveBranch (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: RepositoryId) correlationId =
        task {
            match actorStateStorageProvider with
            | AzureCosmosDb ->
                let queryDefinition =
                    QueryDefinition(
                        $"""
                        SELECT TOP 1 VALUE 1
                        FROM c
                        WHERE STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                            AND STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)
                            AND LENGTH(c.State[0].Event.created.branchName) > 0
                            {includeDeletedEntitiesClause false}
                            AND c.PartitionKey2 = @grainType
                            AND c.PartitionKey = @partitionKey
                        """
                    )
                        .WithParameter("@ownerId", ownerId)
                        .WithParameter("@organizationId", organizationId)
                        .WithParameter("@grainType", StateName.Branch)
                        .WithParameter("@partitionKey", repositoryId)

                let mutable found = false
                use iterator = cosmosContainer.GetItemQueryIterator<int>(queryDefinition, requestOptions = queryRequestOptions)

                while not found && iterator.HasMoreResults do
                    addTiming TimingFlag.BeforeStorageQuery "repositoryHasLiveBranch" correlationId
                    let! results = iterator.ReadNextAsync()
                    addTiming TimingFlag.AfterStorageQuery "repositoryHasLiveBranch" correlationId
                    found <- results.Count > 0

                return found
            | storageProvider ->
                return invalidOp $"Can't check repository {repositoryId} for live branches with actor state storage provider {storageProvider}."
        }

    /// Reference rows give upper bounds only. Get applies the Branch's projection rules, including PromotionSet
    /// outcomes and deleted References. Put a visible Branch back at its actual time before taking the next winner.
    let internal selectRecentBranches
        maxCount
        (events: (BranchId * Instant) seq)
        (readPage: unit -> Task<(BranchId * Instant) array * bool>)
        (resolve: BranchId -> Task<BranchDto option>)
        =
        task {
            let pending = SortedSet<Instant * BranchId>(Comparer<_>.Create (fun (a, x) (b, y) -> if a = b then compare x y else compare b a))
            let eventTimes = Dictionary<BranchId, Instant>()
            let bounds = Dictionary<BranchId, Instant>()
            let resolved = Dictionary<BranchId, BranchDto>()
            let result = List<BranchDto>()

            /// Keep UpdatedAt as the persisted event time so the CLI combines it with the same Reference.
            let resolveActivity id eventTime =
                task {
                    let! visible = resolve id

                    match visible with
                    | None -> ()
                    | Some branch ->
                        let activity = BranchDto.LastActivity(eventTime, branch)
                        resolved.Add(id, { branch with UpdatedAt = Some eventTime })
                        pending.Add(activity, id) |> ignore
                }

            for id, time in events do
                eventTimes.Add(id, time)

            // Without a history scan, even the oldest Branch event can have the newest Reference.
            // Resolve every Branch before returning the first one when the entire set fits.
            if eventTimes.Count <= maxCount then
                for KeyValue (id, time) in eventTimes do
                    do! resolveActivity id time
            else
                for KeyValue (id, time) in eventTimes do
                    bounds.Add(id, time)
                    pending.Add(time, id) |> ignore

            let mutable unreadSecond = Int64.MaxValue

            while pending.Count > 0 && result.Count < maxCount do
                let time, id = pending.Min

                // Extended ISO text orders whole seconds, but .1Z sorts after .11Z. Finish the entire second.
                if bounds.Count > 0
                   && time.ToUnixTimeSeconds() <= unreadSecond then
                    let! rows, more = readPage ()

                    for key, created in rows do
                        unreadSecond <- created.ToUnixTimeSeconds()

                        match bounds.TryGetValue key with
                        | true, previous when created > previous ->
                            pending.Remove(previous, key) |> ignore
                            bounds[key] <- created
                            pending.Add(created, key) |> ignore
                        | _ -> ()

                    if not more then unreadSecond <- Int64.MinValue
                else
                    pending.Remove(time, id) |> ignore

                    match resolved.TryGetValue id with
                    | true, branch -> result.Add branch
                    | _ ->
                        bounds.Remove id |> ignore
                        do! resolveActivity id eventTimes[id]

            return result.ToArray()
        }

    /// Cosmos projects only identity and time. Require both fields so a partial row cannot silently change the order.
    type internal BranchActivityRow() =
        // F# emits nonpublic setters on this internal type. System.Text.Json otherwise leaves both defaults in place.
        [<System.Text.Json.Serialization.JsonInclude>]
        member val public branchId = BranchId.Empty with get, set

        [<System.Text.Json.Serialization.JsonInclude>]
        member val public timestamps: string array = Array.empty with get, set

        /// Parse persisted instants before comparing fractional seconds.
        member this.Activity =
            if this.branchId = BranchId.Empty
               || this.timestamps.Length <> 1 then
                invalidOp "Incomplete Branch activity row."

            this.branchId,
            NodaTime
                .Text
                .InstantPattern
                .ExtendedIso
                .Parse(
                    this.timestamps[0]
                )
                .Value

    /// Read every eligible Branch's last event once, then page Reference creation times until the visible prefix is known.
    let internal getRecentBranches
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        maxCount
        includeDeleted
        correlationId
        (canObserve: BranchDto -> Task<bool>)
        =
        task {
            if actorStateStorageProvider <> AzureCosmosDb then
                invalidOp "Branch activity requires Cosmos storage."

            let branchQuery =
                QueryDefinition(
                    $"""
                    SELECT c.State[0].Event.created.branchId,
                           ARRAY_SLICE(ARRAY(SELECT VALUE e.Metadata.Timestamp FROM e IN c.State), -1) AS timestamps
                    FROM c
                    WHERE STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                        AND STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)
                        AND LENGTH(c.State[0].Event.created.branchName) > 0
                        {includeDeletedEntitiesClause includeDeleted}
                        AND c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey
                    """
                )
                    .WithParameter("@ownerId", ownerId)
                    .WithParameter("@organizationId", organizationId)
                    .WithParameter("@grainType", StateName.Branch)
                    .WithParameter("@partitionKey", repositoryId)

            let options = queryRequestOptions.ShallowCopy() :?> QueryRequestOptions

            options.PartitionKey <-
                PartitionKeyBuilder()
                    .Add(string repositoryId)
                    .Add(StateName.Branch)
                    .Build()

            use branches = cosmosContainer.GetItemQueryIterator<BranchActivityRow>(branchQuery, requestOptions = options)
            let events = List<BranchId * Instant>()

            while branches.HasMoreResults do
                let! page = branches.ReadNextAsync()

                for row in page do
                    events.Add row.Activity

            // The existing bulk reader bounds concurrent actor calls. Visibility checks still run sequentially.
            let allFit = events.Count <= maxCount

            let! loaded =
                if allFit then
                    getPublicBranchDtos repositoryId (events |> Seq.map fst) correlationId
                else
                    Task.FromResult Array.empty<BranchDto>

            let byId = loaded.ToDictionary(fun branch -> branch.BranchId)

            // ClearStateAsync can leave a document without a first event. A present but malformed event must still fail.
            let referenceQuery =
                QueryDefinition(
                    """
                    SELECT c.State[0].Event.created.BranchId AS branchId, [c.State[0].Metadata.Timestamp] AS timestamps
                    FROM c
                    WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey
                        AND IS_DEFINED(c.State[0])
                    ORDER BY c.State[0].Metadata.Timestamp DESC
                    """
                )
                    .WithParameter("@grainType", StateName.Reference)
                    .WithParameter("@partitionKey", repositoryId)

            let referenceOptions = routeToRepositoryPartition queryRequestOptions repositoryId
            referenceOptions.MaxItemCount <- Nullable(min 1000 (max 100 maxCount))
            use references = cosmosContainer.GetItemQueryIterator<BranchActivityRow>(referenceQuery, requestOptions = referenceOptions)

            let readPage () =
                task {
                    let! page = references.ReadNextAsync()

                    return
                        page
                        |> Seq.map (fun row -> row.Activity)
                        |> Seq.toArray,
                        references.HasMoreResults
                }

            let resolve id =
                task {
                    let! branch =
                        if allFit then
                            Task.FromResult byId[id]
                        else
                            let actor = Branch.CreateActorProxy id repositoryId correlationId
                            actor.Get correlationId

                    if branch.BranchId <> id
                       || branch.RepositoryId <> repositoryId then
                        invalidOp "Branch activity lookup failed."

                    let! visible = canObserve branch
                    return if visible then Some branch else None
                }

            return! selectRecentBranches maxCount events readPage resolve
        }

    /// Gets the ids of a repository's branches.
    let private getBranchIds (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: RepositoryId) (maxCount: int) includeDeleted correlationId =
        task {
            let branchIds = List<BranchId>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    try
                        // First, get all of the branches for the repository.
                        let queryDefinition =
                            QueryDefinition(
                                $"""
                                SELECT TOP @maxCount c.State[0].Event.created.branchId
                                FROM c
                                WHERE STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)
                                    AND STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)
                                    AND LENGTH(c.State[0].Event.created.branchName) > 0
                                    {includeDeletedEntitiesClause includeDeleted}
                                    AND c.PartitionKey2 = @grainType
                                    AND c.PartitionKey = @partitionKey
                                """
                            )
                                .WithParameter("@maxCount", maxCount)
                                .WithParameter("@ownerId", ownerId)
                                .WithParameter("@organizationId", organizationId)
                                .WithParameter("@grainType", StateName.Branch)
                                .WithParameter("@partitionKey", repositoryId)

                        let iterator = cosmosContainer.GetItemQueryIterator<BranchIdValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            addTiming TimingFlag.BeforeStorageQuery "getBranches" correlationId
                            let! results = iterator.ReadNextAsync()
                            addTiming TimingFlag.AfterStorageQuery "getBranches" correlationId

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let branchIdValues = results.Resource

                            for branchIdValue in branchIdValues do
                                branchIds.Add(branchIdValue.branchId)

                        if indexMetrics.Length >= 2
                           && requestCharge.Length >= 2
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        logToConsole $"Got an exception."
                        logToConsole $"{ExceptionResponse.Create ex}"
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            return branchIds
        }

    /// Gets a list of branches for a given repository.
    let getBranches (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: RepositoryId) (maxCount: int) includeDeleted correlationId =
        task {
            let! branchIds = getBranchIds ownerId organizationId repositoryId maxCount includeDeleted correlationId
            let! branches = getPublicBranchDtos repositoryId branchIds correlationId

            return
                branches
                    .OrderBy(fun branchDto -> branchDto.UpdatedAt)
                    .ToArray()
        }

    let private getDirectoryVersionResolutionByHashPrefix
        (hashFieldName: string)
        (repositoryId: RepositoryId)
        (hashPrefix: string)
        (getHash: DirectoryVersion -> string)
        correlationId
        =
        task {
            let directoryVersions = List<DirectoryVersion>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let queryDefinition =
                        QueryDefinition(
                            $"""
                            SELECT TOP @maxCount c.State
                            FROM c
                            WHERE STARTSWITH(c.State[0].Event.created.{hashFieldName}, @hashPrefix, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Event.created.CreatedAt DESC
                            """
                        )
                            .WithParameter("@maxCount", maxVersionHashPrefixResolutionMatches)
                            .WithParameter("@hashPrefix", hashPrefix)
                            .WithParameter("@grainType", StateName.DirectoryVersion)
                            .WithParameter("@partitionKey", repositoryId)

                    try
                        let iterator = cosmosContainer.GetItemQueryIterator<DirectoryVersionEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let eventsForAllDirectories = results.Resource

                            eventsForAllDirectories
                            |> Seq.iter (fun eventsForOneDirectory ->
                                let directoryVersionDto =
                                    eventsForOneDirectory.State
                                    |> Array.fold
                                        (fun directoryVersionDto directoryEvent ->
                                            directoryVersionDto
                                            |> DirectoryVersionDto.UpdateDto directoryEvent)
                                        DirectoryVersionDto.Default

                                directoryVersions.Add(directoryVersionDto.DirectoryVersion))

                        if (indexMetrics.Length >= 2)
                           && (requestCharge.Length >= 2)
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        log.LogError(
                            ex,
                            "{CurrentInstant}: Exception in Services.getDirectoryVersionResolutionByHashPrefix(). HashFieldName: {hashFieldName}; QueryDefinition: {queryDefinition}",
                            getCurrentInstantExtended (),
                            hashFieldName,
                            (serialize queryDefinition)
                        )
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            return resolveScopedVersionHashPrefix hashPrefix getHash directoryVersions
        }

    /// Resolves a DirectoryVersion by searching using a Sha256Hash value.
    let getDirectoryVersionResolutionBySha256Hash (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) correlationId =
        getDirectoryVersionResolutionByHashPrefix
            (nameof DirectoryVersion.Default.Sha256Hash)
            repositoryId
            sha256Hash
            (fun directoryVersion -> directoryVersion.Sha256Hash)
            correlationId

    /// Gets a DirectoryVersion by searching using a Sha256Hash value.
    let getDirectoryVersionBySha256Hash (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) correlationId =
        task {
            let! resolution = getDirectoryVersionResolutionBySha256Hash repositoryId sha256Hash correlationId
            return tryGetUniqueVersionHashPrefixMatch resolution
        }

    /// Resolves a DirectoryVersion by searching using a Blake3Hash value.
    let getDirectoryVersionResolutionByBlake3Hash (repositoryId: RepositoryId) (blake3Hash: Blake3Hash) correlationId =
        getDirectoryVersionResolutionByHashPrefix
            (nameof DirectoryVersion.Default.Blake3Hash)
            repositoryId
            blake3Hash
            (fun directoryVersion -> directoryVersion.Blake3Hash)
            correlationId

    /// Gets a DirectoryVersion by searching using a Blake3Hash value.
    let getDirectoryVersionByBlake3Hash (repositoryId: RepositoryId) (blake3Hash: Blake3Hash) correlationId =
        task {
            let! resolution = getDirectoryVersionResolutionByBlake3Hash repositoryId blake3Hash correlationId
            return tryGetUniqueVersionHashPrefixMatch resolution
        }

    /// Returns directory version resolution by hash prefixes data from Services storage or actor state.
    let private getDirectoryVersionResolutionByHashPrefixes (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) correlationId =
        task {
            let directoryVersions = List<DirectoryVersion>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let queryDefinition =
                        QueryDefinition(
                            $"""
                            SELECT TOP @maxCount c.State
                            FROM c
                            WHERE STARTSWITH(c.State[0].Event.created.{nameof DirectoryVersion.Default.Blake3Hash}, @blake3Hash, true)
                                AND STARTSWITH(c.State[0].Event.created.{nameof DirectoryVersion.Default.Sha256Hash}, @sha256Hash, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Event.created.CreatedAt DESC
                            """
                        )
                            .WithParameter("@maxCount", maxVersionHashPrefixResolutionMatches)
                            .WithParameter("@sha256Hash", sha256Hash)
                            .WithParameter("@blake3Hash", blake3Hash)
                            .WithParameter("@grainType", StateName.DirectoryVersion)
                            .WithParameter("@partitionKey", repositoryId)

                    try
                        let iterator = cosmosContainer.GetItemQueryIterator<DirectoryVersionEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let eventsForAllDirectories = results.Resource

                            eventsForAllDirectories
                            |> Seq.iter (fun eventsForOneDirectory ->
                                let directoryVersionDto =
                                    eventsForOneDirectory.State
                                    |> Array.fold
                                        (fun directoryVersionDto directoryEvent ->
                                            directoryVersionDto
                                            |> DirectoryVersionDto.UpdateDto directoryEvent)
                                        DirectoryVersionDto.Default

                                directoryVersions.Add(directoryVersionDto.DirectoryVersion))

                        if (indexMetrics.Length >= 2)
                           && (requestCharge.Length >= 2)
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        log.LogError(
                            ex,
                            "{CurrentInstant}: Exception in Services.getDirectoryVersionResolutionByHashPrefixes(). QueryDefinition: {queryDefinition}",
                            getCurrentInstantExtended (),
                            (serialize queryDefinition)
                        )
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            return
                resolveScopedVersionHashPrefixes
                    sha256Hash
                    (fun (directoryVersion: DirectoryVersion) -> directoryVersion.Sha256Hash)
                    blake3Hash
                    (fun (directoryVersion: DirectoryVersion) -> directoryVersion.Blake3Hash)
                    directoryVersions
        }

    /// Returns directory version resolution by hash query data from Services storage or actor state.
    let getDirectoryVersionResolutionByHashQuery (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) correlationId =
        task {
            if
                not (String.IsNullOrEmpty(string blake3Hash))
                && not (String.IsNullOrEmpty(string sha256Hash))
            then
                return! getDirectoryVersionResolutionByHashPrefixes repositoryId sha256Hash blake3Hash correlationId
            elif not (String.IsNullOrEmpty(string blake3Hash)) then
                return! getDirectoryVersionResolutionByBlake3Hash repositoryId blake3Hash correlationId
            elif not (String.IsNullOrEmpty(string sha256Hash)) then
                return! getDirectoryVersionResolutionBySha256Hash repositoryId sha256Hash correlationId
            else
                return NoMatches
        }

    /// Returns directory version by hash query data from Services storage or actor state.
    let getDirectoryVersionByHashQuery (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) correlationId =
        task {
            let! resolution = getDirectoryVersionResolutionByHashQuery repositoryId sha256Hash blake3Hash correlationId
            return tryGetUniqueVersionHashPrefixMatch resolution
        }

    /// Gets the most recent DirectoryVersion with HashesValidated = true by RelativePath.
    let getMostRecentDirectoryVersionByRelativePath (repositoryId: RepositoryId) (relativePath: RelativePath) correlationId =
        task {
            let mutable directoryVersion = DirectoryVersion.Default

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT TOP 1 c.State
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.RelativePath, @relativePath, true)
                                AND c.State[0].Event.created.HashesValidated = true
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Event.created.CreatedAt DESC
                            """
                        )
                            .WithParameter("@relativePath", relativePath)
                            .WithParameter("@grainType", StateName.DirectoryVersion)
                            .WithParameter("@partitionKey", repositoryId)

                    let iterator = cosmosContainer.GetItemQueryIterator<DirectoryVersionEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                    while iterator.HasMoreResults do
                        let! results = iterator.ReadNextAsync()

                        indexMetrics.Append($"{results.IndexMetrics}, ")
                        |> ignore

                        requestCharge.Append($"{results.RequestCharge:F3}, ")
                        |> ignore

                        let eventsForAllDirectories = results.Resource

                        eventsForAllDirectories
                        |> Seq.iter (fun eventsForOneDirectory ->
                            let directoryVersionDto =
                                eventsForOneDirectory.State
                                |> Array.fold
                                    (fun directoryVersionDto directoryEvent ->
                                        directoryVersionDto
                                        |> DirectoryVersionDto.UpdateDto directoryEvent)
                                    DirectoryVersionDto.Default

                            directoryVersion <- directoryVersionDto.DirectoryVersion)

                    if (indexMetrics.Length >= 2)
                       && (requestCharge.Length >= 2)
                       && Activity.Current <> null then
                        Activity
                            .Current
                            .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                            .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                        |> ignore
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            if directoryVersion.DirectoryVersionId
               <> DirectoryVersion.Default.DirectoryVersionId then
                return Some directoryVersion
            else
                return None
        }

    /// Returns root directory version resolution by hash prefix data from Services storage or actor state.
    let private getRootDirectoryVersionResolutionByHashPrefix hashFieldName repositoryId hashPrefix getHash correlationId =
        task {
            let directoryVersions = List<DirectoryVersion>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let queryDefinition =
                        QueryDefinition(
                            $"""
                            SELECT TOP @maxCount c.State
                            FROM c
                            WHERE STARTSWITH(c.State[0].Event.created.{hashFieldName}, @hashPrefix, true)
                                AND (
                                    STRINGEQUALS(c.State[0].Event.created.RelativePath, @rootRelativePath, true)
                                    OR STRINGEQUALS(c.State[0].Event.created.RelativePath, @slashRootRelativePath, true)
                                )
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Event.created.CreatedAt DESC
                            """
                        )
                            .WithParameter("@maxCount", maxVersionHashPrefixResolutionMatches)
                            .WithParameter("@hashPrefix", hashPrefix)
                            .WithParameter("@rootRelativePath", Constants.RootDirectoryPath)
                            .WithParameter("@slashRootRelativePath", RelativePath "/")
                            .WithParameter("@grainType", StateName.DirectoryVersion)
                            .WithParameter("@partitionKey", repositoryId)

                    try
                        let iterator = cosmosContainer.GetItemQueryIterator<DirectoryVersionEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            let! results = iterator.ReadNextAsync()

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let eventsForAllDirectories = results.Resource

                            eventsForAllDirectories
                            |> Seq.iter (fun eventsForOneDirectory ->
                                let directoryVersionDto =
                                    eventsForOneDirectory.State
                                    |> Array.fold
                                        (fun directoryVersionDto directoryEvent ->
                                            directoryVersionDto
                                            |> DirectoryVersionDto.UpdateDto directoryEvent)
                                        DirectoryVersionDto.Default

                                directoryVersions.Add(directoryVersionDto.DirectoryVersion))

                        if (indexMetrics.Length >= 2)
                           && (requestCharge.Length >= 2)
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        let parameters =
                            queryDefinition.GetQueryParameters()
                            |> Seq.fold (fun (state: StringBuilder) (struct (k, v)) -> state.Append($"{k} = {v}; ")) (StringBuilder())

                        log.LogError(
                            ex,
                            "{CurrentInstant}: Exception in Services.getRootDirectoryVersionResolutionByHashPrefix(). HashFieldName: {hashFieldName}; QueryText: {queryText}. Parameters: {parameters}",
                            getCurrentInstantExtended (),
                            hashFieldName,
                            (queryDefinition.QueryText),
                            parameters.ToString()
                        )
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            return
                directoryVersions
                |> Seq.filter isRootDirectoryVersion
                |> resolveScopedVersionHashPrefix hashPrefix getHash
        }

    /// Resolves a Root DirectoryVersion by searching using a Sha256Hash value.
    let getRootDirectoryVersionResolutionBySha256Hash (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) correlationId =
        getRootDirectoryVersionResolutionByHashPrefix
            (nameof DirectoryVersion.Default.Sha256Hash)
            repositoryId
            sha256Hash
            (fun (directoryVersion: DirectoryVersion) -> directoryVersion.Sha256Hash)
            correlationId

    /// Resolves a Root DirectoryVersion by searching using a Blake3Hash value.
    let getRootDirectoryVersionResolutionByBlake3Hash (repositoryId: RepositoryId) (blake3Hash: Blake3Hash) correlationId =
        getRootDirectoryVersionResolutionByHashPrefix
            (nameof DirectoryVersion.Default.Blake3Hash)
            repositoryId
            blake3Hash
            (fun (directoryVersion: DirectoryVersion) -> directoryVersion.Blake3Hash)
            correlationId

    /// Returns root directory version resolution by hash prefixes data from Services storage or actor state.
    let private getRootDirectoryVersionResolutionByHashPrefixes repositoryId (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) correlationId =
        task {
            let directoryVersions = List<DirectoryVersion>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    let queryDefinition =
                        QueryDefinition(
                            $"""
                            SELECT TOP @maxCount c.State
                            FROM c
                            WHERE STARTSWITH(c.State[0].Event.created.{nameof DirectoryVersion.Default.Blake3Hash}, @blake3Hash, true)
                                AND STARTSWITH(c.State[0].Event.created.{nameof DirectoryVersion.Default.Sha256Hash}, @sha256Hash, true)
                                AND (
                                    STRINGEQUALS(c.State[0].Event.created.RelativePath, @rootRelativePath, true)
                                    OR STRINGEQUALS(c.State[0].Event.created.RelativePath, @slashRootRelativePath, true)
                                )
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            ORDER BY c.State[0].Event.created.CreatedAt DESC
                            """
                        )
                            .WithParameter("@maxCount", maxVersionHashPrefixResolutionMatches)
                            .WithParameter("@sha256Hash", sha256Hash)
                            .WithParameter("@blake3Hash", blake3Hash)
                            .WithParameter("@rootRelativePath", Constants.RootDirectoryPath)
                            .WithParameter("@slashRootRelativePath", RelativePath "/")
                            .WithParameter("@grainType", StateName.DirectoryVersion)
                            .WithParameter("@partitionKey", repositoryId)

                    try
                        let iterator = cosmosContainer.GetItemQueryIterator<DirectoryVersionEventValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            let! results = DefaultAsyncRetryPolicy.ExecuteAsync(fun () -> iterator.ReadNextAsync())

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let eventsForAllDirectories = results.Resource

                            eventsForAllDirectories
                            |> Seq.iter (fun eventsForOneDirectory ->
                                let directoryVersionDto =
                                    eventsForOneDirectory.State
                                    |> Array.fold
                                        (fun directoryVersionDto directoryEvent ->
                                            directoryVersionDto
                                            |> DirectoryVersionDto.UpdateDto directoryEvent)
                                        DirectoryVersionDto.Default

                                directoryVersions.Add(directoryVersionDto.DirectoryVersion))

                        if (indexMetrics.Length >= 2)
                           && (requestCharge.Length >= 2)
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        log.LogError(
                            ex,
                            "{CurrentInstant}: Exception in Services.getRootDirectoryVersionResolutionByHashPrefixes(). QueryDefinition: {queryDefinition}",
                            getCurrentInstantExtended (),
                            (serialize queryDefinition)
                        )
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            return
                directoryVersions
                |> Seq.filter isRootDirectoryVersion
                |> resolveScopedVersionHashPrefixes
                    sha256Hash
                    (fun (directoryVersion: DirectoryVersion) -> directoryVersion.Sha256Hash)
                    blake3Hash
                    (fun (directoryVersion: DirectoryVersion) -> directoryVersion.Blake3Hash)
        }

    /// True when the lookup asked for one exact full hash pair and every candidate carries exactly that pair. A prefix
    /// lookup never qualifies: its `TOP` read can leave out a candidate with a different full pair.
    let private allCarryTheRequestedFullHashPair (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) (candidates: DirectoryVersion array) =
        candidates.Length > 1
        && not (String.IsNullOrWhiteSpace(string sha256Hash))
        && not (String.IsNullOrWhiteSpace(string blake3Hash))
        && candidates
           |> Array.forall (fun candidate ->
               String.Equals(string candidate.Sha256Hash, string sha256Hash, StringComparison.OrdinalIgnoreCase)
               && String.Equals(string candidate.Blake3Hash, string blake3Hash, StringComparison.OrdinalIgnoreCase))

    /// Settles a root hash lookup for an exact full SHA-256 and BLAKE3 pair that found several DirectoryVersions with that
    /// pair: the one a live
    /// Reference points to is chosen when it is the only such DirectoryVersionId. Several live References to that same id
    /// count as one target. No target, more than one, or a target outside the lookup's candidates leaves the ambiguity
    /// unchanged. A live Reference is one whose projected events leave DeletedAt unset.
    ///
    /// `openLiveReferenceQuery` runs the single Reference query for the candidates; it is opened only on this ambiguous
    /// path, and its pages are read only until a second distinct target is seen.
    let internal preferUniqueLiveReferenceTarget
        (openLiveReferenceQuery: DirectoryVersion array -> ReferencePageSource)
        (sha256Hash: Sha256Hash)
        (blake3Hash: Blake3Hash)
        (resolution: VersionHashPrefixResolution<DirectoryVersion>)
        =
        task {
            match resolution with
            | AmbiguousMatches candidates when allCarryTheRequestedFullHashPair sha256Hash blake3Hash candidates ->
                let targets = HashSet<DirectoryVersionId>()
                let source = openLiveReferenceQuery candidates

                while targets.Count < 2 && source.HasMoreResults() do
                    let! page = source.ReadNextAsync()

                    for referenceDto in page do
                        if isNotDeletedReference referenceDto then
                            targets.Add referenceDto.DirectoryId |> ignore

                if targets.Count = 1 then
                    match candidates
                          |> Array.tryFind (fun candidate -> targets.Contains candidate.DirectoryVersionId)
                        with
                    | Some target -> return UniqueMatch target
                    | None -> return resolution
                else
                    return resolution
            | _ -> return resolution
        }

    /// Opens the one Reference query `preferUniqueLiveReferenceTarget` runs: References under the Repository prefix that
    /// point to one of the candidates, or that carry the candidates' full hash pair.
    let private openLiveReferenceTargetQuery (repositoryId: RepositoryId) correlationId (candidates: DirectoryVersion array) =
        match actorStateStorageProvider with
        | AzureCosmosDb ->
            let queryText = stringBuilderPool.Get()

            try
                queryText.Append(
                    """
                    SELECT c.State
                    FROM c
                    WHERE c.PartitionKey2 = @grainType
                        AND c.PartitionKey = @partitionKey
                        AND (
                            (STRINGEQUALS(c.State[0].Event.created.Sha256Hash, @sha256Hash, true)
                                AND STRINGEQUALS(c.State[0].Event.created.Blake3Hash, @blake3Hash, true))
                            OR c.State[0].Event.created.DirectoryId IN ("""
                )
                |> ignore

                candidates
                |> Array.iteri (fun index _ ->
                    queryText.Append(if index = 0 then $"@directoryId{index}" else $", @directoryId{index}")
                    |> ignore)

                queryText.Append("))") |> ignore

                let queryDefinition =
                    QueryDefinition(queryText.ToString())
                        .WithParameter("@grainType", StateName.Reference)
                        .WithParameter("@partitionKey", repositoryId)
                        .WithParameter("@sha256Hash", candidates[0].Sha256Hash)
                        .WithParameter("@blake3Hash", candidates[0].Blake3Hash)

                candidates
                |> Array.iteri (fun index candidate ->
                    queryDefinition.WithParameter($"@directoryId{index}", $"{candidate.DirectoryVersionId}")
                    |> ignore)

                let readPage (iterator: FeedIterator<ReferenceEventValue>) =
                    task {
                        addTiming TimingFlag.BeforeStorageQuery "getLiveReferenceTargets" correlationId
                        let! results = iterator.ReadNextAsync()
                        addTiming TimingFlag.AfterStorageQuery "getLiveReferenceTargets" correlationId
                        return results
                    }

                openReferenceQuery repositoryId readPage queryDefinition
            finally
                stringBuilderPool.Return(queryText)
        | Unknown
        | MongoDB -> { HasMoreResults = (fun () -> false); ReadNextAsync = (fun () -> Task.FromResult(Array.empty<ReferenceDto>)) }

    /// Returns root directory version resolution by hash query data from Services storage or actor state. When several
    /// root DirectoryVersions carry the exact full hash pair asked for, the unique live Reference target among them is chosen.
    let getRootDirectoryVersionResolutionByHashQuery (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) correlationId =
        task {
            let! resolution =
                if
                    not (String.IsNullOrEmpty(string blake3Hash))
                    && not (String.IsNullOrEmpty(string sha256Hash))
                then
                    getRootDirectoryVersionResolutionByHashPrefixes repositoryId sha256Hash blake3Hash correlationId
                elif not (String.IsNullOrEmpty(string blake3Hash)) then
                    getRootDirectoryVersionResolutionByBlake3Hash repositoryId blake3Hash correlationId
                elif not (String.IsNullOrEmpty(string sha256Hash)) then
                    getRootDirectoryVersionResolutionBySha256Hash repositoryId sha256Hash correlationId
                else
                    Task.FromResult NoMatches

            return! preferUniqueLiveReferenceTarget (openLiveReferenceTargetQuery repositoryId correlationId) sha256Hash blake3Hash resolution
        }

    /// Returns root directory version by hash query data from Services storage or actor state.
    let getRootDirectoryVersionByHashQuery (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) correlationId =
        task {
            let! resolution = getRootDirectoryVersionResolutionByHashQuery repositoryId sha256Hash blake3Hash correlationId
            return tryGetUniqueVersionHashPrefixMatch resolution
        }

    /// Gets a Root DirectoryVersion by searching using a Sha256Hash value.
    let getRootDirectoryVersionByReferenceId (repositoryId: RepositoryId) (referenceId: ReferenceId) correlationId =
        task {
            let referenceActorProxy = Reference.CreateActorProxy referenceId repositoryId correlationId

            let! referenceDto = referenceActorProxy.Get correlationId

            return! getRootDirectoryVersionByDirectoryVersionId repositoryId referenceDto.DirectoryId correlationId
        }

    /// Gets a list of ReferenceDtos based on ReferenceIds. The list is returned in the same order as the supplied ReferenceIds.
    let getReferencesByReferenceId (repositoryId: RepositoryId) (referenceIds: IEnumerable<ReferenceId>) (maxCount: int) (correlationId: CorrelationId) =
        task {
            let referenceIds = referenceIds |> Seq.toArray

            if referenceIds
               |> Array.exists (fun referenceId -> referenceId = ReferenceId.Empty) then
                invalidArg (nameof referenceIds) "ReferenceId.Empty cannot be queried as a public Reference."

            let referenceDtos = List<ReferenceDto>()

            if referenceIds.Count() > 0 then
                match actorStateStorageProvider with
                | Unknown -> ()
                | AzureCosmosDb ->
                    let mutable requestCharge = 0.0
                    let mutable clientElapsedTime = TimeSpan.Zero
                    let queryText = stringBuilderPool.Get()

                    try
                        // In order to build the IN clause, we need to create a parameter for each referenceId.
                        //   (I tried just using string concatenation, it didn't work for some reason. Anyway...)
                        // The query starts with:
                        queryText.Append(
                            @"SELECT TOP @maxCount c.State
                              FROM c
                              WHERE c.PartitionKey2 = @grainType
                                  AND c.PartitionKey = @partitionKey
                                  AND c.State[0].Event.created.ReferenceId IN ("
                        )
                        |> ignore
                        // Then we add a parameter for each referenceId.
                        referenceIds.Distinct()
                        |> Seq.iteri (fun i referenceId -> queryText.Append($"@referenceId{i},") |> ignore)
                        // Then we remove the last comma and close the parenthesis.
                        queryText
                            .Remove(queryText.Length - 1, 1)
                            .Append(")")
                        |> ignore

                        // Create the query definition.
                        let queryDefinition =
                            QueryDefinition(queryText.ToString())
                                .WithParameter("@maxCount", referenceIds.Count())
                                .WithParameter("@grainType", StateName.Reference)
                                .WithParameter("@partitionKey", repositoryId)

                        // Add a .WithParameter for each referenceId.
                        referenceIds.Distinct()
                        |> Seq.iteri (fun i referenceId ->
                            queryDefinition.WithParameter($"@referenceId{i}", $"{referenceId}")
                            |> ignore)

                        // Execute the query.
                        let iterator =
                            cosmosContainer.GetItemQueryIterator<ReferenceEventValue>(
                                queryDefinition,
                                requestOptions = routeToRepositoryPartition queryRequestOptions repositoryId
                            )

                        // The query will return fewer results than the number of referenceIds if the supplied referenceIds have duplicates.
                        //   This is normal for `grace status` (BasedOn and Latest Promotion are likely to be the same, for instance).
                        //   We need to gather the query results, and then iterate through the referenceId's to return the dto's in the same order.
                        let queryResults = Dictionary<ReferenceId, ReferenceDto>()

                        while iterator.HasMoreResults do
                            addTiming TimingFlag.BeforeStorageQuery "getReferencesByReferenceId" correlationId
                            let! results = iterator.ReadNextAsync()
                            addTiming TimingFlag.AfterStorageQuery "getReferencesByReferenceId" correlationId
                            requestCharge <- requestCharge + results.RequestCharge

                            clientElapsedTime <-
                                clientElapsedTime
                                + results.Diagnostics.GetClientElapsedTime()

                            let eventsForAllReferences = results.Resource |> Seq.toArray
                            let mutable index = 0

                            while index < eventsForAllReferences.Length do
                                let! referenceDto = projectReferenceEvents eventsForAllReferences[index].State

                                queryResults.Add(referenceDto.ReferenceId, referenceDto)
                                index <- index + 1

                        // Add the results to the list in the same order as the supplied referenceIds.
                        referenceIds
                        |> Seq.iter (fun referenceId ->
                            if queryResults.ContainsKey(referenceId) then
                                referenceDtos.Add(queryResults[referenceId]))

                        Activity
                            .Current
                            .SetTag("referenceDtos.Count", $"{referenceDtos.Count}")
                            .SetTag("clientElapsedTime", $"{clientElapsedTime}")
                            .SetTag("totalRequestCharge", $"{requestCharge}")
                        |> ignore
                    finally
                        stringBuilderPool.Return(queryText)
                | MongoDB -> ()

            return referenceDtos
        }

    /// Gets a list of BranchDtos based on BranchIds.
    let getBranchesByBranchId (repositoryId: RepositoryId) (branchIds: IEnumerable<BranchId>) (maxCount: int) includeDeleted correlationId =
        task {
            let matchingBranchIds = List<BranchId>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let mutable requestCharge = 0.0

                let branchIdStack = Queue<ReferenceId>(branchIds)

                while branchIdStack.Count > 0 do
                    let branchId = branchIdStack.Dequeue()

                    let queryDefinition =
                        QueryDefinition(
                            $"""
                            SELECT TOP @maxCount c.State[0].Event.created.branchId
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.branchId, @branchId, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                                {includeDeletedEntitiesClause includeDeleted}
                            """
                        )
                            .WithParameter("@maxCount", maxCount)
                            .WithParameter("@branchId", $"{branchId}")
                            .WithParameter("@grainType", StateName.Branch)
                            .WithParameter("@partitionKey", repositoryId)

                    let iterator = cosmosContainer.GetItemQueryIterator<BranchIdValue>(queryDefinition, requestOptions = queryRequestOptions)

                    while iterator.HasMoreResults do
                        let! results = iterator.ReadNextAsync()
                        requestCharge <- requestCharge + results.RequestCharge

                        results.Resource
                        |> Seq.iter (fun branchIdValue -> matchingBranchIds.Add(branchIdValue.branchId))

                if Activity.Current <> null then
                    Activity
                        .Current
                        .SetTag("branchDtos.Count", $"{matchingBranchIds.Count}")
                        .SetTag("totalRequestCharge", $"{requestCharge}")
                    |> ignore
            | MongoDB -> ()

            let! branchDtos = getPublicBranchDtos repositoryId matchingBranchIds correlationId

            return
                branchDtos
                    .OrderBy(fun branchDto -> branchDto.BranchName)
                    .ToArray()
        }

    /// Gets a list of child BranchDtos for a given parent branch.
    let getChildBranches (repositoryId: RepositoryId) (parentBranchId: BranchId) (maxCount: int) includeDeleted correlationId =
        task {
            let childBranchIds = List<BranchId>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let mutable requestCharge = 0.0

                try
                    let queryDefinition =
                        QueryDefinition(
                            $"""
                            SELECT TOP @maxCount c.State[0].Event.created.branchId
                            FROM c
                            WHERE STRINGEQUALS(c.State[0].Event.created.parentBranchId, @parentBranchId, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                                {includeDeletedEntitiesClause includeDeleted}
                            """
                        )
                            .WithParameter("@maxCount", maxCount)
                            .WithParameter("@parentBranchId", $"{parentBranchId}")
                            .WithParameter("@grainType", StateName.Branch)
                            .WithParameter("@partitionKey", repositoryId)

                    let iterator = cosmosContainer.GetItemQueryIterator<BranchIdValue>(queryDefinition, requestOptions = queryRequestOptions)

                    while iterator.HasMoreResults do
                        addTiming TimingFlag.BeforeStorageQuery "getChildBranches" correlationId
                        let! results = iterator.ReadNextAsync()
                        addTiming TimingFlag.AfterStorageQuery "getChildBranches" correlationId
                        requestCharge <- requestCharge + results.RequestCharge

                        results.Resource
                        |> Seq.iter (fun branchIdValue -> childBranchIds.Add(branchIdValue.branchId))

                    if (Activity.Current <> null) then
                        Activity
                            .Current
                            .SetTag("childBranches.Count", $"{childBranchIds.Count}")
                            .SetTag("totalRequestCharge", $"{requestCharge}")
                        |> ignore
                with
                | ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Error in getChildBranches. CorrelationId: {correlationId}.",
                        getCurrentInstantExtended (),
                        correlationId
                    )
            | MongoDB -> ()

            let! childBranches = getPublicBranchDtos repositoryId childBranchIds correlationId

            return
                childBranches
                    .OrderBy(fun branchDto -> branchDto.BranchName)
                    .ToArray()
        }

    /// The Orleans document id includes a prefix. The third key contains the grain GUID, then '+' and the parent's ID when the
    /// grain has one.
    let private grainGuid (value: ActorIdValue) =
        match Guid.TryParse(value.id.Split('+')[0]) with
        | true, id when id <> Guid.Empty -> Some id
        | _ -> None

    /// Deletion and updates are folded by the actor, so no SQL TOP can precede that fold.
    let internal validationSetQuery (repositoryId: RepositoryId) =
        QueryDefinition("SELECT c.PartitionKey3 AS id FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey")
            .WithParameter("@grainType", StateName.ValidationSet)
            .WithParameter("@partitionKey", repositoryId)

    /// Recorded is a single-case union serialized directly as the immutable result.
    let internal validationResultQuery (repositoryId: RepositoryId) (promotionSetId: PromotionSetId) (attempt: int) =
        QueryDefinition(
            """
            SELECT c.PartitionKey3 AS id FROM c
            WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey
                AND c.State[0].Event.PromotionSetId = @promotionSetId
                AND c.State[0].Event.StepsComputationAttempt = @attempt
            """
        )
            .WithParameter("@grainType", StateName.ValidationResult)
            .WithParameter("@partitionKey", repositoryId)
            .WithParameter("@promotionSetId", promotionSetId)
            .WithParameter("@attempt", attempt)

    /// Return accumulated validation state only after every continuation succeeds.
    let internal foldValidationPages hasMore (read: unit -> Task<'Row list>) fold initial =
        task {
            let mutable state = initial

            while hasMore () do
                let! rows = read ()
                state <- fold state rows

            return state
        }

    /// Check the projected key and the fields used by both set consumers before filtering.
    let internal matchesValidationSet repositoryId id (dto: ValidationSetDto) =
        dto.ValidationSetId = id
        && dto.RepositoryId = repositoryId
        && dto.TargetBranchId <> Guid.Empty
        && not (isNull (box dto.Rules))
        && not (isNull (box dto.Validations))

    /// The immutable result must agree with the scope selected by the query.
    let internal matchesValidationResult repositoryId promotionSetId attempt id (dto: ValidationResultDto) =
        dto.ValidationResultId = id
        && dto.RepositoryId = repositoryId
        && dto.PromotionSetId = Some promotionSetId
        && dto.StepsComputationAttempt = Some attempt
        && not (String.IsNullOrEmpty dto.ValidationName)
        && not (String.IsNullOrEmpty dto.ValidationVersion)
        && not (isNull (box dto.Output))
        && not (isNull (box dto.Output.Status))

    /// Resolve one bounded page and reject missing or mismatched actor state.
    let internal loadValidationPage matches (load: Guid -> Task<'T option>) (page: seq<ActorIdValue>) =
        task {
            let rows = ConcurrentBag<'T>()

            do!
                Parallel.ForEachAsync(
                    page,
                    fun value _ ->
                        ValueTask(
                            task {
                                let id =
                                    grainGuid value
                                    |> Option.defaultWith (fun () -> invalidOp "Invalid validation grain id.")

                                let! row = load id

                                match row with
                                | Some dto when not (isNull (box dto)) && matches id dto -> rows.Add dto
                                | Some _ -> invalidOp $"Invalid validation state for {id}."
                                | None -> invalidOp $"Missing validation state for {id}."
                            }
                        )
                )

            return List.ofSeq rows
        }

    /// A projected id must resolve before its page can contribute to a complete read.
    let private readValidations (query: QueryDefinition) matches (load: Guid -> Task<'T option>) fold initial =
        task {
            if actorStateStorageProvider <> AzureCosmosDb then
                invalidOp "Validation storage is unavailable."

            use iterator = cosmosContainer.GetItemQueryIterator<ActorIdValue>(query, requestOptions = QueryRequestOptions(MaxItemCount = 100))

            /// Resolve one bounded page, propagating both query and actor failures.
            let read () =
                task {
                    let! page = iterator.ReadNextAsync()
                    return! loadValidationPage matches load page.Resource
                }

            return! foldValidationPages (fun () -> iterator.HasMoreResults) read fold initial
        }

    /// Retain only matching live sets until successful exhaustion permits notification dispatch.
    let internal collectValidationSets eligible previous (rows: ValidationSetDto list) =
        (rows
         |> List.filter (fun dto -> dto.DeletedAt.IsNone && eligible dto))
        @ previous

    /// Keep one representative per required name and version, preserving newest-first precedence.
    let internal collectRequirements branch previous (rows: ValidationSetDto list) =
        let current =
            rows
            |> List.filter (fun dto ->
                dto.DeletedAt.IsNone
                && dto.TargetBranchId = branch)
            |> List.collect (fun dto ->
                dto.Validations
                |> List.filter (fun v -> v.RequiredForApply)
                |> List.map (fun v -> dto.CreatedAt, dto.ValidationSetId, v))

        (current @ previous)
        |> List.sortWith (fun (a, idA, _) (b, idB, _) ->
            let time = compare b a
            if time <> 0 then time else compare idA idB)
        |> List.distinctBy (fun (_, _, v) -> $"{v.Name.Trim().ToLowerInvariant()}::{v.Version.Trim().ToLowerInvariant()}")

    /// Share one Repository scan between the two caller-specific folds.
    let private foldValidationSets (repositoryId: RepositoryId) fold correlationId =
        /// Read the current state, including any deletion.
        let load id =
            (ValidationSet.CreateActorProxy id repositoryId correlationId)
                .Get correlationId

        readValidations (validationSetQuery repositoryId) (matchesValidationSet repositoryId) load fold []

    /// Order matching notifications independently of page or actor completion order.
    let internal orderValidationSets (rows: ValidationSetDto list) =
        rows
        |> List.sortWith (fun a b ->
            let time = compare b.CreatedAt a.CreatedAt
            if time <> 0 then time else compare a.ValidationSetId b.ValidationSetId)

    /// Resolve all matching notifications before dispatch begins.
    let getValidationSets repositoryId eligible correlationId =
        task {
            let! matches = foldValidationSets repositoryId (collectValidationSets eligible) correlationId
            return orderValidationSets matches
        }

    /// Resolve only the distinct requirements for this Branch.
    let internal getRequiredValidations repositoryId branch correlationId =
        task {
            let! requirements = foldValidationSets repositoryId (collectRequirements branch) correlationId
            return requirements |> List.map (fun (_, _, v) -> v)
        }

    /// A matching pass on any page discharges the requirement for the rest of this read.
    let internal remainingValidations promotionSetId attempt (pending: Validation list) (rows: ValidationResultDto list) =
        pending
        |> List.filter (fun validation ->
            rows
            |> List.exists (fun result ->
                result.PromotionSetId = Some promotionSetId
                && result.StepsComputationAttempt = Some attempt
                && result.Output.Status = ValidationStatus.Pass
                && String.Equals(result.ValidationName, validation.Name, StringComparison.OrdinalIgnoreCase)
                && String.Equals(result.ValidationVersion, validation.Version, StringComparison.OrdinalIgnoreCase))
            |> not)

    /// Keep only outstanding requirements, independent of the number or order of results.
    let getMissingValidations repositoryId promotionSetId attempt required correlationId =
        /// Load the immutable result for the projected grain.
        let load id =
            (ValidationResult.CreateActorProxy id repositoryId correlationId)
                .Get correlationId

        readValidations
            (validationResultQuery repositoryId promotionSetId attempt)
            (matchesValidationResult repositoryId promotionSetId attempt)
            load
            (remainingValidations promotionSetId attempt)
            required

    /// Returns work item id by number data from Services storage or actor state.
    let getWorkItemIdByNumber (repositoryId: RepositoryId) (workItemNumber: WorkItemNumber) (correlationId: CorrelationId) =
        task {
            match actorStateStorageProvider with
            | Unknown -> return None
            | AzureCosmosDb ->
                try
                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT TOP 1 c.PartitionKey3 AS id
                            FROM c
                            WHERE c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                                AND c.State[0].Event.created.workItemNumber = @workItemNumber
                            """
                        )
                            .WithParameter("@grainType", StateName.WorkItem)
                            .WithParameter("@partitionKey", $"{repositoryId}")
                            .WithParameter("@workItemNumber", workItemNumber)

                    use iterator = cosmosContainer.GetItemQueryIterator<ActorIdValue>(queryDefinition, requestOptions = queryRequestOptions)
                    let! row = firstStoredRow iterator
                    return Option.bind grainGuid row
                with
                | ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Error in getWorkItemIdByNumber. CorrelationId: {correlationId}; RepositoryId: {repositoryId}; WorkItemNumber: {workItemNumber}.",
                        getCurrentInstantExtended (),
                        correlationId,
                        repositoryId,
                        workItemNumber
                    )

                    return None
            | MongoDB -> return None
        }

    /// Gets a list of reminders for a repository, with optional filtering.
    let getReminders
        (graceIds: GraceIds)
        (maxCount: int)
        (reminderTypeFilter: string option)
        (actorNameFilter: string option)
        (dueAfter: Instant option)
        (dueBefore: Instant option)
        (correlationId: CorrelationId)
        =
        task {
            let reminders = List<ReminderDto>()

            match actorStateStorageProvider with
            | Unknown -> ()
            | AzureCosmosDb ->
                let indexMetrics = stringBuilderPool.Get()
                let requestCharge = stringBuilderPool.Get()

                try
                    try
                        // Build the query dynamically based on provided filters
                        let queryBuilder = StringBuilder()

                        queryBuilder.Append(
                            """
                            SELECT TOP @maxCount c.State.Reminder
                            FROM c
                            WHERE STRINGEQUALS(c.State.Reminder.OwnerId, @ownerId, true)
                                AND STRINGEQUALS(c.State.Reminder.OrganizationId, @organizationId, true)
                                AND STRINGEQUALS(c.State.Reminder.RepositoryId, @repositoryId, true)
                                AND c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                            """
                        )
                        |> ignore

                        // Add optional filters
                        if
                            reminderTypeFilter.IsSome
                            && not (String.IsNullOrEmpty(reminderTypeFilter.Value))
                        then
                            queryBuilder.Append(" AND STRINGEQUALS(c.State.Reminder.ReminderType, @reminderType, true)")
                            |> ignore

                        if
                            actorNameFilter.IsSome
                            && not (String.IsNullOrEmpty(actorNameFilter.Value))
                        then
                            queryBuilder.Append(" AND STRINGEQUALS(c.State.Reminder.ActorName, @actorName, true)")
                            |> ignore

                        if dueAfter.IsSome then
                            queryBuilder.Append(" AND c.State.Reminder.ReminderTime >= @dueAfter")
                            |> ignore

                        if dueBefore.IsSome then
                            queryBuilder.Append(" AND c.State.Reminder.ReminderTime <= @dueBefore")
                            |> ignore

                        queryBuilder.Append(" ORDER BY c.State.Reminder.ReminderTime ASC")
                        |> ignore

                        let queryDefinition =
                            QueryDefinition(queryBuilder.ToString())
                                .WithParameter("@maxCount", maxCount)
                                .WithParameter("@ownerId", graceIds.OwnerIdString)
                                .WithParameter("@organizationId", graceIds.OrganizationIdString)
                                .WithParameter("@repositoryId", graceIds.RepositoryIdString)
                                .WithParameter("@grainType", StateName.Reminder)
                                .WithParameter("@partitionKey", StateName.Reminder)

                        // Add optional parameters
                        if
                            reminderTypeFilter.IsSome
                            && not (String.IsNullOrEmpty(reminderTypeFilter.Value))
                        then
                            queryDefinition.WithParameter("@reminderType", reminderTypeFilter.Value)
                            |> ignore

                        if
                            actorNameFilter.IsSome
                            && not (String.IsNullOrEmpty(actorNameFilter.Value))
                        then
                            queryDefinition.WithParameter("@actorName", actorNameFilter.Value)
                            |> ignore

                        if dueAfter.IsSome then
                            queryDefinition.WithParameter("@dueAfter", dueAfter.Value.ToUnixTimeTicks())
                            |> ignore

                        if dueBefore.IsSome then
                            queryDefinition.WithParameter("@dueBefore", dueBefore.Value.ToUnixTimeTicks())
                            |> ignore

                        let iterator = cosmosContainer.GetItemQueryIterator<ReminderValue>(queryDefinition, requestOptions = queryRequestOptions)

                        while iterator.HasMoreResults do
                            let! results = iterator.ReadNextAsync()

                            indexMetrics.Append($"{results.IndexMetrics}, ")
                            |> ignore

                            requestCharge.Append($"{results.RequestCharge:F3}, ")
                            |> ignore

                            let reminderValues = results.Resource

                            reminderValues
                            |> Seq.iter (fun reminderValue -> reminders.Add(reminderValue.Reminder))

                        if (indexMetrics.Length >= 2)
                           && (requestCharge.Length >= 2)
                           && Activity.Current <> null then
                            Activity
                                .Current
                                .SetTag("indexMetrics", $"{indexMetrics.Remove(indexMetrics.Length - 2, 2)}")
                                .SetTag("requestCharge", $"{requestCharge.Remove(requestCharge.Length - 2, 2)}")
                            |> ignore
                    with
                    | ex ->
                        log.LogError(
                            ex,
                            "{CurrentInstant}: Error in getReminders. CorrelationId: {correlationId}.",
                            getCurrentInstantExtended (),
                            correlationId
                        )
                finally
                    stringBuilderPool.Return(indexMetrics)
                    stringBuilderPool.Return(requestCharge)
            | MongoDB -> ()

            logToConsole $"Found {reminders.Count} reminders for RepositoryId {graceIds.RepositoryIdString}."
            logToConsole $"Reminders: {serialize reminders}."
            return reminders.ToArray()
        }

    /// Gets a single reminder by its ID.
    let getReminderById (reminderId: ReminderId) (correlationId: CorrelationId) =
        task {
            let reminderActorProxy = Reminder.CreateActorProxy reminderId correlationId
            let! exists = reminderActorProxy.Exists correlationId

            if exists then
                let! reminderDto = reminderActorProxy.Get correlationId
                return Some reminderDto
            else
                return None
        }

    /// Deletes a reminder by its ID.
    let deleteReminder (reminderId: ReminderId) (correlationId: CorrelationId) =
        task {
            let reminderActorProxy = Reminder.CreateActorProxy reminderId correlationId
            let! exists = reminderActorProxy.Exists correlationId

            if exists then
                do! reminderActorProxy.Delete correlationId
                return Ok()
            else
                return Error "Reminder not found."
        }

    /// Creates a new reminder actor instance.
    let createReminder (reminderDto: ReminderDto) =
        task {
            let reminderActorProxy = Reminder.CreateActorProxy reminderDto.ReminderId reminderDto.CorrelationId
            do! reminderActorProxy.Create reminderDto reminderDto.CorrelationId
        }
        :> Task

    /// Gets the CorrelationId from an Orleans grain's RequestContext.
    let getCorrelationId () =
        match RequestContext.Get(Constants.CorrelationId) with
        | :? string as s -> s
        | _ -> String.Empty

    /// Gets the ActorName from an Orleans grain's RequestContext.
    let getActorName () =
        match RequestContext.Get(Constants.ActorNameProperty) with
        | :? string as s -> s
        | _ -> String.Empty

    /// Gets the CurrentCommand from an Orleans grain's RequestContext.
    let getCurrentCommand () =
        match RequestContext.Get(Constants.CurrentCommandProperty) with
        | :? string as s -> s
        | _ -> String.Empty

    /// Gets the OrganizationId from an Orleans grain's RequestContext.
    let getOrganizationId () =
        match RequestContext.Get(nameof OrganizationId) with
        | :? OrganizationId as organizationId -> organizationId
        | _ -> Guid.Empty

    /// Gets the RepositoryId that the caller's actor proxy set in the Orleans RequestContext. A missing value raises,
    ///   because an empty RepositoryId would silently read and write state in the wrong partition.
    let getRepositoryId () =
        match RequestContext.Get(nameof RepositoryId) with
        | :? RepositoryId as repositoryId when repositoryId <> RepositoryId.Empty -> repositoryId
        | _ -> invalidOp "The Orleans RequestContext has no RepositoryId. Create the grain's proxy with ActorProxy in the same async flow that calls it."

    /// Gets a message that says whether an actor's state was retrieved from the database.
    let getActorActivationMessage recordExists = if recordExists then "Retrieved from database" else "Not found in database"

    /// Logs the activation of an actor.
    let logActorActivation (log: ILogger) (grainIdentity: string) (activationStartTime: Instant) (message: string) =
        log.LogInformation(
            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Activated {GrainIdentity}. {message}.",
            getCurrentInstantExtended (),
            getMachineName,
            (getDurationRightAligned_ms activationStartTime),
            getCorrelationId (),
            grainIdentity,
            message
        )

/// What a grain activation knows about its last state write. A write can fail after storage committed it, when only its
/// reply was lost, and a read right after it can come from a replica that hasn't caught up. So neither the failure nor
/// a reload proves what storage holds.
module StateWriteOutcome =

    /// What this activation knows about storage after its last state write.
    type Knowledge =
        /// Storage holds this activation's state, and its ETag is current.
        | Known
        /// The last write failed, and storage may or may not hold it.
        | Unknown
        /// A conditional rewrite lost. Keep the original ETag across lagging or missing reads.
        | AwaitingRead of originalEtag: string

    /// Both callers append one event per write. A different ETag alone could be an older replica.
    /// Require a stored list that advanced past the pre-write count, whether this activation or another won.
    let private refreshAsync (state: IPersistentState<List<'Event>>) originalEtag =
        task {
            let intended = List<'Event>(state.State)
            do! state.ReadStateAsync()

            if state.RecordExists
               && not (String.IsNullOrEmpty state.Etag)
               && state.Etag <> originalEtag
               && not (isNull state.State)
               && state.State.Count >= intended.Count then
                return Known
            else
                state.State <- intended
                return AwaitingRead originalEtag
        }

    /// Retry an ambiguous append under its original ETag. If another write already committed, read
    /// the saved events before deciding what to do next. First writes have no ETag to retry against.
    let resolveAsync (state: IPersistentState<List<'Event>>) (knowledge: Knowledge) =
        task {
            match knowledge with
            | Known -> return Known
            | AwaitingRead originalEtag -> return! refreshAsync state originalEtag
            | Unknown ->
                let originalEtag = state.Etag

                if String.IsNullOrEmpty originalEtag then
                    do! state.ReadStateAsync()
                    return Known
                else
                    try
                        do! state.WriteStateAsync()
                        return Known
                    with
                    | :? Orleans.Storage.InconsistentStateException -> return! refreshAsync state originalEtag
        }
