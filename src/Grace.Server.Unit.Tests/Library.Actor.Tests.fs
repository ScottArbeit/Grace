namespace Grace.Server.Tests

open Grace.Actors
open Grace.Shared
open Grace.Shared.Validation
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.RepositoryContentCounter
open Grace.Types.UploadSession
open NodaTime
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans
open Orleans.Runtime
open Orleans.Storage
open System
open System.Collections.Generic
open System.Reflection
open System.Text
open System.Threading
open System.Threading.Tasks

/// Supplies the one real grain identity needed to invoke RepositoryLibraryActor methods in a focused harness.
type LibraryTestGrainContextProxy() =
    inherit DispatchProxy()

    member val GrainId = GrainId.Create(GrainType.Create("Grace.RepositoryLibraryActor"), GrainIdKeyExtensions.CreateGuidKey(Guid.Empty)) with get, set

    override this.Invoke(methodInfo, _arguments) =
        match methodInfo.Name with
        | "get_GrainId" -> box this.GrainId
        | _ when methodInfo.ReturnType = typeof<Void> -> null
        | _ when methodInfo.ReturnType.IsValueType -> Activator.CreateInstance(methodInfo.ReturnType)
        | _ -> null

/// Stores exact Library records so authorization ordering can be exercised through the real actor methods.
type LibraryReplayTestStorage() =
    let records = Dictionary<string, obj>(StringComparer.Ordinal)
    let mutable readCount = 0

    let storageKey (grainType: string) (grainId: GrainId) = $"{grainType}|{grainId}"

    member _.ReadCount = readCount

    member _.Store<'T>(grainType, recordKey, value: 'T) = records[storageKey grainType (GrainId.Create(grainType, recordKey))] <- box value

    interface IGrainStorage with
        member _.ReadStateAsync<'T>(grainType, grainId, state: IGrainState<'T>) =
            readCount <- readCount + 1

            match records.TryGetValue(storageKey grainType grainId) with
            | true, value ->
                state.State <- unbox<'T> value
                state.ETag <- "library-replay-test"
                state.RecordExists <- true
            | _ -> state.RecordExists <- false

            Task.CompletedTask

        member _.WriteStateAsync<'T>(_, _, _: IGrainState<'T>) =
            Task.FromException(InvalidOperationException("The authorization replay harness must not write Library records."))

        member _.ClearStateAsync<'T>(_, _, _: IGrainState<'T>) =
            Task.FromException(InvalidOperationException("The authorization replay harness must not clear Library records."))

/// Stores Library records in memory with ETags, so admission runs through the real actor without Cosmos. Any path that
/// needs a Cosmos query or an upload session fails here, which is how these tests prove a path doesn't take one.
type LibraryMemoryTestStorage() =
    let records = Dictionary<string, obj * string>(StringComparer.Ordinal)
    let mutable writeCount = 0
    let mutable failAtWrite = 0
    let mutable nextETag = 0
    let readCounts = Dictionary<string, int>(StringComparer.Ordinal)

    let storageKey (grainType: string) (grainId: GrainId) = $"{grainType}|{grainId}"

    /// Counts every write and clear the actor made.
    member _.WriteCount = writeCount

    /// Fails the actor's `n`th write from now before it lands, as a crash between two durable steps would. Later writes
    /// succeed.
    member _.FailWrite(n: int) = failAtWrite <- writeCount + n

    /// Reads back every stored record of one type, for assertions over the whole store.
    member _.All<'T>(grainType: string) =
        records
        |> Seq.filter (fun entry -> entry.Key.StartsWith(grainType + "|", StringComparison.Ordinal))
        |> Seq.map (fun entry -> unbox<'T> (fst entry.Value))
        |> Seq.toArray

    /// Counts the actor's reads of one record type.
    member _.ReadCount(grainType: string) =
        match readCounts.TryGetValue grainType with
        | true, count -> count
        | _ -> 0

    /// Seeds one record as if an earlier turn had written it.
    member _.Store<'T>(grainType, recordKey, value: 'T) =
        nextETag <- nextETag + 1
        records[storageKey grainType (GrainId.Create(grainType, recordKey))] <- (box value, $"etag-{nextETag}")

    /// Reads one record back for assertions.
    member _.TryGet<'T>(grainType, recordKey) =
        match records.TryGetValue(storageKey grainType (GrainId.Create(grainType, recordKey))) with
        | true, (value, _) -> Some(unbox<'T> value)
        | _ -> None

    interface IGrainStorage with
        member _.ReadStateAsync<'T>(grainType, grainId, state: IGrainState<'T>) =
            let count =
                match readCounts.TryGetValue grainType with
                | true, count -> count
                | _ -> 0

            readCounts[grainType] <- count + 1

            match records.TryGetValue(storageKey grainType grainId) with
            | true, (value, etag) ->
                state.State <- unbox<'T> value
                state.ETag <- etag
                state.RecordExists <- true
            | _ ->
                state.ETag <- null
                state.RecordExists <- false

            Task.CompletedTask

        member _.WriteStateAsync<'T>(grainType, grainId, state: IGrainState<'T>) =
            let key = storageKey grainType grainId

            let stored =
                match records.TryGetValue key with
                | true, (_, etag) -> etag
                | _ -> null

            if failAtWrite > 0 && writeCount + 1 = failAtWrite then
                failAtWrite <- 0
                Task.FromException(InvalidOperationException($"Simulated crash before the write of {key}."))
            elif stored <> state.ETag then
                Task.FromException(InvalidOperationException($"ETag mismatch for {key}."))
            else
                writeCount <- writeCount + 1
                nextETag <- nextETag + 1
                let etag = $"etag-{nextETag}"
                records[key] <- (box state.State, etag)
                state.ETag <- etag
                state.RecordExists <- true
                Task.CompletedTask

        member _.ClearStateAsync<'T>(grainType, grainId, _: IGrainState<'T>) =
            writeCount <- writeCount + 1

            records.Remove(storageKey grainType grainId)
            |> ignore

            Task.CompletedTask

/// A test grain: answers each call through `Answer`, and gives Orleans a grain context so `GetGrainId` works on it.
type LibraryTestGrainProxy() =
    inherit DispatchProxy()

    member val Answer: Func<MethodInfo, obj array, obj> = null with get, set

    override this.Invoke(methodInfo, arguments) =
        if methodInfo.Name = "get_GrainContext" then
            box (DispatchProxy.Create<IGrainContext, LibraryTestGrainContextProxy>())
        else
            this.Answer.Invoke(methodInfo, arguments)

/// The upload session grain a Library content change reads, as a test grain with a grain identity.
type ILibraryTestUploadSession =
    inherit Grace.Actors.Interfaces.IUploadSessionActor
    inherit IGrainBase

/// Answers the grains a Library content change calls, so a file's edit commits through the real actor without a silo:
/// its upload session, which returns the upload a test registered, and its manifest counter and contribution workflow,
/// which complete every contribution they're asked for.
type LibraryTestGrainFactory() =
    inherit DispatchProxy()

    /// Registered uploads, by the upload session grain's key.
    static member val Uploads = Collections.Concurrent.ConcurrentDictionary<Guid, UploadSessionDto>()

    /// The retained events for the isolated child process's unfinished upload.
    static member val UploadEvents: IReadOnlyList<UploadSessionEvent> = Array.empty with get, set

    /// Runs before each upload read with that read's grain key, so a story can let an upload's deadline pass between reads.
    static member val BeforeUploadRead: Guid -> unit = ignore with get, set

    /// Each workflow's last started contribution, by the workflow grain's key.
    static member val Workflows = Collections.Concurrent.ConcurrentDictionary<string, ManifestContributionWorkflowDto>()

    /// Registers an upload under the key the actor reads it by.
    static member Register(repositoryId: Guid, upload: UploadSessionDto) =
        let preimage = $"grace.upload-session.v1\n{repositoryId}\n{upload.UploadSessionId:N}"
        let hash = Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(preimage))
        LibraryTestGrainFactory.Uploads[ Guid(hash |> Array.take 16) ] <- upload

    /// The process's one test grain factory, installed as the actors' Orleans client on first use. An upload no test
    /// registered still fails, so a path that must not read one still can't. Only the #1144 child process installs it
    /// (see LibraryActorTests.RunFolderRestoreChild), because the actor context fixes this process's Azure settings.
    static member val Instance =
        lazy
            (let factory = DispatchProxy.Create<IGrainFactory, LibraryTestGrainFactory>()
             Grace.Actors.Context.setOrleansClient factory
             factory)

    override _.Invoke(methodInfo, arguments) =
        let grain (grainType: Type) (answer: MethodInfo -> obj array -> obj) =
            let proxy = DispatchProxy.Create(grainType, typeof<LibraryTestGrainProxy>)
            (proxy :?> LibraryTestGrainProxy).Answer <- Func<MethodInfo, obj array, obj>(answer)
            proxy

        let counterResult () =
            let decision =
                {
                    Counter = { RepositoryContentCounterDto.Default with Revision = 1L }
                    OperationId = "library-test"
                    Events = []
                    Intents = []
                    WasIdempotentReplay = false
                    Message = String.Empty
                }

            box (Task.FromResult<GraceResult<RepositoryContentCounterDecision>>(Ok(GraceReturnValue.Create decision "library-test")))

        let requested = methodInfo.GetGenericArguments()[0]

        if requested = typeof<Grace.Actors.Interfaces.IUploadSessionActor> then
            let key = arguments[0] :?> Guid

            grain typeof<ILibraryTestUploadSession> (fun call _ ->
                match call.Name with
                | "Get" ->
                    LibraryTestGrainFactory.BeforeUploadRead key
                    box (Task.FromResult(LibraryTestGrainFactory.Uploads[key]))
                | "GetEvents" -> box (Task.FromResult LibraryTestGrainFactory.UploadEvents)
                | name -> invalidOp $"The test upload session doesn't answer {name}.")
        elif requested = typeof<Grace.Actors.Interfaces.IRepositoryContentCounterActor> then
            grain typeof<Grace.Actors.Interfaces.IRepositoryContentCounterActor> (fun call _ ->
                match call.Name with
                | "AddTrackedReference"
                | "CompleteTrackedReference" -> counterResult ()
                | "Get" -> box (Task.FromResult { RepositoryContentCounterDto.Default with Revision = 1L })
                | name -> invalidOp $"The test manifest counter doesn't answer {name}.")
        elif requested = typeof<Grace.Actors.Interfaces.IManifestContributionWorkflowActor> then
            let key = arguments[0] :?> string

            grain typeof<Grace.Actors.Interfaces.IManifestContributionWorkflowActor> (fun call values ->
                match call.Name with
                | "Get" -> box (Task.FromResult(LibraryTestGrainFactory.Workflows.GetValueOrDefault(key, ManifestContributionWorkflowDto.Default)))
                | "Start" ->
                    let operationId = values[0] :?> string
                    let repositoryId = values[1] :?> Guid
                    let pool = values[2] :?> StoragePoolId
                    let address = values[3] :?> ManifestAddress
                    let ranges = values[5] :?> ManifestContributionWorkflowRange array

                    LibraryTestGrainFactory.Workflows[ key ] <-
                        { ManifestContributionWorkflowDto.Default with
                            RepositoryId = repositoryId
                            StoragePoolId = pool
                            ManifestAddress = address
                            Direction = (values[4] :?> ManifestContributionDirection)
                            Ranges = ranges
                            CompletedRanges =
                                ranges
                                |> Array.map (fun range ->
                                    { OperationId = operationId; RepositoryId = repositoryId; StoragePoolId = pool; ManifestAddress = address; Range = range })
                            LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
                            StartOperationId = Some operationId
                            CounterRevision = (values[6] :?> int64)
                        }

                    box (
                        Task.FromResult<GraceResult<ManifestContributionWorkflowDecision>>(
                            Ok(GraceReturnValue.Create Unchecked.defaultof<ManifestContributionWorkflowDecision> "library-test")
                        )
                    )
                | name -> invalidOp $"The test contribution workflow doesn't answer {name}.")
        else
            invalidOp $"The Library test grain factory doesn't provide {requested.Name}."

/// Verifies deterministic Library decisions, tokens, and stored-result replay.
[<Parallelizable(ParallelScope.All)>]
type LibraryActorTests() =

    let repositoryId = Guid.Parse("a819b112-d97c-4813-b647-a02686a0eb33")
    let operationId = Guid.Parse("6aa16ee4-8df0-4aa0-a463-389e36f8e119")
    let itemId = Guid.Parse("06596842-c919-4437-951f-5a9ed9b79465")
    let contentVersionId = Guid.Parse("80faf399-08f5-4768-a0be-2c607f041162")
    let catalogVersion = Guid.Parse("e014a230-2557-45ba-95fa-eb0191dfb657")
    let timestamp = Instant.FromUtc(2026, 9, 7, 8, 9, 10)

    let acceptedRecord cursor =
        {
            SchemaVersion = 1
            Cursor = cursor
            RequestHash = $"request-{cursor}"
            CorrelationId = $"correlation-{cursor}"
            Change = Unchecked.defaultof<LibraryChangeDto>
            PriorNamespace = None
            AddedItemRecord = false
            AddedSlotRecord = false
        }

    let preparedManifest () =
        let bytes = Encoding.UTF8.GetBytes("prepared Library content")
        let blockAddress = ContentBlockAddress(ContentAddress.computeBlake3Hex bytes)

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                int64 bytes.Length,
                StoragePoolId "pool-library",
                [
                    ContentBlock.Create(blockAddress, 0L, int64 bytes.Length)
                ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// `operationId`'s upload, prepared at `timestamp` and finished at `completedAt`, so its window ends
    /// one hour after `completedAt`.
    let preparedUpload completedAt =
        let manifest = preparedManifest ()

        { UploadSessionDto.Default with
            UploadSessionId = Guid.Parse("918d5491-fc38-4010-886c-17541171670f")
            RepositoryId = repositoryId
            StoragePoolId = manifest.StoragePoolId
            AuthorizedScope = RelativePath "Library/918d5491-fc38-4010-886c-17541171670f"
            FileContentHash = manifest.FileContentHash
            ExpectedSize = manifest.Size
            LifecycleState = UploadSessionLifecycleState.RetentionPending
            StartedAt = timestamp
            CompletedAt = Some completedAt
            FinalizedManifestAddress = Some manifest.ManifestAddress
            FinalizedManifest = Some manifest
            LibraryPreparation = Some { OperationId = operationId; PrincipalId = "user:test"; ExpectedSha256 = String.replicate 64 "a" }
        }

    /// `operation`'s upload, finished at `completedAt`, in the session Library.Server.fs PrepareContent derives for it.
    /// The session id is derived the way PrepareContent issues it, not through the validator's own helper, so the two
    /// can't drift apart unnoticed.
    let operationUpload operation completedAt =
        { preparedUpload completedAt with
            UploadSessionId = LibraryDecision.deterministicGuid repositoryId operation "upload-session"
            LibraryPreparation = Some { OperationId = operation; PrincipalId = "user:test"; ExpectedSha256 = String.replicate 64 "a" }
        }

    /// #1145: `operation`'s upload, finished just now, after cleanup deleted its physical state. The real reducer applies
    /// PhysicalStateDeleted, so the session keeps its identity and loses its Library binding and manifest. Its window
    /// hasn't passed, so only the cleanup can make it unusable.
    let cleanedUpUpload operation =
        UploadSessionDto.UpdateDto
            { Event = UploadSessionEventType.PhysicalStateDeleted "cleanup"; Metadata = EventMetadata.New "corr-cleanup" "system" }
            (operationUpload operation (SystemClock.Instance.GetCurrentInstant()))

    /// The upload start Library.Server.fs PrepareContent sends for `upload`'s operation, so a replayed prepare matches it.
    let startFor (upload: UploadSessionDto) operation =
        {
            UploadSessionId = upload.UploadSessionId
            OwnerId = Guid.Empty
            OrganizationId = Guid.Empty
            RepositoryId = repositoryId
            StoragePoolId = upload.StoragePoolId
            AuthorizedScope = upload.AuthorizedScope
            FileContentHash = upload.FileContentHash
            ExpectedSize = upload.ExpectedSize
            ChunkingSuiteId = upload.ChunkingSuiteId
            BranchId = None
            SamplingPolicySnapshot = upload.SamplingPolicySnapshot
            OperationId = $"Library-prepare:{operation:D}"
            LibraryPreparation = Some { OperationId = operation; PrincipalId = "user:test"; ExpectedSha256 = String.replicate 64 "a" }
        }

    /// Apply the terminal event and retention schedule before any physical cleanup.
    let unfinishedUpload operation scenario =
        let now = SystemClock.Instance.GetCurrentInstant()
        let start = startFor (operationUpload operation now) operation
        let binding = start.LibraryPreparation.Value

        let descriptor =
            match scenario with
            | "principal" -> { start with LibraryPreparation = Some { binding with PrincipalId = "user:other" } }
            | "operation" -> { start with LibraryPreparation = Some { binding with OperationId = Guid.NewGuid() } }
            | "session" -> { start with UploadSessionId = Guid.NewGuid() }
            | "repository" -> { start with RepositoryId = Guid.NewGuid() }
            | _ -> start

        let metadata = { EventMetadata.New "corr-close" "system" with Timestamp = now }

        let terminal =
            if scenario = "abandoned" then
                UploadSessionEventType.Abandoned "close"
            else
                UploadSessionEventType.Expired "close"

        let events: UploadSessionEvent array =
            [|
                { Event = UploadSessionEventType.Started descriptor; Metadata = { metadata with Timestamp = now - Duration.FromHours 1 } }
                { Event = terminal; Metadata = metadata }
                { Event = UploadSessionEventType.CleanupReminderScheduled("close:cleanup", now + Duration.FromDays 7); Metadata = metadata }
            |]

        LibraryTestGrainFactory.UploadEvents <- events

        events
        |> Array.fold (fun state event -> UploadSessionDto.UpdateDto event state) UploadSessionDto.Default

    /// Builds a real RepositoryLibraryActor with exact keyed records and a controllable current permission result.
    let replayActor permission (receipt: LibraryReceiptDocument) =
        let catalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")

        let control = { SchemaVersion = 1; Catalog = catalog; CommittedCursor = 0L; Pending = None; ItemRecordCount = 0; SlotRecordCount = 0 }

        let storage = LibraryReplayTestStorage()
        storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), control)

        storage.Store(
            "Grace.Library.Receipt.v2",
            LibraryRecords.key [ repositoryId.ToString("D")
                                 "operation"
                                 receipt.OperationId.ToString("D") ],
            receipt
        )

        let services = ServiceCollection()

        for storageName in
            [|
                LibraryRecords.ControlStorageName
                LibraryRecords.ChangesStorageName
                LibraryRecords.CurrentStorageName
                LibraryRecords.ReceiptsStorageName
                LibraryRecords.BaselinesStorageName
            |] do
            services.AddKeyedSingleton<IGrainStorage>(storageName, storage)
            |> ignore

        let provider = services.BuildServiceProvider()
        let mutable authorizationCalls = 0

        let authorize =
            Func<RepositoryId, LibraryWriteAuthorization, CancellationToken, Task<PermissionCheckResult>> (fun _ _ _ ->
                authorizationCalls <- authorizationCalls + 1
                Task.FromResult permission)

        let actor = RepositoryLibraryActor(provider, null, authorize, Array.create 32 7uy)
        let context = DispatchProxy.Create<IGrainContext, LibraryTestGrainContextProxy>()

        (context :?> LibraryTestGrainContextProxy).GrainId <- GrainId.Create(
            GrainType.Create("Grace.RepositoryLibraryActor"),
            GrainIdKeyExtensions.CreateGuidKey(repositoryId)
        )

        typeof<Grain>
            .GetProperty(
                "GrainContext",
                BindingFlags.Instance
                ||| BindingFlags.Public
                ||| BindingFlags.NonPublic
            )
            .SetValue(actor, context)

        actor :> Grace.Actors.Interfaces.IRepositoryLibraryActor, storage, provider, (fun () -> authorizationCalls), catalog

    let authorization = { OwnerId = Guid.Empty; OrganizationId = Guid.Empty; Principals = Array.empty; EffectiveClaims = Array.empty }

    /// The token key the memory-backed actor signs cursors with.
    let tokenKey = Array.create 32 7uy

    /// Runs one #1144 story in a child process of this test assembly and fails with its output when the story fails.
    /// A file's restore reads its upload through the actors' Orleans client, so the actor context is built, and that
    /// fixes Grace.Shared's once-per-process Azure settings. The child gets explicit local settings instead, as
    /// PhysicalDeletionFailedWriteTests' children do; its Blob client never connects. UseDevelopmentStorage=true is
    /// Azurite's public value.
    let folderRestoreInChild (scenario: string) =
        let startInfo = Diagnostics.ProcessStartInfo("dotnet")
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.ArgumentList.Add(Assembly.GetExecutingAssembly().Location)
        startInfo.ArgumentList.Add("library-folder-restore")
        startInfo.ArgumentList.Add(scenario)

        startInfo.Environment[
            Constants.EnvironmentVariables.DebugEnvironment
        ] <- "Local"

        startInfo.Environment[
            Constants.EnvironmentVariables.AzureStorageConnectionString
        ] <- "UseDevelopmentStorage=true"

        use child = Diagnostics.Process.Start(startInfo)
        let standardOutput = child.StandardOutput.ReadToEndAsync()
        let standardError = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit(TimeSpan.FromMinutes(5.0))) then
            child.Kill(true)
            Assert.Fail($"{scenario}: the child process did not finish.")

        Assert.That(child.ExitCode, Is.EqualTo 0, $"{scenario}:{Environment.NewLine}{standardOutput.Result}{standardError.Result}")

    /// A Library root of 883 UTF-8 bytes, so a short name fits under the 1,024-byte limit and a long one doesn't.
    let longRoot =
        [ 'a'; 'b'; 'c'; 'd' ]
        |> List.map (fun letter -> String.replicate 220 (string letter))
        |> String.concat "/"

    /// Builds a portable repository-relative folder path of exactly this many UTF-8 bytes, in segments of 200 bytes.
    let folderOfBytes (bytes: int) = String.init bytes (fun index -> if index % 201 = 200 then "/" else "p")

    /// The parent edge for items directly under longRoot.
    let longRootParent = { Kind = "root"; LibraryPath = Some longRoot; ItemId = None }

    /// A catalog whose only Library is longRoot.
    let longRootCatalog =
        {
            RepositoryId = repositoryId
            Version = catalogVersion
            Libraries = [| longRoot |]
            CreatedAt = timestamp
            CreatedBy = "user:test"
            PreviousVersion = None
        }

    /// Builds control for a catalog at a committed cursor, with no saved decision.
    let controlWith catalog committed items slots =
        { SchemaVersion = 1; Catalog = catalog; CommittedCursor = committed; Pending = None; ItemRecordCount = items; SlotRecordCount = slots }

    /// Builds a real RepositoryLibraryActor over existing in-memory storage, calling grains through `grainFactory`. A new
    /// actor over the same storage is what a restarted silo activates.
    let actorOver (storage: LibraryMemoryTestStorage) (grainFactory: IGrainFactory) =
        let services = ServiceCollection()

        for storageName in
            [|
                LibraryRecords.ControlStorageName
                LibraryRecords.ChangesStorageName
                LibraryRecords.CurrentStorageName
                LibraryRecords.ReceiptsStorageName
                LibraryRecords.BaselinesStorageName
            |] do
            services.AddKeyedSingleton<IGrainStorage>(storageName, storage)
            |> ignore

        let provider = services.BuildServiceProvider()

        let authorize =
            Func<RepositoryId, LibraryWriteAuthorization, CancellationToken, Task<PermissionCheckResult>>(fun _ _ _ -> Task.FromResult(Allowed "test"))

        let actor = RepositoryLibraryActor(provider, grainFactory, authorize, tokenKey)
        let context = DispatchProxy.Create<IGrainContext, LibraryTestGrainContextProxy>()

        (context :?> LibraryTestGrainContextProxy).GrainId <- GrainId.Create(
            GrainType.Create("Grace.RepositoryLibraryActor"),
            GrainIdKeyExtensions.CreateGuidKey(repositoryId)
        )

        typeof<Grain>
            .GetProperty(
                "GrainContext",
                BindingFlags.Instance
                ||| BindingFlags.Public
                ||| BindingFlags.NonPublic
            )
            .SetValue(actor, context)

        actor :> Grace.Actors.Interfaces.IRepositoryLibraryActor, provider

    /// Builds a real RepositoryLibraryActor over writable in-memory storage seeded with control and any other records.
    let memoryActor (control: LibraryControlDocument) (seed: LibraryMemoryTestStorage -> unit) =
        let storage = LibraryMemoryTestStorage()
        storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), control)
        seed storage
        let actor, provider = actorOver storage null
        actor, storage, provider

    /// Seeds one live current item.
    let seedItem (storage: LibraryMemoryTestStorage) (item: LibraryItemDto) =
        storage.Store(
            "Grace.Library.Item.v2",
            LibraryRecords.key [ repositoryId.ToString("D")
                                 "item"
                                 item.ItemId.ToString("D") ],
            { SchemaVersion = 1; Item = item; LastCursor = 1L }
        )

    /// Seeds one current slot record.
    let seedSlot (storage: LibraryMemoryTestStorage) (slot: LibraryNamespaceSlotDto) =
        storage.Store(
            "Grace.Library.Slot.v2",
            LibraryRecords.key [ repositoryId.ToString("D")
                                 "slot"
                                 LibraryDecision.slotKey slot.Parent slot.Name ],
            { SchemaVersion = 1; Slot = slot; LastCursor = 1L }
        )

    /// Builds a live item directly under a parent.
    let liveItem itemId kind parent name namespaceVersion =
        {
            ItemId = itemId
            ItemKind = kind
            LastChangeCursor = "cursor-1"
            Namespace = Some { Parent = parent; Name = name; NamespaceVersion = namespaceVersion }
            Content = None
            ContentRevision = None
            Tombstone = None
        }

    /// Builds a create-directory command for one name under the long root.
    let createDirectory operation (name: string) = LibraryChangeCommand.CreateDirectory(operation, $"create-{name.Length}-{operation:N}", longRootParent, name)

    /// Returns a successful receipt or fails the test with the actor's error.
    let receiptOf (result: Result<LibraryOperationReceiptDto, string>) =
        match result with
        | Ok receipt -> receipt
        | Error reason -> failwith $"Submit failed: {reason}"

    /// Seeds one live item and the slot it occupies.
    let seedOccupant (storage: LibraryMemoryTestStorage) (item: LibraryItemDto) =
        seedItem storage item
        seedSlot storage { Parent = item.Namespace.Value.Parent; Name = item.Namespace.Value.Name; OccupantItemId = Some item.ItemId }

    /// Reads the actor's control record back for assertions.
    let storedControl (storage: LibraryMemoryTestStorage) =
        storage
            .TryGet<LibraryControlDocument>(
                "Grace.Library.Control.v2",
                repositoryId.ToString("D")
            )
            .Value

    /// Submits a content-bearing CreateFile again under an operation whose permanent receipt is already stored, and
    /// returns the answer with the store, so a test can check what the retry read and wrote. The store has no upload
    /// session and the actor has no grain factory, and this process has no Orleans client, so a retry that read its
    /// upload would fail.
    let replayContentChange (receipt: LibraryReceiptDocument) (seed: LibraryMemoryTestStorage -> unit) =
        task {
            let catalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")

            let actor, storage, provider =
                memoryActor (controlWith catalog 1L 1 1) (fun storage ->
                    storage.Store(
                        "Grace.Library.Receipt.v2",
                        LibraryRecords.key [ repositoryId.ToString("D")
                                             "operation"
                                             operationId.ToString("D") ],
                        receipt
                    )

                    seed storage)

            use _provider = provider

            let command =
                LibraryChangeCommand.CreateFile(
                    operationId,
                    receipt.RequestHash,
                    { Kind = "root"; LibraryPath = Some "Library"; ItemId = None },
                    "report.txt",
                    Guid.Parse("918d5491-fc38-4010-886c-17541171670f")
                )

            let! answer = actor.Submit command "user:test" authorization "corr-content-replay"
            return answer, storage, catalog
        }

    /// The Library record types a replay must not read: the current item, its name slot, and stored content.
    let currentRecordTypes =
        [
            "Grace.Library.Item.v2"
            "Grace.Library.Slot.v2"
            "Grace.Library.Content.v2"
        ]

    /// Verifies current denial prevents both permanent catalog and item receipt disclosure inside the actor turn.
    [<Test>]
    member _.CurrentPermissionDenialPrecedesStoredResultReplay() =
        task {
            let catalogResult =
                {
                    OperationId = operationId
                    Outcome = OutcomeKind.Accepted
                    LibraryCatalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")
                    ReasonCode = None
                    RecordedAt = timestamp
                }

            let catalogReceipt =
                { SchemaVersion = 1; OperationId = operationId; RequestHash = "catalog-request"; Outcome = LibraryOperationOutcome.CatalogResult catalogResult }

            let deniedReason = "Library permission was revoked before the actor turn."
            let catalogActor, catalogStorage, catalogServices, catalogAuthorizationCalls, catalog = replayActor (Denied deniedReason) catalogReceipt
            use _catalogServices = catalogServices

            let! catalogReplay =
                catalogActor.ChangeCatalog
                    true
                    catalog.Version
                    "Library"
                    operationId
                    catalogReceipt.RequestHash
                    "user:test"
                    authorization
                    true
                    "corr-catalog-denied"

            match catalogReplay with
            | Error reason -> Assert.That(reason, Is.EqualTo(deniedReason))
            | Ok _ -> Assert.Fail("Denied catalog replay disclosed its stored result.")

            Assert.That(catalogAuthorizationCalls (), Is.EqualTo(1))
            Assert.That(catalogStorage.ReadCount, Is.EqualTo(0))

            let rejectedReceipt =
                {
                    OperationId = operationId
                    RequestHash = "submit-request"
                    Outcome = OutcomeKind.Rejected
                    Change = None
                    ReasonCode = Some "preparedContentExpired"
                    CurrentLibraryCatalog = Some catalog
                }

            let submitReceipt =
                {
                    SchemaVersion = 1
                    OperationId = operationId
                    RequestHash = rejectedReceipt.RequestHash
                    Outcome = LibraryOperationOutcome.RejectedChange rejectedReceipt
                }

            let command =
                LibraryChangeCommand.CreateDirectory(
                    operationId,
                    rejectedReceipt.RequestHash,
                    { Kind = "root"; LibraryPath = Some "Library"; ItemId = None },
                    "denied"
                )

            let submitActor, submitStorage, submitServices, submitAuthorizationCalls, _ = replayActor (Denied deniedReason) submitReceipt
            use _submitServices = submitServices
            let! submitReplay = submitActor.Submit command "user:test" authorization "corr-submit-denied"

            match submitReplay with
            | Error reason -> Assert.That(reason, Is.EqualTo(deniedReason))
            | Ok _ -> Assert.Fail("Denied item replay disclosed its stored receipt.")

            Assert.That(submitAuthorizationCalls (), Is.EqualTo(1))
            Assert.That(submitStorage.ReadCount, Is.EqualTo(0))
        }

    /// Verifies current permission allows exact catalog and item receipt replay through the same actor boundary.
    [<Test>]
    member _.CurrentPermissionAllowsExactStoredResultReplay() =
        task {
            let catalogResult =
                {
                    OperationId = operationId
                    Outcome = OutcomeKind.Accepted
                    LibraryCatalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")
                    ReasonCode = None
                    RecordedAt = timestamp
                }

            let catalogReceipt =
                { SchemaVersion = 1; OperationId = operationId; RequestHash = "catalog-request"; Outcome = LibraryOperationOutcome.CatalogResult catalogResult }

            let catalogActor, catalogStorage, catalogServices, catalogAuthorizationCalls, catalog = replayActor (Allowed "current") catalogReceipt
            use _catalogServices = catalogServices

            let! catalogReplay =
                catalogActor.ChangeCatalog
                    true
                    catalog.Version
                    "Library"
                    operationId
                    catalogReceipt.RequestHash
                    "user:test"
                    authorization
                    true
                    "corr-catalog-allowed"

            match catalogReplay with
            | Ok result -> Assert.That(result, Is.EqualTo(catalogResult))
            | Error reason -> Assert.Fail($"Allowed catalog replay failed: {reason}")

            Assert.That(catalogAuthorizationCalls (), Is.EqualTo(1))
            Assert.That(catalogStorage.ReadCount, Is.GreaterThan(0))

            let rejectedReceipt =
                {
                    OperationId = operationId
                    RequestHash = "submit-request"
                    Outcome = OutcomeKind.Rejected
                    Change = None
                    ReasonCode = Some "preparedContentExpired"
                    CurrentLibraryCatalog = Some catalog
                }

            let submitReceipt =
                {
                    SchemaVersion = 1
                    OperationId = operationId
                    RequestHash = rejectedReceipt.RequestHash
                    Outcome = LibraryOperationOutcome.RejectedChange rejectedReceipt
                }

            let command =
                LibraryChangeCommand.CreateDirectory(
                    operationId,
                    rejectedReceipt.RequestHash,
                    { Kind = "root"; LibraryPath = Some "Library"; ItemId = None },
                    "allowed"
                )

            let submitActor, submitStorage, submitServices, submitAuthorizationCalls, _ = replayActor (Allowed "current") submitReceipt
            use _submitServices = submitServices
            let! submitReplay = submitActor.Submit command "user:test" authorization "corr-submit-allowed"

            match submitReplay with
            | Ok receipt -> Assert.That(receipt, Is.EqualTo(rejectedReceipt))
            | Error reason -> Assert.Fail($"Allowed item replay failed: {reason}")

            Assert.That(submitAuthorizationCalls (), Is.EqualTo(1))
            Assert.That(submitStorage.ReadCount, Is.GreaterThan(0))
        }

    /// #1276 "Library uses the same deadline": "A retry of an already-recorded Library operation returns its original
    /// receipt without reopening or rechecking the upload." Main returns a stored preparedContentExpired rejection of a
    /// content change as it was recorded. Submit reads control once to repair any saved decision (repairPending,
    /// RepositoryLibrary.Actor.fs:586-591) and the receipt once (:1175), and reads and writes nothing else: no upload,
    /// no current item, slot or content.
    [<Test>]
    member _.ARetriedContentChangeReturnsItsRecordedRejectionWithoutReadingTheUpload() =
        task {
            let receiptFor (catalog: LibraryCatalogDto) =
                {
                    OperationId = operationId
                    RequestHash = "create-file-request"
                    Outcome = OutcomeKind.Rejected
                    Change = None
                    ReasonCode = Some RejectionReason.PreparedContentExpired
                    CurrentLibraryCatalog = Some catalog
                }

            let initialCatalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")
            let rejected = receiptFor initialCatalog

            let stored =
                { SchemaVersion = 1; OperationId = operationId; RequestHash = rejected.RequestHash; Outcome = LibraryOperationOutcome.RejectedChange rejected }

            let! answer, storage, _ = replayContentChange stored ignore

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(answer, Is.EqualTo(Ok rejected: Result<LibraryOperationReceiptDto, string>), "The recorded rejection")
                    Assert.That(storage.WriteCount, Is.Zero, "No writes")
                    Assert.That(storage.ReadCount "Grace.Library.Control.v2", Is.EqualTo 1, "One control read (repairPending)")
                    Assert.That(storage.ReadCount "Grace.Library.Receipt.v2", Is.EqualTo 1, "One receipt read")

                    for recordType in currentRecordTypes do
                        Assert.That(storage.ReadCount recordType, Is.Zero, $"No {recordType} read"))
            )
        }

    /// #1276 "Library uses the same deadline": "A retry of an already-recorded Library operation returns its original
    /// receipt without reopening or rechecking the upload." Main answers a retry of an accepted content change from
    /// its receipt and the journal record it names (resolveOutcome, RepositoryLibrary.Actor.fs:189-209): one control
    /// read, one receipt read, one journal read, and no upload, current item, slot or content read, and no write.
    [<Test>]
    member _.ARetriedContentChangeReturnsItsAcceptedReceiptWithoutReadingTheUpload() =
        task {
            let catalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")

            let change =
                {
                    OperationId = operationId
                    ChangeKind = ChangeKind.CreateFile
                    AcceptedAt = timestamp
                    AcceptedBy = "user:test"
                    LibraryCatalogVersion = catalog.Version
                    Item =
                        { liveItem itemId ItemKind.File { Kind = "root"; LibraryPath = Some "Library"; ItemId = None } "report.txt" (Guid.NewGuid()) with
                            Content =
                                Some
                                    {
                                        ContentVersionId = contentVersionId
                                        Blake3Hash = "blake3:report"
                                        Sha256Hash = String.replicate 64 "a"
                                        Size = 24L
                                        CreatedAt = timestamp
                                    }
                        }
                    Conflict = None
                }

            let requestHash = "create-file-request"

            let stored = { SchemaVersion = 1; OperationId = operationId; RequestHash = requestHash; Outcome = LibraryOperationOutcome.AcceptedChange 1L }

            let journal = { acceptedRecord 1L with RequestHash = requestHash; Change = change }

            let! answer, storage, _ =
                replayContentChange stored (fun storage -> storage.Store(LibraryRecords.changeType, LibraryRecords.changeKey repositoryId 1L, journal))

            let expected =
                {
                    OperationId = operationId
                    RequestHash = requestHash
                    Outcome = OutcomeKind.Accepted
                    Change = Some change
                    ReasonCode = None
                    CurrentLibraryCatalog = None
                }

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(answer, Is.EqualTo(Ok expected: Result<LibraryOperationReceiptDto, string>), "The original accepted receipt")
                    Assert.That(storage.WriteCount, Is.Zero, "No writes")
                    Assert.That(storage.ReadCount "Grace.Library.Control.v2", Is.EqualTo 1, "One control read (repairPending)")
                    Assert.That(storage.ReadCount "Grace.Library.Receipt.v2", Is.EqualTo 1, "One receipt read")
                    Assert.That(storage.ReadCount LibraryRecords.changeType, Is.EqualTo 1, "One journal read")

                    for recordType in currentRecordTypes do
                        Assert.That(storage.ReadCount recordType, Is.Zero, $"No {recordType} read"))
            )
        }

    /// Conflict names stay portable for Unicode input, huge extensions, and numbered retries.
    [<Test>]
    member _.ConflictNamesRemainBoundedAndDeterministicAcrossRetries() =
        let original =
            String.replicate 100 "😀"
            + "."
            + String.replicate 300 "x"

        let first = Grace.Shared.Validation.Library.conflictName "Library" original operationId 0
        let second = Grace.Shared.Validation.Library.conflictName "Library" original operationId 12

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Encoding.UTF8.GetByteCount first, Is.LessThanOrEqualTo(Library.MaximumSegmentBytes))
                Assert.That(Encoding.UTF8.GetByteCount second, Is.LessThanOrEqualTo(Library.MaximumSegmentBytes))
                Assert.That(first, Does.EndWith(".conflict-6aa16ee48"))
                Assert.That(second, Does.EndWith(".conflict-6aa16ee48.12"))
                Assert.That(first, Is.Not.EqualTo(second))
                Assert.That(first.Contains("\uFFFD", StringComparison.Ordinal), Is.False))
        )

    /// A long extension leaves room for only a few bytes of the stem. When those spell a Windows device name, as
    /// "Console" cut to "Con" or "COM10" cut to "COM1" would, the conflict name drops the extension, so it stays a name
    /// Grace accepts.
    [<TestCase("Console", 232)>]
    [<TestCase("COM10", 231)>]
    [<TestCase("COM¹puter", 230)>]
    member _.ConflictNameNeverCutsTheStemToADeviceName(stem: string, extensionLength: int) =
        let original = stem + "." + String.replicate extensionLength "a"
        let first = Grace.Shared.Validation.Library.conflictName "Library" original operationId 0
        let second = Grace.Shared.Validation.Library.conflictName "Library" original operationId 1

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Library.normalizeName original, Is.EqualTo(Ok original: Result<string, string>))
                Assert.That(Library.normalizeName first, Is.EqualTo(Ok first: Result<string, string>))
                Assert.That(Library.normalizeName second, Is.EqualTo(Ok second: Result<string, string>))
                Assert.That(first, Does.StartWith(stem + ".aaa"))
                Assert.That(first, Does.EndWith(".conflict-6aa16ee48")))
        )

    /// #1126: a file whose path is 1,010 bytes gets a conflict-copy name whose full path fits the 1,024-byte limit. The
    /// stem is shortened only as far as it must be, and the suffix, a retry's number, and the extension all stay.
    [<Test>]
    member _.ConflictCopyNearThePathLimitShortensTheStemToFit() =
        let parent = folderOfBytes 900
        let name = String.replicate 105 "n" + ".txt"
        let first = Library.conflictName parent name operationId 0
        let retry = Library.conflictName parent name operationId 12
        let firstPath = parent + "/" + first
        let retryPath = parent + "/" + retry

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Encoding.UTF8.GetByteCount(parent + "/" + name), Is.EqualTo(1010))
                Assert.That(Encoding.UTF8.GetByteCount firstPath, Is.EqualTo(Library.MaximumPathBytes))
                Assert.That(Encoding.UTF8.GetByteCount retryPath, Is.EqualTo(Library.MaximumPathBytes))

                Assert.That(
                    first,
                    Is.EqualTo(
                        String.replicate 100 "n"
                        + ".conflict-6aa16ee48.txt"
                    )
                )

                Assert.That(
                    retry,
                    Is.EqualTo(
                        String.replicate 97 "n"
                        + ".conflict-6aa16ee48.12.txt"
                    )
                )

                Assert.That(Library.normalizeRepositoryRelativePath firstPath, Is.EqualTo(Ok firstPath: Result<string, string>))
                Assert.That(Library.normalizeRepositoryRelativePath retryPath, Is.EqualTo(Ok retryPath: Result<string, string>)))
        )

    /// #1126: shortening a stem never splits a character. Each case leaves 101 bytes for the stem, which no whole number
    /// of these characters fills, so the stem keeps as many whole characters as fit.
    [<TestCase("é", 2)>]
    [<TestCase("€", 3)>]
    [<TestCase("😀", 4)>]
    member _.ConflictCopyNearThePathLimitCutsOnACharacterBoundary(character: string, characterBytes: int) =
        let parent = folderOfBytes 899

        let name =
            String.replicate (120 / characterBytes) character
            + ".txt"

        let copy = Library.conflictName parent name operationId 0

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Encoding.UTF8.GetByteCount(character), Is.EqualTo(characterBytes))
                Assert.That(Encoding.UTF8.GetByteCount(parent + "/" + name), Is.LessThanOrEqualTo(Library.MaximumPathBytes))

                Assert.That(
                    copy,
                    Is.EqualTo(
                        String.replicate (101 / characterBytes) character
                        + ".conflict-6aa16ee48.txt"
                    )
                )

                Assert.That(copy.Contains("�", StringComparison.Ordinal), Is.False)
                Assert.That(Encoding.UTF8.GetByteCount(parent + "/" + copy), Is.LessThanOrEqualTo(Library.MaximumPathBytes)))
        )

    /// #1126: the shortest stem is empty, so a folder that leaves exactly enough room for the suffix and the extension
    /// still takes the copy. One byte longer, nothing fits: the name is the one the segment limit alone gives, whose
    /// path is over the limit, so the server refuses it and the client keeps that copy where it is and reports it.
    [<Test>]
    member _.ConflictCopyWhoseFolderLeavesNoRoomKeepsItsOrdinaryName() =
        let name = "a.txt"
        let roomy = folderOfBytes 1000
        let crowded = folderOfBytes 1001
        let fits = Library.conflictName roomy name operationId 0
        let kept = Library.conflictName crowded name operationId 0
        let keptPath = crowded + "/" + kept

        Assert.Multiple(
            Action (fun () ->
                Assert.That(fits, Is.EqualTo(".conflict-6aa16ee48.txt"))
                Assert.That(Encoding.UTF8.GetByteCount(roomy + "/" + fits), Is.EqualTo(Library.MaximumPathBytes))
                Assert.That(Encoding.UTF8.GetByteCount(crowded + "/" + name), Is.LessThanOrEqualTo(Library.MaximumPathBytes))
                Assert.That(kept, Is.EqualTo(Library.conflictName "Library" name operationId 0))
                Assert.That(kept, Is.EqualTo("a.conflict-6aa16ee48.txt"))
                Assert.That(Encoding.UTF8.GetByteCount keptPath, Is.GreaterThan(Library.MaximumPathBytes))

                Assert.That(
                    Library.normalizeRepositoryRelativePath keptPath
                    |> Result.isError,
                    Is.True
                ))
        )

    /// #1126: when the path limit cuts a stem to a Windows device name, the stem loses one more character instead, so
    /// the copy keeps its extension and stays a name Grace accepts.
    [<Test>]
    member _.ConflictCopyNearThePathLimitNeverCutsTheStemToADeviceName() =
        let parent = folderOfBytes 997
        let copy = Library.conflictName parent "Console.txt" operationId 0

        Assert.Multiple(
            Action (fun () ->
                Assert.That(copy, Is.EqualTo("Co.conflict-6aa16ee48.txt"))
                Assert.That(Library.normalizeRepositoryRelativePath (parent + "/" + copy), Is.EqualTo(Ok(parent + "/" + copy): Result<string, string>)))
        )

    /// #1126 review: when the ordinary conflict name already dropped a long extension, because keeping it would cut
    /// the stem to a device name, the path limit shortens that same whole-name stem. Here the original path fits at
    /// 1,014 bytes, and the copy's path fits at 1,024 instead of passing the limit at 1,029.
    [<Test>]
    member _.ConflictCopyThatDroppedItsExtensionShortensItsWholeNameToFitThePath() =
        let parent = folderOfBytes 773
        let name = "Console." + String.replicate 232 "a"
        let copy = Library.conflictName parent name operationId 0
        let copyPath = parent + "/" + copy

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Encoding.UTF8.GetByteCount(parent + "/" + name), Is.EqualTo(1014))

                Assert.That(
                    copy,
                    Is.EqualTo(
                        "Console."
                        + String.replicate 223 "a"
                        + ".conflict-6aa16ee48"
                    )
                )

                Assert.That(Encoding.UTF8.GetByteCount copyPath, Is.EqualTo(Library.MaximumPathBytes))
                Assert.That(Library.normalizeRepositoryRelativePath copyPath, Is.EqualTo(Ok copyPath: Result<string, string>)))
        )

    /// #1126 review: a conflict copy of an accepted "CON .txt" keeps its extension, under the shortest cut of the stem
    /// that isn't a device name. Under a 998-byte folder the source path is 1,007 bytes and the copy's is exactly 1,024;
    /// with room to spare the copy keeps the extension too.
    [<Test>]
    member _.ConflictCopyOfADeviceNameAndASpaceKeepsItsExtension() =
        let parent = folderOfBytes 998
        let copy = Library.conflictName parent "CON .txt" operationId 0
        let copyPath = parent + "/" + copy

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Encoding.UTF8.GetByteCount(parent + "/CON .txt"), Is.EqualTo(1007))
                Assert.That(copy, Is.EqualTo("CO.conflict-6aa16ee48.txt"))
                Assert.That(Encoding.UTF8.GetByteCount copyPath, Is.EqualTo(Library.MaximumPathBytes))
                Assert.That(Library.normalizeRepositoryRelativePath copyPath, Is.EqualTo(Ok copyPath: Result<string, string>))
                Assert.That(Library.conflictName "Library" "CON .txt" operationId 0, Is.EqualTo("CO.conflict-6aa16ee48.txt")))
        )

    /// #1126 review: keeping conflict names clear of a device name and a space doesn't change which names Grace accepts.
    /// Names it accepted before, such as "CON .txt", still pass, so slot keys and catalog checks over stored names can
    /// always be recomputed.
    [<Test>]
    member _.GeneralNameValidationStillAcceptsADeviceNameAndASpace() =
        Assert.Multiple(
            Action (fun () ->
                for name in
                    [
                        "CON .txt"
                        "Con   .txt"
                        "COM¹ .txt"
                        "LPT9 .txt"
                    ] do
                    Assert.That(Library.normalizeName name, Is.EqualTo(Ok name: Result<string, string>), name))
        )

    /// #1126 review: an earlier Library root named "CON .txt" doesn't stop a disjoint root from being added, and can
    /// itself be removed.
    [<Test>]
    member _.AnAcceptedRootNamedADeviceAndASpaceDoesNotBlockTheCatalog() =
        let current = { longRootCatalog with Libraries = [| "CON .txt" |] }
        let added = Library.addLibrary current.Version (Guid.NewGuid()) "Notes" timestamp "user:test" current
        let removed = Library.removeLibrary current.Version (Guid.NewGuid()) "CON .txt" timestamp "user:test" current

        let librariesOf result =
            match result with
            | Ok (catalog: LibraryCatalogDto) -> catalog.Libraries
            | Error reason -> [| $"refused: %A{reason}" |]

        Assert.Multiple(
            Action (fun () ->
                Assert.That(librariesOf added, Is.EqualTo([| "CON .txt"; "Notes" |]))
                Assert.That(librariesOf removed, Is.EqualTo(Array.empty<string>)))
        )

    /// #1126 review: when the path limit cuts a stem to a device name followed by a space, as "Con a.txt" cut to "Con ",
    /// the stem keeps losing characters until no spelling of a device name is left, for every reserved name.
    [<TestCase("CON")>]
    [<TestCase("Con")>]
    [<TestCase("PRN")>]
    [<TestCase("AUX")>]
    [<TestCase("NUL")>]
    [<TestCase("COM1")>]
    [<TestCase("COM9")>]
    [<TestCase("COM¹")>]
    [<TestCase("LPT1")>]
    [<TestCase("LPT9")>]
    [<TestCase("LPT³")>]
    member _.ConflictCopyNearThePathLimitNeverCutsTheStemToADeviceNameAndASpace(device: string) =
        let name = device + " a.txt"
        // Leaves room for exactly the device name and its space in the stem.
        let parent = folderOfBytes (999 - Encoding.UTF8.GetByteCount device)
        let copy = Library.conflictName parent name operationId 0
        let copyPath = parent + "/" + copy

        let expectedStem =
            Globalization
                .StringInfo(device)
                .SubstringByTextElements(
                    0,
                    Globalization
                        .StringInfo(
                            device
                        )
                        .LengthInTextElements
                    - 1
                )

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Encoding.UTF8.GetByteCount(parent + "/" + name), Is.LessThanOrEqualTo(Library.MaximumPathBytes))
                Assert.That(copy, Is.EqualTo(expectedStem + ".conflict-6aa16ee48.txt"))
                Assert.That(Encoding.UTF8.GetByteCount copyPath, Is.LessThanOrEqualTo(Library.MaximumPathBytes))
                Assert.That(Library.normalizeRepositoryRelativePath copyPath, Is.EqualTo(Ok copyPath: Result<string, string>)))
        )

    /// Directory moves reject a descendant path that exceeds the repository-relative UTF-8 limit.
    [<Test>]
    member _.MovedDescendantsMustStayWithinOwnedPortablePaths() =
        let movingId = Guid.Parse("66d071fb-435f-4d67-ad42-67a602691868")

        let catalog =
            {
                RepositoryId = repositoryId
                Version = catalogVersion
                Libraries = [| "Media" |]
                CreatedAt = timestamp
                CreatedBy = "user:test"
                PreviousVersion = None
            }

        let makeDirectory id parent name =
            {
                SchemaVersion = 2
                LastCursor = 1L
                Item =
                    {
                        ItemId = id
                        ItemKind = ItemKind.Directory
                        LastChangeCursor = "cursor"
                        Namespace = Some { Parent = parent; Name = name; NamespaceVersion = Guid.NewGuid() }
                        Content = None
                        ContentRevision = None
                        Tombstone = None
                    }
            }

        let child1 = Guid.Parse("6d6f23dc-87f8-4f60-9ed6-49fd1f6f5371")
        let child2 = Guid.Parse("8d4f627a-e209-4b59-82f8-103932c95017")
        let child3 = Guid.Parse("14cd1da7-2020-4dc2-9995-517c71c4ec02")
        let child4 = Guid.Parse("ed7465d8-a3e8-419b-b7dc-716f4d9fccd7")
        let longName = String.replicate 250 "x"

        let validDocuments =
            [|
                makeDirectory child1 { Kind = "item"; LibraryPath = None; ItemId = Some movingId } "child"
                makeDirectory child2 { Kind = "item"; LibraryPath = None; ItemId = Some child1 } "grandchild"
            |]

        let oversizedDocuments =
            [|
                makeDirectory child1 { Kind = "item"; LibraryPath = None; ItemId = Some movingId } longName
                makeDirectory child2 { Kind = "item"; LibraryPath = None; ItemId = Some child1 } longName
                makeDirectory child3 { Kind = "item"; LibraryPath = None; ItemId = Some child2 } longName
                makeDirectory child4 { Kind = "item"; LibraryPath = None; ItemId = Some child3 } longName
                makeDirectory (Guid.NewGuid()) { Kind = "item"; LibraryPath = None; ItemId = Some child4 } longName
            |]

        Assert.Multiple(
            Action (fun () ->
                Assert.That(LibraryDecision.subtreeRejection catalog "Media" movingId "moved" validDocuments, Is.EqualTo(None))

                Assert.That(LibraryDecision.subtreeRejection catalog "Media" movingId "moved" oversizedDocuments, Is.EqualTo(Some RejectionReason.PathTooLong))

                Assert.That(LibraryDecision.subtreeRejection catalog "Elsewhere" movingId "moved" validDocuments, Is.EqualTo(Some OutcomeKind.StalePolicy)))
        )

    /// A wake that throws, even before its first await, goes to the failure handler and never to the caller.
    [<Test>]
    member _.WakeFailureIsReportedAndNeverThrown() =
        let failures = Collections.Concurrent.ConcurrentQueue<exn>()

        LibraryWake.start (fun () -> Task.FromException(InvalidOperationException "broker down")) failures.Enqueue
        LibraryWake.start (fun () -> raise (InvalidOperationException "thrown before await")) failures.Enqueue
        LibraryWake.start (fun () -> raise (InvalidOperationException "and the logger fails too")) (fun _ -> failwith "logger down")

        // Failures are reported from the thread pool, after start has already returned.
        SpinWait.SpinUntil((fun () -> failures.Count >= 2), TimeSpan.FromSeconds 10.0)
        |> ignore

        Assert.That(failures |> Seq.map (fun ex -> ex.Message), Is.EquivalentTo([ "broker down"; "thrown before await" ]))

    /// A wake that never finishes doesn't hold up the caller.
    [<Test>]
    member _.WakeThatNeverFinishesDoesNotBlock() =
        let never = TaskCompletionSource()
        let started = Diagnostics.Stopwatch.StartNew()
        LibraryWake.start (fun () -> never.Task) (fun _ -> Assert.Fail("A pending wake isn't a failure."))

        // A send that blocks before it even returns a task, like a slow client start, still can't hold up the caller.
        LibraryWake.start
            (fun () ->
                Thread.Sleep(TimeSpan.FromSeconds 5.0)
                Task.CompletedTask)
            ignore

        Assert.That(started.Elapsed, Is.LessThan(TimeSpan.FromSeconds 1.0))

    /// Status is read from storage without activating the actor, because activation repairs a saved decision. It reports the decision as stored.
    [<Test>]
    member _.StatusReadsSavedDecisionWithoutRepairingIt() =
        task {
            let control = { controlWith longRootCatalog 0L 0 0 with Pending = Some(LibraryPendingDecision.ItemChange(acceptedRecord 1L)) }
            let _, storage, provider = memoryActor control ignore
            use _provider = provider

            let! status = LibraryQueries.readStatus provider repositoryId

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(status.State, Is.EqualTo("repairing"))
                    Assert.That(status.PendingOperationCount, Is.EqualTo(1))
                    Assert.That(storage.WriteCount, Is.Zero, "Reading status must not write anything."))
            )
        }

    /// Every save and reference request reads the catalog, so with no saved decision the read costs one control read.
    [<Test>]
    member _.CatalogReadWithNoSavedDecisionReadsControlOnce() =
        task {
            let actor, storage, provider = memoryActor (controlWith longRootCatalog 0L 0 0) ignore
            use _provider = provider

            let! catalog = actor.GetCatalog "catalog-read"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(catalog, Is.EqualTo(longRootCatalog))
                    Assert.That(storage.ReadCount "Grace.Library.Control.v2", Is.EqualTo(1)))
            )
        }

    /// Reading the catalog finishes a saved catalog decision first, so the caller never sees the catalog from before it.
    [<Test>]
    member _.CatalogReadFinishesSavedCatalogDecisionFirst() =
        task {
            let initial = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")
            let chosenVersion = Guid.Parse("5b0f3c43-7f3c-4f39-9d1e-0d7f7d1b7d2a")

            let pending =
                LibraryPendingDecision.CatalogChange(operationId, "request-add", initial.Version, chosenVersion, true, "Shared", timestamp, "user:test")

            let actor, storage, provider = memoryActor { controlWith initial 0L 0 0 with Pending = Some pending } ignore
            use _provider = provider

            let! catalog = actor.GetCatalog "catalog-read"

            let stored = storage.TryGet<LibraryControlDocument>("Grace.Library.Control.v2", repositoryId.ToString("D"))

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(catalog.Libraries, Is.EqualTo([| "Shared" |]))
                    Assert.That(catalog.Version, Is.EqualTo(chosenVersion))
                    Assert.That(storage.ReadCount "Grace.Library.Control.v2", Is.EqualTo(2), "One read to find the decision, one after finishing it.")

                    Assert.That(
                        stored
                        |> Option.exists (fun control -> control.Pending.IsNone),
                        Is.True,
                        "The saved decision is finished."
                    ))
            )
        }

    /// #1114: after a Library change, the anchored catalog read names that change's cursor and the catalog in force,
    /// from the same single control read that answers the catalog.
    [<Test>]
    member _.AnchoredCatalogAfterItemChangeNamesThatChangeAndCurrentCatalog() =
        task {
            let actor, storage, provider = memoryActor (controlWith longRootCatalog 0L 0 0) ignore
            use _provider = provider

            let! submitted = actor.Submit (createDirectory (Guid.NewGuid()) "photos") "user:test" authorization "corr-anchor-item"
            let change = (receiptOf submitted).Change.Value
            let readsBefore = storage.ReadCount "Grace.Library.Control.v2"

            let! anchored = actor.GetAnchoredCatalog "anchor-read"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(LibraryTokens.tryCursor tokenKey repositoryId change.Item.LastChangeCursor, Is.EqualTo(Some 1L))
                    Assert.That(anchored.Anchor.CommittedCursor, Is.EqualTo(1L))
                    Assert.That(anchored.Anchor.CatalogVersion, Is.EqualTo(longRootCatalog.Version))
                    Assert.That(anchored.Catalog, Is.EqualTo(longRootCatalog))

                    Assert.That(
                        storage.ReadCount "Grace.Library.Control.v2"
                        - readsBefore,
                        Is.EqualTo(1),
                        "The anchor costs no read beyond the catalog."
                    ))
            )
        }

    /// #1114: a catalog change doesn't advance the cursor, so the anchored read after one names the new catalog version
    /// with the cursor unchanged.
    [<Test>]
    member _.AnchoredCatalogAfterCatalogChangeNamesNewVersionWithSameCursor() =
        task {
            let actor, _, provider = memoryActor (controlWith longRootCatalog 0L 0 0) ignore
            use _provider = provider

            let! _ = actor.Submit (createDirectory (Guid.NewGuid()) "photos") "user:test" authorization "corr-anchor-before"
            let! before = actor.GetAnchoredCatalog "anchor-before"

            let! changed = actor.ChangeCatalog true longRootCatalog.Version "Shared" operationId "add-shared" "user:test" authorization true "corr-anchor-add"

            let added =
                match changed with
                | Ok added -> added
                | Error reason -> failwith $"Adding a Library failed: {reason}"

            let! after = actor.GetAnchoredCatalog "anchor-after"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(added.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(before.Anchor.CommittedCursor, Is.EqualTo(1L))
                    Assert.That(after.Anchor.CommittedCursor, Is.EqualTo(before.Anchor.CommittedCursor))
                    Assert.That(after.Anchor.CatalogVersion, Is.EqualTo(added.LibraryCatalog.Version))
                    Assert.That(after.Anchor.CatalogVersion, Is.Not.EqualTo(before.Anchor.CatalogVersion))
                    Assert.That(after.Catalog, Is.EqualTo(added.LibraryCatalog)))
            )
        }

    /// A cursor ahead of the committed cursor, or one this repository didn't issue, is an error rather than "current".
    [<Test>]
    member _.ChangesRefuseCursorsTheServerDidNotIssueOrHasNotReached() =
        task {
            let actor, _, provider = memoryActor (controlWith longRootCatalog 3L 0 0) ignore
            use _provider = provider

            let! ahead = actor.GetChanges (LibraryTokens.cursor tokenKey repositoryId 5L) 100 "corr-ahead"
            let! foreign = actor.GetChanges (LibraryTokens.cursor tokenKey (Guid.NewGuid()) 1L) 100 "corr-foreign"
            let! unreadable = actor.GetChanges "not-a-cursor" 100 "corr-unreadable"
            let! missing = actor.GetChanges null 100 "corr-null"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(ahead, Is.EqualTo(Error LibraryCursorError.AheadOfServer: Result<LibraryChangePageDto, string>))
                    Assert.That(foreign, Is.EqualTo(Error LibraryCursorError.NotIssuedHere: Result<LibraryChangePageDto, string>))
                    Assert.That(unreadable, Is.EqualTo(Error LibraryCursorError.NotIssuedHere: Result<LibraryChangePageDto, string>))
                    Assert.That(missing, Is.EqualTo(Error LibraryCursorError.NotIssuedHere: Result<LibraryChangePageDto, string>)))
            )
        }

    /// Adding a Library is decided without loading any items; only removal needs to look at what's under a root.
    [<Test>]
    member _.AddingLibraryLoadsNoItems() =
        task {
            let catalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")
            let actor, storage, provider = memoryActor (controlWith catalog 0L 0 0) ignore
            use _provider = provider

            let! result = actor.ChangeCatalog true catalog.Version "Shared" operationId "add-shared" "user:test" authorization true "corr-add"

            match result with
            | Ok added ->
                Assert.That(added.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                Assert.That(added.LibraryCatalog.Libraries, Is.EqualTo([| "Shared" |]))

                let stored = storage.TryGet<LibraryControlDocument>("Grace.Library.Control.v2", repositoryId.ToString("D"))

                Assert.That(
                    stored
                    |> Option.map (fun control -> control.Catalog),
                    Is.EqualTo(Some added.LibraryCatalog)
                )
            | Error reason -> Assert.Fail($"Adding a Library failed: {reason}")
        }

    /// A created directory whose full path would pass 1,024 bytes is rejected; a shorter one is accepted.
    [<Test>]
    member _.CreateRejectsResultingPathOverLimit() =
        task {
            let actor, _, provider = memoryActor (controlWith longRootCatalog 0L 0 0) ignore
            use _provider = provider

            let! tooLong = actor.Submit (createDirectory (Guid.NewGuid()) (String.replicate 150 "n")) "user:test" authorization "corr-long"
            let! fits = actor.Submit (createDirectory (Guid.NewGuid()) (String.replicate 100 "n")) "user:test" authorization "corr-fits"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That((receiptOf tooLong).ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong))
                    Assert.That((receiptOf fits).Outcome, Is.EqualTo(OutcomeKind.Accepted)))
            )
        }

    /// Paths are measured and stored with the catalog's spelling of a root, even when the caller's spelling matches it
    /// case-insensitively but is shorter in UTF-8. Here the catalog root uses "ⱥ" (3 bytes) and the caller sends "Ⱥ"
    /// (2 bytes), so a 70-byte name fits under the caller's spelling but not under the catalog's.
    [<Test>]
    member _.RootSpellingFromCatalogDecidesPathLimitAndStoredParent() =
        task {
            let segment letter = String.replicate 80 letter

            let catalogRoot =
                [
                    segment "ⱥ"
                    segment "ⱥ"
                    segment "ⱥ"
                    segment "ⱥ"
                ]
                |> String.concat "/"

            let callerRoot =
                [
                    segment "Ⱥ"
                    segment "Ⱥ"
                    segment "Ⱥ"
                    segment "Ⱥ"
                ]
                |> String.concat "/"

            Assume.That(String.Equals(catalogRoot, callerRoot, StringComparison.OrdinalIgnoreCase), Is.True)

            let catalog = { longRootCatalog with Libraries = [| catalogRoot |] }
            let actor, _, provider = memoryActor (controlWith catalog 0L 0 0) ignore
            use _provider = provider
            let callerParent = { Kind = "root"; LibraryPath = Some callerRoot; ItemId = None }
            let storedParent = { Kind = "root"; LibraryPath = Some catalogRoot; ItemId = None }

            let create (name: string) = LibraryChangeCommand.CreateDirectory(Guid.NewGuid(), $"create-{name}", callerParent, name)

            let! tooLong = actor.Submit (create (String.replicate 70 "n")) "user:test" authorization "corr-spelling-long"
            let! fits = actor.Submit (create "short") "user:test" authorization "corr-spelling-fits"
            let accepted = receiptOf fits

            Assert.Multiple(
                Action (fun () ->
                    Assert.That((receiptOf tooLong).ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong))
                    Assert.That(accepted.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(accepted.Change.Value.Item.Namespace.Value.Parent, Is.EqualTo(storedParent)))
            )
        }

    /// #1111 decision 1: a catalog change rejects a change only when it affects that change's own root. A save the
    /// client captured before another Library was added is still accepted; a change outside every current Library isn't.
    [<Test>]
    member _.CatalogChangeRejectsOnlyChangesWhoseOwnRootIsGone() =
        task {
            let added = { longRootCatalog with Version = Guid.NewGuid(); Libraries = [| longRoot; "Added" |]; PreviousVersion = Some catalogVersion }

            let actor, _, provider = memoryActor (controlWith added 0L 0 0) ignore
            use _provider = provider

            let create parent (name: string) = LibraryChangeCommand.CreateDirectory(Guid.NewGuid(), $"create-{name}", parent, name)

            let gone = { Kind = "root"; LibraryPath = Some "Gone"; ItemId = None }
            let! kept = actor.Submit (create longRootParent "captured-before-addition") "user:test" authorization "corr-kept"
            let! outside = actor.Submit (create gone "outside") "user:test" authorization "corr-outside"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That((receiptOf kept).Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That((receiptOf outside).ReasonCode, Is.EqualTo(Some OutcomeKind.StalePolicy)))
            )
        }

    /// Renaming a file to a name that makes its full path pass 1,024 bytes is rejected.
    [<Test>]
    member _.RenameRejectsResultingPathOverLimit() =
        task {
            let fileId = Guid.NewGuid()
            let namespaceVersion = Guid.NewGuid()
            let file = liveItem fileId ItemKind.File longRootParent "short.txt" namespaceVersion

            let seed storage =
                seedItem storage file
                seedSlot storage { Parent = longRootParent; Name = "short.txt"; OccupantItemId = Some fileId }

            let actor, _, provider = memoryActor (controlWith longRootCatalog 1L 1 1) seed
            use _provider = provider

            let rename =
                LibraryChangeCommand.Rename(
                    Guid.NewGuid(),
                    "rename-long",
                    fileId,
                    { ItemId = fileId; ExpectedNamespaceVersion = namespaceVersion },
                    String.replicate 150 "r"
                )

            let! receipt = actor.Submit rename "user:test" authorization "corr-rename"
            Assert.That((receiptOf receipt).ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong))
        }

    /// Moving a file into a directory whose path leaves no room for its name is rejected.
    [<Test>]
    member _.MoveRejectsResultingPathOverLimit() =
        task {
            let directoryId = Guid.NewGuid()
            let fileId = Guid.NewGuid()
            let fileNamespace = Guid.NewGuid()
            let directory = liveItem directoryId ItemKind.Directory longRootParent (String.replicate 120 "d") (Guid.NewGuid())
            let file = liveItem fileId ItemKind.File longRootParent (String.replicate 30 "f") fileNamespace

            let seed storage =
                seedItem storage directory
                seedItem storage file

            let actor, _, provider = memoryActor (controlWith longRootCatalog 2L 2 2) seed
            use _provider = provider

            let move =
                LibraryChangeCommand.Move(
                    Guid.NewGuid(),
                    "move-long",
                    fileId,
                    { ItemId = fileId; ExpectedNamespaceVersion = fileNamespace },
                    { Kind = "item"; LibraryPath = None; ItemId = Some directoryId }
                )

            let! receipt = actor.Submit move "user:test" authorization "corr-move"
            Assert.That((receiptOf receipt).ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong))
        }

    /// One capacity rule: a change is refused only when it would add an item record or a slot record past the limit.
    [<Test>]
    member _.RecordCapacityCountsOnlyRecordsAChangeAdds() =
        let full = LibraryDecision.MaximumRecordCount

        Assert.Multiple(
            Action (fun () ->
                Assert.That(LibraryDecision.exceedsRecordCapacity full 0 true false, Is.True)
                Assert.That(LibraryDecision.exceedsRecordCapacity 0 full false true, Is.True)
                Assert.That(LibraryDecision.exceedsRecordCapacity 0 full true false, Is.False)
                Assert.That(LibraryDecision.exceedsRecordCapacity full full false false, Is.False)
                Assert.That(LibraryDecision.exceedsRecordCapacity (full - 1) (full - 1) true true, Is.False))
        )

    /// At slot capacity, a create that needs a new slot record is refused, and one that reuses a vacated slot is not.
    [<Test>]
    member _.CreateAtSlotCapacityFollowsSharedRule() =
        task {
            let reusedName = "reused"

            let seed storage = seedSlot storage { Parent = longRootParent; Name = reusedName; OccupantItemId = None }

            let actor, _, provider = memoryActor (controlWith longRootCatalog 0L 0 LibraryDecision.MaximumRecordCount) seed
            use _provider = provider

            let! newSlot = actor.Submit (createDirectory (Guid.NewGuid()) "fresh") "user:test" authorization "corr-fresh"
            let! reused = actor.Submit (createDirectory (Guid.NewGuid()) reusedName) "user:test" authorization "corr-reused"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Result.isError newSlot, Is.True, "A new slot record past the limit must be refused.")
                    Assert.That((receiptOf reused).Outcome, Is.EqualTo(OutcomeKind.Accepted)))
            )
        }


    /// #1127: two copies that create the same folder end with one. The later create is accepted as a change of the folder
    /// already there: same item, same namespace, only the last-change cursor moves, and no record is added, so it's
    /// accepted even when the repository is at its record limit. Resubmitting it returns the same receipt.
    [<Test>]
    member _.SameNameFolderCreateMergesIntoTheFolderAlreadyThere() =
        task {
            let folderId = Guid.NewGuid()
            let namespaceVersion = Guid.NewGuid()
            let folder = liveItem folderId ItemKind.Directory longRootParent "Photos" namespaceVersion
            let full = LibraryDecision.MaximumRecordCount
            let actor, storage, provider = memoryActor (controlWith longRootCatalog 1L full full) (fun storage -> seedOccupant storage folder)
            use _provider = provider
            let operation = Guid.NewGuid()

            let! first = actor.Submit (createDirectory operation "photos") "user:test" authorization "corr-merge"
            let! again = actor.Submit (createDirectory operation "photos") "user:test" authorization "corr-merge-again"
            let receipt = receiptOf first
            let change = receipt.Change.Value
            let control = storedControl storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(change.OperationId, Is.EqualTo(operation))
                    Assert.That(change.ChangeKind, Is.EqualTo(ChangeKind.CreateDirectory))
                    Assert.That(change.Conflict, Is.EqualTo(None: LibraryConflictProvenanceDto option))
                    Assert.That(change.Item, Is.EqualTo({ folder with LastChangeCursor = LibraryTokens.cursor tokenKey repositoryId 2L }))
                    Assert.That(control.CommittedCursor, Is.EqualTo(2L))
                    Assert.That(control.ItemRecordCount, Is.EqualTo(full))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(full))
                    Assert.That(receiptOf again, Is.EqualTo(receipt)))
            )
        }

    /// #1127: a create whose name holds something it can't merge with keeps both. Here a folder meets a file of the same
    /// name, and the first conflict-copy name is taken too, so the folder lands at the next attempt, named by its own
    /// operation, with the file as its origin. Resubmitting returns the same receipt.
    [<Test>]
    member _.CreateWhereItCannotMergeKeepsBothAsAConflictCopy() =
        task {
            let fileId = Guid.NewGuid()
            let file = liveItem fileId ItemKind.File longRootParent "Photos" (Guid.NewGuid())
            let operation = Guid.NewGuid()
            let firstChoice = Grace.Shared.Validation.Library.conflictName longRoot "Photos" operation 0
            let taken = liveItem (Guid.NewGuid()) ItemKind.File longRootParent firstChoice (Guid.NewGuid())

            let seed storage =
                seedOccupant storage file
                seedOccupant storage taken

            let actor, storage, provider = memoryActor (controlWith longRootCatalog 2L 2 2) seed
            use _provider = provider

            let! first = actor.Submit (createDirectory operation "Photos") "user:test" authorization "corr-conflict"
            let! again = actor.Submit (createDirectory operation "Photos") "user:test" authorization "corr-conflict-again"
            let receipt = receiptOf first
            let item = receipt.Change.Value.Item
            let control = storedControl storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy))
                    Assert.That(receipt.Change.Value.ChangeKind, Is.EqualTo(ChangeKind.CreateDirectory))
                    Assert.That(item.ItemKind, Is.EqualTo(ItemKind.Directory))
                    Assert.That(item.ItemId, Is.EqualTo(LibraryDecision.deterministicGuid repositoryId operation "item"))
                    Assert.That(item.Namespace.Value.Parent, Is.EqualTo(longRootParent))
                    Assert.That(item.Namespace.Value.Name, Is.EqualTo(Grace.Shared.Validation.Library.conflictName longRoot "Photos" operation 1))

                    Assert.That(
                        receipt.Change.Value.Conflict,
                        Is.EqualTo(Some { OriginalItemId = fileId; BaseContentVersionId = None; BaseContentRevision = None })
                    )

                    Assert.That(control.ItemRecordCount, Is.EqualTo(3))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(3))
                    Assert.That(receiptOf again, Is.EqualTo(receipt)))
            )
        }

    /// #1134: Grace's name identity rule keeps the original spelling's distinctions. Photos and PHOTOS are one name; S and
    /// ſ (U+017F), and I and ı (U+0131), are two, for sibling names and for root parents. Pairs whose case mapping some
    /// hosts' ICU doesn't know yet, such as U+019B and U+A7DC, are one name on every host, because the pinned
    /// table decides them, not the host.
    [<Test>]
    member _.SlotKeyFollowsThePinnedNameIdentityRule() =
        let rootParent path = { Kind = "root"; LibraryPath = Some path; ItemId = None }
        let media = rootParent "Media"
        let key = LibraryDecision.slotKey

        Assert.Multiple(
            Action (fun () ->
                Assert.That(key media "ſ", Is.Not.EqualTo(key media "S"))
                Assert.That(key media "ı", Is.Not.EqualTo(key media "I"))
                Assert.That(key media "PHOTOS", Is.EqualTo(key media "Photos"))
                Assert.That(key (rootParent "ſ") "Photos", Is.Not.EqualTo(key (rootParent "S") "Photos"))
                Assert.That(key (rootParent "MEDIA") "Photos", Is.EqualTo(key media "Photos"))
                Assert.That(key media "\u019B", Is.EqualTo(key media "\uA7DC"))
                Assert.That(key media "\uA7CF", Is.EqualTo(key media "\uA7CE"))
                Assert.That(key media "\uA7D3", Is.EqualTo(key media "\uA7D2"))
                Assert.That(key media "\uA7D5", Is.EqualTo(key media "\uA7D4"))
                Assert.That(LibraryDecision.sameName "ſ" "S", Is.False)
                Assert.That(LibraryDecision.sameName "Photos" "PHOTOS", Is.True)
                Assert.That(LibraryDecision.sameName "\u019B" "\uA7DC", Is.True)
                Assert.That(LibraryDecision.parentsEqual (rootParent "media") media, Is.True)
                Assert.That(LibraryDecision.parentsEqual (rootParent "ſ") (rootParent "S"), Is.False))
        )

    /// #1134: the generated table records where it came from and holds exactly what the rule promises: every simple
    /// uppercase mapping of Unicode 17.0.0's UnicodeData.txt except the two that take a non-ASCII letter to an ASCII one.
    [<Test>]
    member _.NameIdentityTableIsPinnedToItsSource() =
        let pairs =
            LibraryNameIdentityTable.Mappings.Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun pair ->
                let parts = pair.Split(':')
                Convert.ToInt32(parts[0], 16), Convert.ToInt32(parts[1], 16))

        let codePoints = pairs |> Array.map fst

        Assert.Multiple(
            Action (fun () ->
                Assert.That(LibraryNameIdentityTable.RuleVersion, Is.EqualTo(1))
                Assert.That(LibraryNameIdentityTable.UnicodeVersion, Is.EqualTo("17.0.0"))
                Assert.That(LibraryNameIdentityTable.SourceFile, Is.EqualTo("https://www.unicode.org/Public/17.0.0/ucd/UnicodeData.txt"))
                Assert.That(LibraryNameIdentityTable.SourceSha256, Is.EqualTo("2e1efc1dcb59c575eedf5ccae60f95229f706ee6d031835247d843c11d96470c"))
                Assert.That(pairs.Length, Is.EqualTo(LibraryNameIdentityTable.MappingCount))
                Assert.That(pairs.Length, Is.EqualTo(1503))
                Assert.That(codePoints, Is.Ordered.Ascending)
                Assert.That(codePoints, Is.Unique)

                Assert.That(
                    pairs
                    |> Array.filter (fun (codePoint, upper) -> codePoint > 0x7F && upper <= 0x7F),
                    Is.Empty
                )

                Assert.That(
                    pairs
                    |> Array.filter (fun (codePoint, upper) -> codePoint = upper),
                    Is.Empty
                )

                Assert.That(codePoints, Does.Not.Contain(0x017F))
                Assert.That(codePoints, Does.Not.Contain(0x0131))
                Assert.That(pairs, Does.Contain((0x0073, 0x0053)))
                Assert.That(pairs, Does.Contain((0x019B, 0xA7DC)))
                Assert.That(pairs, Does.Contain((0xA7CF, 0xA7CE)))
                Assert.That(pairs, Does.Contain((0x10D70, 0x10D50))))
        )

    /// #1134: checks every Unicode scalar value that makes a valid one-character name, not a sample. Two such names share
    /// a slot key exactly when the pinned table gives them the same identity. The rule maps one code point at a time, so
    /// longer names follow. The test also lists every group of names that the host's OrdinalIgnoreCase, the comparison
    /// slot keys used before, judges differently from the pinned rule. That list depends on the host's ICU; the keys
    /// don't.
    [<Test>]
    member _.EveryOneCharacterNameSharesAKeyExactlyWithTheNamesThePinnedRuleCallsEqual() =
        let rootParent path = { Kind = "root"; LibraryPath = Some path; ItemId = None }
        let pinnedUppercase = Dictionary<int, int>()

        for pair in LibraryNameIdentityTable.Mappings.Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries) do
            let parts = pair.Split(':')
            pinnedUppercase.Add(Convert.ToInt32(parts[0], 16), Convert.ToInt32(parts[1], 16))

        let pinnedIdentity (name: string) =
            name.EnumerateRunes()
            |> Seq.map (fun rune ->
                match pinnedUppercase.TryGetValue rune.Value with
                | true, upper -> Rune(upper).ToString()
                | false, _ -> rune.ToString())
            |> String.concat ""

        let media = rootParent "Media"
        let keyByIdentity = Dictionary<string, string>(StringComparer.Ordinal)
        let identityByKey = Dictionary<string, string>(StringComparer.Ordinal)
        let firstByOrdinalIgnoreCase = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        let firstByIdentity = Dictionary<string, string>(StringComparer.Ordinal)
        let mismatches = List<string>()
        let oldRuleDisagreements = List<string>()
        let mutable checkedNames = 0

        // Normalization throws, rather than returning an error, for some code points such as noncharacters. Those can't
        // name a slot, so they are skipped here.
        let tryNormalizeName text =
            try
                Library.normalizeName text
            with
            | :? ArgumentException as ex -> Error ex.Message

        let codePoints (name: string) =
            name.EnumerateRunes()
            |> Seq.map (fun rune -> $"U+{rune.Value:X4}")
            |> String.concat " "

        for scalar in 0..0x10FFFF do
            if Rune.IsValid scalar then
                match tryNormalizeName (Rune(scalar).ToString()) with
                | Ok name ->
                    checkedNames <- checkedNames + 1
                    let identity = pinnedIdentity name
                    let key = LibraryDecision.slotKey media name

                    match keyByIdentity.TryGetValue identity with
                    | true, existing when existing <> key -> mismatches.Add($"U+{scalar:X4} has a different key from a name the table calls equal.")
                    | true, _ -> ()
                    | false, _ -> keyByIdentity[identity] <- key

                    match identityByKey.TryGetValue key with
                    | true, other when other <> identity -> mismatches.Add($"U+{scalar:X4} shares a key with a name the table calls different.")
                    | true, _ -> ()
                    | false, _ -> identityByKey[key] <- identity

                    match firstByOrdinalIgnoreCase.TryGetValue name with
                    | true, first when pinnedIdentity first <> identity ->
                        oldRuleDisagreements.Add($"{codePoints first} = {codePoints name} to OrdinalIgnoreCase, different to the rule")
                    | true, _ -> ()
                    | false, _ -> firstByOrdinalIgnoreCase[name] <- name

                    match firstByIdentity.TryGetValue identity with
                    | true, first when not (String.Equals(first, name, StringComparison.OrdinalIgnoreCase)) ->
                        oldRuleDisagreements.Add($"{codePoints first} = {codePoints name} to the rule, different to OrdinalIgnoreCase")
                    | true, _ -> ()
                    | false, _ -> firstByIdentity[identity] <- name
                | Error _ -> ()

        TestContext.Out.WriteLine($"{oldRuleDisagreements.Count} groups where this host's OrdinalIgnoreCase and the pinned rule disagree:")

        for disagreement in oldRuleDisagreements do
            TestContext.Out.WriteLine(disagreement)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(checkedNames, Is.GreaterThan(1000000))
                Assert.That(mismatches, Is.Empty, $"{mismatches.Count} characters don't follow the pinned rule."))
        )

    /// #1134: slot keys are durable record addresses, so every process computes the same key for the same spelling, under
    /// any culture or globalization mode. The expected keys are pinned, which also catches a key built from a
    /// process-seeded hash or from the host's casing data. The names include pairs some hosts' ICU doesn't case yet.
    [<Test>]
    member _.SlotKeysAreTheSameInEveryProcess() =
        let rootParent path = { Kind = "root"; LibraryPath = Some path; ItemId = None }
        let media = rootParent "Media"
        let folder = { Kind = "item"; LibraryPath = None; ItemId = Some(Guid.Parse("0d4b3bd5-1f0e-4f4b-9a55-6c5d2c4f1e7a")) }

        let cases =
            [
                "Media/Photos", media, "Photos", "08c4f970b88d04abee849ba367a2ed0f277006e274ad89b3ab56043a9614f3eb"
                "Media/PHOTOS", media, "PHOTOS", "08c4f970b88d04abee849ba367a2ed0f277006e274ad89b3ab56043a9614f3eb"
                "Media/photos", media, "photos", "08c4f970b88d04abee849ba367a2ed0f277006e274ad89b3ab56043a9614f3eb"
                "MEDIA/Photos", rootParent "MEDIA", "Photos", "08c4f970b88d04abee849ba367a2ed0f277006e274ad89b3ab56043a9614f3eb"
                "Media/S", media, "S", "c112bd9c8fa5d2e9736fadf79721becd3e63688c2a2b5a4e27266f0e36342f8e"
                "Media/s", media, "s", "c112bd9c8fa5d2e9736fadf79721becd3e63688c2a2b5a4e27266f0e36342f8e"
                "Media/ſ", media, "ſ", "5c0c30d46d1cfbc6ede0619817457c26e2c6f2f0c17149bf4a2dab696f49f61b"
                "ſ/Photos", rootParent "ſ", "Photos", "81982b1880a247d98dc5a2e734983d3baafb8f79ee20f72bf78c09cb029eb7e2"
                "Media/Ärger", media, "Ärger", "5df36a64f79e92e5523bd4f10d7a3a7ae8eb4f69a62ad746e5c5906fa3f65c2c"
                "Media/ÄRGER", media, "ÄRGER", "5df36a64f79e92e5523bd4f10d7a3a7ae8eb4f69a62ad746e5c5906fa3f65c2c"
                "Media/Garay capital", media, Rune(0x10D50).ToString(), "a22e83dbbbf4e87bb97c26734fc6f5ad6f0a344f3828dd67672668e6f30bcc73"
                "Media/Garay small", media, Rune(0x10D70).ToString(), "a22e83dbbbf4e87bb97c26734fc6f5ad6f0a344f3828dd67672668e6f30bcc73"
                "Media/U+019B", media, "\u019B", "a40c55dd86f33dfb9f1164fa4a749efbd22466f90c05386fb3eba009c1a3c4c5"
                "Media/U+A7DC", media, "\uA7DC", "a40c55dd86f33dfb9f1164fa4a749efbd22466f90c05386fb3eba009c1a3c4c5"
                "Media/U+A7CE", media, "\uA7CE", "eb0c1885464b321d969529298e9ee18207dc8ace0daee4afa47255824b8bca31"
                "Media/U+A7CF", media, "\uA7CF", "eb0c1885464b321d969529298e9ee18207dc8ace0daee4afa47255824b8bca31"
                "folder/写真", folder, "写真", "fc6578db8c46bf144d1d1e9883bb7d416e940faf956795b233d42c28e3cc3a2c"
            ]

        Assert.Multiple(
            Action (fun () ->
                for label, parent, name, expected in cases do
                    let actual = LibraryDecision.slotKey parent name
                    TestContext.Out.WriteLine($"{label} {actual}")
                    Assert.That(actual, Is.EqualTo(expected), label))
        )

    /// #1134: the current culture never changes a slot key. Turkish and Lithuanian have their own casing
    /// rules for i and I, and Greek for sigma, so a key that went through culture-aware casing would move here.
    [<TestCase("")>]
    [<TestCase("tr-TR")>]
    [<TestCase("lt-LT")>]
    [<TestCase("el-GR")>]
    member _.SlotKeysDontDependOnTheCurrentCulture(cultureName: string) =
        let rootParent path = { Kind = "root"; LibraryPath = Some path; ItemId = None }

        let names =
            [
                "Photos"
                "IMAGE"
                "image"
                "ıI"
                "İi"
                "ſS"
                "ΣΑΣ"
                "σας"
                "\u019B\uA7DC"
            ]

        let media = rootParent "Media"
        let underInvariant = names |> List.map (LibraryDecision.slotKey media)
        // A process in globalization-invariant mode has only the invariant culture, so there is nothing to switch to.
        let culture =
            try
                Globalization.CultureInfo.GetCultureInfo(cultureName)
            with
            | :? Globalization.CultureNotFoundException ->
                Assert.Inconclusive($"This process can't create the {cultureName} culture.")
                Globalization.CultureInfo.InvariantCulture

        let savedCulture = Globalization.CultureInfo.CurrentCulture
        let savedUiCulture = Globalization.CultureInfo.CurrentUICulture

        try
            Globalization.CultureInfo.CurrentCulture <- culture
            Globalization.CultureInfo.CurrentUICulture <- culture
            let underCulture = names |> List.map (LibraryDecision.slotKey media)
            Assert.That(underCulture, Is.EqualTo(underInvariant))
        finally
            Globalization.CultureInfo.CurrentCulture <- savedCulture
            Globalization.CultureInfo.CurrentUICulture <- savedUiCulture

    /// #1134: a slot key starts with the version of the name identity rule. A key made under any other version of the
    /// rule is a different address, so a record written under another version is never read as this version's slot for
    /// a name that version may judge differently. Changing the rule version therefore re-keys every slot, which needs a
    /// data reset or a migration.
    [<Test>]
    member _.SlotKeyCarriesTheNameIdentityRuleVersion() =
        let rootParent path = { Kind = "root"; LibraryPath = Some path; ItemId = None }
        let media = rootParent "Media"
        let identity = LibraryDecision.slotIdentity media "Photos"
        let currentVersion = $"name-rule:{LibraryNameIdentityTable.RuleVersion}"
        let encodedVersion = $"{currentVersion.Length}:{currentVersion}"

        let keyUnder (version: int) =
            let otherVersion = $"name-rule:{version}"

            identity.Replace(encodedVersion, $"{otherVersion.Length}:{otherVersion}")
            |> Encoding.UTF8.GetBytes
            |> Security.Cryptography.SHA256.HashData
            |> Convert.ToHexString
            |> fun value -> value.ToLowerInvariant()

        Assert.Multiple(
            Action (fun () ->
                Assert.That(identity, Does.StartWith(encodedVersion))
                Assert.That(keyUnder LibraryNameIdentityTable.RuleVersion, Is.EqualTo(LibraryDecision.slotKey media "Photos"))
                Assert.That(keyUnder 2, Is.Not.EqualTo(LibraryDecision.slotKey media "Photos"))
                Assert.That(keyUnder 0, Is.Not.EqualTo(LibraryDecision.slotKey media "Photos")))
        )

    /// #1134: a slot record found at a name's key whose stored name the rule calls a different name is never treated as
    /// that name's slot. Here the record says ſ but sits at S's key, as a record written under an older rule that folded
    /// ſ into S would. The create fails loudly instead of overwriting the record or placing S on top of ſ.
    [<Test>]
    member _.SlotRecordForANameTheRuleCallsDifferentIsNeverTakenForThisName() =
        task {
            let longS = liveItem (Guid.NewGuid()) ItemKind.Directory longRootParent "ſ" (Guid.NewGuid())

            let seed (storage: LibraryMemoryTestStorage) =
                seedItem storage longS

                storage.Store(
                    "Grace.Library.Slot.v2",
                    LibraryRecords.key [ repositoryId.ToString("D")
                                         "slot"
                                         LibraryDecision.slotKey longRootParent "S" ],
                    { SchemaVersion = 1; Slot = { Parent = longRootParent; Name = "ſ"; OccupantItemId = Some longS.ItemId }; LastCursor = 1L }
                )

            let actor, storage, provider = memoryActor (controlWith longRootCatalog 1L 1 1) seed
            use _provider = provider

            let! failure =
                task {
                    try
                        let! _ = actor.Submit (createDirectory (Guid.NewGuid()) "S") "user:test" authorization "corr-folded-record"
                        return None
                    with
                    | ex -> return Some ex
                }

            let control = storedControl storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(failure.IsSome, Is.True, "The create must fail.")
                    Assert.That(failure.Value.Message, Does.Contain("slot hash collision"))
                    Assert.That(control.CommittedCursor, Is.EqualTo(1L))
                    Assert.That(control.ItemRecordCount, Is.EqualTo(1))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(1)))
            )
        }

    /// #1134: S and ſ are different names under the rule, as they are on Windows, so each gets its own slot and both
    /// creates are accepted. Creating s afterward lands on the slot S already holds, so it adds no slot. These are actor
    /// identity assertions; whether a local filesystem can hold both names is a separate client check.
    [<Test>]
    member _.SiblingsThatOnlyToUpperInvariantFoldsTogetherEachGetASlot() =
        task {
            let actor, storage, provider = memoryActor (controlWith longRootCatalog 0L 0 0) ignore
            use _provider = provider

            let! upper = actor.Submit (createDirectory (Guid.NewGuid()) "S") "user:test" authorization "corr-upper-s"
            let! longS = actor.Submit (createDirectory (Guid.NewGuid()) "ſ") "user:test" authorization "corr-long-s"
            let! lower = actor.Submit (createDirectory (Guid.NewGuid()) "s") "user:test" authorization "corr-lower-s"
            let control = storedControl storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That((receiptOf upper).Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That((receiptOf longS).Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That((receiptOf lower).Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(2), "s shares S's slot; ſ has its own.")
                    Assert.That(control.ItemRecordCount, Is.EqualTo(2), "Creating directory s merges into directory S."))
            )
        }

    /// #1134: renaming a file between two spellings the pinned rule calls one name is a case-only rename, on every host.
    /// U+019B and U+A7DC are one name under the rule even where the host's ICU doesn't pair them, so the rename meets
    /// the slot the file already holds and is refused like Photos to PHOTOS, and no second slot appears. A host comparer
    /// that didn't pair them would have moved the file to a second slot for the same name.
    [<Test>]
    member _.RenameBetweenSpellingsThePinnedRuleCallsEqualFindsTheSameSlot() =
        task {
            let rename (fromName: string) (toName: string) =
                task {
                    let namespaceVersion = Guid.NewGuid()
                    let file = liveItem (Guid.NewGuid()) ItemKind.File longRootParent fromName namespaceVersion
                    let actor, storage, provider = memoryActor (controlWith longRootCatalog 1L 1 1) (fun storage -> seedOccupant storage file)
                    use _provider = provider

                    let command =
                        LibraryChangeCommand.Rename(
                            Guid.NewGuid(),
                            $"rename-{toName}",
                            file.ItemId,
                            { ItemId = file.ItemId; ExpectedNamespaceVersion = namespaceVersion },
                            toName
                        )

                    let! receipt = actor.Submit command "user:test" authorization $"corr-rename-{toName}"
                    return receiptOf receipt, storedControl storage
                }

            let! lambda, lambdaControl = rename "\u019B" "\uA7DC"
            let! photos, photosControl = rename "Photos" "PHOTOS"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(lambda.ReasonCode, Is.EqualTo(Some RejectionReason.SlotOccupied))
                    Assert.That(lambdaControl.SlotRecordCount, Is.EqualTo(1))
                    Assert.That(lambdaControl.CommittedCursor, Is.EqualTo(1L))
                    Assert.That(photos.ReasonCode, Is.EqualTo(Some RejectionReason.SlotOccupied), "The same refusal as a case-only rename.")
                    Assert.That(photosControl.SlotRecordCount, Is.EqualTo(1)))
            )
        }

    /// #1134: a root parent's identity in a slot key goes through the same rule, so two spellings of one configured root
    /// lead to one slot. Creating PHOTOS under MEDIA after Photos under media merges into the first folder.
    [<Test>]
    member _.RootSpellingsThePinnedRuleCallsEqualLeadToOneSlot() =
        task {
            let catalog = { longRootCatalog with Libraries = [| "Media" |] }
            let actor, storage, provider = memoryActor (controlWith catalog 0L 0 0) ignore
            use _provider = provider

            let rootParent path = { Kind = "root"; LibraryPath = Some path; ItemId = None }

            let create root (name: string) = LibraryChangeCommand.CreateDirectory(Guid.NewGuid(), $"create-{root}-{name}", rootParent root, name)

            let! first = actor.Submit (create "media" "Photos") "user:test" authorization "corr-root-lower"
            let! second = actor.Submit (create "MEDIA" "PHOTOS") "user:test" authorization "corr-root-upper"
            let control = storedControl storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That((receiptOf first).Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That((receiptOf second).Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(1))
                    Assert.That(control.ItemRecordCount, Is.EqualTo(1)))
            )
        }

    /// #1134: the catalog refuses a root that the pinned rule calls the same path as, or a path inside, a configured root.
    /// U+019B and U+A7DC are one name under the rule even where the host's ICU doesn't pair them, so admitting both would
    /// put two roots in one slot namespace. S and ſ (U+017F) are two names under the rule and stay two roots.
    [<Test>]
    member _.CatalogRefusesARootThePinnedRuleCallsAConfiguredRoot() =
        task {
            let catalog = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "user:test")
            let actor, _, provider = memoryActor (controlWith catalog 0L 0 0) ignore
            use _provider = provider
            let mutable version = catalog.Version

            let add (root: string) =
                task {
                    let operation = Guid.NewGuid()
                    let! result = actor.ChangeCatalog true version root operation $"add-{operation:N}" "user:test" authorization true $"corr-{operation:N}"

                    match result with
                    | Ok change ->
                        version <- change.LibraryCatalog.Version
                        return change
                    | Error reason -> return failwith $"ChangeCatalog failed: {reason}"
                }

            let! lambda = add "ƛ"
            let! alias = add "Ƛ"
            let! inside = add "Ƛ/Photos"
            let! upper = add "S"
            let! longS = add "ſ"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(lambda.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(alias.ReasonCode, Is.EqualTo(Some CatalogRejectionReason.LibraryOverlap), "U+A7DC is U+019B under the rule.")
                    Assert.That(inside.ReasonCode, Is.EqualTo(Some CatalogRejectionReason.LibraryOverlap), "U+A7DC/Photos is inside U+019B.")
                    Assert.That(upper.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(longS.Outcome, Is.EqualTo(OutcomeKind.Accepted), "ſ and S are two names under the rule.")
                    Assert.That(longS.LibraryCatalog.Libraries, Is.EquivalentTo([| "ƛ"; "S"; "ſ" |])))
            )
        }

    /// #1134: a configured root is found by any spelling the pinned rule calls its name, and items under it record the
    /// catalog's spelling. With U+019B configured, creating Photos under U+A7DC lands in U+019B, and creating Photos under
    /// U+019B afterwards merges into that same folder.
    [<Test>]
    member _.RootSpellingThePinnedRuleCallsEqualResolvesToTheConfiguredRoot() =
        task {
            let catalog = { longRootCatalog with Libraries = [| "ƛ" |] }
            let actor, storage, provider = memoryActor (controlWith catalog 0L 0 0) ignore
            use _provider = provider
            let rootParent path = { Kind = "root"; LibraryPath = Some path; ItemId = None }

            let create root (name: string) =
                let operation = Guid.NewGuid()
                LibraryChangeCommand.CreateDirectory(operation, $"create-{operation:N}", rootParent root, name)

            let! viaAlias = actor.Submit (create "Ƛ" "Photos") "user:test" authorization "corr-root-alias"
            let! viaCatalog = actor.Submit (create "ƛ" "Photos") "user:test" authorization "corr-root-catalog"
            let viaAlias = receiptOf viaAlias
            let viaCatalog = receiptOf viaCatalog
            let control = storedControl storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(viaAlias.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(viaAlias.Change.Value.Item.Namespace.Value.Parent.LibraryPath, Is.EqualTo(Some "ƛ"))
                    Assert.That(viaCatalog.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(viaCatalog.Change.Value.Item.ItemId, Is.EqualTo(viaAlias.Change.Value.Item.ItemId))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(1))
                    Assert.That(control.ItemRecordCount, Is.EqualTo(1)))
            )
        }

    /// #1134 compatibility limit, not a migration: a slot record written by an earlier build sits at the address that
    /// build computed, and this build never reads that address. The legacy address below is main's slot key before
    /// #1134 (both parts ToUpperInvariant, no rule version). Through the production paths, the legacy name looks vacant,
    /// so a create adds a second item under the same name; the record-count capacity still counts the legacy record; and
    /// deleting the legacy item by its ID vacates the slot that now belongs to the duplicate, which stays live.
    [<Test>]
    member _.LegacySlotRecordIsNotFoundUnderTheVersionedKey() =
        task {
            let legacySlotKey (root: string) (name: string) =
                let encode (value: string) = $"{Encoding.UTF8.GetByteCount value}:{value}"

                encode (
                    "root:"
                    + root
                        .Normalize(NormalizationForm.FormC)
                        .ToUpperInvariant()
                )
                + encode (
                    name
                        .Normalize(NormalizationForm.FormC)
                        .ToUpperInvariant()
                )
                |> Encoding.UTF8.GetBytes
                |> Security.Cryptography.SHA256.HashData
                |> Convert.ToHexString
                |> fun value -> value.ToLowerInvariant()

            let slotRecord key =
                let storageKey =
                    LibraryRecords.key [ repositoryId.ToString("D")
                                         "slot"
                                         key ]

                fun (storage: LibraryMemoryTestStorage) -> storage.TryGet<LibraryCurrentSlotDocument>("Grace.Library.Slot.v2", storageKey)

            let legacyKey = legacySlotKey longRoot "Photos"
            let currentKey = LibraryDecision.slotKey longRootParent "Photos"
            let legacyVersion = Guid.NewGuid()
            let legacyContent = { ContentVersionId = Guid.NewGuid(); Blake3Hash = "blake3"; Sha256Hash = "sha256"; Size = 1L; CreatedAt = timestamp }

            let legacy =
                { liveItem (Guid.NewGuid()) ItemKind.File longRootParent "Photos" legacyVersion with
                    Content = Some legacyContent
                    ContentRevision = Some "cursor-1"
                }

            let seed (storage: LibraryMemoryTestStorage) =
                seedItem storage legacy

                storage.Store(
                    "Grace.Library.Slot.v2",
                    LibraryRecords.key [ repositoryId.ToString("D")
                                         "slot"
                                         legacyKey ],
                    { SchemaVersion = 1; Slot = { Parent = longRootParent; Name = "Photos"; OccupantItemId = Some legacy.ItemId }; LastCursor = 1L }
                )

            let actor, storage, provider = memoryActor (controlWith longRootCatalog 1L 1 1) seed
            use _provider = provider

            let! created = actor.Submit (createDirectory (Guid.NewGuid()) "Photos") "user:test" authorization "corr-legacy-create"
            let created = receiptOf created
            let duplicateId = created.Change.Value.Item.ItemId
            let afterCreate = storedControl storage

            let delete =
                LibraryChangeCommand.Delete(
                    Guid.NewGuid(),
                    "delete-legacy",
                    legacy.ItemId,
                    { ItemId = legacy.ItemId; ExpectedNamespaceVersion = legacyVersion },
                    Some { ItemId = legacy.ItemId; ExpectedContentVersionId = legacyContent.ContentVersionId; ExpectedContentRevision = "cursor-1" }
                )

            let! deleted = actor.Submit delete "user:test" authorization "corr-legacy-delete"
            let deleted = receiptOf deleted
            let currentSlot = slotRecord currentKey storage
            let legacySlot = slotRecord legacyKey storage

            let duplicate =
                storage.TryGet<LibraryCurrentItemDocument>(
                    "Grace.Library.Item.v2",
                    LibraryRecords.key [ repositoryId.ToString("D")
                                         "item"
                                         duplicateId.ToString("D") ]
                )

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(legacyKey, Is.Not.EqualTo(currentKey))
                    // Lookup: the legacy name looks vacant, so the create makes a second item named Photos.
                    Assert.That(created.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(duplicateId, Is.Not.EqualTo(legacy.ItemId))
                    // Capacity: the legacy record still counts.
                    Assert.That(afterCreate.SlotRecordCount, Is.EqualTo(2))
                    Assert.That(afterCreate.ItemRecordCount, Is.EqualTo(2))
                    // Delete by item ID: the legacy item's delete vacates the duplicate's slot; the duplicate stays live.
                    Assert.That(deleted.Outcome, Is.EqualTo(OutcomeKind.Accepted), $"%A{deleted.ReasonCode}")

                    Assert.That(
                        currentSlot
                        |> Option.map (fun record -> record.Slot.OccupantItemId),
                        Is.EqualTo(Some(None: LibraryItemId option))
                    )

                    Assert.That(
                        duplicate
                        |> Option.map (fun record -> record.Item.Tombstone.IsNone),
                        Is.EqualTo(Some true)
                    )
                    // The legacy record is never touched.
                    Assert.That(
                        legacySlot
                        |> Option.map (fun record -> record.Slot.OccupantItemId),
                        Is.EqualTo(Some(Some legacy.ItemId))
                    ))
            )
        }

    /// #1134: an edit of a deleted file finds the root it was deleted from the way create finds a root. The file was
    /// deleted under U+019B; that root was removed and U+A7DC, the same name under the pinned rule, configured. The
    /// restore takes U+A7DC as the file's live root instead of calling the file's folder gone. This test actor has no
    /// upload sessions, so a full record count stops the restore at its slot check, before the upload is read; a
    /// restore that never found its root stops earlier, as ItemTombstoned.
    [<Test>]
    member _.RestoreFindsItsRootByThePinnedRule() =
        task {
            let restoreUnder (configuredRoot: string) =
                task {
                    let deletedFrom = { Kind = "root"; LibraryPath = Some "ƛ"; ItemId = None }
                    let content = { ContentVersionId = Guid.NewGuid(); Blake3Hash = "blake3"; Sha256Hash = "sha256"; Size = 1L; CreatedAt = timestamp }

                    let deleted =
                        { liveItem (Guid.NewGuid()) ItemKind.File deletedFrom "notes.txt" (Guid.NewGuid()) with
                            Namespace = None
                            Content = Some content
                            ContentRevision = Some "cursor-1"
                            Tombstone =
                                Some
                                    {
                                        DeletedAt = timestamp
                                        DeletedBy = "user:test"
                                        DeleteCursor = "cursor-1"
                                        LastNamespace = { Parent = deletedFrom; Name = "notes.txt"; NamespaceVersion = Guid.NewGuid() }
                                        LastContentVersionId = Some content.ContentVersionId
                                    }
                        }

                    let catalog = { longRootCatalog with Libraries = [| configuredRoot |] }

                    let actor, _, provider = memoryActor (controlWith catalog 1L 1 LibraryDecision.MaximumRecordCount) (fun storage -> seedItem storage deleted)

                    use _provider = provider

                    let edit =
                        LibraryChangeCommand.UpdateContent(
                            Guid.NewGuid(),
                            "restore-notes",
                            deleted.ItemId,
                            None,
                            { ItemId = deleted.ItemId; ExpectedContentVersionId = content.ContentVersionId; ExpectedContentRevision = "cursor-1" },
                            Guid.NewGuid()
                        )

                    return! actor.Submit edit "user:test" authorization $"corr-restore-{configuredRoot}"
                }

            let describe (result: Result<LibraryOperationReceiptDto, string>) =
                match result with
                | Ok receipt -> $"receipt {receipt.Outcome} %A{receipt.ReasonCode}"
                | Error reason -> reason

            let! underSameSpelling = restoreUnder "ƛ"
            let! underRuleEqualSpelling = restoreUnder "Ƛ"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(describe underSameSpelling, Does.Contain("capacity"), "Control: the root is configured as deleted.")
                    Assert.That(describe underRuleEqualSpelling, Does.Contain("capacity"), "U+A7DC is the deleted file's root under the rule."))
            )
        }

    /// #1134: removing a Library checks for live items under the same stored entry it takes out of the catalog. The
    /// removal selector is the existing comparison, so which entry a spelling selects depends on the host; this test
    /// holds only that the checked entry and the removed entry are one. The catalog holds a pair the pinned rule calls
    /// one name, as a catalog admitted before admission used the rule could.
    [<Test>]
    member _.RemovalChecksTheEntryItRemoves() =
        let catalog = { longRootCatalog with Libraries = [| "ƛ"; "Ƛ" |] }

        Assert.Multiple(
            Action (fun () ->
                for spelling in [ "ƛ"; "Ƛ" ] do
                    let target = Library.libraryToRemove catalog spelling
                    let label = $"U+{int spelling[0]:X4}"
                    Assert.That(target.IsSome, Is.True, label)

                    match Library.removeLibrary catalog.Version (Guid.NewGuid()) spelling timestamp "user:test" catalog with
                    | Ok after ->
                        let expected =
                            catalog.Libraries
                            |> Array.filter (fun library -> Some library <> target)

                        Assert.That(after.Libraries, Is.EqualTo(expected), label)
                    | Error reason -> Assert.Fail($"{label}: removal failed: {reason}"))
        )

    /// #1134: a saved removal finishes by the exact stored entry its turn checked, whichever host finishes it. The turn
    /// checked U+A7DC in a catalog that also holds U+019B, the same name under the pinned rule. A host whose
    /// case-insensitive comparison pairs the two, as globalization-invariant mode does, must still remove U+A7DC and
    /// leave U+019B, so run this in that mode too.
    [<Test>]
    member _.SavedRemovalFinishesByTheEntryItChecked() =
        task {
            let catalog = { longRootCatalog with Libraries = [| "ƛ"; "Ƛ" |] }

            let pending =
                LibraryPendingDecision.CatalogChange(Guid.NewGuid(), "request-remove", catalog.Version, Guid.NewGuid(), false, "Ƛ", timestamp, "user:test")

            let actor, storage, provider = memoryActor { controlWith catalog 0L 0 0 with Pending = Some pending } ignore
            use _provider = provider

            let! repaired = actor.GetCatalog "catalog-read"
            let control = storedControl storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(repaired.Libraries, Is.EqualTo([| "ƛ" |]), "U+019B stays; U+A7DC, the checked entry, is removed.")
                    Assert.That(control.Pending, Is.EqualTo(None)))
            )
        }

    /// #1127: a merge saved by Submit but never finished, as after a crash right after the decision was reserved, is
    /// finished by the next turn exactly as the first turn would have finished it: the same receipt, the folder's slot
    /// left alone, and no record added. The saved decision is the one a real merge produced.
    [<Test>]
    member _.SavedMergeIsFinishedByRepairWithTheSameResult() =
        task {
            let folder = liveItem (Guid.NewGuid()) ItemKind.Directory longRootParent "Photos" (Guid.NewGuid())
            let operation = Guid.NewGuid()
            let firstActor, firstStorage, firstProvider = memoryActor (controlWith longRootCatalog 1L 1 1) (fun storage -> seedOccupant storage folder)
            use _firstProvider = firstProvider
            let! first = firstActor.Submit (createDirectory operation "Photos") "user:test" authorization "corr-merge"
            let expected = receiptOf first

            let saved =
                firstStorage
                    .TryGet<LibraryAcceptedChangeRecord>(
                        LibraryRecords.changeType,
                        LibraryRecords.changeKey repositoryId 2L
                    )
                    .Value

            let crashed = { controlWith longRootCatalog 1L 1 1 with Pending = Some(LibraryPendingDecision.ItemChange saved) }
            let actor, storage, provider = memoryActor crashed (fun storage -> seedOccupant storage folder)
            use _provider = provider
            let! repaired = actor.Submit (createDirectory operation "Photos") "user:test" authorization "corr-merge-retry"
            let control = storedControl storage

            let slot =
                storage
                    .TryGet<LibraryCurrentSlotDocument>(
                        "Grace.Library.Slot.v2",
                        LibraryRecords.key [ repositoryId.ToString("D")
                                             "slot"
                                             LibraryDecision.slotKey longRootParent "Photos" ]
                    )
                    .Value

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receiptOf repaired, Is.EqualTo(expected))
                    Assert.That(control.Pending, Is.EqualTo(None: LibraryPendingDecision option))
                    Assert.That(control.CommittedCursor, Is.EqualTo(2L))
                    Assert.That(control.ItemRecordCount, Is.EqualTo(1))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(1))
                    Assert.That(slot.LastCursor, Is.EqualTo(1L), "The merge doesn't rewrite the slot the folder already holds.")
                    Assert.That(slot.Slot.OccupantItemId, Is.EqualTo(Some folder.ItemId)))
            )
        }

    /// A file create at a free name past the record limit is refused before its upload is read, so a refused create
    /// never writes a content location. This test actor has no upload sessions, so reading one would fail the turn.
    [<Test>]
    member _.FreeNameCreateAtCapacityIsRefusedBeforeItsUploadIsRead() =
        task {
            let full = LibraryDecision.MaximumRecordCount
            let actor, _, provider = memoryActor (controlWith longRootCatalog 0L full 0) ignore
            use _provider = provider
            let operation = Guid.NewGuid()
            let create = LibraryChangeCommand.CreateFile(operation, $"create-file-{operation:N}", longRootParent, "new.txt", Guid.NewGuid())

            let! result = actor.Submit create "user:test" authorization "corr-file-capacity"

            match result with
            | Error reason -> Assert.That(reason, Does.Contain("capacity"))
            | Ok receipt -> Assert.Fail($"A create past the record limit was answered: {receipt.Outcome}.")
        }

    /// #1127: a free name takes the create, whatever it held before. A name another item once used and gave up is free.
    [<Test>]
    member _.CreateTakesANameThatWasUsedAndFreed() =
        task {
            let seed storage = seedSlot storage { Parent = longRootParent; Name = "Photos"; OccupantItemId = None }
            let actor, _, provider = memoryActor (controlWith longRootCatalog 1L 1 1) seed
            use _provider = provider
            let operation = Guid.NewGuid()

            let! result = actor.Submit (createDirectory operation "Photos") "user:test" authorization "corr-freed"
            let receipt = receiptOf result

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    Assert.That(receipt.Change.Value.Item.ItemId, Is.EqualTo(LibraryDecision.deterministicGuid repositoryId operation "item"))
                    Assert.That(receipt.Change.Value.Item.Namespace.Value.Name, Is.EqualTo("Photos")))
            )
        }

    /// #1126: a conflict copy is held to the same 1,024-byte path limit as the name it came from. This name fits with
    /// 10 bytes to spare, and its conflict copy is placed under a shortened stem that fits too.
    [<Test>]
    member _.ConflictCopyOfACreateNearThePathLimitIsPlaced() =
        task {
            let name = String.replicate 130 "n"
            let file = liveItem (Guid.NewGuid()) ItemKind.File longRootParent name (Guid.NewGuid())
            let actor, _, provider = memoryActor (controlWith longRootCatalog 1L 1 1) (fun storage -> seedOccupant storage file)
            use _provider = provider
            let operation = Guid.NewGuid()

            let! result = actor.Submit (createDirectory operation name) "user:test" authorization "corr-conflict-long"
            let receipt = receiptOf result

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy), $"Got {receipt.Outcome} {receipt.ReasonCode}.")
                    let placed = receipt.Change.Value.Item.Namespace.Value.Name
                    Assert.That(placed, Is.EqualTo(Grace.Shared.Validation.Library.conflictName longRoot name operation 0))
                    Assert.That(Encoding.UTF8.GetByteCount(longRoot + "/" + placed), Is.EqualTo(Library.MaximumPathBytes)))
            )
        }

    /// #1126: when a Library's own path leaves no room for even the conflict-copy suffix, the server doesn't place the
    /// copy; it refuses the change as too long, which the submitting copy reports.
    [<Test>]
    member _.ConflictCopyWhoseFolderLeavesNoRoomIsRefused() =
        task {
            let root = folderOfBytes 1010
            let parent = { Kind = "root"; LibraryPath = Some root; ItemId = None }
            let catalog = { longRootCatalog with Libraries = [| root |] }
            let file = liveItem (Guid.NewGuid()) ItemKind.File parent "a" (Guid.NewGuid())
            let actor, _, provider = memoryActor (controlWith catalog 1L 1 1) (fun storage -> seedOccupant storage file)
            use _provider = provider
            let operation = Guid.NewGuid()
            let create = LibraryChangeCommand.CreateDirectory(operation, $"create-no-room-{operation:N}", parent, "a")

            let! result = actor.Submit create "user:test" authorization "corr-conflict-no-room"
            Assert.That((receiptOf result).ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong))
        }

    /// Submits a folder create at a name a file already holds, in a Library of the given path, and returns the receipt.
    member private _.ConflictCopyIn (root: string) (name: string) operation =
        task {
            let parent = { Kind = "root"; LibraryPath = Some root; ItemId = None }
            let catalog = { longRootCatalog with Libraries = [| root |] }
            let file = liveItem (Guid.NewGuid()) ItemKind.File parent name (Guid.NewGuid())
            let actor, _, provider = memoryActor (controlWith catalog 1L 1 1) (fun storage -> seedOccupant storage file)
            use _provider = provider
            let create = LibraryChangeCommand.CreateDirectory(operation, $"create-conflict-{operation:N}", parent, name)
            let! result = actor.Submit create "user:test" authorization "corr-conflict-in"
            return receiptOf result
        }

    /// #1126 review: the server places a conflict copy whose ordinary name dropped a long extension, by shortening that
    /// whole-name stem, where it once refused the copy's 1,029-byte path.
    [<Test>]
    member this.ConflictCopyThatDroppedItsExtensionIsPlacedNearThePathLimit() =
        task {
            let root = folderOfBytes 773
            let name = "Console." + String.replicate 232 "a"
            let operation = Guid.NewGuid()
            let! receipt = this.ConflictCopyIn root name operation
            Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy), $"Got {receipt.Outcome} {receipt.ReasonCode}.")

            Assert.Multiple(
                Action (fun () ->
                    let placed = receipt.Change.Value.Item.Namespace.Value.Name
                    Assert.That(placed, Is.EqualTo(Grace.Shared.Validation.Library.conflictName root name operation 0))
                    Assert.That(Encoding.UTF8.GetByteCount(root + "/" + placed), Is.LessThanOrEqualTo(Library.MaximumPathBytes)))
            )
        }

    /// #1126 review: the server never places a conflict copy whose stem the path limit cut to a device name and a space,
    /// which Windows would open as the device.
    [<Test>]
    member this.ConflictCopyNearThePathLimitIsNeverPlacedAtADeviceNameAndASpace() =
        task {
            let root = folderOfBytes 996
            let operation = Guid.NewGuid()
            let! receipt = this.ConflictCopyIn root "Con a.txt" operation
            let suffix = ($".conflict-{operation:N}")[0..18]
            Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy), $"Got {receipt.Outcome} {receipt.ReasonCode}.")
            Assert.That(receipt.Change.Value.Item.Namespace.Value.Name, Is.EqualTo("Co" + suffix + ".txt"))
        }

    /// The slot key main stores for "CON .txt" under longRoot, under the #1233 name-identity rule. It's captured here,
    /// not computed by slotKey, so a stored slot is seeded the way an earlier accepted change left it, whatever slotKey
    /// does now.
    static member val private CapturedDeviceNameSlotKey = "cbb147b115ec251c17788683a7af91ea29c50489a181d09d6f946d65082c224e"

    /// Submits one change to a file named "CON .txt", a name Grace accepts, whose item and slot records are seeded as an
    /// earlier accepted change left them. Returns the receipt's outcome, or why the turn failed, with the stored control
    /// record and the file's old slot as they stand afterward.
    member private _.ChangeOfAcceptedDeviceNameAndASpace
        (change: Guid -> LibraryNamespacePreconditionDto -> LibraryContentPreconditionDto -> LibraryChangeCommand)
        =
        task {
            let name = "CON .txt"
            let fileId = Guid.NewGuid()
            let namespaceVersion = Guid.NewGuid()
            let contentVersionId = Guid.NewGuid()

            let content =
                {
                    ContentVersionId = contentVersionId
                    Blake3Hash = String.replicate 64 "a"
                    Sha256Hash = String.replicate 64 "b"
                    Size = 3L
                    CreatedAt = timestamp
                }

            let file = { liveItem fileId ItemKind.File longRootParent name namespaceVersion with Content = Some content; ContentRevision = Some "cursor-1" }

            let slotRecordKey =
                LibraryRecords.key [ repositoryId.ToString("D")
                                     "slot"
                                     LibraryActorTests.CapturedDeviceNameSlotKey ]

            let seed (storage: LibraryMemoryTestStorage) =
                seedItem storage file

                storage.Store(
                    "Grace.Library.Slot.v2",
                    slotRecordKey,
                    { SchemaVersion = 1; Slot = { Parent = longRootParent; Name = name; OccupantItemId = Some fileId }; LastCursor = 1L }
                )

            let actor, storage, provider = memoryActor (controlWith longRootCatalog 1L 1 1) seed
            use _provider = provider

            let command =
                change
                    fileId
                    { ItemId = fileId; ExpectedNamespaceVersion = namespaceVersion }
                    { ItemId = fileId; ExpectedContentVersionId = contentVersionId; ExpectedContentRevision = "cursor-1" }

            let! outcome =
                task {
                    try
                        let! result = actor.Submit command "user:test" authorization "corr-device"

                        return
                            result
                            |> Result.map (fun receipt -> receipt.Outcome)
                    with
                    | ex -> return Error ex.Message
                }

            let oldSlot =
                storage
                    .TryGet<LibraryCurrentSlotDocument>(
                        "Grace.Library.Slot.v2",
                        slotRecordKey
                    )
                    .Value

            return outcome, storedControl storage, oldSlot
        }

    /// Asserts that a change to the "CON .txt" file was accepted and fully projected: the cursor moved, the decision
    /// cleared, and the old name's slot is vacant.
    static member private AssertFinished(outcome: Result<string, string>, control: LibraryControlDocument, oldSlot: LibraryCurrentSlotDocument) =
        Assert.Multiple(
            Action (fun () ->
                Assert.That(outcome, Is.EqualTo(Ok OutcomeKind.Accepted: Result<string, string>), $"%A{outcome}")
                Assert.That(control.CommittedCursor, Is.EqualTo(2L))
                Assert.That(control.Pending, Is.EqualTo(None: LibraryPendingDecision option))
                Assert.That(oldSlot.Slot.OccupantItemId, Is.EqualTo(None: Guid option)))
        )

    /// #1126 review: a file already named "CON .txt" can be renamed. The decision's projection recomputes the old name's
    /// slot key, frees that slot, and clears the pending decision.
    [<Test>]
    member this.AnAcceptedDeviceNameAndASpaceCanBeRenamed() =
        task {
            let! finished =
                this.ChangeOfAcceptedDeviceNameAndASpace (fun fileId precondition _ ->
                    LibraryChangeCommand.Rename(Guid.NewGuid(), "rename-device", fileId, precondition, "Notes.txt"))

            LibraryActorTests.AssertFinished finished
        }

    /// #1126 review: a file already named "CON .txt" can be deleted, with the same projection as a rename.
    [<Test>]
    member this.AnAcceptedDeviceNameAndASpaceCanBeDeleted() =
        task {
            let! finished =
                this.ChangeOfAcceptedDeviceNameAndASpace (fun fileId precondition contentPrecondition ->
                    LibraryChangeCommand.Delete(Guid.NewGuid(), "delete-device", fileId, precondition, Some contentPrecondition))

            LibraryActorTests.AssertFinished finished
        }

    /// A create that meets a name whose conflict copy would cut the stem to a device name still keeps both. Before
    /// conflictName dropped the extension here, the server threw on its own candidate on every retry.
    [<Test>]
    member _.ConflictCopyOfACreateNeverTakesADeviceName() =
        task {
            let parent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }
            let catalog = { longRootCatalog with Libraries = [| "Library" |] }
            let name = "Console." + String.replicate 232 "a"
            let file = liveItem (Guid.NewGuid()) ItemKind.File parent name (Guid.NewGuid())
            let actor, _, provider = memoryActor (controlWith catalog 1L 1 1) (fun storage -> seedOccupant storage file)
            use _provider = provider
            let operation = Guid.NewGuid()
            let create = LibraryChangeCommand.CreateDirectory(operation, $"create-device-{operation:N}", parent, name)

            let! result = actor.Submit create "user:test" authorization "corr-conflict-device"
            let receipt = receiptOf result

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy))

                    Assert.That(
                        receipt.Change.Value.Item.Namespace.Value.Name,
                        Is.EqualTo(Grace.Shared.Validation.Library.conflictName "Library" name operation 0)
                    ))
            )
        }

    /// Waiting for a committed item to become visible backs off on a fixed schedule, then gives up.
    [<Test>]
    member _.VisibilityWaitBacksOffOnTheFixedScheduleThenFails() =
        task {
            let waits = ResizeArray<TimeSpan>()
            let checks = ref 0

            let! visible =
                LibraryQueries.retryUntil
                    LibraryQueries.VisibilityRetryDelays
                    (fun delay ->
                        waits.Add delay
                        Task.CompletedTask)
                    (fun () ->
                        checks.Value <- checks.Value + 1
                        Task.FromResult false)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(visible, Is.False)
                    Assert.That(checks.Value, Is.EqualTo(7), "One check before the first wait and one after each wait.")

                    Assert.That(
                        waits
                        |> Seq.map (fun value -> value.TotalMilliseconds),
                        Is.EqualTo(
                            box [| 250.0
                                   500.0
                                   750.0
                                   1000.0
                                   1500.0
                                   2000.0 |]
                        )
                    ))
            )
        }

    /// A visibility wait stops as soon as the committed item is visible, without waiting again.
    [<Test>]
    member _.VisibilityWaitStopsAtTheFirstVisibleCheck() =
        task {
            let waits = ResizeArray<TimeSpan>()
            let checks = ref 0

            let! visible =
                LibraryQueries.retryUntil
                    LibraryQueries.VisibilityRetryDelays
                    (fun delay ->
                        waits.Add delay
                        Task.CompletedTask)
                    (fun () ->
                        checks.Value <- checks.Value + 1
                        Task.FromResult(checks.Value = 3))

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(visible, Is.True)
                    Assert.That(checks.Value, Is.EqualTo(3))

                    Assert.That(
                        waits
                        |> Seq.map (fun value -> value.TotalMilliseconds),
                        Is.EqualTo(box [| 250.0; 500.0 |])
                    ))
            )
        }

    /// A temporarily visible later segment cannot move a change page beyond a missing committed cursor.
    [<Test>]
    member _.ChangePagesStopAtVisibilityGapAndResumeContiguously() =
        let first = ResizeArray<LibraryAcceptedChangeRecord>()
        let firstCursor, firstGap = LibraryQueries.appendContiguousChanges 200L 10 first [| acceptedRecord 201L |]
        let initialPage, initialPosition, initialHasMore = LibraryQueries.changePageWindow 199L 201L 10 (first.ToArray())
        let retry = ResizeArray<LibraryAcceptedChangeRecord>()

        let retryCursor, retryGap =
            LibraryQueries.appendContiguousChanges
                200L
                10
                retry
                [|
                    acceptedRecord 200L
                    acceptedRecord 201L
                |]

        let retryPage, retryPosition, retryHasMore = LibraryQueries.changePageWindow 199L 201L 10 (retry.ToArray())

        Assert.Multiple(
            Action (fun () ->
                Assert.That(first, Is.Empty)
                Assert.That(firstCursor, Is.EqualTo(200L))
                Assert.That(firstGap, Is.True)
                Assert.That(initialPage, Is.Empty)
                Assert.That(initialPosition, Is.EqualTo(199L))
                Assert.That(initialHasMore, Is.True)
                Assert.That(retry |> Seq.map (fun value -> value.Cursor), Is.EqualTo(box [| 200L; 201L |]))
                Assert.That(retryCursor, Is.EqualTo(202L))
                Assert.That(retryGap, Is.False)
                Assert.That(retryPage |> Array.map (fun value -> value.Cursor), Is.EqualTo(box [| 200L; 201L |]))
                Assert.That(retryPosition, Is.EqualTo(201L))
                Assert.That(retryHasMore, Is.False))
        )

    /// #1145: finished content stays consumable until one hour after its upload finished,
    /// and not at that instant.
    [<Test>]
    member _.PreparedUploadExpiresOneHourAfterItFinishes() =
        let completedAt = timestamp + Duration.FromMinutes 3L
        let upload = preparedUpload completedAt
        let deadline = completedAt + Duration.FromHours 1.0


        let before = LibraryTransfer.validatePreparedUpload (deadline - Duration.FromTicks(1L)) repositoryId operationId "user:test" upload

        let atBoundary = LibraryTransfer.validatePreparedUpload deadline repositoryId operationId "user:test" upload

        Assert.Multiple(
            Action (fun () ->
                match before with
                | Error reason -> Assert.Fail($"Expected valid preparation before expiry, got {reason}.")
                | Ok (binding, manifest) ->
                    Assert.That(binding, Is.EqualTo(upload.LibraryPreparation.Value))
                    Assert.That(manifest, Is.EqualTo(upload.FinalizedManifest.Value))

                match atBoundary with
                | Error reason -> Assert.That(reason, Is.EqualTo(RejectionReason.PreparedContentExpired))
                | Ok _ -> Assert.Fail("Expected the preparation to expire one hour after its upload finished."))
        )

    /// A finished upload session always carries CompletedAt, so one without it is a broken invariant, not an expiry.
    [<Test>]
    member _.ACompletedUploadWithoutCompletedAtIsAnInvariantFailure() =
        let upload = { preparedUpload timestamp with CompletedAt = None }

        Assert.Throws<InvalidOperationException> (fun () ->
            LibraryTransfer.validatePreparedUpload timestamp repositoryId operationId "user:test" upload
            |> ignore)
        |> ignore

    /// #1145 "Cleaned-up session": a submit whose upload session cleanup already deleted is preparedContentExpired, even
    /// inside its window. On main, it throws "The upload session has no Library binding."
    [<Test>]
    member _.ACleanedUpUploadSessionIsPreparedContentExpired() =
        let upload = cleanedUpUpload operationId
        Assert.That(upload.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted)
        Assert.That(upload.LibraryPreparation, Is.EqualTo None)
        Assert.That(upload.FinalizedManifest, Is.EqualTo None)

        match LibraryTransfer.validatePreparedUpload upload.CompletedAt.Value repositoryId operationId "user:test" upload with
        | Error reason -> Assert.That(reason, Is.EqualTo RejectionReason.PreparedContentExpired)
        | Ok _ -> Assert.Fail("Expected a cleaned-up upload session to be unusable.")

    /// #1145: a cleaned-up session that isn't this operation's, or isn't in this repository, is still a mismatch, so it
    /// can't leave an expiry receipt under another operation. A session that never started is a mismatch too: cleanup
    /// keeps a session's identity, so it can't produce one.
    [<Test>]
    member _.ACleanedUpUploadSessionOfAnotherOperationIsStillAMismatch() =
        let validate (upload: UploadSessionDto) =
            Assert.Throws<InvalidOperationException> (fun () ->
                LibraryTransfer.validatePreparedUpload timestamp repositoryId operationId "user:test" upload
                |> ignore)
            |> ignore

        Assert.Multiple(
            Action (fun () ->
                validate (cleanedUpUpload (Guid.NewGuid()))
                validate { cleanedUpUpload operationId with RepositoryId = Guid.NewGuid() }
                validate UploadSessionDto.Default)
        )

    /// An upload that expires during its awaited actor read is validated against the later observation time.
    [<Test>]
    member _.PreparedUploadExpiryIsObservedAfterAwaitedRead() =
        task {
            let upload = preparedUpload (timestamp - Duration.FromHours 1.0)
            let readStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let releaseRead = TaskCompletionSource<UploadSessionDto>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable currentInstant = timestamp - Duration.FromTicks(1L)
            let mutable clockCalls = 0

            let validation =
                LibraryTransfer.readAndValidatePreparedUpload
                    (fun () ->
                        task {
                            readStarted.TrySetResult() |> ignore
                            return! releaseRead.Task
                        })
                    (fun () ->
                        clockCalls <- clockCalls + 1
                        currentInstant)
                    repositoryId
                    operationId
                    "user:test"

            do! readStarted.Task
            Assert.That(clockCalls, Is.Zero)
            currentInstant <- timestamp
            releaseRead.SetResult upload
            let! observedAt, returnedUpload, result = validation

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(clockCalls, Is.EqualTo(1))
                    Assert.That(observedAt, Is.EqualTo(timestamp))
                    Assert.That(returnedUpload, Is.EqualTo(upload))

                    match result with
                    | Error reason -> Assert.That(reason, Is.EqualTo(RejectionReason.PreparedContentExpired))
                    | Ok _ -> Assert.Fail("Expected the upload to expire while its actor read was awaiting."))
            )
        }

    /// #1177: stored content with the upload's BLAKE3 hash, SHA-256 hash and size is the same bytes, so the change reuses
    /// it, stored manifest and all, even when the upload split those bytes into different blocks.
    [<Test>]
    member _.StoredBytesAreReusedWhateverBlockLayoutTheUploadUsed() =
        let uploaded = preparedManifest ()
        let half = uploaded.Size / 2L

        let storedLayout =
            FileManifest.Create(
                ManifestAddress String.Empty,
                uploaded.ChunkingSuiteId,
                uploaded.FileContentHash,
                uploaded.Size,
                uploaded.StoragePoolId,
                [
                    ContentBlock.Create(ContentBlockAddress(String.replicate 64 "1"), 0L, half)
                    ContentBlock.Create(ContentBlockAddress(String.replicate 64 "2"), half, uploaded.Size - half)
                ]
            )

        let storedManifest = { storedLayout with ManifestAddress = ContentAddress.computeManifestAddressForManifest storedLayout }

        let content =
            {
                ContentVersionId = LibraryDecision.contentVersionId uploaded.FileContentHash
                Blake3Hash = uploaded.FileContentHash
                Sha256Hash = String.replicate 64 "a"
                Size = uploaded.Size
                CreatedAt = timestamp
            }

        let stored = { SchemaVersion = 1; Content = content; AuthorizedScope = RelativePath "Library/first-upload"; Manifest = storedManifest }
        let later = { content with CreatedAt = timestamp + Duration.FromMinutes(5L) }

        let reused =
            try
                Ok(LibraryUploadContent.location (Some stored) later (RelativePath "Library/second-upload") uploaded)
            with
            | :? InvalidOperationException as ex -> Error ex.Message

        Assert.That(storedManifest.ManifestAddress, Is.Not.EqualTo(uploaded.ManifestAddress), "The two layouts must differ.")

        match reused with
        | Ok location -> Assert.That(location, Is.EqualTo(stored))
        | Error message -> Assert.Fail($"The same bytes in another block layout were refused: {message}")

    /// #1177: stored content under the upload's content version that differs in BLAKE3 hash, SHA-256 hash or size is
    /// different bytes, and the upload is still refused, whichever block layout it used.
    [<TestCase("blake3"); TestCase("sha256"); TestCase("size")>]
    member _.StoredContentWithOtherHashOrSizeStillRefusesTheUpload(difference: string) =
        let uploaded = preparedManifest ()

        let content =
            {
                ContentVersionId = LibraryDecision.contentVersionId uploaded.FileContentHash
                Blake3Hash = uploaded.FileContentHash
                Sha256Hash = String.replicate 64 "a"
                Size = uploaded.Size
                CreatedAt = timestamp
            }

        let storedContent =
            match difference with
            | "blake3" -> { content with Blake3Hash = FileContentHash(String.replicate 64 "b") }
            | "sha256" -> { content with Sha256Hash = String.replicate 64 "b" }
            | _ -> { content with Size = content.Size + 1L }

        let stored = { SchemaVersion = 1; Content = storedContent; AuthorizedScope = RelativePath "Library/first-upload"; Manifest = uploaded }

        let refused =
            Assert.Throws<InvalidOperationException> (fun () ->
                LibraryUploadContent.location (Some stored) content (RelativePath "Library/second-upload") uploaded
                |> ignore)

        Assert.That(refused.Message, Is.EqualTo("A Library content identity already refers to different immutable bytes."))

    /// An upload whose content version names nothing stored yet records its own manifest under the upload's scope.
    [<Test>]
    member _.FirstUploadOfBytesRecordsItsOwnManifest() =
        let uploaded = preparedManifest ()

        let content =
            {
                ContentVersionId = LibraryDecision.contentVersionId uploaded.FileContentHash
                Blake3Hash = uploaded.FileContentHash
                Sha256Hash = String.replicate 64 "a"
                Size = uploaded.Size
                CreatedAt = timestamp
            }

        let location = LibraryUploadContent.location None content (RelativePath "Library/first-upload") uploaded

        Assert.That(location, Is.EqualTo({ SchemaVersion = 1; Content = content; AuthorizedScope = RelativePath "Library/first-upload"; Manifest = uploaded }))

    /// Only the exact completed workflow can suppress a repeated tracked-manifest activation.
    [<Test>]
    member _.CompletedTrackedWorkflowMatchesExactOperationAndCounterRevision() =
        let manifest = preparedManifest ()
        let ranges = LibraryTransfer.workflowRanges manifest
        let counterOperationId = LibraryTransfer.counterOperationId operationId contentVersionId

        let completedRanges =
            ranges
            |> Array.mapi (fun index range ->
                {
                    OperationId = $"{counterOperationId}:fanout:revision:7:range:{index}:completed"
                    RepositoryId = repositoryId
                    StoragePoolId = manifest.StoragePoolId
                    ManifestAddress = manifest.ManifestAddress
                    Range = range
                })

        let completed =
            { ManifestContributionWorkflowDto.Default with
                RepositoryId = repositoryId
                StoragePoolId = manifest.StoragePoolId
                ManifestAddress = manifest.ManifestAddress
                Direction = ManifestContributionDirection.Increment
                Ranges = ranges
                CompletedRanges = completedRanges
                LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
                StartOperationId = Some $"{counterOperationId}:fanout"
                LastOperationId =
                    completedRanges
                    |> Array.tryLast
                    |> Option.map (fun value -> value.OperationId)
                CounterRevision = 7L
                Revision = 2L
            }

        Assert.Multiple(
            Action (fun () ->
                Assert.That(LibraryTransfer.workflowCompletedForTrackedManifest repositoryId counterOperationId manifest ranges completed, Is.True)

                Assert.That(LibraryTransfer.workflowCompletedForTrackedManifest repositoryId "different-operation" manifest ranges completed, Is.False)

                Assert.That(
                    LibraryTransfer.workflowCompletedForTrackedManifest repositoryId counterOperationId manifest ranges { completed with CounterRevision = 0L },
                    Is.False
                )

                Assert.That(
                    LibraryTransfer.workflowCompletedForTrackedManifest
                        repositoryId
                        counterOperationId
                        manifest
                        ranges
                        { completed with LifecycleState = ManifestContributionWorkflowLifecycleState.InProgress },
                    Is.False
                ))
        )

    /// Signed Library tokens reject a changed purpose, repository, payload, and expiry boundary.
    [<Test>]
    member _.LibraryTokensBindPurposeRepositoryPayloadAndExpiry() =
        let key = Array.init 32 (fun index -> byte (index + 1))
        let cursor = LibraryTokens.cursor key repositoryId 17L
        let page = LibraryTokens.page key "baseline" repositoryId "baseline-id" 3 200L
        let content = LibraryTokens.contentRead key repositoryId itemId contentVersionId "cursor-17" 200L

        let tamperedContent =
            content.Substring(0, content.Length - 1)
            + (if content.EndsWith("A", StringComparison.Ordinal) then "B" else "A")

        Assert.Multiple(
            Action (fun () ->
                Assert.That(LibraryTokens.tryCursor key repositoryId cursor, Is.EqualTo(Some 17L))

                Assert.That(
                    (LibraryTokens.tryCursor key (Guid.NewGuid()) cursor)
                        .IsNone,
                    Is.True
                )

                Assert.That(LibraryTokens.tryPage key "baseline" repositoryId 199L page, Is.EqualTo(Some("baseline-id", 3)))

                Assert.That(
                    (LibraryTokens.tryPage key "bootstrap" repositoryId 199L page)
                        .IsNone,
                    Is.True
                )

                Assert.That(
                    (LibraryTokens.tryPage key "baseline" repositoryId 200L page)
                        .IsNone,
                    Is.True
                )

                Assert.That(LibraryTokens.tryContentRead key 199L content, Is.EqualTo(Some(repositoryId, itemId, contentVersionId, "cursor-17")))

                Assert.That(
                    (LibraryTokens.tryContentRead key 200L content)
                        .IsNone,
                    Is.True
                )

                Assert.That(
                    (LibraryTokens.tryContentRead key 199L tamperedContent)
                        .IsNone,
                    Is.True
                ))
        )

    /// The production baseline packer streams the full item limit into deterministic byte-bounded shards, including tombstones.
    [<Test>]
    member _.BaselinePackerBoundsOneHundredThousandItemsAndReplaysExactly() =
        let namespaceVersion = Guid.Parse("1a591698-8f6f-40c1-9b6c-c2c7763b6df7")
        let parent = { Kind = "root"; LibraryPath = Some "Media"; ItemId = None }

        let item index =
            let idBytes = Array.zeroCreate<byte> 16

            BitConverter
                .GetBytes(index + 1)
                .CopyTo(idBytes, 0)

            let id = Guid idBytes

            let ns = { Parent = parent; Name = $"file-{index:D6}.bin"; NamespaceVersion = namespaceVersion }

            if index % 1000 = 0 then
                {
                    ItemId = id
                    ItemKind = ItemKind.File
                    LastChangeCursor = $"cursor-{index:D6}"
                    Namespace = None
                    Content = None
                    ContentRevision = None
                    Tombstone =
                        Some
                            {
                                DeletedAt = timestamp
                                DeletedBy = "user:baseline"
                                DeleteCursor = $"cursor-{index:D6}"
                                LastNamespace = ns
                                LastContentVersionId = Some contentVersionId
                            }
                }
            else
                {
                    ItemId = id
                    ItemKind = ItemKind.Directory
                    LastChangeCursor = $"cursor-{index:D6}"
                    Namespace = Some ns
                    Content = None
                    ContentRevision = None
                    Tombstone = None
                }

        let pack () =
            let current = ResizeArray<LibraryItemDto>()
            let fingerprints = ResizeArray<int * int * string>()
            let mutable itemCount = 0
            let mutable tombstoneCount = 0
            let mutable currentBytes = LibraryQueries.emptyBaselineShardBytes
            let mutable maximumPendingBytes = currentBytes

            let recordShard shard =
                let bytes = LibraryQueries.serializeBaselineShard shard
                fingerprints.Add((shard.Items.Length, bytes.Length, ContentAddress.computeBlake3Hex bytes))

                Assert.That(bytes.Length, Is.LessThanOrEqualTo(LibraryQueries.BaselineShardMaximumBytes))

            for index in 0..99_999 do
                let value = item index
                itemCount <- itemCount + 1
                if value.Tombstone.IsSome then tombstoneCount <- tombstoneCount + 1

                let nextBytes, completed = LibraryQueries.appendBaselineItem current currentBytes value
                currentBytes <- nextBytes
                maximumPendingBytes <- Math.Max(maximumPendingBytes, currentBytes)

                match completed with
                | Some shard -> recordShard shard
                | None -> ()

            match LibraryQueries.finishBaselineShard current currentBytes with
            | Some shard -> recordShard shard
            | None -> ()

            itemCount, tombstoneCount, maximumPendingBytes, fingerprints.ToArray()

        let firstCount, firstTombstones, firstMaximumPendingBytes, first = pack ()
        let secondCount, secondTombstones, secondMaximumPendingBytes, second = pack ()
        let totalSerializedBytes = first |> Array.sumBy (fun (_, bytes, _) -> bytes)

        TestContext.Out.WriteLine(
            $"Library baseline packer: items={firstCount}; tombstones={firstTombstones}; shards={first.Length}; largestPendingShardBytes={firstMaximumPendingBytes}; totalSerializedShardBytes={totalSerializedBytes}"
        )

        Assert.Multiple(
            Action (fun () ->
                Assert.That(firstCount, Is.EqualTo(100_000))
                Assert.That(firstTombstones, Is.EqualTo(100))
                Assert.That(first.Length, Is.GreaterThan(1))
                Assert.That(first |> Array.sumBy (fun (count, _, _) -> count), Is.EqualTo(100_000))
                Assert.That(firstMaximumPendingBytes, Is.LessThanOrEqualTo(LibraryQueries.BaselineShardMaximumBytes))
                Assert.That(secondCount, Is.EqualTo(firstCount))
                Assert.That(secondTombstones, Is.EqualTo(firstTombstones))
                Assert.That(secondMaximumPendingBytes, Is.EqualTo(firstMaximumPendingBytes))
                Assert.That(second, Is.EqualTo(box first)))
        )

    /// The Library root the #1144 stories place folders under.
    member private _.SharedRoot = { Kind = "root"; LibraryPath = Some "Shared"; ItemId = None }

    /// #1144 seeding: a catalog whose only Library is "Shared", and control committed at cursor 10. #1134 cases can name
    /// the configured root and the spelling of it the tree was deleted under, the outer folder's name, the name of the
    /// folder or file another copy put there, and the file's name.
    member private this.DeletedTree
        (
            depth: int,
            occupant: string,
            ?configuredRoot: string,
            ?deletedRoot: string,
            ?outerName: string,
            ?occupantName: string,
            ?fileName: string
        ) =
        let configuredRoot = defaultArg configuredRoot "Shared"
        let configuredParent = { this.SharedRoot with LibraryPath = Some configuredRoot }
        let deletedParent = { this.SharedRoot with LibraryPath = Some(defaultArg deletedRoot configuredRoot) }
        let outerName = defaultArg outerName "F1"
        let occupantName = defaultArg occupantName outerName
        let fileName = defaultArg fileName "notes.txt"
        let catalog = { longRootCatalog with Libraries = [| configuredRoot |] }
        let storage = LibraryMemoryTestStorage()

        let folderIds =
            [|
                for level in 1..depth -> LibraryDecision.deterministicGuid repositoryId itemId $"folder-{level}"
            |]

        let fileId = LibraryDecision.deterministicGuid repositoryId itemId "file"
        let occupantId = LibraryDecision.deterministicGuid repositoryId itemId "occupant"

        // The same on every call, so two seeded trees compare equal.
        let seededVersion name = LibraryDecision.deterministicGuid repositoryId itemId $"{name}-namespace"

        let parentOf level =
            if level = 0 then
                deletedParent
            else
                { Kind = "item"; LibraryPath = None; ItemId = Some folderIds[level - 1] }

        /// Seeds an item as another copy's delete at `cursor` left it: its tombstone, and its vacated slot record.
        let seedDeleted (item: LibraryItemDto) (cursor: int64) =
            let ns = item.Namespace.Value

            seedItem
                storage
                { item with
                    LastChangeCursor = LibraryTokens.cursor tokenKey repositoryId cursor
                    Namespace = None
                    Content = None
                    ContentRevision = None
                    Tombstone =
                        Some
                            {
                                DeletedAt = timestamp
                                DeletedBy = "user:other"
                                DeleteCursor = LibraryTokens.cursor tokenKey repositoryId cursor
                                LastNamespace = ns
                                LastContentVersionId =
                                    item.Content
                                    |> Option.map (fun content -> content.ContentVersionId)
                            }
                }

            seedSlot storage { Parent = ns.Parent; Name = ns.Name; OccupantItemId = None }

        let file =
            { liveItem fileId ItemKind.File (parentOf depth) fileName (seededVersion "file") with
                Content =
                    Some
                        {
                            ContentVersionId = contentVersionId
                            Blake3Hash = String.replicate 64 "b"
                            Sha256Hash = String.replicate 64 "a"
                            Size = 5L
                            CreatedAt = timestamp
                        }
                ContentRevision = Some "before-delete"
            }

        seedDeleted file 2L

        for level in depth .. -1 .. 1 do
            let name = if level = 1 then outerName else $"F{level}"

            seedDeleted
                (liveItem folderIds[level - 1] ItemKind.Directory (parentOf (level - 1)) name (seededVersion $"folder-{level}"))
                (int64 (3 + depth - level))

        match occupant with
        | "folder" -> seedOccupant storage (liveItem occupantId ItemKind.Directory configuredParent occupantName (Guid.NewGuid()))
        | "file" ->
            seedOccupant
                storage
                { file with ItemId = occupantId; Namespace = Some { Parent = configuredParent; Name = occupantName; NamespaceVersion = Guid.NewGuid() } }
        | _ -> ()

        let items = depth + 1 + (if occupant = "none" then 0 else 1)
        storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), controlWith catalog 10L items (depth + 1))
        storage, folderIds, fileId, occupantId

    /// Registers a finished upload for `operation` with the fake grains, and returns its session.
    member private _.UploadFor(operation: Guid) =
        let upload = preparedUpload (timestamp.Plus(Duration.FromDays 36500))

        let upload =
            { upload with
                UploadSessionId = Guid.NewGuid()
                LibraryPreparation =
                    upload.LibraryPreparation
                    |> Option.map (fun binding -> { binding with OperationId = operation })
            }

        LibraryTestGrainFactory.Register(repositoryId, upload)
        upload.UploadSessionId

    /// #1144: an edit of `fileId` from a copy that never saw it deleted, with its upload registered for the fake grains.
    member private this.EditOf(fileId: Guid) =
        let operation = Guid.NewGuid()

        LibraryChangeCommand.UpdateContent(
            operation,
            $"edit-{operation:N}",
            fileId,
            None,
            { ItemId = fileId; ExpectedContentVersionId = contentVersionId; ExpectedContentRevision = "before-delete" },
            this.UploadFor operation
        )

    /// #1687: a new file or folder named `name` inside `folderId`, from a copy that never saw that folder deleted.
    member private this.CreateIn (itemKind: string) (folderId: Guid) (name: string) =
        let operation = Guid.NewGuid()
        let parent = { Kind = "item"; LibraryPath = None; ItemId = Some folderId }

        if itemKind = ItemKind.File then
            LibraryChangeCommand.CreateFile(operation, $"create-{operation:N}", parent, name, this.UploadFor operation)
        else
            LibraryChangeCommand.CreateDirectory(operation, $"create-{operation:N}", parent, name)

    /// Reads one current item back.
    member private _.ItemIn (storage: LibraryMemoryTestStorage) (id: Guid) =
        storage
            .TryGet<LibraryCurrentItemDocument>(
                "Grace.Library.Item.v2",
                LibraryRecords.key [ repositoryId.ToString("D")
                                     "item"
                                     id.ToString("D") ]
            )
            .Value
            .Item

    /// Reads the occupant of one slot back.
    member private _.OccupantIn (storage: LibraryMemoryTestStorage) parent name =
        storage.TryGet<LibraryCurrentSlotDocument>(
            "Grace.Library.Slot.v2",
            LibraryRecords.key [ repositoryId.ToString("D")
                                 "slot"
                                 LibraryDecision.slotKey parent name ]
        )
        |> Option.bind (fun record -> record.Slot.OccupantItemId)

    /// The changes journaled after the seeded state, in cursor order.
    member private _.Journaled(storage: LibraryMemoryTestStorage) =
        storage.All<LibraryAcceptedChangeRecord>(LibraryRecords.changeType)
        |> Array.filter (fun record -> record.Cursor > 10L)
        |> Array.sortBy (fun record -> record.Cursor)

    /// Whether an operation has a permanent receipt.
    member private _.HasReceipt (storage: LibraryMemoryTestStorage) (operation: Guid) =
        (storage.TryGet<LibraryReceiptDocument>(
            "Grace.Library.Receipt.v2",
            LibraryRecords.key [ repositoryId.ToString("D")
                                 "operation"
                                 operation.ToString("D") ]
        ))
            .IsSome

    /// #1144 "Free name": an edit of a file whose folders were all deleted brings each folder back as the same item, top
    /// down, each as its own change with its own receipt, then the file inside them under the edit's own operation.
    /// Restoring at a free name adds no record. On main, the edit is rejected with itemTombstoned.
    member private this.FreeName(depth: int) =
        task {
            let storage, folderIds, fileId, _ = this.DeletedTree(depth, "none")
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let edit = this.EditOf fileId
            let! receipt = actor.Submit edit "user:test" authorization "corr-restore"
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
            let journaled = this.Journaled storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Change.Value.Item.ItemId, Is.EqualTo fileId)
                    Assert.That(receipt.Change.Value.ChangeKind, Is.EqualTo ChangeKind.UpdateContent)
                    Assert.That(receipt.Change.Value.Item.Namespace.Value.Parent.ItemId, Is.EqualTo(Some folderIds[depth - 1]))

                    Assert.That(
                        journaled
                        |> Array.map (fun record -> record.Change.ChangeKind, record.Change.Item.ItemId),
                        Is.EqualTo(
                            Array.append
                                (folderIds
                                 |> Array.map (fun id -> ChangeKind.CreateDirectory, id))
                                [| ChangeKind.UpdateContent, fileId |]
                        ),
                        "Each folder comes back top down, then the file."
                    )

                    for level in 1..depth do
                        let folder = this.ItemIn storage folderIds[level - 1]
                        let record = journaled[level - 1]
                        Assert.That(folder.Tombstone.IsNone, Is.True, $"F{level} is still deleted.")
                        Assert.That(folder.Namespace.Value.Name, Is.EqualTo $"F{level}")

                        Assert.That(folder.Namespace.Value.Parent.ItemId, Is.EqualTo(if level = 1 then None else Some folderIds[level - 2]))

                        Assert.That(this.OccupantIn storage folder.Namespace.Value.Parent $"F{level}", Is.EqualTo(Some folderIds[level - 1]))
                        Assert.That(record.Change.OperationId, Is.Not.EqualTo(LibraryDecision.operationId edit))
                        Assert.That(this.HasReceipt storage record.Change.OperationId, Is.True, $"F{level}'s restore has no receipt.")
                        Assert.That(record.Change.Conflict, Is.EqualTo(None: LibraryConflictProvenanceDto option))

                    Assert.That((storedControl storage).ItemRecordCount, Is.EqualTo(depth + 1))
                    Assert.That((storedControl storage).SlotRecordCount, Is.EqualTo(depth + 1)))
            )

            let! again = actor.Submit edit "user:test" authorization "corr-restore-again"
            Assert.That(receiptOf again, Is.EqualTo receipt)
        }

    /// #1144 "Folder name taken by a folder": another copy made a folder at the deleted folder's name. The file goes into
    /// that live folder, as same-name folders merge (#1127), and the deleted folder stays deleted. On main, the edit is
    /// rejected with itemTombstoned.
    member private this.NameTakenByFolder() =
        task {
            let storage, folderIds, fileId, occupantId = this.DeletedTree(1, "folder")
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! receipt = actor.Submit (this.EditOf fileId) "user:test" authorization "corr-merge"
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
            let file = this.ItemIn storage fileId

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(file.Tombstone.IsNone, Is.True)
                    Assert.That(file.Namespace.Value.Parent.ItemId, Is.EqualTo(Some occupantId))
                    Assert.That(file.Namespace.Value.Name, Is.EqualTo "notes.txt")

                    Assert.That(
                        (this.ItemIn storage folderIds[0])
                            .Tombstone
                            .IsSome,
                        Is.True,
                        "The deleted folder stays deleted."
                    )

                    Assert.That(this.OccupantIn storage this.SharedRoot "F1", Is.EqualTo(Some occupantId))
                    Assert.That((this.Journaled storage).Length, Is.EqualTo 1, "Only the file's change is journaled.")
                    // The file takes a new slot in the live folder.
                    Assert.That((storedControl storage).SlotRecordCount, Is.EqualTo 3))
            )
        }

    /// #1144 "Folder name taken by a file": another copy made a file at the deleted folder's name. The folder comes back
    /// at its conflict-copy name, named by the edit's operation, beside that file, and the edited file goes inside it. On
    /// main, the edit is rejected with itemTombstoned.
    member private this.NameTakenByFile() =
        task {
            let storage, folderIds, fileId, occupantId = this.DeletedTree(1, "file")
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let edit = this.EditOf fileId
            let! receipt = actor.Submit edit "user:test" authorization "corr-conflict"
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
            let folder = this.ItemIn storage folderIds[0]
            let file = this.ItemIn storage fileId
            let folderChange = (Array.head (this.Journaled storage)).Change
            let expectedName = Validation.Library.conflictName "Shared" "F1" (LibraryDecision.operationId edit) 0

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(folder.Tombstone.IsNone, Is.True)
                    Assert.That(folder.Namespace.Value.Name, Is.EqualTo expectedName)
                    Assert.That(folder.Namespace.Value.Parent, Is.EqualTo this.SharedRoot)

                    Assert.That(
                        folderChange.Conflict,
                        Is.EqualTo(Some { OriginalItemId = occupantId; BaseContentVersionId = None; BaseContentRevision = None })
                    )

                    Assert.That(file.Namespace.Value.Parent.ItemId, Is.EqualTo(Some folderIds[0]))
                    Assert.That(this.OccupantIn storage this.SharedRoot "F1", Is.EqualTo(Some occupantId))
                    // The conflict-copy name is a new slot.
                    Assert.That((storedControl storage).SlotRecordCount, Is.EqualTo 3))
            )
        }

    /// #1144 "Crash between steps": the restore commits one decision per folder and then the file's, so a crash can land
    /// between any two of their writes. For every write, this fails it, starts a new actor over the same storage (as a
    /// restarted silo would) and resubmits the same edit. Each run ends exactly as a run without the crash does: each
    /// folder restored once, and the edit's receipt naming the file's change. On main, the edit is rejected.
    member private this.CrashBetweenSteps() = this.CrashAtEveryWrite(fun _ fileId -> this.EditOf fileId)

    /// Runs the crash story above for the change `submitted` builds from the inner deleted folder and the deleted file.
    member private this.CrashAtEveryWrite(submitted: Guid -> Guid -> LibraryChangeCommand) =
        task {
            let baseline, folderIds, fileId, _ = this.DeletedTree(2, "none")
            let edit = submitted folderIds[1] fileId
            let baselineActor, _ = actorOver baseline LibraryTestGrainFactory.Instance.Value
            let before = baseline.WriteCount
            let! expected = baselineActor.Submit edit "user:test" authorization "corr-baseline"
            let expected = receiptOf expected
            let writes = baseline.WriteCount - before
            Assert.That(expected.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {expected.Outcome} {expected.ReasonCode}.")

            // A decision made again after a crash reads the clock again, so the clock's values aren't compared.
            let timeless (item: LibraryItemDto) =
                { item with
                    Content =
                        item.Content
                        |> Option.map (fun content -> { content with CreatedAt = timestamp })
                }

            let timelessChange (change: LibraryChangeDto option) =
                change
                |> Option.map (fun change -> { change with AcceptedAt = timestamp; Item = timeless change.Item })

            let snapshot (storage: LibraryMemoryTestStorage) =
                let items =
                    storage.All<LibraryCurrentItemDocument>("Grace.Library.Item.v2")
                    |> Array.map (fun document -> timeless document.Item)
                    |> Array.sortBy (fun item -> item.ItemId)

                let slots =
                    storage.All<LibraryCurrentSlotDocument>("Grace.Library.Slot.v2")
                    |> Array.map (fun document -> document.Slot)
                    |> Array.sortBy (fun slot -> LibraryDecision.slotKey slot.Parent slot.Name)

                let journal =
                    this.Journaled storage
                    |> Array.map (fun record -> record.Cursor, record.Change.OperationId, record.Change.ChangeKind, timeless record.Change.Item)

                Text.Json.JsonSerializer.Serialize((items, slots, journal), Constants.JsonSerializerOptions), storedControl storage

            let expectedState = snapshot baseline

            for write in 1..writes do
                let storage, _, _, _ = this.DeletedTree(2, "none")
                let crashing, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
                storage.FailWrite write

                let! crashed =
                    task {
                        try
                            let! _ = crashing.Submit edit "user:test" authorization "corr-crash"
                            return false
                        with
                        | _ -> return true
                    }

                Assert.That(crashed, Is.True, $"Write {write} of {writes} didn't fail the edit.")
                let restarted, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
                let! resubmitted = restarted.Submit edit "user:test" authorization "corr-resubmit"
                let resubmitted = receiptOf resubmitted
                let state, control = snapshot storage

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(
                            timelessChange resubmitted.Change,
                            Is.EqualTo(timelessChange expected.Change),
                            $"Crash before write {write}: the receipt differs."
                        )

                        Assert.That(state, Is.EqualTo(fst expectedState), $"Crash before write {write}: the state differs.")
                        Assert.That(control, Is.EqualTo(snd expectedState), $"Crash before write {write}: control differs.")

                        for id in folderIds do
                            Assert.That(
                                this.Journaled storage
                                |> Array.filter (fun record -> record.Change.Item.ItemId = id)
                                |> Array.length,
                                Is.EqualTo 1,
                                $"Crash before write {write}: a folder was restored more than once."
                            ))
                )
        }

    /// #1144: an edit of a file in one deleted folder, crashed at the first write that leaves the folder back and the file
    /// still deleted, and repaired. Returns the edit, its storage, the folder and the file.
    member private this.FolderBackFileDeleted() = this.FolderBackOnly(fun _ fileId -> this.EditOf fileId)

    /// Finds the crash above for the change `submitted` builds from the deleted folder and the deleted file.
    member private this.FolderBackOnly(submitted: Guid -> Guid -> LibraryChangeCommand) =
        // Tries each write in turn until a crash there leaves that state.
        let rec find write =
            let storage, folderIds, fileId, _ = this.DeletedTree(1, "none")
            let edit = submitted folderIds[0] fileId
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            storage.FailWrite write

            try
                (actor.Submit edit "user:test" authorization "corr-crash")
                    .GetAwaiter()
                    .GetResult()
                |> ignore
            with
            | _ -> ()

            (fst (actorOver storage LibraryTestGrainFactory.Instance.Value))
                .Repair("corr-repair")
                .GetAwaiter()
                .GetResult()

            if (this.ItemIn storage folderIds[0])
                .Tombstone
                .IsNone
               && (this.Journaled storage).Length = 1 then
                edit, storage, folderIds[0], fileId
            elif write > 40 then
                failwith "No crash left only the folder back."
            else
                find (write + 1)

        find 1

    /// #1144 "Deleted again before the resubmit": a crash lands after the folder came back and before the file did, and
    /// another copy deletes the empty folder again before the edit is resubmitted. The resubmit restores the folder again
    /// under a new derived operation, because the derived operation names the delete it undoes, so it isn't refused as a
    /// duplicate. On main, the edit is rejected.
    member private this.DeletedAgain() =
        let edit, storage, folderId, fileId = this.FolderBackFileDeleted()

        task {
            this.DeleteAgain storage folderId

            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! receipt = actor.Submit edit "user:test" authorization "corr-resubmit"
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")

            let restores =
                this.Journaled storage
                |> Array.filter (fun record ->
                    record.Change.Item.ItemId = folderId
                    && record.Change.ChangeKind = ChangeKind.CreateDirectory)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Change.Value.Item.ItemId, Is.EqualTo fileId)
                    Assert.That((this.ItemIn storage folderId).Tombstone.IsNone, Is.True, "The folder is back again.")

                    Assert.That(
                        (this.ItemIn storage fileId)
                            .Namespace
                            .Value
                            .Parent
                            .ItemId,
                        Is.EqualTo(Some folderId)
                    )

                    Assert.That(restores.Length, Is.EqualTo 2, "The folder is restored once for each delete.")
                    Assert.That(restores[0].Change.OperationId, Is.Not.EqualTo restores[1].Change.OperationId)

                    for restore in restores do
                        Assert.That(this.HasReceipt storage restore.Change.OperationId, Is.True))
            )
        }

    /// Another copy deletes the restored, empty folder: its tombstone, its vacated slot, its journal record.
    member private this.DeleteAgain (storage: LibraryMemoryTestStorage) (folderId: Guid) =
        let control = storedControl storage
        let cursor = control.CommittedCursor + 1L
        let folder = this.ItemIn storage folderId
        let publicCursor = LibraryTokens.cursor tokenKey repositoryId cursor

        let deletedAgain =
            { folder with
                LastChangeCursor = publicCursor
                Namespace = None
                Tombstone =
                    Some
                        {
                            DeletedAt = timestamp
                            DeletedBy = "user:other"
                            DeleteCursor = publicCursor
                            LastNamespace = folder.Namespace.Value
                            LastContentVersionId = None
                        }
            }

        storage.Store(
            "Grace.Library.Item.v2",
            LibraryRecords.key [ repositoryId.ToString("D")
                                 "item"
                                 folderId.ToString("D") ],
            { SchemaVersion = 1; Item = deletedAgain; LastCursor = cursor }
        )

        storage.Store(
            "Grace.Library.Slot.v2",
            LibraryRecords.key [ repositoryId.ToString("D")
                                 "slot"
                                 LibraryDecision.slotKey this.SharedRoot "F1" ],
            { SchemaVersion = 1; Slot = { Parent = this.SharedRoot; Name = "F1"; OccupantItemId = None }; LastCursor = cursor }
        )

        storage.Store(
            LibraryRecords.changeType,
            LibraryRecords.changeKey repositoryId cursor,
            {
                SchemaVersion = 1
                Cursor = cursor
                RequestHash = "delete-again"
                CorrelationId = "corr-delete-again"
                Change =
                    {
                        OperationId = Guid.NewGuid()
                        ChangeKind = ChangeKind.Delete
                        AcceptedAt = timestamp
                        AcceptedBy = "user:other"
                        LibraryCatalogVersion = control.Catalog.Version
                        Item = deletedAgain
                        Conflict = None
                    }
                PriorNamespace = folder.Namespace
                AddedItemRecord = false
                AddedSlotRecord = false
            }
        )

        storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), { control with CommittedCursor = cursor })


    /// Registers `edit`'s upload again as finished one window before `deadline`, so its deadline moves there.
    member private _.MoveDeadline (edit: LibraryChangeCommand) (deadline: Instant) =
        let operationId = LibraryDecision.operationId edit

        let upload =
            LibraryTestGrainFactory.Uploads.Values
            |> Seq.find (fun upload -> upload.LibraryPreparation.Value.OperationId = operationId)

        LibraryTestGrainFactory.Register(repositoryId, { upload with CompletedAt = Some(deadline - LibraryTransfer.preparedContentWindow) })

    /// #1144 review: an edit admitted with its upload valid brings its folder back and then the file in the same call,
    /// even when the upload's deadline passes after the folder commits. The validated upload is kept for the rest of that
    /// call, and a separate resubmit is validated again. On 0c333d90, the call read the upload again after the folder
    /// committed and rejected the edit with preparedContentExpired, leaving the folder back and the file deleted.
    member private this.DeadlinePassesDuringTheRestore() =
        task {
            let storage, folderIds, fileId, _ = this.DeletedTree(1, "none")
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let edit = this.EditOf fileId
            let reads = ref 0

            // The first read admits the upload; by any later read in the same call, its deadline has passed.
            LibraryTestGrainFactory.BeforeUploadRead <-
                fun _ ->
                    reads.Value <- reads.Value + 1

                    if reads.Value = 2 then
                        this.MoveDeadline
                            edit
                            (SystemClock
                                .Instance
                                .GetCurrentInstant()
                                .Minus(Duration.FromSeconds 1.0))

            let! receipt = actor.Submit edit "user:test" authorization "corr-deadline"
            LibraryTestGrainFactory.BeforeUploadRead <- ignore
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        (this.ItemIn storage folderIds[0])
                            .Tombstone
                            .IsNone,
                        Is.True,
                        "The folder is back."
                    )

                    Assert.That((this.ItemIn storage fileId).Tombstone.IsNone, Is.True, "The file is back.")

                    Assert.That(
                        (this.ItemIn storage fileId)
                            .Namespace
                            .Value
                            .Parent
                            .ItemId,
                        Is.EqualTo(Some folderIds[0])
                    ))
            )

            // A separate submit isn't part of that call: a crash left the folder back and the file deleted, and once the
            // deadline has passed, the resubmit is validated again and refused.
            let edit, storage, _, crashedFileId = this.FolderBackFileDeleted()

            this.MoveDeadline
                edit
                (SystemClock
                    .Instance
                    .GetCurrentInstant()
                    .Minus(Duration.FromSeconds 1.0))

            let resubmitting, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! resubmitted = resubmitting.Submit edit "user:test" authorization "corr-resubmit-expired"
            Assert.That((receiptOf resubmitted).ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))

            Assert.That(
                (this.ItemIn storage crashedFileId)
                    .Tombstone
                    .IsSome,
                Is.True
            )
        }

    /// #1144 review: when a receipt already holds the operation a planned folder restore would use, the edit is refused
    /// before anything is written, for every folder on the way, not only the next one. On 0c333d90, a two-level restore
    /// committed the outer folder before it found the inner folder's operation taken.
    member private this.RestoreOperationTaken() =
        task {
            let storage, folderIds, fileId, _ = this.DeletedTree(2, "none")
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let edit = this.EditOf fileId
            let operationId = LibraryDecision.operationId edit
            let inner = this.ItemIn storage folderIds[1]

            let innerRestore = LibraryDecision.restoreFolderOperationId repositoryId operationId inner.ItemId inner.Tombstone.Value.DeleteCursor

            // An unrelated change already holds the inner folder's restore operation.
            let! taken =
                actor.Submit
                    (LibraryChangeCommand.CreateDirectory(innerRestore, "unrelated", this.SharedRoot, "unrelated"))
                    "user:test"
                    authorization
                    "corr-taken"

            Assert.That((receiptOf taken).Outcome, Is.EqualTo OutcomeKind.Accepted)
            let before = storage.WriteCount
            let! result = actor.Submit edit "user:test" authorization "corr-refused"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(result, Is.EqualTo(Error RejectionReason.OperationIdentityMismatch: Result<LibraryOperationReceiptDto, string>))
                    Assert.That(storage.WriteCount, Is.EqualTo before, "The refusal wrote nothing.")

                    Assert.That(
                        (this.ItemIn storage folderIds[0])
                            .Tombstone
                            .IsSome,
                        Is.True,
                        "The outer folder stays deleted."
                    )

                    Assert.That(
                        (this.ItemIn storage folderIds[1])
                            .Tombstone
                            .IsSome,
                        Is.True,
                        "The inner folder stays deleted."
                    )

                    Assert.That((storedControl storage).Pending.IsNone, Is.True)
                    Assert.That(this.HasReceipt storage operationId, Is.False))
            )
        }

    /// #1144 review: a taken restore operation refuses the edit before any other refusal is recorded. Here the outer
    /// folder's name is held by a file, so it would come back at its conflict-copy name, which pushes the 1,021-byte path
    /// over the limit, and the deepest folder's restore operation is taken. The edit is refused with
    /// operationIdentityMismatch, with no write and no upload read, so it isn't left replaying a pathTooLong receipt once
    /// the file moves away. On dd42e028, the path check ran first and wrote that permanent receipt.
    member private this.RestoreOperationTakenOverALongPath() =
        task {
            let storage, folderIds, fileId, occupantId = this.DeletedTree(5, "file")
            let outerName = String.replicate 60 "a"
            let deeperName = String.replicate 235 "b"

            let names =
                [|
                    outerName
                    deeperName
                    deeperName
                    deeperName
                    deeperName
                |]

            // Gives each deleted folder its long last name, with its vacated slot.
            for index in 0 .. folderIds.Length - 1 do
                let item = this.ItemIn storage folderIds[index]
                let tombstone = item.Tombstone.Value
                let last = { tombstone.LastNamespace with Name = names[index] }
                seedItem storage { item with Tombstone = Some { tombstone with LastNamespace = last } }
                seedSlot storage { Parent = last.Parent; Name = last.Name; OccupantItemId = None }

            // The file another copy made now holds the outer folder's name.
            let occupant = this.ItemIn storage occupantId
            seedOccupant storage { occupant with Namespace = Some { occupant.Namespace.Value with Name = outerName } }
            seedSlot storage { Parent = this.SharedRoot; Name = "F1"; OccupantItemId = None }

            let edit = this.EditOf fileId
            let operationId = LibraryDecision.operationId edit
            let original = "Shared/" + String.concat "/" names + "/notes.txt"

            let conflicted =
                "Shared/"
                + Validation.Library.conflictName "Shared" outerName operationId 0
                + "/"
                + String.concat "/" names[1..]
                + "/notes.txt"

            Assert.That(LibraryDecision.pathTooLong original, Is.False)
            Assert.That(LibraryDecision.pathTooLong conflicted, Is.True)

            let deepest = this.ItemIn storage folderIds[4]

            let deepestRestore = LibraryDecision.restoreFolderOperationId repositoryId operationId deepest.ItemId deepest.Tombstone.Value.DeleteCursor

            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value

            let! taken =
                actor.Submit
                    (LibraryChangeCommand.CreateDirectory(deepestRestore, "unrelated", this.SharedRoot, "unrelated"))
                    "user:test"
                    authorization
                    "corr-taken"

            Assert.That((receiptOf taken).Outcome, Is.EqualTo OutcomeKind.Accepted)
            let before = storage.WriteCount
            let reads = ref 0
            LibraryTestGrainFactory.BeforeUploadRead <- fun _ -> reads.Value <- reads.Value + 1
            let! result = actor.Submit edit "user:test" authorization "corr-refused"
            LibraryTestGrainFactory.BeforeUploadRead <- ignore

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        result,
                        Is.EqualTo(Error RejectionReason.OperationIdentityMismatch: Result<LibraryOperationReceiptDto, string>),
                        (match result with
                         | Ok receipt -> $"Got {receipt.Outcome} {receipt.ReasonCode}."
                         | Error reason -> $"Got error {reason}.")
                    )

                    Assert.That(storage.WriteCount, Is.EqualTo before, "The refusal wrote nothing.")
                    Assert.That(reads.Value, Is.Zero, "The refusal read no upload.")
                    Assert.That(this.HasReceipt storage operationId, Is.False, "The edit has no receipt to replay.")

                    for folderId in folderIds do
                        Assert.That((this.ItemIn storage folderId).Tombstone.IsSome, Is.True)

                    Assert.That((this.ItemIn storage fileId).Tombstone.IsSome, Is.True))
            )
        }

    /// #1134: a file and its two folders were deleted under one spelling of the root, and the catalog now holds another
    /// spelling the name identity rule calls the same name. The edit brings both folders back, and the outer one, in
    /// storage and in the change other copies apply, records the catalog's spelling, the way create records it.
    member private this.FoldersComeBackUnderTheConfiguredRoot(deletedRoot: string, configuredRoot: string) =
        task {
            let storage, folderIds, fileId, _ = this.DeletedTree(2, "none", configuredRoot = configuredRoot, deletedRoot = deletedRoot)
            let actor, provider = actorOver storage LibraryTestGrainFactory.Instance.Value
            use _provider = provider
            let! result = actor.Submit (this.EditOf fileId) "user:test" authorization "corr-configured-root"
            let receipt = receiptOf result
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
            let outer = this.ItemIn storage folderIds[0]
            let firstChange = (Array.head (this.Journaled storage)).Change.Item

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(outer.Namespace.Value.Parent.LibraryPath, Is.EqualTo(Some configuredRoot), "Stored outer folder")
                    Assert.That(firstChange.ItemId, Is.EqualTo folderIds[0])
                    Assert.That(firstChange.Namespace.Value.Parent.LibraryPath, Is.EqualTo(Some configuredRoot), "Journaled outer folder")

                    Assert.That(
                        (this.ItemIn storage fileId)
                            .Namespace
                            .Value
                            .Parent
                            .ItemId,
                        Is.EqualTo(Some folderIds[1])
                    )

                    Assert.That((storedControl storage).SlotRecordCount, Is.EqualTo 3, "Restoring at free names adds no record."))
            )
        }

    /// #1134: the tree was deleted under U+017F, and the catalog holds only S, which the name identity rule calls a
    /// different name, though comparing ToUpperInvariant results calls them equal. The edit finds no root, so it's
    /// refused as itemTombstoned, and nothing comes back.
    member private this.NoRestoreUnderADistinctRoot() =
        task {
            let storage, folderIds, fileId, _ = this.DeletedTree(2, "none", configuredRoot = "S", deletedRoot = "ſ")
            let actor, provider = actorOver storage LibraryTestGrainFactory.Instance.Value
            use _provider = provider
            let! result = actor.Submit (this.EditOf fileId) "user:test" authorization "corr-distinct-root"
            let receipt = receiptOf result

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.ReasonCode, Is.EqualTo(Some RejectionReason.ItemTombstoned), $"Got {receipt.Outcome} {receipt.ReasonCode}.")

                    for folderId in folderIds do
                        Assert.That((this.ItemIn storage folderId).Tombstone.IsSome, Is.True)

                    Assert.That((this.ItemIn storage fileId).Tombstone.IsSome, Is.True)
                    Assert.That(this.Journaled storage, Is.Empty))
            )
        }

    /// #1134: the file's folder was deleted as U+019B, and another copy made a live folder U+A7DC, the same name under
    /// the name identity rule, so the file goes into that folder. Its path is checked by the live folder's name, as copies
    /// will write it: 1,024 bytes under U+019B, and 1,025 under U+A7DC, which is one too many, so the edit is refused as
    /// pathTooLong and nothing comes back. Checked by the deleted folder's name instead, the edit was accepted and copies
    /// then couldn't write the file.
    member private this.RestoreIntoALiveFolderChecksItsName(liveName: string) =
        task {
            let root =
                String.concat
                    "/"
                    [
                        String.replicate 255 "a"
                        String.replicate 255 "b"
                        String.replicate 255 "c"
                        "r"
                    ]

            let deletedName = "ƛ"
            let fileName = String.replicate 251 "n"
            let livePath = $"{root}/{liveName}/{fileName}"
            Assert.That(Encoding.UTF8.GetByteCount $"{root}/{deletedName}/{fileName}", Is.EqualTo 1024)
            let tooLong = Encoding.UTF8.GetByteCount livePath > 1024

            let storage, _, fileId, occupantId =
                this.DeletedTree(1, "folder", configuredRoot = root, outerName = deletedName, occupantName = liveName, fileName = fileName)

            let actor, provider = actorOver storage LibraryTestGrainFactory.Instance.Value
            use _provider = provider
            let! result = actor.Submit (this.EditOf fileId) "user:test" authorization "corr-live-folder"
            let receipt = receiptOf result
            let file = this.ItemIn storage fileId

            let placed =
                file.Namespace
                |> Option.bind (fun ns -> ns.Parent.ItemId)

            Assert.Multiple(
                Action (fun () ->
                    if tooLong then
                        Assert.That(
                            receipt.ReasonCode,
                            Is.EqualTo(Some RejectionReason.PathTooLong),
                            $"Got {receipt.Outcome} {receipt.ReasonCode}, with the file placed under {placed}."
                        )

                        Assert.That(file.Tombstone.IsSome, Is.True)
                        Assert.That(this.Journaled storage, Is.Empty)
                    else
                        Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
                        Assert.That(placed, Is.EqualTo(Some occupantId)))
            )
        }

    /// #1145 "Long upload" review: submits an edit of a live file through the real actor, `finishedToSubmit` after its
    /// upload finished and `preparedToFinished` after that upload was prepared. Cleanup hasn't run: the session is still
    /// RetentionPending with its Library binding and finalized manifest, before and after the submit, so only the window
    /// decides. Returns the receipt, the store, the file and the operation.
    member private this.SubmitThroughTheWindow (preparedToFinished: Duration) (finishedToSubmit: Duration) (correlationId: string) =
        task {
            let catalog = { longRootCatalog with Libraries = [| "Shared" |] }
            let storage = LibraryMemoryTestStorage()
            let fileId = LibraryDecision.deterministicGuid repositoryId itemId "live-file"

            let file =
                { liveItem fileId ItemKind.File this.SharedRoot "notes.txt" (Guid.NewGuid()) with
                    LastChangeCursor = LibraryTokens.cursor tokenKey repositoryId 2L
                    Content =
                        Some
                            {
                                ContentVersionId = contentVersionId
                                Blake3Hash = String.replicate 64 "b"
                                Sha256Hash = String.replicate 64 "a"
                                Size = 5L
                                CreatedAt = timestamp
                            }
                    ContentRevision = Some "before-edit"
                }

            seedOccupant storage file
            storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), controlWith catalog 10L 1 1)

            let operation = Guid.NewGuid()

            let completedAt =
                SystemClock
                    .Instance
                    .GetCurrentInstant()
                    .Minus(finishedToSubmit)

            let upload =
                { preparedUpload completedAt with
                    UploadSessionId = LibraryDecision.deterministicGuid repositoryId operation "upload-session"
                    StartedAt = completedAt.Minus(preparedToFinished)
                    LibraryPreparation = Some { OperationId = operation; PrincipalId = "user:test"; ExpectedSha256 = String.replicate 64 "a" }
                }

            LibraryTestGrainFactory.Register(repositoryId, upload)

            let registered () =
                LibraryTestGrainFactory.Uploads.Values
                |> Seq.find (fun current -> current.UploadSessionId = upload.UploadSessionId)

            let assertLive (current: UploadSessionDto) (moment: string) =
                Assert.That(current.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending, $"Still RetentionPending {moment}.")
                Assert.That(current.LibraryPreparation.IsSome, Is.True, $"The Library binding is present {moment}.")
                Assert.That(current.FinalizedManifest.IsSome, Is.True, $"The finalized manifest is present {moment}.")
                Assert.That(current.CompletedAt, Is.EqualTo(Some completedAt), $"CompletedAt is unchanged {moment}.")

            assertLive (registered ()) "before the submit"

            let edit =
                LibraryChangeCommand.UpdateContent(
                    operation,
                    $"edit-{operation:N}",
                    fileId,
                    None,
                    { ItemId = fileId; ExpectedContentVersionId = contentVersionId; ExpectedContentRevision = "before-edit" },
                    upload.UploadSessionId
                )

            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! submitted = actor.Submit edit "user:test" authorization correlationId
            assertLive (registered ()) "after the submit"
            return receiptOf submitted, storage, fileId, operation
        }

    /// #1145 "Long upload" review: a submit 61 minutes after its upload finished is rejected with preparedContentExpired
    /// by the window alone, and keeps that receipt; the file is unchanged. With the window check removed, it's accepted.
    member private this.WindowPassedIsRejected() =
        task {
            let! receipt, storage, fileId, operation = this.SubmitThroughTheWindow (Duration.FromMinutes 1L) (Duration.FromMinutes 61L) "corr-window-passed"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Rejected, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
                    Assert.That(receipt.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                    Assert.That(this.HasReceipt storage operation, Is.True, "The rejection keeps its receipt.")
                    Assert.That((this.ItemIn storage fileId).ContentRevision, Is.EqualTo(Some "before-edit"), "The file is unchanged."))
            )
        }

    /// #1145 "Long upload": an upload that finished 40 minutes after it was prepared, submitted through the real actor 30
    /// minutes after it finished, is accepted and changes the file. With the window counted from preparation (70 minutes
    /// ago), the same edit is preparedContentExpired.
    member private this.LongUploadIsAccepted() =
        task {
            let! receipt, storage, fileId, operation = this.SubmitThroughTheWindow (Duration.FromMinutes 40L) (Duration.FromMinutes 30L) "corr-long-upload"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
                    Assert.That(this.HasReceipt storage operation, Is.True, "The acceptance keeps its receipt.")
                    Assert.That((this.ItemIn storage fileId).ContentRevision, Is.Not.EqualTo(Some "before-edit"), "The file changed."))
            )
        }

    /// Only this operation's expired or deleted upload may leave a permanent expiry receipt.
    member private this.SubmitClosedSession(scenario: string) =
        task {
            let catalog = { longRootCatalog with Libraries = [| "Shared" |] }
            let storage = LibraryMemoryTestStorage()
            let fileId = LibraryDecision.deterministicGuid repositoryId itemId "live-file"

            let file =
                { liveItem fileId ItemKind.File this.SharedRoot "notes.txt" (Guid.NewGuid()) with
                    LastChangeCursor = LibraryTokens.cursor tokenKey repositoryId 2L
                    Content =
                        Some
                            {
                                ContentVersionId = contentVersionId
                                Blake3Hash = String.replicate 64 "b"
                                Sha256Hash = String.replicate 64 "a"
                                Size = 5L
                                CreatedAt = timestamp
                            }
                    ContentRevision = Some "before-edit"
                }

            seedOccupant storage file
            storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), controlWith catalog 10L 1 1)

            let operation = Guid.NewGuid()

            let upload =
                if scenario = "cleaned-up-session" then
                    cleanedUpUpload operation
                else
                    unfinishedUpload operation scenario

            LibraryTestGrainFactory.Register(repositoryId, upload)

            let edit =
                LibraryChangeCommand.UpdateContent(
                    operation,
                    $"edit-{operation:N}",
                    fileId,
                    None,
                    { ItemId = fileId; ExpectedContentVersionId = contentVersionId; ExpectedContentRevision = "before-edit" },
                    upload.UploadSessionId
                )

            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value

            if scenario <> "cleaned-up-session"
               && scenario <> "expired" then
                if scenario <> "abandoned" then
                    try
                        let! _ = actor.PrepareContent (startFor upload operation) "corr-invalid-prepare"
                        Assert.Fail("Prepare must reject a different descriptor before reporting expiry.")
                    with
                    | :? InvalidOperationException -> ()

                try
                    let! _ = actor.Submit edit "user:test" authorization "corr-invalid"
                    Assert.Fail("An invalid upload must fail validation.")
                with
                | :? InvalidOperationException -> Assert.That(this.HasReceipt storage operation, Is.False)
            else
                return! this.CheckExpiryReceipt actor storage edit operation fileId
        }

    /// A new activation must replay the stored receipt even when the upload is unavailable.
    member private this.CheckExpiryReceipt (actor: Grace.Actors.Interfaces.IRepositoryLibraryActor) storage edit operation fileId =
        task {
            let! submitted = actor.Submit edit "user:test" authorization "corr-expiry"
            let receipt = receiptOf submitted
            LibraryTestGrainFactory.BeforeUploadRead <- fun _ -> failwith "Replay read the upload."
            let restarted, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! replayed = restarted.Submit edit "user:test" authorization "corr-expiry-replay"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Rejected, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
                    Assert.That(receipt.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                    Assert.That(this.HasReceipt storage operation, Is.True, "The rejection keeps its receipt.")
                    Assert.That(receiptOf replayed, Is.EqualTo receipt, "A resubmit replays the same receipt.")
                    Assert.That((this.ItemIn storage fileId).ContentRevision, Is.EqualTo(Some "before-edit"), "The file is unchanged."))
            )
        }

    /// #1145 "Prepare after cleanup": preparing again for an operation whose upload is registered as `upload` answers
    /// `expected`: preparedContentExpired, or the same live session.
    member private this.PrepareAgain (upload: UploadSessionDto) operation (expected: Result<UploadSessionDto, string>) =
        task {
            LibraryTestGrainFactory.Register(repositoryId, upload)
            let actor, _ = actorOver (LibraryMemoryTestStorage()) LibraryTestGrainFactory.Instance.Value
            let! prepared = actor.PrepareContent (startFor upload operation) "corr-prepare-again"

            let description =
                prepared
                |> Result.map (fun session -> session.LifecycleState)

            Assert.That(prepared, Is.EqualTo expected, sprintf "PrepareContent returned %A." description)
        }

    /// Lose Prepare after Start, then lose the permanent rejection. Both retries use fresh actors over committed state.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.LostPrepareAndLostExpiryReceipt() =
        let upload = UploadSessionProgressFixture()
        let mutable replay = false

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<Grace.Actors.Interfaces.IUploadSessionActor> then
                    if replay then failwith "Receipt replay reopened the upload."
                    box upload.Actor
                elif kind = typeof<Grace.Actors.Interfaces.IReminderActor> then
                    box (upload.Reminders.Reminder(unbox<Guid> key))
                else
                    failwith $"Unexpected grain {kind.Name}.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let storage = LibraryMemoryTestStorage()
                storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), controlWith longRootCatalog 0L 0 0)

                let start =
                    { startFor (operationUpload operationId upload.Started) operationId with
                        OwnerId = Guid.NewGuid()
                        OrganizationId = Guid.NewGuid()
                        ChunkingSuiteId = RabinChunking.SuiteName
                        SamplingPolicySnapshot = "sparse-key-v1"
                    }

                do! upload.Activate()
                let first, provider = actorOver storage factory
                use _first = provider
                let! lost = first.PrepareContent start "lost-prepare"
                Assert.That(Result.isOk lost, Is.True)
                Assert.That(upload.StoredSession.UploadSessionId, Is.EqualTo start.UploadSessionId)
                let deadline = upload.Started + Duration.FromHours 1
                upload.AdvanceTo deadline
                do! upload.Activate()
                let retry, provider = actorOver storage factory
                use _retry = provider
                let! expired = retry.PrepareContent start "retry-prepare"
                Assert.That(expired, Is.EqualTo(Error RejectionReason.PreparedContentExpired: Result<UploadSessionDto, string>))
                Assert.That(Grace.Actors.UploadSession.inactivityDeadline upload.StoredEvents, Is.EqualTo(Some deadline))

                Assert.That(
                    upload.StoredEvents
                    |> Array.exists (fun e ->
                        match e.Event with
                        | UploadSessionEventType.Expired _ -> true
                        | _ -> false),
                    Is.True
                )

                do! upload.Activate()
                let create = LibraryChangeCommand.CreateFile(operationId, "create-file", longRootParent, "new.txt", start.UploadSessionId)
                let! submitted = retry.Submit create "user:test" authorization "lost-submit"
                let receipt = receiptOf submitted
                Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Rejected)
                Assert.That(receipt.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                Assert.That(this.HasReceipt storage operationId, Is.True)

                let writes = storage.WriteCount
                replay <- true
                let restarted, provider = actorOver storage factory
                use _restarted = provider
                let! repeated = restarted.Submit create "user:test" authorization "replay"
                Assert.That(receiptOf repeated, Is.EqualTo receipt)
                Assert.That(storage.WriteCount, Is.EqualTo writes, "Replay must not rewrite the rejection.")
            }
            :> Task)

    /// #1687: a new file or folder inside folders another copy deleted brings each folder back as the same item, top down,
    /// then is created inside them under its own operation. Resubmitting it after a restart returns the same receipt and
    /// writes nothing. On f50f376f6, the actor threw and the copy that sent it stayed blocked.
    member private this.NewItemFreeName(itemKind: string, depth: int) =
        task {
            let storage, folderIds, _, _ = this.DeletedTree(depth, "none")
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let create = this.CreateIn itemKind folderIds[depth - 1] "new"
            let! receipt = actor.Submit create "user:test" authorization "corr-new"
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
            let created = receipt.Change.Value.Item
            let journaled = this.Journaled storage

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(created.ItemKind, Is.EqualTo itemKind)
                    Assert.That(created.Namespace.Value.Name, Is.EqualTo "new")
                    Assert.That(created.Namespace.Value.Parent.ItemId, Is.EqualTo(Some folderIds[depth - 1]))
                    Assert.That(created.Content.IsSome, Is.EqualTo((itemKind = ItemKind.File)))

                    Assert.That(
                        journaled
                        |> Array.map (fun record -> record.Change.Item.ItemId),
                        Is.EqualTo(Array.append folderIds [| created.ItemId |]),
                        "Each folder comes back top down, then the new item."
                    )

                    for level in 1..depth do
                        let folder = this.ItemIn storage folderIds[level - 1]
                        Assert.That(folder.Tombstone.IsNone, Is.True, $"F{level} is still deleted.")
                        Assert.That(folder.Namespace.Value.Name, Is.EqualTo $"F{level}")
                        Assert.That(this.HasReceipt storage journaled[level - 1].Change.OperationId, Is.True)

                    // The seeded tree has a record and a slot for each folder and the deleted file; only the new item adds one.
                    Assert.That((storedControl storage).ItemRecordCount, Is.EqualTo(depth + 2))
                    Assert.That((storedControl storage).SlotRecordCount, Is.EqualTo(depth + 2)))
            )

            let writes = storage.WriteCount
            let restarted, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! again = restarted.Submit create "user:test" authorization "corr-new-again"
            Assert.That(receiptOf again, Is.EqualTo receipt)
            Assert.That(storage.WriteCount, Is.EqualTo writes, "Resubmitting wrote something.")
        }

    /// #1687: another copy took the deleted folder's name. A live folder there takes the new item in and the deleted
    /// folder stays deleted. A file there keeps the name, and the folder comes back at its conflict-copy name.
    member private this.NewItemNameTaken(occupant: string) =
        task {
            let storage, folderIds, _, occupantId = this.DeletedTree(1, occupant)
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let create = this.CreateIn ItemKind.File folderIds[0] "new"
            let! receipt = actor.Submit create "user:test" authorization "corr-new-taken"
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")
            let folder = this.ItemIn storage folderIds[0]
            let parentId = receipt.Change.Value.Item.Namespace.Value.Parent.ItemId

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(this.OccupantIn storage this.SharedRoot "F1", Is.EqualTo(Some occupantId))

                    if occupant = "folder" then
                        Assert.That(folder.Tombstone.IsSome, Is.True, "The deleted folder stays deleted.")
                        Assert.That(parentId, Is.EqualTo(Some occupantId))
                    else
                        let expectedName = Validation.Library.conflictName "Shared" "F1" (LibraryDecision.operationId create) 0
                        Assert.That(folder.Tombstone.IsNone, Is.True)
                        Assert.That(folder.Namespace.Value.Name, Is.EqualTo expectedName)
                        Assert.That(parentId, Is.EqualTo(Some folderIds[0])))
            )
        }

    /// #1687: a create refused for its path, its upload, a record limit or a taken restore operation brings no folder back.
    member private this.NewItemRefused(cause: string) =
        task {
            let configuredRoot = if cause = "path" then longRoot else "Shared"
            let storage, folderIds, _, _ = this.DeletedTree(2, "none", configuredRoot = configuredRoot)
            let name = if cause = "path" then String.replicate 200 "n" else "new"
            let create = this.CreateIn ItemKind.File folderIds[1] name
            let control = storedControl storage
            let full = LibraryDecision.MaximumRecordCount

            match cause with
            | "upload" ->
                this.MoveDeadline
                    create
                    (SystemClock
                        .Instance
                        .GetCurrentInstant()
                        .Minus(Duration.FromSeconds 1.0))
            | "items" -> storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), { control with ItemRecordCount = full })
            | "slots" -> storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), { control with SlotRecordCount = full })
            | "operation" ->
                let inner = this.ItemIn storage folderIds[1]

                let taken =
                    LibraryDecision.restoreFolderOperationId repositoryId (LibraryDecision.operationId create) inner.ItemId inner.Tombstone.Value.DeleteCursor

                let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value

                let! unrelated =
                    actor.Submit (LibraryChangeCommand.CreateDirectory(taken, "unrelated", this.SharedRoot, "unrelated")) "user:test" authorization "corr-taken"

                Assert.That((receiptOf unrelated).Outcome, Is.EqualTo OutcomeKind.Accepted)
            | _ -> ()

            let before = storedControl storage
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! result = actor.Submit create "user:test" authorization "corr-refused"

            Assert.Multiple(
                Action (fun () ->
                    match cause with
                    | "path" -> Assert.That((receiptOf result).ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong))
                    | "upload" -> Assert.That((receiptOf result).ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                    | "operation" ->
                        Assert.That(result, Is.EqualTo(Error RejectionReason.OperationIdentityMismatch: Result<LibraryOperationReceiptDto, string>))
                    | _ -> Assert.That(Result.isError result, Is.True, "A create past the record limit must be refused.")

                    Assert.That(storedControl storage, Is.EqualTo before, "Nothing was committed.")

                    for id in folderIds do
                        Assert.That((this.ItemIn storage id).Tombstone.IsSome, Is.True, "The folder stays deleted."))
            )
        }

    /// #1687: a create crashed after its folder came back, and another copy deleted the folder again. Resubmitting the
    /// create restores the folder again under a new operation and creates one item.
    member private this.NewItemFolderDeletedAgain() =
        let create, storage, folderId, _ = this.FolderBackOnly(fun folderId _ -> this.CreateIn ItemKind.File folderId "new")

        task {
            this.DeleteAgain storage folderId
            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! receipt = actor.Submit create "user:test" authorization "corr-resubmit"
            let receipt = receiptOf receipt
            Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Got {receipt.Outcome} {receipt.ReasonCode}.")

            let restores =
                this.Journaled storage
                |> Array.filter (fun record ->
                    record.Change.Item.ItemId = folderId
                    && record.Change.ChangeKind = ChangeKind.CreateDirectory)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.Change.Value.Item.Namespace.Value.Parent.ItemId, Is.EqualTo(Some folderId))

                    Assert.That((this.ItemIn storage folderId).Tombstone.IsNone, Is.True, "The folder is back again.")

                    Assert.That(restores.Length, Is.EqualTo 2, "The folder is restored once for each delete.")
                    Assert.That((this.Journaled storage).Length, Is.EqualTo 4, "Two restores, one delete and one create."))
            )
        }

    /// #1687: a move into a deleted folder gets a permanent itemTombstoned receipt, and nothing moves or comes back. On
    /// f50f376f6, the actor threw.
    member private this.MoveIntoDeletedFolder() =
        task {
            let storage, folderIds, _, occupantId = this.DeletedTree(1, "none")
            let moving = liveItem occupantId ItemKind.File this.SharedRoot "moving.txt" (Guid.NewGuid())
            seedOccupant storage moving
            let before = storedControl storage

            let move =
                LibraryChangeCommand.Move(
                    Guid.NewGuid(),
                    "move-into-deleted",
                    occupantId,
                    { ItemId = occupantId; ExpectedNamespaceVersion = moving.Namespace.Value.NamespaceVersion },
                    { Kind = "item"; LibraryPath = None; ItemId = Some folderIds[0] }
                )

            let actor, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! receipt = actor.Submit move "user:test" authorization "corr-move"
            let receipt = receiptOf receipt
            let restarted, _ = actorOver storage LibraryTestGrainFactory.Instance.Value
            let! again = restarted.Submit move "user:test" authorization "corr-move-again"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(receipt.ReasonCode, Is.EqualTo(Some RejectionReason.ItemTombstoned))
                    Assert.That(receiptOf again, Is.EqualTo receipt)
                    Assert.That(this.ItemIn storage occupantId, Is.EqualTo moving, "The item stays where it was.")

                    Assert.That(
                        (this.ItemIn storage folderIds[0])
                            .Tombstone
                            .IsSome,
                        Is.True,
                        "The folder stays deleted."
                    )

                    Assert.That(storedControl storage, Is.EqualTo before))
            )
        }

    /// Runs one #1144 story in this process. Only a child process started by `folderRestoreInChild` calls it.
    member this.RunFolderRestore(scenario: string) : Task =
        match scenario with
        | "free-name-1" -> this.FreeName 1 :> Task
        | "free-name-2" -> this.FreeName 2 :> Task
        | "name-taken-by-folder" -> this.NameTakenByFolder() :> Task
        | "name-taken-by-file" -> this.NameTakenByFile() :> Task
        | "crash-between-steps" -> this.CrashBetweenSteps() :> Task
        | "deleted-again" -> this.DeletedAgain() :> Task
        | "deadline-passes" -> this.DeadlinePassesDuringTheRestore() :> Task
        | "restore-operation-taken" -> this.RestoreOperationTaken() :> Task
        | "restore-operation-taken-long-path" -> this.RestoreOperationTakenOverALongPath() :> Task
        | "configured-root-case" -> this.FoldersComeBackUnderTheConfiguredRoot("sHaReD", "Shared") :> Task
        | "configured-root-pinned" -> this.FoldersComeBackUnderTheConfiguredRoot("ƛ", "Ƛ") :> Task
        | "distinct-root" -> this.NoRestoreUnderADistinctRoot() :> Task
        | "live-folder-same-length" -> this.RestoreIntoALiveFolderChecksItsName("ƛ") :> Task
        | "live-folder-too-long" -> this.RestoreIntoALiveFolderChecksItsName("Ƛ") :> Task
        | "window-passed" -> this.WindowPassedIsRejected() :> Task
        | "long-upload-accepted" -> this.LongUploadIsAccepted() :> Task
        | "prepare-expired" ->
            let operation = Guid.NewGuid()
            this.PrepareAgain (unfinishedUpload operation "expired") operation (Error RejectionReason.PreparedContentExpired) :> Task
        | "cleaned-up-session"
        | "expired"
        | "principal"
        | "operation"
        | "session"
        | "repository"
        | "abandoned" -> this.SubmitClosedSession scenario :> Task
        | "prepare-after-cleanup" ->
            let operation = Guid.NewGuid()
            this.PrepareAgain (cleanedUpUpload operation) operation (Error RejectionReason.PreparedContentExpired) :> Task
        | "prepare-after-window" ->
            let operation = Guid.NewGuid()

            let finished =
                SystemClock.Instance.GetCurrentInstant()
                - Duration.FromMinutes 61L

            this.PrepareAgain (operationUpload operation finished) operation (Error RejectionReason.PreparedContentExpired) :> Task
        | "prepare-within-window" ->
            let operation = Guid.NewGuid()

            let upload =
                operationUpload
                    operation
                    (SystemClock.Instance.GetCurrentInstant()
                     - Duration.FromMinutes 16L)

            this.PrepareAgain upload operation (Ok upload) :> Task
        | "new-file-1" -> this.NewItemFreeName(ItemKind.File, 1) :> Task
        | "new-file-2" -> this.NewItemFreeName(ItemKind.File, 2) :> Task
        | "new-folder-1" -> this.NewItemFreeName(ItemKind.Directory, 1) :> Task
        | "new-folder-2" -> this.NewItemFreeName(ItemKind.Directory, 2) :> Task
        | "new-file-name-taken-by-folder" -> this.NewItemNameTaken "folder" :> Task
        | "new-file-name-taken-by-file" -> this.NewItemNameTaken "file" :> Task
        | "new-file-crash" -> this.CrashAtEveryWrite(fun folderId _ -> this.CreateIn ItemKind.File folderId "new") :> Task
        | "new-folder-crash" -> this.CrashAtEveryWrite(fun folderId _ -> this.CreateIn ItemKind.Directory folderId "new") :> Task
        | "new-file-refused-path" -> this.NewItemRefused "path" :> Task
        | "new-file-refused-upload" -> this.NewItemRefused "upload" :> Task
        | "new-file-refused-items" -> this.NewItemRefused "items" :> Task
        | "new-file-refused-slots" -> this.NewItemRefused "slots" :> Task
        | "new-file-refused-operation" -> this.NewItemRefused "operation" :> Task
        | "new-file-deleted-again" -> this.NewItemFolderDeletedAgain() :> Task
        | "move-into-deleted" -> this.MoveIntoDeletedFolder() :> Task
        | other -> invalidArg (nameof scenario) $"No #1144 story is named {other}."

    /// The child process's entry: runs one story and prints why it failed, if it did.
    static member RunFolderRestoreChild(scenario: string) =
        try
            LibraryActorTests()
                .RunFolderRestore(scenario)
                .GetAwaiter()
                .GetResult()

            0
        with
        | ex ->
            Console.WriteLine(ex.ToString())
            1

    /// The Program argument that runs a #1144 story in a child process.
    static member FolderRestoreCommand = "library-folder-restore"

    /// #1144 "Free name": an edit of a file whose folders were all deleted brings each folder back as the same item, top
    /// down, each as its own change with its own receipt, then the file inside them under the edit's own operation.
    /// Restoring at a free name adds no record. On main, the edit is rejected with itemTombstoned.
    [<TestCase(1); TestCase(2)>]
    member _.AnEditUnderDeletedFoldersBringsEachFolderBackThenTheFile(depth: int) = folderRestoreInChild $"free-name-{depth}"

    /// #1144 "Folder name taken by a folder": the file goes into the live folder there; the deleted folder stays deleted.
    [<Test>]
    member _.AnEditWhoseFolderNameWasTakenByAFolderGoesIntoThatFolder() = folderRestoreInChild "name-taken-by-folder"

    /// #1144 "Folder name taken by a file": the folder comes back at its conflict-copy name, with the file inside.
    [<Test>]
    member _.AnEditWhoseFolderNameWasTakenByAFileBringsTheFolderBackBesideIt() = folderRestoreInChild "name-taken-by-file"

    /// #1144 "Crash between steps": a crash before any write of the restore, then a restart and a resubmit, ends the same.
    [<Test>]
    member _.ACrashBetweenRestoreStepsEndsTheSameAfterTheEditIsResubmitted() = folderRestoreInChild "crash-between-steps"

    /// #1144 "Deleted again before the resubmit": the folder is restored again under a new derived operation.
    [<Test>]
    member _.AFolderDeletedAgainBeforeTheResubmitIsRestoredAgain() = folderRestoreInChild "deleted-again"

    /// #1144 review: an upload admitted at the start of a restore stays admitted for the rest of that call.
    [<Test>]
    member _.AnUploadAdmittedAtTheStartOfARestoreStaysAdmittedForThatCall() = folderRestoreInChild "deadline-passes"

    /// #1144 review: a taken restore operation for any folder on the way refuses the edit before any write.
    [<Test>]
    member _.ATakenRestoreOperationForAnyFolderRefusesTheEditBeforeAnyWrite() = folderRestoreInChild "restore-operation-taken"

    /// #1144 review: a taken restore operation refuses the edit before a path refusal could write a receipt.
    [<Test>]
    member _.ATakenRestoreOperationRefusesTheEditBeforeAPathRefusal() = folderRestoreInChild "restore-operation-taken-long-path"

    /// #1134: folders deleted under a case variant, or a spelling the name identity rule calls the same name, come back
    /// under the configured root's spelling.
    [<TestCase("configured-root-case"); TestCase("configured-root-pinned")>]
    member _.FoldersComeBackUnderTheConfiguredRootSpelling(scenario: string) = folderRestoreInChild scenario

    /// #1134: a tree deleted under U+017F doesn't come back through a catalog that holds only S.
    [<Test>]
    member _.ATreeDeletedUnderADistinctRootDoesNotComeBack() = folderRestoreInChild "distinct-root"

    /// #1134: an edit that goes into another copy's live folder checks its path by that folder's own name.
    [<TestCase("live-folder-same-length"); TestCase("live-folder-too-long")>]
    member _.AnEditIntoAnotherCopysFolderChecksThePathByThatFoldersName(scenario: string) = folderRestoreInChild scenario

    /// #1687: a new item inside deleted folders is kept, by the rules an edit follows, whatever took the folder's name
    /// and wherever a crash lands. A create that's refused, and any move into a deleted folder, brings nothing back.
    [<TestCase("new-file-1");
      TestCase("new-file-2");
      TestCase("new-folder-1");
      TestCase("new-folder-2");
      TestCase("new-file-name-taken-by-folder");
      TestCase("new-file-name-taken-by-file");
      TestCase("new-file-crash");
      TestCase("new-folder-crash");
      TestCase("new-file-refused-path");
      TestCase("new-file-refused-upload");
      TestCase("new-file-refused-items");
      TestCase("new-file-refused-slots");
      TestCase("new-file-refused-operation");
      TestCase("new-file-deleted-again");
      TestCase("move-into-deleted")>]
    member _.ANewItemOrMoveUnderADeletedFolder(scenario: string) = folderRestoreInChild scenario

    /// #1687: a parent that never existed, or that is a file, isn't a deleted folder. A create or move into one throws the
    /// error it threw before #1687 and saves nothing, so submitting it again gets the same error and no receipt.
    [<TestCase("create-file", "missing");
      TestCase("create-file", "file");
      TestCase("create-directory", "missing");
      TestCase("create-directory", "file");
      TestCase("move", "missing");
      TestCase("move", "file")>]
    member this.AParentThatWasNeverAFolderKeepsItsErrorAndSavesNoReceipt(change: string, parentState: string) =
        task {


            let operation = Guid.NewGuid()
            let parentId = Guid.NewGuid()
            let parent = { Kind = "item"; LibraryPath = None; ItemId = Some parentId }
            let moving = liveItem (Guid.NewGuid()) ItemKind.File longRootParent "moving.txt" (Guid.NewGuid())

            let actor, storage, provider =
                memoryActor (controlWith longRootCatalog 1L 2 2) (fun storage ->
                    seedOccupant storage moving

                    if parentState = "file" then
                        seedOccupant storage (liveItem parentId ItemKind.File longRootParent "parent.txt" (Guid.NewGuid())))

            use _provider = provider

            let command =
                match change with
                | "create-file" -> LibraryChangeCommand.CreateFile(operation, change, parent, "new", Guid.NewGuid())
                | "create-directory" -> LibraryChangeCommand.CreateDirectory(operation, change, parent, "new")
                | _ ->
                    LibraryChangeCommand.Move(
                        operation,
                        change,
                        moving.ItemId,
                        { ItemId = moving.ItemId; ExpectedNamespaceVersion = moving.Namespace.Value.NamespaceVersion },
                        parent
                    )

            let before = storedControl storage
            let writes = storage.WriteCount

            for attempt in 1..2 do
                let! error =
                    Assert.ThrowsAsync<InvalidOperationException>(
                        Func<Task>(fun () -> actor.Submit command "user:test" authorization $"corr-{attempt}" :> Task)
                    )

                Assert.That(error.Message, Is.EqualTo "The Library parent does not identify a live directory.")

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(this.HasReceipt storage operation, Is.False, "No receipt is saved.")
                    Assert.That(storage.WriteCount, Is.EqualTo writes, "Nothing is written.")
                    Assert.That(storedControl storage, Is.EqualTo before)
                    Assert.That(this.ItemIn storage moving.ItemId, Is.EqualTo moving))
            )

        }

    /// #1687: a create into a known deleted folder whose Library is gone can't bring the folder back, so it still gets a
    /// saved itemTombstoned receipt, as an edit of a deleted file there does.
    [<Test>]
    member this.ACreateInADeletedFolderWhoseLibraryIsGoneIsRejectedOnce() =
        task {
            let storage, folderIds, _, _ = this.DeletedTree(1, "none", deletedRoot = "Gone")
            let actor, provider = actorOver storage null
            use _provider = provider
            let create = this.CreateIn ItemKind.Directory folderIds[0] "new"
            let! first = actor.Submit create "user:test" authorization "corr-gone"
            let writes = storage.WriteCount
            let! again = actor.Submit create "user:test" authorization "corr-gone-again"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That((receiptOf first).ReasonCode, Is.EqualTo(Some RejectionReason.ItemTombstoned))
                    Assert.That(receiptOf again, Is.EqualTo(receiptOf first))
                    Assert.That(this.HasReceipt storage (LibraryDecision.operationId create), Is.True)
                    Assert.That(storage.WriteCount, Is.EqualTo writes, "Resubmitting wrote something.")

                    Assert.That(
                        (this.ItemIn storage folderIds[0])
                            .Tombstone
                            .IsSome,
                        Is.True
                    )

                    Assert.That(this.Journaled storage, Is.Empty))
            )
        }

    /// #1145 "Long upload": a submit 61 minutes after its upload finished is rejected as expired by the window alone,
    /// while the session is still RetentionPending with its binding and manifest.
    [<Test>]
    member _.ASubmitSixtyOneMinutesAfterItsUploadFinishedIsExpiredByTheWindowAlone() = folderRestoreInChild "window-passed"

    /// #1145 "Long upload": an upload that finished 40 minutes after it was prepared, submitted 30 minutes after it
    /// finished, is accepted through the actor. Counted from preparation, it was expired.
    [<Test>]
    member _.ALongUploadSubmittedThirtyMinutesAfterItFinishesIsAcceptedThroughTheActor() = folderRestoreInChild "long-upload-accepted"

    /// #1145 "Cleaned-up session": a submit after cleanup deleted its upload session is a permanent preparedContentExpired
    /// receipt, not an exception.
    [<Test>]
    member _.ASubmitAfterItsUploadSessionWasCleanedUpIsRejectedAsExpired() = folderRestoreInChild "cleaned-up-session"

    /// #1145 "Prepare after cleanup": preparing again for an operation whose session was deleted, or whose window passed,
    /// answers preparedContentExpired instead of handing back the dead session. On main, the first throws and the second
    /// returns the session.
    [<TestCase("prepare-after-cleanup"); TestCase("prepare-after-window")>]
    member _.PreparingAgainAfterTheSessionIsDeadIsExpired(scenario: string) = folderRestoreInChild scenario

    /// #1145: preparing again inside the window still hands back the same session, so an interrupted upload resumes.
    [<Test>]
    member _.PreparingAgainInsideTheWindowReturnsTheSameSession() = folderRestoreInChild "prepare-within-window"

    /// A timed-out upload has no usable time left, even when retention has just started.
    [<TestCase("prepare-expired"); TestCase("expired")>]
    member _.UnfinishedExpiryBeforeCleanup(scenario: string) = folderRestoreInChild scenario

    /// A different upload or an abandonment cannot establish an expiry receipt.
    [<TestCase("principal"); TestCase("operation"); TestCase("session"); TestCase("repository"); TestCase("abandoned")>]
    member _.InvalidUnfinishedUploadLeavesNoReceipt(scenario: string) = folderRestoreInChild scenario
