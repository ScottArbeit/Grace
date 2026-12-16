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
open System.Threading
open System.Threading.Tasks

/// One file to upload and finalize: its blocks, its manifest, and the upload session that carries it.
type DedupeIndexFile = { SessionId: Guid; Blocks: ContentBlockFormat.EncodedContentBlock array; Manifest: FileManifest; Bytes: byte array }

/// A monotonic clock a test moves by hand, with timers the test controls, so no case depends on wall time. A 250 ms
/// timer is a poll's delay between checks: the clock moves past it, plus `PauseDuringDelay`, and it fires at once. Any
/// other timer, such as a poll's deadline, never fires, which models a deadline timer that runs late.
type ManualTimestampClock() =
    inherit TimeProvider()

    /// How much further the clock moves during each poll delay, beyond the delay itself, as a pause under load would.
    member val PauseDuringDelay = TimeSpan.Zero with get, set

    /// The current timestamp, in `Stopwatch` ticks.
    member val Ticks = 0L with get, set

    /// Moves the clock forward by `elapsed`.
    member this.Advance(elapsed: TimeSpan) =
        this.Ticks <-
            this.Ticks
            + int64 (
                elapsed.TotalSeconds
                * float Diagnostics.Stopwatch.Frequency
            )

    override this.GetTimestamp() = this.Ticks

    override this.CreateTimer(callback, state, dueTime, _period) =
        if dueTime = TimeSpan.FromMilliseconds(250.0) then
            this.Advance(dueTime + this.PauseDuringDelay)

            ThreadPool.QueueUserWorkItem(fun _ -> callback.Invoke state)
            |> ignore

        { new ITimer with
            member _.Change(_, _) = true
            member _.Dispose() = ()
            member _.DisposeAsync() = ValueTask.CompletedTask
        }

/// The kinds of keyed record behind the dedupe index.
type DedupeRecordKind =
    | Manifest
    | BlockWindows
    | Posting

/// An in-process cluster for Finalize and discovery: real UploadSession, ContentBlockMetadata, and dedupe index grains, a
/// reminder double, a count of every dedupe index call, and every dedupe record's stored Cosmos grain document. A call to
/// a method marked `[<OneWay>]` waits in a queue until the test drains it, drops it, or holds it back, so a test sees
/// exactly what a caller waited for and can lose or delay what it did not, as a stopping silo would.
type DedupeIndexCluster(storagePoolId: StoragePoolId) =
    let counts = Dictionary<string, int>()
    let hints = Queue<unit -> Task>()
    let documents = Dictionary<DedupeRecordKind * string, obj>()
    let documentBytes = Dictionary<DedupeRecordKind * string, int64>()
    let writes = Dictionary<DedupeRecordKind, int>()
    let reads = Dictionary<DedupeRecordKind, int>()
    let unreadActivations = HashSet<DedupeRecordKind * string>()
    let metadataGrains = Dictionary<string, IContentBlockMetadataActor>()
    let metadataDocuments = Dictionary<string, StoredGrainDocument<List<ContentBlockMetadataEvent>>>()
    let manifestGrains = Dictionary<string, IDedupeManifestActor>()
    let blockGrains = Dictionary<string, DedupeIndexActor.DedupeBlockWindowsActor>()
    let postingGrains = Dictionary<string, IDedupeTokenPostingActor>()
    let proxies = Dictionary<Type * string, obj>()
    let retries = ResizeArray<string>()
    let deactivations = ResizeArray<string>()
    let mutable factory = Unchecked.defaultof<IGrainFactory>

    let count name =
        counts[name] <- match counts.TryGetValue name with
                        | true, current -> current + 1
                        | false, _ -> 1

    /// Calls `target` the way a grain reference would, surfacing the grain's own exception.
    let invoke (methodInfo: MethodInfo) (target: obj) (arguments: obj array) =
        try
            methodInfo.Invoke(target, arguments)
        with
        | :? TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException

    let reminders = Dictionary<string, Grace.Types.Reminder.ReminderDto>()

    let reminder key =
        ActorTestHarness.dispatchProxy<IGatedReminderActor> (fun methodInfo arguments ->
            match methodInfo.Name with
            | "get_GrainContext" ->
                ActorTestHarness.dispatchProxy<IGrainContext> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "get_GrainId" -> box (GrainId.Create("reminder", key))
                    | name -> failwith $"Unexpected reminder context call {name}.")
                |> box
            | "Get" -> box (Task.FromResult(reminders.GetValueOrDefault(key, Grace.Types.Reminder.ReminderDto.Default)))
            | "Create" ->
                count "Reminder.Create"
                reminders[key] <- unbox arguments[0]
                box Task.CompletedTask
            | name -> failwith $"Unexpected reminder call {name}.")

    /// Counts one storage point read of a record of `kind`: an activation's read, or a `ReadStateAsync` reload.
    let countRead (kind: DedupeRecordKind) =
        reads[kind] <- match reads.TryGetValue kind with
                       | true, current -> current + 1
                       | false, _ -> 1

    /// A stored grain document for one record, kept as the Cosmos grain document JSON grain storage writes. A record that
    /// already has a document keeps it, so a fresh activation reads what the last one wrote.
    let storedDocument (kind: DedupeRecordKind) (key: string) (createEmpty: unit -> 'T) : StoredGrainDocument<'T> =
        match documents.TryGetValue((kind, key)) with
        | true, existing -> unbox<StoredGrainDocument<'T>> existing
        | false, _ ->
            let document =
                StoredGrainDocument<'T>(
                    (fun state ->
                        let json = ActorTestHarness.toCosmosGrainDocument state
                        documentBytes[(kind, key)] <- int64 (Text.Encoding.UTF8.GetByteCount json)

                        writes[kind] <- match writes.TryGetValue kind with
                                        | true, current -> current + 1
                                        | false, _ -> 1

                        box json),
                    (fun json -> ActorTestHarness.fromCosmosGrainDocument<'T> (unbox<string> json)),
                    createEmpty
                )

            document.BeforeRead <- fun () -> countRead kind
            documents[(kind, key)] <- box document
            document

    /// Starts one activation's view of the record of `kind` at `key`. Grain storage reads the record when the first
    /// message reaches a new activation, so that call counts the point read, not this one: here a grain is built when its
    /// reference is first taken, which for a one-way hint is before delivery.
    let activateDocument (kind: DedupeRecordKind) (key: string) (document: StoredGrainDocument<'T>) =
        unreadActivations.Add((kind, key)) |> ignore
        document.Activate()

    /// Activates a grain constructed in the test.
    let activate (grain: Grain) (grainType: string) (key: string) =
        ActorTestHarness.attachGrain grain (GrainId.Create(grainType, key)) factory ignore

        (grain.OnActivateAsync CancellationToken.None)
            .GetAwaiter()
            .GetResult()

    /// Runs before each dedupe index call reaches its grain, with `Interface.Method` and the arguments; throwing fails it.
    member val BeforeCall: string -> obj array -> unit = (fun _ _ -> ()) with get, set

    /// The block-window keys whose grain asked for a retry.
    member _.Retries = retries

    /// The manifest record keys whose grain deactivated itself.
    member _.ManifestDeactivations = deactivations

    /// A manifest record's stored document.
    member this.ManifestDocument(key: string) : StoredGrainDocument<DedupeIndex.DedupeManifestRecord> =
        this.Resolve typeof<IDedupeManifestActor> key
        |> ignore

        unbox<StoredGrainDocument<DedupeIndex.DedupeManifestRecord>> documents[(Manifest, key)]

    /// The manifest record grain activation that the next call reaches.
    member this.ManifestGrain(key: string) : IDedupeManifestActor =
        this.Resolve typeof<IDedupeManifestActor> key
        |> ignore

        manifestGrains[key]

    /// How many one-way calls are waiting.
    member _.PendingHints = hints.Count

    /// Loses every one-way call still waiting, as a silo that stops before delivering them would.
    member _.DropHints() = hints.Clear()

    /// Takes every one-way call still waiting, to deliver later with `RunHints`.
    member _.TakeHints() =
        let taken = hints.ToArray()
        hints.Clear()
        taken

    /// Delivers one-way calls taken earlier, in the order they were sent.
    member _.RunHints(taken: (unit -> Task) array) =
        task {
            for hint in taken do
                do! hint ()
        }

    /// A block's stored block-window record document.
    member this.BlockWindowsDocument(contentBlockAddress: ContentBlockAddress) : StoredGrainDocument<DedupeIndex.DedupeBlockWindowsState> =
        let key = DedupeIndex.blockWindowsKey storagePoolId contentBlockAddress

        this.Resolve typeof<IDedupeBlockWindowsActor> key
        |> ignore

        unbox<StoredGrainDocument<DedupeIndex.DedupeBlockWindowsState>> documents[(BlockWindows, key)]

    /// A protected token's stored posting document.
    member this.PostingDocument(protectedToken: string) : StoredGrainDocument<DedupeIndex.DedupeTokenPostingState> =
        let key = DedupeIndex.tokenPostingKey storagePoolId protectedToken

        this.Resolve typeof<IDedupeTokenPostingActor> key
        |> ignore

        unbox<StoredGrainDocument<DedupeIndex.DedupeTokenPostingState>> documents[(Posting, key)]

    /// Replaces a block's block-window grain with a fresh activation over its stored record, as a silo restart would.
    member this.RestartBlockWindows(contentBlockAddress: ContentBlockAddress) =
        let key = DedupeIndex.blockWindowsKey storagePoolId contentBlockAddress
        let document = this.BlockWindowsDocument contentBlockAddress
        let grain = DedupeIndexActor.DedupeBlockWindowsActor(activateDocument BlockWindows key document)
        grain.ScheduleRetry <- Some(fun _ -> retries.Add key)
        activate grain "dedupeblockwindows" key
        blockGrains[key] <- grain

    /// How many times `name`, as `Interface.Method`, was called.
    member _.Calls(name: string) =
        match counts.TryGetValue name with
        | true, value -> value
        | false, _ -> 0

    /// How many writes records of `kind` committed.
    member _.Writes(kind: DedupeRecordKind) =
        match writes.TryGetValue kind with
        | true, value -> value
        | false, _ -> 0

    /// How many storage point reads records of `kind` made: one per grain activation, plus one per reload.
    member _.Reads(kind: DedupeRecordKind) =
        match reads.TryGetValue kind with
        | true, value -> value
        | false, _ -> 0

    /// Deactivates every manifest, block-window, and posting grain, as an idle silo collects them. The next call to each
    /// activates it over its stored record, so it pays that record's point read again.
    member _.DeactivateIndexGrains() =
        for key in
            proxies.Keys
            |> Seq.filter (fun (grainInterface, _) ->
                grainInterface = typeof<IDedupeManifestActor>
                || grainInterface = typeof<IDedupeBlockWindowsActor>
                || grainInterface = typeof<IDedupeTokenPostingActor>)
            |> Seq.toArray do
            proxies.Remove key |> ignore

    /// The stored size of every record of `kind` that has been written, by key.
    member _.StoredBytes(kind: DedupeRecordKind) : Map<string, int64> =
        documentBytes
        |> Seq.filter (fun pair -> fst pair.Key = kind)
        |> Seq.map (fun pair -> snd pair.Key, pair.Value)
        |> Map.ofSeq

    /// How many records of `kind` are stored.
    member this.StoredCount(kind: DedupeRecordKind) : int = (this.StoredBytes kind).Count

    /// The block-window grain for a block, activating it on first use.
    member this.BlockWindowsGrain(contentBlockAddress: ContentBlockAddress) : DedupeIndexActor.DedupeBlockWindowsActor =
        let key = DedupeIndex.blockWindowsKey storagePoolId contentBlockAddress

        this.Resolve typeof<IDedupeBlockWindowsActor> key
        |> ignore

        blockGrains[key]

    /// The posting grain's references for a protected token.
    member this.PostingReferences(protectedToken: string) : DedupeIndex.DedupePostingReference array =
        let key = DedupeIndex.tokenPostingKey storagePoolId protectedToken

        if documentBytes.ContainsKey((Posting, key)) then
            (postingGrains[ key ].Get "test-read")
                .GetAwaiter()
                .GetResult()
        else
            Array.empty

    /// Keep committed JSON documents across activations, including when a merge fails before or after commit.
    member private _.Document(key) =
        match metadataDocuments.TryGetValue key with
        | true, document -> document
        | _ ->
            let document =
                StoredGrainDocument<List<ContentBlockMetadataEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> stored)),
                    (fun () -> List<ContentBlockMetadataEvent>())
                )

            metadataDocuments.Add(key, document)
            document

    /// The stored block document, independent of the current grain's event list.
    member this.BlockDocument address = this.Document(ContentBlockMetadataActorKey.Create storagePoolId address)

    /// Discard both the grain instances and the proxies that routed calls to them.
    member _.RestartBlocks() =
        for key in metadataGrains.Keys do
            proxies.Remove((typeof<IContentBlockMetadataActor>, key))
            |> ignore

        metadataGrains.Clear()

    /// The real ContentBlockMetadata grain for a block.
    member this.MetadataGrain(contentBlockAddress: ContentBlockAddress) : IContentBlockMetadataActor =
        this.Resolve typeof<IContentBlockMetadataActor> (ContentBlockMetadataActorKey.Create storagePoolId contentBlockAddress)
        |> ignore

        metadataGrains[ContentBlockMetadataActorKey.Create storagePoolId contentBlockAddress]

    /// Runs the one-way hints sent so far, and any they send, in the order they were sent. Returns how many ran.
    member _.DrainHints() =
        task {
            let mutable ran = 0

            while hints.Count > 0 do
                let hint = hints.Dequeue()
                do! hint ()
                ran <- ran + 1

            return ran
        }

    /// Wraps a real grain in a counted reference. A method marked `[<OneWay>]` queues and returns at once.
    member private this.CountedProxy<'T> (interfaceName: string) (record: (DedupeRecordKind * string) option) (target: unit -> obj) =
        ActorTestHarness.dispatchProxy<'T> (fun methodInfo arguments ->
            let name = $"{interfaceName}.{methodInfo.Name}"
            count name

            let call () =
                match record with
                | Some activation when unreadActivations.Remove activation -> countRead (fst activation)
                | _ -> ()

                try
                    this.BeforeCall name arguments
                    invoke methodInfo (target ()) arguments
                with
                | ex when methodInfo.ReturnType = typeof<Task> -> box (Task.FromException ex)

            if methodInfo.IsDefined(typeof<Orleans.Concurrency.OneWayAttribute>, true) then
                hints.Enqueue(fun () -> call () :?> Task)
                box Task.CompletedTask
            else
                call ())

    /// Returns the counted reference for a grain interface and key, activating the grain on first use.
    member private this.Resolve (grainInterface: Type) (key: string) : obj =
        match proxies.TryGetValue((grainInterface, key)) with
        | true, proxy -> proxy
        | false, _ ->
            let proxy =
                if grainInterface = typeof<IContentBlockMetadataActor> then
                    let events = this.Document key

                    let grain = Grace.Actors.ContentBlockMetadata.ContentBlockMetadataActor(events.Activate())
                    activate grain "contentblockmetadata" key
                    metadataGrains[key] <- grain :> IContentBlockMetadataActor
                    box (this.CountedProxy<IContentBlockMetadataActor> "Metadata" None (fun () -> box metadataGrains[key]))
                elif grainInterface = typeof<IDedupeManifestActor> then
                    let document = storedDocument Manifest key (fun () -> Unchecked.defaultof<DedupeIndex.DedupeManifestRecord>)

                    // A deactivated manifest grain is replaced by a fresh activation over its stored record, which is
                    // what the next call reaches, as Orleans does after `DeactivateOnIdle`.
                    let rec start () =
                        let grain = DedupeIndexActor.DedupeManifestActor(activateDocument Manifest key document)

                        ActorTestHarness.attachGrain grain (GrainId.Create("dedupemanifest", key)) factory (fun () ->
                            deactivations.Add key
                            start ())

                        (grain.OnActivateAsync CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()

                        manifestGrains[key] <- grain :> IDedupeManifestActor

                    start ()
                    box (this.CountedProxy<IDedupeManifestActor> "Manifest" (Some(Manifest, key)) (fun () -> box manifestGrains[key]))
                elif grainInterface = typeof<IDedupeBlockWindowsActor> then
                    let document = storedDocument BlockWindows key (fun () -> DedupeIndex.DedupeBlockWindowsState.Empty)
                    let grain = DedupeIndexActor.DedupeBlockWindowsActor(activateDocument BlockWindows key document)
                    grain.ScheduleRetry <- Some(fun _ -> retries.Add key)
                    activate grain "dedupeblockwindows" key
                    blockGrains[key] <- grain

                    box (this.CountedProxy<IDedupeBlockWindowsActor> "BlockWindows" (Some(BlockWindows, key)) (fun () -> box blockGrains[key]))
                elif grainInterface = typeof<IDedupeTokenPostingActor> then
                    let document = storedDocument Posting key (fun () -> DedupeIndex.DedupeTokenPostingState.Empty)
                    let grain = DedupeIndexActor.DedupeTokenPostingActor(activateDocument Posting key document)
                    activate grain "dedupetokenposting" key
                    postingGrains[key] <- grain :> IDedupeTokenPostingActor
                    box (this.CountedProxy<IDedupeTokenPostingActor> "Posting" (Some(Posting, key)) (fun () -> box postingGrains[key]))
                elif grainInterface = typeof<IReminderActor> then
                    box (reminder key)
                else
                    failwith $"Unexpected grain {grainInterface.Name}."

            proxies[(grainInterface, key)] <- proxy
            proxy

    /// Expiry tests expect one stored Reminder throughout the session.
    member _.PendingReminder = Seq.exactlyOne reminders.Values

    /// Runs `body` with this cluster as the process-wide actor context.
    member this.Run(body: unit -> Task) =
        factory <- ActorTestHarness.grainFactory (fun grainInterface key -> this.Resolve grainInterface (string key))
        ActorTestHarness.withActorContext factory body

    /// Starts a fresh activation of an UploadSession grain over `stored`.
    member _.ActivateSession (sessionId: Guid) (stored: StoredGrainDocument<List<UploadSessionEvent>>) =
        task {
            let grain = Grace.Actors.UploadSession.UploadSessionActor(stored.Activate())
            ActorTestHarness.attachGrain grain (GrainId.Create("uploadsession", sessionId.ToString("N"))) factory ignore
            do! grain.OnActivateAsync(CancellationToken.None)
            return grain :> IUploadSessionActor
        }

/// The dedupe index is small keyed records (#1175). Finalize writes one manifest record before it returns; block-window
/// and posting upkeep runs from one-way hints after it returns, repeats safely, and no record grows with the number of
/// finalized manifests. These tests drive the real UploadSession, ContentBlockMetadata, and dedupe index grains.
[<Parallelizable(ParallelScope.Self)>]
type DedupeIndexActorTests() =

    let repositoryId = Guid.Parse("5d0c7f63-31a4-4c55-9b37-1d4c4bd9a0f1")
    let otherRepositoryId = Guid.Parse("7b3f1e0a-90c2-4d6e-8a51-2f4c6b8d1e37")
    let storagePoolId = StoragePoolId "pool-dedupe-index"
    let authorizedScope = "/src/file.bin"

    /// Event metadata for one request now.
    let metadata correlationId =
        {
            Timestamp = SystemClock.Instance.GetCurrentInstant()
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// A file of one content block per entry of `blockChunks`, each block made of the chunks that entry lists.
    let chunkedFileOf (blockChunks: byte array array array) =
        let blocks =
            blockChunks
            |> Array.map (fun chunks ->
                let mutable physicalOffset = 0L

                let inputs =
                    [
                        for bytes in chunks do
                            let input: ContentBlockFormat.ContentBlockInputChunk = { PhysicalOffset = physicalOffset; Bytes = bytes }
                            physicalOffset <- physicalOffset + int64 bytes.Length
                            input
                    ]

                match ContentBlockFormat.encode inputs with
                | Ok block -> block
                | Error error -> failwith $"The test content block did not encode: {error}")

        let bytes = Array.concat (Array.concat blockChunks)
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

    /// A file of `segments`, one single-chunk content block per segment, as the SDK writes them.
    let fileOf (segments: byte array array) =
        chunkedFileOf (
            segments
            |> Array.map (fun segment -> [| segment |])
        )

    /// One block's distinct bytes.
    let segment label index = Text.Encoding.UTF8.GetBytes($"{label}: block {index}")

    /// A file of `blockCount` blocks no other file shares.
    let distinctFile label blockCount = fileOf (Array.init blockCount (segment label))

    /// The chunk addresses of a file's blocks, as the SDK sends key chunks.
    let keyChunks (file: DedupeIndexFile) =
        file.Blocks
        |> Array.collect (fun block ->
            block.Chunks
            |> Array.map (fun chunk -> chunk.Address))

    let finalizeCommand (file: DedupeIndexFile) =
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

    /// Persist the upload events independently of any activation.
    let sessionDocument () =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)),
            (fun () -> List<UploadSessionEvent>())
        )

    /// Register and confirm the supplied blocks, optionally acquiring each hold between intent and confirmation.
    let uploadInto (cluster: DedupeIndexCluster) (repository: RepositoryId) (scope: string) (file: DedupeIndexFile) stored (uploads: DedupeIndexFile) acquire =
        task {
            let! actor = cluster.ActivateSession file.SessionId stored

            let start =
                UploadSessionCommand.Start
                    {
                        UploadSessionId = file.SessionId
                        OwnerId = Guid.Parse("0c6f3b5e-8e0b-4ad8-9d5e-3a3f0f7b2c11")
                        OrganizationId = Guid.Parse("8a1f7b0c-2d47-4a8e-a7a5-55b7a9e0c6d2")
                        RepositoryId = repository
                        StoragePoolId = storagePoolId
                        AuthorizedScope = scope
                        FileContentHash = file.Manifest.FileContentHash
                        ExpectedSize = file.Bytes.LongLength
                        ChunkingSuiteId = RabinChunking.SuiteName
                        BranchId = None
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
                            repository
                            file.SessionId
                            (metadata "acquire")

                    Assert.That(Result.isOk held, Is.True)

                let! _ = handle actor confirm $"confirm-{index}"
                ()

            return actor
        }

    /// Upload the manifest's blocks under the requested repository and scope.
    let uploadAs cluster repository scope file = uploadInto cluster repository scope file (sessionDocument ()) file false

    let upload cluster file = uploadAs cluster repositoryId authorizedScope file

    /// Runs one command through the real Handle and returns the error or exception it failed with, if any.
    let tryHandle (actor: IUploadSessionActor) command correlationId =
        task {
            try
                match! actor.Handle command (metadata correlationId) with
                | Ok _ -> return None
                | Error error -> return Some error.Error
            with
            | ex -> return Some ex.Message
        }

    /// The commands that count each block of `file` into `delta` more saved manifests, from each block's current
    /// metadata version, as post-Save accounting builds them.
    let adjustCommands (cluster: DedupeIndexCluster) (file: DedupeIndexFile) (delta: int) =
        task {
            let commands = ResizeArray<AdjustContentBlockActiveManifestCount>()

            for block in
                file.Blocks
                |> Array.distinctBy (fun block -> block.Address) do
                let! current =
                    (cluster.MetadataGrain block.Address)
                        .Get "saved-read"

                commands.Add
                    {
                        OperationId = $"saved-{file.SessionId:N}-{block.Address}-{delta}-{current.Value.MetadataVersion}"
                        ExpectedMetadataVersion = current.Value.MetadataVersion
                        StoragePoolId = storagePoolId
                        ContentBlockAddress = block.Address
                        Delta = delta
                    }

            return commands.ToArray()
        }

    /// Sends one active-count adjustment through the block's ContentBlockMetadata grain reference, as the contribution
    /// workflow does, and returns the error or exception it failed with, if any. The workflow retries a failure with the
    /// same command.
    let tryAdjust (adjust: AdjustContentBlockActiveManifestCount) =
        task {
            try
                let metadataActor =
                    Grace.Actors.Context.orleansClient.GetGrain<IContentBlockMetadataActor>(
                        ContentBlockMetadataActorKey.Create adjust.StoragePoolId adjust.ContentBlockAddress
                    )

                match! metadataActor.AdjustActiveManifestCount adjust (metadata "saved") with
                | Ok _ -> return None
                | Error error -> return Some error.Error
            with
            | ex -> return Some ex.Message
        }

    /// Adjusts each block of `file` by `delta` saved manifests, as post-Save accounting does. A block counted into a
    /// saved manifest has active ranges, so it has discovery windows.
    let adjustSavedManifests (cluster: DedupeIndexCluster) (file: DedupeIndexFile) (delta: int) =
        task {
            let! commands = adjustCommands cluster file delta

            for adjust in commands do
                match! tryAdjust adjust with
                | None -> ()
                | Some error -> failwith error
        }

    /// Uploads, finalizes, and saves `file`, then lets its upkeep run.
    let finalizeAndSave (cluster: DedupeIndexCluster) (file: DedupeIndexFile) =
        task {
            let! actor = upload cluster file
            let! _ = handle actor (finalizeCommand file) $"finalize-{file.SessionId:N}"
            do! adjustSavedManifests cluster file 1
            let! _ = cluster.DrainHints()
            return actor
        }

    /// What a scoped lookup returns for each block of `file`.
    let lookups (repository: RepositoryId) (scope: string) (file: DedupeIndexFile) =
        task {
            let output = ResizeArray<ContentBlockMetadata option>()

            for block in file.Blocks do
                let! found =
                    DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadata
                        "lookup"
                        storagePoolId
                        repository
                        scope
                        file.Manifest.ManifestAddress
                        block.Address

                output.Add found

            return output.ToArray()
        }

    /// Discovery for a file's key chunks, through the real grains.
    let discover (file: DedupeIndexFile) = DedupeIndexActor.discover "discover" storagePoolId (keyChunks file)

    /// Delivers waiting one-way hints, and any they send, in at most `rounds` rounds, and fails if any are still waiting:
    /// a bounded drain, so upkeep that kept sending hints would fail the test instead of hanging it.
    let drainWithin (cluster: DedupeIndexCluster) (rounds: int) =
        task {
            let mutable ran = 0
            let mutable round = 0

            while cluster.PendingHints > 0 && round < rounds do
                let taken = cluster.TakeHints()
                do! cluster.RunHints taken
                ran <- ran + taken.Length
                round <- round + 1

            Assert.That(cluster.PendingHints, Is.Zero, $"Upkeep still had hints waiting after {rounds} rounds.")
            return ran
        }

    /// A and X were confirmed, but only A completed. Lose the client after the first authoritative merge fails.
    /// Rebuild the grains from storage at each boundary and recover using only the session's own records.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CompletionRecoversAfterRestartWithoutClientReplay(loseMergeReply: bool) =
        let cluster = DedupeIndexCluster(storagePoolId)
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
            if
                pending.Exists (fun entry ->
                    match entry.Event with
                    | ContentBlockMetadataEventType.PhysicalRangesMerged (id, _) -> id = mergeId
                    | _ -> false) then
                raise (InvalidOperationException message)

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
                let! first = uploadInto cluster repositoryId authorizedScope file stored uploads true
                Assert.That((block included).UploadHolds.Contains owner, Is.True)
                Assert.That((block excluded).UploadHolds.Contains owner, Is.True)
                included.BeforeCommit <- interruptMerge "merge rejected"
                let! failure = tryHandle first (finalizeCommand file) "first-finalize"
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
                Assert.That((block included).UploadHolds.Contains owner, Is.EqualTo(not loseMergeReply), "A stays held exactly until its metadata commits")
                Assert.That((block included).Metadata.IsSome, Is.EqualTo(loseMergeReply))
                Assert.That((block excluded).RetiredUploadHolds.Contains owner, Is.True, "X can retire while A is pending")
                Assert.That((block excluded).UploadHolds, Is.Empty)
                Assert.That((block excluded).Metadata.IsNone, Is.True)
                Assert.That(excluded.Writes, Is.EqualTo(2))
                Assert.That(interruption, Is.EqualTo(Some(if loseMergeReply then "merge reply lost" else "merge rejected")))

                included.BeforeCommit <- ignore
                included.AfterCommit <- ignore

                /// Count attempts independently of whether this address carries an upload intent.
                let mergeCalls () =
                    cluster.Calls "Metadata.MergePhysicalRanges"
                    + cluster.Calls "Metadata.MergeAndReleaseUploadHold"

                let mergesBefore = mergeCalls ()
                let hintsBefore = cluster.Calls "BlockWindows.MetadataChanged"
                let registrationsBefore = cluster.Calls "Manifest.Register"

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
                    Assert.That(included.Writes, Is.EqualTo(2), "Acquire, then merge and release together")
                    Assert.That(excluded.Writes, Is.EqualTo(2))
                    Assert.That(stored.Writes, Is.EqualTo(sessionWrites))
                    Assert.That(stored.Document.Value, Is.EqualTo(saved))

                Assert.That(mergeCalls () - mergesBefore, Is.EqualTo(if loseMergeReply then 0 else 1))

                Assert.That(
                    cluster.Calls "BlockWindows.MetadataChanged"
                    - hintsBefore,
                    Is.EqualTo(if loseMergeReply then 0 else 1)
                )

                Assert.That(
                    cluster.Calls "Manifest.Register"
                    - registrationsBefore,
                    Is.Zero
                )
            })

    /// Losing the first merge reply leaves one block retired and the next held. Either recovery path finishes both.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PartialCompletionAfterLostReply(replay: bool) =
        let cluster = DedupeIndexCluster(storagePoolId)
        let stored = sessionDocument ()
        let file = distinctFile "partial" 2

        let blocks =
            file.Blocks
            |> Array.map (fun b -> cluster.BlockDocument b.Address)

        /// Read retirement from the stored document after losing the reply.
        let retired (doc: StoredGrainDocument<List<ContentBlockMetadataEvent>>) =
            ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> doc.Document.Value)
            |> Seq.fold (fun dto e -> ContentBlockMetadataDto.UpdateDto e dto) ContentBlockMetadataDto.Empty
            |> fun dto -> dto.RetiredUploadHolds.Contains(repositoryId, file.SessionId)

        cluster.Run (fun () ->
            task {
                let! actor = uploadInto cluster repositoryId authorizedScope file stored file false

                for block in blocks do
                    block.AfterCommit <- fun _ -> failwith "lost first merge reply"

                let! failure = tryHandle actor (finalizeCommand file) "interrupt"
                Assert.That(failure, Is.EqualTo(Some "lost first merge reply"))
                Assert.That(blocks |> Array.filter retired, Has.Length.EqualTo 1)

                for block in blocks do
                    block.AfterCommit <- ignore

                cluster.RestartBlocks()
                let! restarted = cluster.ActivateSession file.SessionId stored

                if replay then
                    let! _ = handle restarted (finalizeCommand file) "replay"
                    ()
                else
                    let! result =
                        (restarted :?> Grace.Actors.UploadSession.UploadSessionActor)
                            .RecoverFinalizedUploadHolds(metadata "cleanup")

                    Assert.That(Result.isOk result, Is.True)

                for block in blocks do
                    Assert.That(retired block, Is.True)
                    Assert.That(block.Writes, Is.EqualTo 2)
            })

    /// Finalize writes the manifest record before it returns and nothing else in the index; the scoped lookup works at
    /// once. Block-window and posting upkeep runs only from the one-way hints, after Finalize has returned.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FinalizeWritesOnlyTheManifestRecordBeforeItReturns() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "finalize-boundary" 4
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"

                Assert.That(cluster.Writes Manifest, Is.EqualTo 1, "One manifest record write before Finalize returns")
                Assert.That(cluster.Writes BlockWindows, Is.Zero, "No block-window write before Finalize returns")
                Assert.That(cluster.Writes Posting, Is.Zero, "No posting write before Finalize returns")
                Assert.That(cluster.PendingHints, Is.EqualTo 8, "One metadata hint and one index hint per block wait")

                let! found = lookups repositoryId authorizedScope file
                Assert.That(found |> Array.forall Option.isSome, Is.True, "Save and downloads can read the record at once")

                let! ran = cluster.DrainHints()
                Assert.That(ran, Is.EqualTo 8)
                Assert.That(cluster.Writes BlockWindows, Is.EqualTo 4, "One block-window write per new block")
                Assert.That(cluster.Writes Posting, Is.Zero, "No postings until a saved manifest makes the ranges active")

                let! beforeSave = discover file
                Assert.That(beforeSave.CandidateContentBlocks, Is.Empty)

                do! adjustSavedManifests cluster file 1
                let! _ = cluster.DrainHints()
                let! afterSave = discover file

                Assert.That(cluster.Writes Posting, Is.EqualTo 4, "One posting per distinct chunk")
                Assert.That(afterSave.CandidateContentBlocks, Has.Length.EqualTo 4)

                for block in file.Blocks do
                    let! current =
                        (cluster.MetadataGrain block.Address)
                            .Get "current"

                    let candidate =
                        afterSave.CandidateContentBlocks
                        |> Array.find (fun candidate -> candidate.ContentBlockAddress = block.Address)

                    Assert.That(candidate.ManifestAddress, Is.EqualTo file.Manifest.ManifestAddress)
                    Assert.That(candidate.MetadataVersion, Is.EqualTo current.Value.MetadataVersion, "A candidate carries the claimable version")
            })

    /// A later upload of the same bytes in the same pool, from another repository, discovers the earlier upload's
    /// windows, with point reads only: one posting read per key chunk and one block-window read per named block.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DiscoveryFindsAnEarlierUploadOfTheSameBytes() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let earlier = distinctFile "shared bytes" 3
                let! _ = finalizeAndSave cluster earlier

                let postingReads = cluster.Calls "Posting.Get"
                let blockReads = cluster.Calls "BlockWindows.Get"
                let later = { earlier with SessionId = Guid.NewGuid() }
                let! result = discover later

                Assert.That(
                    result.CandidateContentBlocks
                    |> Array.map (fun candidate -> candidate.ContentBlockAddress),
                    Is.EquivalentTo(
                        earlier.Blocks
                        |> Array.map (fun block -> block.Address)
                    )
                )

                Assert.That(cluster.Calls "Posting.Get" - postingReads, Is.EqualTo 3)
                Assert.That(cluster.Calls "BlockWindows.Get" - blockReads, Is.EqualTo 3)

                let! missing =
                    DedupeIndexActor.discover
                        "discover"
                        storagePoolId
                        [|
                            ContentAddress.computeBlake3Hex [| 1uy
                                                               2uy |]
                        |]

                Assert.That(missing.CandidateContentBlocks, Is.Empty)
                Assert.That(missing.Policy.EmptyResponseMeansAbsent, Is.False)
            })

    /// The scoped lookup returns metadata only for the repository and scope a manifest was finalized under. A second
    /// Finalize of the same manifest under another scope adds that scope to the one record; a repeat adds nothing.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ScopedLookupRefusesAManifestFinalizedUnderAnotherRepositoryOrScope() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "scoped" 2
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"

                let! own = lookups repositoryId authorizedScope file
                let! ownUnnormalized = lookups repositoryId "src/file.bin/" file
                let! otherRepository = lookups otherRepositoryId authorizedScope file
                let! otherScope = lookups repositoryId "/src/other.bin" file
                let! parentScope = lookups repositoryId "/src" file

                Assert.That(own |> Array.forall Option.isSome, Is.True)
                Assert.That(ownUnnormalized |> Array.forall Option.isSome, Is.True)
                Assert.That(otherRepository |> Array.forall Option.isNone, Is.True, "Another repository is refused")
                Assert.That(otherScope |> Array.forall Option.isNone, Is.True, "Another scope is refused")
                Assert.That(parentScope |> Array.forall Option.isNone, Is.True, "A parent scope is refused")

                let again = { file with SessionId = Guid.NewGuid() }
                let! secondActor = uploadAs cluster repositoryId "/src/other.bin" again
                let! _ = handle secondActor (finalizeCommand again) "finalize-other-scope"
                let! nowOtherScope = lookups repositoryId "/src/other.bin" file

                Assert.That(nowOtherScope |> Array.forall Option.isSome, Is.True)
                Assert.That(cluster.StoredCount Manifest, Is.EqualTo 1, "One record per repository and manifest")
                Assert.That(cluster.Writes Manifest, Is.EqualTo 2, "A new scope is one write")

                let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId file.Manifest.ManifestAddress

                let storedRecord () =
                    (Grace.Actors.Context.orleansClient.GetGrain<IDedupeManifestActor>(key))
                        .Get "test-read"

                let! stored = storedRecord ()
                let stored = stored.Value

                Assert.That(
                    stored.AuthorizedScopes,
                    Is.EqualTo(
                        [|
                            RelativePath authorizedScope
                            RelativePath "/src/other.bin"
                        |]
                    )
                )

                Assert.That(
                    stored.ContentBlockAddresses,
                    Is.EqualTo(
                        file.Blocks
                        |> Array.map (fun block -> block.Address)
                    ),
                    "The block list is stored once"
                )

                let bytesBefore = (cluster.StoredBytes Manifest)[key]

                for scope in
                    [
                        "/src/other.bin"
                        "src/other.bin/"
                        authorizedScope
                    ] do
                    let repeat = { file with SessionId = Guid.NewGuid() }
                    let! repeatActor = uploadAs cluster repositoryId scope repeat
                    let! _ = handle repeatActor (finalizeCommand repeat) $"finalize-repeat-{repeat.SessionId:N}"
                    ()

                let! afterRepeats = storedRecord ()
                Assert.That(cluster.Writes Manifest, Is.EqualTo 2, "A repeated scope writes nothing")
                Assert.That((cluster.StoredBytes Manifest)[key], Is.EqualTo bytesBefore)
                Assert.That(afterRepeats.Value, Is.EqualTo stored, "A repeated scope does not grow the list")

                let! stillParent = lookups repositoryId "/src" file
                let! stillOtherRepository = lookups otherRepositoryId "/src/other.bin" file
                Assert.That(stillParent |> Array.forall Option.isNone, Is.True, "A parent scope is still refused")
                Assert.That(stillOtherRepository |> Array.forall Option.isNone, Is.True, "Another repository is still refused")
            })

    /// A manifest record write that never reaches storage fails that Finalize: the grain drops the unconfirmed scope,
    /// deactivates, and rethrows, so the scope is not authorized. A replay of the same Finalize then lists the scope.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AManifestWriteThatNeverCommitsIsWrittenByTheReplay() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "manifest write never commits" 2
                let otherScope = "/src/other.bin"
                let! first = upload cluster file
                let! _ = handle first (finalizeCommand file) "finalize"

                let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId file.Manifest.ManifestAddress
                let document = cluster.ManifestDocument key
                document.EnforceEtag <- true
                let committed = document.Writes
                let failingActivation = cluster.ManifestGrain key
                let failed = ref false

                document.BeforeCommit <-
                    fun _ ->
                        if not failed.Value then
                            failed.Value <- true
                            failwith "The manifest record write did not reach storage."

                let other = { file with SessionId = Guid.NewGuid() }
                let! second = uploadAs cluster repositoryId otherScope other
                let! error = tryHandle second (finalizeCommand other) "finalize-other-scope"

                Assert.That(error, Is.EqualTo(Some "The manifest record write did not reach storage."), "Finalize fails with the write")
                Assert.That(document.Writes, Is.EqualTo committed, "Nothing committed")
                Assert.That(cluster.ManifestDeactivations |> Seq.toArray, Is.EqualTo [| key |], "The grain deactivates")

                let! keptInMemory = failingActivation.Get "test-read"
                Assert.That(keptInMemory.Value.AuthorizedScopes, Is.EqualTo [| RelativePath authorizedScope |], "The failed activation drops the scope")

                let! refused = lookups repositoryId otherScope file
                Assert.That(refused |> Array.forall Option.isNone, Is.True, "The unwritten scope is not authorized")

                let! replay = tryHandle second (finalizeCommand other) "finalize-other-scope-replay"
                Assert.That(replay, Is.EqualTo None)
                Assert.That(document.Writes, Is.EqualTo(committed + 1), "The replay writes the scope")
                Assert.That(document.RejectedWrites, Is.Zero)

                let! stored = (cluster.ManifestGrain key).Get "test-read"

                Assert.That(
                    stored.Value.AuthorizedScopes,
                    Is.EqualTo [| RelativePath authorizedScope
                                  RelativePath otherScope |]
                )

                let! found = lookups repositoryId otherScope file
                Assert.That(found |> Array.forall Option.isSome, Is.True)
            })

    /// A manifest record write that commits but whose reply is lost fails that Finalize; the grain deactivates, so the
    /// replay reaches a new activation that reloads the scope and writes nothing.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AManifestWriteWhoseReplyIsLostIsNotWrittenAgain() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "manifest write reply lost" 2
                let otherScope = "/src/other.bin"
                let! first = upload cluster file
                let! _ = handle first (finalizeCommand file) "finalize"

                let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId file.Manifest.ManifestAddress
                let document = cluster.ManifestDocument key
                document.EnforceEtag <- true
                let committed = document.Writes
                let lost = ref false

                document.AfterCommit <-
                    fun _ ->
                        if not lost.Value then
                            lost.Value <- true
                            failwith "The manifest record write's reply was lost."

                let other = { file with SessionId = Guid.NewGuid() }
                let! second = uploadAs cluster repositoryId otherScope other
                let! error = tryHandle second (finalizeCommand other) "finalize-other-scope"

                Assert.That(error, Is.EqualTo(Some "The manifest record write's reply was lost."), "Finalize fails with the lost reply")
                Assert.That(document.Writes, Is.EqualTo(committed + 1), "The write committed")
                Assert.That(cluster.ManifestDeactivations |> Seq.toArray, Is.EqualTo [| key |], "The grain deactivates")

                let committedRecord = ActorTestHarness.fromCosmosGrainDocument<DedupeIndex.DedupeManifestRecord> (unbox<string> document.Document.Value)

                Assert.That(
                    committedRecord.AuthorizedScopes,
                    Is.EqualTo [| RelativePath authorizedScope
                                  RelativePath otherScope |]
                )

                let! replay = tryHandle second (finalizeCommand other) "finalize-other-scope-replay"
                Assert.That(replay, Is.EqualTo None, "The replay succeeds")
                Assert.That(document.Writes, Is.EqualTo(committed + 1), "The replay writes nothing")
                Assert.That(document.RejectedWrites, Is.Zero, "The replay never writes from a stale ETag")

                let! stored = (cluster.ManifestGrain key).Get "test-read"
                Assert.That(stored.Value, Is.EqualTo committedRecord)

                let! found = lookups repositoryId otherScope file
                Assert.That(found |> Array.forall Option.isSome, Is.True)
            })

    /// No dedupe record grows with the number of finalized manifests: a block every manifest shares keeps one
    /// block-window record and one posting of the same size, and every record stays under a fixed bound.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.NoRecordGrowsWithTheNumberOfFinalizedManifests() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let sharedSegment = segment "shared by every manifest" 0
                let sharedBlock = (fileOf [| sharedSegment |]).Blocks[0]
                let sharedWindowsKey = DedupeIndex.blockWindowsKey storagePoolId sharedBlock.Address
                let sharedToken = DedupeIndex.protectedChunkToken storagePoolId sharedBlock.Chunks[0].Address
                let sharedPostingKey = DedupeIndex.tokenPostingKey storagePoolId sharedToken
                let sizes = ResizeArray<int64 * int64 * int64>()
                let manifestCount = 40

                for index in 1..manifestCount do
                    let file =
                        fileOf [| sharedSegment
                                  segment "own block" index |]

                    let! _ = finalizeAndSave cluster file

                    let largest kind =
                        cluster.StoredBytes kind
                        |> Map.toSeq
                        |> Seq.map snd
                        |> Seq.max

                    sizes.Add((largest Manifest, (cluster.StoredBytes BlockWindows)[sharedWindowsKey], (cluster.StoredBytes Posting)[sharedPostingKey]))

                    Assert.That(largest Manifest, Is.LessThan 2048L)
                    Assert.That(largest BlockWindows, Is.LessThan 2048L)
                    Assert.That(largest Posting, Is.LessThan 4096L)

                let first = sizes[0]
                let last = sizes[sizes.Count - 1]
                let (_, firstShared, firstPosting) = first
                let (lastManifest, lastShared, lastPosting) = last
                let (firstManifest, _, _) = first

                TestContext.Out.WriteLine(
                    $"MEASURE after 1 manifest: largest manifest record {firstManifest} B, shared block-window {firstShared} B, shared posting {firstPosting} B"
                )

                TestContext.Out.WriteLine(
                    $"MEASURE after {manifestCount} manifests: largest manifest record {lastManifest} B, shared block-window {lastShared} B, shared posting {lastPosting} B"
                )

                Assert.That(lastManifest, Is.EqualTo firstManifest, "Manifest records do not grow")
                Assert.That(lastShared - firstShared, Is.LessThanOrEqualTo 2L, "The shared block's record grows by at most its version's digits")
                Assert.That(lastPosting, Is.EqualTo firstPosting, "The shared chunk's posting does not grow")
                Assert.That(cluster.PostingReferences sharedToken, Has.Length.EqualTo 1)
                Assert.That(cluster.StoredCount Manifest, Is.EqualTo manifestCount)
            })

    /// A metadata change that retires a block's range removes its windows from discovery, and discovery drops the
    /// posting's stale reference.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetiringARangeRemovesItsWindowsFromDiscovery() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "retired" 1
                let! _ = finalizeAndSave cluster file
                let! before = discover file
                Assert.That(before.CandidateContentBlocks, Has.Length.EqualTo 1)

                do! adjustSavedManifests cluster file -1
                let! _ = cluster.DrainHints()
                let! after = discover file

                Assert.That(after.CandidateContentBlocks, Is.Empty, "The retired range leaves discovery")

                let token = DedupeIndex.protectedChunkToken storagePoolId file.Blocks[0].Chunks[0].Address
                Assert.That(cluster.PostingReferences token, Has.Length.EqualTo 1, "The stale reference waits for the one-way prune")
                let! _ = cluster.DrainHints()
                Assert.That(cluster.PostingReferences token, Is.Empty, "Discovery dropped the stale reference")

                do! adjustSavedManifests cluster file 1
                let! _ = cluster.DrainHints()
                let! returned = discover file
                Assert.That(returned.CandidateContentBlocks, Has.Length.EqualTo 1, "A range that returns is posted again")
            })

    /// Upkeep repeats safely: a redelivered hint, a repeated metadata hint, and a Finalize replay write nothing more.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RepeatedUpkeepWritesNothingMore() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "repeated" 3
                let! actor = finalizeAndSave cluster file
                let! before = discover file
                let manifestWrites, blockWrites, postingWrites = cluster.Writes Manifest, cluster.Writes BlockWindows, cluster.Writes Posting
                let postingCalls = cluster.Calls "Posting.AddReference"

                for block in file.Blocks do
                    let grain = cluster.BlockWindowsGrain block.Address :> IDedupeBlockWindowsActor

                    let chunkAddresses =
                        block.Chunks
                        |> Array.map (fun chunk -> chunk.Address)

                    do! grain.IndexBlock "another-manifest" chunkAddresses "redelivered"

                    let! current =
                        (cluster.MetadataGrain block.Address)
                            .Get "current"

                    do! grain.MetadataChanged current.Value "redelivered"

                let! _ = handle actor (finalizeCommand file) "finalize-replay"
                let! _ = cluster.DrainHints()
                let! after = discover file

                Assert.That(cluster.Writes Manifest, Is.EqualTo manifestWrites, "A replayed Finalize rewrites no manifest record")
                Assert.That(cluster.Writes BlockWindows, Is.EqualTo blockWrites, "Repeated hints rewrite no block-window record")
                Assert.That(cluster.Writes Posting, Is.EqualTo postingWrites, "Repeated hints rewrite no posting")
                Assert.That(cluster.Calls "Posting.AddReference", Is.EqualTo postingCalls, "Posted windows are not posted again")
                Assert.That(after, Is.EqualTo before)
            })

    /// A posting write that fails leaves the window unposted and asks for a retry; the retry finishes the upkeep, and a
    /// further retry writes nothing.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedPostingWriteIsRetriedSafely() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "failed posting" 1
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"
                let! _ = cluster.DrainHints()
                let mutable failures = 1

                cluster.BeforeCall <-
                    fun name _ ->
                        if name = "Posting.AddReference" && failures > 0 then
                            failures <- failures - 1
                            raise (InvalidOperationException "posting write failed")

                do! adjustSavedManifests cluster file 1
                let! _ = cluster.DrainHints()
                let grain = cluster.BlockWindowsGrain file.Blocks[0].Address
                let! pending = (grain :> IDedupeBlockWindowsActor).Get "pending"
                let! beforeRetry = discover file

                Assert.That(cluster.Retries, Has.Count.EqualTo 1, "The failed upkeep asked for a retry")
                Assert.That(DedupeIndex.hasPendingPostings pending, Is.True)
                Assert.That(beforeRetry.CandidateContentBlocks, Is.Empty)

                do! grain.CompleteUpkeep()
                let! afterRetry = discover file
                let blockWrites, postingWrites = cluster.Writes BlockWindows, cluster.Writes Posting

                Assert.That(afterRetry.CandidateContentBlocks, Has.Length.EqualTo 1)
                let! finished = (grain :> IDedupeBlockWindowsActor).Get "finished"
                Assert.That(DedupeIndex.hasPendingPostings finished, Is.False, "The retry finished the upkeep")

                do! grain.CompleteUpkeep()
                Assert.That(cluster.Writes BlockWindows, Is.EqualTo blockWrites, "A further retry writes no block-window record")
                Assert.That(cluster.Writes Posting, Is.EqualTo postingWrites, "A further retry writes no posting")
                Assert.That(cluster.Retries, Has.Count.EqualTo 1)
            })

    /// A block-window write that commits but loses its reply leaves the activation's ETag stale. The retry reloads the
    /// stored record with one point read, finds the write committed, and finishes the postings without writing the record
    /// again from the stale ETag.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ABlockWindowWriteWhoseReplyIsLostIsReloadedNotRewritten() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "block-window reply lost" 1
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"
                let! _ = cluster.DrainHints()

                let address = file.Blocks[0].Address
                let document = cluster.BlockWindowsDocument address
                document.EnforceEtag <- true
                let lost = ref false
                let reloads = ref 0

                document.AfterCommit <-
                    fun _ ->
                        if not lost.Value then
                            lost.Value <- true
                            failwith "The block-window write's reply was lost."

                document.BeforeRead <- fun () -> reloads.Value <- reloads.Value + 1
                let committedBefore = document.Writes

                do! adjustSavedManifests cluster file 1
                let! _ = cluster.DrainHints()

                Assert.That(document.Writes, Is.EqualTo(committedBefore + 1), "The windows' write committed")
                Assert.That(cluster.Retries, Has.Count.EqualTo 1, "The lost reply asked for a retry")
                Assert.That(cluster.Writes Posting, Is.Zero, "No posting before the record is known to be stored")
                Assert.That(reloads.Value, Is.Zero, "No reload until the retry")

                let grain = cluster.BlockWindowsGrain address
                do! grain.CompleteUpkeep()

                Assert.That(reloads.Value, Is.EqualTo 1, "The retry reloads the record once")
                Assert.That(document.RejectedWrites, Is.Zero, "Nothing is written from the stale ETag")
                Assert.That(cluster.Writes Posting, Is.EqualTo 1, "The retry writes the posting")
                Assert.That(document.Writes, Is.EqualTo(committedBefore + 2), "Then it stores the window as posted")

                let! finished = (grain :> IDedupeBlockWindowsActor).Get "finished"
                Assert.That(DedupeIndex.hasPendingPostings finished, Is.False)

                let! found = discover file
                Assert.That(found.CandidateContentBlocks, Has.Length.EqualTo 1)

                let writes = document.Writes
                do! grain.CompleteUpkeep()
                Assert.That(document.Writes, Is.EqualTo writes, "A further retry writes nothing")
                Assert.That(reloads.Value, Is.EqualTo 1, "A further retry reads nothing")
                Assert.That(cluster.Retries, Has.Count.EqualTo 1)
            })

    /// A posting write that commits but loses its reply leaves the posting activation's references and ETag stale. The
    /// block-window retry's next call reloads the stored posting with one point read, finds the reference committed, and
    /// writes nothing from the stale ETag.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.APostingWriteWhoseReplyIsLostIsReloadedNotRewritten() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "posting reply lost" 1
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"
                let! _ = cluster.DrainHints()

                let token = DedupeIndex.protectedChunkToken storagePoolId file.Blocks[0].Chunks[0].Address
                let document = cluster.PostingDocument token
                document.EnforceEtag <- true
                let lost = ref false
                let reloads = ref 0

                document.AfterCommit <-
                    fun _ ->
                        if not lost.Value then
                            lost.Value <- true
                            failwith "The posting write's reply was lost."

                let countRead = document.BeforeRead

                document.BeforeRead <-
                    fun () ->
                        reloads.Value <- reloads.Value + 1
                        countRead ()

                do! adjustSavedManifests cluster file 1
                let! _ = cluster.DrainHints()

                Assert.That(document.Writes, Is.EqualTo 1, "The posting's write committed")
                Assert.That(cluster.Retries, Has.Count.EqualTo 1, "The lost reply asked for a retry")
                Assert.That(reloads.Value, Is.Zero, "No reload until the retry")

                let grain = cluster.BlockWindowsGrain file.Blocks[0].Address
                do! grain.CompleteUpkeep()

                Assert.That(document.RejectedWrites, Is.Zero, "Nothing is written from the stale ETag")
                Assert.That(cluster.Retries, Has.Count.EqualTo 1, "The retry finished the upkeep")
                Assert.That(reloads.Value, Is.EqualTo 1, "The retry reloads the posting once")
                Assert.That(document.Writes, Is.EqualTo 1, "The reloaded posting already holds the reference")
                Assert.That(cluster.PostingReferences token, Has.Length.EqualTo 1)

                let! finished = (grain :> IDedupeBlockWindowsActor).Get "finished"
                Assert.That(DedupeIndex.hasPendingPostings finished, Is.False)

                let! found = discover file
                Assert.That(found.CandidateContentBlocks, Has.Length.EqualTo 1)

                do! grain.CompleteUpkeep()
                Assert.That(document.Writes, Is.EqualTo 1, "A further retry writes nothing")
                Assert.That(reloads.Value, Is.EqualTo 1, "A further retry reads nothing")
            })

    /// A prune that discovery decided before a restart cannot erase a posting the restarted record still names. Upkeep
    /// writes the posting, then the silo stops before it stores the window as posted. After the restart, discovery reads
    /// that posting and the stored record, the workflow replays the committed metadata command, and only then does any
    /// prune discovery sent arrive. The posting and the candidate survive.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADelayedPruneCannotEraseAConfirmedPosting() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "delayed prune" 1
                let block = file.Blocks[0]
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"
                let! _ = cluster.DrainHints()
                let! save = adjustCommands cluster file 1
                let document = cluster.BlockWindowsDocument block.Address
                let mutable silent = false

                // The silo stops before the record that marks the window posted is stored.
                document.BeforeCommit <-
                    fun state ->
                        if not silent
                           && state.Windows
                              |> Array.exists (fun window -> window.Posted) then
                            raise (InvalidOperationException "the silo stopped")

                let! _ = tryAdjust save[0]
                let! _ = cluster.DrainHints()
                cluster.DropHints()
                silent <- true
                document.BeforeCommit <- ignore
                cluster.RestartBlockWindows block.Address

                let token = DedupeIndex.protectedChunkToken storagePoolId block.Chunks[0].Address
                Assert.That(cluster.PostingReferences token, Has.Length.EqualTo 1, "Upkeep wrote the posting before the silo stopped")

                // Discovery after the restart; whatever prune it decides is delivered late.
                let! _ = discover file
                let delayed = cluster.TakeHints()

                // The workflow had not recorded the step, so it replays the committed command.
                let! replayed = tryAdjust save[0]
                Assert.That(replayed, Is.EqualTo(None))
                let! _ = cluster.DrainHints()

                do! cluster.RunHints delayed
                let! after = discover file

                Assert.That(cluster.PostingReferences token, Has.Length.EqualTo 1, "The posting survives the late prune")
                Assert.That(after.CandidateContentBlocks, Has.Length.EqualTo 1, "The saved block stays discoverable")
            })

    /// Save and materialization check every block of a manifest against its manifest record, and read that record once
    /// per manifest, not once per block.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ScopedChecksReadEachManifestRecordOnce() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "one manifest read" 6
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"

                let blocks =
                    file.Blocks
                    |> Array.map (fun block -> block.Address)

                let manifestReads, metadataReads = cluster.Calls "Manifest.Get", cluster.Calls "Metadata.Get"

                let! saveCheck =
                    Grace.Actors.DirectoryVersion.validateManifestReferencesForSaveBoundaryWithResolver
                        (DedupeIndexActor.scopedRangePresenceResolver "save")
                        repositoryId
                        "save"
                        [
                            ({ Manifest = file.Manifest; AuthorizedScope = authorizedScope }: Grace.Actors.DirectoryVersion.ManifestReferenceForSaveBoundary)
                        ]

                Assert.That(Result.isOk saveCheck, Is.True, $"%A{saveCheck}")
                Assert.That(cluster.Calls "Manifest.Get" - manifestReads, Is.EqualTo 1, "Save reads the manifest record once")
                Assert.That(cluster.Calls "Metadata.Get" - metadataReads, Is.EqualTo blocks.Length)

                let manifestReads, metadataReads = cluster.Calls "Manifest.Get", cluster.Calls "Metadata.Get"

                let! materialized =
                    DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadatas
                        "materialize"
                        storagePoolId
                        repositoryId
                        authorizedScope
                        file.Manifest.ManifestAddress
                        blocks

                Assert.That(materialized |> Array.forall Option.isSome, Is.True)
                Assert.That(cluster.Calls "Manifest.Get" - manifestReads, Is.EqualTo 1, "Materialization reads the manifest record once")
                Assert.That(cluster.Calls "Metadata.Get" - metadataReads, Is.EqualTo blocks.Length)

                let! refused =
                    DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadatas
                        "materialize"
                        storagePoolId
                        otherRepositoryId
                        authorizedScope
                        file.Manifest.ManifestAddress
                        blocks

                Assert.That(refused |> Array.forall Option.isNone, Is.True, "Another repository is still refused")
            })

    /// Measures what one Finalize and one discovery at 256 key chunks cost in index calls, writes, and stored bytes. These
    /// are offline in-process point-operation counts and bytes, not Cosmos RU; see #1175.
    [<TestCase(4)>]
    [<TestCase(256)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.MeasureFinalizeAndDiscoveryCost(blockCount: int) =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile $"measured file of {blockCount}" blockCount
                let! actor = upload cluster file
                let! _ = handle actor (finalizeCommand file) "finalize"
                let onPath = cluster.Writes Manifest, cluster.Writes BlockWindows, cluster.Writes Posting

                let manifestBytes =
                    cluster.StoredBytes Manifest
                    |> Map.toSeq
                    |> Seq.sumBy snd

                do! adjustSavedManifests cluster file 1
                let! _ = cluster.DrainHints()

                let blockBytes =
                    cluster.StoredBytes BlockWindows
                    |> Map.toSeq
                    |> Seq.map snd
                    |> Seq.toArray

                let postingBytes =
                    cluster.StoredBytes Posting
                    |> Map.toSeq
                    |> Seq.map snd
                    |> Seq.toArray

                let postingReads, blockReads = cluster.Calls "Posting.Get", cluster.Calls "BlockWindows.Get"
                let! result = discover file
                let postingReads = cluster.Calls "Posting.Get" - postingReads
                let blockReads = cluster.Calls "BlockWindows.Get" - blockReads
                let (manifestWrites, blockWritesOnPath, postingWritesOnPath) = onPath

                TestContext.Out.WriteLine(
                    $"MEASURE (offline in-process point-operation counts, not Cosmos RU) Finalize N={blockCount}: before return {manifestWrites} manifest write ({manifestBytes} B), {blockWritesOnPath} block-window, {postingWritesOnPath} posting writes; "
                    + $"after return (finalize + save) {cluster.Writes BlockWindows} block-window writes, {cluster.Writes Posting} posting writes; "
                    + $"block-window record {Array.max blockBytes} B max, posting {Array.max postingBytes} B max"
                )

                TestContext.Out.WriteLine(
                    $"MEASURE (offline in-process point-operation counts, not Cosmos RU) Discovery at {result.AcceptedKeyChunkCount} key chunks: {postingReads} posting point reads ({Array.sum postingBytes} B), "
                    + $"{blockReads} block-window point reads ({Array.sum blockBytes} B); {result.CandidateContentBlocks.Length} candidates"
                )

                Assert.That(manifestWrites, Is.EqualTo 1)
                Assert.That(postingReads, Is.EqualTo(min blockCount 256))
                Assert.That(blockReads, Is.EqualTo(min blockCount 256))
            })

    /// Counts the dedupe index's application-level I/O for one upload at each size, operation by operation: point reads
    /// and writes of index records, one-way hints, and index grain calls (#1175). The table it prints is offline in-process
    /// point-operation counts, not Cosmos RU. Before discovery every index grain is
    /// deactivated, so each grain call discovery makes also pays its record's point read, the cold worst case.
    ///
    /// The harness has no Cosmos client, so it can't count queries or request units. Queries are covered by
    /// `SourceScanFindsNoQueryOnAnyPathThatNamesTheIndex`, and `MeasureDedupeIndexRequestUnits` measures request units
    /// in a hosted run. It also doesn't count the ContentBlockMetadata reads upkeep makes, which are grain calls to
    /// another record kind; the `Metadata.Get` column counts those calls.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.MeasureIndexIoByUploadSize() =
        task {
            let rows = ResizeArray<string>()

            let printRow (row: string) =
                rows.Add row
                TestContext.Out.WriteLine row

            printRow "Offline in-process point-operation counts, not Cosmos RU, by upload size:"
            printRow ""

            printRow
                "| N blocks | Finalize: awaited index writes M/B/P | Finalize: index reads M/B/P | Finalize: hints queued | After Finalize: writes B/P | After Finalize: reads B/P | After Finalize: Metadata.Get | After Save: writes B/P | After Save: reads B/P | Discovery: key chunks / tokens / blocks named | Discovery: posting reads | Discovery: block-window reads | Discovery: writes | Largest item bytes M/B/P |"

            printRow "|---|---|---|---|---|---|---|---|---|---|---|---|---|---|"

            for blockCount in [ 1; 16; 256; 1024 ] do
                let cluster = DedupeIndexCluster(storagePoolId)

                do!
                    cluster.Run (fun () ->
                        task {
                            let file = distinctFile $"io by upload size {blockCount}" blockCount
                            let writes () = cluster.Writes Manifest, cluster.Writes BlockWindows, cluster.Writes Posting
                            let reads () = cluster.Reads Manifest, cluster.Reads BlockWindows, cluster.Reads Posting
                            let! actor = upload cluster file

                            Assert.That(writes (), Is.EqualTo((0, 0, 0)), "Uploading blocks writes no index record")
                            Assert.That(reads (), Is.EqualTo((0, 0, 0)), "Uploading blocks reads no index record")

                            let metadataCalls () =
                                [|
                                    "Get"
                                    "Exists"
                                    "GetEvents"
                                    "GetRangePresence"
                                    "MergePhysicalRanges"
                                    "MergeAndReleaseUploadHold"
                                    "ReleaseCompletedUploadHold"
                                |]
                                |> Array.map (fun name -> name, cluster.Calls $"Metadata.{name}")

                            let metadataBefore = metadataCalls ()
                            let! _ = handle actor (finalizeCommand file) "finalize"

                            let finalizeMetadata =
                                Array.map2 (fun (name, after) (_, before) -> name, after - before) (metadataCalls ()) metadataBefore
                                |> Map.ofArray

                            let blockWrites =
                                file.Blocks
                                |> Array.sumBy (fun block -> (cluster.BlockDocument block.Address).Writes)

                            let reminders = cluster.Calls "Reminder.Create"

                            TestContext.Progress.WriteLine(
                                $"Upload {blockCount} blocks: {blockWrites} metadata writes and {reminders} Reminder writes through completion"
                            )

                            Assert.That(blockWrites, Is.EqualTo(2 * blockCount), "Each block needs one acquisition and one combined merge and release")
                            Assert.That(reminders, Is.EqualTo 2, "Only Start and retention schedule a Reminder")
                            Assert.That(finalizeMetadata["ReleaseCompletedUploadHold"], Is.Zero, "Successful merges require no extra grain round trip")

                            let finalizeWrites = writes ()
                            let finalizeReads = reads ()
                            let finalizeHints = cluster.PendingHints
                            let metadataReads = cluster.Calls "Metadata.Get"

                            let! _ = drainWithin cluster 8
                            let (_, finalizedBlockWrites, finalizedPostingWrites) = writes ()
                            let (_, finalizedBlockReads, finalizedPostingReads) = reads ()
                            let upkeepMetadataReads = cluster.Calls "Metadata.Get" - metadataReads

                            do! adjustSavedManifests cluster file 1
                            let! _ = drainWithin cluster 8
                            let (_, savedBlockWrites, savedPostingWrites) = writes ()
                            let (_, savedBlockReads, savedPostingReads) = reads ()

                            let accepted = DedupeIndex.acceptedKeyChunkAddresses (keyChunks file)
                            let acceptedSet = HashSet<string>(accepted)

                            let tokens =
                                accepted
                                |> Array.map (DedupeIndex.protectedChunkToken storagePoolId)
                                |> Array.distinct

                            let blocksNamed =
                                file.Blocks
                                |> Array.filter (fun block ->
                                    block.Chunks
                                    |> Array.exists (fun chunk -> acceptedSet.Contains chunk.Address))
                                |> Array.map (fun block -> block.Address)
                                |> Array.distinct

                            cluster.DeactivateIndexGrains()
                            let writesBefore, readsBefore = writes (), reads ()
                            let postingCalls, blockCalls = cluster.Calls "Posting.Get", cluster.Calls "BlockWindows.Get"
                            let! result = discover file
                            let (manifestReadsAfter, blockReadsAfter, postingReadsAfter) = reads ()
                            let (manifestReadsBefore, blockReadsBefore, postingReadsBefore) = readsBefore
                            let postingGets = cluster.Calls "Posting.Get" - postingCalls
                            let blockGets = cluster.Calls "BlockWindows.Get" - blockCalls
                            let discoveryWrites = writes () <> writesBefore

                            let largest kind =
                                cluster.StoredBytes kind
                                |> Map.toSeq
                                |> Seq.map snd
                                |> Seq.max

                            let (fm, fb, fp) = finalizeWrites
                            let (frm, frb, frp) = finalizeReads

                            printRow (
                                $"| {blockCount} | {fm}/{fb}/{fp} | {frm}/{frb}/{frp} | {finalizeHints} | {finalizedBlockWrites - fb}/{finalizedPostingWrites - fp} "
                                + $"| {finalizedBlockReads - frb}/{finalizedPostingReads - frp} | {upkeepMetadataReads} "
                                + $"| {savedBlockWrites - finalizedBlockWrites}/{savedPostingWrites - finalizedPostingWrites} "
                                + $"| {savedBlockReads - finalizedBlockReads}/{savedPostingReads - finalizedPostingReads} "
                                + $"| {accepted.Length} / {tokens.Length} / {blocksNamed.Length} | {postingGets} ({postingReadsAfter - postingReadsBefore} point) "
                                + $"| {blockGets} ({blockReadsAfter - blockReadsBefore} point) | {(if discoveryWrites then 1 else 0)} "
                                + $"| {largest Manifest}/{largest BlockWindows}/{largest Posting} |"
                            )

                            // Finalize: one awaited index write and one point read, the manifest record's; the rest waits in
                            // one metadata hint and one index hint per block.
                            Assert.That(finalizeWrites, Is.EqualTo((1, 0, 0)), "Finalize awaits one manifest write and no other index write")
                            Assert.That(finalizeReads, Is.EqualTo((1, 0, 0)), "Finalize reads only the manifest record")
                            Assert.That(finalizeHints, Is.EqualTo(2 * blockCount))

                            // Finalize's authoritative ContentBlockMetadata work, unchanged by the keyed index: two Get calls
                            // and one merge per new block, and no other metadata read.
                            Assert.That(finalizeMetadata["Get"], Is.EqualTo(2 * blockCount), "ContentBlockMetadata.Get calls per Finalize")

                            Assert.That(
                                finalizeMetadata["MergePhysicalRanges"]
                                + finalizeMetadata["MergeAndReleaseUploadHold"],
                                Is.EqualTo blockCount,
                                "ContentBlockMetadata merges per Finalize"
                            )

                            Assert.That(
                                finalizeMetadata["Exists"]
                                + finalizeMetadata["GetEvents"]
                                + finalizeMetadata["GetRangePresence"],
                                Is.Zero,
                                "No other ContentBlockMetadata read per Finalize"
                            )

                            // Upkeep after Finalize: one block-window read and write per block, no posting.
                            Assert.That(finalizedBlockWrites - fb, Is.EqualTo blockCount)
                            Assert.That(finalizedBlockReads - frb, Is.EqualTo blockCount)
                            Assert.That(finalizedPostingWrites - fp, Is.Zero)
                            Assert.That(finalizedPostingReads - frp, Is.Zero)

                            // Upkeep after Save: two block-window writes per block that gains a window (the record holds the
                            // window before any posting names it, then holds it as posted) and one posting read and write per
                            // chunk. Upkeep here finishes before Save, so the block-window total is 3N; when Save comes first,
                            // the index-time write and the first of these coalesce and the total is 2N.
                            Assert.That(savedBlockWrites - finalizedBlockWrites, Is.EqualTo(2 * blockCount))
                            Assert.That(savedBlockReads - finalizedBlockReads, Is.Zero)
                            Assert.That(savedPostingWrites - finalizedPostingWrites, Is.EqualTo blockCount)
                            Assert.That(savedPostingReads - finalizedPostingReads, Is.EqualTo blockCount)

                            // Discovery: bounded by distinct tokens and the distinct blocks their postings name, and no
                            // more than MaxDiscoveryKeyChunkAddresses of either here, where each block has one chunk.
                            Assert.That(accepted.Length, Is.EqualTo(min blockCount Parameters.Storage.MaxDiscoveryKeyChunkAddresses))
                            Assert.That(postingGets, Is.EqualTo tokens.Length)
                            Assert.That(blockGets, Is.EqualTo blocksNamed.Length)
                            Assert.That(postingReadsAfter - postingReadsBefore, Is.EqualTo tokens.Length)
                            Assert.That(blockReadsAfter - blockReadsBefore, Is.EqualTo blocksNamed.Length)
                            Assert.That(manifestReadsAfter - manifestReadsBefore, Is.Zero)
                            Assert.That(discoveryWrites, Is.False, "Discovery of live windows writes nothing")
                            Assert.That(result.CandidateContentBlocks, Is.Not.Empty)

                            // Item size: every index record stays far under Cosmos' 2 MB item limit.
                            Assert.That(largest Manifest, Is.LessThan(2L * 1024L * 1024L))
                            Assert.That(largest BlockWindows, Is.LessThan 2048L)
                            Assert.That(largest Posting, Is.LessThan 4096L)
                        })

            Assert.That(rows, Has.Count.EqualTo 8)
        }

    /// A chunk that many blocks share keeps one posting with at most MaxPostingReferences references, so the posting
    /// stops growing once it is full. Discovery of that chunk reads one posting and at most that many block-window records.
    /// The table it prints is offline in-process point-operation counts and bytes, not Cosmos RU.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.MeasurePostingFanOut() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let sharedChunk = segment "the chunk every block shares" 0

                let sharedChunkAddress =
                    (fileOf [| sharedChunk |]).Blocks[0].Chunks[0]
                        .Address

                let sharedToken = DedupeIndex.protectedChunkToken storagePoolId sharedChunkAddress
                let postingKey = DedupeIndex.tokenPostingKey storagePoolId sharedToken
                let measured = ResizeArray<int * int * int64>()
                let blockCount = 32

                for index in 1..blockCount do
                    let file =
                        chunkedFileOf [| [|
                                             sharedChunk
                                             segment "own chunk" index
                                         |] |]

                    Assert.That(file.Blocks[0].Chunks[0].Address, Is.EqualTo sharedChunkAddress)
                    let! actor = upload cluster file
                    let! _ = handle actor (finalizeCommand file) $"finalize-{index}"
                    do! adjustSavedManifests cluster file 1
                    let! _ = drainWithin cluster 8

                    let references = (cluster.PostingReferences sharedToken).Length
                    measured.Add((index, references, (cluster.StoredBytes Posting)[postingKey]))
                    Assert.That(references, Is.LessThanOrEqualTo DedupeIndex.MaxPostingReferences)

                TestContext.Out.WriteLine "Offline in-process point-operation counts and bytes, not Cosmos RU, for posting fan-out:"
                TestContext.Out.WriteLine ""
                TestContext.Out.WriteLine "| Blocks sharing the chunk | References in its posting | Posting bytes |"
                TestContext.Out.WriteLine "|---|---|---|"

                for (blocks, references, bytes) in measured do
                    if List.contains blocks [ 1; 2; 4; 8; 9; 16; 32 ] then
                        TestContext.Out.WriteLine $"| {blocks} | {references} | {bytes} |"

                let (_, fullReferences, fullBytes) = measured[DedupeIndex.MaxPostingReferences - 1]
                Assert.That(fullReferences, Is.EqualTo DedupeIndex.MaxPostingReferences)

                for (_, references, bytes) in
                    measured
                    |> Seq.skip DedupeIndex.MaxPostingReferences do
                    Assert.That(references, Is.EqualTo DedupeIndex.MaxPostingReferences)
                    Assert.That(abs (bytes - fullBytes), Is.LessThanOrEqualTo 8L, "A full posting stays the same size")

                cluster.DeactivateIndexGrains()
                let postingCalls, blockCalls = cluster.Calls "Posting.Get", cluster.Calls "BlockWindows.Get"
                let readsBefore = cluster.Reads Posting, cluster.Reads BlockWindows
                let! result = DedupeIndexActor.discover "discover" storagePoolId [| sharedChunkAddress |]
                let postingGets = cluster.Calls "Posting.Get" - postingCalls
                let blockGets = cluster.Calls "BlockWindows.Get" - blockCalls
                let (postingReadsBefore, blockReadsBefore) = readsBefore

                TestContext.Out.WriteLine(
                    $"Offline in-process point-operation counts, not Cosmos RU. Discovery of the shared chunk: {postingGets} posting reads ({cluster.Reads Posting - postingReadsBefore} point), "
                    + $"{blockGets} block-window reads ({cluster.Reads BlockWindows - blockReadsBefore} point), {result.CandidateContentBlocks.Length} candidates"
                )

                Assert.That(postingGets, Is.EqualTo 1)
                Assert.That(blockGets, Is.LessThanOrEqualTo DedupeIndex.MaxPostingReferences)
                Assert.That(cluster.Reads Posting - postingReadsBefore, Is.EqualTo 1)
                Assert.That(cluster.Reads BlockWindows - blockReadsBefore, Is.EqualTo blockGets)
                Assert.That(result.CandidateContentBlocks, Is.Not.Empty)
            })

    /// The hosted measurement reads a stored posting's references only at `State.References` of its Cosmos grain
    /// document. A stray `References` array elsewhere doesn't count, and a missing or mistyped array fails instead of
    /// reading as zero. Every posting must hold 1 to MaxPostingReferences references, and exactly the expected count when
    /// the input fixes it.
    [<Test>]
    member _.PostingReferenceCountReadsOnlyStateReferences() =
        let reference index : DedupeIndex.DedupePostingReference =
            {
                ContentBlockAddress = ContentAddress.computeBlake3Hex (BitConverter.GetBytes(index: int))
                OrdinalStart = 0
                OrdinalCount = 1
                MetadataVersion = 1L
            }

        let stored count =
            ActorTestHarness.toCosmosGrainDocument ({ References = Array.init count reference }: DedupeIndex.DedupeTokenPostingState)
            |> Text.Json.Nodes.JsonNode.Parse

        let parse (json: string) = Text.Json.Nodes.JsonNode.Parse json
        let count = Measurement.DedupeIndexMeasurement.postingReferenceCount
        let check = Measurement.DedupeIndexMeasurement.checkPostingReferences DedupeIndex.MaxPostingReferences (Some 1)

        Assert.That(count (stored 3), Is.EqualTo(Ok 3: Result<int, string>), "A stored posting's references are read from State.References")
        Assert.That(count (stored 0), Is.EqualTo(Ok 0: Result<int, string>))

        let stray = parse """{"id":"posting","References":[1,2,3],"State":{"Other":{"References":[1]}}}"""
        Assert.That(Result.isError (count stray), Is.True, "A References array outside State.References is not counted")
        Assert.That(Result.isError (count (parse """{"State":{"References":{"Count":1}}}""")), Is.True, "A mistyped State.References fails")
        Assert.That(Result.isError (count (parse """{"References":[1]}""")), Is.True, "An item with no State fails")

        Assert.That(
            check [| "one", stored 1
                     "another", stored 1 |],
            Is.EqualTo(Ok 1: Result<int, string list>)
        )

        Assert.That(
            Result.isError (
                check [| "one", stored 1
                         "stray", stray |]
            ),
            Is.True,
            "One unreadable posting fails the check"
        )

        Assert.That(Result.isError (check [| "empty", stored 0 |]), Is.True, "A posting with no references fails")
        Assert.That(Result.isError (check [| "three", stored 3 |]), Is.True, "Distinct-token input expects exactly one reference")
        Assert.That(Result.isError (check Array.empty), Is.True, "No postings read fails")

        Assert.That(
            Result.isError (Measurement.DedupeIndexMeasurement.checkPostingReferences DedupeIndex.MaxPostingReferences None [| "full", stored 9 |]),
            Is.True,
            "More than MaxPostingReferences fails"
        )

        Assert.That(
            Measurement.DedupeIndexMeasurement.checkPostingReferences DedupeIndex.MaxPostingReferences None [| "full", stored 8 |],
            Is.EqualTo(Ok 8: Result<int, string list>)
        )

    /// The hosted measurement's polls stop at their deadline even while one check would run past it: the deadline's
    /// token reaches every check and every delay between checks, and the await on each check stops at the deadline even
    /// when the check ignores its token. A check that returns true only after the deadline counts as a timeout.
    [<Test>]
    member _.PollingStopsAtItsDeadlineEvenDuringASlowCheck() =
        task {
            let poll = Measurement.DedupeIndexMeasurement.pollUntilAsync
            let stopwatch = Diagnostics.Stopwatch.StartNew()

            let! slowCheckHeld =
                poll (TimeSpan.FromMilliseconds(300.0)) (fun cancellationToken ->
                    task {
                        do! Task.Delay(TimeSpan.FromSeconds(20.0), cancellationToken)
                        return true
                    })

            Assert.That(slowCheckHeld, Is.False, "A check cut off by the deadline does not count as done")
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5.0)), "A 20 s check stops at a 300 ms deadline")

            let checks = ref 0
            stopwatch.Restart()

            let! neverHeld =
                poll (TimeSpan.FromMilliseconds(600.0)) (fun _ ->
                    checks.Value <- checks.Value + 1
                    Task.FromResult false)

            Assert.That(neverHeld, Is.False)
            Assert.That(checks.Value, Is.GreaterThanOrEqualTo 2, "It polls more than once before the deadline")
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5.0)))

            let soonChecks = ref 0

            let! soonHeld =
                poll (TimeSpan.FromSeconds(10.0)) (fun _ ->
                    soonChecks.Value <- soonChecks.Value + 1
                    Task.FromResult(soonChecks.Value >= 3))

            Assert.That(soonHeld, Is.True)
            Assert.That(soonChecks.Value, Is.EqualTo 3)

            // A check that ignores its token, as a Cosmos client awaiting its own initialization can, and answers true
            // after the deadline.
            stopwatch.Restart()

            let! ignoringCheckHeld =
                poll (TimeSpan.FromMilliseconds(300.0)) (fun _ ->
                    task {
                        do! Task.Delay(TimeSpan.FromSeconds(3.0))
                        return true
                    })

            Assert.That(ignoringCheckHeld, Is.False, "A true that arrives after the deadline is a timeout")
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2.0)), "The await stops at the deadline, not when the check ends")

            // A check that sees its token cancel, swallows that, and answers true.
            let! swallowingCheckHeld =
                poll (TimeSpan.FromMilliseconds(300.0)) (fun cancellationToken ->
                    task {
                        try
                            do! Task.Delay(TimeSpan.FromSeconds(20.0), cancellationToken)
                        with
                        | :? OperationCanceledException -> ()

                        return true
                    })

            Assert.That(swallowingCheckHeld, Is.False, "A true returned after cancellation is a timeout")

            // A deadline already spent, as the posting wait has when the manifest wait used its 120 s: the check
            // completes at once with true, but after the deadline, so it is a timeout.
            let! spentDeadlineHeld = poll TimeSpan.Zero (fun _ -> Task.FromResult true)
            Assert.That(spentDeadlineHeld, Is.False, "A check that completes after a spent deadline is a timeout")
        }

    /// A poll accepts a check's result only if the budget has not passed by the monotonic clock, even while the deadline's
    /// timer has not fired, as a late timer would leave it, and starts no check once the budget has passed. The injected
    /// clock's deadline timer never fires and its delays fire at once, so every case is decided by the clock and by how
    /// many checks started, never by wall time.
    [<Test>]
    member _.PollingRejectsAResultThatArrivesAfterTheBudgetBeforeTheTimerFires() =
        task {
            let poll = Measurement.DedupeIndexMeasurement.pollUntilWithinAsync
            let budget = TimeSpan.FromSeconds(30.0)

            /// Polls a fresh clock, set up by `prepare`, with `answer`, and returns the result and how many checks started.
            let run (prepare: ManualTimestampClock -> unit) (answer: ManualTimestampClock -> int -> bool) =
                task {
                    let clock = ManualTimestampClock()
                    let startedAt = clock.GetTimestamp()
                    prepare clock
                    let checks = ref 0

                    let! held =
                        poll clock startedAt budget (fun _ ->
                            checks.Value <- checks.Value + 1
                            Task.FromResult(answer clock checks.Value))

                    return held, checks.Value
                }

            let! lateHeld, lateChecks =
                run ignore (fun clock _ ->
                    clock.Advance(TimeSpan.FromSeconds(31.0))
                    true)

            Assert.That(lateHeld, Is.False, "A true accepted after the budget by the monotonic clock is a timeout")
            Assert.That(lateChecks, Is.EqualTo 1)

            let! inTimeHeld, inTimeChecks =
                run ignore (fun clock _ ->
                    clock.Advance(TimeSpan.FromSeconds(29.0))
                    true)

            Assert.That(inTimeHeld, Is.True, "A true accepted within the budget holds")
            Assert.That(inTimeChecks, Is.EqualTo 1)

            let! expiredHeld, expiredChecks =
                run ignore (fun clock _ ->
                    clock.Advance(TimeSpan.FromSeconds(31.0))
                    false)

            Assert.That(expiredHeld, Is.False)
            Assert.That(expiredChecks, Is.EqualTo 1, "Polling stops once the budget has passed")

            let! retryHeld, retryChecks = run ignore (fun _ check -> check >= 3)
            Assert.That(retryHeld, Is.True, "Checks retry after each delay while the budget lasts")
            Assert.That(retryChecks, Is.EqualTo 3)

            let! pausedHeld, pausedChecks = run (fun clock -> clock.PauseDuringDelay <- TimeSpan.FromSeconds(31.0)) (fun _ check -> check >= 2)

            Assert.That(pausedHeld, Is.False, "A budget spent during the delay admits no result")
            Assert.That(pausedChecks, Is.EqualTo 1, "No check starts after the budget passes during a delay")

            let! spentHeld, spentChecks = run (fun clock -> clock.Advance(TimeSpan.FromSeconds(31.0))) (fun _ _ -> true)
            Assert.That(spentHeld, Is.False, "A budget spent before polling starts admits no result")
            Assert.That(spentChecks, Is.Zero, "No check starts when the budget is already spent")
        }

    /// Measures the stored size of one manifest record as its block list and scope list grow, as the Cosmos grain
    /// document grain storage writes. The block list is stored once, so only scopes add per-scope bytes.
    [<Test>]
    member _.MeasureManifestRecordSizeByBlocksAndScopes() =
        let record blockCount scopeCount (scopeLength: int) : DedupeIndex.DedupeManifestRecord =
            {
                StoragePoolId = storagePoolId
                RepositoryId = repositoryId
                AuthorizedScopes =
                    Array.init scopeCount (fun index ->
                        let name = $"/src/{index:D4}-"
                        RelativePath(name + String('p', scopeLength - name.Length)))
                ManifestAddress = ContentAddress.computeBlake3Hex (Text.Encoding.UTF8.GetBytes "measured manifest")
                ContentBlockAddresses = Array.init blockCount (fun index -> ContentAddress.computeBlake3Hex (BitConverter.GetBytes index))
            }

        let bytes blockCount scopeCount scopeLength =
            ActorTestHarness.toCosmosGrainDocument (record blockCount scopeCount scopeLength)
            |> Text.Encoding.UTF8.GetByteCount
            |> int64

        let sizes =
            [
                for blockCount in [ 1; 4; 256; 4096 ] do
                    for scopeCount in [ 1; 2; 10 ] do
                        let size = bytes blockCount scopeCount 20
                        TestContext.Out.WriteLine($"MEASURE manifest record N={blockCount} S={scopeCount} (20-char scopes): {size} B")
                        (blockCount, scopeCount), size
            ]
            |> Map.ofList

        let perBlock = float (bytes 4097 1 20 - bytes 1 1 20) / 4096.0
        let perShortScope = bytes 1 11 20 - bytes 1 10 20
        let perLongScope = bytes 1 11 512 - bytes 1 10 512
        let fixedBytes = bytes 0 0 20
        let documentLimit = 2L * 1024L * 1024L

        TestContext.Out.WriteLine(
            $"MEASURE manifest record: {fixedBytes} B fixed, {perBlock:F2} B per block address, {perShortScope} B per 20-char scope, {perLongScope} B per 512-char scope"
        )

        TestContext.Out.WriteLine(
            $"MEASURE about 2 MB ({documentLimit} B) is reached at N={(documentLimit - fixedBytes - perShortScope)
                                                                      / int64 perBlock} blocks with one 20-char scope; "
            + $"at N=4096 after {(documentLimit - bytes 4096 0 20) / perShortScope} 20-char or {(documentLimit - bytes 4096 0 512) / perLongScope} 512-char scopes"
        )

        for blockCount in [ 1; 4; 256; 4096 ] do
            Assert.That(sizes[(blockCount, 2)] - sizes[(blockCount, 1)], Is.EqualTo perShortScope, "A scope costs the same at any block count")

        Assert.That(sizes[(4096, 10)], Is.LessThan documentLimit)

    /// Per-scope manifest records are dropped, not migrated, as the singleton was: each sits at its old key, which ends in
    /// a scope hash the record key no longer has, so nothing reads it; and its shape does not load as a record.
    [<Test>]
    member _.PerScopeRecordsAreNeitherReadNorLoaded() =
        let file = distinctFile "per-scope shape" 2

        let registration: DedupeIndex.DedupeManifestRecord =
            {
                StoragePoolId = storagePoolId
                RepositoryId = repositoryId
                AuthorizedScopes = [| RelativePath authorizedScope |]
                ManifestAddress = file.Manifest.ManifestAddress
                ContentBlockAddresses =
                    file.Blocks
                    |> Array.map (fun block -> block.Address)
            }

        let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId file.Manifest.ManifestAddress

        let perScopeKey =
            let scopeHash = Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes authorizedScope)
            $"{key}|{Convert.ToHexString(scopeHash).ToLowerInvariant()}"

        Assert.That(key, Is.EqualTo($"{storagePoolId}|{repositoryId:N}|{file.Manifest.ManifestAddress}"))
        Assert.That(perScopeKey, Is.Not.EqualTo key)

        let current = ActorTestHarness.toCosmosGrainDocument registration
        let scopes = $"\"AuthorizedScopes\":[\"{authorizedScope}\"]"
        Assert.That(current, Does.Contain scopes)
        let perScopeShape = current.Replace(scopes, $"\"AuthorizedScope\":\"{authorizedScope}\"")

        Assert.That(
            (fun () ->
                ActorTestHarness.fromCosmosGrainDocument<DedupeIndex.DedupeManifestRecord> perScopeShape
                |> ignore),
            Throws.InstanceOf<Text.Json.JsonException>()
        )
