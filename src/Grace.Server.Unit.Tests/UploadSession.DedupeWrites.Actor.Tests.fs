namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open Grace.Types.UploadSession
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Reflection
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// One file to upload and finalize: its blocks, its manifest, and the upload session that carries it.
type DedupeWritesFile = { SessionId: Guid; Blocks: ContentBlockFormat.EncodedContentBlock array; Manifest: FileManifest; Bytes: byte array }

/// What one Finalize asked of DedupeIndex and ContentBlockMetadata, and what DedupeIndex stored for it.
type DedupeWritesTally =
    {
        RegisterCalls: int
        MetadataWriteCalls: int
        PersistedWrites: int
        PersistedBytes: int64
        DedupeReads: int
        MetadataReads: int
        MetadataMerges: int
    }

    /// DedupeIndex calls that write its stored item.
    member this.DedupeWriteCalls = this.RegisterCalls + this.MetadataWriteCalls

/// An in-process cluster for Finalize: real UploadSession, ContentBlockMetadata and DedupeIndex grains, a reminder
/// double, and a count of every DedupeIndex and ContentBlockMetadata call and every DedupeIndex item write.
type DedupeWritesCluster(storagePoolId: StoragePoolId) =
    let counts = Dictionary<string, int>()
    let persistedBytes = ResizeArray<int64>()

    let count name =
        counts[name] <- match counts.TryGetValue name with
                        | true, current -> current + 1
                        | false, _ -> 1

    /// The DedupeIndex item, kept as the Cosmos grain document JSON grain storage writes; each write's size is kept.
    let dedupeDocument =
        StoredGrainDocument<DedupeIndex.DedupeIndexState>(
            (fun state ->
                let document = ActorTestHarness.toCosmosGrainDocument state
                persistedBytes.Add(int64 (Text.Encoding.UTF8.GetByteCount document))
                box document),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<DedupeIndex.DedupeIndexState> (unbox<string> document)),
            (fun () -> DedupeIndex.DedupeIndexState.Empty)
        )

    let metadataGrains = Dictionary<string, IContentBlockMetadataActor>()
    let documents = Dictionary<string, StoredGrainDocument<List<ContentBlockMetadataEvent>>>()
    let metadataProxies = Dictionary<string, IContentBlockMetadataActor>()
    let mutable dedupeGrain = Unchecked.defaultof<IDedupeIndexActor>
    let mutable factory = Unchecked.defaultof<IGrainFactory>

    /// Calls `target` the way a grain reference would, surfacing the grain's own exception.
    let invoke (methodInfo: MethodInfo) (target: obj) (arguments: obj array) =
        try
            methodInfo.Invoke(target, arguments)
        with
        | :? TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException

    let mutable pending = Grace.Types.Reminder.ReminderDto.Default

    let reminder =
        ActorTestHarness.dispatchProxy<IGatedReminderActor> (fun methodInfo arguments ->
            match methodInfo.Name with
            | "get_GrainContext" ->
                ActorTestHarness.dispatchProxy<IGrainContext> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "get_GrainId" -> box (GrainId.Create("reminder", "upload-session-dedupe-writes"))
                    | name -> failwith $"Unexpected reminder context call {name}.")
                |> box
            | "Get" -> box (Task.FromResult pending)
            | "Create" ->
                pending <- unbox arguments[0]
                box Task.CompletedTask
            | name -> failwith $"Unexpected reminder call {name}.")

    /// The last successful write to the session Reminder.
    member _.PendingReminder = pending

    /// Runs before each DedupeIndex call reaches the grain, with the method name and arguments; throwing fails the call.
    member val BeforeDedupeCall: string -> obj array -> unit = (fun _ _ -> ()) with get, set

    /// Runs after each DedupeIndex call has completed, with the method name and arguments.
    member val AfterDedupeCall: string -> obj array -> unit = (fun _ _ -> ()) with get, set

    /// The real DedupeIndex grain, for reads that are not counted.
    member _.Dedupe = dedupeGrain

    /// The stored DedupeIndex item.
    member _.DedupeDocument = dedupeDocument

    /// The real ContentBlockMetadata grain for a block, for reads that are not counted.
    member this.MetadataGrain(contentBlockAddress: ContentBlockAddress) =
        this.MetadataProxy(ContentBlockMetadataActorKey.Create storagePoolId contentBlockAddress)
        |> ignore

        metadataGrains[ContentBlockMetadataActorKey.Create storagePoolId contentBlockAddress]

    /// Keep committed JSON documents across activations, including when a merge fails before or after commit.
    member private _.Document(key) =
        match documents.TryGetValue key with
        | true, document -> document
        | _ ->
            let document =
                StoredGrainDocument<List<ContentBlockMetadataEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> stored)),
                    (fun () -> List<ContentBlockMetadataEvent>())
                )

            documents.Add(key, document)
            document

    /// The stored block document, independent of the current grain's event list.
    member this.BlockDocument address = this.Document(ContentBlockMetadataActorKey.Create storagePoolId address)

    /// Discard both the grain instances and the proxies that routed calls to them.
    member _.RestartBlocks() =
        metadataGrains.Clear()
        metadataProxies.Clear()

    /// The counted reference to the ContentBlockMetadata grain for `key`, activating the grain on first use.
    member private this.MetadataProxy(key: string) =
        match metadataProxies.TryGetValue key with
        | true, proxy -> proxy
        | false, _ ->
            let events = this.Document key

            let grain = Grace.Actors.ContentBlockMetadata.ContentBlockMetadataActor(events.Activate())
            ActorTestHarness.attachGrain grain (GrainId.Create("contentblockmetadata", key)) factory ignore

            (grain.OnActivateAsync CancellationToken.None)
                .GetAwaiter()
                .GetResult()

            metadataGrains[key] <- grain :> IContentBlockMetadataActor

            let proxy =
                ActorTestHarness.dispatchProxy<IContentBlockMetadataActor> (fun methodInfo arguments ->
                    count $"Metadata.{methodInfo.Name}"
                    invoke methodInfo metadataGrains[key] arguments)

            metadataProxies[key] <- proxy
            proxy

    /// Runs `body` with this cluster as the process-wide actor context.
    member this.Run(body: unit -> Task) =
        let dedupeProxy =
            ActorTestHarness.dispatchProxy<IDedupeIndexActor> (fun methodInfo arguments ->
                count $"Dedupe.{methodInfo.Name}"
                this.BeforeDedupeCall methodInfo.Name arguments
                let result = invoke methodInfo dedupeGrain arguments

                match result with
                | :? Task as call when not call.IsCompleted -> failwith $"DedupeIndex.{methodInfo.Name} did not complete in its turn."
                | _ -> ()

                this.AfterDedupeCall methodInfo.Name arguments
                result)

        factory <-
            ActorTestHarness.grainFactory (fun grainInterface key ->
                if grainInterface = typeof<IContentBlockMetadataActor> then
                    box (this.MetadataProxy(unbox<string> key))
                elif grainInterface = typeof<IReminderActor> then
                    box reminder
                elif grainInterface = typeof<IDedupeIndexActor> then
                    box dedupeProxy
                else
                    failwith $"Unexpected grain {grainInterface.Name}.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let grain =
                    Grace.Actors.DedupeIndexActor.DedupeIndexActor(
                        Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                        dedupeDocument.Activate()
                    )

                ActorTestHarness.attachGrain grain (GrainId.Create("dedupeindex", Grace.Actors.DedupeIndexActor.GrainKey)) factory ignore
                do! grain.OnActivateAsync(CancellationToken.None)
                dedupeGrain <- grain :> IDedupeIndexActor
                do! body ()
            })

    /// Starts a fresh activation of an UploadSession grain over `stored`.
    member _.ActivateSession (sessionId: Guid) (stored: StoredGrainDocument<List<UploadSessionEvent>>) =
        task {
            let grain = Grace.Actors.UploadSession.UploadSessionActor(stored.Activate())
            ActorTestHarness.attachGrain grain (GrainId.Create("uploadsession", sessionId.ToString("N"))) factory ignore
            do! grain.OnActivateAsync(CancellationToken.None)
            return grain :> IUploadSessionActor
        }

    /// Starts counting: a later `Tally` reports only what happened after this call.
    member _.Mark() = Dictionary<string, int>(counts), dedupeDocument.Writes, persistedBytes.Count

    /// What happened since `mark`.
    member _.Tally((mark: Dictionary<string, int>, writes: int, bytesIndex: int)) =
        let since name =
            let now =
                match counts.TryGetValue name with
                | true, value -> value
                | false, _ -> 0

            let before =
                match mark.TryGetValue name with
                | true, value -> value
                | false, _ -> 0

            now - before

        let sinceAny (names: string list) = names |> List.sumBy since

        {
            RegisterCalls = since "Dedupe.RegisterFinalizedManifest"
            MetadataWriteCalls = since "Dedupe.WriteAfterAuthoritativeMetadata"
            PersistedWrites = dedupeDocument.Writes - writes
            PersistedBytes = persistedBytes |> Seq.skip bytesIndex |> Seq.sum
            DedupeReads =
                sinceAny [ "Dedupe.Snapshot"
                           "Dedupe.SnapshotState"
                           "Dedupe.TryGetFinalizedScopedContentBlockMetadata" ]
            MetadataReads =
                sinceAny [ "Metadata.Get"
                           "Metadata.Exists"
                           "Metadata.GetEvents"
                           "Metadata.GetRangePresence" ]
            MetadataMerges = since "Metadata.MergePhysicalRanges"
        }

/// Each Finalize writes every merged block's ContentBlockMetadata to DedupeIndex once, from the ContentBlockMetadata
/// grain's own turn, and registers the manifest once (#1175). These tests drive the real UploadSession,
/// ContentBlockMetadata and DedupeIndex grains in process and count what one Finalize asks of DedupeIndex.
[<Parallelizable(ParallelScope.Self)>]
type UploadSessionDedupeWritesActorTests() =

    let repositoryId = Guid.Parse("5d0c7f63-31a4-4c55-9b37-1d4c4bd9a0f1")
    let storagePoolId = StoragePoolId "pool-dedupe-writes"
    let authorizedScope = "/src"
    let failedMetadataWrite = "DedupeIndex metadata write failed"
    let failedRegister = "DedupeIndex register failed"

    /// Event metadata for one request now.
    let metadata correlationId =
        {
            Timestamp = SystemClock.Instance.GetCurrentInstant()
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// A file of `segments`, one content block per segment.
    let fileOf (segments: byte array array) =
        let blocks =
            segments
            |> Array.map (fun bytes ->
                match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = bytes } ] with
                | Ok block -> block
                | Error error -> failwith $"The test content block did not encode: {error}")

        let bytes = Array.concat segments
        let mutable offset = 0L

        let contentBlocks =
            [
                for block in blocks do
                    let size =
                        block.Chunks
                        |> Array.sumBy (fun chunk -> int64 chunk.Length)

                    ContentBlock.Create(block.Address, offset, size)
                    offset <- offset + size
            ]

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                int64 bytes.Length,
                storagePoolId,
                contentBlocks
            )

        {
            SessionId = Guid.NewGuid()
            Blocks = blocks
            Manifest = { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }
            Bytes = bytes
        }

    /// One block's distinct bytes.
    let segment label index = Text.Encoding.UTF8.GetBytes($"{label}: block {index} of a file finalized once")

    /// A file of `blockCount` blocks no other file shares.
    let distinctFile label blockCount = fileOf (Array.init blockCount (segment label))

    let finalizeCommand (file: DedupeWritesFile) =
        UploadSessionCommand.FinalizeManifest
            {
                OperationId = "finalize"
                Manifest = file.Manifest
                BlockPayloads =
                    file.Blocks
                    |> Array.map (fun block -> { Address = block.Address; Payload = block.Payload })
                ClaimedMetadata = Array.empty
            }

    /// Runs one command through the real Handle and returns its decision.
    let handle (actor: IUploadSessionActor) command correlationId =
        task {
            match! actor.Handle command (metadata correlationId) with
            | Ok result -> return result.ReturnValue
            | Error error -> return failwith error.Error
        }

    /// Runs one command through the real Handle and returns the exception it failed with, if any.
    let handleExpectingFailure (actor: IUploadSessionActor) command correlationId =
        task {
            try
                let! result = actor.Handle command (metadata correlationId)

                match result with
                | Ok _ -> return None
                | Error error -> return Some error.Error
            with
            | ex -> return Some ex.Message
        }

    /// Persist the upload events independently of any activation.
    let sessionDocument () =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)),
            (fun () -> List<UploadSessionEvent>())
        )

    /// Register and confirm the supplied blocks, optionally acquiring each hold between intent and confirmation.
    let uploadInto (cluster: DedupeWritesCluster) (file: DedupeWritesFile) stored (uploads: DedupeWritesFile) acquire =
        task {
            let! actor = cluster.ActivateSession file.SessionId stored

            let start =
                UploadSessionCommand.Start
                    {
                        UploadSessionId = file.SessionId
                        OwnerId = Guid.Parse("0c6f3b5e-8e0b-4ad8-9d5e-3a3f0f7b2c11")
                        OrganizationId = Guid.Parse("8a1f7b0c-2d47-4a8e-a7a5-55b7a9e0c6d2")
                        RepositoryId = repositoryId
                        StoragePoolId = storagePoolId
                        AuthorizedScope = authorizedScope
                        FileContentHash = file.Manifest.FileContentHash
                        ExpectedSize = file.Bytes.LongLength
                        ChunkingSuiteId = RabinChunking.SuiteName
                        SamplingPolicySnapshot = "sparse-key-v1"
                        OperationId = "start"
                        LibraryPreparation = None
                    }

            let! _ = handle actor start "start"

            for index in 0 .. uploads.Blocks.Length - 1 do
                let block = uploads.Blocks[index]
                let manifestBlock = uploads.Manifest.Blocks[index]

                let intent =
                    UploadSessionCommand.RegisterBlockUploadIntent
                        {
                            OperationId = $"intent-{index}"
                            ContentBlockAddress = block.Address
                            LogicalOffset = manifestBlock.Offset
                            LogicalLength = manifestBlock.Size
                            ExpectedPayloadLength = block.Payload.LongLength
                        }

                let confirm =
                    UploadSessionCommand.ConfirmBlockUploaded
                        {
                            OperationId = $"confirm-{index}"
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

                let! _ = handle actor intent $"intent-{index}"

                if acquire then
                    let! held =
                        (cluster.MetadataGrain block.Address)
                            .AcquireUploadHold
                            repositoryId
                            file.SessionId
                            (metadata "acquire")

                    Assert.That(Result.isOk held, Is.True)

                let! _ = handle actor confirm $"confirm-{index}"
                ()

            return actor
        }

    /// Existing finalize scenarios upload exactly the manifest's blocks without hold acquisition.
    let upload cluster file = uploadInto cluster file (sessionDocument ()) file false

    /// Counts each block of `file` into one more saved manifest, as post-Save accounting does, so its windows are
    /// active in DedupeIndex.
    let countIntoSavedManifest (cluster: DedupeWritesCluster) (file: DedupeWritesFile) =
        task {
            for block in file.Blocks do
                let! current =
                    (cluster.MetadataGrain block.Address)
                        .Get "saved-read"

                let adjust =
                    {
                        OperationId = $"saved-{file.SessionId:N}-{block.Address}"
                        ExpectedMetadataVersion = current.Value.MetadataVersion
                        StoragePoolId = storagePoolId
                        ContentBlockAddress = block.Address
                        Delta = 1
                    }

                let actorKey = ContentBlockMetadataActorKey.Create storagePoolId block.Address

                let metadataActor = Grace.Actors.Context.orleansClient.GetGrain<IContentBlockMetadataActor>(actorKey)

                match! metadataActor.AdjustActiveManifestCount adjust (metadata "saved") with
                | Ok _ -> ()
                | Error error -> failwith error.Error
        }

    /// Uploads, finalizes and counts into a saved manifest `count` earlier files of four blocks each.
    let finalizeEarlierFiles (cluster: DedupeWritesCluster) count =
        task {
            for index in 1..count do
                let file = distinctFile $"earlier file {index}" 4
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) $"finalize-earlier-{index}"
                do! countIntoSavedManifest cluster file
        }

    /// Each block's current authoritative metadata, read from its ContentBlockMetadata grain.
    let authoritative (cluster: DedupeWritesCluster) (file: DedupeWritesFile) =
        task {
            let output = ResizeArray<ContentBlockMetadata option>()

            for block in file.Blocks do
                let! current =
                    (cluster.MetadataGrain block.Address)
                        .Get "authoritative-read"

                output.Add current

            return output.ToArray()
        }

    /// What a manifest download's scoped lookup returns for each block of `file`.
    let lookups (cluster: DedupeWritesCluster) (file: DedupeWritesFile) =
        task {
            let output = ResizeArray<ContentBlockMetadata option>()

            for block in file.Blocks do
                let! found =
                    cluster.Dedupe.TryGetFinalizedScopedContentBlockMetadata(
                        storagePoolId,
                        repositoryId,
                        authorizedScope,
                        file.Manifest.ManifestAddress,
                        block.Address,
                        "lookup"
                    )

                output.Add found

            return output.ToArray()
        }

    /// The metadata DedupeIndex keeps for each block of `file`.
    let indexedMetadata (state: DedupeIndex.DedupeIndexState) (file: DedupeWritesFile) =
        file.Blocks
        |> Array.map (fun block ->
            state.MetadataRecords
            |> Array.tryFind (fun metadata ->
                metadata.StoragePoolId = storagePoolId
                && metadata.ContentBlockAddress = block.Address))

    /// A DedupeIndex state written so that two states holding the same records compare equal, whatever their order.
    let canonical (state: DedupeIndex.DedupeIndexState) =
        let sorted (items: 'T array) =
            items
            |> Array.map (fun item -> JsonSerializer.Serialize(item, Constants.JsonSerializerOptions))
            |> Array.sort

        sorted state.Records, sorted state.FinalizedManifests, sorted state.MetadataRecords

    /// A and X were confirmed, but only A completed. Lose the client after the first authoritative merge fails.
    /// Rebuild the grains from storage at each boundary and recover using only the session's own records.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CompletionRecoversAfterRestartWithoutClientReplay(loseMergeReply: bool) =
        let cluster = DedupeWritesCluster(storagePoolId)
        let stored = sessionDocument ()
        let bytes = segment "included" 0
        let file = fileOf [| bytes |]
        let uploads = fileOf [| bytes; segment "excluded" 1 |]
        let a = file.Blocks[0].Address
        let x = uploads.Blocks[1].Address
        let included = cluster.BlockDocument a
        let excluded = cluster.BlockDocument x
        let owner = repositoryId, file.SessionId
        let mergeId = $"finalize:repository:{repositoryId:N}:upload-session:{file.SessionId:N}:content-block-metadata:{a}"

        /// Interrupt only the expected merge. A premature release must reach storage and fail the hold assertion.
        let interruptMerge message (pending: List<ContentBlockMetadataEvent>) =
            match pending[pending.Count - 1].Event with
            | ContentBlockMetadataEventType.PhysicalRangesMerged (id, _) when id = mergeId -> raise (InvalidOperationException message)
            | _ -> ()

        /// Read the committed events, never the activation's working copy.
        let events (doc: StoredGrainDocument<List<ContentBlockMetadataEvent>>) =
            ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> doc.Document.Value)

        /// Inspect both protection and retirement after a failed or completed turn.
        let block doc =
            events doc
            |> Seq.fold (fun dto e -> ContentBlockMetadataDto.UpdateDto e dto) ContentBlockMetadataDto.Empty

        /// No request body, finalize operation ID, manifest or original activation is handed to recovery.
        let restart () =
            cluster.RestartBlocks()
            cluster.ActivateSession file.SessionId stored

        /// Invoke the internal operation directly without introducing a production cleanup entry point.
        let recover (actor: IUploadSessionActor) =
            (actor :?> Grace.Actors.UploadSession.UploadSessionActor)
                .RecoverFinalizedUploadHolds(metadata "restart")

        cluster.Run (fun () ->
            task {
                let! first = uploadInto cluster file stored uploads true
                Assert.That((block included).UploadHolds.Contains owner, Is.True)
                Assert.That((block excluded).UploadHolds.Contains owner, Is.True)
                included.BeforeCommit <- interruptMerge "merge rejected"
                let! failure = handleExpectingFailure first (finalizeCommand file) "first-finalize"
                Assert.That(failure, Is.EqualTo(Some "merge rejected"))
                let saved = stored.Document.Value
                let sessionWrites = stored.Writes
                let! second = restart ()
                let! pending = second.Get "pending"
                Assert.That(pending.FinalizedManifestAddress, Is.EqualTo(Some file.Manifest.ManifestAddress))
                Assert.That(pending.ConfirmedBlockUploads, Has.Length.EqualTo(2))
                Assert.That(pending.BlockUploadIntents, Has.Length.EqualTo(2))
                Assert.That(pending.LastOperationId, Is.Not.EqualTo(Some "finalize"))

                if loseMergeReply then
                    included.BeforeCommit <- ignore
                    included.AfterCommit <- interruptMerge "merge reply lost"

                let! interruption =
                    task {
                        try
                            let! answer = recover second

                            return
                                match answer with
                                | Ok () -> None
                                | Error error -> Some error.Error
                        with
                        | ex -> return Some ex.Message
                    }

                Assert.That(stored.Document.Value, Is.EqualTo(saved))
                Assert.That((block included).UploadHolds.Contains owner, Is.True, "A must remain held across the interrupted merge")
                Assert.That((block included).Metadata.IsSome, Is.EqualTo(loseMergeReply))
                Assert.That((block excluded).RetiredUploadHolds.Contains owner, Is.True, "X can retire while A is pending")
                Assert.That((block excluded).UploadHolds, Is.Empty)
                Assert.That((block excluded).Metadata.IsNone, Is.True)
                Assert.That(excluded.Writes, Is.EqualTo(2))
                Assert.That(interruption, Is.EqualTo(Some(if loseMergeReply then "merge reply lost" else "merge rejected")))

                included.BeforeCommit <- ignore
                included.AfterCommit <- ignore
                let mark = cluster.Mark()

                for _ in 1..2 do
                    let! restored = restart ()
                    let! result = recover restored
                    Assert.That(Result.isOk result, Is.True)
                    let durable = block included
                    Assert.That(durable.Metadata.IsSome, Is.True, "A must have durable metadata before retirement")
                    Assert.That(durable.Metadata.Value.StoragePlacement.ETag, Is.EqualTo(Some "etag-confirmed"))
                    Assert.That(durable.UploadHolds, Is.Empty)
                    Assert.That(durable.RetiredUploadHolds.Contains owner, Is.True)

                    let merges =
                        events included
                        |> Seq.choose (fun e ->
                            match e.Event with
                            | ContentBlockMetadataEventType.PhysicalRangesMerged (id, _) -> Some id
                            | _ -> None)
                        |> Seq.toList

                    Assert.That(merges, Is.EqualTo([ mergeId ]))
                    Assert.That(included.Writes, Is.EqualTo(3), "Acquire, merge and release once each")
                    Assert.That(excluded.Writes, Is.EqualTo(2))
                    Assert.That(stored.Writes, Is.EqualTo(sessionWrites))
                    Assert.That(stored.Document.Value, Is.EqualTo(saved))

                let tally = cluster.Tally mark
                Assert.That(tally.MetadataMerges, Is.EqualTo(if loseMergeReply then 0 else 1))
                Assert.That(tally.MetadataWriteCalls, Is.EqualTo(if loseMergeReply then 0 else 1))
                Assert.That(tally.RegisterCalls, Is.Zero)
            })

    /// A Finalize of N blocks writes DedupeIndex N+1 times: one metadata write per merged block, from the
    /// ContentBlockMetadata grain's turn, and one registration. It reads DedupeIndex not at all and each block's
    /// ContentBlockMetadata twice, before merging it once.
    [<TestCase(4)>]
    [<TestCase(100)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFinalizeWritesEachMergedBlockToDedupeIndexOnce(blockCount: int) =
        let cluster = DedupeWritesCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile $"measured file of {blockCount}" blockCount
                let! actor = upload cluster file
                let mark = cluster.Mark()
                let! _ = handle actor (finalizeCommand file) "finalize"
                let tally = cluster.Tally mark

                TestContext.Out.WriteLine(
                    $"N={blockCount}: DedupeIndex writes {tally.DedupeWriteCalls} (register {tally.RegisterCalls}, metadata {tally.MetadataWriteCalls}); "
                    + $"item writes {tally.PersistedWrites}, {tally.PersistedBytes} bytes; DedupeIndex reads {tally.DedupeReads}; "
                    + $"ContentBlockMetadata reads {tally.MetadataReads}, merges {tally.MetadataMerges}"
                )

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(tally.RegisterCalls, Is.EqualTo 1, "One registration")
                        Assert.That(tally.MetadataWriteCalls, Is.EqualTo blockCount, "One metadata write per merged block")
                        Assert.That(tally.DedupeWriteCalls, Is.EqualTo(blockCount + 1), "DedupeIndex writes per Finalize")
                        Assert.That(tally.PersistedWrites, Is.EqualTo(blockCount + 1), "DedupeIndex item writes per Finalize")
                        Assert.That(tally.DedupeReads, Is.Zero, "DedupeIndex reads per Finalize")
                        Assert.That(tally.MetadataReads, Is.EqualTo(2 * blockCount), "ContentBlockMetadata reads per Finalize")
                        Assert.That(tally.MetadataMerges, Is.EqualTo blockCount, "ContentBlockMetadata merges per Finalize"))
                )
            })

    /// After a Finalize whose file shares a block with an earlier saved file, DedupeIndex holds what writing each merged
    /// block, registering, then writing each merged block again left before, and the scoped lookup returns each
    /// block's final metadata as soon as the registration completes.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFinalizeLeavesDedupeIndexAsWritingEachBlockTwiceDid() =
        let cluster = DedupeWritesCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                do! finalizeEarlierFiles cluster 2

                let shared = segment "earlier file 1" 2

                let file =
                    fileOf [| segment "equivalence" 0
                              shared
                              segment "equivalence" 2
                              segment "equivalence" 3 |]

                let! actor = upload cluster file
                let! before = cluster.Dedupe.SnapshotState "before"

                let firstWrites = ResizeArray<ContentBlockMetadata>()
                let mutable registration = None
                let mutable lookupsAtRegister = Array.empty

                cluster.BeforeDedupeCall <-
                    fun name arguments ->
                        match name with
                        | "WriteAfterAuthoritativeMetadata" when registration.IsNone -> firstWrites.Add(unbox<ContentBlockMetadata> arguments[0])
                        | "RegisterFinalizedManifest" -> registration <- Some(unbox<DedupeIndex.FinalizedManifestRegistration> arguments[0])
                        | _ -> ()

                cluster.AfterDedupeCall <-
                    fun name _ ->
                        if name = "RegisterFinalizedManifest" then
                            lookupsAtRegister <- (lookups cluster file).GetAwaiter().GetResult()

                let! _ = handle actor (finalizeCommand file) "finalize"
                let! after = cluster.Dedupe.SnapshotState "after"
                let! current = authoritative cluster file

                let writeEach state =
                    firstWrites
                    |> Seq.fold (fun state metadata -> fst (DedupeIndex.writeAfterAuthoritativeMetadataInState state metadata)) state

                let writtenTwice =
                    let registered, _ = DedupeIndex.registerFinalizedManifestInState (writeEach before) registration.Value
                    writeEach registered

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(firstWrites.Count, Is.EqualTo file.Blocks.Length, "One metadata write per merged block before registration")
                        Assert.That(after.Records, Is.Not.Empty, "The earlier saved files left active windows")
                        Assert.That(canonical after, Is.EqualTo(canonical writtenTwice), "DedupeIndex state")
                        Assert.That(indexedMetadata after file, Is.EqualTo current, "DedupeIndex metadata is each block's authoritative metadata")
                        Assert.That(lookupsAtRegister, Is.EqualTo current, "Scoped lookups as the registration completes"))
                )
            })

    /// A manifest count change that commits on a block between Finalize's merge and its registration, as post-Save
    /// accounting for another file can, stays in DedupeIndex: Finalize writes no older metadata after it.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ACountChangeBetweenMergeAndRegistrationStaysInDedupeIndex() =
        let cluster = DedupeWritesCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "interleaved" 4
                let! actor = upload cluster file
                let changed = file.Blocks[0].Address
                let mutable mergedVersion = None

                cluster.BeforeDedupeCall <-
                    fun name _ ->
                        if name = "RegisterFinalizedManifest"
                           && mergedVersion.IsNone then
                            let merged =
                                (cluster.MetadataGrain changed).Get(
                                    "interleaved-read"
                                )
                                    .GetAwaiter()
                                    .GetResult()
                                    .Value

                            mergedVersion <- Some merged.MetadataVersion

                            let adjust =
                                {
                                    OperationId = "another-save"
                                    ExpectedMetadataVersion = merged.MetadataVersion
                                    StoragePoolId = storagePoolId
                                    ContentBlockAddress = changed
                                    Delta = 1
                                }

                            let metadataActor =
                                Grace.Actors.Context.orleansClient.GetGrain<IContentBlockMetadataActor>(
                                    ContentBlockMetadataActorKey.Create storagePoolId changed
                                )

                            match (metadataActor.AdjustActiveManifestCount adjust (metadata "another-save"))
                                .GetAwaiter()
                                .GetResult()
                                with
                            | Ok _ -> ()
                            | Error error -> failwith error.Error

                let! _ = handle actor (finalizeCommand file) "finalize"
                let! after = cluster.Dedupe.SnapshotState "after"
                let! current = authoritative cluster file
                let! found = lookups cluster file

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(current[0].Value.MetadataVersion, Is.EqualTo(mergedVersion.Value + 1L), "The count change committed")
                        Assert.That((indexedMetadata after file)[0], Is.EqualTo current[0], "DedupeIndex metadata for the changed block")
                        Assert.That(indexedMetadata after file, Is.EqualTo current, "DedupeIndex metadata for every block")
                        Assert.That(found, Is.EqualTo current, "Scoped lookups"))
                )
            })

    /// A Finalize whose last block's DedupeIndex write failed, retried after cleanup deleted the session's upload
    /// state, repairs that block's DedupeIndex metadata from its authoritative record without merging again.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReplayAfterCleanupRepairsAFailedMetadataWrite() =
        let cluster = DedupeWritesCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "cleanup replay" 4
                let last = file.Blocks[file.Blocks.Length - 1].Address
                let! actor = upload cluster file
                let mutable failed = false

                cluster.BeforeDedupeCall <-
                    fun name arguments ->
                        if name = "WriteAfterAuthoritativeMetadata"
                           && not failed
                           && (unbox<ContentBlockMetadata> arguments[0])
                               .ContentBlockAddress = last then
                            failed <- true
                            raise (InvalidOperationException failedMetadataWrite)

                let! failure = handleExpectingFailure actor (finalizeCommand file) "finalize"
                let! afterFailure = cluster.Dedupe.SnapshotState "after-failure"
                let! _ = handle actor (UploadSessionCommand.DeletePhysicalState "cleanup") "cleanup"
                let! deleted = actor.Get "deleted"
                let mark = cluster.Mark()
                let! replay = handle actor (finalizeCommand file) "retry"
                let tally = cluster.Tally mark
                let! after = cluster.Dedupe.SnapshotState "after"
                let! current = authoritative cluster file
                let! found = lookups cluster file

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(failure, Is.EqualTo(Some failedMetadataWrite), "The first Finalize failed on the last block's write")
                        Assert.That((indexedMetadata afterFailure file)[file.Blocks.Length - 1], Is.EqualTo None, "The failed write left no metadata")
                        Assert.That(deleted.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted, "Cleanup deleted the upload state")
                        Assert.That(replay.WasIdempotentReplay, Is.True, "The retry is a replay")
                        Assert.That(tally.MetadataMerges, Is.Zero, "The replay merges nothing")
                        Assert.That(current |> Array.forall Option.isSome, Is.True, "Every block has authoritative metadata")
                        Assert.That(indexedMetadata after file, Is.EqualTo current, "DedupeIndex metadata after the replay")
                        Assert.That(found, Is.EqualTo current, "Scoped lookups after the replay"))
                )
            })

    /// A Finalize that failed on its second block's DedupeIndex write, retried while the session's upload state is
    /// live, merges the remaining blocks and completes.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ALiveReplayAfterAFailedMetadataWriteMergesAgainAndCompletes() =
        let cluster = DedupeWritesCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "live replay" 4
                let second = file.Blocks[1].Address
                let! actor = upload cluster file
                let mutable failed = false

                cluster.BeforeDedupeCall <-
                    fun name arguments ->
                        if name = "WriteAfterAuthoritativeMetadata"
                           && not failed
                           && (unbox<ContentBlockMetadata> arguments[0])
                               .ContentBlockAddress = second then
                            failed <- true
                            raise (InvalidOperationException failedMetadataWrite)

                let! failure = handleExpectingFailure actor (finalizeCommand file) "finalize"
                let! afterFailure = authoritative cluster file
                let! replay = handle actor (finalizeCommand file) "retry"
                let! after = cluster.Dedupe.SnapshotState "after"
                let! current = authoritative cluster file
                let! found = lookups cluster file

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(failure, Is.EqualTo(Some failedMetadataWrite), "The first Finalize failed on the second block's write")
                        Assert.That(afterFailure[2..] |> Array.forall Option.isNone, Is.True, "The later blocks were not merged")
                        Assert.That(replay.WasIdempotentReplay, Is.True, "The retry is a replay")
                        Assert.That(current |> Array.forall Option.isSome, Is.True, "Every block was merged")
                        Assert.That(indexedMetadata after file, Is.EqualTo current, "DedupeIndex metadata after the replay")
                        Assert.That(found, Is.EqualTo current, "Scoped lookups after the replay"))
                )
            })

    /// A Finalize whose DedupeIndex registration failed is retried: the retry registers the manifest once, and every
    /// block's DedupeIndex metadata and scoped lookup is its authoritative metadata.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFinalizeWhoseRegistrationFailedIsRetriedSafely() =
        let cluster = DedupeWritesCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "failed registration" 4
                let! actor = upload cluster file
                let mutable failed = false

                cluster.BeforeDedupeCall <-
                    fun name _ ->
                        if name = "RegisterFinalizedManifest" && not failed then
                            failed <- true
                            raise (InvalidOperationException failedRegister)

                let! failure = handleExpectingFailure actor (finalizeCommand file) "finalize"
                let! foundAfterFailure = lookups cluster file
                let! replay = handle actor (finalizeCommand file) "retry"
                let! after = cluster.Dedupe.SnapshotState "after"
                let! current = authoritative cluster file
                let! found = lookups cluster file

                let registrations =
                    after.FinalizedManifests
                    |> Array.filter (fun registration -> registration.ManifestAddress = file.Manifest.ManifestAddress)

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(failure, Is.EqualTo(Some failedRegister), "The first Finalize failed on registration")
                        Assert.That(foundAfterFailure |> Array.forall Option.isNone, Is.True, "No lookup succeeds before registration")
                        Assert.That(replay.WasIdempotentReplay, Is.True, "The retry is a replay")
                        Assert.That(registrations.Length, Is.EqualTo 1, "The manifest is registered once")
                        Assert.That(indexedMetadata after file, Is.EqualTo current, "DedupeIndex metadata after the replay")
                        Assert.That(found, Is.EqualTo current, "Scoped lookups after the replay"))
                )
            })

    /// Measures one Finalize's DedupeIndex writes and the bytes of the item they write, after `earlierFiles` finalized
    /// and saved files of four blocks each. Run by hand with the in-process grain environment set; see #1175.
    [<TestCase(4, 0)>]
    [<TestCase(4, 20)>]
    [<TestCase(4, 100)>]
    [<TestCase(100, 0)>]
    [<Category("DedupeIndexWriteMeasurement"); Explicit("A measurement for #1175, run by hand.")>]
    member _.MeasureDedupeIndexWritesPerFinalize(blockCount: int, earlierFiles: int) =
        let cluster = DedupeWritesCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                do! finalizeEarlierFiles cluster earlierFiles
                let file = distinctFile $"measured file of {blockCount}" blockCount
                let! actor = upload cluster file

                let itemBefore =
                    cluster.DedupeDocument.Document
                    |> Option.map (fun document -> (unbox<string> document).Length)

                let mark = cluster.Mark()
                let! _ = handle actor (finalizeCommand file) "finalize"
                let tally = cluster.Tally mark

                let itemAfter =
                    cluster.DedupeDocument.Document
                    |> Option.map (fun document -> (unbox<string> document).Length)

                TestContext.Out.WriteLine(
                    $"MEASURE N={blockCount} K={earlierFiles}: DedupeIndex writes {tally.DedupeWriteCalls} "
                    + $"(register {tally.RegisterCalls}, metadata {tally.MetadataWriteCalls}); item writes {tally.PersistedWrites}; "
                    + $"bytes written {tally.PersistedBytes}; item chars before {itemBefore}, after {itemAfter}; "
                    + $"DedupeIndex reads {tally.DedupeReads}; ContentBlockMetadata reads {tally.MetadataReads}, merges {tally.MetadataMerges}"
                )

                Assert.That(tally.PersistedWrites, Is.EqualTo(blockCount + 1), "DedupeIndex item writes per Finalize")
            })
