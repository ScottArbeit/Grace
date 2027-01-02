namespace Grace.Server.Tests

open Azure.Core.Pipeline
open Azure.Storage.Blobs
open Giraffe
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Actors.PromotionSet
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.PromotionSet
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Security.Claims
open System.Text
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks

/// Stores block blobs in memory for the Azure Blob SDK, so the production code that saves and reads recursive listings
/// runs without a network. Unlike `InMemoryBlobHandler`, it keeps each blob's bytes, so a saved listing can be read back.
type InMemoryBlobContentHandler() =
    inherit HttpMessageHandler()

    let blobs = ConcurrentDictionary<string, byte array>()
    let stagedBlocks = ConcurrentDictionary<string * string, byte array>()

    /// The value of one query parameter, or an empty string.
    let queryValue (request: HttpRequestMessage) name =
        System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query).Get(name: string)
        |> Option.ofObj
        |> Option.defaultValue String.Empty

    /// The byte range a read asks for, as the Blob SDK or HTTP header names it.
    let requestedRange (request: HttpRequestMessage) length =
        let header =
            [ "x-ms-range"; "Range" ]
            |> List.tryPick (fun name ->
                match request.Headers.TryGetValues name with
                | true, values -> Some(Seq.head values)
                | _ -> Option.None)

        match header with
        | Some range ->
            let bounds = range.Substring("bytes=".Length).Split '-'
            let first = int bounds[0]

            let last =
                if String.IsNullOrEmpty bounds[1] then
                    length - 1
                else
                    min (length - 1) (int bounds[1])

            Some(first, last)
        | Option.None -> Option.None

    /// Whether a request's blob tags follow the limits in Azure's documentation: at most 10 tags, keys of 1 to 128
    /// characters, values of 0 to 256, and only ASCII letters, digits, spaces and + - . / : = _ in either.
    let tagsAreValid (request: HttpRequestMessage) =
        let allowed (text: string) =
            text
            |> Seq.forall (fun character -> Char.IsAsciiLetterOrDigit character || " +-./:=_".Contains character)

        match request.Headers.TryGetValues "x-ms-tags" with
        | true, values ->
            let tags = Web.HttpUtility.ParseQueryString(Seq.head values)

            tags.Count <= 10
            && tags.AllKeys
               |> Seq.forall (fun key ->
                   key.Length >= 1
                   && key.Length <= 128
                   && allowed key
                   && tags[key].Length <= 256
                   && allowed tags[key])
        | _ -> true

    /// Every request, as its method and `comp` parameter, in order of arrival.
    member val Requests = ConcurrentQueue<string>()

    /// Response bytes and streams for successful GETs.
    member val Downloads = ConcurrentQueue<int * Stream>()

    /// Fault injected into listing reads until the next recovery.
    member val ReadFault = "" with get, set

    /// Each blob whose reads, including the check that it exists, answer 503.
    member val FailingReads = ConcurrentDictionary<string, unit>()

    /// Each blob whose content can't be stored: a request that carries bytes for it answers 503.
    member val FailingWrites = ConcurrentDictionary<string, unit>()

    /// The stored length of a blob, or `None` when no blob is stored.
    member _.StoredLength path =
        match blobs.TryGetValue path with
        | true, content -> Some content.Length
        | _ -> Option.None

    /// Answers one Blob request.
    member private this.Answer(request: HttpRequestMessage) =
        let path = request.RequestUri.AbsolutePath
        let comp = queryValue request "comp"
        this.Requests.Enqueue($"{request.Method} {comp}".TrimEnd())

        let body =
            if isNull request.Content then
                Array.empty
            else
                request.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()

        let respond (status: HttpStatusCode) (errorCode: string option) (content: byte array) =
            let response = new HttpResponseMessage(status, RequestMessage = request)

            if request.Method = HttpMethod.Get && response.IsSuccessStatusCode then
                let stream =
                    match this.ReadFault with
                    | "invalid" -> new MemoryStream([| 0xc1uy |])
                    | "interrupted" ->
                        { new MemoryStream(content) with
                            override _.CanSeek = false

                            override this.Read(buffer, offset, count) =
                                if this.Position = 0L then
                                    base.Read(buffer, offset, min 1 count)
                                else
                                    raise (Azure.RequestFailedException(404, "lost during read", "BlobNotFound", null))

                            override this.ReadAsync(buffer, offset, count, _) = Task.FromResult(this.Read(buffer, offset, count))

                            override this.ReadAsync(buffer: Memory<byte>, ct) =
                                if this.Position = 0L then
                                    base.ReadAsync(buffer.Slice(0, 1), ct)
                                else
                                    ValueTask.FromException<int>(Azure.RequestFailedException(404, "lost during read", "BlobNotFound", null))
                        }
                    | _ -> new MemoryStream(content)

                this.Downloads.Enqueue((content.Length, stream))
                response.Content <- new StreamContent(stream)
            else
                response.Content <- new ByteArrayContent(content)

            response.Headers.ETag <- Headers.EntityTagHeaderValue "\"1\""
            response.Content.Headers.LastModified <- Nullable DateTimeOffset.UnixEpoch
            // The Blob SDK sizes its reads from this header, and HttpContent omits it until it is set or read.
            response.Content.Headers.ContentLength <- Nullable(if this.ReadFault = "invalid" then 1L else int64 content.Length)

            errorCode
            |> Option.iter (fun code -> response.Headers.Add("x-ms-error-code", code))

            response

        let busy () = respond HttpStatusCode.ServiceUnavailable (Some "ServerBusy") Array.empty

        if request.Method = HttpMethod.Put then
            if body.Length > 0 && this.FailingWrites.ContainsKey path then
                busy ()
            elif not (tagsAreValid request) then
                respond HttpStatusCode.BadRequest Option.None Array.empty
            else
                match comp with
                | "block" -> stagedBlocks[(path, queryValue request "blockid")] <- body
                | "blocklist" ->
                    let blockIds = System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(body).TrimStart('\uFEFF')).Root.Elements()

                    blobs[path] <-
                        blockIds
                        |> Seq.map (fun blockId -> stagedBlocks[(path, blockId.Value)])
                        |> Array.concat
                | _ -> blobs[path] <- body

                respond HttpStatusCode.Created Option.None Array.empty
        elif this.ReadFault = "container" then
            respond HttpStatusCode.NotFound (Some "ContainerNotFound") Array.empty
        elif this.ReadFault = "unknown" then
            respond HttpStatusCode.NotFound Option.None Array.empty
        elif this.ReadFault = "denied" then
            respond HttpStatusCode.Forbidden (Some "AuthorizationFailure") Array.empty
        elif this.ReadFault = "timeout" then
            raise (TimeoutException())
        elif this.ReadFault = "cancelled" then
            raise (OperationCanceledException())
        elif this.FailingReads.ContainsKey path then
            busy ()
        else
            match blobs.TryGetValue path with
            | false, _ -> respond HttpStatusCode.NotFound (Some "BlobNotFound") Array.empty
            | true, content when request.Method = HttpMethod.Head -> respond HttpStatusCode.OK Option.None content
            | true, content ->
                match requestedRange request content.Length with
                | Option.None -> respond HttpStatusCode.OK Option.None content
                | Some(first, last) ->
                    let response = respond HttpStatusCode.PartialContent Option.None content[first..last]
                    response.Content.Headers.ContentRange <- Headers.ContentRangeHeaderValue(int64 first, int64 last, int64 content.Length)
                    response

    override this.Send(request, _) = this.Answer request
    override this.SendAsync(request, _) = Task.FromResult(this.Answer request)

/// One Repository whose DirectoryVersions are real grains over stored events, with a receiving Branch and a PromotionSet
/// that is ready to apply. A test can make any DirectoryVersion's reads, or any saved listing's reads or writes, fail.
///
/// Simulated: grain storage, Blob responses, grain turns, and the Branch, Repository, Reference, Reminder and Queue
/// grains. A new DirectoryVersion is stored as its Created event without the checks that need uploaded file content.
type IncompleteTreeFixture() =
    let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let promotionSetId, branchId = Guid.NewGuid(), Guid.NewGuid()

    let repository =
        { RepositoryDto.Default with
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            StorageAccountName = "incomplete-tree-test"
        }

    let documents = ConcurrentDictionary<DirectoryVersionId, StoredGrainDocument<List<DirectoryVersionEvent>>>()
    let activations = ConcurrentDictionary<DirectoryVersionId, Lazy<IDirectoryVersionActor>>()
    let references = ConcurrentDictionary<ReferenceId, ReferenceDto>()
    let failingDirectoryVersions = ConcurrentDictionary<DirectoryVersionId, unit>()
    let failReminders = ref false
    let reminders = ConcurrentQueue<unit>()
    let grainCalls = ConcurrentQueue<string>()
    let createdDirectoryVersions = ConcurrentQueue<DirectoryVersionId>()
    let createdReferences = ConcurrentQueue<ReferenceDto>()
    let branchCommands = ConcurrentQueue<BranchCommand>()
    let turns = ConcurrentDictionary<string, SimulatedGrainTurns>()
    let factory = ref Unchecked.defaultof<IGrainFactory>

    let directoryVersionDocument directoryVersionId =
        documents.GetOrAdd(
            directoryVersionId,
            fun _ ->
                StoredGrainDocument<List<DirectoryVersionEvent>>(
                    (fun events -> box (List<DirectoryVersionEvent>(events))),
                    (fun stored -> List<DirectoryVersionEvent>(unbox<List<DirectoryVersionEvent>> stored)),
                    (fun () -> List<DirectoryVersionEvent>())
                )
        )

    /// Stores a DirectoryVersion as its Created event.
    let store (directoryVersion: DirectoryVersion) =
        let created: DirectoryVersionEvent = { Event = DirectoryVersionEventType.Created directoryVersion; Metadata = EventMetadata.New "create" "alice" }
        (directoryVersionDocument directoryVersion.DirectoryVersionId).Document <- Some(box (List<DirectoryVersionEvent>([ created ])))

        activations.TryRemove directoryVersion.DirectoryVersionId |> ignore

    /// Each DirectoryVersion's hashes are a number, so equal hashes always mean the same stored directory.
    let mutable directoryCount = 0

    /// Stores a directory of one-byte text files, given as a path and the digit its hashes repeat, and returns its id.
    let directory (path: string) (files: (string * string) list) (children: DirectoryVersionId list) =
        directoryCount <- directoryCount + 1
        let hash = directoryCount.ToString("x64")

        let fileVersions =
            files
            |> List.map (fun (path, digit) ->
                let hash = String.replicate 64 digit
                FileVersion.CreateWithHashes (RelativePath path) (Sha256Hash hash) (Blake3Hash hash) String.Empty false 1L)

        let directoryVersion =
            DirectoryVersion.CreateWithHashes
                (Guid.NewGuid())
                ownerId
                organizationId
                repositoryId
                (RelativePath path)
                (Sha256Hash hash)
                (Blake3Hash hash)
                (List<DirectoryVersionId> children)
                (List<FileVersion> fileVersions)
                (int64 files.Length)

        store directoryVersion
        directoryVersion.DirectoryVersionId

    let root = string Constants.RootDirectoryPath

    // The tree the submitter started from.
    let baseDeep = directory "src/deep" [ "src/deep/c.txt", "3"; "src/deep/d.txt", "4" ] []

    let baseSource = directory "src" [ "src/a.txt", "1"; "src/b.txt", "2" ] [ baseDeep ]
    let baseDocs = directory "docs" [ "docs/old.txt", "5" ] []
    let baseRoot = directory root [ "shared.txt", "6" ] [ baseSource; baseDocs ]

    // The receiving Branch has since added main.txt and docs/new.txt.
    let mainDocs = directory "docs" [ "docs/new.txt", "7"; "docs/old.txt", "5" ] []

    let mainRoot = directory root [ "main.txt", "8"; "shared.txt", "6" ] [ baseSource; mainDocs ]

    // The submitter changed src/a.txt and src/deep/d.txt, added input.txt, and really deleted docs/old.txt.
    let inputDeep = directory "src/deep" [ "src/deep/c.txt", "3"; "src/deep/d.txt", "b" ] []

    let inputSource = directory "src" [ "src/a.txt", "a"; "src/b.txt", "2" ] [ inputDeep ]
    let inputRoot = directory root [ "input.txt", "9"; "shared.txt", "6" ] [ inputSource ]

    let promotion links directoryVersionId onBranch =
        let referenceDto =
            { ReferenceDto.Default with
                ReferenceId = Guid.NewGuid()
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = onBranch
                DirectoryId = directoryVersionId
                ReferenceType = ReferenceType.Promotion
                Links = links
            }

        references[referenceDto.ReferenceId] <- referenceDto
        referenceDto

    let basePromotion = promotion [] baseRoot branchId
    let mainPromotion = promotion [] mainRoot branchId

    let inputPromotion = promotion [ ReferenceLinkType.BasedOn basePromotion.ReferenceId ] inputRoot (Guid.NewGuid())

    // A second submitter, who started from the same tree, only added tools/build.txt.
    let secondInputTools = directory "tools" [ "tools/build.txt", "c" ] []

    let secondInputRoot = directory root [ "shared.txt", "6" ] [ baseSource; baseDocs; secondInputTools ]

    let secondInputPromotion = promotion [ ReferenceLinkType.BasedOn basePromotion.ReferenceId ] secondInputRoot (Guid.NewGuid())

    let branch =
        { BranchDto.Default with
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            BranchName = BranchName "main"
            BasedOn = mainPromotion
            SaveEnabled = true
        }

    let noRelationships =
        ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore>(fun methodInfo _ -> failwith $"Unexpected relationship call {methodInfo.Name}.")

    /// The real grain for one DirectoryVersion, activated from its stored events and kept until those are replaced.
    let activation directoryVersionId =
        activations
            .GetOrAdd(
                directoryVersionId,
                fun _ ->
                    lazy
                        (let grain =
                            Grace.Actors.DirectoryVersion.DirectoryVersionActor((directoryVersionDocument directoryVersionId).Activate(), noRelationships)

                         let grainId = GrainId.Create(GrainType.Create "directoryversion", GrainIdKeyExtensions.CreateGuidKey directoryVersionId)
                         ActorTestHarness.attachGrain grain grainId factory.Value ignore

                         (grain.OnActivateAsync CancellationToken.None).GetAwaiter().GetResult()

                         grain :> IDirectoryVersionActor)
            )
            .Value

    /// Passes a DirectoryVersion's calls to its real grain, unless its reads are failing.
    let directoryVersionGrain directoryVersionId =
        ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun methodInfo arguments ->
            grainCalls.Enqueue methodInfo.Name

            if failingDirectoryVersions.ContainsKey directoryVersionId then
                raise (TimeoutException "Simulated: this DirectoryVersion's storage read timed out.")

            match methodInfo.Name, arguments with
            | "Handle", [| :? DirectoryVersionCommand as command; _ |] when command.IsCreate ->
                match command with
                | DirectoryVersionCommand.Create(directoryVersion, _) ->
                    store directoryVersion
                    createdDirectoryVersions.Enqueue directoryVersionId
                    box (Task.FromResult(Ok(GraceReturnValue.Create "Created." "create"): GraceResult<string>))
                | other -> failwith $"Unexpected DirectoryVersion command {other}."
            | _ ->
                try
                    methodInfo.Invoke(activation directoryVersionId, arguments)
                with :? Reflection.TargetInvocationException as ex when not (isNull ex.InnerException) ->
                    raise ex.InnerException)

    // The receiving Branch calls back into the activation that is waiting for publication.
    let mutable activePromotionSet = Unchecked.defaultof<IPromotionSetActor>

    let branchGrain =
        ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo arguments ->
            match methodInfo.Name with
            | "Exists" -> box (Task.FromResult true)
            | "Get" -> box (Task.FromResult branch)
            | "GetLatestPromotion" -> box (Task.FromResult ReferenceDto.Default)
            | "PublishPromotionSet" when unbox<PromotionSetId> arguments[0] = promotionSetId ->
                let attempt = unbox<Guid> arguments[1]
                let terminal = unbox<ReferenceDto> arguments[4]
                box (activePromotionSet.CommitApplied(attempt, terminal.ReferenceId))
            | "MarkForRecompute" -> box Task.CompletedTask
            | "HandleWithDirectoryPermissions" ->
                branchCommands.Enqueue(arguments[0] :?> BranchCommand)
                box (Task.FromResult(Ok(GraceReturnValue.Create "saved" "save"): GraceResult<string>))
            | name -> failwith $"Unexpected Branch call {name}.")

    let repositoryGrain =
        ActorTestHarness.dispatchProxy<IRepositoryActor>(fun methodInfo _ ->
            match methodInfo.Name with
            | "Exists" -> box (Task.FromResult true)
            | "Get" -> box (Task.FromResult repository)
            | name -> failwith $"Unexpected Repository call {name}.")

    let referenceGrain referenceId =
        ActorTestHarness.dispatchProxy<IReferenceActor>(fun methodInfo arguments ->
            match methodInfo.Name with
            | "Get" -> box (Task.FromResult references[referenceId])
            | "Handle" ->
                match unbox<ReferenceCommand> arguments[0] with
                | ReferenceCommand.Create(id, _, _, _, onBranch, directoryVersionId, _, _, referenceType, _, links, _) ->
                    let created =
                        { ReferenceDto.Default with
                            ReferenceId = id
                            BranchId = onBranch
                            DirectoryId = directoryVersionId
                            ReferenceType = referenceType
                            Links = links
                        }

                    createdReferences.Enqueue created
                    box (Task.FromResult(Ok(GraceReturnValue.Create created "create"): GraceResult<ReferenceDto>))
                | other -> failwith $"Unexpected Reference command {other}."
            | name -> failwith $"Unexpected Reference call {name}.")

    let reminderGrain =
        ActorTestHarness.dispatchProxy<IReminderActor>(fun methodInfo _ ->
            match methodInfo.Name with
            | "Create" when failReminders.Value -> raise (TimeoutException "Simulated: the Reminder could not be saved.")
            | "Create" ->
                reminders.Enqueue()
                box Task.CompletedTask
            | name -> failwith $"Unexpected Reminder call {name}.")

    let queueGrain =
        ActorTestHarness.dispatchProxy<IPromotionQueueActor>(fun methodInfo _ ->
            match methodInfo.Name with
            | "Exists" -> box (Task.FromResult false)
            | name -> failwith $"Unexpected Queue call {name}.")

    /// The caller administers the Repository, so no answer here depends on what the caller may read.
    let accessControlGrain =
        ActorTestHarness.dispatchProxy<IAccessControlActor>(fun _ _ ->
            box (
                Task.FromResult
                    [
                        {
                            Principal = { PrincipalType = PrincipalType.User; PrincipalId = "alice" }
                            Scope = Scope.Repository(ownerId, organizationId, repositoryId)
                            RoleId = "RepositoryAdmin"
                            Source = "test"
                            SourceDetail = Option.None
                            CreatedAt = Utilities.getCurrentInstant ()
                        }
                    ]
            ))

    let repositoryPermissionGrain = ActorTestHarness.dispatchProxy<IRepositoryPermissionActor>(fun _ _ -> box (Task.FromResult List.empty<PathPermission>))

    let libraryGrain =
        ActorTestHarness.dispatchProxy<IRepositoryLibraryActor>(fun methodInfo _ ->
            match methodInfo.Name with
            | "GetAnchoredCatalog" ->
                let catalog: Grace.Types.Library.LibraryCatalogDto =
                    {
                        RepositoryId = repositoryId
                        Version = repositoryId
                        Libraries = Array.empty
                        CreatedAt = Utilities.getCurrentInstant ()
                        CreatedBy = "alice"
                        PreviousVersion = Option.None
                    }

                let anchored: Grace.Types.Library.LibraryAnchoredCatalogDto =
                    { Catalog = catalog; Anchor = { CommittedCursor = 0L; CatalogVersion = repositoryId } }

                box (Task.FromResult anchored)
            | name -> failwith $"Unexpected Library call {name}.")

    /// Gives a grain its identity and its own turns.
    let gated (grainInterface: Type) (key: obj) =
        let name = $"{grainInterface.Name}/{key}"

        turns.GetOrAdd(name, (fun name -> SimulatedGrainTurns(name, TimeSpan.FromSeconds 10.0))), GrainId.Create(grainInterface.Name, string key)

    do
        factory.Value <-
            ActorTestHarness.grainFactory (fun grainInterface key ->
                let turns, grainId = gated grainInterface key

                if grainInterface = typeof<IDirectoryVersionActor> then
                    box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns grainId (directoryVersionGrain (unbox<Guid> key)))
                elif grainInterface = typeof<IBranchActor> then
                    box (ActorTestHarness.turnGated<IFirstBlockedBranchActor> turns grainId branchGrain)
                elif grainInterface = typeof<IRepositoryActor> then
                    box (ActorTestHarness.turnGated<IFirstBlockedRepositoryActor> turns grainId repositoryGrain)
                elif grainInterface = typeof<IReferenceActor> then
                    box (ActorTestHarness.turnGated<IFirstBlockedReferenceActor> turns grainId (referenceGrain (unbox<Guid> key)))
                elif grainInterface = typeof<IReminderActor> then
                    box (ActorTestHarness.turnGated<IGatedReminderActor> turns grainId reminderGrain)
                elif grainInterface = typeof<IPromotionQueueActor> then
                    box (ActorTestHarness.turnGated<IGatedQueueActor> turns grainId queueGrain)
                elif grainInterface = typeof<IAccessControlActor> then
                    box (ActorTestHarness.turnGated<IGatedAccessControlActor> turns grainId accessControlGrain)
                elif grainInterface = typeof<IRepositoryPermissionActor> then
                    box (ActorTestHarness.turnGated<IGatedRepositoryPermissionActor> turns grainId repositoryPermissionGrain)
                elif grainInterface = typeof<IRepositoryLibraryActor> then
                    box libraryGrain
                else
                    failwith $"Unexpected grain {grainInterface.Name}.")

    let document =
        StoredGrainDocument<ResizeArray<StoredPromotionSetEvent>>(
            (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
            (fun json -> ActorTestHarness.fromCosmosGrainDocument (unbox<string> json)),
            (fun () -> ResizeArray())
        )

    /// Stores a new PromotionSet with one step for each submitted Promotion, in order.
    let submit (inputs: ReferenceDto list) =
        let events =
            [
                PromotionSetEventType.Created(
                    promotionSetId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    ResourceVisibility.Public,
                    ResourceOwnership.RepositoryOwned,
                    Option.None
                )
                PromotionSetEventType.InputPromotionsUpdated(
                    inputs
                    |> List.map (fun input -> { BranchId = input.BranchId; ReferenceId = input.ReferenceId; DirectoryVersionId = input.DirectoryId })
                )
            ]
            |> List.mapi (fun index event ->
                ({ Event = event; Metadata = EventMetadata.New $"setup-{index}" "alice"; RecomputeIdentity = Skippable.Skip; BlockedDetails = Skippable.Skip }
                : StoredPromotionSetEvent))

        document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (ResizeArray events)))

    do submit [ inputPromotion ]

    let services =
        let approvalPolicies =
            { new Grace.Actors.IApprovalPolicySnapshotResolver with
                member _.GetCurrentApprovalPoliciesForPromotionApply(_, _, _, _, _) = Task.FromResult([]: PromotionSetApprovalPolicySnapshot list)
            }

        let evaluator =
            { new IGracePermissionEvaluator with
                member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route check."
                member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected caller visibility check."
                member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected assignment read."
                member _.CheckAsync(_, _, _, _) = Task.FromResult(Decided(Allowed "The caller administers this Repository."))
            }

        ServiceCollection()
            .AddGiraffe()
            .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
            .AddSingleton<IGracePermissionEvaluator>(evaluator)
            .AddSingleton<Grace.Actors.IApprovalPolicySnapshotResolver>(approvalPolicies)
            .BuildServiceProvider()

    /// The Blob storage that holds saved recursive listings.
    member val Blobs = new InMemoryBlobContentHandler()

    /// The Repository every request names.
    member _.RepositoryId = repositoryId

    /// The receiving Branch.
    member _.BranchId = branchId

    /// The submitted tree's root.
    member _.InputRoot = inputRoot

    /// The submitted tree's `src` directory.
    member _.InputSource = inputSource

    /// The grandchild of the submitted root.
    member _.InputDeep = inputDeep

    /// The Reference at the submitted tree's root.
    member _.InputReferenceId = inputPromotion.ReferenceId

    /// How many files the submitted tree holds. Every file is one byte.
    member _.InputFileCount = 6

    /// How many directories the submitted tree holds.
    member _.InputDirectoryCount = 3

    /// Replaces the PromotionSet with one that has two steps: the submitted tree, then the second submitter's.
    member _.SubmitTwoSteps() = submit [ inputPromotion; secondInputPromotion ]

    /// Stores a directory of one-byte text files and returns its id.
    member _.StoreDirectory(path, files, children) = directory path files children

    /// The names of the DirectoryVersion calls made so far.
    member _.GrainCalls = grainCalls

    /// The DirectoryVersions created since the start.
    member _.CreatedDirectoryVersions = createdDirectoryVersions.ToArray()

    /// The References created since the start.
    member _.CreatedReferences = createdReferences.ToArray()

    /// The commands the Branch received.
    member _.BranchCommands = branchCommands.ToArray()

    /// The events stored for one DirectoryVersion.
    member _.StoredEvents directoryVersionId =
        (directoryVersionDocument directoryVersionId).Activate().State
        |> Seq.map (fun item -> item.Event)
        |> Seq.toList

    /// Where a DirectoryVersion's recursive listing is saved.
    member _.ListingPath(directoryVersionId: DirectoryVersionId) = $"/{repositoryId}/{directoryVersionId}.msgpack"

    /// Number of successful Reminder creations.
    member _.Reminders = reminders.Count

    /// Forces a new traversal even when the listing is already stored.
    member _.Regenerate() = (factory.Value.GetGrain<IDirectoryVersionActor>(inputRoot: Guid)).GetRecursiveDirectoryVersions true "force"

    /// Reads one DirectoryVersion's recursive listing, as a caller of its grain does.
    member _.ReadListing directoryVersionId =
        (factory.Value.GetGrain<IDirectoryVersionActor>(directoryVersionId: Guid)).GetRecursiveDirectoryVersions false "warm"

    /// Makes one read or write fail, by name, until `Recover`.
    member this.Break(fault: string) =
        match fault with
        | "submitted child" -> failingDirectoryVersions[inputSource] <- ()
        | "submitted grandchild" -> failingDirectoryVersions[inputDeep] <- ()
        | "receiving child" -> failingDirectoryVersions[mainDocs] <- ()
        | "base child" -> failingDirectoryVersions[baseDocs] <- ()
        | "second submitted child" -> failingDirectoryVersions[secondInputTools] <- ()
        | "cleanup Reminder" -> failReminders.Value <- true
        | "saved listing read" -> this.Blobs.FailingReads[this.ListingPath inputRoot] <- ()
        | "new listing write" -> this.Blobs.FailingWrites[this.ListingPath inputRoot] <- ()
        | other -> failwith $"Unknown fault {other}."

    /// Every read and write works again.
    member this.Recover() =
        failingDirectoryVersions.Clear()
        failReminders.Value <- false
        this.Blobs.ReadFault <- ""
        this.Blobs.FailingReads.Clear()
        this.Blobs.FailingWrites.Clear()

    /// Removes a DirectoryVersion's stored state, so it truly doesn't exist.
    member _.Remove directoryVersionId =
        (directoryVersionDocument directoryVersionId).Document <- Option.None
        activations.TryRemove directoryVersionId |> ignore

    /// Every file under a stored root, with the digit its hashes repeat.
    member this.Files directoryVersionId =
        let rec collect directoryVersionId =
            this.StoredEvents directoryVersionId
            |> List.choose (fun event ->
                match event with
                | DirectoryVersionEventType.Created directoryVersion -> Some directoryVersion
                | _ -> Option.None)
            |> List.collect (fun directoryVersion ->
                [
                    for file in directoryVersion.Files do
                        string file.RelativePath, (string file.Sha256Hash).Substring(0, 1)

                    for child in directoryVersion.Directories do
                        yield! collect child
                ])

        collect directoryVersionId |> List.sort

    /// Starts an activation of the real PromotionSet grain from its stored events, as a restart does.
    member _.ActivatePromotionSet() =
        task {
            let grain = Grace.Actors.PromotionSet.PromotionSetActor(document.Activate())
            ActorTestHarness.attachGrain grain (GrainId.Create("promotionset", string promotionSetId)) factory.Value ignore
            do! grain.OnActivateAsync CancellationToken.None
            activePromotionSet <- grain
            return grain :> IPromotionSetActor
        }

    /// Sends one POST body to a route's real handler and returns its status code and body.
    member _.Send (handler: HttpHandler) (parameters: obj) =
        task {
            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Json.JsonSerializer.SerializeToUtf8Bytes(parameters, Constants.JsonSerializerOptions))
            context.Response.Body <- new MemoryStream()
            context.Items[Constants.CorrelationId] <- "incomplete-tree"

            context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim(PrincipalMapper.GraceUserIdClaim, "alice") ], "test"))

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            // The submitted tree has a visible Reference, so the route's visibility check always passes.
            Grace.Server.DirectoryVersion.bindRequestReachability
                context
                repositoryId
                {
                    CallerUserId = Some(UserId "alice")
                    ReadParents = fun _ -> Task.FromResult Array.empty
                    ScanReferences = fun _ _ visit -> visit [| inputPromotion |]
                    HasRepositoryAdministration = fun () -> Task.FromResult true
                    BranchScopeCandidates = fun () -> Task.FromResult Set.empty
                    ConfirmPath = fun _ -> Task.FromResult true
                }
                (Grace.Actors.Services.DirectoryVersionReachabilityWork())
            |> ignore

            let! answer = EntityNotFoundAnswers.run handler context
            return answer.Status, answer.Body
        }

    /// Runs `body` with Grace's process-wide actor and storage settings pointed at this fixture, then restores them.
    member this.Run(body: unit -> Task) =
        let options = BlobClientOptions(Transport = new HttpClientTransport(this.Blobs))
        options.Retry.MaxRetries <- 0
        let containerKey = $"Con:{repository.StorageAccountName}-{repositoryId}"

        ActorTestHarness.withActorContext factory.Value (fun () ->
            task {
                let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                let previousContainer = Grace.Actors.Context.cosmosContainer
                let previousServices = Grace.Actors.Context.hostServiceProvider
                let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory

                try
                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                    // No query finds anything: main comes from the Branch's BasedOn, and no validation is required.
                    Grace.Actors.Context.setCosmosContainer (RecordingReferenceContainer(fun _ _ -> [ Array.empty ]))
                    Grace.Actors.Context.setHostServiceProvider services
                    Grace.Server.ApplicationContext.loggerFactory <- NullLoggerFactory.Instance
                    Utilities.memoryCache.CreateRepositoryIdEntry ownerId organizationId repositoryId Constants.MemoryCache.Exists

                    Utilities.memoryCache.Set(containerKey, BlobContainerClient(Uri $"http://blobs.invalid/{repositoryId}", options))
                    |> ignore

                    do! body ()
                finally
                    Utilities.memoryCache.Remove containerKey
                    Grace.Actors.Context.setActorStateStorageProvider previousProvider
                    Grace.Actors.Context.setCosmosContainer previousContainer
                    Grace.Actors.Context.setHostServiceProvider previousServices
                    Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
            })

/// Issue #1679: a recursive DirectoryVersion read that can't be completed must fail, so that no caller takes a short list
/// for the whole tree. A child that truly doesn't exist stays a different answer: its parent is read, and the child is
/// named as missing.
///
/// These run the real DirectoryVersion and PromotionSet grains, the real route handlers and the Blob SDK over
/// `IncompleteTreeFixture`. They don't cover a running server or the Orleans runtime.
[<NonParallelizable>]
type IncompleteTreeTests() =

    /// The parameters of a Branch route that reads the tree at one Reference.
    let listContents (fixture: IncompleteTreeFixture) =
        Branch.ListContentsParameters(
            RepositoryId = string fixture.RepositoryId,
            BranchId = string fixture.BranchId,
            ReferenceId = string fixture.InputReferenceId,
            CorrelationId = "incomplete-tree"
        )

    /// Asks the real route for the submitted tree's recursive listing.
    let listDirectories (fixture: IncompleteTreeFixture) =
        fixture.Send
            Grace.Server.DirectoryVersion.GetDirectoryVersionsRecursive
            (DirectoryVersion.GetParameters(
                RepositoryId = string fixture.RepositoryId,
                DirectoryVersionId = string fixture.InputRoot,
                CorrelationId = "incomplete-tree"
            ))

    /// How many directories a successful listing answer carries.
    let directoriesIn (body: string) =
        use document = Json.JsonDocument.Parse body

        document.RootElement.GetProperty("ReturnValue").GetArrayLength()

    /// What an Apply answered, for messages.
    let describe (result: GraceResult<string>) =
        match result with
        | Ok value -> $"Ok: {value.ReturnValue}"
        | Error error -> $"Error: {error.Error}"

    /// The merged tree of the submitted Promotion: the receiving Branch's own files are kept, and docs/old.txt, which the
    /// submitter really deleted, is gone.
    let merged =
        [
            "docs/new.txt", "7"
            "input.txt", "9"
            "main.txt", "8"
            "shared.txt", "6"
            "src/a.txt", "a"
            "src/b.txt", "2"
            "src/deep/c.txt", "3"
            "src/deep/d.txt", "b"
        ]

    /// Checks that an Apply failed with the retry message, left its steps ComputeFailed, and created no Promotion.
    let assertRetryable (fixture: IncompleteTreeFixture) (failed: GraceResult<string>) (afterFailure: PromotionSetDto) =
        Assert.Multiple(fun () ->
            Assert.That(Result.isError failed, Is.True, "An Apply without a complete tree must report an error.")
            Assert.That(describe failed, Does.EndWith "could not be read completely. Try again.")
            Assert.That(afterFailure.StepsComputationStatus, Is.EqualTo StepsComputationStatus.ComputeFailed)
            Assert.That(fixture.CreatedReferences, Is.Empty, "No Promotion is created."))

    /// The number a successful answer carries.
    let numberIn (body: string) =
        use document = Json.JsonDocument.Parse body

        document.RootElement.GetProperty("ReturnValue").GetInt64()

    /// The DirectoryVersions an error answer names as missing.
    let missingIdsIn (body: string) =
        use document = Json.JsonDocument.Parse body

        document.RootElement.GetProperty("Properties").GetProperty("MissingDirectoryVersionIds").EnumerateArray()
        |> Seq.map (fun item -> item.GetGuid())
        |> Seq.toArray

    /// Applies a PromotionSet while one read needed for one of its three trees fails, then applies it again once
    /// storage works. The first Apply must fail and create nothing. The second must succeed with every file, including the
    /// receiving Branch's own, and without docs/old.txt, which the submitter really deleted.
    ///
    /// - "submitted child", "submitted grandchild", "receiving child", "base child": that directory can't be read.
    /// - "saved listing read": the submitted tree's saved listing can't be read.
    [<TestCase("submitted child")>]
    [<TestCase("submitted grandchild")>]
    [<TestCase("receiving child")>]
    [<TestCase("base child")>]
    [<TestCase("saved listing read")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFailsWithoutACompleteTreeAndSucceedsOnceReadsWork(fault: string) =
        let fixture = IncompleteTreeFixture()


        fixture.Run(fun () ->
            task {
                if fault = "saved listing read" then
                    let! saved = fixture.ReadListing fixture.InputRoot
                    Assert.That(saved.Value, Has.Length.EqualTo fixture.InputDirectoryCount)

                fixture.Break fault
                let! promotionSet = fixture.ActivatePromotionSet()
                let! failed = promotionSet.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "apply-while-failing" "alice")
                let! afterFailure = promotionSet.Get "read"
                let reported = if Result.isOk failed then "success" else "an error"
                TestContext.Out.WriteLine $"Fault: {fault}. Apply reported {reported}. {describe failed}"
                TestContext.Out.WriteLine $"PromotionSet: {afterFailure.Status}, steps {afterFailure.StepsComputationStatus}"

                TestContext.Out.WriteLine
                    $"Created: {fixture.CreatedDirectoryVersions.Length} DirectoryVersions, {fixture.CreatedReferences.Length} References"

                for step in afterFailure.Steps do
                    if step.AppliedDirectoryVersionId <> DirectoryVersionId.Empty then
                        let applied = fixture.Files step.AppliedDirectoryVersionId
                        TestContext.Out.WriteLine $"Applied files:    %A{applied}"
                        TestContext.Out.WriteLine $"Missing files:    %A{List.except applied merged}"
                        TestContext.Out.WriteLine $"Unexpected files: %A{List.except merged applied}"

                assertRetryable fixture failed afterFailure
                Assert.That(fixture.CreatedDirectoryVersions, Is.Empty, "No merged DirectoryVersion is created.")

                fixture.Recover()
                let! retried = promotionSet.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "apply-after-recovery" "alice")
                Assert.That(Result.isOk retried, Is.True, $"The retry answered {describe retried}")
                let promotion = Array.exactlyOne fixture.CreatedReferences
                Assert.That(fixture.Files promotion.DirectoryId, Is.EqualTo merged)
            })

    /// The first step of a PromotionSet computes, and then the second step's tree can't be read. No Promotion is created for
    /// either step. A new Apply, once reads work, creates both with every file. The first step may have saved merged
    /// DirectoryVersions before the failure. Nothing refers to them.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyCreatesNoPromotionWhenALaterStepCannotBeRead() =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                fixture.SubmitTwoSteps()
                fixture.Break "second submitted child"
                let! promotionSet = fixture.ActivatePromotionSet()
                let! failed = promotionSet.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "apply-while-failing" "alice")
                let! afterFailure = promotionSet.Get "read"
                TestContext.Out.WriteLine $"Apply answered {describe failed}"

                TestContext.Out.WriteLine
                    $"Steps {afterFailure.StepsComputationStatus}. Created: {fixture.CreatedDirectoryVersions.Length} DirectoryVersions, {fixture.CreatedReferences.Length} References"

                assertRetryable fixture failed afterFailure

                fixture.Recover()
                let! retried = promotionSet.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "apply-after-recovery" "alice")
                Assert.That(Result.isOk retried, Is.True, $"The retry answered {describe retried}")

                Assert.That(
                    fixture.CreatedReferences
                    |> Array.map (fun promotion -> fixture.Files promotion.DirectoryId),
                    Is.EqualTo [| merged; List.sort (("tools/build.txt", "c") :: merged) |]
                )
            })

    /// Every directory was read, but saving the new listing, or scheduling its cleanup, fails. The saved listing is only a
    /// cache, so Apply still succeeds with every file. A failed save leaves nothing behind, and a later read saves it.
    [<TestCase("new listing write", false)>]
    [<TestCase("cleanup Reminder", true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplySucceedsWhenANewListingCannotBeCached(fault: string, saved: bool) =
        let fixture = IncompleteTreeFixture()

        /// Whether the submitted tree's listing is saved.
        let isSaved () = (fixture.Blobs.StoredLength(fixture.ListingPath fixture.InputRoot)).IsSome

        fixture.Run(fun () ->
            task {
                fixture.Break fault
                let! promotionSet = fixture.ActivatePromotionSet()
                let! applied = promotionSet.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "apply-while-failing" "alice")
                TestContext.Out.WriteLine $"Fault: {fault}. Apply answered {describe applied}. Listing saved: {isSaved ()}"
                Assert.That(Result.isOk applied, Is.True, $"Apply answered {describe applied}")
                let promotion = Array.exactlyOne fixture.CreatedReferences
                Assert.That(fixture.Files promotion.DirectoryId, Is.EqualTo merged)
                Assert.That(isSaved (), Is.EqualTo saved)

                fixture.Recover()
                let! listing = fixture.ReadListing fixture.InputRoot
                Assert.That(listing.Value, Has.Length.EqualTo fixture.InputDirectoryCount)
                Assert.That(isSaved (), Is.True, "A later read saves the listing.")
            })

    /// Azure rejects a blob whose tags hold characters such as @, # or 日. A tree with such folders is still returned whole,
    /// and the listing of every level is saved.
    [<TestCase("node_modules", "node_modules/@types")>]
    [<TestCase("src", "src/C#")>]
    [<TestCase("docs", "docs/日本語")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AListingIsSavedWhateverItsFoldersAreCalled(parentPath: string, path: string) =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                let folder = fixture.StoreDirectory(path, [ $"{path}/a.txt", "1" ], [])
                let parent = fixture.StoreDirectory(parentPath, [], [ folder ])
                let root = fixture.StoreDirectory(string Constants.RootDirectoryPath, [], [ parent ])
                let! listing = fixture.ReadListing root

                let returned =
                    listing.Value
                    |> Array.map (fun item -> string item.DirectoryVersion.RelativePath)

                TestContext.Out.WriteLine $"Returned: %A{returned}"

                Assert.That(returned, Is.EquivalentTo [ string Constants.RootDirectoryPath; parentPath; path ])

                for directoryVersionId in [ root; parent; folder ] do
                    Assert.That((fixture.Blobs.StoredLength(fixture.ListingPath directoryVersionId)).IsSome, Is.True, "The listing is saved.")
            })

    /// A submitted tree names a directory that truly doesn't exist, so no read fails. Its files must not be treated as
    /// deleted: Apply fails and creates nothing, and the incomplete listing isn't saved.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFailsWhenASubmittedDirectoryDoesNotExist() =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                fixture.Remove fixture.InputSource
                let! promotionSet = fixture.ActivatePromotionSet()
                let! failed = promotionSet.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "apply-missing" "alice")
                let! afterFailure = promotionSet.Get "read"
                TestContext.Out.WriteLine $"Apply answered {describe failed}"

                Assert.Multiple(fun () ->
                    Assert.That(Result.isError failed, Is.True, "An Apply without a complete tree must report an error.")
                    Assert.That(afterFailure.StepsComputationStatus, Is.EqualTo StepsComputationStatus.ComputeFailed)

                    Assert.That((fixture.Blobs.StoredLength(fixture.ListingPath fixture.InputRoot)).IsNone, Is.True, "No incomplete listing is saved.")

                    Assert.That(fixture.CreatedDirectoryVersions, Is.Empty, "No merged DirectoryVersion is created.")
                    Assert.That(fixture.CreatedReferences, Is.Empty, "No Promotion is created."))
            })

    /// `/branch/getRecursiveSize` answers an error while a directory can't be read, or doesn't exist, and stores no size.
    /// Once the whole tree can be read it answers the whole size.
    [<TestCase("submitted child")>]
    [<TestCase("submitted grandchild")>]
    [<TestCase("missing directory")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecursiveSizeRouteAnswersAnErrorAndStoresNothingWithoutACompleteTree(fault: string) =
        let fixture = IncompleteTreeFixture()

        let storedSizes () =
            fixture.StoredEvents fixture.InputRoot
            |> List.choose (fun event ->
                match event with
                | DirectoryVersionEventType.RecursiveSizeSet size -> Some size
                | _ -> Option.None)

        fixture.Run(fun () ->
            task {
                if fault = "missing directory" then
                    fixture.Remove fixture.InputSource
                else
                    fixture.Break fault

                let! status, body = fixture.Send Grace.Server.Branch.GetRecursiveSize (listContents fixture)
                TestContext.Out.WriteLine $"Fault: {fault}. The route answered {status}: {body}"
                TestContext.Out.WriteLine $"Stored sizes: %A{storedSizes ()}"

                Assert.Multiple(fun () ->
                    Assert.That(status, Is.EqualTo 500)
                    Assert.That(storedSizes (), Is.Empty, "No size is stored."))

                if fault <> "missing directory" then
                    fixture.Recover()
                    let! status, body = fixture.Send Grace.Server.Branch.GetRecursiveSize (listContents fixture)
                    Assert.That(status, Is.EqualTo 200, body)
                    Assert.That(numberIn body, Is.EqualTo(int64 fixture.InputFileCount))
            })

    /// `/directory/getDirectoryVersionsRecursive` answers an error while a directory can't be read, and the whole tree once
    /// it can.
    [<TestCase("submitted child")>]
    [<TestCase("submitted grandchild")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecursiveListingRouteAnswersTheWholeTreeOrAnError(fault: string) =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                fixture.Break fault
                let! status, body = listDirectories fixture
                let returned = if status = 200 then string (directoriesIn body) else "none"
                TestContext.Out.WriteLine $"Fault: {fault}. The route answered {status} with {returned} of {fixture.InputDirectoryCount} directories."
                Assert.That(status, Is.EqualTo 500)

                fixture.Recover()
                let! status, body = listDirectories fixture
                Assert.That(status, Is.EqualTo 200, body)
                Assert.That(directoriesIn body, Is.EqualTo fixture.InputDirectoryCount)
            })

    /// Only an absent Blob at open permits regeneration. A later read can still serve the saved listing after a failure.
    [<TestCase("container"); TestCase("unknown"); TestCase("denied"); TestCase("timeout"); TestCase("cancelled"); TestCase("interrupted"); TestCase("invalid")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ListingFailuresDoNotRegenerate(fault: string) =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                let blobs = fixture.Blobs
                let! expected = fixture.ReadListing fixture.InputRoot
                Assert.That(expected.Value, Has.Length.EqualTo fixture.InputDirectoryCount)
                Assert.That(fixture.Reminders, Is.EqualTo fixture.InputDirectoryCount)
                blobs.Requests.Clear()
                blobs.ReadFault <- fault
                let! status, body = listDirectories fixture
                Assert.That(status, Is.EqualTo 500, body)
                Assert.That(blobs.Requests, Is.EqualTo [| "GET" |])
                Assert.That(fixture.Reminders, Is.EqualTo fixture.InputDirectoryCount)

                if fault = "interrupted" || fault = "invalid" then
                    Assert.That(blobs.Downloads.Count, Is.EqualTo 1)

                fixture.Recover()
                blobs.Requests.Clear()
                let! recovered = fixture.ReadListing fixture.InputRoot
                Assert.That(Utilities.serialize recovered.Value, Is.EqualTo(Utilities.serialize expected.Value))
                Assert.That(blobs.Requests, Is.EqualTo [| "GET" |])

                for _, stream in blobs.Downloads do
                    Assert.That(stream.CanRead, Is.False)
            })

    /// Cross the old 4 MiB range boundary with distinct file names that compress poorly.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ALargeListingIsReadInOneDownload() =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                let random = Random 2475
                let bytes = Array.zeroCreate<byte> 96

                let files =
                    [
                        for i in 1..24000 do
                            random.NextBytes bytes
                            yield $"{i}-{Convert.ToHexString bytes}", "a"
                    ]

                let root = fixture.StoreDirectory(".", files, [])
                let! _ = fixture.ReadListing root
                let blobs = fixture.Blobs
                let size = blobs.StoredLength(fixture.ListingPath root) |> Option.get
                Assert.That(size, Is.GreaterThan(4 * 1024 * 1024))
                blobs.Requests.Clear()
                let! saved = fixture.ReadListing root
                TestContext.Out.WriteLine $"Large listing: %A{blobs.Requests.ToArray()}, %A{blobs.Downloads |> Seq.map fst |> Seq.toArray} bytes"

                Assert.That(
                    saved.Value[0].DirectoryVersion.Files
                    |> Seq.map (fun file -> string file.RelativePath),
                    Is.EqualTo(files |> List.map fst)
                )

                Assert.That(blobs.Requests, Is.EqualTo [| "GET" |])
                Assert.That(blobs.Downloads |> Seq.map fst, Is.EqualTo [| size |])
            })

    /// `/branch/listContents` answers every DirectoryVersion under a Reference, whole and in path order: when it builds the
    /// listing and again once that listing is saved. The requests show that ForceRecompute rebuilds a saved listing, and
    /// that without it the saved one is read.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ListContentsAnswersTheWholeTree(forceRecompute: bool) =
        let fixture = IncompleteTreeFixture()
        let parameters = listContents fixture
        parameters.ForceRecompute <- forceRecompute

        /// The DirectoryVersions stored under a root, each before its children.
        let rec stored directoryVersionId =
            fixture.StoredEvents directoryVersionId
            |> List.collect (fun event ->
                match event with
                | DirectoryVersionEventType.Created directoryVersion ->
                    directoryVersion
                    :: (directoryVersion.Directories |> Seq.toList |> List.collect stored)
                | _ -> [])

        fixture.Run(fun () ->
            task {
                let expected = stored fixture.InputRoot

                Assert.That(
                    expected
                    |> List.map (fun directoryVersion -> string directoryVersion.RelativePath),
                    Is.EqualTo [ string Constants.RootDirectoryPath; "src"; "src/deep" ]
                )

                let reads = Array.create fixture.InputDirectoryCount "GET"
                let saves = Array.create fixture.InputDirectoryCount "PUT"

                let expectedRequests =
                    if forceRecompute then
                        [ "building", saves; "saved", saves ]
                    else
                        [ "building", Array.append reads saves; "saved", [| "GET" |] ]

                for listing, requests in expectedRequests do
                    fixture.Blobs.Requests.Clear()
                    let! status, body = fixture.Send Grace.Server.Branch.ListContents parameters
                    TestContext.Out.WriteLine $"ForceRecompute={forceRecompute}, {listing}: {status}, %A{fixture.Blobs.Requests.ToArray()}"
                    Assert.That(status, Is.EqualTo 200, body)
                    let answer = Json.JsonSerializer.Deserialize<GraceReturnValue<DirectoryVersionDto array>>(body, Constants.JsonSerializerOptions)

                    let returned =
                        answer.ReturnValue
                        |> Array.map (fun dto -> dto.DirectoryVersion)
                        |> Array.toList

                    Assert.That(Utilities.serialize returned, Is.EqualTo(Utilities.serialize expected), listing)
                    Assert.That(fixture.Blobs.Requests, Is.EqualTo requests, listing)
            })

    /// A forced read skips all saved listings and replaces each one, scheduling cleanup again.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ForcedTraversalSkipsEveryListing() =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                let! expected = fixture.ReadListing fixture.InputRoot
                let blobs = fixture.Blobs
                TestContext.Out.WriteLine $"Missing: %A{blobs.Requests.ToArray()}"
                let uploads = Array.create fixture.InputDirectoryCount "PUT"
                Assert.That(blobs.Requests, Is.EqualTo(Array.append (Array.create fixture.InputDirectoryCount "GET") uploads))
                blobs.Requests.Clear()
                let! actual = fixture.Regenerate()
                TestContext.Out.WriteLine $"Forced: %A{blobs.Requests.ToArray()}"
                Assert.That(blobs.Requests, Is.EqualTo uploads)
                Assert.That(fixture.Reminders, Is.EqualTo(2 * fixture.InputDirectoryCount))
                Assert.That(Utilities.serialize actual.Value, Is.EqualTo(Utilities.serialize expected.Value))
            })

    /// /branch/listContents must fail on an unreadable descendant and return the entire Reference on retry.
    [<TestCase("submitted child", false)>]
    [<TestCase("submitted grandchild", false)>]
    [<TestCase("submitted child", true)>]
    [<TestCase("submitted grandchild", true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ListContentsFailsThenReturnsTheWholeTree(fault: string, forceRecompute: bool) =
        let fixture = IncompleteTreeFixture()
        let parameters = listContents fixture
        parameters.ForceRecompute <- forceRecompute
        let path = fixture.ListingPath fixture.InputRoot

        fixture.Run(fun () ->
            task {
                // A forced read must reach the failing descendant even with a complete listing available.
                if forceRecompute then
                    let! _ = fixture.ReadListing fixture.InputRoot
                    Assert.That((fixture.Blobs.StoredLength path).IsSome, Is.True)

                fixture.Break fault
                let! status, body = fixture.Send Grace.Server.Branch.ListContents parameters
                TestContext.Out.WriteLine $"{fault}, ForceRecompute={forceRecompute}. First response {status}: {body}"
                Assert.That(status, Is.EqualTo 500, body)

                if not forceRecompute then
                    Assert.That((fixture.Blobs.StoredLength path).IsNone, Is.True, "The failed read cached a listing.")

                fixture.Recover()
                let! status, body = fixture.Send Grace.Server.Branch.ListContents parameters
                Assert.That(status, Is.EqualTo 200, body)
                let listing = Json.JsonSerializer.Deserialize<GraceReturnValue<DirectoryVersionDto array>>(body, Constants.JsonSerializerOptions)

                let ids =
                    listing.ReturnValue
                    |> Array.map (fun dto -> dto.DirectoryVersion.DirectoryVersionId)

                TestContext.Out.WriteLine $"Retry {status}: %A{ids}"
                Assert.That(ids, Is.EquivalentTo [| fixture.InputRoot; fixture.InputSource; fixture.InputDeep |])
            })

    /// A tree whose recursive listing is already saved is still served whole while one of its directories can't be read.
    /// The output counts what the first read, which saves the listing, and the next one cost.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ASavedListingIsServedWhileADirectoryCannotBeRead() =
        let fixture = IncompleteTreeFixture()

        /// Reads the tree through the grain and prints how many DirectoryVersion calls and Blob requests that took.
        let countRead label =
            task {
                fixture.GrainCalls.Clear()
                fixture.Blobs.Requests.Clear()
                let! _ = fixture.ReadListing fixture.InputRoot

                let count (items: string seq) =
                    items
                    |> Seq.countBy id
                    |> Seq.sort
                    |> Seq.map (fun (name, count) -> $"{name}={count}")
                    |> String.concat ", "

                TestContext.Out.WriteLine $"Cost of the {label} read: grain calls [{count fixture.GrainCalls}]; Blob requests [{count fixture.Blobs.Requests}]"
            }

        fixture.Run(fun () ->
            task {
                do! countRead "first"
                do! countRead "second"
                fixture.Break "submitted child"
                fixture.Blobs.Requests.Clear()
                fixture.Blobs.Downloads.Clear()
                let! status, body = listDirectories fixture
                let bytes, stream = Seq.exactlyOne fixture.Blobs.Downloads
                TestContext.Out.WriteLine $"Listing route: %A{fixture.Blobs.Requests.ToArray()}, {bytes} bytes"
                Assert.That(fixture.Blobs.Requests, Is.EqualTo [| "GET" |])
                Assert.That(Some bytes, Is.EqualTo(fixture.Blobs.StoredLength(fixture.ListingPath fixture.InputRoot)))
                Assert.That(stream.CanRead, Is.False)
                Assert.That(status, Is.EqualTo 200, body)
                Assert.That(directoriesIn body, Is.EqualTo fixture.InputDirectoryCount)
            })

    /// Creating a Reference names a directory that truly doesn't exist (Issue #1161). While a directory only can't be
    /// read, creating a Reference fails as a server error instead of calling it missing. Neither sends the Branch a command.
    [<TestCase("missing directory", 400)>]
    [<TestCase("submitted child", 500)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CreatingAReferenceNamesOnlyADirectoryThatDoesNotExist(fault: string, expectedStatus: int) =
        let fixture = IncompleteTreeFixture()

        fixture.Run(fun () ->
            task {
                if fault = "missing directory" then
                    fixture.Remove fixture.InputSource
                else
                    fixture.Break fault

                let parameters =
                    Branch.CreateReferenceParameters(
                        BranchId = string fixture.BranchId,
                        ReferenceId = Guid.NewGuid(),
                        DirectoryVersionId = fixture.InputRoot,
                        Message = "save",
                        CorrelationId = "incomplete-tree"
                    )

                let! status, body = fixture.Send Grace.Server.Branch.Save parameters
                TestContext.Out.WriteLine $"Fault: {fault}. The route answered {status}: {body}"

                Assert.Multiple(fun () ->
                    Assert.That(status, Is.EqualTo expectedStatus)
                    Assert.That(fixture.BranchCommands, Is.Empty, "The Branch receives no command.")

                    if expectedStatus = 400 then
                        Assert.That(missingIdsIn body, Is.EqualTo [| fixture.InputSource |], "The answer names only the missing directory."))
            })
