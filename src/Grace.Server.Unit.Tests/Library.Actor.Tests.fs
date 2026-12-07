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

    let preparedUpload expiresAt =
        let manifest = preparedManifest ()

        { UploadSessionDto.Default with
            UploadSessionId = Guid.Parse("918d5491-fc38-4010-886c-17541171670f")
            RepositoryId = repositoryId
            StoragePoolId = manifest.StoragePoolId
            AuthorizedScope = RelativePath "Library/918d5491-fc38-4010-886c-17541171670f"
            FileContentHash = manifest.FileContentHash
            ExpectedSize = manifest.Size
            LifecycleState = UploadSessionLifecycleState.RetentionPending
            FinalizedManifestAddress = Some manifest.ManifestAddress
            FinalizedManifest = Some manifest
            LibraryPreparation = Some { OperationId = operationId; PrincipalId = "user:test"; ExpectedSha256 = String.replicate 64 "a"; ExpiresAt = expiresAt }
        }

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

    /// Conflict names stay portable for Unicode input, huge extensions, and numbered retries.
    [<Test>]
    member _.ConflictNamesRemainBoundedAndDeterministicAcrossRetries() =
        let original =
            String.replicate 100 "😀"
            + "."
            + String.replicate 300 "x"

        let first = Grace.Shared.Validation.Library.conflictName original operationId 0
        let second = Grace.Shared.Validation.Library.conflictName original operationId 12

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
        let first = Grace.Shared.Validation.Library.conflictName original operationId 0
        let second = Grace.Shared.Validation.Library.conflictName original operationId 1

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Library.normalizeName original, Is.EqualTo(Ok original: Result<string, string>))
                Assert.That(Library.normalizeName first, Is.EqualTo(Ok first: Result<string, string>))
                Assert.That(Library.normalizeName second, Is.EqualTo(Ok second: Result<string, string>))
                Assert.That(first, Does.StartWith(stem + ".aaa"))
                Assert.That(first, Does.EndWith(".conflict-6aa16ee48")))
        )

    /// Directory moves reject a descendant path that exceeds the repository-relative UTF-8 limit.
    [<Test>]
    member _.MovedDescendantsMustStayWithinOwnedPortablePaths() =
        let root = { Kind = "root"; LibraryPath = Some "Media"; ItemId = None }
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
            let firstChoice = Grace.Shared.Validation.Library.conflictName "Photos" operation 0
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
                    Assert.That(item.Namespace.Value.Name, Is.EqualTo(Grace.Shared.Validation.Library.conflictName "Photos" operation 1))

                    Assert.That(
                        receipt.Change.Value.Conflict,
                        Is.EqualTo(Some { OriginalItemId = fileId; BaseContentVersionId = None; BaseContentRevision = None })
                    )

                    Assert.That(control.ItemRecordCount, Is.EqualTo(3))
                    Assert.That(control.SlotRecordCount, Is.EqualTo(3))
                    Assert.That(receiptOf again, Is.EqualTo(receipt)))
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

    /// A conflict copy is held to the same 1,024-byte path limit as the name it came from. This name fits, but its
    /// conflict-copy name doesn't.
    [<Test>]
    member _.ConflictCopyOfACreateRejectsAPathOverLimit() =
        task {
            let name = String.replicate 130 "n"
            let file = liveItem (Guid.NewGuid()) ItemKind.File longRootParent name (Guid.NewGuid())
            let actor, _, provider = memoryActor (controlWith longRootCatalog 1L 1 1) (fun storage -> seedOccupant storage file)
            use _provider = provider

            let! result = actor.Submit (createDirectory (Guid.NewGuid()) name) "user:test" authorization "corr-conflict-long"
            Assert.That((receiptOf result).ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong))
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

                    Assert.That(receipt.Change.Value.Item.Namespace.Value.Name, Is.EqualTo(Grace.Shared.Validation.Library.conflictName name operation 0)))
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

    /// A valid preparation stops being consumable at its declared expiry boundary.
    [<Test>]
    member _.PreparedUploadExpiresAtThePersistedBoundary() =
        let upload = preparedUpload timestamp

        let before = LibraryTransfer.validatePreparedUpload (timestamp - Duration.FromTicks(1L)) repositoryId operationId "user:test" upload

        let atBoundary = LibraryTransfer.validatePreparedUpload timestamp repositoryId operationId "user:test" upload

        Assert.Multiple(
            Action (fun () ->
                match before with
                | Error reason -> Assert.Fail($"Expected valid preparation before expiry, got {reason}.")
                | Ok (binding, manifest) ->
                    Assert.That(binding.ExpiresAt, Is.EqualTo(timestamp))
                    Assert.That(manifest, Is.EqualTo(upload.FinalizedManifest.Value))

                match atBoundary with
                | Error reason -> Assert.That(reason, Is.EqualTo(RejectionReason.PreparedContentExpired))
                | Ok _ -> Assert.Fail("Expected the preparation to expire at its persisted boundary."))
        )

    /// An upload that expires during its awaited actor read is validated against the later observation time.
    [<Test>]
    member _.PreparedUploadExpiryIsObservedAfterAwaitedRead() =
        task {
            let upload = preparedUpload timestamp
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

    /// #1144 seeding: a catalog whose only Library is "Shared", and control committed at cursor 10.
    member private this.DeletedTree(depth: int, occupant: string) =
        let catalog = { longRootCatalog with Libraries = [| "Shared" |] }
        let storage = LibraryMemoryTestStorage()

        let folderIds =
            [|
                for level in 1..depth -> LibraryDecision.deterministicGuid repositoryId itemId $"folder-{level}"
            |]

        let fileId = LibraryDecision.deterministicGuid repositoryId itemId "file"
        let occupantId = LibraryDecision.deterministicGuid repositoryId itemId "occupant"

        let parentOf level =
            if level = 0 then
                this.SharedRoot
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
            { liveItem fileId ItemKind.File (parentOf depth) "notes.txt" (Guid.NewGuid()) with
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
            seedDeleted (liveItem folderIds[level - 1] ItemKind.Directory (parentOf (level - 1)) $"F{level}" (Guid.NewGuid())) (int64 (3 + depth - level))

        match occupant with
        | "folder" -> seedOccupant storage (liveItem occupantId ItemKind.Directory this.SharedRoot "F1" (Guid.NewGuid()))
        | "file" ->
            seedOccupant
                storage
                { file with ItemId = occupantId; Namespace = Some { Parent = this.SharedRoot; Name = "F1"; NamespaceVersion = Guid.NewGuid() } }
        | _ -> ()

        let items = depth + 1 + (if occupant = "none" then 0 else 1)
        storage.Store("Grace.Library.Control.v2", repositoryId.ToString("D"), controlWith catalog 10L items (depth + 1))
        storage, folderIds, fileId, occupantId

    /// #1144: an edit of `fileId` from a copy that never saw it deleted, with its upload registered for the fake grains.
    member private _.EditOf(fileId: Guid) =
        let operation = Guid.NewGuid()
        let upload = preparedUpload (timestamp.Plus(Duration.FromDays 36500))

        let upload =
            { upload with
                UploadSessionId = Guid.NewGuid()
                LibraryPreparation =
                    upload.LibraryPreparation
                    |> Option.map (fun binding -> { binding with OperationId = operation })
            }

        LibraryTestGrainFactory.Register(repositoryId, upload)

        LibraryChangeCommand.UpdateContent(
            operation,
            $"edit-{operation:N}",
            fileId,
            None,
            { ItemId = fileId; ExpectedContentVersionId = contentVersionId; ExpectedContentRevision = "before-delete" },
            upload.UploadSessionId
        )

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
            let expectedName = Validation.Library.conflictName "F1" (LibraryDecision.operationId edit) 0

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
    member private this.CrashBetweenSteps() =
        task {
            let baseline, folderIds, fileId, _ = this.DeletedTree(2, "none")
            let edit = this.EditOf fileId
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
    member private this.FolderBackFileDeleted() =
        // Tries each write in turn until a crash there leaves that state.
        let rec find write =
            let storage, folderIds, fileId, _ = this.DeletedTree(1, "none")
            let edit = this.EditOf fileId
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
               && (this.ItemIn storage fileId).Tombstone.IsSome then
                edit, storage, folderIds[0], fileId
            elif write > 40 then
                failwith "No crash left the folder back and the file deleted."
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
            // Another copy deletes the restored, empty folder: its tombstone, its vacated slot, its journal record.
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

    /// Registers `edit`'s upload again with its deadline moved to `expiresAt`.
    member private _.MoveDeadline (edit: LibraryChangeCommand) (expiresAt: Instant) =
        let operationId = LibraryDecision.operationId edit

        let upload =
            LibraryTestGrainFactory.Uploads.Values
            |> Seq.find (fun upload -> upload.LibraryPreparation.Value.OperationId = operationId)

        LibraryTestGrainFactory.Register(
            repositoryId,
            { upload with
                LibraryPreparation =
                    upload.LibraryPreparation
                    |> Option.map (fun binding -> { binding with ExpiresAt = expiresAt })
            }
        )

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
                + Validation.Library.conflictName outerName operationId 0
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
