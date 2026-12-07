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
    let metadataGrains = Dictionary<string, IContentBlockMetadataActor>()
    let metadataProxies = Dictionary<string, IContentBlockMetadataActor>()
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

    let reminder =
        ActorTestHarness.dispatchProxy<IGatedReminderActor> (fun methodInfo _ ->
            match methodInfo.Name with
            | "get_GrainContext" ->
                ActorTestHarness.dispatchProxy<IGrainContext> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "get_GrainId" -> box (GrainId.Create("reminder", "dedupe-index-cluster"))
                    | name -> failwith $"Unexpected reminder context call {name}.")
                |> box
            | "Create" -> box Task.CompletedTask
            | name -> failwith $"Unexpected reminder call {name}.")

    /// A stored grain document for one record, kept as the Cosmos grain document JSON grain storage writes.
    let storedDocument (kind: DedupeRecordKind) (key: string) (createEmpty: unit -> 'T) : StoredGrainDocument<'T> =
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

        documents[(kind, key)] <- box document
        document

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

    /// Replaces a block's block-window grain with a fresh activation over its stored record, as a silo restart would.
    member this.RestartBlockWindows(contentBlockAddress: ContentBlockAddress) =
        let key = DedupeIndex.blockWindowsKey storagePoolId contentBlockAddress
        let document = this.BlockWindowsDocument contentBlockAddress
        let grain = DedupeIndexActor.DedupeBlockWindowsActor(document.Activate())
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
    member private this.CountedProxy<'T> (interfaceName: string) (target: unit -> obj) =
        ActorTestHarness.dispatchProxy<'T> (fun methodInfo arguments ->
            let name = $"{interfaceName}.{methodInfo.Name}"
            count name

            let call () =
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
                    let events =
                        StoredGrainDocument<List<ContentBlockMetadataEvent>>(
                            (fun events -> box (events.ToArray())),
                            (fun stored -> List<ContentBlockMetadataEvent>(unbox<ContentBlockMetadataEvent array> stored)),
                            (fun () -> List<ContentBlockMetadataEvent>())
                        )

                    let grain = Grace.Actors.ContentBlockMetadata.ContentBlockMetadataActor(events.Activate())
                    activate grain "contentblockmetadata" key
                    metadataGrains[key] <- grain :> IContentBlockMetadataActor
                    box (this.CountedProxy<IContentBlockMetadataActor> "Metadata" (fun () -> box metadataGrains[key]))
                elif grainInterface = typeof<IDedupeManifestActor> then
                    let document = storedDocument Manifest key (fun () -> Unchecked.defaultof<DedupeIndex.DedupeManifestRecord>)

                    // A deactivated manifest grain is replaced by a fresh activation over its stored record, which is
                    // what the next call reaches, as Orleans does after `DeactivateOnIdle`.
                    let rec start () =
                        let grain = DedupeIndexActor.DedupeManifestActor(document.Activate())

                        ActorTestHarness.attachGrain grain (GrainId.Create("dedupemanifest", key)) factory (fun () ->
                            deactivations.Add key
                            start ())

                        (grain.OnActivateAsync CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()

                        manifestGrains[key] <- grain :> IDedupeManifestActor

                    start ()
                    box (this.CountedProxy<IDedupeManifestActor> "Manifest" (fun () -> box manifestGrains[key]))
                elif grainInterface = typeof<IDedupeBlockWindowsActor> then
                    let document = storedDocument BlockWindows key (fun () -> DedupeIndex.DedupeBlockWindowsState.Empty)
                    let grain = DedupeIndexActor.DedupeBlockWindowsActor(document.Activate())
                    grain.ScheduleRetry <- Some(fun _ -> retries.Add key)
                    activate grain "dedupeblockwindows" key
                    blockGrains[key] <- grain

                    box (this.CountedProxy<IDedupeBlockWindowsActor> "BlockWindows" (fun () -> box blockGrains[key]))
                elif grainInterface = typeof<IDedupeTokenPostingActor> then
                    let document = storedDocument Posting key (fun () -> DedupeIndex.DedupeTokenPostingState.Empty)
                    let grain = DedupeIndexActor.DedupeTokenPostingActor(document.Activate())
                    activate grain "dedupetokenposting" key
                    postingGrains[key] <- grain :> IDedupeTokenPostingActor
                    box (this.CountedProxy<IDedupeTokenPostingActor> "Posting" (fun () -> box postingGrains[key]))
                elif grainInterface = typeof<IReminderActor> then
                    box reminder
                else
                    failwith $"Unexpected grain {grainInterface.Name}."

            proxies[(grainInterface, key)] <- proxy
            proxy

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

    /// A file of `segments`, one content block per segment, as the SDK writes them.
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

    /// Starts an upload session for `file` under `repository` and `scope`.
    let startAs (cluster: DedupeIndexCluster) (repository: RepositoryId) (scope: string) (file: DedupeIndexFile) =
        task {
            let stored =
                StoredGrainDocument<List<UploadSessionEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)),
                    (fun () -> List<UploadSessionEvent>())
                )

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
                        SamplingPolicySnapshot = "sparse-key-v1"
                        OperationId = "start"
                        LibraryPreparation = None
                    }

            let! _ = handle actor start "start"
            return actor
        }

    /// Starts an upload session for `file` under `repository` and `scope`, and stores each of its blocks.
    let uploadAs (cluster: DedupeIndexCluster) (repository: RepositoryId) (scope: string) (file: DedupeIndexFile) =
        task {
            let! actor = startAs cluster repository scope file

            for index in 0 .. file.Blocks.Length - 1 do
                let block = file.Blocks[index]
                let manifestBlock = file.Manifest.Blocks[index]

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
                let! _ = handle actor confirm $"confirm-{index}"
                ()

            return actor
        }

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

    /// A lost metadata change leaves a block-window record behind its ContentBlockMetadata, so discovery serves a window
    /// at an older version and the claim is rejected as stale. The server already read the block's current metadata for
    /// the claim, so on the rejection it sends that to the block-window record one-way, with no read of its own; the next
    /// discovery serves the current version and its claim succeeds.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AStaleClaimRepairsTheWindowItWasServed() =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                let file = distinctFile "stale claim" 1
                let block = file.Blocks[0]
                let! _ = finalizeAndSave cluster file

                // A second save changes the block's metadata; its one-way metadata change is lost.
                do! adjustSavedManifests cluster file 1
                cluster.DropHints()

                let! current =
                    (cluster.MetadataGrain block.Address)
                        .Get "current"

                let current = current.Value
                let! served = discover file
                let staleCandidate = served.CandidateContentBlocks[0]
                Assert.That(staleCandidate.MetadataVersion, Is.LessThan current.MetadataVersion, "Discovery serves the window it last saw")

                let later = { file with SessionId = Guid.NewGuid() }
                let! session = startAs cluster repositoryId authorizedScope later

                /// Issues a discovery holding the candidate's hint and claims it as the server does: it reads the block's
                /// metadata, sends the claim, and on a rejection repairs what the claim proves stale.
                let issueAndClaim (candidate: Grace.Shared.Parameters.Storage.ContentBlockDiscoveryCandidate) (round: int) =
                    task {
                        let hint: ContentBlockReuseRangeHint =
                            {
                                StoragePoolId = candidate.StoragePoolId
                                ContentBlockAddress = candidate.ContentBlockAddress
                                OrdinalStart = candidate.OrdinalStart
                                OrdinalCount = candidate.OrdinalCount
                                MetadataVersion = candidate.MetadataVersion
                            }

                        let! _ =
                            handle
                                session
                                (UploadSessionCommand.IssueDedupeDiscovery
                                    {
                                        OperationId = $"discovery-{round}"
                                        ExpiresAt =
                                            SystemClock
                                                .Instance
                                                .GetCurrentInstant()
                                                .Plus(Duration.FromMinutes 10.0)
                                        MinimumReuseRunLength = 1
                                        Hints = [| hint |]
                                    })
                                $"discovery-{round}"

                        let! metadataNow =
                            (cluster.MetadataGrain candidate.ContentBlockAddress)
                                .Get "claim-read"

                        let reads =
                            cluster.Calls "Metadata.Get"
                            + cluster.Calls "BlockWindows.Get"

                        let windowWrites = cluster.Writes BlockWindows

                        let ranges: ClaimReuseRange array =
                            [|
                                { Hint = hint; Metadata = metadataNow.Value }
                            |]

                        let! error =
                            tryHandle
                                session
                                (UploadSessionCommand.ClaimReuseRanges
                                    { OperationId = $"claim-{round}"; DiscoveryOperationId = $"discovery-{round}"; Ranges = ranges })
                                $"claim-{round}"

                        Assert.That(cluster.PendingHints, Is.Zero, "The UploadSession sends nothing")

                        if error.IsSome then
                            do! DedupeIndexActor.repairStaleClaimedWindows $"claim-{round}" ranges

                        Assert.That(
                            cluster.Calls "Metadata.Get"
                            + cluster.Calls "BlockWindows.Get",
                            Is.EqualTo reads,
                            "The claim reads nothing more"
                        )

                        Assert.That(cluster.Writes BlockWindows, Is.EqualTo windowWrites, "The claim awaits no index write")
                        return error
                    }

                let! staleClaim = issueAndClaim staleCandidate 1
                Assert.That(staleClaim.Value, Does.Contain "stale reuse range hint rejected")
                Assert.That(cluster.PendingHints, Is.EqualTo 1, "One one-way metadata change per stale block")

                let metadataReads = cluster.Calls "Metadata.Get"
                let postingWrites = cluster.Writes Posting
                let! ran = cluster.DrainHints()
                Assert.That(ran, Is.EqualTo 1)
                Assert.That(cluster.Calls "Metadata.Get", Is.EqualTo metadataReads, "The repair reads no metadata")
                Assert.That(cluster.Writes Posting, Is.EqualTo postingWrites, "The window's postings stay valid")

                let! repaired =
                    (cluster.BlockWindowsGrain block.Address :> IDedupeBlockWindowsActor)
                        .Get "test-read"

                Assert.That(repaired.MetadataVersion, Is.EqualTo current.MetadataVersion)

                let! servedAgain = discover file
                let currentCandidate = servedAgain.CandidateContentBlocks[0]
                Assert.That(currentCandidate.MetadataVersion, Is.EqualTo current.MetadataVersion)

                let! claim = issueAndClaim currentCandidate 2
                Assert.That(claim, Is.EqualTo None, "The repaired window is claimable")
                Assert.That(cluster.PendingHints, Is.Zero, "A successful claim sends nothing")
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

    /// Measures what one Finalize and one discovery at 256 key chunks cost in index calls, writes, and stored bytes.
    /// Bytes stand in for RU until a hosted run measures RU; see #1175.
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
                    $"MEASURE Finalize N={blockCount}: before return {manifestWrites} manifest write ({manifestBytes} B), {blockWritesOnPath} block-window, {postingWritesOnPath} posting writes; "
                    + $"after return (finalize + save) {cluster.Writes BlockWindows} block-window writes, {cluster.Writes Posting} posting writes; "
                    + $"block-window record {Array.max blockBytes} B max, posting {Array.max postingBytes} B max"
                )

                TestContext.Out.WriteLine(
                    $"MEASURE Discovery at {result.AcceptedKeyChunkCount} key chunks: {postingReads} posting point reads ({Array.sum postingBytes} B), "
                    + $"{blockReads} block-window point reads ({Array.sum blockBytes} B); {result.CandidateContentBlocks.Length} candidates"
                )

                Assert.That(manifestWrites, Is.EqualTo 1)
                Assert.That(postingReads, Is.EqualTo(min blockCount 256))
                Assert.That(blockReads, Is.EqualTo(min blockCount 256))
            })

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
