namespace Grace.Server.Tests

open Azure.Storage
open Grace.Types.Authorization
open Grace.Server.Security
open Giraffe
open Giraffe.EndpointRouting
open Grace.Server.Unit.Tests
open Azure.Storage.Blobs
open Grace.Actors.Interfaces
open Grace.Actors.PromotionSet
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Services
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.PromotionSet
open Grace.Types.PromotionSetConflictModel
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Text
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks

/// Blob storage over loopback HTTP, kept in memory, so the real Azure SDK reads and writes the same bytes that production
/// code gives it. Signed URLs work too. It keeps no snapshots, leases or tags.
type InMemoryBlobServer private (app: WebApplication, blobs: ConcurrentDictionary<string, byte array>) =

    /// Every stored blob, by URL path.
    member _.Blobs = blobs

    /// A client for one container, holding a made-up key so that it can sign URLs.
    member _.Container(name: string) =
        let credential = StorageSharedKeyCredential("blobs", Convert.ToBase64String(Array.zeroCreate<byte> 32))
        let options = BlobClientOptions()
        options.Retry.MaxRetries <- 0
        BlobContainerClient(Uri $"{Seq.head app.Urls}/blobs/{name}", credential, options)

    /// Answers one Blob request.
    static member private Answer(blobs: ConcurrentDictionary<string, byte array>, blocks: ConcurrentDictionary<string, byte array>, context: HttpContext) =
        task {
            let path = context.Request.Path.Value
            let response = context.Response
            use body = new MemoryStream()
            do! context.Request.Body.CopyToAsync body
            let written = body.ToArray()
            response.Headers.ETag <- "\"1\""
            response.Headers.LastModified <- "Thu, 01 Jan 2026 00:00:00 GMT"
            response.Headers["x-ms-blob-type"] <- "BlockBlob"

            match context.Request.Method, blobs.TryGetValue path with
            | "PUT", _ ->
                let block = string context.Request.Query["blockid"]

                match string context.Request.Query["comp"] with
                | "block" -> blocks[$"{path}?{block}"] <- written
                | "blocklist" ->
                    let list = Xml.Linq.XDocument.Load(new MemoryStream(written))

                    blobs[path] <-
                        list.Root.Elements()
                        |> Seq.map (fun block -> blocks[$"{path}?{block.Value}"])
                        |> Array.concat
                | _ -> blobs[path] <- written

                response.StatusCode <- 201
            | _, (false, _) ->
                response.StatusCode <- 404
                response.Headers["x-ms-error-code"] <- "BlobNotFound"
            | "HEAD", (_, blob) -> response.ContentLength <- blob.LongLength
            | "GET", (_, blob) ->
                let range =
                    string context.Request.Headers["x-ms-range"]
                    + string context.Request.Headers.Range

                let read =
                    match range.Replace("bytes=", "").Split('-') with
                    | [| first; last |] ->
                        let first = int first
                        let last = if last = "" then blob.Length - 1 else min (int last) (blob.Length - 1)
                        response.StatusCode <- 206
                        response.Headers.ContentRange <- $"bytes {first}-{last}/{blob.Length}"
                        blob[first..last]
                    | _ -> blob

                response.ContentLength <- read.LongLength
                do! response.Body.WriteAsync(read, 0, read.Length)
            | name, _ -> failwith $"Unexpected Blob request {name} {path}."
        }
        :> Task

    /// Starts the server on a free loopback port.
    static member Start(?observe: HttpContext -> unit) =
        task {
            let blobs = ConcurrentDictionary<string, byte array>()
            let blocks = ConcurrentDictionary<string, byte array>()
            let builder = WebApplication.CreateSlimBuilder()
            builder.Logging.ClearProviders() |> ignore
            let app = builder.Build()
            app.Urls.Add "http://127.0.0.1:0"

            app.Run(
                RequestDelegate(fun context ->
                    observe |> Option.iter (fun record -> record context)
                    InMemoryBlobServer.Answer(blobs, blocks, context))
            )

            do! app.StartAsync()
            return new InMemoryBlobServer(app, blobs)
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() = app.DisposeAsync()

/// A tree as a person sees it: the text of each file by path. A text that starts with "binary" is a binary file.
type FileTexts = Map<string, string>

/// One Repository whose real PromotionSet and DirectoryVersion grains run over JSON documents and in-memory blobs. The
/// Repository, References and receiving Branch are stand-ins, because recomputing only reads them.
type RecomputeRepository
    (
        blobServer: InMemoryBlobServer,
        ?suggest: ConflictResolutionModelRequest -> ConflictResolutionModelResponse,
        ?conflictModel: IConflictResolutionModelProvider
    ) =
    let mutable active = Unchecked.defaultof<IPromotionSetActor>
    let promotionSetId, branchId = Guid.NewGuid(), Guid.NewGuid()

    let mutable repository =
        { RepositoryDto.Default with
            OwnerId = Guid.NewGuid()
            OrganizationId = Guid.NewGuid()
            RepositoryId = Guid.NewGuid()
            StorageAccountName = "recompute-trees-test"
            ObjectStorageProvider = ObjectStorageProvider.AzureBlobStorage
        }

    let gate = obj ()
    let documents = Dictionary<DirectoryVersionId, StoredGrainDocument<List<DirectoryVersionEvent>>>()
    let grains = Dictionary<DirectoryVersionId, IDirectoryVersionActor>()
    let newestByPath = Dictionary<string, DirectoryVersionId>(StringComparer.OrdinalIgnoreCase)
    let references = Dictionary<ReferenceId, ReferenceDto>()
    let seededDirectories = Dictionary<string * string, DirectoryVersion>()
    let uploadedFiles = Dictionary<string * string, FileVersion>()
    let mutable seedTime = NodaTime.Instant.FromUtc(2020, 1, 1, 0, 0)

    /// Seeded records get old, distinct times, so a record taken from the wrong tree shows.
    let nextSeedTime () =
        seedTime <- seedTime.Plus(NodaTime.Duration.FromSeconds 1L)
        seedTime

    /// An empty document that holds a grain's events as Cosmos JSON.
    let jsonDocument () : StoredGrainDocument<List<'Event>> =
        StoredGrainDocument<List<'Event>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun json -> ActorTestHarness.fromCosmosGrainDocument (unbox<string> json)),
            (fun () -> List<'Event>())
        )

    let promotionSetDocument: StoredGrainDocument<List<StoredPromotionSetEvent>> = jsonDocument ()
    let artifacts = Dictionary<ArtifactId, Grace.Types.Artifact.ArtifactMetadata>()

    /// The SHA-256 and BLAKE3 hashes of a file's text.
    let hashes (text: string) =
        use stream = new MemoryStream(Encoding.UTF8.GetBytes text)

        (computeHashesForFile stream "file").GetAwaiter().GetResult()

    let parentOf (path: string) =
        match path.LastIndexOf '/' with
        | -1 -> "."
        | index -> path[.. index - 1]

    /// Calls the grain itself, passing on its own exception.
    let dispatch (grain: obj) (methodInfo: Reflection.MethodInfo) (arguments: obj array) =
        try
            methodInfo.Invoke(grain, arguments)
        with :? Reflection.TargetInvocationException as ex when not (isNull ex.InnerException) ->
            raise ex.InnerException

    /// Simulate a restart with the saved events but no report metadata in the test repository.
    member _.ForgetReports() = artifacts.Clear()

    /// A scripted reply from the test Artifact actor, before it records any metadata.
    member val AcceptReports = true with get, set

    /// Select the Repository's comparison lifetime without changing its saved files.
    member _.DiffCacheDays
        with set days = repository <- { repository with DiffCacheDays = days }

    /// Read the saved report bytes without going through the actor's inspection projection.
    member _.Report(id) =
        let path = artifacts[id].BlobPath
        Encoding.UTF8.GetString(blobServer.Blobs[$"/blobs/{repository.RepositoryId}/{path}"])

    /// Scores each proposal separately when a test needs mixed confidence in one step.
    member val ScoreProposal: string -> float = fun _ -> 0.9 with get, set

    /// Seed the raw Artifact separately from the compressed file that the actor must save.
    member _.SupplyOverride(bytes: byte array) =
        let id = Guid.NewGuid()
        let path = $"overrides/{id}"
        blobServer.Blobs[$"/blobs/{repository.RepositoryId}/{path}"] <- Array.copy bytes

        artifacts[id] <-
            { Grace.Types.Artifact.ArtifactMetadata.Default with
                ArtifactId = id
                RepositoryId = repository.RepositoryId
                BlobPath = path
                Size = bytes.LongLength
            }

        id

    /// Read the text payload named by the computed FileVersion.
    member _.ReadTextBytes(file: FileVersion) =
        let bytes = blobServer.Blobs[$"/blobs/{repository.RepositoryId}/{StorageKeys.wholeFileContentObjectKey file}"]
        use stream = new MemoryStream(bytes)
        use zip = new GZipStream(stream, CompressionMode.Decompress)
        use content = new MemoryStream()
        zip.CopyTo content
        content.ToArray()

    /// The Promotion that the receiving Branch currently holds.
    member val Main = ReferenceDto.Default with get, set

    /// Observe actual Reference calls, including a read that would fail before returning a value.
    member val OnReferenceRead: ReferenceId -> unit = ignore with get, set

    /// Observe metadata, Repository and approval policy reads during report access.
    member val OnArtifactRead: ArtifactId -> unit = ignore with get, set
    member val OnRepositoryRead: RepositoryId -> unit = ignore with get, set
    member val OnPolicyRead: RepositoryId -> unit = ignore with get, set

    /// The PromotionSet's saved events.
    member _.PromotionSetDocument = promotionSetDocument

    /// The save of a new DirectoryVersion that storage rejects, counting from 1, or 0 for none.
    member val RejectSave = 0 with get, set

    /// Whether every DirectoryVersion call starts a new activation, so each answer comes from the saved JSON.
    member val ActivateForEveryCall = false with get, set

    /// Sets whether the model may resolve conflicts.
    member _.AllowConflicts allow =
        repository <-
            { repository with
                ConflictResolutionPolicy =
                    if allow then
                        ConflictResolutionPolicy.ConflictsAllowed 0.5f
                    else
                        ConflictResolutionPolicy.NoConflicts()
            }

    /// Uploads one file. With `share`, an upload with the same path and text is used again.
    member private _.Upload(path: string, text: string, share: bool) =
        match share, uploadedFiles.TryGetValue((path, text)) with
        | true, (true, file) -> file
        | _ ->
            let sha256, blake3 = hashes text
            let bytes = Encoding.UTF8.GetBytes text
            let isBinary = text.StartsWith "binary"
            let file = FileVersion.CreateWithHashes path sha256 blake3 "" isBinary bytes.LongLength
            file.CreatedAt <- nextSeedTime ()
            use stored = new MemoryStream()

            if isBinary then
                stored.Write(bytes, 0, bytes.Length)
            else
                use zip = new GZipStream(stored, CompressionLevel.Fastest, true)
                zip.Write(bytes, 0, bytes.Length)

            blobServer.Blobs[$"/blobs/{repository.RepositoryId}/{StorageKeys.wholeFileContentObjectKey file}"] <- stored.ToArray()

            uploadedFiles[(path, text)] <- file
            file

    /// Saves `tree` the way a client would and answers its root. With `share`, it names DirectoryVersions that already
    /// hold the same content. Otherwise it saves its own, as a client that never saw the others does.
    member this.SaveTree(tree: FileTexts, share: bool) : DirectoryVersionId =
        let rec withParents path =
            seq {
                yield path

                if path <> "." then
                    yield! withParents (parentOf path)
            }

        let childPaths =
            tree.Keys
            |> Seq.collect (parentOf >> withParents)
            |> Seq.distinct
            |> Seq.filter ((<>) ".")
            |> Seq.sort
            |> Seq.toArray
            |> Array.groupBy parentOf
            |> dict

        let filesByPath = tree |> Seq.toArray |> Array.groupBy (fun item -> parentOf item.Key) |> dict

        let itemsAt path (items: IDictionary<string, 'T array>) =
            match items.TryGetValue path with
            | true, found -> found
            | _ -> Array.empty

        let rec save path : DirectoryVersion =
            let children = itemsAt path childPaths |> Array.map save

            let files =
                itemsAt path filesByPath
                |> Array.map (fun item -> this.Upload(item.Key, item.Value, share))

            let sha256, blake3 = Grace.Actors.DirectoryVersion.computeDirectoryVersionHashesFromChildren path children files

            match share, seededDirectories.TryGetValue((path, string blake3)) with
            | true, (true, existing) -> existing
            | _ ->
                let directory =
                    DirectoryVersion.CreateWithHashes
                        (Guid.NewGuid())
                        repository.OwnerId
                        repository.OrganizationId
                        repository.RepositoryId
                        path
                        sha256
                        blake3
                        (List<DirectoryVersionId>(children |> Seq.map (fun child -> child.DirectoryVersionId)))
                        (List<FileVersion> files)
                        (files |> Array.sumBy (fun file -> file.Size))

                directory.CreatedAt <- nextSeedTime ()
                directory.HashesValidated <- true
                let document = jsonDocument ()
                let createdEvent: DirectoryVersionEvent = { Event = DirectoryVersionEventType.Created directory; Metadata = EventMetadata.New "seed" "alice" }
                document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<DirectoryVersionEvent> [ createdEvent ])))
                documents[directory.DirectoryVersionId] <- document
                newestByPath[path] <- directory.DirectoryVersionId
                seededDirectories[(path, string blake3)] <- directory
                directory

        (save ".").DirectoryVersionId

    /// Saves a Promotion of `root`. `basedOn` is the Promotion its own change starts from.
    member _.Promote(root: DirectoryVersionId, basedOn: ReferenceDto option) =
        let reference =
            { ReferenceDto.Default with
                RepositoryId = repository.RepositoryId
                ReferenceId = Guid.NewGuid()
                BranchId = Guid.NewGuid()
                DirectoryId = root
                ReferenceType = ReferenceType.Promotion
                Links =
                    basedOn
                    |> Option.map (fun promotion -> ReferenceLinkType.BasedOn promotion.ReferenceId)
                    |> Option.toList
            }

        references[reference.ReferenceId] <- reference
        reference

    /// Reads a saved DirectoryVersion from its document, without asking a grain.
    member _.Saved(id: DirectoryVersionId) =
        documents[id].Activate().State
        |> Seq.pick (fun item ->
            match item.Event with
            | DirectoryVersionEventType.Created directory -> Some directory
            | _ -> Option.None)

    /// The SHA-256 of every file under a saved root, found by following the saved child ids.
    member this.SavedFiles(root: DirectoryVersionId) =
        let rec follow id =
            seq {
                let directory: DirectoryVersion = this.Saved id

                for file in directory.Files do
                    yield string file.RelativePath, string file.Sha256Hash

                for child in directory.Directories do
                    yield! follow child
            }

        follow root |> Seq.sort |> Seq.toList

    /// The same list for a tree that a test expects.
    member _.ExpectedFiles(tree: FileTexts) =
        tree
        |> Map.toList
        |> List.map (fun (path, text) -> path, string (fst (hashes text)))
        |> List.sort

    /// The document for one DirectoryVersion. A new one applies `RejectSave` and becomes the newest for its path.
    member private this.DocumentFor(id: DirectoryVersionId) =
        match documents.TryGetValue id with
        | true, document -> document
        | _ ->
            let document: StoredGrainDocument<List<DirectoryVersionEvent>> = jsonDocument ()

            document.BeforeCommit <-
                fun _ ->
                    if this.RejectSave > 0 then
                        this.RejectSave <- this.RejectSave - 1

                        if this.RejectSave = 0 then
                            raise (TimeoutException "The save never reached storage.")

            document.AfterCommit <-
                fun events ->
                    match events[events.Count - 1].Event with
                    | DirectoryVersionEventType.Created directory -> newestByPath[string directory.RelativePath] <- id
                    | _ -> ()

            documents[id] <- document
            document

    /// The real grain for one DirectoryVersion. Its calls run one at a time.
    member private this.DirectoryVersionGrain(id: DirectoryVersionId, factory: IGrainFactory) =
        lock gate (fun () ->
            match this.ActivateForEveryCall, grains.TryGetValue id with
            | false, (true, grain) -> grain
            | _ ->
                let document = this.DocumentFor id

                let relationships =
                    ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore>(fun methodInfo _ ->
                        failwith $"Unexpected relationship call {methodInfo.Name}.")

                let actor = Grace.Actors.DirectoryVersion.DirectoryVersionActor(document.Activate(), relationships)
                let grainId = GrainId.Create(GrainType.Create "directoryversion", GrainIdKeyExtensions.CreateGuidKey id)
                ActorTestHarness.attachGrain actor grainId factory ignore

                (actor.OnActivateAsync CancellationToken.None).GetAwaiter().GetResult()

                let grain =
                    ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(dispatch actor)
                    |> ActorTestHarness.turnGated<IGatedDirectoryVersionActor> (SimulatedGrainTurns(string id, TimeSpan.FromSeconds 60.0)) grainId

                grains[id] <- grain
                grain :> IDirectoryVersionActor)

    /// Forgets every DirectoryVersion activation, as a server restart does.
    member _.DeactivateDirectoryVersions() = grains.Clear()

    /// Runs `body` with Grace's process-wide actor context pointed at this Repository. `body` gets the grain factory and
    /// the stand-in database, which records every query.
    member this.Run(body: IGrainFactory -> Grace.Server.Unit.Tests.RecordingReferenceContainer -> Task) =
        let factory = ref Unchecked.defaultof<IGrainFactory>

        /// A stand-in for a grain that recomputing only reads or notifies.
        let standIn (key: Guid) (kind: Type) =
            let grainId = GrainId.Create(kind.Name, string key)
            let turns = SimulatedGrainTurns(string grainId, TimeSpan.FromSeconds 60.0)

            if kind = typeof<IBranchActor> then
                ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetLatestPromotion" -> box (Task.FromResult ReferenceDto.Default)
                    | "Get" ->
                        box (
                            Task.FromResult
                                { Grace.Types.Branch.BranchDto.Default with
                                    BranchId = key
                                    OwnerId = repository.OwnerId
                                    OrganizationId = repository.OrganizationId
                                    RepositoryId = repository.RepositoryId
                                    BasedOn = this.Main
                                }
                        )
                    | name -> failwith $"Unexpected Branch call {name}.")
                |> ActorTestHarness.turnGated<IFirstBlockedBranchActor> turns grainId
                |> box
            elif kind = typeof<IRepositoryActor> then
                ActorTestHarness.dispatchProxy<IRepositoryActor>(fun _ _ ->
                    this.OnRepositoryRead key
                    box (Task.FromResult repository))
                |> ActorTestHarness.turnGated<IFirstBlockedRepositoryActor> turns grainId
                |> box
            elif kind = typeof<IReferenceActor> then
                ActorTestHarness.dispatchProxy<IReferenceActor>(fun _ _ ->
                    this.OnReferenceRead key
                    box (Task.FromResult references[key]))
                |> ActorTestHarness.turnGated<IFirstBlockedReferenceActor> turns grainId
                |> box
            elif kind = typeof<IReminderActor> then
                ActorTestHarness.dispatchProxy<IReminderActor>(fun _ _ -> box Task.CompletedTask)
                |> ActorTestHarness.turnGated<IGatedReminderActor> turns grainId
                |> box
            elif kind = typeof<IApprovalPoliciesActor> then
                ActorTestHarness.dispatchProxy<IApprovalPoliciesActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetAll" ->
                        this.OnPolicyRead key
                        box (Task.FromResult Array.empty<Grace.Types.Webhooks.ApprovalPolicy>)
                    | name -> failwith $"Unexpected approval policy call {name}.")
                |> box
            elif kind = typeof<IArtifactActor> then
                ActorTestHarness.dispatchProxy<IArtifactActor>(fun methodInfo args ->
                    match methodInfo.Name with
                    | "Get" ->
                        this.OnArtifactRead key

                        box (
                            Task.FromResult(
                                artifacts.TryGetValue key
                                |> function
                                    | true, metadata -> Some metadata
                                    | _ -> Option.None
                            )
                        )
                    | "Handle" when not this.AcceptReports -> box (Task.FromResult(Error(GraceError.Create "Report unavailable" "test"): GraceResult<string>))
                    | "Handle" ->
                        let command = unbox<Grace.Types.Artifact.ArtifactCommand> args[0]
                        artifacts.Add(key, command.ToCreated().ToMetadata())
                        box (Task.FromResult(Ok(GraceReturnValue.Create "Created." "artifact"): GraceResult<string>))
                    | name -> failwith $"Unexpected Artifact call {name}.")
                |> ActorTestHarness.turnGated<IFirstBlockedArtifactActor> turns grainId
                |> box
            else
                failwith $"Unexpected grain {kind.Name}."

        factory.Value <-
            ActorTestHarness.grainFactory (fun kind key ->
                let key = unbox<Guid> key

                if kind = typeof<IPromotionSetActor> && key = promotionSetId then
                    box active
                elif kind = typeof<IDirectoryVersionActor> then
                    box (this.DirectoryVersionGrain(key, factory.Value))
                else
                    standIn key kind)

        /// Resolves a text conflict from the two texts alone, and deletes a file that one side deleted.
        let model =
            { new IConflictResolutionModelProvider with
                member _.ProviderName = "test"

                member _.SuggestResolution request =
                    match suggest with
                    | Some answer -> Task.FromResult(Ok(answer request))
                    | Option.None ->
                        let resolution =
                            match request.OursContent, request.TheirsContent with
                            | Some ours, Some theirs -> Some $"resolved {ours} {theirs}"
                            | _ -> Option.None

                        Task.FromResult(
                            Ok
                                {
                                    ProposedContent = resolution
                                    ShouldDelete = resolution.IsNone
                                    Confidence = this.ScoreProposal request.FilePath
                                    Explanation = Option.None
                                }
                        )
            }

        /// Answers the newest DirectoryVersion for a path, and no Promotions, so the Branch's BasedOn supplies main.
        let database =
            Grace.Server.Unit.Tests.RecordingReferenceContainer(fun query _ ->
                let path =
                    query.GetQueryParameters()
                    |> Seq.tryPick (fun struct (name, value) -> if name = "@relativePath" then Some(string value) else Option.None)

                lock gate (fun () ->
                    match path with
                    | Some path when newestByPath.ContainsKey path ->
                        let events = documents[newestByPath[path]].Activate().State.ToArray()

                        [ [| box (Grace.Actors.Services.DirectoryVersionEventValue(State = events)) |] ]
                    | _ -> [ Array.empty ]))

        ActorTestHarness.withActorContext factory.Value (fun () ->
            task {
                let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                let previousContainer = Grace.Actors.Context.cosmosContainer
                let previousServices = Grace.Actors.Context.hostServiceProvider
                let containerKey = $"Con:{repository.StorageAccountName}-{repository.RepositoryId}"

                use services = ServiceCollection().AddSingleton<IConflictResolutionModelProvider>(defaultArg conflictModel model).BuildServiceProvider()

                try
                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                    Grace.Actors.Context.setCosmosContainer database
                    Grace.Actors.Context.setHostServiceProvider services

                    Utilities.memoryCache.Set(containerKey, blobServer.Container(string repository.RepositoryId))
                    |> ignore

                    let createdEvent: StoredPromotionSetEvent =
                        {
                            Event =
                                PromotionSetEventType.Created(
                                    promotionSetId,
                                    repository.OwnerId,
                                    repository.OrganizationId,
                                    repository.RepositoryId,
                                    branchId,
                                    ResourceVisibility.Public,
                                    ResourceOwnership.RepositoryOwned,
                                    Option.None
                                )
                            Metadata = EventMetadata.New "create" "alice"
                            RecomputeIdentity = Skippable.Skip
                            BlockedDetails = Skippable.Skip
                        }

                    promotionSetDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<StoredPromotionSetEvent> [ createdEvent ])))
                    do! body factory.Value database
                finally
                    Utilities.memoryCache.Remove containerKey
                    Grace.Actors.Context.setActorStateStorageProvider previousProvider
                    Grace.Actors.Context.setCosmosContainer previousContainer
                    Grace.Actors.Context.setHostServiceProvider previousServices
            })

    /// Submit decisions as a writer on the receiving Branch without Repository administration.
    member _.ResolveThroughHttp(actor: IPromotionSetActor, id: string, stepId: Guid, blockedId: string, decisions, expectedStatus: int) =
        task {
            use activity = new Diagnostics.Activity("resolve")
            activity.Start() |> ignore

            let evaluator =
                { new IGracePermissionEvaluator with
                    member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route lookup"
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected visibility lookup"
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected assignment lookup"

                    member _.CheckAsync(_, _, op, resource) =
                        match op with
                        | Grace.Types.Authorization.Operation.RepositoryAdmin ->
                            Assert.That(
                                resource,
                                Is.EqualTo(
                                    Grace.Types.Authorization.Resource.Repository(repository.OwnerId, repository.OrganizationId, repository.RepositoryId)
                                )
                            )

                            Task.FromResult(Decided(Grace.Types.Authorization.Denied "Not an administrator"))
                        | Grace.Types.Authorization.Operation.BranchWrite ->
                            Assert.That(
                                resource,
                                Is.EqualTo(
                                    Grace.Types.Authorization.Resource.Branch(repository.OwnerId, repository.OrganizationId, repository.RepositoryId, branchId)
                                )
                            )

                            Task.FromResult(Decided(Grace.Types.Authorization.Allowed "Receiving Branch writer"))
                        | _ -> failwith $"Unexpected permission {op}"
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Request.Method <- "POST"
            context.Request.Path <- PathString $"/promotion-set/{promotionSetId}/resolve-conflicts"
            context.Request.ContentType <- "application/json"
            context.Items[Constants.CorrelationId] <- id

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with
                    OwnerId = repository.OwnerId
                    OrganizationId = repository.OrganizationId
                    RepositoryId = repository.RepositoryId
                    OwnerIdString = string repository.OwnerId
                    OrganizationIdString = string repository.OrganizationId
                    RepositoryIdString = string repository.RepositoryId
                    CorrelationId = id
                }

            let parameters =
                Parameters.PromotionSet.ResolvePromotionSetConflictsParameters(
                    PromotionSetId = string promotionSetId,
                    StepId = string stepId,
                    BlockedCorrelationId = blockedId,
                    Decisions = decisions
                )

            use input = new MemoryStream(Text.Json.JsonSerializer.SerializeToUtf8Bytes(parameters, Constants.JsonSerializerOptions))
            use output = new MemoryStream()
            context.Request.Body <- input
            context.Response.Body <- output
            let! _ = Grace.Server.PromotionSet.ResolveConflicts promotionSetId earlyReturn context
            Assert.That(context.Response.StatusCode, Is.EqualTo expectedStatus)
            let body = Encoding.UTF8.GetString(output.ToArray())
            let! current = actor.Get "read"

            if expectedStatus = 400 then
                let error = Utilities.deserialize<GraceError> body
                Assert.That(error.CorrelationId, Is.EqualTo id)
                return Error error, current
            else
                return Ok(Utilities.deserialize<GraceReturnValue<string>> body), current
        }

    /// Starts a PromotionSet activation from its saved events, as a restart does.
    member _.ActivatePromotionSet(factory: IGrainFactory) =
        task {
            let actor = PromotionSetActor(promotionSetDocument.Activate())
            ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string promotionSetId)) factory ignore
            do! actor.OnActivateAsync CancellationToken.None
            active <- actor :> IPromotionSetActor
            return active
        }

/// One Promotion in a generated case: its tree and the Promotion its own change starts from.
type PromotedTree = { Tree: FileTexts; Base: PromotedTree option; Reference: ReferenceDto }

/// A generated history: main, and the Promotions one PromotionSet applies to it, in order.
type RecomputeCase = { Main: PromotedTree; Steps: PromotedTree list }

/// Generates cases, and works out what each should produce from file texts alone.
module RecomputeCases =

    /// Makes one to three changes: edits, additions, single deletions and deletions of everything under a path. Texts come
    /// from a small set, so two sides sometimes make the same change and sometimes conflict.
    let private edit (random: Random) (tree: FileTexts) : FileTexts =
        let text () =
            if random.Next 12 = 0 then
                $"binary {random.Next 3}"
            else
                $"text {random.Next 4}"

        ((tree, [ 1 .. random.Next(1, 4) ])
         ||> List.fold (fun tree _ ->
             if tree.IsEmpty then
                 tree.Add("a.txt", text ())
             else
                 let path = tree.Keys |> Seq.item (random.Next tree.Count)

                 match random.Next 8 with
                 | 0 -> tree.Remove path
                 | 1 when path.Contains '/' ->
                     let removed = path[.. path.LastIndexOf '/']

                     tree |> Map.filter (fun other _ -> not (other.StartsWith removed))
                 | 2
                 | 3 -> tree.Add($"{path[.. path.LastIndexOf '/']}new{random.Next 3}/file{random.Next 3}.txt", text ())
                 | _ -> tree.Add(path, text ())))

    /// Generates one case. Each Promotion starts from an earlier one, usually but not always the one before it. The
    /// PromotionSet applies a run of them, or any of them in any order, so a step's base is often not the step before it.
    let generate (random: Random) (repository: RecomputeRepository) =
        let promote (basedOn: PromotedTree option) tree =
            let root = repository.SaveTree(tree, random.Next 4 > 0)

            let baseReference = basedOn |> Option.map (fun promotion -> promotion.Reference)

            { Tree = tree; Base = basedOn; Reference = repository.Promote(root, baseReference) }

        let start =
            [
                "a.txt"
                "b.txt"
                "src/c.txt"
                "src/d.txt"
                "src/deep/e.txt"
                "src/deep/er/f.txt"
                "docs/g.txt"
                "docs/h.txt"
            ]
            |> List.map (fun path -> path, $"start {path}")
            |> Map.ofList
            |> promote Option.None

        let promotions =
            ([ start ], [ 1..8 ])
            ||> List.fold (fun earlier _ ->
                let basedOn = if random.Next 4 = 0 then earlier[random.Next earlier.Length] else earlier.Head

                promote (Some basedOn) (edit random basedOn.Tree) :: earlier)
            |> List.rev

        let main =
            match random.Next 4 with
            | 0 -> promotions[random.Next promotions.Length]
            | 1 -> start
            | _ -> promote (Some start) (edit random start.Tree)

        let steps =
            if random.Next 2 = 0 then
                let first = random.Next(1, 5)
                promotions[first .. first + random.Next 4]
            else
                promotions.Tail
                |> List.sortBy (fun _ -> random.Next())
                |> List.take (random.Next(1, 6))

        { Main = main; Steps = steps }

    /// Applies one Promotion's own change to `current`: each path it changed takes its text, unless `current` changed
    /// that path differently since the Promotion's base. Answers the new tree and whether the model settled a conflict, or
    /// None when the step must block.
    let applyChange allowConflicts (promotion: PromotedTree) (current: FileTexts) =
        let before = promotion.Base.Value.Tree

        let paths = Seq.append before.Keys promotion.Tree.Keys |> Seq.distinct

        (Some(current, false), paths)
        ||> Seq.fold (fun result path ->
            match result with
            | Option.None -> Option.None
            | Some(tree, resolved) ->
                let was, now, incoming = before.TryFind path, current.TryFind path, promotion.Tree.TryFind path
                let set text = tree |> Map.change path (fun _ -> text)

                let isBinary =
                    match now, incoming with
                    | Some text, _
                    | _, Some text -> text.StartsWith "binary"
                    | _ -> false

                if incoming = was || incoming = now then
                    Some(tree, resolved)
                elif now = was then
                    Some(set incoming, resolved)
                elif not allowConflicts || isBinary then
                    Option.None
                else
                    match now, incoming with
                    | Some now, Some incoming when not (incoming.StartsWith "binary") -> Some(set (Some $"resolved {now} {incoming}"), true)
                    | _ -> Some(set Option.None, true))

    /// What each step should produce on top of `main`, up to and including the first one that blocks.
    let expected allowConflicts (main: PromotedTree) (steps: PromotedTree list) =
        (([], Some main.Tree), steps)
        ||> List.fold (fun (results, current) step ->
            match current with
            | Option.None -> results, Option.None
            | Some tree ->
                let result = applyChange allowConflicts step tree
                result :: results, Option.map fst result)
        |> fst
        |> List.rev

/// Checks the total time limit before a step can issue its first Reference read.
type PromotionSetRecomputeBudgetTests() =

    /// A failed read must never replace an expired budget. At the exact limit the read still runs.
    [<TestCase(101L, 0, "Recompute exceeded total time budget (101 ms > 100 ms).")>]
    [<TestCase(100L, 1, "Reference unavailable")>]
    [<TestCase(99L, 1, "Reference unavailable")>]
    member _.ChecksBudgetBeforeReadingProvenance(elapsed: int64, expectedReads: int, expectedReason: string) =
        task {
            let mutable reads = 0

            // A Reference read would fail if the step started.
            let hydrate () =
                reads <- reads + 1
                Task.FromResult(Error(GraceError.Create "Reference unavailable" "budget"))

            let! result = hydrateWithinRecomputeBudget elapsed 100 "budget" hydrate
            Assert.That(reads, Is.EqualTo(expectedReads))

            match result with
            | Error error -> Assert.That(error.Error, Is.EqualTo(expectedReason))
            | Ok _ -> Assert.Fail("Expected the budget or the Reference read to fail.")
        }

    /// The first step consumes the budget. Only a computation still within the limit may read the second Promotion.
    [<TestCase(11L, false)>]
    [<TestCase(10L, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ChecksTotalBudgetBetweenSteps(firstStepMilliseconds: int64, expectSecondRead: bool) =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let repository = RecomputeRepository blobs

            // Each Promotion changes a different file, so both steps can complete without conflict.
            let original = Map.ofList [ "a.txt", "old"; "b.txt", "old" ]

            let main = repository.Promote(repository.SaveTree(original, true), Option.None)
            let first = repository.Promote(repository.SaveTree(original.Add("a.txt", "first"), true), Some main)
            let second = repository.Promote(repository.SaveTree(original.Add("b.txt", "second"), true), Some main)
            repository.Main <- main
            repository.AllowConflicts false

            let inputs =
                [ first; second ]
                |> List.map (fun reference ->
                    { BranchId = reference.BranchId; ReferenceId = reference.ReferenceId; DirectoryVersionId = reference.DirectoryId })
                |> PromotionSetCommand.UpdateInputPromotions

            let reads = ResizeArray<ReferenceId>()
            let mutable elapsed = 0L

            repository.OnReferenceRead <-
                fun id ->
                    reads.Add id

                    if id = first.ReferenceId then
                        elapsed <- firstStepMilliseconds

            do!
                repository.Run(fun factory _ ->
                    task {
                        let! actor = repository.ActivatePromotionSet factory
                        let grain = actor :?> PromotionSetActor
                        grain.RecomputeBudgetOverride <- Some(10, (fun () -> elapsed))
                        let! answer = actor.Handle inputs (EventMetadata.New "budget" "alice")
                        let document = repository.PromotionSetDocument
                        let events = document.Activate().State

                        let failures =
                            events
                            |> Seq.choose (fun stored ->
                                match stored.Event with
                                | PromotionSetEventType.RecomputeFailed(reason, _) -> Some reason
                                | _ -> Option.None)
                            |> Seq.toList

                        Assert.That(reads.Contains first.ReferenceId, Is.True)
                        Assert.That(reads.Contains second.ReferenceId, Is.EqualTo(expectSecondRead))
                        // InputPromotionsUpdated, RecomputeStarted and one terminal event.
                        Assert.That(document.Writes, Is.EqualTo(3))

                        let! reloaded = repository.ActivatePromotionSet factory
                        let! dto = reloaded.Get "read-budget"

                        if expectSecondRead then
                            Assert.That(Result.isOk answer, Is.True, $"%A{answer}")
                            Assert.That(failures, Is.Empty)
                            Assert.That(dto.StepsComputationStatus, Is.EqualTo StepsComputationStatus.Computed)
                            Assert.That(dto.Steps.Length, Is.EqualTo(2))
                        else
                            let reason = "Recompute exceeded total time budget (11 ms > 10 ms)."
                            Assert.That(Result.isError answer, Is.True)
                            Assert.That(failures, Is.EqualTo([ reason ]))
                            Assert.That(dto.StepsComputationStatus, Is.EqualTo StepsComputationStatus.ComputeFailed)
                            Assert.That(dto.StepsComputationError, Is.EqualTo(Some reason))
                    })
        }

/// Computes PromotionSets whose steps start from many different Promotions, through real PromotionSet and
/// DirectoryVersion grains.
type PromotionSetRecomputeTreesTests() =

    /// Route through Startup's actual RepositoryRead guard without starting a server or a pub-sub provider.
    let artifactPipeline services =
        let setting = Constants.EnvironmentVariables.GracePubSubSystem
        let previous = Environment.GetEnvironmentVariable setting
        let configuration = Grace.Server.ApplicationContext.Configuration()
        let serverSettings = Grace.Server.ApplicationContext.pubSubSettings
        let actorSettings = Grace.Actors.Context.pubSubSettings

        try
            Environment.SetEnvironmentVariable(setting, "none")
            let startup = Grace.Server.Application.Startup(ConfigurationBuilder().Build())

            ApplicationBuilder(services).UseRouting().UseEndpoints(fun builder -> builder.MapGiraffeEndpoints startup.Endpoints).Build()
        finally
            Environment.SetEnvironmentVariable(setting, previous)
            Grace.Server.ApplicationContext.setConfiguration configuration
            Grace.Server.ApplicationContext.loadContributorOwnedWorkEnabled ()
            Grace.Server.ApplicationContext.setPubSubSettings serverSettings
            Grace.Actors.Context.setPubSubSettings actorSettings

    /// A caller without RepositoryRead must not learn whether a blocked step's report exists.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConflictReportDownloadChecksRepositoryReadBeforeReading() =
        task {
            let reads = ConcurrentQueue<string>()

            let observe (context: HttpContext) =
                if
                    HttpMethods.IsGet context.Request.Method
                    || HttpMethods.IsHead context.Request.Method
                then
                    reads.Enqueue context.Request.Method

            use! blobs = InMemoryBlobServer.Start(observe)
            let repository = RecomputeRepository blobs
            repository.AllowConflicts false

            /// Make a real binary conflict so the report is written by the PromotionSet actor.
            let promote basedOn text = repository.Promote(repository.SaveTree(Map.ofList [ "private.bin", text ], true), basedOn)

            let original = promote Option.None "binary original"
            repository.Main <- promote (Some original) "binary main"
            let incoming = promote (Some original) "binary incoming"
            let pointer = { BranchId = incoming.BranchId; ReferenceId = incoming.ReferenceId; DirectoryVersionId = incoming.DirectoryId }
            let previousLogger = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Abstractions.NullLoggerFactory.Instance

            try
                do!
                    repository.Run(fun factory _ ->
                        task {
                            let! actor = repository.ActivatePromotionSet factory
                            let! _ = actor.Handle (PromotionSetCommand.UpdateInputPromotions [ pointer ]) (EventMetadata.New "blocked" "alice")
                            let! reader = repository.ActivatePromotionSet factory
                            let! dto = reader.Get "read"
                            Assert.That(dto.Status, Is.EqualTo PromotionSetStatus.Blocked)

                            let reportId =
                                match (repository.PromotionSetDocument.Activate().State |> Seq.last).Event with
                                | PromotionSetEventType.Blocked(_, Some id) -> id
                                | _ -> failwith "Expected a saved conflict report."

                            let scope = Grace.Types.Authorization.Scope.Repository(dto.OwnerId, dto.OrganizationId, dto.RepositoryId)
                            let grant = EntityNotFoundAnswers.assignment scope "RepositoryReader"
                            use listener = new Diagnostics.DiagnosticListener "conflict-report"

                            use services = ServiceCollection().AddLogging().AddRouting().AddSingleton(listener).AddGiraffe().BuildServiceProvider()

                            let pipeline = artifactPipeline services

                            /// Both callers use the same in-memory grants. Only the reader has a role.
                            let send userId (configure: HttpContext -> unit) =
                                task {
                                    let context = EntityNotFoundAnswers.createContext [ grant ]
                                    use provider = context.RequestServices :?> ServiceProvider
                                    use body = context.Response.Body
                                    let claim = Security.Claims.Claim(PrincipalMapper.GraceUserIdClaim, userId)
                                    context.User <- Security.Claims.ClaimsPrincipal(Security.Claims.ClaimsIdentity([ claim ], "test"))
                                    configure context

                                    return!
                                        EntityNotFoundAnswers.run
                                            (fun _ ctx ->
                                                task {
                                                    do! pipeline.Invoke ctx
                                                    return Some ctx
                                                })
                                            context
                                }

                            /// The Artifact guard resolves its scope from the query string.
                            let download userId id =
                                send userId (fun context ->
                                    context.Request.Method <- "GET"
                                    context.Request.Path <- PathString $"/artifact/{id}/download-uri"

                                    context.Request.QueryString <-
                                        QueryString $"?ownerId={dto.OwnerId}&organizationId={dto.OrganizationId}&repositoryId={dto.RepositoryId}")

                            /// Supply the IDs normally resolved by ValidateIds and request the full conflict entry.
                            let inspect userId =
                                task {
                                    let request = { BlockedCorrelationId = ""; Offset = 0; PageSize = 1; Path = "private.bin" }

                                    let parameters =
                                        Parameters.PromotionSet.GetPromotionSetParameters(
                                            PromotionSetId = string dto.PromotionSetId,
                                            ConflictInspection = Some request
                                        )

                                    use input = new MemoryStream(Text.Json.JsonSerializer.SerializeToUtf8Bytes(parameters, Constants.JsonSerializerOptions))

                                    return!
                                        send userId (fun context ->
                                            context.Request.Method <- "POST"
                                            context.Request.Path <- PathString "/promotion-set/get"
                                            context.Request.ContentType <- "application/json"
                                            context.Request.Body <- input

                                            context.Items[nameof GraceIds] <-
                                                { GraceIds.Default with
                                                    OwnerId = dto.OwnerId
                                                    OrganizationId = dto.OrganizationId
                                                    RepositoryId = dto.RepositoryId
                                                    OwnerIdString = string dto.OwnerId
                                                    OrganizationIdString = string dto.OrganizationId
                                                    RepositoryIdString = string dto.RepositoryId
                                                    CorrelationId = EntityNotFoundAnswers.correlationId
                                                })
                                }

                            let metadata = ResizeArray<Guid>()
                            let repositories = ResizeArray<Guid>()
                            let policyReads = ResizeArray<Guid>()
                            repository.OnPolicyRead <- policyReads.Add
                            repository.OnArtifactRead <- metadata.Add
                            repository.OnRepositoryRead <- repositories.Add
                            let before = reads.Count
                            let missingId = Guid.NewGuid()
                            let outsider = "report-outsider"
                            let readerId = grant.Principal.PrincipalId
                            let! denied = inspect outsider
                            Assert.That(denied.Status, Is.EqualTo 403)
                            Assert.That(policyReads, Is.Empty)
                            Assert.That(Utilities.deserialize<string> denied.Body, Is.EqualTo "Forbidden.")
                            Assert.That(denied.Body, Does.Not.Contain("private.bin").And.Not.Contain(string reportId))
                            let! hidden = download outsider reportId
                            let! absent = download outsider missingId
                            let! missing = EntityNotFoundAnswers.missingEntityAnswer ()
                            Assert.That(hidden.Status, Is.EqualTo 404)
                            Assert.That(hidden, Is.EqualTo missing)
                            Assert.That(absent, Is.EqualTo hidden)
                            Assert.That(metadata, Is.Empty)
                            Assert.That(repositories, Is.Empty)
                            Assert.That(reads.Count, Is.EqualTo before)

                            let! unknown = download readerId missingId
                            Assert.That(unknown.Status, Is.EqualTo 400)
                            Assert.That(EntityNotFoundAnswers.messageOf unknown.Body, Is.EqualTo "The artifact does not exist.")
                            Assert.That(metadata.ToArray(), Is.EqualTo [| missingId |])
                            Assert.That(repositories, Is.Empty)
                            let! allowed = download readerId reportId
                            Assert.That(allowed.Status, Is.EqualTo 200)
                            Assert.That(metadata.ToArray(), Is.EqualTo [| missingId; reportId |])
                            Assert.That(repositories.ToArray(), Is.EqualTo [| dto.RepositoryId |])
                            Assert.That(reads.Count, Is.EqualTo before)
                            let result = Utilities.deserialize<GraceReturnValue<Grace.Types.Artifact.ArtifactDownloadUriResult>> allowed.Body
                            Assert.That(result.ReturnValue.ArtifactId, Is.EqualTo reportId)
                            let uri = result.ReturnValue.DownloadUri
                            Assert.That(uri.Authority, Is.EqualTo(blobs.Container(string dto.RepositoryId).Uri.Authority))
                            let! payload = BlobClient(uri).DownloadContentAsync()
                            use report = Text.Json.JsonDocument.Parse(payload.Value.Content.ToString())
                            Assert.That(report.RootElement.GetProperty("promotionSetId").GetGuid(), Is.EqualTo dto.PromotionSetId)
                            Assert.That(reads.Count, Is.EqualTo(before + 1))
                            let! visible = inspect readerId
                            Assert.That(visible.Status, Is.EqualTo 200)
                            Assert.That(policyReads.ToArray(), Is.EqualTo [| dto.RepositoryId |])
                            use json = Text.Json.JsonDocument.Parse visible.Body
                            let inspection = json.RootElement.GetProperty("Properties").GetProperty("ConflictInspection")
                            let page = Text.Json.JsonSerializer.Deserialize<ConflictInspection>(inspection.GetRawText(), Constants.JsonSerializerOptions)
                            Assert.That(page.ReportStatus, Is.EqualTo "Available")
                            Assert.That((List.exactlyOne page.Entries).RelativePath, Is.EqualTo "private.bin")
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLogger
        }

    /// Verify the three SDK writes against saved PromotionSet events after fresh activation.
    [<Test; NonParallelizable; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReceivingBranchWriterSavesInputsResolvesConflictsAndDeletesThroughSdk() =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let repository = RecomputeRepository blobs
            repository.AllowConflicts false
            let path = "notes.bin"
            let promote basedOn text = repository.Promote(repository.SaveTree(Map.ofList [ path, text ], true), basedOn)
            let original = promote Option.None "binary original"
            repository.Main <- promote (Some original) "binary main"
            let incoming = promote (Some repository.Main) "binary next"
            let conflict = promote (Some original) "binary conflict"
            let point (r: ReferenceDto) : PromotionPointer = { BranchId = r.BranchId; ReferenceId = r.ReferenceId; DirectoryVersionId = r.DirectoryId }
            let pointer = point incoming

            do!
                repository.Run(fun factory _ ->
                    task {
                        let! actor = repository.ActivatePromotionSet factory
                        let! dto = actor.Get "initial"
                        let id, owner, organization, repo = dto.PromotionSetId, dto.OwnerId, dto.OrganizationId, dto.RepositoryId
                        let scope = Scope.Branch(owner, organization, repo, dto.TargetBranchId)

                        let assignment: RoleAssignment =
                            {
                                Principal = { PrincipalType = PrincipalType.User; PrincipalId = "receiving-branch-writer" }
                                Scope = scope
                                RoleId = "BranchWriter"
                                Source = "test"
                                SourceDetail = Option.None
                                CreatedAt = NodaTime.Instant.FromUtc(2026, 1, 1, 0, 0)
                            }

                        let real =
                            GracePermissionEvaluator((fun (s, _) -> Task.FromResult(if s = scope then [ assignment ] else [])), (fun _ -> Task.FromResult []))
                            :> IGracePermissionEvaluator

                        let writes = ConcurrentQueue<_>()

                        let evaluator =
                            { new IGracePermissionEvaluator with
                                member _.CheckForRouteAsync(_, _, _, _) = failwith "unexpected route lookup"
                                member _.CheckWithCallerVisibilityAsync(a, b, c, d, e) = real.CheckWithCallerVisibilityAsync(a, b, c, d, e)
                                member _.ReadScopeAssignmentsAsync(a, b) = real.ReadScopeAssignmentsAsync(a, b)

                                member _.CheckAsync(a, b, op, res) =
                                    task {
                                        let! answer = real.CheckAsync(a, b, op, res)

                                        match op, answer with
                                        | Operation.BranchWrite, Decided(Allowed _) -> writes.Enqueue res
                                        | Operation.RepositoryAdmin, Decided(Allowed _) -> failwith "unexpected admin"
                                        | _ -> ()

                                        return answer
                                    }
                            }

                        let builder = WebApplication.CreateBuilder(Array.empty<string>)
                        let responses = ConcurrentQueue<string * int * string>()

                        builder.Services.AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(evaluator)
                        |> ignore

                        builder.Services.AddGiraffe().AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                        |> ignore

                        use app = builder.Build()
                        let token = Guid.NewGuid().ToString("N")

                        let ids =
                            { GraceIds.Default with
                                OwnerId = owner
                                OwnerIdString = string owner
                                OrganizationId = organization
                                OrganizationIdString = string organization
                                RepositoryId = repo
                                RepositoryIdString = string repo
                                BranchId = dto.TargetBranchId
                                BranchIdString = string dto.TargetBranchId
                                HasOwner = true
                                HasOrganization = true
                                HasRepository = true
                                HasBranch = true
                            }

                        app.Run(
                            RequestDelegate(fun context ->
                                task {
                                    if context.Request.Headers.Authorization.ToString() <> $"Bearer {token}" then
                                        context.Response.StatusCode <- 401
                                    else
                                        context.User <-
                                            System.Security.Claims.ClaimsPrincipal(
                                                System.Security.Claims.ClaimsIdentity(
                                                    [
                                                        System.Security.Claims.Claim("grace_user_id", "receiving-branch-writer")
                                                        System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "receiving-branch-writer")
                                                    ],
                                                    "local"
                                                )
                                            )

                                        context.Items[nameof GraceIds] <- ids

                                        context.Items[Grace.Shared.Constants.CorrelationId] <-
                                            context.Request.Headers[Grace.Shared.Constants.CorrelationIdHeaderKey].ToString()

                                        let requested = context.Request.Path.Value.ToLowerInvariant()

                                        let handler =
                                            match requested with

                                            | "/promotion-set/update-input-promotions" -> Grace.Server.PromotionSet.UpdateInputPromotions
                                            | "/promotion-set/delete" -> Grace.Server.PromotionSet.Delete
                                            | value when value = $"/promotion-set/{id}/resolve-conflicts" ->
                                                Grace.Server.PromotionSet.ResolveConflicts(Guid.Parse(value.Split('/')[2]))
                                            | _ -> failwith requested

                                        let header = context.Request.Headers[Constants.CorrelationIdHeaderKey].ToString()

                                        context.Response.OnStarting(fun () ->
                                            responses.Enqueue(requested, context.Response.StatusCode, header)
                                            Task.CompletedTask)

                                        let! _ = handler (fun _ -> Task.FromResult Option.None) context
                                        ()
                                })
                        )

                        app.Urls.Add("http://127.0.0.1:0")
                        do! app.StartAsync()
                        let key = Grace.Shared.Constants.EnvironmentVariables.GraceServerUri
                        let previous = Environment.GetEnvironmentVariable key
                        let previousLogger = Grace.Server.ApplicationContext.loggerFactory

                        try
                            Grace.Server.ApplicationContext.loggerFactory <- app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
                            Environment.SetEnvironmentVariable(key, Seq.exactlyOne app.Urls)
                            Grace.SDK.Auth.setTokenProvider (fun () -> Task.FromResult(Some token))

                            /// Require one successful response and one authorized write on the stored receiving Branch.
                            let verify (route: string) (cid: string) (reply: GraceResult<string>) =
                                let url, status, header = responses.ToArray() |> Array.exactlyOne
                                responses.Clear()
                                TestContext.Out.WriteLine($"{url} HTTP {status} correlation={header} writes={writes.Count}")

                                match reply with
                                | Error e -> failwith e.Error
                                | Ok r -> Assert.That(r.CorrelationId, Is.EqualTo cid)

                                Assert.That(url, Is.EqualTo("/promotion-set/" + route))
                                Assert.That(header, Is.EqualTo cid)
                                Assert.That(status, Is.EqualTo 200)
                                Assert.That(Seq.exactlyOne writes, Is.EqualTo(Resource.Branch(owner, organization, repo, dto.TargetBranchId)))
                                writes.Clear()

                            /// Reconstruct state from the stored JSON events after each request.
                            let reload cid =
                                task {
                                    let! reader = repository.ActivatePromotionSet factory
                                    let! current = reader.Get "read"
                                    let! events = reader.GetEvents "saved"

                                    let saved =
                                        events
                                        |> Seq.filter (fun ev -> ev.Metadata.CorrelationId = cid)
                                        |> Seq.map _.Event
                                        |> List.ofSeq

                                    Assert.That(current.PromotionSetId, Is.EqualTo id)
                                    Assert.That(saved, Is.Not.Empty)

                                    TestContext.Out.WriteLine(
                                        $"{cid} reactivated status={current.Status} events={saved.Length} deleted={current.DeletedAt.IsSome}"
                                    )

                                    return reader, current, saved
                                }

                            let update =
                                Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters(
                                    PromotionSetId = string id,
                                    PromotionPointers = [ pointer ],
                                    CorrelationId = "update1661"
                                )

                            let! updated = Grace.SDK.PromotionSet.UpdateInputPromotions update
                            verify "update-input-promotions" update.CorrelationId updated
                            let! ready, first, history = reload update.CorrelationId
                            Assert.That(first.Status, Is.EqualTo PromotionSetStatus.Ready)
                            Assert.That((List.exactlyOne first.Steps).OriginalPromotion, Is.EqualTo pointer)

                            Assert.That(
                                history
                                |> List.filter (function
                                    | PromotionSetEventType.InputPromotionsUpdated [ p ] when p = pointer -> true
                                    | _ -> false)
                                |> List.length,
                                Is.EqualTo 1
                            )

                            let! blocked = ready.Handle (PromotionSetCommand.UpdateInputPromotions [ point conflict ]) (EventMetadata.New "setup1661" "alice")
                            Assert.That(Result.isError blocked, Is.True)
                            let! report = ready.InspectConflicts { BlockedCorrelationId = ""; Offset = 0; PageSize = 1; Path = path } "inspect"
                            let page = Option.get report

                            let decision =
                                {
                                    FilePath = path
                                    Accepted = true
                                    OverrideContentArtifactId = Some(repository.SupplyOverride(Encoding.UTF8.GetBytes "binary resolved"))
                                    SelectedVersion = Skippable.Skip
                                }

                            let resolve =
                                Parameters.PromotionSet.ResolvePromotionSetConflictsParameters(
                                    PromotionSetId = string id,
                                    StepId = string page.StepId,
                                    BlockedCorrelationId = page.BlockedCorrelationId,
                                    Decisions = [ decision ],
                                    CorrelationId = "resolve1661"
                                )

                            let! resolved = Grace.SDK.PromotionSet.ResolveConflicts resolve
                            verify $"{id}/resolve-conflicts" resolve.CorrelationId resolved
                            let! _, second, _ = reload resolve.CorrelationId
                            Assert.That(second.Status, Is.EqualTo PromotionSetStatus.Ready)
                            let step = List.exactlyOne second.Steps
                            Assert.That(step.OriginalPromotion, Is.EqualTo(point conflict))

                            Assert.That(
                                repository.SavedFiles step.AppliedDirectoryVersionId,
                                Is.EqualTo(repository.ExpectedFiles(Map.ofList [ path, "binary resolved" ]))
                            )

                            Assert.That(second.DeletedAt.IsNone, Is.True)

                            let delete =
                                Parameters.PromotionSet.DeletePromotionSetParameters(
                                    PromotionSetId = string id,
                                    DeleteReason = "obsolete",
                                    Force = false,
                                    CorrelationId = "delete1661"
                                )

                            let! deleted = Grace.SDK.PromotionSet.Delete delete
                            verify "delete" delete.CorrelationId deleted
                            let! _, last, events = reload delete.CorrelationId
                            Assert.That(last.DeletedAt.IsSome, Is.True)
                            Assert.That(last.DeleteReason, Is.EqualTo(DeleteReason "obsolete"))
                            Assert.That(events, Is.EqualTo [ PromotionSetEventType.LogicalDeleted(false, DeleteReason "obsolete") ])
                        finally
                            Grace.Server.ApplicationContext.loggerFactory <- previousLogger
                            Grace.SDK.Auth.clearTokenProvider ()
                            Environment.SetEnvironmentVariable(key, previous)
                    }
                    :> Task)
        }

    /// A decision for the previous input must leave the new block intact and direct the caller to its conflicts.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ChangedInputRefusesOldResolutionThroughHttp() =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let repository = RecomputeRepository blobs
            repository.AllowConflicts false
            let path = "notes.bin"

            /// Give both incoming Promotions a conflict at the same path with different bytes.
            let promote basedOn text = repository.Promote(repository.SaveTree(Map.ofList [ path, text ], true), basedOn)

            let original = promote Option.None "binary original"
            repository.Main <- promote (Some original) "binary main"
            let first = promote (Some original) "binary first"
            let replacement = promote (Some original) "binary replacement"

            do!
                repository.Run(fun factory _ ->
                    task {
                        /// Read the current block without assuming its step or correlation ID.
                        let inspect (actor: IPromotionSetActor) =
                            task {
                                let! page = actor.InspectConflicts { BlockedCorrelationId = ""; Offset = 0; PageSize = 1; Path = path } "inspect"
                                return Option.get page
                            }

                        /// Updating inputs recomputes immediately.
                        let update (input: ReferenceDto) correlation =
                            task {
                                let! actor = repository.ActivatePromotionSet factory
                                let pointer = { BranchId = input.BranchId; ReferenceId = input.ReferenceId; DirectoryVersionId = input.DirectoryId }
                                let! answer = actor.Handle (PromotionSetCommand.UpdateInputPromotions [ pointer ]) (EventMetadata.New correlation "alice")
                                Assert.That(Result.isError answer, Is.True)
                                return! inspect actor
                            }

                        let! previous = update first "first"

                        let decision =
                            {
                                FilePath = path
                                Accepted = true
                                OverrideContentArtifactId = Some(repository.SupplyOverride(Encoding.UTF8.GetBytes "binary resolved"))
                                SelectedVersion = Skippable.Skip
                            }

                        let! current = update replacement "replacement"
                        let oldFile = List.exactlyOne previous.Entries
                        let newFile = List.exactlyOne current.Entries
                        Assert.That(newFile.IncomingSha256.Value, Is.Not.EqualTo oldFile.IncomingSha256.Value)
                        Assert.That(current.BlockedCorrelationId, Is.Not.EqualTo previous.BlockedCorrelationId)
                        let! actor = repository.ActivatePromotionSet factory
                        let before = repository.PromotionSetDocument.Document

                        let! refused, blocked =
                            repository.ResolveThroughHttp(actor, "stale", previous.StepId, previous.BlockedCorrelationId, [ decision ], 400)

                        Assert.That(blocked.Status, Is.EqualTo PromotionSetStatus.Blocked)
                        Assert.That(repository.PromotionSetDocument.Document, Is.EqualTo before)
                        let! refreshed = inspect actor
                        Assert.That(refreshed, Is.EqualTo current)

                        match refused with
                        | Ok _ -> Assert.Fail("Accepted the decision for the previous input.")
                        | Error error ->
                            Assert.That(error.Error, Does.Contain("current blocked step"))
                            Assert.That(error.Error, Does.Contain($"grace promotion-set conflicts show --promotion-set {current.PromotionSetId}"))

                        let! accepted, ready =
                            repository.ResolveThroughHttp(actor, "current", refreshed.StepId, refreshed.BlockedCorrelationId, [ decision ], 200)

                        Assert.That(Result.isOk accepted, Is.True)
                        Assert.That(ready.Status, Is.EqualTo PromotionSetStatus.Ready)
                    }
                    :> Task)
        }

    /// Recomputing after a failed save must produce a readable report for the new block.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeRegeneratesMissingConflictReport() =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let repository = RecomputeRepository blobs
            repository.AllowConflicts false
            let path = "notes.bin"

            /// Each Promotion changes the same binary file.
            let promote basedOn text = repository.Promote(repository.SaveTree(Map.ofList [ path, text ], true), basedOn)

            let original = promote Option.None "binary original"
            repository.Main <- promote (Some original) "binary main"
            let incoming = promote (Some original) "binary incoming"
            let pointer = { BranchId = incoming.BranchId; ReferenceId = incoming.ReferenceId; DirectoryVersionId = incoming.DirectoryId }

            do!
                repository.Run(fun factory _ ->
                    task {
                        /// Read from a fresh activation so only the saved block can identify the report.
                        let inspect block =
                            task {
                                let! reader = repository.ActivatePromotionSet factory
                                let request = { BlockedCorrelationId = block; Offset = 0; PageSize = 1; Path = path }
                                let! inspected = reader.InspectConflicts request "inspect"
                                let page = Option.get inspected
                                Assert.That(page.BlockedCorrelationId, Is.EqualTo block)
                                Assert.That((List.exactlyOne page.Entries).RelativePath, Is.EqualTo path)
                                return reader, page
                            }

                        repository.AcceptReports <- false
                        let! actor = repository.ActivatePromotionSet factory
                        let! first = actor.Handle (PromotionSetCommand.UpdateInputPromotions [ pointer ]) (EventMetadata.New "first" "alice")
                        Assert.That(Result.isError first, Is.True)
                        let! reader, missing = inspect "first"
                        Assert.That(missing.ReportStatus, Is.EqualTo "Not saved")

                        repository.AcceptReports <- true
                        let! retry = reader.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New "retry" "alice")
                        Assert.That(Result.isError retry, Is.True, "Saving the report must leave the binary conflict blocked.")
                        let! _, regenerated = inspect "retry"
                        Assert.That(regenerated.StepId, Is.EqualTo missing.StepId)
                        Assert.That(regenerated.ReportStatus, Is.EqualTo "Available")
                        Assert.That((List.exactlyOne regenerated.Entries).Analysis.Value.FilePath, Is.EqualTo path)
                    }
                    :> Task)
        }

    /// A corrected model configuration must let the same PromotionSet finish without submitting its inputs again.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeUsesSavedInputsAfterModelConfigurationIsCorrected() =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let repository = RecomputeRepository blobs
            repository.AllowConflicts true
            let path = "notes.txt"

            /// Produce a short text conflict that requires a model proposal.
            let promote basedOn text = repository.Promote(repository.SaveTree(Map.ofList [ path, text ], true), basedOn)

            let original = promote Option.None "original"
            repository.Main <- promote (Some original) "main"
            let incoming = promote (Some original) "incoming"
            let pointer = { BranchId = incoming.BranchId; ReferenceId = incoming.ReferenceId; DirectoryVersionId = incoming.DirectoryId }
            let configuration = ConfigurationBuilder().AddInMemoryCollection().Build()
            configuration["Grace:PromotionSetModels:Provider"] <- "OpenRouter"
            configuration["Grace:PromotionSetModels:OpenRouter:Model"] <- "fake"

            do!
                repository.Run(fun factory _ ->
                    task {
                        let previous = Grace.Actors.Context.hostServiceProvider
                        let model = previous.GetRequiredService<IConflictResolutionModelProvider>()

                        /// Rebuild the singleton from configuration. Only the test model may supply a proposal.
                        let run command correlation =
                            task {
                                let selected =
                                    match createProvider configuration with
                                    | :? OpenRouterConflictResolutionModelProvider -> model
                                    | :? NullConflictResolutionModelProvider as unavailable -> unavailable :> IConflictResolutionModelProvider
                                    | _ -> failwith "Unexpected conflict resolution model provider."

                                use services = ServiceCollection().AddSingleton<IConflictResolutionModelProvider>(selected).BuildServiceProvider()

                                try
                                    Grace.Actors.Context.setHostServiceProvider services
                                    let! actor = repository.ActivatePromotionSet factory
                                    let! result = actor.Handle command (EventMetadata.New correlation "alice")
                                    let! current = actor.Get "read"
                                    return result, current
                                finally
                                    Grace.Actors.Context.setHostServiceProvider previous
                            }

                        let! first, unavailable = run (PromotionSetCommand.UpdateInputPromotions [ pointer ]) "submit"
                        Assert.That(unavailable.Status, Is.EqualTo PromotionSetStatus.Blocked)
                        Assert.That(unavailable.StepsComputationStatus, Is.EqualTo StepsComputationStatus.ComputeFailed)
                        let originalStep = List.exactlyOne unavailable.Steps
                        let expectedMessage = $"Model resolution failed at step {originalStep.StepId}. Configure ApiKeyEnvVar."
                        Assert.That(unavailable.StepsComputationError, Is.EqualTo(Some expectedMessage))

                        match first with
                        | Error error -> Assert.That(error.Error, Is.EqualTo expectedMessage)
                        | Ok _ -> Assert.Fail("Expected the missing setting to block Recompute.")

                        let saved = repository.PromotionSetDocument.Activate().State |> Seq.last

                        match saved.Event with
                        | PromotionSetEventType.Blocked(reason, _) ->
                            Assert.That(reason, Is.EqualTo(ModelApiKeyEnvVarMissing originalStep.StepId))
                            use serializers = CounterOrleansSerialization.productionServices ()
                            Assert.That(CounterOrleansSerialization.roundTrip serializers saved.Event, Is.EqualTo saved.Event)
                        | _ -> Assert.Fail("Expected a saved Blocked event.")

                        configuration["Grace:PromotionSetModels:OpenRouter:ApiKeyEnvVar"] <- "SYNTHETIC_KEY_NAME"
                        let! retry, ready = run (PromotionSetCommand.RecomputeStepsIfStale Option.None) "retry"
                        Assert.That(Result.isOk retry, Is.True, $"%A{retry}")
                        Assert.That(ready.PromotionSetId, Is.EqualTo unavailable.PromotionSetId)
                        Assert.That(ready.Status, Is.EqualTo PromotionSetStatus.Ready)
                        Assert.That(ready.StepsComputationStatus, Is.EqualTo StepsComputationStatus.Computed)
                        Assert.That(ready.StepsComputationError.IsNone, Is.True)
                        let step = List.exactlyOne ready.Steps
                        Assert.That(step.StepId, Is.EqualTo originalStep.StepId)
                        Assert.That(step.OriginalPromotion, Is.EqualTo pointer)
                        Assert.That(step.ConflictStatus, Is.EqualTo StepConflictStatus.AutoResolved)
                        let expected = repository.ExpectedFiles(Map.ofList [ path, "resolved main incoming" ])
                        Assert.That(repository.SavedFiles step.AppliedDirectoryVersionId, Is.EqualTo expected)

                        let submissions =
                            repository.PromotionSetDocument.Activate().State
                            |> Seq.choose (fun stored ->
                                match stored.Event with
                                | PromotionSetEventType.InputPromotionsUpdated inputs -> Some inputs
                                | _ -> Option.None)
                            |> Seq.toList

                        Assert.That(submissions, Is.EqualTo [ [ pointer ] ])
                    }
                    :> Task)
        }

    /// Only an explicit provider refusal identifies a conflict. The shared sentence must never contain either path or provider details.
    [<TestCase("error")>]
    [<TestCase("exception")>]
    [<TestCase("unrelated")>]
    [<TestCase("success")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeUsesProviderInputDecision(scenario: string) =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let path = "private.txt"
            let text side = String('x', 16000) + side
            let requests = ResizeArray<ConflictResolutionModelRequest>()

            let model =
                { new IConflictResolutionModelProvider with
                    member _.ProviderName = "fake"

                    member _.SuggestResolution request =
                        requests.Add request

                        match request.FilePath = path, scenario with
                        | true, "error" -> Task.FromResult(Error "Prompt is too long for private.txt at provider.example")
                        | true, "exception" -> raise (InvalidOperationException("Input too long for private.txt at provider.example"))
                        | true, "unrelated" -> Task.FromResult(Error "Response too long for private.txt at provider.example")
                        | _ -> Task.FromResult(Ok { ProposedContent = Some(text "merged"); ShouldDelete = false; Confidence = 1.0; Explanation = Option.None })
                }

            let repository = RecomputeRepository(blobs, conflictModel = model)
            repository.AllowConflicts true
            let promote basedOn side = repository.Promote(repository.SaveTree(Map.ofList [ "first.txt", side; path, text side ], true), basedOn)
            let original = promote Option.None "base"
            repository.Main <- promote (Some original) "ours"
            let incoming = promote (Some original) "theirs"
            let pointer = { BranchId = incoming.BranchId; ReferenceId = incoming.ReferenceId; DirectoryVersionId = incoming.DirectoryId }

            do!
                repository.Run(fun factory _ ->
                    task {
                        let! actor = repository.ActivatePromotionSet factory
                        let! result = actor.Handle (PromotionSetCommand.UpdateInputPromotions [ pointer ]) (EventMetadata.New "input" "alice")
                        let! dto = actor.Get "after"
                        let step = List.exactlyOne dto.Steps
                        Assert.That(requests.Count, Is.EqualTo 2)
                        let request = requests[1]
                        Assert.That(request.FilePath, Is.EqualTo path)
                        Assert.That(request.BaseContent, Is.EqualTo(Some(text "base")))
                        Assert.That(request.OursContent, Is.EqualTo(Some(text "ours")))
                        Assert.That(request.TheirsContent, Is.EqualTo(Some(text "theirs")))

                        if scenario = "success" then
                            Assert.That(Result.isOk result, Is.True)
                            Assert.That(dto.Status, Is.EqualTo PromotionSetStatus.Ready)

                            Assert.That(
                                repository.SavedFiles step.AppliedDirectoryVersionId,
                                Is.EqualTo(repository.ExpectedFiles(Map.ofList [ "first.txt", text "merged"; path, text "merged" ]))
                            )
                        else
                            Assert.That(dto.Status, Is.EqualTo PromotionSetStatus.Blocked)
                            Assert.That(dto.StepsComputationStatus, Is.EqualTo StepsComputationStatus.ComputeFailed)

                            let expected =
                                if scenario = "unrelated" then
                                    $"Model resolution failed at step {step.StepId}."
                                else
                                    $"The model input for conflict 2 at step {step.StepId} is too long. Find item 2 in grace promotion-set conflicts show --promotion-set <id> --all and supply override content."

                            Assert.That(dto.StepsComputationError, Is.EqualTo(Some expected))

                            match result with
                            | Error error -> Assert.That(error.Error, Is.EqualTo expected)
                            | Ok _ -> Assert.Fail("Expected a blocked step.")

                            let saved = repository.PromotionSetDocument.Activate().State |> Seq.last

                            match saved.Event with
                            | PromotionSetEventType.Blocked(reason, _) ->
                                Assert.That(reason.Message, Is.EqualTo expected)
                                use serializers = CounterOrleansSerialization.productionServices ()
                                Assert.That(CounterOrleansSerialization.roundTrip serializers saved.Event, Is.EqualTo saved.Event)
                            | _ -> Assert.Fail("Expected the saved Blocked event.")

                            let! inspection = actor.InspectConflicts { BlockedCorrelationId = ""; Offset = 0; PageSize = 100; Path = "" } "inspect"
                            let page = Option.get inspection
                            Assert.That(page.Reason, Is.EqualTo expected)
                            Assert.That(page.Entries[1].RelativePath, Is.EqualTo path)
                    }
                    :> Task)
        }

    /// A fresh activation must use the inspected report even if a second model answer would change the file.
    [<TestCase("text")>]
    [<TestCase("empty")>]
    [<TestCase("delete")>]
    [<TestCase("missing")>]
    [<TestCase("override")>]
    [<TestCase("threshold")>]
    [<TestCase("retry")>]
    [<TestCase("without inputs")>]
    [<TestCase("cached")>]
    [<TestCase("expired")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReviewedProposalSurvivesReactivation(scenario: string) =
        task {
            let reads = ConcurrentQueue<string>()
            let reports = ConcurrentQueue<string>()

            /// Count storage requests without capturing signed URLs.
            let observe (context: HttpContext) =
                if context.Request.Path.Value.Contains("grace-artifacts/") then
                    reports.Enqueue context.Request.Method
                elif context.Request.Method = "HEAD" then
                    reads.Enqueue context.Request.Method

            use! blobs = InMemoryBlobServer.Start(observe)
            let path = "notes.txt"
            let text = if scenario = "empty" then "" else "reviewed λ  \r\nsecond line\n"
            let proposal = if scenario = "delete" then Option.None else Some text
            let automatic = scenario = "threshold"
            let mutable calls = 0

            /// The second suggestion would delete reviewed text or replace a reviewed deletion.
            let suggest (request: ConflictResolutionModelRequest) =
                Assert.That(request.FilePath, Is.EqualTo path)
                calls <- calls + 1

                let answer =
                    if calls = 1 then proposal
                    elif proposal.IsSome then Option.None
                    else Some "unreviewed"

                { ProposedContent = answer; ShouldDelete = answer.IsNone; Confidence = (if automatic then 0.5 else 0.25); Explanation = Some "test" }

            let repository = RecomputeRepository(blobs, suggest)

            if scenario = "expired" then
                repository.DiffCacheDays <- 0.0f

            repository.AllowConflicts true

            /// Keep a sibling so deleting the conflict must leave the rest of the tree intact.
            let promote basedOn content = repository.Promote(repository.SaveTree(Map.ofList [ path, content; "keep.txt", "keep" ], true), basedOn)

            let original = promote Option.None "original"
            repository.Main <- promote (Some original) "main"
            let incoming = promote (Some original) "incoming"
            let pointer = { BranchId = incoming.BranchId; ReferenceId = incoming.ReferenceId; DirectoryVersionId = incoming.DirectoryId }

            let inputKeys = blobs.Blobs.Keys |> Seq.toArray
            let mutable reviewed = Option.None

            do!
                repository.Run(fun factory _ ->
                    task {
                        let! actor = repository.ActivatePromotionSet factory
                        let! first = actor.Handle (PromotionSetCommand.UpdateInputPromotions [ pointer ]) (EventMetadata.New "blocked" "alice")
                        Assert.That(Result.isOk first, Is.EqualTo automatic)
                        Assert.That(calls, Is.EqualTo 1)
                        // Only the model needs the three inputs. Writing the report must not fetch them again.
                        Assert.That(reads.Count, Is.LessThanOrEqualTo 3)
                        Assert.That(reports.ToArray(), Is.EqualTo [| "PUT" |])

                        if not automatic then
                            let! reader = repository.ActivatePromotionSet factory
                            let! blocked = reader.Get "before"
                            Assert.That(blocked.Status, Is.EqualTo PromotionSetStatus.Blocked)
                            let! events = reader.GetEvents "history"

                            match (Seq.last events).Event with
                            | PromotionSetEventType.Blocked(_, Some id) ->
                                reviewed <- Some id
                                let report = repository.Report id
                                Assert.That(report, Does.Not.Contain "reviewed λ")
                                Assert.That(report, Does.Not.Contain "second line")
                                Assert.That(report, Does.Not.Contain "\"incoming\"")
                            | _ -> Assert.Fail "Missing review report."

                            if scenario = "without inputs" then
                                for key in inputKeys do
                                    blobs.Blobs.TryRemove key |> ignore

                            let request = { Path = path; Offset = 0; PageSize = 0; BlockedCorrelationId = "" }
                            let! inspected = reader.InspectConflicts request "inspect"
                            let page = Option.get inspected
                            Assert.That(page.ReportStatus, Is.EqualTo "Available")
                            Assert.That(page.BlockedCorrelationId, Is.EqualTo "blocked")
                            let entry = List.exactlyOne page.Entries
                            Assert.That(entry.RelativePath, Is.EqualTo path)
                            let observed = entry.Analysis.Value.ProposedResolution.Value
                            Assert.That(observed.ModelResolution, Is.EqualTo "test")
                            Assert.That(observed.Confidence, Is.EqualTo 0.25)

                            if scenario = "without inputs" then
                                Assert.That(entry.Analysis.Value.OriginalHunks, Is.Empty)
                            else
                                let hunk = List.exactlyOne entry.Analysis.Value.OriginalHunks
                                Assert.That(hunk.OursContent, Is.EqualTo "main")
                                Assert.That(hunk.TheirsContent, Is.EqualTo "incoming")

                            let expected =
                                proposal
                                |> Option.map ConflictProposal.Text
                                |> Option.defaultValue ConflictProposal.Delete

                            Assert.That(Skippable.toOption observed.Proposal, Is.EqualTo(Some expected))

                            if scenario = "cached" || scenario = "expired" then
                                for key in inputKeys do
                                    blobs.Blobs.TryRemove key |> ignore

                                let! again = reader.InspectConflicts request "read-again"
                                let restored = (List.exactlyOne again.Value.Entries).Analysis.Value
                                Assert.That(restored.OriginalHunks.IsEmpty, Is.EqualTo((scenario = "expired")))
                                Assert.That(restored.ProposedResolution, Is.EqualTo(Some observed))

                            if scenario = "missing" then
                                repository.ForgetReports()

                            let replacement =
                                if scenario = "override" then
                                    Some(repository.SupplyOverride(Encoding.UTF8.GetBytes "manual"))
                                else
                                    Option.None

                            let decision = { FilePath = path; Accepted = true; OverrideContentArtifactId = replacement; SelectedVersion = Skippable.Skip }
                            reads.Clear()
                            reports.Clear()
                            let mutable blockId = page.BlockedCorrelationId

                            if scenario = "retry" then
                                repository.AcceptReports <- false

                                let! refused =
                                    reader.Handle
                                        (PromotionSetCommand.ResolveConflicts(page.StepId, blockId, [ decision ]))
                                        (EventMetadata.New "first-try" "alice")

                                Assert.That(Result.isError refused, Is.True)
                                repository.AcceptReports <- true
                                let! restarted = repository.ActivatePromotionSet factory
                                let! retry = restarted.InspectConflicts request "inspect-again"
                                Assert.That(retry.Value.ReportStatus, Is.EqualTo "Available")
                                Assert.That(retry.Value.Entries, Is.EqualTo page.Entries)
                                blockId <- retry.Value.BlockedCorrelationId

                            let! resolver = repository.ActivatePromotionSet factory

                            let! result =
                                resolver.Handle
                                    (PromotionSetCommand.ResolveConflicts(page.StepId, blockId, [ decision ]))
                                    (EventMetadata.New "resolve" "alice")

                            match result with
                            | Error error when scenario = "missing" -> Assert.That(error.Error, Does.Contain "saved conflict proposal is unavailable")
                            | _ -> Assert.That(Result.isOk result && scenario <> "missing", Is.True, $"%A{result}")

                        let! saved = repository.ActivatePromotionSet factory
                        let! state = saved.Get "after"
                        Assert.That(calls, Is.EqualTo 1)

                        if scenario = "text" then
                            Assert.That(reads, Is.Empty)
                            Assert.That(reports.ToArray(), Is.EqualTo [| "GET"; "PUT" |])

                        if scenario = "missing" then
                            Assert.That(state.Status, Is.EqualTo PromotionSetStatus.Blocked)
                        else
                            Assert.That(state.Status, Is.EqualTo PromotionSetStatus.Ready)
                            let step = List.exactlyOne state.Steps
                            Assert.That(step.ConflictStatus, Is.EqualTo StepConflictStatus.AutoResolved)
                            let record = repository.Report step.ConflictSummaryArtifactId.Value
                            Assert.That(record, Does.Contain(string step.AppliedDirectoryVersionId))

                            if not automatic then
                                Assert.That(record, Does.Contain(string reviewed.Value))
                                Assert.That(record, Does.Contain "alice")

                            let files = (repository.Saved step.AppliedDirectoryVersionId).Files
                            let names = files |> Seq.map (fun file -> file.RelativePath) |> Seq.toList

                            if scenario = "delete" then
                                Assert.That(names, Is.EqualTo [ "keep.txt" ])
                            else
                                let file = files |> Seq.find (fun file -> file.RelativePath = path)
                                Assert.That(record, Does.Contain file.Blake3Hash)
                                let expected = if scenario = "override" then "manual" else text
                                Assert.That(repository.ReadTextBytes file, Is.EqualTo(Encoding.UTF8.GetBytes expected))
                    }
                    :> Task)
        }

    /// A manual override must complete the step and preserve every byte after either policy or the provider blocks it.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ManualOverrideCompletesStepWithWholeFile(useModel: bool) =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let mutable attempts = 0

            let model =
                { new IConflictResolutionModelProvider with
                    member _.ProviderName = "fake"

                    member _.SuggestResolution _ =
                        attempts <- attempts + 1
                        Task.FromResult(Error "Input is too long.")
                }

            let repository = RecomputeRepository(blobs, conflictModel = model)
            repository.AllowConflicts useModel
            let path = "notes.txt"

            /// Promote one version of the same text file.
            let promote basedOn text = repository.Promote(repository.SaveTree(Map.ofList [ path, text ], true), basedOn)

            let original = promote Option.None "original"
            repository.Main <- promote (Some original) "main"
            let incoming = promote (Some original) (String('i', 12001))
            let pointer = { BranchId = incoming.BranchId; ReferenceId = incoming.ReferenceId; DirectoryVersionId = incoming.DirectoryId }
            let text = String('m', 12000) + "\r\nfinal line Ω  \n"
            let bytes = Encoding.UTF8.GetBytes text

            do!
                repository.Run(fun factory _ ->
                    task {
                        let! actor = repository.ActivatePromotionSet factory
                        let! first = actor.Handle (PromotionSetCommand.UpdateInputPromotions [ pointer ]) (EventMetadata.New "blocked" "alice")
                        let! blocked = actor.Get "before"
                        Assert.That(Result.isError first, Is.True)
                        Assert.That(blocked.Status, Is.EqualTo PromotionSetStatus.Blocked)
                        let stepId = (List.exactlyOne blocked.Steps).StepId

                        let decision =
                            {
                                FilePath = path
                                Accepted = true
                                OverrideContentArtifactId = Some(repository.SupplyOverride bytes)
                                SelectedVersion = Skippable.Skip
                            }

                        let! restarted = repository.ActivatePromotionSet factory

                        let! result =
                            restarted.Handle (PromotionSetCommand.ResolveConflicts(stepId, "blocked", [ decision ])) (EventMetadata.New "resolve" "alice")

                        Assert.That(Result.isOk result, Is.True, $"%A{result}")
                        let! saved = repository.ActivatePromotionSet factory
                        let! ready = saved.Get "after"
                        Assert.That(ready.Status, Is.EqualTo PromotionSetStatus.Ready)
                        Assert.That(ready.StepsComputationStatus, Is.EqualTo StepsComputationStatus.Computed)
                        let step = List.exactlyOne ready.Steps
                        Assert.That(step.StepId, Is.EqualTo stepId)
                        Assert.That(step.ConflictStatus, Is.EqualTo StepConflictStatus.AutoResolved)
                        let file = (repository.Saved step.AppliedDirectoryVersionId).Files |> Seq.exactlyOne
                        Assert.That(file.RelativePath, Is.EqualTo path)
                        Assert.That(repository.ReadTextBytes file, Is.EqualTo bytes)
                        Assert.That(file.Size, Is.EqualTo bytes.LongLength)
                        Assert.That(attempts, Is.EqualTo(if useModel then 1 else 0))
                    }
                    :> Task)
        }

    /// Each step must apply exactly its own Promotion's change to the result of the step before it, whatever Promotion it
    /// was based on. That holds after a step conflicts, after storage rejects a save part way and the PromotionSet is
    /// computed again on a new activation, and after main moves.
    ///
    /// The expected trees come from file texts alone. The actual trees come from the saved documents, by following the
    /// child ids they name, so a result that names a DirectoryVersion nobody saved fails too.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EachStepAppliesItsOwnChangeWhateverItWasBasedOn() =
        task {
            use! blobs = InMemoryBlobServer.Start()

            // How many times the cases reached each outcome, so the test can't pass without reaching them.
            let outcomes = Dictionary<string, int>()
            let count outcome = outcomes[outcome] <- outcomes.GetValueOrDefault outcome + 1

            for seed in 1..80 do
                let random = Random seed
                let repository = RecomputeRepository blobs
                let case = RecomputeCases.generate random repository
                repository.ActivateForEveryCall <- seed % 3 = 0

                let inputs =
                    case.Steps
                    |> List.map (fun step ->
                        { BranchId = step.Reference.BranchId; ReferenceId = step.Reference.ReferenceId; DirectoryVersionId = step.Reference.DirectoryId })
                    |> PromotionSetCommand.UpdateInputPromotions

                /// Checks every saved step against what the file texts say.
                let check (where: string) allowConflicts (main: PromotedTree) (answer: GraceResult<string>) (promotionSet: PromotionSetDto) =
                    let expected = RecomputeCases.expected allowConflicts main case.Steps

                    match List.last expected with
                    | Option.None ->
                        count "blocked"
                        Assert.That(Result.isError answer, Is.True, where)
                        Assert.That(promotionSet.Status, Is.EqualTo PromotionSetStatus.Blocked, $"{where}: %A{answer}")

                        let blocked =
                            (repository.PromotionSetDocument.Activate().State |> Seq.last).BlockedDetails
                            |> Skippable.toOption
                            |> Option.get

                        Assert.That(blocked.StepId, Is.EqualTo promotionSet.Steps[expected.Length - 1].StepId, where)
                    | Some _ ->
                        Assert.That(Result.isOk answer, Is.True, $"{where}: %A{answer}")
                        let mutable current = main.Reference.DirectoryId

                        for step, input, result in List.zip3 promotionSet.Steps case.Steps expected do
                            let where = $"{where}, step {step.Order}"
                            let tree, resolved = result.Value

                            let status =
                                if resolved then
                                    StepConflictStatus.AutoResolved
                                else
                                    StepConflictStatus.NoConflicts

                            count $"{status}"
                            Assert.That(step.OriginalBaseDirectoryVersionId, Is.EqualTo input.Base.Value.Reference.DirectoryId, where)
                            Assert.That(step.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo current, where)
                            Assert.That(step.ConflictStatus, Is.EqualTo status, where)

                            Assert.That(
                                (repository.SavedFiles step.AppliedDirectoryVersionId = repository.ExpectedFiles tree),
                                Is.True,
                                $"{where} saved %A{repository.SavedFiles step.AppliedDirectoryVersionId}, not %A{repository.ExpectedFiles tree}"
                            )

                            current <- step.AppliedDirectoryVersionId

                do!
                    repository.Run(fun factory _ ->
                        task {
                            /// Runs one command on a new activation.
                            let handle correlationId allowConflicts (main: PromotedTree) command =
                                task {
                                    repository.Main <- main.Reference
                                    repository.AllowConflicts allowConflicts
                                    let! actor = repository.ActivatePromotionSet factory
                                    let! answer = actor.Handle command (EventMetadata.New correlationId "alice")
                                    let! promotionSet = actor.Get "read"
                                    return answer, promotionSet
                                }

                            // In every fourth case storage first rejects one save, in a step that depends on the seed.
                            if seed % 4 = 0 then
                                repository.RejectSave <- random.Next(1, 8)
                                let! answer, _ = handle "rejected" true case.Main inputs

                                if repository.RejectSave = 0 then
                                    count "save rejected"
                                    Assert.That(Result.isError answer, Is.True, $"Seed {seed}: %A{answer}")

                                repository.RejectSave <- 0
                                repository.DeactivateDirectoryVersions()

                            let allowConflicts = seed % 2 = 0
                            let! answer, promotionSet = handle "compute" allowConflicts case.Main inputs
                            check $"Seed {seed}" allowConflicts case.Main answer promotionSet

                            // After a block, the owner allows conflicts and the same PromotionSet is computed again.
                            if Result.isError answer then
                                let! answer, promotionSet = handle "retry" true case.Main (PromotionSetCommand.RecomputeStepsIfStale Option.None)
                                check $"Seed {seed} retried" true case.Main answer promotionSet

                            // Main moves to one of the Promotions, and the same steps are computed against it.
                            let! answer, promotionSet = handle "moved" true case.Steps.Head inputs
                            check $"Seed {seed} after main moved" true case.Steps.Head answer promotionSet
                        }
                        :> Task)

            for outcome in outcomes do
                TestContext.Out.WriteLine $"{outcome.Key}: {outcome.Value}"

            for outcome in [ "blocked"; "save rejected"; "NoConflicts"; "AutoResolved" ] do
                Assert.That(outcomes.GetValueOrDefault outcome, Is.GreaterThan 5, $"Too few cases reached '{outcome}'.")
        }

    /// Reject A above the threshold and accept B below it. Only this attempt carries those decisions.
    [<TestCase(true, true, TestName = "RejectedProposalViaHttpWithExactOverride")>]
    [<TestCase(true, false, TestName = "RejectedProposalCanBeReplacedWithExplicitContent")>]
    [<TestCase(false, false, TestName = "PlainRecomputeForgetsRejectionAndAcceptance")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RejectedProposalBlocksReview(useOverride: bool, viaHttp: bool) =
        task {
            use! blobs = InMemoryBlobServer.Start()
            let repository = RecomputeRepository blobs
            repository.AllowConflicts true
            let calls = ConcurrentQueue<string>()
            let mutable scoreB = 0.25

            repository.ScoreProposal <-
                fun path ->
                    calls.Enqueue path
                    if path = "B.txt" then scoreB else 0.9

            /// Change both files on each side of the same base.
            let promote basedOn side =
                let tree = Map.ofList [ "A.txt", $"{side} A"; "B.txt", $"{side} B" ]
                repository.Promote(repository.SaveTree(tree, true), basedOn)

            let original = promote Option.None "original"
            repository.Main <- promote (Some original) "main"
            let incoming = promote (Some original) "incoming"

            let inputs =
                PromotionSetCommand.UpdateInputPromotions
                    [
                        { BranchId = incoming.BranchId; ReferenceId = incoming.ReferenceId; DirectoryVersionId = incoming.DirectoryId }
                    ]

            do!
                repository.Run(fun factory _ ->
                    task {
                        /// Replay saved events before each command and count only this attempt's proposals.
                        let run id command =
                            task {
                                calls.Clear()
                                let! actor = repository.ActivatePromotionSet factory

                                match command with
                                | PromotionSetCommand.ResolveConflicts(stepId, blocked, decisions) when viaHttp ->
                                    return! repository.ResolveThroughHttp(actor, id, stepId, blocked, decisions, if id = "review" then 400 else 200)
                                | _ ->
                                    let! answer = actor.Handle command (EventMetadata.New id "alice")
                                    let! current = actor.Get "read"
                                    return answer, current
                            }

                        /// Require a new saved block for the reviewed step, even when the previous attempt also blocked.
                        let block (id: string) (answer: GraceResult<string>, current: PromotionSetDto) =
                            Assert.That(current.Status, Is.EqualTo PromotionSetStatus.Blocked, id)
                            Assert.That(Result.isError answer, Is.True, id)
                            let last = repository.PromotionSetDocument.Activate().State |> Seq.last
                            Assert.That(last.Metadata.CorrelationId, Is.EqualTo id)
                            let details = last.BlockedDetails |> Skippable.toOption |> Option.get
                            Assert.That(details.StepId, Is.EqualTo (List.exactlyOne current.Steps).StepId)

                            match last.Event with
                            | PromotionSetEventType.Blocked(reason, _) -> details.StepId, reason
                            | other -> failwith $"Expected a saved block, got %A{other}."

                        let! initial = run "initial" inputs
                        let stepId, reason = block "initial" initial
                        let below = ConfidenceBelowThreshold(stepId, 0.25, 0.5)
                        Assert.That(reason, Is.EqualTo below)
                        Assert.That(calls.ToArray(), Is.EquivalentTo [| "A.txt"; "B.txt" |])

                        let acceptB = { FilePath = "B.txt"; Accepted = true; OverrideContentArtifactId = Option.None; SelectedVersion = Skippable.Skip }
                        let rejectA = { FilePath = "A.txt"; Accepted = false; OverrideContentArtifactId = Option.None; SelectedVersion = Skippable.Skip }

                        let reportId () =
                            match (repository.PromotionSetDocument.Activate().State |> Seq.last).Event with
                            | PromotionSetEventType.Blocked(_, Some id) -> id
                            | _ -> failwith "Missing blocked report."

                        let originalReport = reportId ()
                        let mutable initialId = "initial"

                        if useOverride && not viaHttp then
                            repository.AcceptReports <- false
                            let! refused = run "reject-no-report" (PromotionSetCommand.ResolveConflicts(stepId, initialId, [ rejectA; acceptB ]))
                            let _, originalReason = block "reject-no-report" refused
                            Assert.That(originalReason, Is.EqualTo below)
                            Assert.That(reportId (), Is.EqualTo originalReport)
                            Assert.That(calls, Is.Empty)
                            initialId <- "reject-no-report"
                            repository.AcceptReports <- true

                        let! review = run "review" (PromotionSetCommand.ResolveConflicts(stepId, initialId, [ rejectA; acceptB ]))

                        if viaHttp then
                            match fst review with
                            | Error error -> Assert.That(error.Error, Is.EqualTo(ProposalRejected(stepId, "A.txt").Message))
                            | Ok _ -> Assert.Fail("Expected the rejected proposal to remain blocked.")

                        let reviewedStep, rejection = block "review" review
                        Assert.That(reviewedStep, Is.EqualTo stepId)
                        Assert.That(rejection, Is.EqualTo(ProposalRejected(stepId, "A.txt")))
                        Assert.That(calls.ToArray(), Does.Not.Contain "A.txt")
                        Assert.That(rejection.Message, Does.Contain "A.txt")
                        Assert.That(rejection.Message, Does.Contain("reject").IgnoreCase)
                        let rejectionId = reportId ()
                        let rejectionRecord = repository.Report rejectionId
                        Assert.That(rejectionRecord, Does.Contain(string originalReport))

                        let decisions =
                            (Grace.Shared.Utilities.deserialize<{| manualDecisions: {| filePath: string; accepted: bool |} list |}> rejectionRecord)
                                .manualDecisions

                        Assert.That(decisions |> List.map (fun d -> d.filePath, d.accepted), Is.EquivalentTo [ ("A.txt", false); ("B.txt", true) ])

                        let overrideText = "reviewer's A\n"

                        let! completed =
                            task {
                                if useOverride then
                                    let replaceA =
                                        { rejectA with
                                            Accepted = true
                                            OverrideContentArtifactId = Some(repository.SupplyOverride(Encoding.UTF8.GetBytes overrideText))
                                        }

                                    if viaHttp then
                                        return! run "override" (PromotionSetCommand.ResolveConflicts(stepId, "review", [ replaceA; acceptB ]))
                                    else
                                        let decisions = [ replaceA; acceptB; { rejectA with FilePath = null } ]
                                        repository.AcceptReports <- false
                                        let! refused = run "override-no-report" (PromotionSetCommand.ResolveConflicts(stepId, "review", decisions))
                                        let _, priorReason = block "override-no-report" refused
                                        Assert.That(priorReason, Is.EqualTo rejection)
                                        Assert.That(reportId (), Is.EqualTo rejectionId)
                                        Assert.That(calls, Is.Empty)
                                        repository.AcceptReports <- true
                                        return! run "override" (PromotionSetCommand.ResolveConflicts(stepId, "override-no-report", decisions))
                                else
                                    let plain = PromotionSetCommand.RecomputeStepsIfStale Option.None
                                    let! retry = run "plain" plain
                                    let _, retryReason = block "plain" retry
                                    Assert.That(retryReason, Is.EqualTo below)
                                    Assert.That(calls.ToArray(), Is.EquivalentTo [| "A.txt"; "B.txt" |])
                                    scoreB <- 0.95
                                    return! run "automatic" plain
                            }

                        let answer, current = completed
                        Assert.That(Result.isOk answer, Is.True, $"%A{answer}")
                        Assert.That(current.Status, Is.EqualTo PromotionSetStatus.Ready)
                        let step = List.exactlyOne current.Steps

                        if useOverride then
                            Assert.That(repository.Report step.ConflictSummaryArtifactId.Value, Does.Contain(string rejectionId))
                            Assert.That(calls.ToArray(), Is.Empty)

                            let file =
                                (repository.Saved step.AppliedDirectoryVersionId).Files
                                |> Seq.find (fun f -> f.RelativePath = "A.txt")

                            Assert.That(repository.ReadTextBytes file, Is.EqualTo(Encoding.UTF8.GetBytes overrideText))

                        let expectedA = if useOverride then overrideText else "resolved main A incoming A"
                        let expected = Map.ofList [ "A.txt", expectedA; "B.txt", "resolved main B incoming B" ]
                        Assert.That(repository.SavedFiles step.AppliedDirectoryVersionId, Is.EqualTo(repository.ExpectedFiles expected))
                    }
                    :> Task)
        }
