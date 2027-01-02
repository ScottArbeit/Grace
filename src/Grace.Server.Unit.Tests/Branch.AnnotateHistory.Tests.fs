namespace Grace.Server.Tests

open Azure.Core.Pipeline
open Azure.Storage.Blobs
open Giraffe
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Repository
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open Orleans
open Orleans.Runtime
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Security.Claims
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Serves stored files to the Azure Blob SDK from memory and records every request for one.
type StoredFileHandler() =
    inherit HttpMessageHandler()

    /// The stored bytes, by URL path.
    member val Files = Dictionary<string, byte array>()

    /// The path of every request, in order.
    member val Requests = ResizeArray<string>()

    /// Listing requests and response body lengths, separate from file content reads.
    member val Listings = ResizeArray<string * int>()

    /// OpenRead uses ranged GETs for a listing that fits in one response.
    member private this.Answer(request: HttpRequestMessage) =
        let path = Uri.UnescapeDataString request.RequestUri.AbsolutePath


        let status, bytes =
            match this.Files.TryGetValue path with
            | true, bytes -> HttpStatusCode.OK, bytes
            | false, _ -> HttpStatusCode.NotFound, Array.empty

        if path.EndsWith(".msgpack", StringComparison.Ordinal) then
            this.Listings.Add((request.Method.Method, if request.Method = HttpMethod.Head then 0 else bytes.Length))
        else
            this.Requests.Add path

        let content = new ByteArrayContent(if request.Method = HttpMethod.Head then Array.empty else bytes)
        content.Headers.ContentLength <- Nullable(int64 bytes.Length)
        content.Headers.LastModified <- Nullable DateTimeOffset.UnixEpoch
        let response = new HttpResponseMessage(status, RequestMessage = request, Content = content)
        response.Headers.ETag <- Headers.EntityTagHeaderValue "\"1\""

        if request.Headers.Contains("x-ms-range") || request.Headers.Contains("Range") then
            response.StatusCode <- HttpStatusCode.PartialContent
            content.Headers.ContentRange <- Headers.ContentRangeHeaderValue(0L, int64 bytes.Length - 1L, int64 bytes.Length)

        response

    override this.Send(request, _) = this.Answer request
    override this.SendAsync(request, _) = Task.FromResult(this.Answer request)

/// Covers what one annotate request answers, and reads, over a long history in which the annotated file rarely changes.
type BranchAnnotateHistoryTests() =

    /// Forty References each have their own root, because another file changes in each one. The annotated file changes in
    /// three of them: line 2 becomes "B" and then goes back to its first text, and line 3 is added.
    ///
    /// Every line is attributed to the Reference that last wrote it. Going back to earlier content counts as a new write,
    /// so line 2 belongs to the Reference that restored it. The request reads storage for each distinct content, not for
    /// each Reference. When a folder's state can't be read on its own, the answer is the same.
    ///
    /// Compare direct listings with the same listings read through the DirectoryVersion grain and Blob SDK.
    /// The Reference query, other grain calls, Blob responses and permission decisions run in memory.
    [<TestCase(true); TestCase(false)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.ALongHistoryIsAttributedCorrectlyWithoutReadingStorageForEachReference(foldersAreReadable: bool) =
        this.Annotate(foldersAreReadable, None, "original")

    /// A missing sibling leaves the selected file readable. A missing file in a partial listing or a timeout in an
    /// ancestor must not make the next Reference appear to have written every line.
    [<TestCase(1, "missing child"); TestCase(2, "missing child"); TestCase(2, "timeout")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.AnnotationSurvivesAMissingSiblingAndRecoversAfterAListingFailure(listingNumber: int, failure: string) =
        this.Annotate(false, Some(listingNumber, failure), "original")

    /// Compare every annotation field and permission decision against the same history served entirely by listings.
    [<TestCase("shared");
      TestCase("distinct");
      TestCase("restored");
      TestCase("denied");
      TestCase("repeated");
      TestCase("wide");
      TestCase("nested wide");
      TestCase("distributed");
      TestCase("changed path");
      TestCase("deep");
      TestCase("deep large");
      TestCase("large positive")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.AnnotateAcrossMissingTrees(scenario: string) = this.Annotate(true, None, scenario)

    /// Runs Annotate and retries failed requests with in-memory responses for all storage and permission checks.
    member private _.Annotate(foldersAreReadable: bool, failure: (int * string) option, scenario: string) =
        let deep = scenario.StartsWith("deep", StringComparison.Ordinal)

        let count =
            if scenario = "original" || scenario = "large positive" || deep then
                40
            else
                1000

        let ownerId, organizationId, repositoryId, branchId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let annotatedPath = if deep then "src/a/b/c/d/e/f/g/h/file.txt" else "src/app/file.txt"

        let repository =
            { RepositoryDto.Default with
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                StorageAccountName = "annotate-history"
                ObjectStorageProvider = ObjectStorageProvider.AzureBlobStorage
            }

        let branch = { Branch.BranchDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; BranchId = branchId }

        use storage = new StoredFileHandler()
        let folders = Dictionary<Guid, DirectoryVersion>()

        /// Stores one file's bytes and returns its FileVersion.
        let store path (text: string) =
            let bytes = Encoding.UTF8.GetBytes text

            let sha256 = (SHA256.HashData bytes |> Convert.ToHexString).ToLowerInvariant()

            let file = FileVersion.CreateWithHashes path sha256 (ContentAddress.computeBlake3Hex bytes) String.Empty false (int64 bytes.Length)

            storage.Files[$"/{repositoryId}/{StorageKeys.wholeFileContentObjectKey file}"] <- bytes

            file

        /// Adds one folder and returns its DirectoryVersionId.
        let folder (path: string) (children: Guid list) (files: FileVersion list) =
            let id = Guid.NewGuid()

            let sha, blake =
                Grace.Actors.DirectoryVersion.computeDirectoryVersionHashesFromChildren path (children |> Seq.map (fun child -> folders[child])) files

            folders[id] <-
                DirectoryVersion.CreateWithHashes
                    id
                    ownerId
                    organizationId
                    repositoryId
                    (RelativePath path)
                    sha
                    blake
                    (List<DirectoryVersionId> children)
                    (List<FileVersion> files)
                    0L

            id

        let mutable missingChild = Guid.Empty

        /// A folder and everything below it, as the recursive listing returns them.

        let rec listing id : DirectoryVersionDto list =
            { DirectoryVersionDto.Default with DirectoryVersion = folders[id] }
            :: (folders[id].Directories
                |> Seq.filter ((<>) missingChild)
                |> Seq.toList
                |> List.collect listing)

        let first = "a\nb\n"

        let mutable app = folder "src/app" [] [ store annotatedPath first ]

        let references =
            [|
                let missing = folder "src" [ for i in 1..24 -> folder $"src/other{i}" [] [] ] []
                let repeated = folder "." [ missing ] []
                let stable = folder "src" [] [ store annotatedPath "a\nb\nc\n" ]

                let siblings =
                    if scenario = "large positive" then
                        [
                            for i in 1..8 -> folder $"src/s{i}" [ for j in 1..514 -> folder $"src/s{i}/{j}" [] [] ] []
                        ]
                    else
                        []

                let changingSiblings = List.toArray siblings

                let deepChild =
                    if deep then
                        let mutable id = folder "src/a/b/c/d/e/f/g/h" [] [ store annotatedPath "a\nb\nc\n" ]

                        for path in
                            [
                                "src/a/b/c/d/e/f/g"
                                "src/a/b/c/d/e/f"
                                "src/a/b/c/d/e"
                                "src/a/b/c/d"
                                "src/a/b/c"
                                "src/a/b"
                            ] do
                            id <- folder path [ id ] []

                        id
                    else
                        stable

                let side =
                    if scenario = "deep large" then
                        [ folder "other" [ for i in 1..4100 -> folder $"other/{i}" [] [] ] [] ]
                    else
                        []

                let mutable deepParent = folder "src" [ folder "src/a" [ deepChild ] [] ] []

                for index in 0 .. count - 1 do
                    match index with
                    | 10 -> app <- folder "src/app" [] [ store annotatedPath "a\nB\n" ]
                    | 20 -> app <- folder "src/app" [] [ store annotatedPath first ]
                    | 30 -> app <- folder "src/app" [] [ store annotatedPath "a\nb\nc\n" ]
                    | _ -> ()

                    // The changed neighbor's name starts with the annotated folder's name.
                    let neighbor = folder "src/app2" [] [ store "src/app2/other.txt" $"{index}" ]

                    let root =
                        if scenario = "original" then
                            folder "." [ folder "src" [ neighbor; app ] [] ] []
                        elif deep then
                            if index % 2 = 0 then
                                deepParent <- folder "src" [ folder "src/a" [ deepChild ] [] ] []

                            folder "." (deepParent :: side) [ store "readme" $"{index}" ]
                        elif scenario = "nested wide" then
                            let other = folder "other" [ for i in 1..10 -> folder $"other/{i}" [] [] ] []
                            folder "." [ other; stable ] []
                        elif scenario = "distributed" || scenario = "changed path" then
                            let other =
                                folder
                                    "other"
                                    [
                                        for i in 1..3 -> folder $"other/{i}" [ for j in 1..2 -> folder $"other/{i}/{j}" [] [] ] []
                                    ]
                                    []

                            let src =
                                if scenario = "distributed" then
                                    stable
                                else
                                    folder "src" [ folder "src/app" [] [ store annotatedPath $"a\nb\n{index / 20}\n" ] ] []

                            folder "." [ other; src ] []
                        elif scenario = "large positive" then
                            let slot = index % changingSiblings.Length
                            changingSiblings[slot] <- folder $"src/s{slot + 1}" (folders[siblings[slot]].Directories |> Seq.toList) []
                            let edited = folder "src/app" [] [ store annotatedPath $"a\nb\n{index}\n" ]
                            folder "." [ folder "src" (Array.toList changingSiblings @ [ edited ]) [] ] []
                        elif scenario = "distinct" || scenario = "wide" then
                            let files =
                                if scenario = "wide" || index >= 500 then
                                    [ store annotatedPath $"a\nb\n{index / 20}\n" ]
                                else
                                    []

                            folder "." [ for i in 1..9 -> folder $"other{i}" [] [] ] files
                        elif index >= 500 then
                            if index % 20 = 0 then
                                app <- folder "src/app" [] [ store annotatedPath $"a\nb\n{index}\n" ]

                            folder "." [ folder "src" [ app ] [] ] []
                        elif scenario = "restored" && index = 300 then
                            folder "/" [ missing ] [ store annotatedPath first ]
                        elif scenario = "restored" && index = 200 then
                            folder "." [ folder "elsewhere" [] [ store annotatedPath first ] ] []
                        elif scenario = "denied" || scenario = "repeated" then
                            repeated
                        elif scenario = "restored" then
                            folder "." [ missing; neighbor ] []
                        else
                            folder "." [ missing ] []

                    { Reference.ReferenceDto.Default with
                        ReferenceId = Guid.NewGuid()
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        BranchId = branchId
                        DirectoryId = root
                        Sha256Hash = folders[root].Sha256Hash
                        Blake3Hash = folders[root].Blake3Hash
                        ReferenceType = ReferenceType.Save
                        CreatedAt = Instant.FromUtc(2026, 1, 1, 0, 0).Plus(Duration.FromMinutes(float index))
                    }
            |]

        let referenceRows =
            references
            |> Array.rev
            |> Array.map (fun reference ->
                let created: Reference.ReferenceEvent =
                    {
                        Event =
                            Reference.ReferenceEventType.Created(
                                reference.ReferenceId,
                                ownerId,
                                organizationId,
                                repositoryId,
                                branchId,
                                reference.DirectoryId,
                                reference.Sha256Hash,
                                reference.Blake3Hash,
                                ReferenceType.Save,
                                "save",
                                Seq.empty,
                                System.Text.Json.Serialization.Skippable.Skip
                            )
                        Metadata = { EventMetadata.New "create" "tester" with Timestamp = reference.CreatedAt }
                    }

                let json = JsonSerializer.Serialize({| State = [| created |] |}, Constants.JsonSerializerOptions)
                box (JsonSerializer.Deserialize<Grace.Actors.Services.ReferenceEventValue>(json, Constants.JsonSerializerOptions)))

        let mutable listingsRead = 0
        let mutable readable = foldersAreReadable
        let mutable gets = 0
        let ids = HashSet<Guid>()
        let mutable peak = 0L
        let mutable startBytes = 0L

        /// Sample managed heap growth during this request, excluding construction of the synthetic history.
        let sample () = peak <- max peak (GC.GetTotalMemory(false) - startBytes)
        let mutable useCache = false
        let grains = ref Unchecked.defaultof<IGrainFactory>

        /// Serve the same listing through the DirectoryVersion grain and the Blob SDK.
        let readSavedListing id =
            let document = StoredGrainDocument<List<DirectoryVersionEvent>>(box, unbox, fun () -> List<DirectoryVersionEvent>())
            let created: DirectoryVersionEvent = { Event = DirectoryVersionEventType.Created folders[id]; Metadata = EventMetadata.New "create" "tester" }
            document.Document <- Some(box (List<DirectoryVersionEvent>([ created ])))
            let grain = Grace.Actors.DirectoryVersion.DirectoryVersionActor(document.Activate(), Unchecked.defaultof<_>)
            ActorTestHarness.attachGrain grain (GrainId.Create(GrainType.Create "directoryversion", GrainIdKeyExtensions.CreateGuidKey id)) grains.Value ignore

            storage.Files[$"/{repositoryId}/{id}.msgpack"] <-
                MessagePack.MessagePackSerializer.Serialize(listing id |> List.toArray, Constants.messagePackSerializerOptions)

            task {
                do! grain.OnActivateAsync CancellationToken.None
                return! (grain :> IDirectoryVersionActor).GetRecursiveDirectoryVersions false "annotate-history"
            }

        /// Keep individual path reads independent of the way a recursive listing is served.
        let directoryVersionActor id =
            ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun methodInfo _ ->
                sample ()
                ids.Add id |> ignore

                if methodInfo.Name = "Get" then
                    gets <- gets + 1

                match methodInfo.Name with
                | "Get" when readable && not (scenario = "repeated" && id = references[0].DirectoryId) ->
                    box (Task.FromResult { DirectoryVersionDto.Default with DirectoryVersion = folders[id] })
                | "Get" -> box (Task.FromException<DirectoryVersionDto>(TimeoutException "The folder's state could not be read."))
                | "GetRecursiveDirectoryVersions" ->
                    listingsRead <- listingsRead + 1
                    let entries = listing id |> List.toArray

                    for entry in entries do
                        ids.Add entry.DirectoryVersion.DirectoryVersionId |> ignore

                    match failure with
                    | Some(number, "timeout") when number = listingsRead ->
                        box (Task.FromException<Orleans.Concurrency.Immutable<DirectoryVersionDto array>>(TimeoutException "Listing read failed."))
                    | Some(number, "missing child") when number = listingsRead ->
                        let missingPath = if listingsRead = 1 then "src/app2" else "src/app"

                        let partial =
                            entries
                            |> Array.filter (fun dto -> dto.DirectoryVersion.RelativePath <> missingPath)

                        box (Task.FromResult(Orleans.Concurrency.Immutable partial))
                    | _ when useCache -> box (readSavedListing id)
                    | _ -> box (Task.FromResult(Orleans.Concurrency.Immutable entries))
                | name -> failwith $"Unexpected DirectoryVersion call {name}.")

        let factory =
            ActorTestHarness.grainFactory (fun grainInterface key ->
                let key = unbox<Guid> key

                if grainInterface = typeof<IDirectoryVersionActor> then
                    box (directoryVersionActor key)
                elif grainInterface = typeof<IRepositoryActor> then
                    box (ActorTestHarness.dispatchProxy<IRepositoryActor>(fun _ _ -> box (Task.FromResult repository)))
                elif grainInterface = typeof<IBranchActor> then
                    box (ActorTestHarness.dispatchProxy<IBranchActor>(fun _ _ -> box (Task.FromResult branch)))
                elif grainInterface = typeof<IReferenceActor> then
                    let reference = references |> Array.find (fun reference -> reference.ReferenceId = key)

                    box (ActorTestHarness.dispatchProxy<IReferenceActor>(fun _ _ -> box (Task.FromResult reference)))
                else
                    failwith $"Unexpected grain {grainInterface.Name} {key}.")

        grains.Value <- factory

        let mutable permissionChecks = 0

        let permissions =
            { new IGracePermissionEvaluator with
                member _.CheckForRouteAsync(_, _, _, _) = failwith "The handler makes no route check."
                member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "The handler makes no caller visibility check."
                member _.ReadScopeAssignmentsAsync(_, _) = failwith "The handler reads no assignments."

                member _.CheckAsync(_, _, _, _) =
                    permissionChecks <- permissionChecks + 1

                    if scenario = "denied" && permissionChecks = 503 then
                        Task.FromResult(Decided(Authorization.Denied "Private Branch."))
                    else
                        Task.FromResult(Decided(Authorization.Allowed "The caller can read the Branch."))
            }

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                let previousContainer = Grace.Actors.Context.cosmosContainer
                let previousLoggerFactory = ApplicationContext.loggerFactory
                ApplicationContext.loggerFactory <- NullLoggerFactory.Instance
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer (RecordingReferenceContainer(fun _ _ -> [ referenceRows ]))

                let options = BlobClientOptions(Transport = new HttpClientTransport(storage))
                options.Retry.MaxRetries <- 0
                let containerKey = $"Con:{repository.StorageAccountName}-{repositoryId}"

                Utilities.memoryCache.Set(containerKey, BlobContainerClient(Uri $"http://blobs.invalid/{repositoryId}", options))
                |> ignore

                try
                    use activity = new Diagnostics.Activity("annotate-history")
                    activity.Start() |> ignore

                    use services =
                        ServiceCollection()
                            .AddGiraffe()
                            .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                            .AddSingleton<IGracePermissionEvaluator>(permissions)
                            .BuildServiceProvider()

                    let parameters =
                        Parameters.Branch.AnnotateParameters(
                            BranchId = $"{branchId}",
                            CorrelationId = "annotate-history",
                            TargetReferenceId = references[count - 1].ReferenceId,
                            Path = annotatedPath,
                            EndLine = 3
                        )

                    /// Repeat the same request with a fresh response stream after the one failed listing read.
                    let request () =
                        task {
                            let context = DefaultHttpContext()
                            context.RequestServices <- services
                            context.Request.Method <- "POST"
                            context.Request.Path <- PathString "/branch/annotate"
                            context.Request.ContentType <- "application/json"
                            context.Request.Body <- new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(parameters, Constants.JsonSerializerOptions))
                            context.Response.Body <- new MemoryStream()
                            context.Items[Constants.CorrelationId] <- "annotate-history"

                            context.Items[nameof GraceIds] <-
                                { GraceIds.Default with
                                    OwnerId = ownerId
                                    OwnerIdString = $"{ownerId}"
                                    OrganizationId = organizationId
                                    OrganizationIdString = $"{organizationId}"
                                    RepositoryId = repositoryId
                                    RepositoryIdString = $"{repositoryId}"
                                    BranchId = branchId
                                    BranchIdString = $"{branchId}"
                                    CorrelationId = "annotate-history"
                                }

                            context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim(PrincipalMapper.GraceUserIdClaim, "reader") ], "test"))

                            let! _ = Branch.Annotate (fun context -> Task.FromResult(Some context)) context

                            let body = Encoding.UTF8.GetString((context.Response.Body :?> MemoryStream).ToArray())
                            return context.Response.StatusCode, body
                        }

                    match failure with
                    | Some(2, reason) ->
                        let! status, body = request ()
                        Assert.That(status, Is.EqualTo 500, body)
                        Assert.That(listingsRead, Is.EqualTo 2)

                        let message =
                            if reason = "timeout" then
                                "Listing read failed."
                            else
                                "declared child DirectoryVersion"

                        Assert.That(body, Does.Contain message)
                    | _ -> ()

                    startBytes <- GC.GetTotalMemory(true)
                    let! status, body = request ()
                    sample ()
                    Assert.That(status, Is.EqualTo 200, body)
                    TestContext.Out.WriteLine $"{scenario} listings={listingsRead} gets={gets} distinct={ids.Count} peak={peak} checks={permissionChecks}"

                    let annotation =
                        JsonSerializer.Deserialize<GraceReturnValue<Annotation.BranchAnnotationDto>>(body, Constants.JsonSerializerOptions).ReturnValue

                    let writerOfEachLine =
                        [
                            for span in annotation.Spans do
                                let row =
                                    annotation.SourceRows
                                    |> Array.find (fun row -> row.SourceRowId = span.SourceRowIds[0])

                                for _ in span.LineRange.StartLine .. span.LineRange.EndLine do
                                    references
                                    |> Array.findIndex (fun reference -> $"{reference.ReferenceId}" = row.SourceReferenceId)
                        ]

                    if scenario <> "original" then
                        let expectedChecks = permissionChecks
                        let expectedFiles = storage.Requests.ToArray()

                        if scenario = "distinct" then
                            Assert.That(listingsRead, Is.LessThanOrEqualTo 501)
                            Assert.That(gets, Is.LessThanOrEqualTo 515)
                        elif
                            scenario = "wide"
                            || deep
                            || scenario = "nested wide"
                            || scenario = "large positive"
                            || scenario = "distributed"
                            || scenario = "changed path"
                        then
                            Assert.That(listingsRead, Is.EqualTo 1)
                        elif scenario = "denied" then
                            Assert.That(permissionChecks, Is.EqualTo 503)
                        else
                            Assert.That(listingsRead, Is.LessThanOrEqualTo 3)

                            if scenario = "shared" then
                                Assert.That(ids.Count, Is.EqualTo 1550)

                        readable <- false
                        permissionChecks <- 0
                        storage.Requests.Clear()
                        let! otherStatus, otherBody = request ()
                        Assert.That(otherStatus, Is.EqualTo 200, otherBody)

                        let other =
                            JsonSerializer
                                .Deserialize<GraceReturnValue<Annotation.BranchAnnotationDto>>(otherBody, Constants.JsonSerializerOptions)
                                .ReturnValue

                        Assert.That(
                            JsonSerializer.Serialize(annotation, Constants.JsonSerializerOptions),
                            Is.EqualTo(JsonSerializer.Serialize(other, Constants.JsonSerializerOptions))
                        )

                        Assert.That(permissionChecks, Is.EqualTo expectedChecks)
                        Assert.That(storage.Requests, Is.EqualTo expectedFiles)
                    else
                        Assert.That(writerOfEachLine, Is.EqualTo([ 0; 20; 30 ]))

                    if scenario = "original" && foldersAreReadable then
                        // Three distinct contents. Two requests for each leaves room for a size check before the read.
                        Assert.That(storage.Requests.Count, Is.LessThanOrEqualTo 6, "File reads follow the distinct contents, not the References.")
                        Assert.That(listingsRead, Is.LessThanOrEqualTo 2, "Whole-tree listings don't grow with the References.")

                    if scenario = "original" && failure.IsNone then
                        let expected = annotation
                        let expectedChecks = permissionChecks
                        let expectedFiles = storage.Requests.ToArray()
                        permissionChecks <- 0
                        listingsRead <- 0
                        storage.Requests.Clear()
                        useCache <- true
                        let! cachedStatus, cached = request ()
                        Assert.That(cachedStatus, Is.EqualTo 200, cached)

                        let annotation =
                            JsonSerializer.Deserialize<GraceReturnValue<Annotation.BranchAnnotationDto>>(cached, Constants.JsonSerializerOptions).ReturnValue

                        let bytes = storage.Listings |> Seq.sumBy snd
                        let sequence = storage.Listings |> Seq.map fst |> String.concat " "

                        TestContext.Out.WriteLine
                            $"Annotate readable={foldersAreReadable}, listings={listingsRead}, bytes={bytes}, checks={permissionChecks}, file requests={storage.Requests.Count}, requests={sequence}"

                        Assert.That(permissionChecks, Is.EqualTo expectedChecks)
                        Assert.That(storage.Requests, Is.EqualTo expectedFiles)

                        Assert.That(
                            JsonSerializer.Serialize(annotation, Constants.JsonSerializerOptions),
                            Is.EqualTo(JsonSerializer.Serialize(expected, Constants.JsonSerializerOptions))
                        )

                        Assert.That(listingsRead, Is.Positive)

                        Assert.That(storage.Listings |> Seq.map fst, Is.EqualTo(List.replicate listingsRead "GET"))

                        // The parent still names the missing child. Neither listing can establish that the file is absent.
                        missingChild <- app

                        for cachedListing in [ false; true ] do
                            useCache <- cachedListing
                            let! status, body = request ()
                            Assert.That(status, Is.EqualTo 500, body)
                            Assert.That(body, Does.Contain "declared child DirectoryVersion")
                finally
                    Utilities.memoryCache.Remove containerKey
                    Grace.Actors.Context.setActorStateStorageProvider previousProvider
                    Grace.Actors.Context.setCosmosContainer previousContainer
                    ApplicationContext.loggerFactory <- previousLoggerFactory
            })

    /// An uncertain walk must consult the listing, including after an ID has been deleted and created with different content.
    [<TestCase("cycle");
      TestCase("wrong repository");
      TestCase("wrong id");
      TestCase("empty link");
      TestCase("ambiguous");
      TestCase("recreated");
      TestCase("timeout");
      TestCase("retry");
      TestCase("large");
      TestCase("root recreated");
      TestCase("cancel")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UncertainTreeUsesListing(scenario: string) =
        let repository = { RepositoryDto.Default with RepositoryId = Guid.NewGuid() }
        let path = "src/file"
        let file = FileVersion.CreateWithHashes path (String.replicate 64 "a") (String.replicate 64 "b") "" false 1L

        /// Construct a tree with the same hash inputs as Save.
        let node id name (children: DirectoryVersion list) (files: FileVersion list) =
            let sha, blake = Grace.Actors.DirectoryVersion.computeDirectoryVersionHashesFromChildren name children files

            DirectoryVersion.CreateWithHashes
                id
                Guid.Empty
                Guid.Empty
                repository.RepositoryId
                name
                sha
                blake
                (List<Guid>(children |> Seq.map (fun child -> child.DirectoryVersionId)))
                (List<FileVersion> files)
                0L

        /// Bind a Reference to this exact version of the tree.
        let reference (root: DirectoryVersion) =
            { Reference.ReferenceDto.Default with
                RepositoryId = repository.RepositoryId
                DirectoryId = root.DirectoryVersionId
                Sha256Hash = root.Sha256Hash
                Blake3Hash = root.Blake3Hash
            }

        let child = node (Guid.NewGuid()) "src" [] []

        let leaves =
            if scenario = "large" then
                [ for i in 1..4100 -> node (Guid.NewGuid()) $"src/{i}" [] [] ]
            else
                []

        let child = if leaves.IsEmpty then child else node child.DirectoryVersionId "src" leaves []
        let initial = node (Guid.NewGuid()) "." [ child ] []
        let restored = node child.DirectoryVersionId "src" [] [ file ]

        let nextId =
            if scenario = "root recreated" then
                initial.DirectoryVersionId
            else
                Guid.NewGuid()

        let next =
            match scenario with
            | "recreated"
            | "root recreated"
            | "retry" -> node nextId "." [ restored ] []
            | "ambiguous" -> node nextId "." [ child ] [ file; file ]
            | _ -> node nextId "." [ child ] []

        let mutable listings = 0
        use cancellation = new CancellationTokenSource()

        /// Return a complete listing even when individual actor reads fail or disagree.
        let factory =
            ActorTestHarness.grainFactory (fun _ key ->
                let id = unbox<Guid> key

                box (
                    ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun methodInfo _ ->
                        match methodInfo.Name with
                        | "GetRecursiveDirectoryVersions" ->
                            listings <- listings + 1

                            let nodes =
                                if listings = 1 then Array.ofList (initial :: child :: leaves)
                                elif scenario = "retry" && listings = 2 then [| next |]
                                else [| node nextId "." [ restored ] []; restored |]

                            let entries =
                                nodes
                                |> Array.map (fun version -> { DirectoryVersionDto.Default with DirectoryVersion = version })

                            box (Task.FromResult(Orleans.Concurrency.Immutable entries))
                        | "Get" ->
                            let version =
                                if scenario = "ambiguous" || scenario = "large" then
                                    next
                                else
                                    node id "." [ child ] []

                            match scenario with
                            | "cycle" -> version.Directories[0] <- id
                            | "empty link" -> version.Directories[0] <- Guid.Empty
                            | "wrong id" -> version.DirectoryVersionId <- Guid.NewGuid()
                            | "wrong repository" -> version.RepositoryId <- Guid.NewGuid()
                            | "timeout" -> raise (TimeoutException())
                            | "retry" -> raise (TimeoutException())
                            | _ -> ()

                            box (Task.FromResult { DirectoryVersionDto.Default with DirectoryVersion = if scenario = "recreated" then next else version })
                        | name -> failwith name)
                ))

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let reader = Branch.AnnotationPathReader(repository, path, "test", cancellation.Token)
                let! absent = reader.FindInAnnotatedReference(reference initial)
                Assert.That(absent.IsNone)

                if scenario = "cancel" then
                    cancellation.Cancel()

                    try
                        let! _ = reader.Find(reference initial)
                        Assert.Fail("Cancellation must stop even a cached lookup.")
                    with :? OperationCanceledException ->
                        ()
                else
                    if scenario = "retry" then
                        try
                            let! _ = reader.Find(reference next)
                            Assert.Fail("A missing declared child must fail the lookup.")
                        with :? InvalidOperationException as error ->
                            Assert.That(error.Message, Does.Contain "declared child")

                    let! found = reader.Find(reference next)

                    if scenario = "large" then
                        Assert.That(found.IsNone)
                        Assert.That(listings, Is.EqualTo 1)
                    else
                        Assert.That(found.IsSome)
                        Assert.That(listings, Is.EqualTo(if scenario = "retry" then 3 else 2))
            })
