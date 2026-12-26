namespace Grace.Server.Tests

open Azure.Core.Pipeline
open Azure.Storage.Blobs
open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.ManifestContributionAccounting
open Grace.Types.Reminder
open Grace.Types.Repository
open Microsoft.Extensions.Caching.Memory
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks

/// Answers the Azure Blob SDK's requests from memory, so the production cache code runs without a network. It keeps only
/// which blobs exist, by URL path, and every path a DELETE asked for.
type InMemoryBlobHandler() =
    inherit HttpMessageHandler()

    /// The path of every stored blob.
    member val Blobs = HashSet<string>()

    /// The path of every DELETE, in order, including the ones that failed.
    member val Deletes = ResizeArray<string>()

    /// While true, a DELETE answers 503 and the blob stays.
    member val FailDeletes = false with get, set

    /// Answers one Blob request.
    member private this.Answer(request: HttpRequestMessage) =
        let path = request.RequestUri.AbsolutePath

        let status, errorCode =
            if request.Method = HttpMethod.Put then
                // A staged block becomes part of the blob only when its block list is committed.
                if
                    not
                        (
                            request.RequestUri.Query.EndsWith("comp=block", StringComparison.Ordinal)
                            || request.RequestUri.Query.Contains("comp=block&", StringComparison.Ordinal)
                        )
                then
                    this.Blobs.Add path |> ignore

                HttpStatusCode.Created, None
            elif request.Method = HttpMethod.Head then
                if this.Blobs.Contains path then
                    HttpStatusCode.OK, None
                else
                    HttpStatusCode.NotFound, Some "BlobNotFound"
            elif request.Method = HttpMethod.Delete then
                this.Deletes.Add path

                if this.FailDeletes then HttpStatusCode.ServiceUnavailable, Some "ServerBusy"
                elif this.Blobs.Remove path then HttpStatusCode.Accepted, None
                else HttpStatusCode.NotFound, Some "BlobNotFound"
            else
                failwith $"Unexpected Blob request {request.Method} {request.RequestUri}."

        let response = new HttpResponseMessage(status, RequestMessage = request, Content = new ByteArrayContent(Array.empty))
        response.Headers.ETag <- Headers.EntityTagHeaderValue "\"1\""
        response.Content.Headers.LastModified <- Nullable DateTimeOffset.UnixEpoch

        errorCode
        |> Option.iter (fun code -> response.Headers.Add("x-ms-error-code", code))

        response

    override this.Send(request, _) = this.Answer request
    override this.SendAsync(request, _) = Task.FromResult(this.Answer request)

/// Covers the recursive DirectoryVersion cache's cleanup when one of its steps fails or its Reminder is unusable (#1401).
type DirectoryVersionCacheCleanupActorTests() =

    /// #1401: reclaim clears a DirectoryVersion before its `DeleteCachedState` Reminder is delivered, and one step of the
    /// first delivery fails. The Reminder stays stored, unchanged, and its next delivery finishes the cleanup without
    /// touching another blob.
    ///
    /// - "cache delete": Blob storage refuses the delete, so the cache is still there for the next delivery.
    /// - "reminder delete": the cache is deleted, then storage rejects the Reminder's own delete because its ETag is stale.
    ///   The next delivery finds the cache already gone, which counts as done.
    ///
    /// Real: the recursive read that writes the cache and schedules the Reminder, the reclaim that clears the state, the
    /// reminder service's delivery, the Reminder and DirectoryVersion grains, and the Blob SDK. Simulated: grain storage,
    /// Blob responses, the Repository grain, and elapsed time. Every grain lookup gets a new activation, so only stored
    /// documents carry over from one step to the next.
    [<TestCase("cache delete"); TestCase("reminder delete")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedCacheCleanupAfterReclaimIsRetriedFromItsStoredReminder(failedStep: string) =
        let reminderDeleteFails = (failedStep = "reminder delete")

        let repository =
            { RepositoryDto.Default with
                OwnerId = Guid.NewGuid()
                OrganizationId = Guid.NewGuid()
                RepositoryId = Guid.NewGuid()
                StorageAccountName = "cache-cleanup-test"
            }

        let directoryVersionId = Guid.NewGuid()
        let cachePath = $"/{repository.RepositoryId}/{directoryVersionId}.msgpack"
        let otherCachePath = $"/{repository.RepositoryId}/{Guid.NewGuid()}.msgpack"

        let directoryVersion =
            DirectoryVersion.CreateWithHashes
                directoryVersionId
                repository.OwnerId
                repository.OrganizationId
                repository.RepositoryId
                (RelativePath ".")
                (Sha256Hash "sha-cache")
                (Blake3Hash "b3-cache")
                (List<DirectoryVersionId>())
                (List<FileVersion>())
                0L

        let directoryVersionDocument =
            StoredGrainDocument<List<DirectoryVersionEvent>>(
                (fun events -> box (List<DirectoryVersionEvent>(events))),
                (fun stored -> List<DirectoryVersionEvent>(unbox<List<DirectoryVersionEvent>> stored)),
                (fun () -> List<DirectoryVersionEvent>())
            )

        let created: DirectoryVersionEvent = { Event = DirectoryVersionEventType.Created directoryVersion; Metadata = EventMetadata.New "create" "tester" }

        directoryVersionDocument.Document <- Some(box (List<DirectoryVersionEvent>([ created ])))

        let reminderDocuments = Dictionary<ReminderId, StoredGrainDocument<ReminderWrapper>>()

        let reminderDocument reminderId =
            match reminderDocuments.TryGetValue reminderId with
            | true, document -> document
            | _ ->
                let document =
                    StoredGrainDocument<ReminderWrapper>(
                        (fun wrapper -> box wrapper.Reminder),
                        (fun stored ->
                            let wrapper = ReminderWrapper()
                            wrapper.Reminder <- unbox<ReminderDto> stored
                            wrapper),
                        (fun () -> ReminderWrapper())
                    )

                reminderDocuments[reminderId] <- document
                document

        // Nothing reaches this DirectoryVersion, and it reaches nothing.
        let noRelationships =
            ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore> (fun methodInfo _ ->
                match methodInfo.Name with
                | "EnumerateAsync" -> box (Task.FromResult { Relationships = Array.empty; ContinuationToken = None })
                | name -> failwith $"Unexpected relationship call {name}.")

        let factory = ref Unchecked.defaultof<IGrainFactory>

        /// Activates a grain from its stored document.
        let activate (grain: Grain) (kind: string) (key: Guid) =
            ActorTestHarness.attachGrain grain (GrainId.Create(GrainType.Create kind, GrainIdKeyExtensions.CreateGuidKey key)) factory.Value ignore

            (grain.OnActivateAsync CancellationToken.None)
                .GetAwaiter()
                .GetResult()

            grain

        let activateDirectoryVersion () =
            let grain = Grace.Actors.DirectoryVersion.DirectoryVersionActor(directoryVersionDocument.Activate(), noRelationships)
            box (activate grain "directoryversion" directoryVersionId) :?> IDirectoryVersionActor

        /// Runs once, when the cleanup next reads its Repository. By then the delivery has activated the Reminder, and the
        /// cache isn't deleted yet.
        let onNextRepositoryRead = ref ignore

        let repositoryGrain =
            ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                match methodInfo.Name with
                | "Get" ->
                    let run = onNextRepositoryRead.Value
                    onNextRepositoryRead.Value <- ignore
                    run ()
                    box (Task.FromResult repository)
                | name -> failwith $"Unexpected Repository call {name}.")

        /// The interface of every grain asked for, in order.
        let grainsAskedFor = ResizeArray<string>()

        factory.Value <-
            ActorTestHarness.grainFactory (fun grainInterface key ->
                let key = unbox<Guid> key
                grainsAskedFor.Add grainInterface.Name

                if grainInterface = typeof<IReminderActor> then
                    box (activate (Grace.Actors.Reminder.ReminderActor((reminderDocument key).Activate())) "reminder" key)
                elif grainInterface = typeof<IDirectoryVersionActor>
                     && key = directoryVersionId then
                    box (activateDirectoryVersion ())
                elif grainInterface = typeof<IRepositoryActor>
                     && key = repository.RepositoryId then
                    box repositoryGrain
                else
                    failwith $"Unexpected grain {grainInterface.Name} {key}.")

        ActorTestHarness.withActorContext factory.Value (fun () ->
            task {
                use blobs = new InMemoryBlobHandler()
                blobs.Blobs.Add otherCachePath |> ignore

                let options = BlobClientOptions(Transport = new HttpClientTransport(blobs))
                options.Retry.MaxRetries <- 0
                let container = BlobContainerClient(Uri $"http://blobs.invalid/{repository.RepositoryId}", options)
                let containerKey = $"Con:{repository.StorageAccountName}-{repository.RepositoryId}"

                Utilities.memoryCache.Set(containerKey, container)
                |> ignore

                try
                    let! listed =
                        (activateDirectoryVersion ())
                            .GetRecursiveDirectoryVersions
                            false
                            "read"

                    Assert.That(listed.Value, Has.Length.EqualTo 1, "The recursive read answered with the live DirectoryVersion.")
                    Assert.That(blobs.Blobs, Does.Contain cachePath, "The read wrote its cache.")
                    let reminderId = Seq.exactlyOne reminderDocuments.Keys
                    let document = reminderDocuments[reminderId]
                    let scheduled = unbox<ReminderDto> document.Document.Value
                    Assert.That(scheduled.ReminderType, Is.EqualTo ReminderTypes.DeleteCachedState)

                    let reclaim =
                        ReminderDto.Create
                            ActorName.DirectoryVersion
                            scheduled.ActorId
                            repository.OwnerId
                            repository.OrganizationId
                            repository.RepositoryId
                            ReminderTypes.PhysicalDeletion
                            scheduled.CreatedAt
                            (ReminderState.DirectoryVersionPhysicalDeletion { DeleteReason = "unreachable"; CorrelationId = "reclaim"; ReclaimPosition = 0 })
                            "reclaim"

                    let! reclaimed =
                        (activateDirectoryVersion ())
                            .ReceiveReminderAsync reclaim

                    Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                    Assert.That(directoryVersionDocument.Document.IsNone, Is.True, "Reclaim cleared the DirectoryVersion.")
                    Assert.That(blobs.Blobs, Does.Contain cachePath, "Reclaim leaves the cache to its own Reminder.")

                    let writesBefore = document.Writes

                    let readByOneDelivery =
                        [
                            nameof IReminderActor
                            nameof IDirectoryVersionActor
                            nameof IRepositoryActor
                        ]

                    grainsAskedFor.Clear()

                    if reminderDeleteFails then
                        document.EnforceEtag <- true
                        // The delivery already holds the Reminder's ETag, so moving the stored version makes it stale.
                        onNextRepositoryRead.Value <- fun () -> document.Version <- document.Version + 1L
                    else
                        blobs.FailDeletes <- true

                    let! first =
                        task {
                            try
                                let! answer = Grace.Server.ReminderService.deliverDueReminder reminderId "first-delivery"
                                return Choice1Of2 answer
                            with
                            | ex -> return Choice2Of2 ex
                        }

                    match first with
                    | Choice1Of2 answer ->
                        TestContext.Out.WriteLine $"The first delivery answered %A{answer}"
                        Assert.That(reminderDeleteFails, Is.False, $"A rejected Reminder delete is not swallowed: {answer}.")
                        Assert.That(Result.isError answer, Is.True, "A refused delete is not reported as done.")
                    | Choice2Of2 ex ->
                        TestContext.Out.WriteLine $"The first delivery threw {ex}{Environment.NewLine}{ex.StackTrace}"
                        Assert.That(reminderDeleteFails, Is.True, $"A refused cache delete is answered, not thrown: {ex}")
                        Assert.That(ex, Is.InstanceOf<Orleans.Storage.InconsistentStateException>(), "Storage's rejection reaches the reminder service.")

                    let clearsRejected = if reminderDeleteFails then 1 else 0
                    Assert.That(blobs.Deletes, Is.EqualTo([ cachePath ]), "The first delivery asked for this DirectoryVersion's cache.")
                    Assert.That(blobs.Blobs.Contains cachePath, Is.EqualTo(not reminderDeleteFails), "The cache is gone only if Blob storage deleted it.")
                    Assert.That(blobs.Blobs, Does.Contain otherCachePath, "The other cache is still there.")
                    Assert.That(document.Document, Is.EqualTo(Some(box scheduled)), "The Reminder is still stored, unchanged.")
                    Assert.That(document.Writes, Is.EqualTo writesBefore, "Nothing rewrote the Reminder.")
                    Assert.That((document.ClearAttempts, document.RejectedClears), Is.EqualTo((clearsRejected, clearsRejected)))
                    Assert.That(grainsAskedFor, Is.EqualTo readByOneDelivery, "The cleanup reads no Branch.")

                    blobs.FailDeletes <- false
                    grainsAskedFor.Clear()
                    let! retried = Grace.Server.ReminderService.deliverDueReminder reminderId "second-delivery"
                    TestContext.Out.WriteLine $"The second delivery answered %A{retried}"
                    Assert.That(Result.isOk retried, Is.True, $"The retry answered {retried}.")
                    Assert.That(blobs.Deletes, Is.EqualTo([ cachePath; cachePath ]), "The retry asked for the same cache.")
                    Assert.That(blobs.Blobs, Is.EquivalentTo([ otherCachePath ]), "Only this DirectoryVersion's cache is gone.")
                    Assert.That(document.Document.IsNone, Is.True, "The Reminder is deleted after the cache.")
                    Assert.That((document.ClearAttempts, document.RejectedClears), Is.EqualTo((clearsRejected + 1, clearsRejected)))
                    Assert.That(grainsAskedFor, Is.EqualTo readByOneDelivery, "The retry reads no Branch.")
                finally
                    Utilities.memoryCache.Remove containerKey
            })

    /// #1401: a `DeleteCachedState` Reminder whose RepositoryId names no usable Repository deletes no cache, not even one
    /// with the same file name in another Repository, and stays stored unchanged. Once its RepositoryId is right, the
    /// same Reminder deletes only its own DirectoryVersion's cache, so nothing but the RepositoryId stopped it.
    ///
    /// Each case is a different way to be unusable: an empty RepositoryId, a Repository with no record, and a Repository
    /// whose record holds another Repository's RepositoryId.
    ///
    /// Real: the reminder service's delivery, the Reminder, DirectoryVersion and Repository grains, and the Blob SDK.
    /// Simulated: grain storage and Blob responses. The DirectoryVersion has no stored state, as reclaim leaves it.
    [<TestCase("empty"); TestCase("no record"); TestCase("another Repository's record")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ACacheCleanupReminderWithAnUnusableRepositoryIdDeletesNothingAndStaysStored(unusable: string) =
        let owningRepositoryId = Guid.NewGuid()
        let otherRepositoryId = Guid.NewGuid()
        let unusableRepositoryId = if unusable = "empty" then Guid.Empty else Guid.NewGuid()
        let directoryVersionId = Guid.NewGuid()
        let reminderId = Guid.NewGuid()
        let cachePath (repositoryId: RepositoryId) = $"/{repositoryId}/{directoryVersionId}.msgpack"

        let eventDocument () =
            StoredGrainDocument<List<'Event>>(
                (fun events -> box (List<'Event>(events))),
                (fun stored -> List<'Event>(unbox<List<'Event>> stored)),
                (fun () -> List<'Event>())
            )

        /// A Repository record whose Created event holds `recordedId`.
        let repositoryRecord recordedId =
            let document: StoredGrainDocument<List<RepositoryEvent>> = eventDocument ()

            let created: RepositoryEvent =
                {
                    Event = RepositoryEventType.Created("cache-cleanup", recordedId, Guid.NewGuid(), Guid.NewGuid(), ObjectStorageProvider.AzureBlobStorage)
                    Metadata = EventMetadata.New "create" "tester"
                }

            document.Document <- Some(box (List<RepositoryEvent>([ created ])))
            document

        let repositoryDocuments =
            dict [ owningRepositoryId, repositoryRecord owningRepositoryId
                   otherRepositoryId, repositoryRecord otherRepositoryId
                   unusableRepositoryId,
                   (if unusable = "another Repository's record" then
                        repositoryRecord otherRepositoryId
                    else
                        eventDocument ()) ]

        let directoryVersionDocument: StoredGrainDocument<List<DirectoryVersionEvent>> = eventDocument ()

        let reminderDocument =
            StoredGrainDocument<ReminderWrapper>(
                (fun wrapper -> box wrapper.Reminder),
                (fun stored -> ReminderWrapper(Reminder = unbox<ReminderDto> stored)),
                (fun () -> ReminderWrapper())
            )

        let reminderFor repositoryId =
            ReminderDto.CreateWithId
                reminderId
                ActorName.DirectoryVersion
                $"directoryversion/{directoryVersionId:N}"
                Guid.Empty
                Guid.Empty
                repositoryId
                ReminderTypes.DeleteCachedState
                NodaTime.Instant.MinValue
                (ReminderState.DirectoryVersionDeleteCachedState { DeleteReason = "expired"; CorrelationId = "cleanup"; ReclaimPosition = 0 })
                "cleanup"

        // Cleanup neither reads nor changes relationships.
        let noRelationships =
            ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore> (fun methodInfo _ ->
                failwith $"Unexpected relationship call {methodInfo.Name}.")

        let factory = ref Unchecked.defaultof<IGrainFactory>

        /// Activates a grain from its stored document.
        let activate (grain: Grain) (kind: string) (key: Guid) =
            ActorTestHarness.attachGrain grain (GrainId.Create(GrainType.Create kind, GrainIdKeyExtensions.CreateGuidKey key)) factory.Value ignore

            (grain.OnActivateAsync CancellationToken.None)
                .GetAwaiter()
                .GetResult()

            box grain

        factory.Value <-
            ActorTestHarness.grainFactory (fun grainInterface key ->
                let key = unbox<Guid> key

                if grainInterface = typeof<IReminderActor>
                   && key = reminderId then
                    activate (Grace.Actors.Reminder.ReminderActor(reminderDocument.Activate())) "reminder" key
                elif grainInterface = typeof<IDirectoryVersionActor>
                     && key = directoryVersionId then
                    activate (Grace.Actors.DirectoryVersion.DirectoryVersionActor(directoryVersionDocument.Activate(), noRelationships)) "directoryversion" key
                elif grainInterface = typeof<IRepositoryActor> then
                    activate (Grace.Actors.Repository.RepositoryActor(repositoryDocuments[ key ].Activate(), factory.Value)) "repository" key
                else
                    failwith $"Unexpected grain {grainInterface.Name} {key}.")

        ActorTestHarness.withActorContext factory.Value (fun () ->
            task {
                use blobs = new InMemoryBlobHandler()
                let options = BlobClientOptions(Transport = new HttpClientTransport(blobs))
                options.Retry.MaxRetries <- 0

                // Every container a wrong delivery could reach answers and holds a cache with this DirectoryVersion's file
                // name, so a wrong delete succeeds here and shows up instead of failing for lack of a container.
                let repositoryIds =
                    [
                        owningRepositoryId
                        otherRepositoryId
                        unusableRepositoryId
                        Guid.Empty
                    ]
                    |> List.distinct

                let containerKeys =
                    repositoryIds
                    |> List.collect (fun repositoryId ->
                        blobs.Blobs.Add(cachePath repositoryId) |> ignore
                        let container = BlobContainerClient(Uri $"http://blobs.invalid/{repositoryId}", options)

                        [
                            RepositoryDto.Default.StorageAccountName
                            Constants.DefaultObjectStorageAccount
                        ]
                        |> List.map (fun account ->
                            let containerKey = $"Con:{account}-{repositoryId}"

                            Utilities.memoryCache.Set(containerKey, container)
                            |> ignore

                            containerKey))

                try
                    let stored = reminderFor unusableRepositoryId
                    reminderDocument.Document <- Some(box stored)

                    let! refused = Grace.Server.ReminderService.deliverDueReminder reminderId "unusable-delivery"
                    TestContext.Out.WriteLine $"The delivery answered %A{refused}"

                    Assert.Multiple (fun () ->
                        Assert.That(Result.isError refused, Is.True, "A cleanup that deleted nothing is not reported as done.")
                        Assert.That(blobs.Deletes, Is.Empty, "No delete was sent to any Repository's container.")
                        Assert.That(blobs.Blobs, Is.EquivalentTo(repositoryIds |> List.map cachePath), "Every cache is still there.")
                        Assert.That(reminderDocument.Document, Is.EqualTo(Some(box stored)), "The Reminder is still stored, unchanged.")
                        Assert.That(reminderDocument.Writes, Is.Zero, "Nothing rewrote the Reminder.")
                        Assert.That(reminderDocument.ClearAttempts, Is.Zero, "Nothing tried to clear the Reminder."))

                    reminderDocument.Document <- Some(box { stored with RepositoryId = owningRepositoryId })
                    let! cleaned = Grace.Server.ReminderService.deliverDueReminder reminderId "usable-delivery"

                    Assert.Multiple (fun () ->
                        Assert.That(Result.isOk cleaned, Is.True, $"The delivery with the owning RepositoryId answered {cleaned}.")
                        Assert.That(blobs.Deletes, Is.EqualTo([ cachePath owningRepositoryId ]), "Only the owning Repository's cache was deleted.")
                        Assert.That(reminderDocument.Document.IsNone, Is.True, "The Reminder is deleted after the cache."))
                finally
                    containerKeys
                    |> List.iter Utilities.memoryCache.Remove
            })
