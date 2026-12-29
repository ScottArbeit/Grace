namespace Grace.Server.Tests

open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Repository
open Grace.Types.WorkItem
open Microsoft.Extensions.Caching.Memory
open NUnit.Framework
open Orleans
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

/// Holds uploaded payloads by Blob path. As with a create-only PUT, a second upload to one path is refused.
type private SummaryPayloads() =
    inherit BlobContainerClient()

    /// The stored bytes by Blob path.
    member val Stored = Dictionary<string, byte array>()

    override _.Name = "summary-retry"

    override _.CreateIfNotExistsAsync(_: PublicAccessType, _: IDictionary<string, string>, _: BlobContainerEncryptionScopeOptions, _: CancellationToken) =
        Task.FromResult<Azure.Response<BlobContainerInfo>>(null)

    override _.ExistsAsync(_) = Task.FromResult(Azure.Response.FromValue(true, null))

    override this.GetBlobClient(path) =
        { new BlobClient() with
            override _.UploadAsync(stream: Stream, overwrite: bool, _: CancellationToken) =
                Assert.That(overwrite, Is.False)

                if this.Stored.ContainsKey path then
                    raise (Azure.RequestFailedException(409, "existing", "BlobAlreadyExists", null))

                use bytes = new MemoryStream()
                stream.CopyTo bytes
                this.Stored.Add(path, bytes.ToArray())
                Task.FromResult(Azure.Response.FromValue(BlobsModelFactory.BlobContentInfo(eTag = Azure.ETag "created"), null))

            override _.DownloadContentAsync() =
                Task.FromResult(Azure.Response.FromValue(BlobsModelFactory.BlobDownloadResult(content = BinaryData(this.Stored[path])), null))
        }

/// Repeats AddSummary after its Artifact save fails, with the real grains hosted by an in-process Orleans silo (#1365).
[<NonParallelizable>]
type WorkItemSummaryRetrySiloTests() =

    /// AddSummary may succeed, store bytes or link an Artifact only once that Artifact's Created event is saved. Each retry
    /// repeats the same request, and Orleans decides which activation receives it.
    [<TestCase("NoFault")>]
    [<TestCase("RefusedOnce")>]
    [<TestCase("RefusedTwice")>]
    [<TestCase("ReplyLost")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SummaryIsLinkedOnlyAfterItsArtifactIsSaved(fault: string) =
        task {
            let! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            try
                let ownerId, organizationId, repositoryId, workItemId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
                let correlationId = "summary-retry"
                let content = "abcde"
                let artifactId = WorkItem.buildDeterministicAddSummaryArtifactId repositoryId workItemId $"{correlationId}:add-summary:summary-artifact"
                let path = WorkItem.buildDeterministicAddSummaryBlobPath artifactId

                let repository =
                    { RepositoryDto.Default with
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        StorageAccountName = "summary-retry-test"
                    }

                let artifactGrainId = GrainExtensions.GetGrainId(silo.GrainFactory.GetGrain<IArtifactActor>(artifactId))
                let workItemGrainId = GrainExtensions.GetGrainId(silo.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId))

                silo.Storage.Seed(
                    workItemGrainId,
                    List<WorkItemEvent>(
                        [
                            {
                                Event = WorkItemEventType.Created(workItemId, 1L, ownerId, organizationId, repositoryId, "title", None)
                                Metadata = EventMetadata.New "create" "tester"
                            }
                        ]
                    )
                )

                /// Sends Artifact and WorkItem calls through Orleans and answers the only Repository read AddSummary makes.
                let factory =
                    ActorTestHarness.grainFactory (fun kind key ->
                        if kind = typeof<IRepositoryActor>
                           && key = box repositoryId then
                            box (
                                ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                                    match methodInfo.Name with
                                    | "Get" -> box (Task.FromResult repository)
                                    | name -> failwith $"Unexpected Repository call {name}.")
                            )
                        elif kind = typeof<IArtifactActor> then
                            box (silo.GrainFactory.GetGrain<IArtifactActor>(unbox<Guid> key))
                        elif kind = typeof<IWorkItemActor> then
                            box (silo.GrainFactory.GetGrain<IWorkItemActor>(unbox<Guid> key, string repositoryId))
                        else
                            failwith $"Unexpected grain {kind.Name}/{key}.")

                let refusals =
                    match fault with
                    | "RefusedOnce" -> 1
                    | "RefusedTwice" -> 2
                    | _ -> 0

                let mutable attempts = 0

                silo.Storage.BeforeWrite <-
                    fun grainId ->
                        if grainId = artifactGrainId then
                            attempts <- attempts + 1
                            if attempts <= refusals then failwith "Artifact save refused"

                silo.Storage.AfterWrite <-
                    fun grainId ->
                        if grainId = artifactGrainId && fault = "ReplyLost" then
                            failwith "Artifact save reply lost"

                let payloads = SummaryPayloads()

                /// The names of the Artifact events in storage.
                let savedArtifact () =
                    silo.Storage.Stored<List<ArtifactEvent>>(artifactGrainId)
                    |> Option.map (
                        Seq.map (fun event -> event.Event, event.Size)
                        >> Seq.toList
                    )

                /// Every WorkItem event saved after the seeded Created event.
                let addedToWorkItem () =
                    silo
                        .Storage
                        .Stored<List<WorkItemEvent>>(
                            workItemGrainId
                        )
                        .Value
                    |> Seq.skip 1
                    |> Seq.map (fun event -> event.Event)
                    |> Seq.toList

                /// Sends the same request through the server handler.
                let addSummary () =
                    let context = EntityNotFoundAnswers.createContext []
                    let parameters = AddSummaryParameters(WorkItemId = string workItemId, SummaryContent = content, SummaryMimeType = "text/plain")
                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
                    context.Items[ Constants.CorrelationId ] <- correlationId

                    context.Items[ nameof GraceIds ] <-
                        { GraceIds.Default with
                            OwnerId = ownerId
                            OwnerIdString = string ownerId
                            OrganizationId = organizationId
                            OrganizationIdString = string organizationId
                            RepositoryId = repositoryId
                            RepositoryIdString = string repositoryId
                        }

                    EntityNotFoundAnswers.run WorkItem.AddSummary context

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let cacheKey = $"Con:{repository.StorageAccountName}-{repositoryId}"
                            let previousLoggerFactory = ApplicationContext.loggerFactory
                            ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                            memoryCache.Set(cacheKey, (payloads :> BlobContainerClient))
                            |> ignore

                            let created = Some [ ArtifactEventNames.Created, 5L ]

                            try
                                let failures = if fault = "ReplyLost" then 1 else refusals

                                for attempt in 1..failures do
                                    let! failed = addSummary ()

                                    Assert.That(savedArtifact (), Is.EqualTo(if fault = "ReplyLost" then created else None))
                                    Assert.That(failed.Status, Is.EqualTo 400, $"Attempt {attempt}: {failed.Body}")
                                    Assert.That(payloads.Stored, Is.Empty)
                                    Assert.That(addedToWorkItem (), Is.Empty)

                                // The repeated success must change nothing.
                                for _ in 1..2 do
                                    let! succeeded = addSummary ()
                                    Assert.That(succeeded.Status, Is.EqualTo 200, succeeded.Body)
                                    Assert.That(savedArtifact (), Is.EqualTo created, "AddSummary succeeded without a saved Artifact.")
                                    Assert.That(payloads.Stored.Keys, Is.EqualTo([ path ]))
                                    Assert.That(payloads.Stored[path], Is.EqualTo(Encoding.UTF8.GetBytes content))

                                    Assert.That(
                                        addedToWorkItem (),
                                        Is.EqualTo(
                                            [
                                                WorkItemEventType.ArtifactLinked artifactId
                                            ]
                                        )
                                    )

                                    let link =
                                        (silo.Storage.Stored<List<WorkItemEvent>>(workItemGrainId))
                                            .Value
                                        |> Seq.last

                                    Assert.That(link.Metadata.Properties["ObservedArtifactLength"], Is.EqualTo "5", "The upload's confirmed length")

                                    Assert.That(attempts, Is.EqualTo(refusals + 1), "Artifact save attempts")

                                    let! artifact =
                                        silo
                                            .GrainFactory
                                            .GetGrain<IArtifactActor>(artifactId)
                                            .Get correlationId

                                    Assert.That(artifact.IsSome, Is.True, "The linked Artifact must be readable.")
                            finally
                                memoryCache.Remove cacheKey
                                ApplicationContext.loggerFactory <- previousLoggerFactory
                        })
            finally
                (silo :> IAsyncDisposable)
                    .DisposeAsync()
                    .AsTask()
                    .GetAwaiter()
                    .GetResult()
        }
