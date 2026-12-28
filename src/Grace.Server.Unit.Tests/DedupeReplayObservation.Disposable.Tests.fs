namespace Grace.Server.Tests

open Giraffe
open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Parameters.Storage
open Grace.Types
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Grace.Types.Repository
open Grace.Types.UploadSession
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open Orleans
open System
open System.Collections.Generic
open System.IO
open System.Security.Claims
open System.Threading.Tasks

/// What one HTTP handler call returned and which calls and writes it caused.
type ReplayObservation =
    {
        Step: string
        Status: int
        Replayed: bool option
        Error: string
        HandleCalls: int
        SessionReads: int
        SessionWrites: int
        MetadataReads: int
        PostingReads: int
        BlockWindowReads: int
        PostingPrunes: int
    }

/// Sends one started session's requests and records what each one caused.
type ReplayHarness
    (
        cluster: DedupeIndexCluster,
        stored: StoredGrainDocument<List<UploadSessionEvent>>,
        sessionId: Guid,
        scope: RelativePath,
        invoke: StorageParameters -> HttpHandler -> Task<int * string>
    ) =
    let calls = Dictionary<string, int>()

    /// Counts one call to the UploadSession grain reference.
    member _.Count(name: string) = calls[name] <- calls.GetValueOrDefault name + 1

    /// Every recorded step, in order.
    member val Steps = ResizeArray<ReplayObservation>()

    /// The session as its committed document describes it.
    member _.Stored() =
        ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> stored.Document.Value)
        |> Seq.fold (fun session event -> UploadSessionDto.UpdateDto event session) UploadSessionDto.Default

    /// Runs one request and records the change in every counter.
    member private this.Send (step: string) (parameters: StorageParameters) (handler: HttpHandler) =
        task {
            let snapshot () =
                [|
                    calls.GetValueOrDefault "Handle"
                    calls.GetValueOrDefault "Get"
                    stored.Writes
                    cluster.Calls "Metadata.Get"
                    cluster.Calls "Posting.Get"
                    cluster.Calls "BlockWindows.Get"
                    cluster.Calls "Posting.RemoveReferences"
                |]

            let before = snapshot ()
            let! status, body = invoke parameters handler
            let change = Array.map2 (-) (snapshot ()) before
            use document = Text.Json.JsonDocument.Parse(body: string)
            let root = document.RootElement

            let replayed =
                match root.TryGetProperty "ReturnValue" with
                | true, value when value.ValueKind = Text.Json.JsonValueKind.Object ->
                    match value.TryGetProperty "WasIdempotentReplay" with
                    | true, flag -> Some(flag.GetBoolean())
                    | _ -> None
                | _ -> None

            let error =
                match root.TryGetProperty "Error" with
                | true, value -> value.ToString()
                | _ -> String.Empty

            let observation =
                {
                    Step = step
                    Status = status
                    Replayed = replayed
                    Error = error
                    HandleCalls = change[0]
                    SessionReads = change[1]
                    SessionWrites = change[2]
                    MetadataReads = change[3]
                    PostingReads = change[4]
                    BlockWindowReads = change[5]
                    PostingPrunes = change[6]
                }

            this.Steps.Add observation
            return observation, body
        }

    /// Sends DiscoverContentBlocks and returns its result.
    member this.Discover (step: string) (keyChunks: ChunkAddress array) =
        task {
            let! observation, body = this.Send step (DiscoverContentBlocksParameters(KeyChunkAddresses = keyChunks)) Grace.Server.Storage.DiscoverContentBlocks
            Assert.That(observation.Status, Is.EqualTo 200, body)
            let value = Text.Json.JsonSerializer.Deserialize<GraceReturnValue<DiscoverContentBlocksResult>>(body, Constants.JsonSerializerOptions)
            return value.ReturnValue
        }

    /// Sends IssueDedupeDiscovery.
    member this.Issue (step: string) (parameters: IssueDedupeDiscoveryParameters) =
        task {
            parameters.UploadSessionId <- sessionId
            parameters.AuthorizedScope <- scope
            let! observation, _ = this.Send step parameters Grace.Server.Storage.IssueDedupeDiscovery
            return observation
        }

    /// Sends ClaimReuseRanges.
    member this.Claim (step: string) (parameters: ClaimReuseRangesParameters) =
        task {
            parameters.UploadSessionId <- sessionId
            parameters.AuthorizedScope <- scope
            let! observation, _ = this.Send step parameters Grace.Server.Storage.ClaimReuseRanges
            return observation
        }

/// Disposable observation for Issue #1369: replays through the real storage handlers, UploadSession grain,
/// ContentBlockMetadata grain and dedupe index grains, over in-memory documents and synthetic content.
[<Parallelizable(ParallelScope.Self)>]
type DedupeReplayObservationTests() =

    let repositoryId = Guid.Parse("c0b1f0f4-6a0e-4a0b-9d0c-136900000001")
    let ownerId = Guid.Parse("c0b1f0f4-6a0e-4a0b-9d0c-136900000002")
    let organizationId = Guid.Parse("c0b1f0f4-6a0e-4a0b-9d0c-136900000003")
    let storagePoolId = StoragePoolRouting.defaultStoragePoolId
    let scope = RelativePath "/src/synthetic.bin"
    let now () = SystemClock.Instance.GetCurrentInstant()

    /// Event metadata for setup commands.
    let metadata correlationId : EventMetadata =
        {
            Timestamp = now ()
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// Fails setup when a grain refuses a command.
    let require (result: GraceResult<'T>) =
        match result with
        | Ok _ -> ()
        | Error error -> failwith error.Error

    /// The synthetic file: one single-chunk content block.
    let bytes = Text.Encoding.UTF8.GetBytes "synthetic content for Issue 1369"

    let block =
        match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = bytes } ] with
        | Ok block -> block
        | Error error -> failwith $"The synthetic content block did not encode: {error}"

    let keyChunks =
        block.Chunks
        |> Array.map (fun chunk -> chunk.Address)

    let manifest =
        let draft =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                bytes.LongLength,
                storagePoolId,
                [
                    ContentBlock.Create(block.Address, 0L, bytes.LongLength)
                ]
            )

        { draft with ManifestAddress = ContentAddress.computeManifestAddressForManifest draft }

    let startCommand sessionId =
        UploadSessionCommand.Start
            {
                UploadSessionId = sessionId
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                StoragePoolId = storagePoolId
                AuthorizedScope = scope
                FileContentHash = manifest.FileContentHash
                ExpectedSize = bytes.LongLength
                ChunkingSuiteId = RabinChunking.SuiteName
                BranchId = None
                SamplingPolicySnapshot = "sparse-key-v1"
                OperationId = "start"
                LibraryPreparation = None
            }

    let sessionDocument () =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)),
            (fun () -> List<UploadSessionEvent>())
        )

    /// Counts the block into one more saved manifest, which raises its authoritative metadata version.
    let raiseMetadataVersion (cluster: DedupeIndexCluster) =
        task {
            let grain = cluster.MetadataGrain block.Address
            let! before = grain.Get "version"

            let adjust: AdjustContentBlockActiveManifestCount =
                {
                    OperationId = $"saved-{before.Value.MetadataVersion}"
                    ExpectedMetadataVersion = before.Value.MetadataVersion
                    StoragePoolId = storagePoolId
                    ContentBlockAddress = block.Address
                    Delta = 1
                }

            let! adjusted = grain.AdjustActiveManifestCount adjust (metadata "saved")
            require adjusted
            let! after = grain.Get "version"
            Assert.That(after.Value.MetadataVersion, Is.GreaterThan before.Value.MetadataVersion)
        }

    /// Uploads, finalizes and saves the synthetic file in one session, then indexes it.
    let seed (cluster: DedupeIndexCluster) =
        task {
            let sessionId = Guid.NewGuid()
            let! actor = cluster.ActivateSession sessionId (sessionDocument ())

            let commands =
                [
                    startCommand sessionId
                    UploadSessionCommand.RegisterBlockUploadIntent
                        {
                            OperationId = "intent"
                            ContentBlockAddress = block.Address
                            LogicalOffset = 0L
                            LogicalLength = bytes.LongLength
                            ExpectedPayloadLength = block.Payload.LongLength
                        }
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
                                    ETag = Some "etag"
                                }
                        }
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
                ]

            for command in commands do
                let! result = actor.Handle command (metadata "seed")
                require result

            do! raiseMetadataVersion cluster
            let! _ = cluster.DrainHints()
            ()
        }

    /// Sends one request through a real HTTP handler and its JSON binding.
    let invoke (parameters: StorageParameters) (handler: HttpHandler) : Task<int * string> =
        task {
            parameters.OwnerId <- string ownerId
            parameters.OrganizationId <- string organizationId
            parameters.RepositoryId <- string repositoryId
            parameters.CorrelationId <- "observe-1369"
            use activity = new Diagnostics.Activity("observe-1369")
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
                    OwnerId = ownerId
                    OrganizationId = organizationId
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
            return context.Response.StatusCode, Text.Encoding.UTF8.GetString((context.Response.Body :?> MemoryStream).ToArray())
        }

    /// Runs one scenario over a seeded index and a second started session, then writes its observations.
    let observe (name: string) (body: DedupeIndexCluster -> ReplayHarness -> Task<unit>) : Task =
        let cluster = DedupeIndexCluster(storagePoolId)

        cluster.Run (fun () ->
            task {
                do! seed cluster
                let sessionId = Guid.NewGuid()
                let stored = sessionDocument ()
                let! session = cluster.ActivateSession sessionId stored
                let! started = session.Handle (startCommand sessionId) (metadata "start")
                require started
                let harness = ReplayHarness(cluster, stored, sessionId, scope, invoke)

                let counted =
                    ActorTestHarness.dispatchProxy<IUploadSessionActor> (fun methodInfo arguments ->
                        harness.Count methodInfo.Name
                        methodInfo.Invoke(session, arguments))

                let repositoryDto =
                    { RepositoryDto.Default with RepositoryId = repositoryId; OwnerId = ownerId; OrganizationId = organizationId; UpdatedAt = Some(now ()) }

                let repository =
                    ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                        match methodInfo.Name with
                        | "Get" -> box (Task.FromResult repositoryDto)
                        | other -> failwith $"Unexpected repository call {other}.")

                let inner = Context.orleansClient
                let sessionKey = ref (null: obj)

                /// Routes every grain except the session and the repository to the cluster's own factory.
                let factory =
                    ActorTestHarness.grainFactory (fun grainInterface key ->
                        if grainInterface = typeof<IUploadSessionActor> then
                            // The proxy derives a private Repository-scoped key; every request must resolve the same one.
                            if isNull sessionKey.Value then sessionKey.Value <- key
                            Assert.That(key, Is.EqualTo sessionKey.Value)
                            box counted
                        elif grainInterface = typeof<IRepositoryActor> then
                            box repository
                        else
                            let getGrain =
                                typeof<IGrainFactory>.GetMethods ()
                                |> Array.find (fun candidate ->
                                    let inputs = candidate.GetParameters()

                                    candidate.Name = "GetGrain"
                                    && candidate.GetGenericArguments().Length = 1
                                    && inputs.Length = 2
                                    && inputs[0].ParameterType = key.GetType())

                            getGrain
                                .MakeGenericMethod(grainInterface)
                                .Invoke(inner, [| key; null |]))

                let previous = Grace.Server.ApplicationContext.grainFactory

                try
                    Context.setOrleansClient factory
                    Grace.Server.ApplicationContext.grainFactory <- factory
                    do! body cluster harness
                finally
                    Context.setOrleansClient inner
                    Grace.Server.ApplicationContext.grainFactory <- previous
                    let json = Text.Json.JsonSerializer.Serialize(harness.Steps.ToArray(), Constants.JsonSerializerOptions)

                    match Environment.GetEnvironmentVariable "ISSUE1369_OBSERVATIONS" with
                    | directory when not (String.IsNullOrWhiteSpace directory) -> File.WriteAllText(Path.Combine(directory, $"{name}.json"), json)
                    | _ -> TestContext.Progress.WriteLine $"ISSUE1369 {name} {json}"
            }
            :> Task)

    let issue operationId (lifetime: Duration) hints =
        IssueDedupeDiscoveryParameters(
            OperationId = operationId,
            ExpiresAt = (now ()).Plus lifetime,
            MinimumReuseRunLength = 1,
            KeyChunkAddresses = keyChunks,
            Hints = hints
        )

    let claim operationId discoveryId hints = ClaimReuseRangesParameters(OperationId = operationId, DiscoveryOperationId = discoveryId, Hints = hints)

    let lifetime = Duration.FromMinutes 10L

    /// Discovers through the handler and returns the hints a client would send.
    let hintsFrom (harness: ReplayHarness) step =
        task {
            let! result = harness.Discover step keyChunks
            Assert.That(result.CandidateContentBlocks, Has.Length.EqualTo 1, "The seeded candidate must be discoverable.")

            return
                result.CandidateContentBlocks
                |> Array.map DedupeIndex.toReuseRangeHint
        }

    /// A replay that the grain answered from its recorded operation.
    let assertReplayed (step: ReplayObservation) =
        Assert.That((step.Status, step.Replayed, step.HandleCalls, step.SessionWrites), Is.EqualTo((200, Some true, 1, 0)), $"{step}")

    /// A first command that the grain recorded.
    let assertRecorded (step: ReplayObservation) =
        Assert.That((step.Status, step.Replayed, step.HandleCalls, step.SessionWrites), Is.EqualTo((200, Some false, 1, 1)), $"{step}")

    /// A request the handler refused without calling Handle.
    let assertRefusedBeforeHandle (message: string) (step: ReplayObservation) =
        Assert.That((step.Status, step.HandleCalls, step.SessionWrites), Is.EqualTo((400, 0, 0)), $"{step}")
        Assert.That(step.Error, Does.Contain message)

    /// I0 to I3: the same discovery OperationId before and after the block's metadata version changes.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.IssueReplayAcrossMetadataVersions() =
        observe "issue-metadata-version" (fun cluster harness ->
            task {
                let! hints = hintsFrom harness "discover"
                let request = issue "discovery" lifetime hints
                let! first = harness.Issue "first issue" request
                assertRecorded first
                let! control = harness.Issue "control replay" request
                assertReplayed control

                do! raiseMetadataVersion cluster
                let! lagging = harness.Issue "replay, version changed, index not yet updated" request
                assertReplayed lagging

                let! _ = cluster.DrainHints()
                let! refused = harness.Issue "replay, version changed, index updated" request
                assertRefusedBeforeHandle "must come from server discovery candidates." refused

                let! refreshed = hintsFrom harness "discover after version change"
                Assert.That(refreshed[0].MetadataVersion, Is.GreaterThan hints[0].MetadataVersion)
                let! renewed = harness.Issue "same OperationId with refreshed hints" (issue "discovery" lifetime refreshed)
                assertReplayed renewed
                Assert.That(harness.Stored().DedupeDiscovery.Value.Hints, Is.EqualTo hints, "The stored snapshot keeps the first hints.")
            })

    /// C0 and C1: the same claim before and after its discovery expires.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ClaimReplayAcrossExpiry() =
        observe "claim-expiry" (fun _ harness ->
            task {
                let! hints = hintsFrom harness "discover"
                // Every other grain test waits while this one does, so the discovery lives only as long as the calls below need.
                let discovery = issue "discovery" (Duration.FromSeconds 3L) hints
                let! issued = harness.Issue "issue" discovery
                assertRecorded issued
                let request = claim "claim" "discovery" hints
                let! first = harness.Claim "first claim" request
                assertRecorded first
                let! control = harness.Claim "control replay before expiry" request
                assertReplayed control

                while now () <= discovery.ExpiresAt do
                    do! Task.Delay 100

                let! refused = harness.Claim "replay after expiry" request
                assertRefusedBeforeHandle "Dedupe discovery has expired" refused
                Assert.That(harness.Stored().ClaimedReuseRanges, Has.Length.EqualTo 1, "The first claim stays recorded.")
            })

    /// C0, C2 and C3: the same claim before and after another discovery replaces the one it names.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ClaimReplayAcrossReplacement() =
        observe "claim-replacement" (fun _ harness ->
            task {
                let! hints = hintsFrom harness "discover"
                let original = issue "discovery-1" lifetime hints
                let! issued = harness.Issue "issue discovery-1" original
                assertRecorded issued
                let request = claim "claim" "discovery-1" hints
                let! first = harness.Claim "first claim" request
                assertRecorded first
                let! control = harness.Claim "control replay before replacement" request
                assertReplayed control

                let! replaced = harness.Issue "issue discovery-2" (issue "discovery-2" lifetime hints)
                assertRecorded replaced
                let! refused = harness.Claim "replay after replacement" request
                assertRefusedBeforeHandle "does not match the active discovery" refused
                Assert.That(harness.Stored().ClaimedReuseRanges, Has.Length.EqualTo 1, "The first claim stays recorded.")

                let! renamed = harness.Claim "same claim OperationId naming discovery-2" (claim "claim" "discovery-2" hints)
                assertReplayed renamed
                let! older = harness.Issue "replay discovery-1 after replacement" original
                assertReplayed older
                Assert.That(harness.Stored().DedupeDiscovery.Value.OperationId, Is.EqualTo "discovery-2", "A replay does not reactivate discovery-1.")
            })

    /// C4: the same claim before and after the block's metadata version changes.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ClaimReplayAcrossMetadataVersions() =
        observe "claim-metadata-version" (fun cluster harness ->
            task {
                let! hints = hintsFrom harness "discover"
                let! issued = harness.Issue "issue" (issue "discovery" lifetime hints)
                assertRecorded issued
                let request = claim "claim" "discovery" hints
                let! first = harness.Claim "first claim" request
                assertRecorded first
                let! control = harness.Claim "control replay" request
                assertReplayed control
                do! raiseMetadataVersion cluster
                let! _ = cluster.DrainHints()
                let! after = harness.Claim "replay after version change" request
                assertReplayed after
            })

    /// L1 to L4: one kind of optional index read fails, then recovers.
    [<TestCase("Posting.Get"); TestCase("BlockWindows.Get")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FailedIndexLookup(failing: string) =
        observe $"lookup-{failing}" (fun cluster harness ->
            task {
                let! hints = hintsFrom harness "discover"

                let! miss =
                    harness.Discover
                        "ordinary miss"
                        [|
                            ContentAddress.computeBlake3Hex [| 1uy |]
                        |]

                let request = issue "discovery" lifetime hints

                let fail () = cluster.BeforeCall <- fun name _ -> if name = failing then failwith "synthetic index read failure"
                let recover () = cluster.BeforeCall <- fun _ _ -> ()

                fail ()
                let! failed = harness.Discover "discover during failure" keyChunks
                Assert.That(failed.CandidateContentBlocks, Is.Empty)
                Assert.That(failed.IsPartial, Is.True)
                Assert.That((failed.IsPartial, failed.Message), Is.EqualTo((miss.IsPartial, miss.Message)), "A failure reads like an ordinary miss.")
                let! refusedFirst = harness.Issue "first issue during failure" request
                assertRefusedBeforeHandle "must come from server discovery candidates." refusedFirst

                recover ()
                let! first = harness.Issue "first issue after recovery" request
                assertRecorded first
                let! control = harness.Issue "control replay" request
                assertReplayed control

                fail ()
                let! refusedReplay = harness.Issue "replay during failure" request
                assertRefusedBeforeHandle "must come from server discovery candidates." refusedReplay

                recover ()
                let! recovered = harness.Issue "replay after recovery" request
                assertReplayed recovered
                Assert.That(cluster.Calls "Posting.RemoveReferences", Is.Zero, "A failed read must not prune a posting.")
            })
