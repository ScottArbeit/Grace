namespace Grace.Server.Tests

open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Repository
open Grace.Types.TextContent
open Grace.Types.WorkItem
open Microsoft.Extensions.Caching.Memory
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

/// Holds text objects by Blob path with their metadata. As with a create-only PUT, a second upload to one path is refused.
type private TextObjects() =
    inherit BlobContainerClient()

    /// The stored bytes and metadata by Blob path.
    member val Stored = Dictionary<string, byte array * IDictionary<string, string>>()

    /// Runs after an upload is stored and before its caller hears about it.
    member val AfterUpload: unit -> Task = (fun () -> Task.CompletedTask) with get, set

    override _.Name = "create-race"

    override this.GetBlobClient(path) =
        { new BlobClient() with
            override _.UploadAsync(stream: Stream, options: BlobUploadOptions, _: CancellationToken) =
                task {
                    Assert.That(options.Conditions.IfNoneMatch, Is.EqualTo(Nullable Azure.ETag.All))

                    if this.Stored.ContainsKey path then
                        raise (Azure.RequestFailedException(409, "existing", "BlobAlreadyExists", null))

                    use bytes = new MemoryStream()
                    stream.CopyTo bytes
                    this.Stored.Add(path, (bytes.ToArray(), options.Metadata))
                    do! this.AfterUpload()
                    return Azure.Response.FromValue(BlobsModelFactory.BlobContentInfo(eTag = Azure.ETag "created"), null)
                }

            override _.DownloadStreamingAsync(_: BlobDownloadOptions, _: CancellationToken) =
                task {
                    let mutable stored = Unchecked.defaultof<byte array * IDictionary<string, string>>

                    if not (this.Stored.TryGetValue(path, &stored)) then
                        raise (Azure.RequestFailedException(404, "missing", "BlobNotFound", null))

                    let bytes, metadata = stored
                    let details = BlobsModelFactory.BlobDownloadDetails(metadata = metadata)
                    return Azure.Response.FromValue(BlobsModelFactory.BlobDownloadStreamingResult(new MemoryStream(bytes), details), null)
                }

            override _.DeleteIfExistsAsync(_, _, _) = Task.FromResult(Azure.Response.FromValue(this.Stored.Remove path, null))
        }

/// Overlaps WorkItem creates after the in-memory WorkItemNumber lock is lost. The real handlers and grains run in one
/// in-process Orleans silo. Blob and grain storage are in memory (#1363).
[<NonParallelizable>]
type WorkItemCreateRaceSiloTests() =

    /// A create that loses to its own retry must leave the text the retry saved, even when a later edit superseded it.
    /// A create that loses to a different create still removes its own unused text.
    [<TestCase("RetryAcceptedDuringAppend")>]
    [<TestCase("RetryAcceptedThenSuperseded")>]
    [<TestCase("OtherCreateAccepted")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LosingCreateKeepsAcceptedText(race: string) =
        task {
            let! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            try
                let ownerId, organizationId, repositoryId, workItemId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

                let repository =
                    { RepositoryDto.Default with
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        ObjectStorageProvider = ObjectStorageProvider.AzureBlobStorage
                        StorageAccountName = "create-race-test"
                    }

                let workItem = silo.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId)
                let workItemGrainId = GrainExtensions.GetGrainId workItem
                let mutable beforeAppend: unit -> Task = fun () -> Task.CompletedTask

                /// Sends every call to the real grain. The test can act just before an append is delivered.
                let interceptedWorkItem =
                    ActorTestHarness.dispatchProxy<IWorkItemActor> (fun methodInfo arguments ->
                        if methodInfo.Name = "Handle" then
                            box (
                                task {
                                    do! beforeAppend ()
                                    return! workItem.Handle (arguments[0] :?> WorkItemCommand) (arguments[1] :?> EventMetadata)
                                }
                            )
                        else
                            methodInfo.Invoke(workItem, arguments))

                let mutable numberLock: IGlobalLockActor option = None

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
                        elif kind = typeof<IWorkItemActor>
                             && key = box workItemId then
                            box interceptedWorkItem
                        elif kind = typeof<IGlobalLockActor> then
                            let grain = silo.GrainFactory.GetGrain<IGlobalLockActor>(unbox<string> key)
                            numberLock <- Some grain
                            box grain
                        elif kind = typeof<IWorkItemNumberCounterActor> then
                            box (silo.GrainFactory.GetGrain<IWorkItemNumberCounterActor>(unbox<string> key))
                        elif kind = typeof<IWorkItemNumberActor> then
                            box (silo.GrainFactory.GetGrain<IWorkItemNumberActor>(unbox<string> key))
                        else
                            failwith $"Unexpected grain {kind.Name}/{key}.")

                /// Sends one request through a server handler.
                let send handler correlationId (parameters: obj) =
                    let context = EntityNotFoundAnswers.createContext []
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

                    EntityNotFoundAnswers.run handler context

                let create correlationId text =
                    send WorkItem.Create correlationId (CreateWorkItemParameters(WorkItemId = string workItemId, Title = "title", Description = text))

                /// Runs a competing request that must be accepted.
                let accept (request: Task<WrittenAnswer>) =
                    task {
                        let! answer = request
                        Assert.That(answer.Status, Is.EqualTo 200, answer.Body)
                    }

                /// Ends the lock's activation while the first create holds it, as an unplanned silo loss would.
                let loseLock () =
                    task {
                        let grain = numberLock.Value
                        let! held = grain.IsLocked()
                        Assert.That(held, Is.True)

                        do!
                            grain
                                .AsReference<IGrainManagementExtension>()
                                .DeactivateOnIdle()

                        let! stillHeld = grain.IsLocked()
                        Assert.That(stillHeld, Is.False, "The in-memory lock must be lost.")
                    }

                let text = "accepted é😀"
                let descriptionOf correlationId text = TextContentStorage.createDescription repositoryId workItemId correlationId text
                let pathOf (description: Description) = StorageKeys.textContentObjectKey description.TextContent.Value.TextContentId
                let original = descriptionOf "create" text

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let cacheKey = $"Con:{repository.StorageAccountName}-{repositoryId}"
                            let previousLoggerFactory = ApplicationContext.loggerFactory
                            ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
                            let objects = TextObjects()

                            memoryCache.Set(cacheKey, (objects :> BlobContainerClient))
                            |> ignore

                            try
                                let mutable raced = false

                                /// Lets the competitors finish once, while the first create waits.
                                let compete (competitors: unit -> Task<unit>) () : Task =
                                    task {
                                        if not raced then
                                            raced <- true
                                            do! loseLock ()
                                            do! competitors ()
                                    }

                                match race with
                                | "RetryAcceptedDuringAppend" -> beforeAppend <- compete (fun () -> accept (create "create" text))
                                | "RetryAcceptedThenSuperseded" ->
                                    objects.AfterUpload <-
                                        compete (fun () ->
                                            task {
                                                do! accept (create "create" text)

                                                do!
                                                    accept (
                                                        send
                                                            WorkItem.SetDescription
                                                            "edit"
                                                            (SetWorkItemDescriptionParameters(WorkItemId = string workItemId, Text = "edited"))
                                                    )
                                            })
                                | _ -> beforeAppend <- compete (fun () -> accept (create "other" "other text"))

                                let! lost = create "create" text
                                Assert.That(raced, Is.True, $"The first create never reached the race: {lost.Body}")
                                Assert.That(lost.Status, Is.EqualTo 400, lost.Body)

                                let accepted =
                                    silo
                                        .Storage
                                        .Stored<List<WorkItemEvent>>(
                                            workItemGrainId
                                        )
                                        .Value
                                    |> Seq.choose (fun workItemEvent ->
                                        match workItemEvent.Event with
                                        | WorkItemEventType.Created (_, _, _, _, _, _, description) -> description
                                        | WorkItemEventType.DescriptionSet description -> Some description
                                        | _ -> None)
                                    |> Seq.toList

                                let expected =
                                    match race with
                                    | "RetryAcceptedDuringAppend" -> [ original ]
                                    | "RetryAcceptedThenSuperseded" ->
                                        [
                                            original
                                            descriptionOf "edit" "edited"
                                        ]
                                    | _ -> [ descriptionOf "other" "other text" ]

                                Assert.That(accepted, Is.EqualTo expected)

                                Assert.That(
                                    objects.Stored.Keys,
                                    Is.EquivalentTo(expected |> List.map pathOf),
                                    "Storage must hold every text object an accepted event references, and nothing else."
                                )

                                for description in accepted do
                                    match! TextContentStorage.read repository description.TextContent.Value "read" with
                                    | Ok _ -> ()
                                    | Error error -> Assert.Fail($"Accepted text must be readable: {error.Error}")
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
