namespace Grace.Server

#nowarn "44"

open Grace.Actors.Constants
open Grace.Actors.BranchRelationships
open Grace.Types.Branch
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Server.ApplicationContext
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Microsoft.Extensions.DependencyInjection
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

    /// Provides partition keys for grains based on their type and context when Orleans is used with Cosmos DB.
    type GracePartitionKeyProvider() =
        let log = loggerFactory.CreateLogger("OrleansFilters.Server")

        interface Cosmos.IPartitionKeyProvider with
            /// Chooses the Orleans request-context partition key used by grain-call filters.
            member _.GetPartitionKey(grainType: string, grainId: GrainId) =
                ValueTask<string>(
                    task {
                        //logToConsole $"****GracePartitionKeyProvider: grainType: {grainType}; grainId: {grainId}."

                        /// Orleans carries the caller's RequestContext to the silo that activates the grain, so any silo can read this.
                        let repositoryId () = $"{getRepositoryId ()}"
                        /// Implements first grain key segment for the server request pipeline.
                        let firstGrainKeySegment () = $"{grainId.Key}".Split('|')[0]

                        /// Reads the parent's ID from the grain's own key, so no request can choose where the record is read or written.
                        let parentKey () =
                            let mutable parentId: string = null
                            grainId.GetGuidKey(&parentId) |> ignore

                            match Guid.TryParse parentId with
                            | true, id when id <> Guid.Empty -> $"{id}"
                            | _ -> invalidOp $"Grain {grainId} has no parent ID in its key. Create its proxy with ActorProxy."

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
                            | StateName.PromotionSet -> repositoryId ()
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
                            // Keyed by the grain's own RepositoryId, so no request can choose which Repository's rules are read.
                            | StateName.WebhookRules -> $"{grainId.GetGuidKey()}"
                            | StateName.WorkItem -> parentKey ()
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

    /// Resolve Branch ids using exactly the provider used for Orleans activation reads.
    type private BranchDocumentIds(options: Microsoft.Extensions.Options.IOptions<Orleans.Configuration.ClusterOptions>) =
        let ids = Cosmos.DefaultDocumentIdProvider(options)

        interface IDocumentIds with
            member _.Id grain = ids.GetId(StateName.Branch, grain)

    /// Keep Orleans reads and other grain types unchanged. Write the index in the same item as the events.
    type private BranchStorage(inner: Storage.IGrainStorage, ids: IDocumentIds) =
        interface Storage.IGrainStorage with
            member _.ReadStateAsync<'T>(name, grain, state: IGrainState<'T>) = inner.ReadStateAsync(name, grain, state)

            member _.WriteStateAsync<'T>(name, grain, state: IGrainState<'T>) : Task =
                if name <> StateName.Branch then
                    inner.WriteStateAsync(name, grain, state)
                else
                    task {
                        let repository = getRepositoryId ()
                        let id = ids.Id grain
                        let events = unbox<List<BranchEvent>> (box state.State)
                        let document = envelope repository grain id events
                        let! version = write repository grain id state.ETag document
                        state.ETag <- version
                        state.RecordExists <- true
                    }
                    :> Task

            member _.ClearStateAsync<'T>(name, grain, state: IGrainState<'T>) : Task =
                if name <> StateName.Branch then
                    inner.ClearStateAsync(name, grain, state)
                else
                    task {
                        let repository = getRepositoryId ()
                        let id = ids.Id grain
                        require (not (String.IsNullOrWhiteSpace state.ETag))
                        let! version = write repository grain id state.ETag (envelope repository grain id null)
                        state.ETag <- version
                        state.State <- unbox<'T> (box (List<BranchEvent>()))
                        state.RecordExists <- false
                    }
                    :> Task

    type ISiloBuilder with

        /// Registers the Cosmos DB storage that Grace's actors save through. Every actor save passes through the wrapper that
        /// retires the actor when the save fails (Issue #1674). Grace Server and the silo tests both call this.
        member silo.AddGraceActorStorage(configure: Cosmos.CosmosGrainStorageOptions -> unit) =
            // Only the wrapper asks for the storage under this name. Actors ask for GraceActorStorage.
            let cosmosStorage = "cosmosactorstorage"

            silo.Services.AddKeyedSingleton<Cosmos.IDocumentIdProvider, GraceDocumentIdProvider>(cosmosStorage)
            |> ignore

            silo.Services.AddSingleton<IDocumentIds, BranchDocumentIds>()
            |> ignore

            silo.Services.AddSingleton<IStore, CosmosStore>()
            |> ignore

            Grace.Actors.RetireOnFailedSave.addStorage silo.Services Constants.GraceActorStorage Constants.backoffWithJitter (fun services ->
                BranchStorage(services.GetRequiredKeyedService<Storage.IGrainStorage> cosmosStorage, services.GetRequiredService<IDocumentIds>()))

            silo.AddCosmosGrainStorage(cosmosStorage, configure)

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
