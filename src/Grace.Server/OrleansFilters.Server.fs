namespace Grace.Server

#nowarn "44"

open Grace.Actors.Constants
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Server.ApplicationContext
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Hosting
open Orleans.Persistence
open Orleans.Runtime
open System
open System.Diagnostics
open System.Linq
open System.Threading.Tasks
open FSharpPlus.Data
open System.Collections.Generic
open Grace.Shared.Parameters

/// Contains Grace Server orleans behavior and supporting helpers.
module Orleans =

    /// A peer can read persistent state before the incoming grain filter runs.
    module internal PromotionSetPartition =
        let private key = "Grace.PromotionSet.Partition"

        /// Carry the resolved repository only for the duration of this grain call.
        let invoke (grainId: GrainId) (repositoryId: RepositoryId) (call: unit -> Task<'T>) =
            task {
                let previous = RequestContext.Get key
                RequestContext.Set(key, struct (grainId, repositoryId))

                try
                    return! call ()
                finally
                    if isNull previous then
                        RequestContext.Remove key |> ignore
                    else
                        RequestContext.Set(key, previous)
            }

        /// Orleans forwards context to nested calls, so compare both grain type and key.
        let tryRepositoryId (grainId: GrainId) =
            match RequestContext.Get key with
            | :? (struct (GrainId * RepositoryId)) as pair ->
                let struct (requested, repositoryId) = pair
                if requested = grainId then Some repositoryId else None
            | _ -> None

    /// Provides partition keys for grains based on their type and context when Orleans is used with Cosmos DB.
    type GracePartitionKeyProvider internal (getCache: unit -> Microsoft.Extensions.Caching.Memory.IMemoryCache) =
        /// Resolve the server cache at lookup time, as before.
        new() = GracePartitionKeyProvider(fun () -> memoryCache)

        interface Cosmos.IPartitionKeyProvider with
            /// Chooses the Orleans request-context partition key used by grain-call filters.
            member _.GetPartitionKey(grainType: string, grainId: GrainId) =
                ValueTask<string>(
                    task {
                        //logToConsole $"****GracePartitionKeyProvider: grainType: {grainType}; grainId: {grainId}."

                        let orleansContext =
                            match (getCache ()).GetOrleansContextEntry(grainId) with
                            | Some orleansContext -> orleansContext
                            | None -> Dictionary<string, obj>()

                        //orleansContext
                        //|> Seq.iter (fun kvp -> logToConsole $"**** - {kvp.Key}: {kvp.Value}")

                        /// Implements repository id for the server request pipeline.
                        let repositoryId () = $"{orleansContext[nameof RepositoryId]}"
                        /// Implements first grain key segment for the server request pipeline.
                        let firstGrainKeySegment () = $"{grainId.Key}".Split('|')[0]

                        let partitionKey =
                            match grainType with
                            | StateName.AccessControl -> Grace.Actors.AccessControl.getPartitionScope (grainId.Key.ToString())
                            | StateName.Branch -> repositoryId ()
                            | StateName.Diff -> repositoryId ()
                            | StateName.DirectoryAppearance -> repositoryId ()
                            | StateName.DirectoryVersion -> repositoryId ()
                            // Each dedupe index record is its own partition, so every read and write is a point operation.
                            | StateName.DedupeManifest -> grainId.Key.ToString()
                            | StateName.DedupeBlockWindows -> grainId.Key.ToString()
                            | StateName.DedupeTokenPosting -> grainId.Key.ToString()
                            | StateName.FileAppearance -> repositoryId ()
                            | StateName.NamedSection -> repositoryId ()
                            | StateName.Organization -> StateName.Organization
                            | StateName.Owner -> StateName.Owner
                            | StateName.PersonalAccessToken -> grainId.Key.ToString()
                            | StateName.Policy -> repositoryId ()
                            | StateName.PromotionSet ->
                                match PromotionSetPartition.tryRepositoryId grainId with
                                | Some resolved -> string resolved
                                | None -> repositoryId ()
                            | StateName.PromotionQueue -> repositoryId ()
                            | StateName.RepositoryContentCounter -> firstGrainKeySegment ()
                            | StateName.RepositoryStorageMeter -> firstGrainKeySegment ()
                            | StateName.ValidationSet -> repositoryId ()
                            | StateName.ValidationResult -> repositoryId ()
                            | StateName.Artifact -> repositoryId ()
                            | StateName.ApprovalRequest -> repositoryId ()
                            | StateName.ApprovalRequestIndex -> repositoryId ()
                            | StateName.ContentBlockMetadata -> firstGrainKeySegment ()
                            | StateName.ManifestContributionWorkflow -> firstGrainKeySegment ()
                            | StateName.Reference -> repositoryId ()
                            | StateName.Reminder -> StateName.Reminder
                            // Keyed by the grain's own ID, so no request can choose where a repository's record is read or written.
                            | StateName.Repository -> $"{grainId.GetGuidKey()}"
                            | StateName.RepositoryPermission -> repositoryId ()
                            | StateName.Review -> repositoryId ()
                            | StateName.User -> StateName.User
                            | StateName.UploadSession -> repositoryId ()
                            | StateName.WorkItem -> repositoryId ()
                            | StateName.WorkItemNumberCounter -> repositoryId ()
                            | _ ->
                                raise (
                                    ArgumentException(
                                        $"In {typeof<GracePartitionKeyProvider>.Name}.GetPartitionKey: No partition key assigned for grain type: {grainType}."
                                    )
                                )

                                String.Empty

                        let correlationid = getCorrelationId ()

                        //logToConsole
                        //    $"****GracePartitionKeyProvider: correlationId: {correlationid}; grainType: {grainType}; grainId: {grainId}; partitionKey: {partitionKey}."

                        return partitionKey
                    }
                )

    /// Keeps the Orleans document id independent of the scope, persisted type and complete grain key.
    type GraceDocumentIdProvider(options: Microsoft.Extensions.Options.IOptions<Orleans.Configuration.ClusterOptions>, scopes: Cosmos.IPartitionKeyProvider) =
        let ids = Cosmos.DefaultDocumentIdProvider(options)

        interface Cosmos.IDocumentIdProvider with
            member _.GetDocumentIdentifiers(grainType, grainId) =
                ValueTask<struct (string * string)>(
                    task {
                        let! scope = scopes.GetPartitionKey(grainType, grainId)
                        return struct (ids.GetId(grainType, grainId), scope)
                    }
                )

            member _.GetDocumentKey(grainType, grainId) =
                ValueTask<Cosmos.CosmosDocumentKey>(
                    task {
                        let! scope = scopes.GetPartitionKey(grainType, grainId)

                        let values =
                            [|
                                scope
                                grainType
                                grainId.Key.ToString()
                            |]

                        return Cosmos.CosmosDocumentKey(ids.GetId(grainType, grainId), values)
                    }
                )

    /// Centralizes pre‑ and post‑invoke behavior for all grains.
    type CorrelationLoggingFilter() =
        let log = loggerFactory.CreateLogger("OrleansFilters.Server")

        interface IIncomingGrainCallFilter with
            /// Adds request partition metadata around Orleans grain calls before invoking the next filter.
            member _.Invoke(context: IIncomingGrainCallContext) =
                task {
                    let correlationId = getCorrelationId ()
                    let actorName = getActorName ()

                    let sb = stringBuilderPool.Get()

                    if not <| isNull (RequestContext.Entries) then
                        RequestContext.Keys
                        |> Seq.iter (fun key ->
                            logToConsole $"RequestContext: {key}"

                            let blah =
                                match RequestContext.Get(key) with
                                | :? string as s -> s
                                | _ -> String.Empty

                            sb.Append($"{key} = {blah}; ") |> ignore)

                        log.LogInformation("RequestContext: {RequestContext}", sb)
                        stringBuilderPool.Return(sb)

                    let grainType = $"{context.TargetId.Type}"
                    let grainId = $"{context.TargetId.Key}"
                    let log = loggerFactory.CreateLogger(grainType)
                    use _scope = log.BeginScope("Grain {GrainType}/{GrainId}", grainType, grainId)

                    log.LogTrace(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Reminder {ActorName}.{MethodName}; GrainId: {Id}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        actorName,
                        context.InterfaceMethod.Name,
                        grainId
                    )

                    let actorStartTime = getCurrentInstant ()

                    try
                        // Invoke the grain method.
                        do! context.Invoke()
                    with
                    | ex ->
                        // Log the exception if it occurs during the grain method invocation.
                        let duration_ms = getDurationRightAligned_ms actorStartTime

                        log.LogError(
                            ex,
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Exception in {ActorName}.{MethodName}; GrainId: {Id}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            correlationId,
                            actorName,
                            context.InterfaceMethod.Name,
                            grainId
                        )

                    let command = getCurrentCommand ()

                    let duration_ms = getDurationRightAligned_ms actorStartTime
                    //if not <| String.IsNullOrEmpty(actorName) then
                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {ActorName}.{MethodName};{Command} GrainId: {Id}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        actorName,
                        context.InterfaceMethod.Name,
                        command,
                        grainId
                    )
                }
