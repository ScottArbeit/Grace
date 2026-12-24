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

/// Covers the recursive DirectoryVersion cache's cleanup when Blob storage refuses the delete (#1401).
type DirectoryVersionCacheCleanupActorTests() =

    /// #1401: reclaim clears a DirectoryVersion before its `DeleteCachedState` Reminder is delivered, and the first delete
    /// of its cache fails. The Reminder stays stored, and its next delivery deletes that cache and no other blob.
    ///
    /// Real: the recursive read that writes the cache and schedules the Reminder, the reclaim that clears the state, the
    /// reminder service's delivery, the Reminder and DirectoryVersion grains, and the Blob SDK. Simulated: grain storage,
    /// Blob responses, the Repository grain, and elapsed time. Every grain call gets a new activation, so only stored
    /// documents carry over from one step to the next.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedCacheDeleteAfterReclaimIsRetriedFromItsStoredReminder() =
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

        let repositoryGrain =
            ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                match methodInfo.Name with
                | "Get" -> box (Task.FromResult repository)
                | name -> failwith $"Unexpected Repository call {name}.")

        factory.Value <-
            ActorTestHarness.grainFactory (fun grainInterface key ->
                let key = unbox<Guid> key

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

                    Assert.That(listed, Has.Length.EqualTo 1, "The recursive read answered with the live DirectoryVersion.")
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

                    blobs.FailDeletes <- true
                    let! refused = Grace.Server.ReminderService.deliverDueReminder reminderId "first-delivery"
                    Assert.That(Result.isError refused, Is.True, "A refused delete is not reported as done.")
                    Assert.That(blobs.Deletes, Is.EqualTo([ cachePath ]), "The first delivery asked for this DirectoryVersion's cache.")
                    Assert.That(document.Document, Is.EqualTo(Some(box scheduled)), "The Reminder is still stored, unchanged.")

                    blobs.FailDeletes <- false
                    let! retried = Grace.Server.ReminderService.deliverDueReminder reminderId "second-delivery"
                    Assert.That(Result.isOk retried, Is.True, $"The retry answered {retried}.")
                    Assert.That(blobs.Deletes, Is.EqualTo([ cachePath; cachePath ]), "The retry asked for the same cache.")
                    Assert.That(blobs.Blobs, Is.EquivalentTo([ otherCachePath ]), "Only this DirectoryVersion's cache is gone.")
                    Assert.That(document.Document.IsNone, Is.True, "The Reminder is deleted after the cache.")
                finally
                    Utilities.memoryCache.Remove containerKey
            })
