namespace Grace.Server.Unit.Tests

// The pinned provider still constructs its document ids from the deprecated IPartitionKeyProvider.
#nowarn "44"

open Grace.Actors.Interfaces
open Grace.Server.Tests
open Grace.Shared
open Grace.Shared.Parameters.Repository
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Repository
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Logging.Abstractions
open Microsoft.Extensions.Options
open NUnit.Framework
open Orleans
open Orleans.Configuration
open Orleans.Persistence.Cosmos
open Orleans.Runtime
open Orleans.Serialization.Activators
open Orleans.Serialization.Serializers
open Orleans.Storage
open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

/// The answer the provider reads back after a point write.
type private StoredItemResponse<'T>(resource: 'T, etag: string) =
    inherit ItemResponse<'T>()
    override _.Resource = resource
    override _.ETag = etag

/// The saved items as JSON. Writes keep exactly the properties the serializer sent. A query returns only the properties
/// its SELECT clause names, and omits the ones an item lacks, as Cosmos does.
module private ArtifactItems =

    /// Answers the diagnostic's partition query from the saved items.
    let answer (items: Dictionary<string, JsonObject>) (query: QueryDefinition) =
        let parameters =
            query.GetQueryParameters()
            |> Seq.map (fun struct (name, value) -> name, string value)
            |> dict

        let selected =
            Regex.Matches(query.QueryText.Substring(0, query.QueryText.IndexOf " FROM "), @"c\.(\w+)")
            |> Seq.map (fun property -> property.Groups[1].Value)
            |> Seq.toArray

        let rows =
            items.Values
            |> Seq.filter (fun item ->
                item[ "PartitionKey" ].GetValue<string>() = parameters["@partitionKey"]
                && item[ "PartitionKey2" ].GetValue<string>() = parameters["@grainType"])
            |> Seq.map (fun item ->
                let row = JsonObject()

                for name in selected do
                    if item.ContainsKey name then
                        row[name] <- (if isNull item[name] then null else item[ name ].DeepClone())

                box (JsonSerializer.SerializeToElement row))
            |> Seq.toArray

        [ Ok rows ]

/// Stores what the Orleans provider writes and serves the diagnostic's query over it.
type private ArtifactItemContainer(items: Dictionary<string, JsonObject>) =
    inherit RecordingCosmosContainer(ArtifactItems.answer items)
    let mutable writes = 0

    /// The point writes received so far.
    member _.Writes = writes

    /// Saves one item under a new ETag.
    member private _.Save<'T>(item: 'T) =
        writes <- writes + 1
        let etag = $"\"{writes}\""

        let node =
            JsonSerializer
                .SerializeToNode(item, Constants.JsonSerializerOptions)
                .AsObject()

        node["_etag"] <- JsonValue.Create etag
        items[node[ "id" ].GetValue<string>()] <- node
        Task.FromResult(StoredItemResponse<'T>(item, etag) :> ItemResponse<'T>)

    override this.CreateItemAsync<'T>(item: 'T, _: Nullable<PartitionKey>, _: ItemRequestOptions, _: CancellationToken) : Task<ItemResponse<'T>> =
        this.Save item

    override this.ReplaceItemAsync<'T>(item: 'T, _: string, _: Nullable<PartitionKey>, _: ItemRequestOptions, _: CancellationToken) : Task<ItemResponse<'T>> =
        this.Save item

/// Runs the Artifact size route over records saved and cleared by the pinned Orleans Cosmos provider.
[<NonParallelizable>]
type ArtifactSizeClearedRecordTests() =

    /// Physical cleanup clears an Artifact's state, and the provider keeps the item without a `State`. Those records must
    /// count as empty, while an item that is merely missing its `State` still yields no quantity.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.``cleared records count as empty and unreadable ones still yield no quantity``() =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            let repository =
                { RepositoryDto.Default with
                    OwnerId = Guid.NewGuid()
                    OrganizationId = Guid.NewGuid()
                    RepositoryId = Guid.NewGuid()
                    UpdatedAt = Some(getCurrentInstant ())
                }

            let items = Dictionary<string, JsonObject>()
            let container = new ArtifactItemContainer(items)
            let clusterOptions = Options.Create(ClusterOptions(ServiceId = "grace/test", ClusterId = "grace"))

            let scopes =
                { new IPartitionKeyProvider with
                    member _.GetPartitionKey(_, _) = ValueTask<string>(string repository.RepositoryId)
                }

            let activators =
                { new IActivatorProvider with
                    member _.GetActivator<'T>() =
                        { new IActivator<'T> with
                            member _.Create() = Activator.CreateInstance<'T>()
                        }
                }

            let provider =
                CosmosGrainStorage(
                    "test",
                    CosmosGrainStorageOptions(PartitionKeyLevelCount = 3),
                    NullLoggerFactory.Instance,
                    null,
                    clusterOptions,
                    Grace.Server.Orleans.GraceDocumentIdProvider(clusterOptions, scopes),
                    activators
                )

            typeof<CosmosGrainStorage>
                .GetField("_container", BindingFlags.NonPublic ||| BindingFlags.Instance)
                .SetValue(provider, container)

            let storage = provider :> IGrainStorage
            let stateName = Grace.Actors.Constants.StateName.Artifact

            /// Saves a new Artifact's Created event, and returns what is needed to clear it.
            let save size =
                task {
                    let artifactId = Guid.NewGuid()

                    let metadata =
                        { ArtifactMetadata.Default with
                            ArtifactId = artifactId
                            OwnerId = repository.OwnerId
                            OrganizationId = repository.OrganizationId
                            RepositoryId = repository.RepositoryId
                            BlobPath = $"grace-artifacts/{artifactId}"
                            Size = size
                            CreatedAt = getCurrentInstant ()
                            CreatedBy = "tester"
                        }

                    let created = ArtifactEvent.FromMetadata(ArtifactEventNames.Created, metadata, EventMetadata.New "create" "tester")
                    let grainId = GrainExtensions.GetGrainId(silo.GrainFactory.GetGrain<IArtifactActor>(artifactId))
                    let state = GrainState<List<ArtifactEvent>>(List<ArtifactEvent>([ created ]))
                    do! storage.WriteStateAsync(stateName, grainId, state)
                    return grainId, state
                }

            /// Calls the route's handler and checks that it reads once and writes nothing.
            let diagnose () =
                task {
                    let writes, queries = container.Writes, container.Received.Count
                    let context = EntityNotFoundAnswers.createContext []

                    let parameters =
                        GetRepositoryParameters(
                            OwnerId = string repository.OwnerId,
                            OrganizationId = string repository.OrganizationId,
                            RepositoryId = string repository.RepositoryId
                        )

                    let services = context.RequestServices

                    // The host gives the handler the same cluster options as the storage provider.
                    context.RequestServices <-
                        { new IServiceProvider with
                            member _.GetService kind =
                                if kind = typeof<IOptions<ClusterOptions>> then
                                    box clusterOptions
                                else
                                    services.GetService kind
                        }

                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
                    let! answer = EntityNotFoundAnswers.run Grace.Server.Artifact.DiagnoseSize context
                    Assert.That(container.Writes, Is.EqualTo writes)
                    Assert.That(container.Received.Count, Is.EqualTo(queries + 1))
                    return answer
                }

            /// Requires a complete answer with these quantities.
            let expectQuantity (bytes: int64) (count: int64) =
                task {
                    let! answer = diagnose ()
                    Assert.That(answer.Status, Is.EqualTo 200, answer.Body)
                    use body = JsonDocument.Parse answer.Body
                    let result = body.RootElement.GetProperty "ReturnValue"

                    Assert.That(
                        result
                            .GetProperty("DeclaredArtifactBytes")
                            .GetInt64(),
                        Is.EqualTo bytes
                    )

                    Assert.That(
                        result
                            .GetProperty("DistinctArtifactCount")
                            .GetInt64(),
                        Is.EqualTo count
                    )
                }

            /// Recognizes the existing refusal, which carries no quantity.
            let isRefusal (answer: WrittenAnswer) =
                answer.Status = 400
                && EntityNotFoundAnswers.messageOf answer.Body = "Repository scope or retained Artifact source is invalid; no quantity was produced."
                && not (answer.Body.Contains "DeclaredArtifactBytes")

            /// Requires the existing refusal.
            let expectRefusal () =
                task {
                    let! answer = diagnose ()
                    Assert.That(isRefusal answer, Is.True, answer.Body)
                }

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IRepositoryActor> then
                        box (ActorTestHarness.dispatchProxy<IRepositoryActor> (fun _ _ -> box (Task.FromResult repository)))
                    else
                        box (silo.GrainFactory.GetGrain(kind, unbox<Guid> key)))

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! removedId, removed = save 5L
                            let! liveId, live = save 13L
                            do! expectQuantity 18L 2L

                            do! storage.ClearStateAsync(stateName, removedId, removed)

                            let cleared =
                                items.Values
                                |> Seq.find (fun item -> not (item.ContainsKey "State"))

                            TestContext.Out.WriteLine $"Cleared item: {cleared.ToJsonString()}"
                            do! expectQuantity 13L 1L

                            do! storage.ClearStateAsync(stateName, liveId, live)
                            do! expectQuantity 0L 0L

                            // The same item with an explicit null is unknown.
                            cleared["State"] <- null
                            do! expectRefusal ()
                            cleared.Remove "State" |> ignore

                            // So is one with any identity the provider would not have written.
                            let clearedId = cleared[ "id" ].GetValue<string>()
                            let key = cleared[ "PartitionKey3" ].GetValue<string>()
                            Assert.That(clearedId, Is.EqualTo $"grace~0test__artifactactor_{key}")

                            let malformed =
                                [
                                    "another service", "id", clearedId.Replace("grace~0test", "other")
                                    "unescaped service", "id", clearedId.Replace("~0", "/")
                                    "text before the service", "id", "x" + clearedId
                                    "no service", "id", clearedId.Replace("grace~0test", "")
                                    "no service or separator", "id", clearedId.Replace("grace~0test__", "")
                                    "key alone", "id", key
                                    "another grain type", "id", clearedId.Replace("artifactactor", "reminderactor")
                                    "another key in the id", "id", clearedId.Replace(key, Guid.NewGuid().ToString "N")
                                    "space after the id", "id", clearedId + " "
                                    "uppercase id", "id", clearedId.ToUpperInvariant()
                                    "space before the key", "PartitionKey3", " " + key
                                    "space after the key", "PartitionKey3", key + " "
                                    "line break after the key", "PartitionKey3", key + "\n"
                                    "uppercase key", "PartitionKey3", key.ToUpperInvariant()
                                    "dashed key", "PartitionKey3", (Guid.Parse key).ToString "D"
                                    "another key", "PartitionKey3", Guid.NewGuid().ToString "N"
                                    "empty key", "PartitionKey3", ""
                                    "another state name", "GrainType", "WorkItem"
                                ]

                            let accepted = List<string>()

                            for name, property, value in malformed do
                                let original = cleared[ property ].GetValue<string>()
                                cleared[property] <- JsonValue.Create value
                                let! answer = diagnose ()
                                if not (isRefusal answer) then accepted.Add name
                                cleared[property] <- JsonValue.Create original

                            for property in [ "id"; "PartitionKey3"; "GrainType" ] do
                                let original = cleared[ property ].GetValue<string>()
                                cleared.Remove property |> ignore
                                let! answer = diagnose ()
                                if not (isRefusal answer) then accepted.Add $"no {property}"
                                cleared[property] <- JsonValue.Create original

                            Assert.That(accepted, Is.Empty, "These identities must yield no quantity.")

                            do! expectQuantity 0L 0L
                        })
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
        }
