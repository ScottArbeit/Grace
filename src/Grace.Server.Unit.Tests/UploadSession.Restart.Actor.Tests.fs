namespace Grace.Server.Tests

open Giraffe
open Grace.Server.Security
open Grace.Types
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Azure.Storage.Blobs.Models
open System.IO
open System.Security.Claims
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.UploadSession
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// In-memory object storage for one container: the keys that exist, every key a delete asked for, and the delete
/// calls (counted from one) that fail the way Azure reports a failed request.
type internal InMemoryStagingStore(existing: string seq) =
    member val Existing = HashSet<string>(existing, StringComparer.Ordinal)
    member val Read: string -> byte array = fun _ -> failwith "Unexpected download" with get, set
    member val Put: string -> byte array -> unit = fun _ _ -> failwith "Unexpected upload" with get, set
    member val Deletes = ResizeArray<string>()
    member val FailingDeletes = HashSet<int>()

    /// Deletes `key` if it exists, or fails when this call is one of `FailingDeletes`.
    member this.DeleteIfExists(key: string) =
        this.Deletes.Add key

        if this.FailingDeletes.Contains this.Deletes.Count then
            raise (Azure.RequestFailedException("The staging delete failed."))
        else
            this.Existing.Remove key

/// One blob in the in-memory store, standing in for the Azure client the staging cleanup deletes through.
type private InMemoryStagingBlob(store: InMemoryStagingStore, key: string) =
    inherit Azure.Storage.Blobs.Specialized.BlockBlobClient()

    override _.DownloadContentAsync(_ct: CancellationToken) =
        let details = BlobsModelFactory.BlobDownloadDetails(eTag = Azure.ETag("existing"))
        Task.FromResult(Azure.Response.FromValue(BlobsModelFactory.BlobDownloadResult(content = BinaryData(store.Read key), details = details), null))

    override _.UploadAsync(stream: Stream, options: BlobUploadOptions, _ct: CancellationToken) =
        Assert.That(options.Conditions.IfNoneMatch.Value, Is.EqualTo(Azure.ETag.All))
        use bytes = new MemoryStream()
        stream.CopyTo bytes
        store.Put key (bytes.ToArray())
        Task.FromResult(Azure.Response.FromValue(BlobsModelFactory.BlobContentInfo(eTag = Azure.ETag("created")), null))

    override _.DeleteIfExistsAsync(_snapshots, _conditions, _cancellationToken) = task { return Azure.Response.FromValue(store.DeleteIfExists key, null) }

/// The CAS container the staging cleanup reads from the shared client cache, backed by the in-memory store.
type private InMemoryStagingContainer(store: InMemoryStagingStore) =
    inherit Azure.Storage.Blobs.BlobContainerClient()

    override _.GetBlockBlobClientCore(blobName) = InMemoryStagingBlob(store, blobName)

/// In-memory object storage that keeps each blob's bytes and gives every write a new ETag, as Azure does, so an
/// overwrite or a delete followed by a new write is visible even when the bytes are the same.
type internal VersionedBlobStore() =
    let mutable version = 0

    member val Blobs = Dictionary<string, byte array * string>(StringComparer.Ordinal)

    /// The ETag returned by the first conditional creation of each key.
    member val Created = Dictionary<string, string>(StringComparer.Ordinal)

    /// Every key a delete asked for, in order.
    member val Deletes = ResizeArray<string>()

    /// Runs after a conditional creation has taken effect and before its reply.
    member val AfterCreate: unit -> unit = ignore with get, set

    /// Runs after a delete has taken effect and before its reply; throwing there models a lost reply.
    member val AfterDelete: unit -> unit = ignore with get, set

    /// Writes `key` unconditionally, as an upload through a session's staging grant does.
    member this.Write key (payload: byte array) =
        version <- version + 1
        this.Blobs[ key ] <- (Array.copy payload, $"\"v{version}\"")

    /// The container's contents as comparable values.
    member this.Snapshot() =
        this.Blobs
        |> Seq.map (fun blob -> blob.Key, (Convert.ToHexString(fst blob.Value), snd blob.Value))
        |> Map.ofSeq

/// One blob in the versioned store, answering the four Azure calls that confirmation and cleanup make.
type private VersionedBlob(store: VersionedBlobStore, key: string) =
    inherit Azure.Storage.Blobs.Specialized.BlockBlobClient()

    override _.DownloadContentAsync(_ct: CancellationToken) =
        match store.Blobs.TryGetValue key with
        | true, (payload, etag) ->
            let details = BlobsModelFactory.BlobDownloadDetails(eTag = Azure.ETag etag)
            Task.FromResult(Azure.Response.FromValue(BlobsModelFactory.BlobDownloadResult(content = BinaryData payload, details = details), null))
        | _ -> Task.FromException<_>(Azure.RequestFailedException(404, "missing", "BlobNotFound", null))

    override _.UploadAsync(stream: Stream, options: BlobUploadOptions, _ct: CancellationToken) =
        Assert.That(options.Conditions.IfNoneMatch.Value, Is.EqualTo Azure.ETag.All, "Final bytes are only ever created")

        if store.Blobs.ContainsKey key then
            Task.FromException<_>(Azure.RequestFailedException(409, "existing", "BlobAlreadyExists", null))
        else
            use bytes = new MemoryStream()
            stream.CopyTo bytes
            store.Write key (bytes.ToArray())
            let etag = snd store.Blobs[key]
            store.Created.TryAdd(key, etag) |> ignore
            store.AfterCreate()
            Task.FromResult(Azure.Response.FromValue(BlobsModelFactory.BlobContentInfo(eTag = Azure.ETag etag), null))

    override _.DeleteIfExistsAsync(_snapshots, _conditions, _cancellationToken) =
        task {
            store.Deletes.Add key
            let existed = store.Blobs.Remove key
            store.AfterDelete()
            return Azure.Response.FromValue(existed, null)
        }

/// The CAS container backed by the versioned store.
type private VersionedBlobContainer(store: VersionedBlobStore) =
    inherit Azure.Storage.Blobs.BlobContainerClient()

    override _.GetBlockBlobClientCore(blobName) = VersionedBlob(store, blobName)

/// The server caches the grain identity when routing a confirmation.
type IConfirmationSessionReference =
    inherit IUploadSessionActor
    inherit IGrainBase

/// Drives the real UploadSession grain's Handle through finalize, a stop, and a fresh activation from its stored events,
/// so the instants its completion and cleanup count from are read back from what was persisted (#1145).
[<Parallelizable(ParallelScope.Self)>]
type UploadSessionRestartActorTests() =

    let repositoryId = Guid.Parse("75ce5e36-25f6-4da0-afdd-ad4ad56540d5")
    let storagePoolId = StoragePoolRouting.defaultStoragePoolId
    let stoppedBeforeReminder = "stopped before Reminder.Create"

    /// Event metadata for one request at `timestamp`.
    let metadata correlationId timestamp =
        {
            Timestamp = timestamp
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// One stored upload session's events, kept as the Cosmos grain document JSON an activation reads.
    let storedEvents () =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)),
            (fun () -> List<UploadSessionEvent>())
        )

    /// The finalized upload: one block holding the whole file.
    let fileBytes = Text.Encoding.UTF8.GetBytes("a file uploaded once")

    let block =
        match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = fileBytes } ] with
        | Ok block -> block
        | Error error -> failwith $"The test content block did not encode: {error}"

    let manifest =
        let fileContentHash = FileContentHash(ContentAddress.computeBlake3Hex fileBytes)

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                fileContentHash,
                int64 fileBytes.Length,
                storagePoolId,
                [
                    ContentBlock.Create(block.Address, 0L, int64 fileBytes.Length)
                ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    let start =
        UploadSessionCommand.Start
            {
                UploadSessionId = Guid.Parse("ab6fd828-87a3-4b7a-9c2e-5a83f5e8b1b0")
                OwnerId = Guid.Parse("4f512f0d-d6b0-488a-934c-db16840d2a8d")
                OrganizationId = Guid.Parse("2b4ffda8-1129-47df-9c0c-76371153a807")
                RepositoryId = repositoryId
                StoragePoolId = storagePoolId
                AuthorizedScope = "/src"
                FileContentHash = FileContentHash(ContentAddress.computeBlake3Hex fileBytes)
                ExpectedSize = int64 fileBytes.Length
                ChunkingSuiteId = RabinChunking.SuiteName
                BranchId = None
                SamplingPolicySnapshot = "sparse-key-v1"
                OperationId = "start"
                LibraryPreparation = None
            }

    let intent =
        UploadSessionCommand.RegisterBlockUploadIntent
            {
                OperationId = "intent"
                ContentBlockAddress = block.Address
                LogicalOffset = 0L
                LogicalLength = int64 fileBytes.Length
                ExpectedPayloadLength = block.Payload.LongLength
            }

    let confirm =
        UploadSessionCommand.ConfirmBlockUploaded
            {
                OperationId = "confirm"
                ContentBlockAddress = block.Address
                Payload = block.Payload
                StoragePlacement =
                    {
                        StorageAccountName = "cas-account"
                        StorageContainerName = StorageContainerName "cas-container"
                        ObjectKey = StorageKeys.contentBlockObjectKey block.Address
                        ETag = Some "etag-confirmed"
                    }
            }

    let finalize =
        UploadSessionCommand.FinalizeManifest
            {
                OperationId = "finalize"
                Manifest = manifest
                BlockPayloads =
                    [|
                        { Address = block.Address; Payload = block.Payload }
                    |]
                ClaimedMetadata = Array.empty
            }

    /// Send a scoped upload request through a real HTTP handler and its JSON binding.
    let invokeUpload (session: UploadSessionDto) (parameters: Parameters.Storage.UploadSessionStorageParameters) (handler: HttpHandler) =
        task {
            parameters.OwnerId <- string session.OwnerId
            parameters.OrganizationId <- string session.OrganizationId
            parameters.RepositoryId <- string repositoryId
            parameters.CorrelationId <- "upload"
            parameters.UploadSessionId <- session.UploadSessionId
            parameters.AuthorizedScope <- session.AuthorizedScope
            use activity = new Diagnostics.Activity(parameters.CorrelationId)
            activity.Start() |> ignore

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"

            context.Request.Body <-
                new MemoryStream(Text.Json.JsonSerializer.SerializeToUtf8Bytes(parameters, parameters.GetType(), Constants.JsonSerializerOptions))

            context.Response.Body <- new MemoryStream()
            context.Items[ Constants.CorrelationId ] <- parameters.CorrelationId

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = session.OwnerId
                    OrganizationId = session.OrganizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    HasRepository = true
                    HasOrganization = true
                    HasOwner = true
                }

            context.User <-
                ClaimsPrincipal(
                    ClaimsIdentity(
                        [
                            Claim(PrincipalMapper.GraceUserIdClaim, "tester")
                        ],
                        "test"
                    )
                )

            let! _ = handler (fun ctx -> Task.FromResult(Some ctx)) context

            let body = Text.Encoding.UTF8.GetString((context.Response.Body :?> MemoryStream).ToArray())
            return context.Response.StatusCode, body
        }

    /// Runs one command through the real Handle and returns its decision.
    let handle (actor: IUploadSessionActor) command eventMetadata =
        task {
            match! actor.Handle command eventMetadata with
            | Ok result -> return result.ReturnValue
            | Error error -> return failwith error.Error
        }

    /// What one scenario saw: the stored events, the reminders created, and when block evidence was last read.
    member val private BlockEvents = Unchecked.defaultof<StoredGrainDocument<List<ContentBlockMetadataEvent>>> with get, set

    /// Read the committed block events, independently of the activation.
    member private this.StoredBlock() =
        unbox<ContentBlockMetadataEvent array> this.BlockEvents.Document.Value
        |> Array.fold (fun dto e -> ContentBlockMetadataDto.UpdateDto e dto) ContentBlockMetadataDto.Empty

    member val private Block = Unchecked.defaultof<IContentBlockMetadataActor> with get, set

    /// The stored events of every other block a scenario touches, by grain key.
    member val private OtherBlockEvents = Dictionary<string, StoredGrainDocument<List<ContentBlockMetadataEvent>>>()
    member val private Reminders = ResizeArray<ReminderDto>()
    member val private ReminderWrites = 0 with get, set

    member val private LastEvidenceRead = Instant.MinValue with get, set

    /// Runs on every block evidence read, after the request's own decision; a scenario sets it to act mid-finalize.
    member val private OnEvidenceRead: unit -> unit = ignore with get, set

    /// The activation clock can cross the deadline while a block read is in progress.
    member val private Clock: IClock = SystemClock.Instance with get, set

    /// Runs `body` with a real UploadSession grain over `stored`, a real ContentBlockMetadata grain for each block
    /// address, and doubles for the reminder and dedupe grains. The first finalize Reminder write fails when
    /// `stopBeforeReminder` is set.
    member private this.WithUploadSession
        (stored: StoredGrainDocument<List<UploadSessionEvent>>)
        stopBeforeReminder
        (body: (unit -> Task<IUploadSessionActor>) -> Task)
        =
        let blockDocument () =
            StoredGrainDocument<List<ContentBlockMetadataEvent>>(
                (fun events -> box (events.ToArray())),
                (fun stored -> List<ContentBlockMetadataEvent>(unbox<ContentBlockMetadataEvent array> stored)),
                (fun () -> List<ContentBlockMetadataEvent>())
            )

        let metadataEvents = blockDocument ()
        let blockKey = Grace.Actors.ContentBlockMetadataActorKey.Create storagePoolId block.Address
        let otherBlocks = Dictionary<string, IContentBlockMetadataActor>()
        let mutable activateOther: string -> IContentBlockMetadataActor = fun key -> failwith $"Block {key} was requested before activation."
        this.OtherBlockEvents.Clear()
        this.Reminders.Clear()
        this.LastEvidenceRead <- Instant.MinValue
        this.OnEvidenceRead <- ignore
        this.Clock <- SystemClock.Instance
        let mutable contentBlockMetadata = Unchecked.defaultof<IContentBlockMetadataActor>
        this.ReminderWrites <- 0
        let mutable interruptFinalize = stopBeforeReminder

        let reminder =
            ActorTestHarness.dispatchProxy<IGatedReminderActor> (fun methodInfo arguments ->
                match methodInfo.Name with
                | "get_GrainContext" ->
                    ActorTestHarness.dispatchProxy<IGrainContext> (fun methodInfo _ ->
                        match methodInfo.Name with
                        | "get_GrainId" -> box (GrainId.Create("reminder", "upload-session-restart"))
                        | name -> failwith $"Unexpected reminder context call {name}.")
                    |> box
                | "Get" -> box (Task.FromResult(this.Reminders |> Seq.exactlyOne))
                | "Create" ->
                    let value = unbox<ReminderDto> arguments[0]

                    let completing =
                        match value.State with
                        | ReminderState.UploadSessionPhysicalDeletion state -> state.OperationId = "finalize:cleanup"
                        | _ -> false

                    if interruptFinalize && completing then
                        interruptFinalize <- false
                        box (Task.FromException(InvalidOperationException stoppedBeforeReminder))
                    else
                        this.ReminderWrites <- this.ReminderWrites + 1

                        this.Reminders.RemoveAll(fun saved -> saved.ReminderId = value.ReminderId)
                        |> ignore

                        this.Reminders.Add value
                        box Task.CompletedTask
                | name -> failwith $"Unexpected reminder call {name}.")

        let evidence =
            ActorTestHarness.dispatchProxy<IContentBlockMetadataActor> (fun methodInfo arguments ->
                if methodInfo.Name = "Get" then
                    this.LastEvidenceRead <- SystemClock.Instance.GetCurrentInstant()
                    this.OnEvidenceRead()

                methodInfo.Invoke(contentBlockMetadata, arguments))

        let dedupeManifest =
            ActorTestHarness.dispatchProxy<IDedupeManifestActor> (fun methodInfo _ ->
                match methodInfo.Name with
                | "Register" -> box Task.CompletedTask
                | name -> failwith $"Unexpected dedupe manifest call {name}.")

        let dedupeBlockWindows =
            ActorTestHarness.dispatchProxy<IDedupeBlockWindowsActor> (fun methodInfo _ ->
                match methodInfo.Name with
                | "IndexBlock"
                | "MetadataChanged" -> box Task.CompletedTask
                | name -> failwith $"Unexpected dedupe block-window call {name}.")

        let mutable current = Unchecked.defaultof<IUploadSessionActor>

        let reference =
            ActorTestHarness.dispatchProxy<IConfirmationSessionReference> (fun methodInfo arguments ->
                if methodInfo.Name = "get_GrainContext" then
                    box ((current :?> IGrainBase).GrainContext)
                else
                    methodInfo.Invoke(current, arguments))

        let factory =
            ActorTestHarness.grainFactory (fun grainInterface key ->
                if grainInterface = typeof<IUploadSessionActor> then
                    box reference
                elif grainInterface = typeof<IContentBlockMetadataActor> then
                    let key = unbox<string> key
                    if key = blockKey then box evidence else box (activateOther key)
                elif grainInterface = typeof<IReminderActor> then
                    box reminder
                elif grainInterface = typeof<IDedupeManifestActor> then
                    box dedupeManifest
                elif grainInterface = typeof<IDedupeBlockWindowsActor> then
                    box dedupeBlockWindows
                else
                    failwith $"Unexpected grain {grainInterface.Name}.")

        // Another block's grain starts on first use and, like the main one, is replaced at every activation.
        activateOther <-
            fun key ->
                match otherBlocks.TryGetValue key with
                | true, grain -> grain
                | _ ->
                    if not (this.OtherBlockEvents.ContainsKey key) then
                        this.OtherBlockEvents.Add(key, blockDocument ())

                    let grain = Grace.Actors.ContentBlockMetadata.ContentBlockMetadataActor(this.OtherBlockEvents[ key ].Activate())
                    ActorTestHarness.attachGrain grain (GrainId.Create("contentblockmetadata", key)) factory ignore

                    grain
                        .OnActivateAsync(CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()

                    otherBlocks.Add(key, grain)
                    grain

        let activate () =
            task {
                otherBlocks.Clear()
                let metadataGrain = Grace.Actors.ContentBlockMetadata.ContentBlockMetadataActor(metadataEvents.Activate())
                ActorTestHarness.attachGrain metadataGrain (GrainId.Create("contentblockmetadata", blockKey)) factory ignore

                do! metadataGrain.OnActivateAsync(CancellationToken.None)
                contentBlockMetadata <- metadataGrain :> IContentBlockMetadataActor
                this.BlockEvents <- metadataEvents
                this.Block <- contentBlockMetadata

                let grain = Grace.Actors.UploadSession.UploadSessionActor(stored.Activate(), this.Clock)
                ActorTestHarness.attachGrain grain (GrainId.Create("uploadsession", "upload-session-restart")) factory ignore
                do! grain.OnActivateAsync(CancellationToken.None)
                current <- grain
                return current
            }

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let previous = Grace.Server.ApplicationContext.grainFactory

                try
                    Grace.Server.ApplicationContext.grainFactory <- factory
                    do! body activate
                finally
                    Grace.Server.ApplicationContext.grainFactory <- previous
            })

    /// Starts an upload session and stores its one block, ready to finalize.
    member private _.Upload(actor: IUploadSessionActor) =
        task {
            let now = SystemClock.Instance.GetCurrentInstant()
            let! _ = handle actor start (metadata "start" now)
            let! _ = handle actor intent (metadata "intent" now)
            let! _ = handle actor confirm (metadata "confirm" now)
            ()
        }

    /// A finalize request that arrived 16 minutes before its evidence was verified, as slow hydration leaves it, is
    /// persisted with the instant of verification: a fresh activation reads that stamp from the stored Finalized event
    /// and CompletedAt, and the cleanup reminder it created is due a fixed retention after it.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.AFinalizeIsPersistedWithTheInstantItsEvidenceWasVerified() =
        let stored = storedEvents ()

        this.WithUploadSession stored false (fun activate ->
            task {
                let! first = activate ()
                do! this.Upload first

                let requestArrived =
                    SystemClock.Instance.GetCurrentInstant()
                    - Duration.FromMinutes 16L

                let! _ = handle first finalize (metadata "finalize" requestArrived)
                let verified = this.LastEvidenceRead

                let! restarted = activate ()
                let! events = restarted.GetEvents "events"
                let! upload = restarted.Get "upload"

                let finalized =
                    events
                    |> Seq.filter (fun stored ->
                        match stored.Event with
                        | UploadSessionEventType.Finalized _ -> true
                        | _ -> false)
                    |> Seq.toArray

                Assert.That(finalized.Length, Is.EqualTo 1, "One durable Finalized event")
                let stamp = finalized[0].Metadata.Timestamp

                let due =
                    stamp
                    + Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(stamp, Is.GreaterThanOrEqualTo verified, "Finalized is stamped at or after the last evidence read")
                        Assert.That(upload.CompletedAt, Is.EqualTo(Some stamp), "CompletedAt after a fresh activation")
                        Assert.That(upload.CleanupReminderScheduledAt, Is.EqualTo(Some due), "CleanupReminderScheduledAt")

                        Assert.That(
                            this.Reminders
                            |> Seq.map (fun reminder -> reminder.ReminderTime)
                            |> Seq.toArray,
                            Is.EqualTo [| due |],
                            "The cleanup reminder"
                        ))
                )
            })

    /// A finalize request can carry an instant from a server whose clock runs an hour ahead of the grain's. The grain
    /// stamps Finalized, CompletedAt and the cleanup reminder at its own verification instant, never the request's,
    /// and a retry from that clock, on a fresh activation, keeps all three.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.AFinalizeRequestFromAClockAheadIsStampedWhenItsEvidenceIsVerified() =
        let stored = storedEvents ()

        this.WithUploadSession stored false (fun activate ->
            task {
                let! first = activate ()
                do! this.Upload first

                let requestArrived =
                    SystemClock.Instance.GetCurrentInstant()
                    + Duration.FromHours 1

                let! _ = handle first finalize (metadata "finalize" requestArrived)
                let finished = SystemClock.Instance.GetCurrentInstant()
                let verified = this.LastEvidenceRead

                let! restarted = activate ()
                let! replay = handle restarted finalize (metadata "retry" (requestArrived + Duration.FromHours 1))
                let! upload = restarted.Get "after-retry"
                let! events = restarted.GetEvents "events"

                let stamp =
                    events
                    |> Seq.pick (fun stored ->
                        match stored.Event with
                        | UploadSessionEventType.Finalized _ -> Some stored.Metadata.Timestamp
                        | _ -> None)

                let due =
                    stamp
                    + Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(stamp, Is.GreaterThanOrEqualTo verified, "Finalized is stamped at or after the last evidence read")
                        Assert.That(stamp, Is.LessThanOrEqualTo finished, "Finalized is stamped by the grain's clock, before the request's instant")
                        Assert.That(replay.WasIdempotentReplay, Is.True, "The retry is a replay")
                        Assert.That(upload.CompletedAt, Is.EqualTo(Some stamp), "CompletedAt after the retry")
                        Assert.That(upload.CleanupReminderScheduledAt, Is.EqualTo(Some due), "CleanupReminderScheduledAt")

                        Assert.That(
                            this.Reminders
                            |> Seq.map (fun reminder -> reminder.ReminderTime)
                            |> Seq.distinct
                            |> Seq.toArray,
                            Is.EqualTo [| due |],
                            "Every cleanup reminder"
                        ))
                )
            })

    /// A server can stop after it persists Finalized and before it creates the cleanup reminder. The retry, an hour
    /// later on a fresh activation, still schedules cleanup a fixed retention after the first completion, both in the
    /// reminder it creates and in CleanupReminderScheduledAt. Without the stop, the same holds for the first request.
    [<TestCase(true)>]
    [<TestCase(false)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.ARestartedFinalizeKeepsTheCleanupDeadlineOfItsFirstCompletion(stopBeforeReminder: bool) =
        let stored = storedEvents ()

        this.WithUploadSession stored stopBeforeReminder (fun activate ->
            task {
                let! first = activate ()
                do! this.Upload first

                let! stopped =
                    task {
                        try
                            let! _ = handle first finalize (metadata "finalize" (SystemClock.Instance.GetCurrentInstant()))
                            return false
                        with
                        | :? InvalidOperationException as error when error.Message = stoppedBeforeReminder -> return true
                    }

                Assert.That(stopped, Is.EqualTo stopBeforeReminder, "The first request stopped before Reminder.Create")

                let! restarted = activate ()
                let! reloaded = restarted.Get "reloaded"
                let completedAt = reloaded.CompletedAt.Value

                let due =
                    completedAt
                    + Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration

                let beforeReplay = this.ReminderWrites
                let! replay = handle restarted finalize (metadata "retry" (completedAt + Duration.FromHours 1))
                Assert.That(this.ReminderWrites - beforeReplay, Is.EqualTo(if stopBeforeReminder then 1 else 0), "Repair only interrupted scheduling")
                let! upload = restarted.Get "after-retry"
                let! events = restarted.GetEvents "events"

                let scheduled =
                    events
                    |> Seq.choose (fun stored ->
                        match stored.Event with
                        | UploadSessionEventType.CleanupReminderScheduled (_, reminderTime) -> Some reminderTime
                        | _ -> None)
                    |> Seq.toArray

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(replay.WasIdempotentReplay, Is.True, "The retry is a replay")
                        Assert.That(upload.CompletedAt, Is.EqualTo(Some completedAt), "CompletedAt survives the retry")
                        Assert.That(scheduled, Is.EqualTo [| due |], "One CleanupReminderScheduled, due a retention after completion")
                        Assert.That(upload.CleanupReminderScheduledAt, Is.EqualTo(Some due), "CleanupReminderScheduledAt")
                        Assert.That(this.Reminders.Count, Is.GreaterThanOrEqualTo 1, "A cleanup reminder exists")

                        Assert.That(
                            this.Reminders
                            |> Seq.map (fun reminder -> reminder.ReminderTime)
                            |> Seq.distinct
                            |> Seq.toArray,
                            Is.EqualTo [| due |],
                            "Every cleanup reminder is due a retention after completion"
                        ))
                )
            })

    /// Rehydrate the Started event and retry its OperationId with a different or omitted Branch.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.UploadBranchSurvivesRestart() =
        let stored = storedEvents ()

        this.WithUploadSession stored false (fun activate ->
            task {
                let now = SystemClock.Instance.GetCurrentInstant()
                let assigned = Guid.NewGuid()

                let command branch =
                    match start with
                    | UploadSessionCommand.Start s -> UploadSessionCommand.Start { s with BranchId = branch }
                    | _ -> failwith "Expected Start"

                let! first = activate ()
                let! _ = handle first (command (Some assigned)) (metadata "start" now)
                let! restarted = activate ()

                for branch in [ None; Some(Guid.NewGuid()) ] do
                    let! retry = restarted.Handle (command branch) (metadata "retry" now)
                    Assert.That(Result.isError retry, Is.True)

                let! replay = handle restarted (command (Some assigned)) (metadata "retry" now)
                Assert.That(replay.WasIdempotentReplay, Is.True)
                Assert.That(replay.Session.BranchId, Is.EqualTo(Some assigned))
            })

    /// A finalize request is not progress until its evidence has been verified. It cannot restart the hour.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.ExpiryDuringFinalizeEvidenceRead() =
        let stored = storedEvents ()

        this.WithUploadSession stored false (fun activate ->
            task {
                let started = Instant.FromUtc(2026, 12, 7, 9, 0)
                let mutable now = started

                this.Clock <-
                    { new IClock with
                        member _.GetCurrentInstant() = now
                    }

                let! first = activate ()
                do! this.Upload first
                let deadline = started.Plus(Duration.FromMinutes 60L)
                now <- deadline.Minus(Duration.FromTicks 1L)
                this.OnEvidenceRead <- fun () -> now <- deadline
                let! result = first.Handle finalize (metadata "finalize" now)
                Assert.That(now, Is.EqualTo deadline)
                Assert.That(Result.isError result, Is.True, "Verification reached the deadline before Finalized.")
                let! restarted = activate ()
                let! retry = restarted.Handle finalize (metadata "retry" now)
                Assert.That(Result.isError retry, Is.True)
                let! session = restarted.Get "check"
                Assert.That(session.FinalizedManifestAddress.IsNone, Is.True)
                Assert.That(session.CompletedAt, Is.EqualTo(Some deadline))
                Assert.That(this.Reminders.Count, Is.EqualTo 1)
            })

    /// A first finalize validates its manifest and bytes once, when Handle decides it, and never again after the block
    /// evidence reads that follow. Its payload is corrupted once those reads begin, as a second validation would see
    /// it; the finalize still succeeds with one Finalized event, because nothing reads the bytes again.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.AFirstFinalizeValidatesItsBytesOnce() =
        let stored = storedEvents ()
        let payload = Array.copy block.Payload

        let finalizeOnce =
            UploadSessionCommand.FinalizeManifest
                {
                    OperationId = "finalize-once"
                    Manifest = manifest
                    BlockPayloads =
                        [|
                            { Address = block.Address; Payload = payload }
                        |]
                    ClaimedMetadata = Array.empty
                }

        this.WithUploadSession stored false (fun activate ->
            task {
                let! first = activate ()
                do! this.Upload first
                let mutable corrupted = false

                this.OnEvidenceRead <-
                    fun () ->
                        if not corrupted then
                            corrupted <- true
                            payload[payload.Length - 1] <- payload[payload.Length - 1] ^^^ 0xFFuy

                let! result = first.Handle finalizeOnce (metadata "finalize-once" (SystemClock.Instance.GetCurrentInstant()))
                let! events = first.GetEvents "events"

                let finalized =
                    events
                    |> Seq.filter (fun stored ->
                        match stored.Event with
                        | UploadSessionEventType.Finalized _ -> true
                        | _ -> false)
                    |> Seq.length

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(corrupted, Is.True, "The payload changed after the decision")

                        Assert.That(
                            (match result with
                             | Ok _ -> "finalized"
                             | Error error -> error.Error),
                            Is.EqualTo "finalized",
                            "The finalize"
                        )

                        Assert.That(finalized, Is.EqualTo 1, "Finalized events"))
                )
            })

    /// An expired session's cleanup deletes the staging copy of each block it intended to upload before it records
    /// anything. When the second of two staging deletes fails, the cleanup writes no event and keeps both intents, so
    /// a retry from the stored events, with the first staging copy already gone, deletes the rest, records
    /// PhysicalStateDeleted and compacts. Only this session's staging keys are ever deleted: a sibling session's
    /// staging copy of the same block and the block's durable copy stay.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.StagingDeleteFailureRetainsIntentsForRetry() =
        let stored = storedEvents ()
        let uploadSessionId = Guid.Parse("d3c0f0a4-6b1e-4f0b-9a55-2f4e8c1d7a90")
        let siblingSessionId = Guid.Parse("8e7b1c52-0d4f-4b8e-a1c3-6f9d2e5b3c71")

        let secondBytes = Text.Encoding.UTF8.GetBytes("a second block in the same upload")

        let secondBlock =
            match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = secondBytes } ] with
            | Ok block -> block
            | Error error -> failwith $"The second content block did not encode: {error}"

        let startExpiring =
            match start with
            | UploadSessionCommand.Start started ->
                UploadSessionCommand.Start { started with UploadSessionId = uploadSessionId; StoragePoolId = StoragePoolRouting.defaultStoragePoolId }
            | _ -> failwith "The start command is not a Start."

        // The in-memory CAS container this test's cleanup deletes through, seeded into the shared client cache.
        let stagingStorage () =
            let route =
                match StoragePoolRouting.resolveStoragePoolRouteForStoragePoolId repositoryId StoragePoolRouting.defaultStoragePoolId "route" with
                | Ok route -> route
                | Error error -> failwith error.Error

            let stagingKey (sessionId: Guid) address =
                StoragePoolRouting.objectKeyInShard route.Shard $"staging/repositories/{repositoryId}/upload-sessions/{sessionId:N}/content-blocks/{address}"

            let firstKey = stagingKey uploadSessionId block.Address
            let secondKey = stagingKey uploadSessionId secondBlock.Address
            let siblingKey = stagingKey siblingSessionId block.Address
            let durableKey = StoragePoolRouting.objectKeyInShard route.Shard (StorageKeys.contentBlockObjectKey block.Address)

            let storage =
                InMemoryStagingStore [ firstKey
                                       secondKey
                                       siblingKey
                                       durableKey ]

            storage.FailingDeletes.Add 2 |> ignore
            let containerKey = $"CasCon:{route.Shard.StorageAccountName}-{route.Shard.StorageContainerName}"

            Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
                Utilities.memoryCache,
                containerKey,
                InMemoryStagingContainer storage :> Azure.Storage.Blobs.BlobContainerClient
            )
            |> ignore

            containerKey, storage, firstKey, secondKey, siblingKey, durableKey

        let intentFor operationId address (payload: byte array) length =
            UploadSessionCommand.RegisterBlockUploadIntent
                {
                    OperationId = operationId
                    ContentBlockAddress = address
                    LogicalOffset = 0L
                    LogicalLength = length
                    ExpectedPayloadLength = payload.LongLength
                }

        let intentEvents (events: UploadSessionEvent seq) =
            events
            |> Seq.filter (fun stored ->
                match stored.Event with
                | UploadSessionEventType.BlockUploadIntentRegistered _ -> true
                | _ -> false)
            |> Seq.length

        this.WithUploadSession stored false (fun activate ->
            task {
                let containerKey, storage, firstKey, secondKey, siblingKey, durableKey = stagingStorage ()

                try
                    let! first = activate ()
                    // Deliver a due expiry Reminder, after the full retention interval.
                    let now =
                        SystemClock
                            .Instance
                            .GetCurrentInstant()
                            .Minus(Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration)

                    let! _ = handle first startExpiring (metadata "start" now)
                    let! _ = handle first (intentFor "intent-first" block.Address block.Payload (int64 fileBytes.Length)) (metadata "intent-first" now)

                    let! _ =
                        handle
                            first
                            (intentFor "intent-second" secondBlock.Address secondBlock.Payload (int64 secondBytes.Length))
                            (metadata "intent-second" now)

                    let! _ = handle first (UploadSessionCommand.Expire "expire") (metadata "expire" now)

                    let cleanup = this.Reminders |> Seq.exactlyOne
                    let writesBeforeCleanup = stored.Writes
                    let documentBeforeCleanup = stored.Document

                    let! failed =
                        (first :> IGraceReminderWithGuidKey)
                            .ReceiveReminderAsync cleanup

                    let deletesInFailedAttempt = storage.Deletes.ToArray()
                    let writesAfterFailure = stored.Writes
                    let documentAfterFailure = stored.Document

                    let! reloaded = activate ()
                    let! retained = reloaded.Get "retained"
                    let! retainedEvents = reloaded.GetEvents "retained-events"
                    // GetEvents returns the activation's live list, which the retry compacts in place.
                    let retainedEvents = retainedEvents |> Seq.toArray

                    let! retried =
                        (reloaded :> IGraceReminderWithGuidKey)
                            .ReceiveReminderAsync cleanup

                    let deletesInRetry =
                        storage.Deletes.ToArray()
                        |> Array.skip deletesInFailedAttempt.Length

                    let! afterRetry = activate ()
                    let! deleted = afterRetry.Get "deleted"
                    let! compacted = afterRetry.GetEvents "compacted"

                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(
                                (match failed with
                                 | Ok () -> "cleaned up"
                                 | Error _ -> "failed"),
                                Is.EqualTo "failed",
                                "The cleanup whose second staging delete fails"
                            )

                            Assert.That(deletesInFailedAttempt, Is.EqualTo [| firstKey; secondKey |], "Staging deletes in the failed attempt")
                            Assert.That(writesAfterFailure, Is.EqualTo writesBeforeCleanup, "Session writes in the failed attempt")
                            Assert.That(documentAfterFailure, Is.EqualTo documentBeforeCleanup, "The stored session after the failed attempt")

                            Assert.That(
                                retained.LifecycleState,
                                Is.EqualTo UploadSessionLifecycleState.RetentionPending,
                                "The reloaded session waits for cleanup"
                            )

                            Assert.That(
                                retained.BlockUploadIntents
                                |> Array.map (fun intent -> intent.ContentBlockAddress),
                                Is.EqualTo [| block.Address
                                              secondBlock.Address |],
                                "The reloaded session keeps both staging intents"
                            )

                            Assert.That(intentEvents retainedEvents, Is.EqualTo 2, "Stored intent events after the failed attempt")

                            Assert.That(
                                (match retried with
                                 | Ok () -> "cleaned up"
                                 | Error error -> error.Error),
                                Is.EqualTo "cleaned up",
                                "The retry"
                            )

                            Assert.That(deletesInRetry, Is.EqualTo [| firstKey; secondKey |], "Staging deletes in the retry")
                            Assert.That(deleted.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted, "The session after the retry")
                            Assert.That(deleted.BlockUploadIntents, Is.Empty, "Staging intents after the retry")
                            Assert.That(intentEvents compacted, Is.EqualTo 0, "Stored intent events after compaction")

                            Assert.That(
                                compacted
                                |> Seq.filter (fun stored ->
                                    match stored.Event with
                                    | UploadSessionEventType.PhysicalStateDeleted _ -> true
                                    | _ -> false)
                                |> Seq.length,
                                Is.EqualTo 1,
                                "Stored PhysicalStateDeleted events"
                            )

                            Assert.That(
                                storage.Deletes |> Seq.distinct |> Seq.toArray,
                                Is.EqualTo [| firstKey; secondKey |],
                                "Every key the cleanup deleted is this session's staging key"
                            )

                            Assert.That(
                                storage.Existing,
                                Is.EquivalentTo [ siblingKey
                                                  durableKey ],
                                "What storage keeps"
                            ))
                    )
                finally
                    Utilities.memoryCache.Remove containerKey
            })

    /// An upload abandoned by its client expires only because its Reminder is delivered at the inactivity deadline.
    /// Its staging copy stays until retention ends, then only that session's key is deleted. Every delivery reaches a
    /// fresh activation, and state is read from the stored document because Get would itself expire an overdue session.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.ReminderExpiryDeletesStagingOnlyAfterRetention() =
        let stored = storedEvents ()

        /// The committed session, read without asking the grain.
        let saved () =
            stored.Activate().State
            |> Seq.fold (fun dto recorded -> UploadSessionDto.UpdateDto recorded dto) UploadSessionDto.Default

        let route =
            match StoragePoolRouting.resolveStoragePoolRouteForStoragePoolId repositoryId storagePoolId "route" with
            | Ok route -> route
            | Error error -> failwith error.Error

        let stagingKey (sessionId: Guid) =
            StoragePoolRouting.objectKeyInShard route.Shard $"staging/repositories/{repositoryId}/upload-sessions/{sessionId:N}/content-blocks/{block.Address}"

        let secondKey = stagingKey (Guid.Parse "8e7b1c52-0d4f-4b8e-a1c3-6f9d2e5b3c71")
        let containerKey = $"CasCon:{route.Shard.StorageAccountName}-{route.Shard.StorageContainerName}"

        this.WithUploadSession stored false (fun activate ->
            task {
                let started = Instant.FromUtc(2026, 12, 7, 9, 0)
                let deadline = started.Plus(Duration.FromHours 1)
                let retentionEnds = deadline.Plus(Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration)
                let tick = Duration.FromTicks 1L
                let mutable now = started

                this.Clock <-
                    { new IClock with
                        member _.GetCurrentInstant() = now
                    }

                let! first = activate ()
                let! initial = handle first start (metadata "start" now)
                let! _ = handle first intent (metadata "intent" now)
                let ownedKey = stagingKey initial.Session.UploadSessionId

                let storage =
                    InMemoryStagingStore [ ownedKey
                                           secondKey ]

                /// Deliver one Reminder to a fresh activation at `instant`; true means it was accepted.
                let deliver instant reminder =
                    task {
                        now <- instant
                        let! current = activate ()

                        let! result =
                            (current :> IGraceReminderWithGuidKey)
                                .ReceiveReminderAsync reminder

                        return Result.isOk result
                    }

                /// Nothing has been deleted, and the committed session still names the unfinished block.
                let checkRetained (lifecycle: UploadSessionLifecycleState) step =
                    let session = saved ()
                    Assert.That(storage.Deletes, Is.Empty, $"Staging deletes {step}")
                    Assert.That(session.LifecycleState, Is.EqualTo lifecycle, $"The stored session {step}")

                    Assert.That(
                        session.BlockUploadIntents
                        |> Array.map (fun intent -> intent.ContentBlockAddress),
                        Is.EqualTo [| block.Address |],
                        $"The stored intents {step}"
                    )

                Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
                    Utilities.memoryCache,
                    containerKey,
                    InMemoryStagingContainer storage :> Azure.Storage.Blobs.BlobContainerClient
                )
                |> ignore

                try
                    let inactivity = this.Reminders |> Seq.exactlyOne
                    Assert.That(inactivity.ReminderTime, Is.EqualTo deadline, "The inactivity Reminder")

                    let! early = deliver (deadline.Minus tick) inactivity
                    Assert.That(early, Is.False, "A delivery before the deadline stays pending")
                    checkRetained UploadSessionLifecycleState.UploadingBlocks "before the deadline"

                    let! expired = deliver deadline inactivity
                    Assert.That(expired, Is.True, "The delivery at the deadline")
                    checkRetained UploadSessionLifecycleState.RetentionPending "at the deadline"

                    let expirations =
                        stored.Activate().State
                        |> Seq.choose (fun recorded ->
                            match recorded.Event with
                            | UploadSessionEventType.Expired _ -> Some recorded.Metadata.Timestamp
                            | _ -> None)
                        |> Seq.toArray

                    Assert.That(expirations, Is.EqualTo [| deadline |], "Stored Expired events")
                    let retention = this.Reminders |> Seq.exactlyOne
                    Assert.That(retention.ReminderTime, Is.EqualTo retentionEnds, "The retention Reminder")

                    let! _ = deliver (retentionEnds.Minus tick) inactivity
                    checkRetained UploadSessionLifecycleState.RetentionPending "after a repeated inactivity delivery"
                    Assert.That(this.Reminders |> Seq.exactlyOne, Is.EqualTo retention, "The repeated delivery keeps the retention Reminder")

                    let! beforeEnd = deliver (retentionEnds.Minus tick) retention
                    Assert.That(beforeEnd, Is.False, "A delivery before retention ends stays pending")
                    checkRetained UploadSessionLifecycleState.RetentionPending "before retention ends"

                    let! cleaned = deliver retentionEnds retention
                    Assert.That(cleaned, Is.True, "The delivery when retention ends")
                    let! reloaded = activate ()
                    let! deleted = reloaded.Get "deleted"

                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(storage.Deletes, Is.EqualTo [| ownedKey |], "Staging deletes when retention ends")
                            Assert.That(storage.Existing, Is.EquivalentTo [ secondKey ], "The second session's staging copy stays")
                            Assert.That(saved().LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted, "The stored session")
                            Assert.That(deleted.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted, "The reactivated session"))
                    )
                finally
                    Utilities.memoryCache.Remove containerKey
            })

    /// Exercise the HTTP caller and both real actors with a controlled staging read and conditional final PUT.
    /// "closed" ends the session during the staging read, after the handler saw it active and before the actor decides.
    /// "empty retry" restarts after the final PUT but before confirmation is saved. Empty staging cannot confirm that PUT.
    /// A committed final PUT outlives the refusal and the retention cleanup, which deletes only this session's staging.
    [<TestCase("closed");
      TestCase("staging");
      TestCase("shared");
      TestCase("interrupted");
      TestCase("empty retry");
      TestCase("put");
      TestCase("hold");
      TestCase("lost hold");
      TestCase("abandon")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.ConfirmationAcrossDeadline(scenario: string) =
        let stored = storedEvents ()

        this.WithUploadSession stored false (fun activate ->
            task {
                let started = SystemClock.Instance.GetCurrentInstant()
                let deadline = started.Plus(Duration.FromHours 1)
                let mutable now = started

                this.Clock <-
                    { new IClock with
                        member _.GetCurrentInstant() = now
                    }

                let! actor = activate ()
                let! initial = handle actor start (metadata "start" now)
                let session = initial.Session
                let! _ = handle actor intent (metadata "intent" now)

                let route =
                    match StoragePoolRouting.resolveStoragePoolRouteForStoragePoolId repositoryId storagePoolId "route" with
                    | Ok route -> route
                    | Error error -> failwith error.Error

                let placement = Grace.Actors.Services.getContentBlockStagingPlacement route repositoryId session.UploadSessionId block.Address None
                let finalKey = StoragePoolRouting.objectKeyInShard route.Shard (StorageKeys.contentBlockObjectKey block.Address)
                let storage = InMemoryStagingStore [ placement.ObjectKey ]
                let sibling = Guid.NewGuid()
                let shared = scenario <> "staging" && scenario <> "put"

                if shared then
                    let! held = this.Block.AcquireUploadHold repositoryId sibling (metadata "sibling" now)
                    Assert.That(held, Is.EqualTo(Ok(): Result<unit, GraceError>))

                if scenario = "shared" || scenario = "abandon" then
                    storage.Existing.Add finalKey |> ignore

                let mutable puts = 0
                let mutable reads = 0
                let mutable response = String.Empty
                let mutable stagedPayload = block.Payload

                storage.Read <-
                    fun key ->
                        Assert.That(storage.Existing.Contains key, Is.True)

                        if key = placement.ObjectKey then
                            reads <- reads + 1
                            if scenario = "staging" then now <- deadline

                            if scenario = "closed" then
                                (handle actor (UploadSessionCommand.Abandon "abandon") (metadata "abandon" now))
                                    .GetAwaiter()
                                    .GetResult()
                                |> ignore

                            stagedPayload
                        else
                            block.Payload

                storage.Put <-
                    fun key payload ->
                        Assert.That(payload, Is.EqualTo block.Payload)
                        Assert.That(key, Is.EqualTo finalKey)
                        puts <- puts + 1

                        Assert.That(
                            this
                                .StoredBlock()
                                .UploadHolds.Contains(repositoryId, session.UploadSessionId),
                            Is.True
                        )

                        if scenario = "put" then now <- deadline

                        if not (storage.Existing.Add key) then
                            raise (Azure.RequestFailedException(409, "existing", "BlobAlreadyExists", null))

                let cacheKey = $"CasCon:{route.Shard.StorageAccountName}-{route.Shard.StorageContainerName}"

                Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
                    Utilities.memoryCache,
                    cacheKey,
                    InMemoryStagingContainer storage :> Azure.Storage.Blobs.BlobContainerClient
                )
                |> ignore

                try
                    let parameters = Parameters.Storage.ConfirmContentBlockUploadParameters()
                    parameters.StoragePlacement <- placement
                    parameters.ContentBlockAddress <- block.Address
                    parameters.OperationId <- "confirm"

                    let invoke () =
                        task {
                            let! status, body = invokeUpload session parameters Grace.Server.Storage.ConfirmContentBlockUpload
                            response <- body
                            TestContext.Out.WriteLine($"{status} reads={reads} puts={puts}")
                            return status
                        }

                    now <- deadline.Minus(Duration.FromSeconds 1L)

                    if scenario = "interrupted" then
                        parameters.BranchId <- string (Guid.NewGuid())
                        let! refused = invoke ()
                        Assert.That(refused, Is.EqualTo 400)
                        Assert.That(reads, Is.Zero)
                        Assert.That(puts, Is.Zero)
                        parameters.BranchId <- String.Empty

                    let interrupted =
                        scenario = "interrupted"
                        || scenario = "empty retry"

                    if interrupted then
                        stored.BeforeCommit <- fun _ -> failwith "confirmation not saved"

                    if scenario = "hold" then
                        this.BlockEvents.AfterCommit <- fun _ -> now <- deadline

                    if scenario = "lost hold" then
                        this.BlockEvents.AfterCommit <- fun _ -> failwith "lost hold reply"

                    let! status = invoke ()
                    this.BlockEvents.AfterCommit <- ignore

                    if scenario = "closed" then
                        Assert.That(response, Does.Contain "UploadSession is waiting for cleanup and cannot be changed by ConfirmBlockUploaded.")

                    let noPut =
                        scenario = "closed"
                        || scenario = "staging"
                        || scenario = "hold"
                        || scenario = "lost hold"

                    Assert.That(reads, Is.EqualTo 1)
                    Assert.That(puts, Is.EqualTo(if noPut then 0 else 1))
                    let evidence = this.StoredBlock()
                    Assert.That(evidence.UploadHolds.Contains(repositoryId, sibling), Is.EqualTo shared)
                    let owner = repositoryId, session.UploadSessionId

                    if scenario = "lost hold" then
                        Assert.That(status, Is.EqualTo 500)
                        Assert.That(evidence.UploadHolds.Contains owner, Is.True)
                        let! _ = activate ()
                        now <- deadline
                        let! retry = invoke ()
                        Assert.That(retry, Is.EqualTo 400)
                    elif interrupted
                         || scenario = "shared"
                         || scenario = "abandon" then
                        Assert.That(evidence.UploadHolds.Contains owner, Is.True)

                        if interrupted then
                            Assert.That(status, Is.Not.EqualTo 200)
                            stored.BeforeCommit <- ignore
                            let! restarted = activate ()

                            if scenario = "empty retry" then
                                Assert.That(storage.Existing.Contains finalKey, Is.True)
                                storage.Existing.Add placement.ObjectKey |> ignore
                                stagedPayload <- Array.empty
                                let! refused = invoke ()
                                Assert.That(refused, Is.EqualTo 400)
                                Assert.That(response, Does.Contain "payload length mismatch")
                                Assert.That(reads, Is.EqualTo 2)
                                Assert.That(puts, Is.EqualTo 1)
                                let! pending = restarted.Get "after empty retry"
                                Assert.That(pending.ConfirmedBlockUploads, Is.Empty)
                                Assert.That(this.StoredBlock().UploadHolds, Is.EqualTo evidence.UploadHolds)

                                // The refusal removed only staging. Retry the same operation with the original bytes.
                                Assert.That(storage.Existing.Contains finalKey, Is.True)
                                Assert.That(storage.Existing.Add placement.ObjectKey, Is.True)
                                stagedPayload <- block.Payload

                            let! retry = invoke ()
                            Assert.That(retry, Is.EqualTo 200)
                        else
                            Assert.That(status, Is.EqualTo 200)

                        let! resumed = activate ()
                        let! saved = resumed.Get "saved"
                        Assert.That(saved.ConfirmedBlockUploads.Length, Is.EqualTo 1)

                        Assert.That(
                            saved.ConfirmedBlockUploads[0]
                                .StoragePlacement
                                .ETag,
                            Is.EqualTo(Some "existing")
                        )

                        let terminal =
                            if scenario = "abandon" then
                                UploadSessionCommand.Abandon "abandon"
                            else
                                finalize

                        let! _ = handle resumed terminal (metadata "terminal" now)
                        ()
                    else
                        Assert.That(status, Is.EqualTo 400)
                        let! resumed = activate ()
                        now <- deadline.Plus(Duration.FromSeconds 200L)
                        let! retry = invoke ()
                        Assert.That(retry, Is.EqualTo 400)
                        let! saved = resumed.Get "saved"
                        Assert.That(saved.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                        Assert.That(saved.ConfirmedBlockUploads, Is.Empty)
                        Assert.That(reads, Is.EqualTo 1)

                    Assert.That(this.Reminders.Count, Is.EqualTo 1)
                    let after = this.StoredBlock()
                    Assert.That(after.RetiredUploadHolds.Contains owner, Is.True)
                    Assert.That(after.UploadHolds.Contains owner, Is.False)
                    Assert.That(after.UploadHolds.Contains(repositoryId, sibling), Is.EqualTo shared)
                    Assert.That(storage.Existing.Contains finalKey, Is.EqualTo(not noPut))
                    Assert.That(storage.Deletes, Does.Not.Contain finalKey)

                    // Restage through the old grant, then deliver the retention Reminder to a fresh activation.
                    Assert.That(storage.Existing.Add placement.ObjectKey, Is.True, "The handler already removed staging")
                    storage.Deletes.Clear()
                    let retention = this.Reminders |> Seq.exactlyOne
                    now <- retention.ReminderTime
                    let! closing = activate ()

                    let! cleaned =
                        (closing :> IGraceReminderWithGuidKey)
                            .ReceiveReminderAsync retention

                    Assert.That(Result.isOk cleaned, Is.True, "The retention delivery")
                    Assert.That(storage.Deletes, Is.EqualTo [| placement.ObjectKey |], "Keys deleted by the retention cleanup")
                    Assert.That(storage.Existing, Is.EquivalentTo(if noPut then [] else [ finalKey ]), "What storage keeps")
                    Assert.That(this.StoredBlock().UploadHolds.Contains owner, Is.False)

                    Assert.That(
                        this
                            .StoredBlock()
                            .UploadHolds.Contains(repositoryId, sibling),
                        Is.EqualTo shared
                    )
                finally
                    Utilities.memoryCache.Remove cacheKey
            })

    /// #1276 1276A: retention cleanup is interrupted after storage has already changed, and a fresh activation finishes it.
    /// Only the closed session's staging disappears. The final bytes it committed keep the ETag their creation returned,
    /// and another session's staging of the same block is unchanged. ConfirmationAcrossDeadline covers how each session
    /// closes; StagingDeleteFailureRetainsIntentsForRetry covers a delete that fails without taking effect.
    [<TestCase("abandoned", "lost delete reply")>]
    [<TestCase("abandoned", "stopped before save")>]
    [<TestCase("abandoned", "stopped after save")>]
    [<TestCase("omitted", "lost delete reply")>]
    [<TestCase("omitted", "stopped before save")>]
    [<TestCase("omitted", "stopped after save")>]
    [<TestCase("late", "lost delete reply")>]
    [<TestCase("late", "stopped before save")>]
    [<TestCase("late", "stopped after save")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.InterruptedCleanupKeepsFinalBytesAndOtherStaging(final: string, interruption: string) =
        let stored = storedEvents ()
        let sessionId = Guid.NewGuid()
        let otherSessionId = Guid.NewGuid()

        // Unique bytes give this run its own final and staging keys.
        let ownBytes = Text.Encoding.UTF8.GetBytes $"bytes owned by upload {sessionId:N}"

        let ownBlock =
            match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = ownBytes } ] with
            | Ok encoded -> encoded
            | Error error -> failwith $"The owned block did not encode: {error}"

        let startOwned =
            match start with
            | UploadSessionCommand.Start started -> UploadSessionCommand.Start { started with UploadSessionId = sessionId }
            | _ -> failwith "Expected Start"

        let ownIntent =
            UploadSessionCommand.RegisterBlockUploadIntent
                {
                    OperationId = "own-intent"
                    ContentBlockAddress = ownBlock.Address
                    LogicalOffset = int64 fileBytes.Length
                    LogicalLength = int64 ownBytes.Length
                    ExpectedPayloadLength = ownBlock.Payload.LongLength
                }

        let route =
            match StoragePoolRouting.resolveStoragePoolRouteForStoragePoolId repositoryId storagePoolId "route" with
            | Ok route -> route
            | Error error -> failwith error.Error

        let staging owner address = Grace.Actors.Services.getContentBlockStagingPlacement route repositoryId owner address None
        let finalKey address = StoragePoolRouting.objectKeyInShard route.Shard (StorageKeys.contentBlockObjectKey address)

        // Cleanup deletes in the order the intents were registered.
        let ownStaging =
            [|
                (staging sessionId block.Address).ObjectKey
                (staging sessionId ownBlock.Address).ObjectKey
            |]

        let store = VersionedBlobStore()
        store.Write ownStaging[0] block.Payload
        store.Write ownStaging[1] ownBlock.Payload

        let otherStaging =
            (staging otherSessionId ownBlock.Address)
                .ObjectKey

        store.Write otherStaging ownBlock.Payload
        let otherUpload = store.Snapshot()[otherStaging]

        /// The committed session events, read without asking the grain.
        let savedEvents () = stored.Activate().State

        /// How many deletions and how many upload intents the committed session records.
        let recorded () =
            let count matches = savedEvents () |> Seq.filter matches |> Seq.length

            count (fun e ->
                match e.Event with
                | UploadSessionEventType.PhysicalStateDeleted _ -> true
                | _ -> false),
            count (fun e ->
                match e.Event with
                | UploadSessionEventType.BlockUploadIntentRegistered _ -> true
                | _ -> false)

        this.WithUploadSession stored false (fun activate ->
            task {
                let started = SystemClock.Instance.GetCurrentInstant()
                let mutable now = started

                this.Clock <-
                    { new IClock with
                        member _.GetCurrentInstant() = now
                    }

                let! actor = activate ()
                let! initial = handle actor startOwned (metadata "start" now)
                let! _ = handle actor intent (metadata "intent" now)
                let! _ = handle actor ownIntent (metadata "own-intent" now)
                let cacheKey = $"CasCon:{route.Shard.StorageAccountName}-{route.Shard.StorageContainerName}"

                Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
                    Utilities.memoryCache,
                    cacheKey,
                    VersionedBlobContainer store :> Azure.Storage.Blobs.BlobContainerClient
                )
                |> ignore

                try
                    /// Confirm one staged block through the HTTP handler, which creates its final blob.
                    let confirmStaged address operationId =
                        task {
                            let parameters = Parameters.Storage.ConfirmContentBlockUploadParameters()
                            parameters.StoragePlacement <- staging sessionId address
                            parameters.ContentBlockAddress <- address
                            parameters.OperationId <- operationId
                            return! invokeUpload initial.Session parameters Grace.Server.Storage.ConfirmContentBlockUpload
                        }

                    if final = "late" then
                        now <- started.Plus(Duration.FromMinutes 59L)
                        store.AfterCreate <- fun () -> now <- started.Plus(Duration.FromHours 1)

                    let! status, body = confirmStaged ownBlock.Address "confirm-own"
                    Assert.That(status, Is.EqualTo(if final = "late" then 400 else 200), body)

                    match final with
                    | "abandoned" ->
                        let! _ = handle actor (UploadSessionCommand.Abandon "abandon") (metadata "abandon" now)
                        ()
                    | "omitted" ->
                        let! included, includedBody = confirmStaged block.Address "confirm-included"
                        Assert.That(included, Is.EqualTo 200, includedBody)
                        let! _ = handle actor finalize (metadata "finalize" now)
                        ()
                    | _ -> ()

                    // The confirm handler removes its own staging. Delayed uploads through the old grant put both copies back.
                    store.Write ownStaging[0] block.Payload
                    store.Write ownStaging[1] ownBlock.Payload
                    store.Deletes.Clear()
                    let before = store.Snapshot()
                    let ownFinal = finalKey ownBlock.Address

                    Assert.That(
                        before[ownFinal],
                        Is.EqualTo((Convert.ToHexString ownBlock.Payload, store.Created[ownFinal])),
                        "The final blob before cleanup is the one the confirmation created"
                    )

                    Assert.That(before.TryFind otherStaging, Is.EqualTo(Some otherUpload), "The other session's staging before cleanup")

                    let expected =
                        ownStaging
                        |> Array.fold (fun blobs key -> Map.remove key blobs) before

                    /// Everything outside the closed session's staging has the bytes and ETag it had before cleanup.
                    let checkKept step =
                        let kept =
                            ownStaging
                            |> Array.fold (fun blobs key -> Map.remove key blobs) (store.Snapshot())

                        Assert.That(kept, Is.EqualTo expected, $"Blobs outside this session's staging {step}")
                        Assert.That(store.Deletes |> Seq.distinct, Is.SubsetOf ownStaging, $"Keys deleted {step}")

                    let retention = this.Reminders |> Seq.exactlyOne
                    now <- retention.ReminderTime
                    let pending = stored.Document
                    let mutable interruptions = 0

                    match interruption with
                    | "lost delete reply" ->
                        store.AfterDelete <-
                            fun () ->
                                interruptions <- interruptions + 1
                                // The Azure client raises this once its own retries run out.
                                raise (AggregateException("Retry failed", Azure.RequestFailedException "reply lost"))
                    | "stopped before save" ->
                        stored.BeforeCommit <-
                            fun _ ->
                                interruptions <- interruptions + 1
                                failwith "stopped before save"
                    | "stopped after save" ->
                        stored.AfterCommit <-
                            fun _ ->
                                interruptions <- interruptions + 1
                                failwith "stopped after save"
                    | name -> failwith $"Unexpected interruption {name}."

                    /// Deliver the retention Reminder to a fresh activation; true means cleanup reported success.
                    let deliver () =
                        task {
                            let! current = activate ()

                            try
                                let! result =
                                    (current :> IGraceReminderWithGuidKey)
                                        .ReceiveReminderAsync retention

                                return Result.isOk result
                            with
                            | _ when interruptions > 0 -> return false
                        }

                    let! first = deliver ()
                    Assert.That(first, Is.False, "The interrupted cleanup is not reported as done, so its Reminder stays")
                    Assert.That(interruptions, Is.EqualTo 1, "The interruption happened")
                    checkKept "after the interruption"

                    if interruption = "lost delete reply" then
                        Assert.That(store.Blobs.ContainsKey ownStaging[0], Is.False, "The delete took effect without a reply")
                        Assert.That(store.Blobs.ContainsKey ownStaging[1], Is.True, "The second delete was never sent")
                    else
                        Assert.That(ownStaging |> Array.exists store.Blobs.ContainsKey, Is.False, "Staging was deleted before the stop")

                    if interruption = "stopped after save" then
                        Assert.That(recorded (), Is.EqualTo((1, 2)), "The deletion is saved and the intents are not yet compacted")
                    else
                        Assert.That(stored.Document, Is.EqualTo pending, "The interrupted cleanup saved nothing")

                    store.AfterDelete <- ignore
                    stored.BeforeCommit <- ignore
                    stored.AfterCommit <- ignore
                    let! second = deliver ()
                    Assert.That(second, Is.True, "Redelivery to a fresh activation finishes cleanup")
                    checkKept "after cleanup"
                    Assert.That(store.Snapshot(), Is.EqualTo expected, "This session's staging is gone")
                    Assert.That(recorded (), Is.EqualTo((1, 0)), "One saved deletion and no intents")

                    let ownKey = Grace.Actors.ContentBlockMetadataActorKey.Create storagePoolId ownBlock.Address

                    let holds =
                        unbox<ContentBlockMetadataEvent array> this.OtherBlockEvents[ownKey].Document.Value
                        |> Array.fold (fun dto e -> ContentBlockMetadataDto.UpdateDto e dto) ContentBlockMetadataDto.Empty

                    Assert.That(holds.UploadHolds.Contains(repositoryId, sessionId), Is.False, "The closed session's hold")
                    Assert.That(holds.RetiredUploadHolds.Contains(repositoryId, sessionId), Is.True, "The closed session's retired hold")

                    TestContext.Out.WriteLine(
                        $"session={sessionId:N} final={ownFinal} etag={store.Created[ownFinal]} deletes={store.Deletes.Count} kept={expected.Count}"
                    )
                finally
                    Utilities.memoryCache.Remove cacheKey
            })

    /// #1276 through `/storage/claimReuseRanges`: replaying a recorded claim leaves the deadline one hour after its
    /// admission. One tick before that deadline a new range is claimed. At the deadline the same request is refused,
    /// after expiry is saved. One activation serves every request, so a deadline moved only in memory is seen too.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.HttpClaimAcrossDeadlineAfterReplay(expired: bool) =
        let stored = storedEvents ()

        this.WithUploadSession stored false (fun activate ->
            task {
                let started = SystemClock.Instance.GetCurrentInstant()
                let mutable now = started

                this.Clock <-
                    { new IClock with
                        member _.GetCurrentInstant() = now
                    }

                let! actor = activate ()
                let! initial = handle actor start (metadata "start" now)

                let seed: MergeContentBlockPhysicalRanges =
                    {
                        OperationId = "shared"
                        StoragePoolId = storagePoolId
                        ContentBlockAddress = block.Address
                        BlockFormatVersion = 1s
                        StoragePlacement =
                            {
                                StorageAccountName = "cas-account"
                                StorageContainerName = StorageContainerName "cas-container"
                                ObjectKey = StorageKeys.contentBlockObjectKey block.Address
                                ETag = Some "existing"
                            }
                        Ranges =
                            [|
                                { OrdinalStart = 0; OrdinalCount = 1; PhysicalOffset = 0L; PhysicalLength = 10L; ActiveManifestCount = 1 }
                                { OrdinalStart = 1; OrdinalCount = 1; PhysicalOffset = 10L; PhysicalLength = 10L; ActiveManifestCount = 1 }
                            |]
                        ExpectedMetadataVersion = None
                        RequireMissingMetadata = true
                        ExpectedRanges = Array.empty
                        IsFinalizeContribution = false
                    }

                let! seeded = this.Block.MergePhysicalRanges seed (metadata "shared" now)

                let version =
                    match seeded with
                    | Ok value -> value.ReturnValue.Metadata.MetadataVersion
                    | Error error -> failwith error.Error

                let hints: ContentBlockReuseRangeHint array =
                    [| 0; 1 |]
                    |> Array.map (fun ordinal ->
                        {
                            StoragePoolId = storagePoolId
                            ContentBlockAddress = block.Address
                            OrdinalStart = ordinal
                            OrdinalCount = 1
                            MetadataVersion = version
                        })

                // The handler reads the system clock for discovery expiry, so a refusal here can come only from the session.
                let discovery =
                    UploadSessionCommand.IssueDedupeDiscovery
                        { OperationId = "discovery"; ExpiresAt = started.Plus(Duration.FromHours 3); MinimumReuseRunLength = 1; Hints = hints }

                let! _ = handle actor discovery (metadata "discovery" now)

                /// Claims one hint through the production handler at the session's current time.
                let claim operationId hint =
                    let request =
                        Parameters.Storage.ClaimReuseRangesParameters(OperationId = operationId, DiscoveryOperationId = "discovery", Hints = [| hint |])

                    invokeUpload initial.Session request Grace.Server.Storage.ClaimReuseRanges

                /// Reads the decision out of a successful response.
                let decision (status: int, body: string) =
                    Assert.That(status, Is.EqualTo 200, body)

                    Text
                        .Json
                        .JsonSerializer
                        .Deserialize<GraceReturnValue<UploadSessionDecision>>(
                            body,
                            Constants.JsonSerializerOptions
                        )
                        .ReturnValue

                /// Folds the committed document, independently of the activation.
                let saved () =
                    ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> stored.Document.Value)
                    |> Seq.fold (fun dto e -> UploadSessionDto.UpdateDto e dto) UploadSessionDto.Default

                now <- started.Plus(Duration.FromMinutes 10L)
                let deadline = now.Plus(Duration.FromHours 1)
                let! first = claim "claim" hints[0]
                Assert.That((decision first).WasIdempotentReplay, Is.False)
                let recorded = stored.Document.Value

                now <- started.Plus(Duration.FromMinutes 40L)
                let! replay = claim "claim" hints[0]
                Assert.That((decision replay).WasIdempotentReplay, Is.True)
                Assert.That(stored.Document.Value, Is.EqualTo recorded, "The replay writes nothing")

                now <- if expired then deadline else deadline.Minus(Duration.FromTicks 1L)
                let! next = claim "next" hints[1]

                if expired then
                    let status, body = next
                    Assert.That(status, Is.EqualTo 400, body)
                    Assert.That(body, Does.Contain "UploadSession is waiting for cleanup and cannot be changed by ClaimReuseRanges.")
                    let closed = saved ()
                    Assert.That(closed.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                    Assert.That(closed.CompletedAt, Is.EqualTo(Some deadline))
                    Assert.That(closed.ClaimedReuseRanges, Has.Length.EqualTo 1)

                    // The recorded claim still replays, but it reports the closed session and cannot reopen it.
                    let refused = stored.Document.Value
                    now <- deadline.Plus(Duration.FromMinutes 1L)
                    let! late = claim "claim" hints[0]
                    let late = decision late
                    Assert.That(late.WasIdempotentReplay, Is.True)
                    Assert.That(late.Session.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                    let! retry, retryBody = claim "next" hints[1]
                    Assert.That(retry, Is.EqualTo 400, retryBody)
                    Assert.That(stored.Document.Value, Is.EqualTo refused, "Neither retry writes")
                else
                    Assert.That((decision next).WasIdempotentReplay, Is.False)
                    let still = saved ()
                    Assert.That(still.LifecycleState, Is.EqualTo UploadSessionLifecycleState.ClaimingRanges)
                    Assert.That(still.ClaimedReuseRanges, Has.Length.EqualTo 2)
            })

    /// A previous intent can have the ID that cleanup will use. Check every committed document so a later retry
    /// cannot hide the loss of the intent before the deletion was recorded.
    [<TestCase(false, false, false)>]
    [<TestCase(false, false, true)>]
    [<TestCase(false, true, false)>]
    [<TestCase(false, true, true)>]
    [<TestCase(true, false, false)>]
    [<TestCase(true, false, true)>]
    [<TestCase(true, true, false)>]
    [<TestCase(true, true, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.CleanupRecordsDeletionBeforeDiscardingIntent(viaReminder: bool, expire: bool, collision: bool) =
        let stored = storedEvents ()
        let cleanupId = if expire then "expire:cleanup" else "finalize:cleanup"
        let intentId = if collision then cleanupId else "intent"

        let register =
            match intent with
            | UploadSessionCommand.RegisterBlockUploadIntent request -> UploadSessionCommand.RegisterBlockUploadIntent { request with OperationId = intentId }
            | _ -> failwith "Expected RegisterBlockUploadIntent."

        let route =
            match StoragePoolRouting.resolveStoragePoolRouteForStoragePoolId repositoryId StoragePoolRouting.defaultStoragePoolId "route" with
            | Ok route -> route
            | Error error -> failwith error.Error

        let containerKey = $"CasCon:{route.Shard.StorageAccountName}-{route.Shard.StorageContainerName}"
        let storage = InMemoryStagingStore Seq.empty

        /// Read the intent and deletion IDs from the serialized document, independently of the active grain.
        let records () =
            let events = stored.Activate().State

            let intents =
                events
                |> Seq.choose (fun e ->
                    match e.Event with
                    | UploadSessionEventType.BlockUploadIntentRegistered (id, _) -> Some id
                    | _ -> None)
                |> Seq.toArray

            let deletions =
                events
                |> Seq.choose (fun e ->
                    match e.Event with
                    | UploadSessionEventType.PhysicalStateDeleted id -> Some id
                    | _ -> None)
                |> Seq.toArray

            intents, deletions

        this.WithUploadSession stored false (fun activate ->
            task {
                Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
                    Utilities.memoryCache,
                    containerKey,
                    InMemoryStagingContainer storage :> Azure.Storage.Blobs.BlobContainerClient
                )
                |> ignore

                try
                    let mutable now = SystemClock.Instance.GetCurrentInstant()

                    this.Clock <-
                        { new IClock with
                            member _.GetCurrentInstant() = now
                        }

                    let! actor = activate ()
                    let! _ = handle actor start (metadata "start" now)
                    let! _ = handle actor register (metadata "intent" now)

                    if expire then
                        let! _ = handle actor (UploadSessionCommand.Expire "expire") (metadata "expire" now)
                        ()
                    else
                        let! _ = handle actor confirm (metadata "confirm" now)
                        let! _ = handle actor finalize (metadata "finalize" now)
                        ()

                    let reminder = this.Reminders |> Seq.exactlyOne
                    let! pending = actor.Get "pending"
                    Assert.That(pending.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                    Assert.That(pending.CleanupReminderOperationId, Is.EqualTo(Some cleanupId))
                    Assert.That(records (), Is.EqualTo(([| intentId |], Array.empty<string>)))

                    let commits = ResizeArray<string array * string array>()
                    stored.AfterCommit <- fun _ -> commits.Add(records ())

                    // Exercise deletion at the recorded retention deadline on both delivery paths.
                    now <- reminder.ReminderTime
                    let mutable current = actor

                    for attempt in 0..2 do
                        commits.Clear()

                        if viaReminder then
                            match! (current :> IGraceReminderWithGuidKey)
                                .ReceiveReminderAsync reminder
                                with
                            | Ok () -> ()
                            | Error error -> failwith error.Error
                        else
                            let! decision = handle current (UploadSessionCommand.DeletePhysicalState cleanupId) (metadata $"cleanup-{attempt}" now)
                            if attempt > 0 then Assert.That(decision.WasIdempotentReplay, Is.True)

                        if attempt = 0 then
                            Assert.That(commits[0], Is.EqualTo(([| intentId |], [| cleanupId |])), "Commit deletion with the intent still present")

                        for _, deletions in commits do
                            Assert.That(deletions, Is.EqualTo [| cleanupId |], $"Deletion history during delivery {attempt}")

                        Assert.That(records (), Is.EqualTo((Array.empty<string>, [| cleanupId |])), $"Stored after delivery {attempt}")
                        let! reloaded = activate ()
                        current <- reloaded
                        let! deleted = reloaded.Get "deleted"
                        Assert.That(deleted.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted)
                        Assert.That(deleted.FinalizedManifestAddress, Is.EqualTo pending.FinalizedManifestAddress)

                    Assert.That(storage.Deletes.Count, Is.EqualTo(if viaReminder || expire then 1 else 0))
                finally
                    Utilities.memoryCache.Remove containerKey
            })

    /// Reuse contributes the block once. Only a session that registered an upload intent retires a hold,
    /// including when cleanup has to finish the contribution after a restart without a client replay.
    [<TestCase("reuse only"); TestCase("rejected merge"); TestCase("lost reply")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.ClaimedBlockSurvivesCleanupAndReplay(scenario: string) =
        let hasIntent = scenario <> "reuse only"
        let stored = storedEvents ()

        this.WithUploadSession stored false (fun activate ->
            task {
                let mutable now = SystemClock.Instance.GetCurrentInstant()

                this.Clock <-
                    { new IClock with
                        member _.GetCurrentInstant() = now
                    }

                let! actor = activate ()
                let! started = handle actor start (metadata "start" now)
                let session = started.Session

                if hasIntent then
                    let! _ = handle actor intent (metadata "intent" now)
                    ()

                let route =
                    match StoragePoolRouting.resolveStoragePoolRouteForStoragePoolId repositoryId storagePoolId "route" with
                    | Ok route -> route
                    | Error error -> failwith error.Error

                let placement = StoragePoolRouting.storagePlacementForObjectKey route.Shard (StorageKeys.contentBlockObjectKey block.Address) (Some "existing")
                let staging = Grace.Actors.Services.getContentBlockStagingPlacement route repositoryId session.UploadSessionId block.Address None

                let stagingKeys = if hasIntent then [| staging.ObjectKey |] else Array.empty
                let storage = InMemoryStagingStore(Seq.append [ placement.ObjectKey ] stagingKeys)

                storage.Read <-
                    fun key ->
                        Assert.That(key, Is.EqualTo placement.ObjectKey)
                        block.Payload

                let seed: MergeContentBlockPhysicalRanges =
                    {
                        OperationId = "shared"
                        StoragePoolId = storagePoolId
                        ContentBlockAddress = block.Address
                        BlockFormatVersion = 1s
                        StoragePlacement = placement
                        Ranges =
                            [|
                                { OrdinalStart = 0; OrdinalCount = 1; PhysicalOffset = 0L; PhysicalLength = int64 fileBytes.Length; ActiveManifestCount = 1 }
                            |]
                        ExpectedMetadataVersion = None
                        RequireMissingMetadata = true
                        ExpectedRanges = Array.empty
                        IsFinalizeContribution = false
                    }

                let! seeded = this.Block.MergePhysicalRanges seed (metadata "shared" now)

                let existing =
                    match seeded with
                    | Ok value -> value.ReturnValue.Metadata
                    | Error error -> failwith error.Error

                let sibling = Guid.NewGuid()
                let! held = this.Block.AcquireUploadHold repositoryId sibling (metadata "sibling" now)
                Assert.That(Result.isOk held, Is.True)

                let hint: ContentBlockReuseRangeHint =
                    {
                        StoragePoolId = storagePoolId
                        ContentBlockAddress = block.Address
                        OrdinalStart = 0
                        OrdinalCount = 1
                        MetadataVersion = existing.MetadataVersion
                    }

                let discovery =
                    UploadSessionCommand.IssueDedupeDiscovery
                        { OperationId = "discovery"; ExpiresAt = now.Plus(Duration.FromMinutes 10L); MinimumReuseRunLength = 1; Hints = [| hint |] }

                let! _ = handle actor discovery (metadata "discovery" now)
                now <- now.Plus(Duration.FromMinutes 3L)
                let claim = Parameters.Storage.ClaimReuseRangesParameters(OperationId = "claim", DiscoveryOperationId = "discovery", Hints = [| hint |])
                let original = this.Reminders |> Seq.exactlyOne
                let! claimStatus, claimBody = invokeUpload session claim Grace.Server.Storage.ClaimReuseRanges
                Assert.That(claimStatus, Is.EqualTo 200, claimBody)
                Assert.That(this.Reminders |> Seq.exactlyOne, Is.EqualTo original)
                Assert.That(this.ReminderWrites, Is.EqualTo 1, "Only Start writes a Reminder")
                now <- now.Plus(Duration.FromMinutes 1L)
                let! repeated, _ = invokeUpload session claim Grace.Server.Storage.ClaimReuseRanges
                Assert.That(repeated, Is.EqualTo 200)
                Assert.That(this.ReminderWrites, Is.EqualTo 1, "Claim replay")
                let key = $"CasCon:{route.Shard.StorageAccountName}-{route.Shard.StorageContainerName}"

                Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
                    Utilities.memoryCache,
                    key,
                    InMemoryStagingContainer storage :> Azure.Storage.Blobs.BlobContainerClient
                )
                |> ignore

                try
                    let beforeMerge = this.BlockEvents.Writes
                    let mergeId = $"finish:repository:{repositoryId:N}:upload-session:{session.UploadSessionId:N}:content-block-metadata:{block.Address}"

                    /// The retirement event follows the merge in the same document.
                    let interrupt (events: List<ContentBlockMetadataEvent>) =
                        if
                            events.Exists (fun e ->
                                match e.Event with
                                | ContentBlockMetadataEventType.PhysicalRangesMerged (id, _) -> id = mergeId
                                | _ -> false) then
                            failwith "interrupted claimed merge"

                    let expectedStatus, mergeCommitted =
                        match scenario with
                        | "reuse only" -> 200, true
                        | "rejected merge" ->
                            this.BlockEvents.BeforeCommit <- interrupt
                            500, false
                        | "lost reply" ->
                            this.BlockEvents.AfterCommit <- interrupt
                            500, true
                        | _ -> failwith $"Unexpected claim scenario {scenario}."

                    let request = Parameters.Storage.FinalizeManifestUploadParameters(OperationId = "finish", Manifest = manifest)
                    let! status, body = invokeUpload session request Grace.Server.Storage.FinalizeManifestUpload
                    Assert.That(status, Is.EqualTo expectedStatus, body)
                    this.BlockEvents.BeforeCommit <- ignore
                    this.BlockEvents.AfterCommit <- ignore
                    let reminder = this.Reminders |> Seq.exactlyOne
                    Assert.That(reminder.ReminderId, Is.EqualTo original.ReminderId)
                    Assert.That(this.ReminderWrites, Is.EqualTo 2, "Completion replaces inactivity with retention once")
                    now <- reminder.ReminderTime.Plus(Duration.FromSeconds 1L)
                    let! restarted = activate ()
                    let! pending = restarted.Get "pending"
                    Assert.That(pending.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))
                    Assert.That(pending.ConfirmedBlockUploads, Is.Empty)
                    Assert.That(pending.BlockUploadIntents, Has.Length.EqualTo(if hasIntent then 1 else 0))
                    Assert.That(pending.ClaimedReuseRanges, Has.Length.EqualTo 1)

                    /// Inspect both collections in the committed document, including after cleanup and replay.
                    let checkHolds (retired: bool) =
                        let saved = this.StoredBlock()
                        let owner = repositoryId, session.UploadSessionId
                        Assert.That(saved.UploadHolds.Contains owner, Is.False)
                        Assert.That(saved.RetiredUploadHolds.Contains owner, Is.EqualTo retired, "Only an upload intent can be retired.")
                        Assert.That(saved.UploadHolds.Contains(repositoryId, sibling), Is.True)

                    /// Count this session's persisted contributions independently of the shared block's seed.
                    let merges () =
                        unbox<ContentBlockMetadataEvent array> this.BlockEvents.Document.Value
                        |> Array.sumBy (fun recorded ->
                            match recorded.Event with
                            | ContentBlockMetadataEventType.PhysicalRangesMerged (id, _) when id = mergeId -> 1
                            | _ -> 0)

                    Assert.That(merges (), Is.EqualTo(if mergeCommitted then 1 else 0))
                    checkHolds (hasIntent && mergeCommitted)

                    for attempt in 1..2 do
                        let! current = activate ()

                        let! result =
                            (current :> IGraceReminderWithGuidKey)
                                .ReceiveReminderAsync reminder

                        match result with
                        | Error error -> failwith error.Error
                        | Ok () -> ()

                        let! saved = current.Get "deleted"
                        Assert.That(saved.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted)
                        Assert.That(saved.FinalizedManifestAddress, Is.EqualTo pending.FinalizedManifestAddress)
                        Assert.That(merges (), Is.EqualTo 1)
                        Assert.That(this.BlockEvents.Writes - beforeMerge, Is.EqualTo 1)
                        let after = this.StoredBlock()
                        Assert.That(after.Metadata.Value.Ranges, Is.EqualTo existing.Ranges)
                        checkHolds hasIntent

                    Assert.That(storage.Deletes, Is.EqualTo stagingKeys)
                    Assert.That(storage.Existing.Contains placement.ObjectKey, Is.True)
                    let! replay, replayBody = invokeUpload session request Grace.Server.Storage.FinalizeManifestUpload
                    Assert.That(replay, Is.EqualTo 200, replayBody)
                    Assert.That(merges (), Is.EqualTo 1)
                    checkHolds hasIntent
                finally
                    Utilities.memoryCache.Remove key
            })

    /// A wakeup captured before completion must not compact the session during retention. If the
    /// replacement failed, the captured delivery restores it without a client replay.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.InactivityDeliveryAfterCompletion(interrupted: bool) =
        let stored = storedEvents ()

        this.WithUploadSession stored interrupted (fun activate ->
            task {
                let mutable now = SystemClock.Instance.GetCurrentInstant()

                this.Clock <-
                    { new IClock with
                        member _.GetCurrentInstant() = now
                    }

                let! actor = activate ()
                do! this.Upload actor
                let original = this.Reminders |> Seq.exactlyOne
                now <- original.ReminderTime.Minus(Duration.FromSeconds 1L)
                let due = now.Plus(Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration)

                try
                    let! _ = handle actor finalize (metadata "finish" now)
                    Assert.That(interrupted, Is.False)
                with
                | :? InvalidOperationException as error when
                    interrupted
                    && error.Message = stoppedBeforeReminder
                    ->
                    ()

                let! restarted = activate ()
                now <- original.ReminderTime

                let! result =
                    (restarted :> IGraceReminderWithGuidKey)
                        .ReceiveReminderAsync original

                Assert.That(Result.isOk result, Is.True)
                let! saved = restarted.Get "pending"
                Assert.That(saved.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                Assert.That(saved.BlockUploadIntents, Has.Length.EqualTo 1)
                let pending = this.Reminders |> Seq.exactlyOne
                Assert.That(pending.ReminderTime, Is.EqualTo due)
                Assert.That(pending.ReminderId, Is.EqualTo original.ReminderId)
                Assert.That(this.ReminderWrites, Is.EqualTo 2)
            })
