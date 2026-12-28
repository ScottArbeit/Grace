namespace Grace.Server.TestDiagnostics

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Cache
open Grace.Shared.Utilities
open Grace.Types.ArtifactGrant
open Grace.Types.Common
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Mvc.Testing
open Microsoft.Data.Sqlite
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.IO
open System.IO.Compression
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Blake3

/// Checks, offline, that a Cache-required connect fills a real in-process Grace.Cache once and then reuses the stored ZIP.
/// It lives here rather than in Grace.CLI.Tests because hosting Grace.Cache brings in ASP.NET Core, which this project
/// already carries, and its namespace keeps it outside the Aspire setup that Grace.Server.Tests' fixtures share.
[<NonParallelizable>]
module CacheConnectFillTests =
    /// Creates the minimal repository-local configuration file required by the shared configuration cache.
    let private ensureGraceConfig root =
        let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)

        Directory.CreateDirectory(graceDirectory)
        |> ignore

        File.WriteAllText(Path.Combine(graceDirectory, Constants.GraceConfigFileName), "{}")

    /// Configures the CLI local-state paths for a fresh Connect producer-path test repository.
    let private configureForRoot root =
        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.NewGuid()
        configuration.OrganizationId <- Guid.NewGuid()
        configuration.RepositoryId <- Guid.NewGuid()
        configuration.BranchId <- Guid.NewGuid()
        configuration.RootDirectory <- root
        configuration.StandardizedRootDirectory <- normalizeFilePath root
        configuration.GraceDirectory <- Path.Combine(root, Constants.GraceConfigDirectory)
        configuration.ObjectDirectory <- Path.Combine(configuration.GraceDirectory, Constants.GraceObjectsDirectory)
        configuration.GraceStatusFile <- Path.Combine(configuration.GraceDirectory, Constants.GraceLocalStateDbFileName)
        configuration.GraceObjectCacheFile <- configuration.GraceStatusFile
        configuration.ConfigurationDirectory <- configuration.GraceDirectory
        configuration.IsPopulated <- true
        updateConfiguration configuration
        configuration

    /// Runs an asynchronous Connect test in a fresh repository under `parent`. Cleanup restores the working directory and
    /// marks the in-process configuration stale so the next read reloads it from disk; it never writes the configuration
    /// (or its backup) of the directory the test started in.
    let private withConfiguredTempDir (parent: string) action =
        task {
            let tempDir = Path.Combine(parent, $"copy-{Guid.NewGuid():N}")
            Directory.CreateDirectory(tempDir) |> ignore
            let originalDir = Environment.CurrentDirectory

            try
                Environment.CurrentDirectory <- tempDir
                ensureGraceConfig tempDir
                let configuration = configureForRoot tempDir
                return! action configuration
            finally
                Environment.CurrentDirectory <- originalDir
                resetConfiguration ()
                SqliteConnection.ClearAllPools()

                if Directory.Exists(tempDir) then
                    try
                        Directory.Delete(tempDir, true)
                    with
                    | _ -> ()
        }

    /// Returns a private-contract value or fails at the construction boundary.
    let private required =
        function
        | Ok value -> value
        | Error error -> invalidOp error

    /// Computes both content hashes for deterministic Connect transaction fixtures.
    let private hashes (bytes: byte array) =
        let sha256 =
            SHA256.HashData(bytes)
            |> Convert.ToHexString
            |> fun value -> Sha256Hash(value.ToLowerInvariant())

        sha256, Blake3Hash(ContentAddress.computeBlake3Hex bytes)

    /// Creates one real ZIP fixture from exact archive paths and payloads.
    let private createZip entries =
        use output = new MemoryStream()

        do
            use archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen = true)

            entries
            |> List.iter (fun (path, bytes) ->
                let entry = archive.CreateEntry(path, CompressionLevel.NoCompression)
                use stream = entry.Open()
                stream.Write(bytes, 0, bytes.Length))

        output.ToArray()

    /// Creates one successful Cache artifact response containing supplied ZIP bytes.
    let private zipResponse bytes =
        let response = new HttpResponseMessage(HttpStatusCode.OK)
        response.Content <- new ByteArrayContent(bytes)
        response

    /// Creates one JSON response for the fake Cache process public key.
    let private jsonResponse value =
        let response = new HttpResponseMessage(HttpStatusCode.OK)
        response.Content <- Net.Http.Json.JsonContent.Create(value, options = Constants.JsonSerializerOptions)
        response

    /// Initializes and reads the production local-state sentinel from a repository that has no local database.
    let private readFreshConnectStatus (configuration: GraceConfiguration) =
        task {
            File.Exists(configuration.GraceStatusFile)
            |> should equal false

            let! status = Services.readGraceStatusFile ()

            File.Exists(configuration.GraceStatusFile)
            |> should equal true

            status.Index.Count |> should equal 0

            status.RootDirectoryId
            |> should equal DirectoryVersionId.Empty

            status.RootDirectorySha256Hash
            |> should equal (Sha256Hash String.Empty)

            status.RootDirectoryBlake3Hash
            |> should equal (Blake3Hash String.Empty)

            return status
        }

    /// Creates a complete target status whose only file sits one directory below the root.
    let private nestedFileStatus ownerId organizationId repositoryId (directoryPath: string) (fileName: string) (bytes: byte array) =
        let sha256, blake3 = hashes bytes
        let filePath = $"{directoryPath}/{fileName}"

        let file =
            LocalFileVersion.CreateWithHashes (RelativePath filePath) sha256 blake3 false (int64 bytes.Length) (getCurrentInstant ()) true DateTime.UtcNow

        let fileEntries =
            [|
                Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
            |]

        let directory =
            LocalDirectoryVersion.CreateWithHashes
                (DirectoryVersionId.NewGuid())
                ownerId
                organizationId
                repositoryId
                (RelativePath directoryPath)
                (Services.computeSha256ForDirectoryEntries (RelativePath directoryPath) fileEntries)
                (Services.computeBlake3ForDirectory (RelativePath directoryPath) fileEntries)
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| file |]))
                file.Size
                DateTime.UtcNow

        let rootEntries =
            [|
                Services.DirectoryVersionPreimageEntry.Directory directory.RelativePath directory.Size directory.Blake3Hash directory.Sha256Hash
            |]

        let root =
            LocalDirectoryVersion.CreateWithHashes
                (DirectoryVersionId.NewGuid())
                ownerId
                organizationId
                repositoryId
                (RelativePath Constants.RootDirectoryPath)
                (Services.computeSha256ForDirectoryEntries (RelativePath Constants.RootDirectoryPath) rootEntries)
                (Services.computeBlake3ForDirectory (RelativePath Constants.RootDirectoryPath) rootEntries)
                (List<DirectoryVersionId>([| directory.DirectoryVersionId |]))
                (List<LocalFileVersion>())
                directory.Size
                DateTime.UtcNow

        let index = GraceIndex()
        index[root.DirectoryVersionId] <- root
        index[directory.DirectoryVersionId] <- directory

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = root.DirectoryVersionId
            RootDirectorySha256Hash = root.Sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        },
        file

    /// Lists a working copy's files, outside its .grace directory, by relative path and lowercase BLAKE3 hash.
    let private workingCopyFiles (root: string) =
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        |> Seq.map (fun path ->
            Path
                .GetRelativePath(root, path)
                .Replace('\\', '/'),
            path)
        |> Seq.filter (fun (relativePath, _) -> not (relativePath.StartsWith($"{Constants.GraceConfigDirectory}/", StringComparison.Ordinal)))
        |> Seq.map (fun (relativePath, path) -> relativePath, ContentAddress.computeBlake3Hex (File.ReadAllBytes(path)))
        |> Map.ofSeq

    /// Plays the Grace Server and the approved source for a real in-process Cache: it publishes the grant validation key,
    /// redeems any fill permit for one artifact, and serves that artifact's ZIP from the source host.
    type private CacheUpstream(keyId: string, signingKey: ECDsa, artifact: DirectoryVersionZipCacheArtifact, zipBytes: byte array) =
        inherit HttpMessageHandler()

        let mutable redemptions = 0
        let mutable sourceGets = 0

        /// Counts fill permits the Cache redeemed with the fake Server.
        member _.Redemptions = redemptions

        /// Counts ZIP downloads the Cache made from the fake source.
        member _.SourceGets = sourceGets

        override _.SendAsync(request: HttpRequestMessage, _: CancellationToken) =
            let response =
                match request.RequestUri.Host, request.RequestUri.AbsolutePath with
                | "server", "/cache/artifact-grant-validation-key" ->
                    jsonResponse (GraceReturnValue.Create (ArtifactGrant.createValidationKey keyId signingKey) "connect-cache-fill-key")
                | "server", "/cache/redeemDirectoryVersionZipFill" ->
                    redemptions <- redemptions + 1

                    let source: DirectoryVersionZipFillSource =
                        { Artifact = artifact; SourceUri = "http://source/directory-version.zip"; SourceExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5.0) }

                    jsonResponse (GraceReturnValue.Create source "connect-cache-fill-redemption")
                | "source", _ ->
                    sourceGets <- sourceGets + 1
                    zipResponse zipBytes
                | _ -> new HttpResponseMessage(HttpStatusCode.NotFound)

            Task.FromResult response

    /// Counts what one Cache-required Connect copy did on each ZIP route.
    type private CopyRouting = { SourceGets: int; CacheFills: int; DirectLookups: int; DirectOpens: int }

    /// Connects two fresh working copies through `--cache-required` and one real in-process Cache that starts empty. The
    /// cold copy makes the Cache fill from the fake source once; the warm copy is served the stored ZIP. The Direct seam
    /// works and serves the same ZIP, so a `--cache-required` regression to Direct fails only the routing assertions.
    [<Test>]
    let ``cache-required connect fills once and reuses the stored ZIP`` () =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let selectedPath = "nested/selected.txt"
            let selectedBytes = Encoding.UTF8.GetBytes("bytes the Cache fills once")

            let targetStatus, targetFile = nestedFileStatus ownerId organizationId repositoryId "nested" "selected.txt" selectedBytes

            LocalStateDb.validateCompleteStatusTree targetStatus
            |> should equal (Ok(): Result<unit, string>)

            let manifest =
                WorkingDirectoryUpdateContracts.PreparedManifest.create [ WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "nested")
                                                                          WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(
                                                                              targetFile.RelativePath,
                                                                              targetFile.Sha256Hash,
                                                                              targetFile.Blake3Hash
                                                                          ) ]
                |> required

            let target =
                WorkingDirectoryUpdateContracts.Target.create
                    repositoryId
                    branchId
                    targetStatus.RootDirectoryId
                    targetStatus.RootDirectorySha256Hash
                    targetStatus.RootDirectoryBlake3Hash
                |> required

            let zipBytes = createZip [ selectedPath, selectedBytes ]
            let artifact = DirectoryVersionZipCacheArtifact.Create(repositoryId, targetStatus.RootDirectoryId, Hasher.Hash(zipBytes).ToString())

            let expectedFiles = Map.ofList [ selectedPath, ContentAddress.computeBlake3Hex selectedBytes ]

            let retrieval =
                match
                    ConnectCache.selectRetrieval
                        (GraceCommand.fullRootCommand.Value.Parse(
                            [|
                                "connect"
                                "--cache-required"
                                "--cache-uri"
                                "http://127.0.0.1:5341/"
                            |]
                        ))
                        (fun _ -> invalidOp "An explicit --cache-uri must not read GRACE_CACHE_URI.")
                    with
                | Ok (ConnectCache.Required cacheUri as retrieval) ->
                    cacheUri
                    |> should equal (Uri("http://127.0.0.1:5341/"))

                    retrieval
                | other -> invalidOp $"Expected Cache-required retrieval, got {other}."

            let testRoot = Path.Combine(Path.GetTempPath(), $"grace-connect-cache-fill-{Guid.NewGuid():N}")
            let stagingDirectory = Path.Combine(testRoot, "staging")

            Directory.CreateDirectory(stagingDirectory)
            |> ignore

            // A dummy configured directory stands in for the one the test starts in. Its configuration and backup must come
            // through the test byte for byte: cleanup only resets the in-process configuration and never writes either file.
            let startingDirectory = Path.Combine(testRoot, "starting-directory")
            let startingGraceDirectory = Path.Combine(startingDirectory, Constants.GraceConfigDirectory)
            let startingConfigFile = Path.Combine(startingGraceDirectory, Constants.GraceConfigFileName)
            let startingBackupFile = Path.Combine(startingGraceDirectory, $"{Constants.GraceConfigFileName}.backup")

            Directory.CreateDirectory(startingGraceDirectory)
            |> ignore

            saveConfigFile startingConfigFile (GraceConfiguration())
            File.WriteAllText(startingBackupFile, "dummy backup of a dummy configuration")

            let fileHash (path: string) = ContentAddress.computeBlake3Hex (File.ReadAllBytes(path))

            let startingConfigHash = fileHash startingConfigFile
            let startingBackupHash = fileHash startingBackupFile
            let processDirectory = Environment.CurrentDirectory

            try
                Environment.CurrentDirectory <- startingDirectory
                resetConfiguration ()
                use signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256)
                use upstream = new CacheUpstream("connect-cache-fill-key", signingKey, artifact, zipBytes)
                let upstreamClient = new HttpClient(upstream, disposeHandler = false)

                use baseFactory = new WebApplicationFactory<Grace.Cache.Program>()

                use factory =
                    baseFactory.WithWebHostBuilder (fun builder ->
                        builder
                            .UseSetting("Cache:DatabasePath", Path.Combine(testRoot, "cache.db"))
                            .UseSetting("Cache:ManagedRoot", Path.Combine(testRoot, "managed"))
                            .UseSetting("GRACE_SERVER_URI", "http://server/")
                            .ConfigureServices(
                                Action<IServiceCollection> (fun services ->
                                    services.AddSingleton<HttpClient>(upstreamClient)
                                    |> ignore)
                            )
                        |> ignore)

                use cacheClient = new HttpClient(factory.Server.CreateHandler())
                let mutable cacheFills = 0
                let mutable permits = 0

                let cacheDependencies: ConnectCache.Dependencies =
                    {
                        Send =
                            fun request cancellationToken ->
                                if
                                    request.Method = HttpMethod.Post
                                    && request.RequestUri.AbsolutePath.EndsWith("/fill", StringComparison.Ordinal)
                                then
                                    cacheFills <- cacheFills + 1

                                cacheClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        Prepare =
                            fun parameters ->
                                permits <- permits + 1

                                let issued =
                                    ArtifactGrant.issue
                                        "connect-cache-fill-key"
                                        signingKey
                                        (CacheArtifactGrantIssueRequest.Create(artifact, DateTimeOffset.UtcNow))

                                let preparation =
                                    {
                                        Artifact = artifact
                                        ArtifactGrant = issued.Grant.Value
                                        ArtifactGrantExpiresAt = issued.ExpiresAt
                                        Permit = $"connect-cache-fill-permit-{permits}"
                                        PermitExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1.0)
                                        RedemptionBytes = "unused-by-the-fake-server"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create preparation parameters.CorrelationId))
                        StartTimer = fun () -> fun () -> TimeSpan.Zero
                        Delay = fun _ _ -> Task.CompletedTask
                        UtcNow = fun () -> DateTimeOffset.UtcNow
                    }

                // Connects one fresh working copy and returns what it did on each ZIP route.
                let connectCopy () =
                    withConfiguredTempDir testRoot (fun configuration ->
                        task {
                            configuration.OwnerId <- ownerId
                            configuration.OrganizationId <- organizationId
                            configuration.RepositoryId <- repositoryId
                            configuration.BranchId <- branchId
                            updateConfiguration configuration

                            let! currentStatus = readFreshConnectStatus configuration
                            let sourceGetsBefore = upstream.SourceGets
                            let cacheFillsBefore = cacheFills
                            let mutable directLookups = 0
                            let mutable directOpens = 0

                            let! sourceResult =
                                Connect.selectZipSourceWith
                                    (fun () ->
                                        directLookups <- directLookups + 1

                                        Task.FromResult<Result<UriWithSharedAccessSignature, GraceError>>(
                                            Ok(Uri("https://direct.invalid/directory-version.zip"))
                                        ))
                                    retrieval

                            let source =
                                match sourceResult with
                                | Ok source -> source
                                | Error error -> invalidOp error.Error

                            let dependencies: Connect.ZipApplicationDependencies =
                                {
                                    OpenDirectZip =
                                        fun _ _ ->
                                            directOpens <- directOpens + 1
                                            Task.FromResult(new MemoryStream(zipBytes, writable = false) :> Stream)
                                    UseCacheZip =
                                        fun cacheUri repositoryId directoryVersionId correlationId cancellationToken consume ->
                                            ConnectCache.useVerifiedZipWith
                                                cacheDependencies
                                                cacheUri
                                                repositoryId
                                                directoryVersionId
                                                correlationId
                                                cancellationToken
                                                consume
                                    StageZip =
                                        fun zipFile cancellationToken ->
                                            ConnectZipStaging.prepareInTempDirectory manifest zipFile stagingDirectory cancellationToken
                                    ApplyPreparedContent =
                                        fun preparedContent cursor force correlationId cancellationToken ->
                                            task {
                                                let! outcome =
                                                    WorkingDirectoryUpdate.Connect.run
                                                        target
                                                        currentStatus
                                                        targetStatus
                                                        preparedContent
                                                        cursor
                                                        force
                                                        correlationId
                                                        cancellationToken
                                                        WorkingDirectoryUpdate.Connect.none

                                                return Ok outcome
                                            }
                                }

                            let! result =
                                Connect.applySelectedZipWith
                                    dependencies
                                    source
                                    (string repositoryId)
                                    (string targetStatus.RootDirectoryId)
                                    "branch-event-v1:1203-cache-fill"
                                    false
                                    "connect-1203-cache-fill"
                                    CancellationToken.None

                            match result with
                            | Ok (WorkingDirectoryUpdateContracts.Outcome.Updated _) -> ()
                            | Ok outcome -> Assert.Fail($"Expected Updated, got {outcome}.")
                            | Error error -> Assert.Fail($"Unexpected Connect failure: {error.Error}")

                            workingCopyFiles configuration.RootDirectory
                            |> should equal expectedFiles

                            Directory.EnumerateFileSystemEntries(stagingDirectory)
                            |> Seq.isEmpty
                            |> should equal true

                            return
                                {
                                    SourceGets = upstream.SourceGets - sourceGetsBefore
                                    CacheFills = cacheFills - cacheFillsBefore
                                    DirectLookups = directLookups
                                    DirectOpens = directOpens
                                }
                        })

                let! cold = connectCopy ()
                let! warm = connectCopy ()

                Assert.That(cold, Is.EqualTo({ SourceGets = 1; CacheFills = 1; DirectLookups = 0; DirectOpens = 0 }), "The cold copy fills the Cache once.")
                Assert.That(warm, Is.EqualTo({ SourceGets = 0; CacheFills = 0; DirectLookups = 0; DirectOpens = 0 }), "The warm copy reuses the stored ZIP.")
                Assert.That(upstream.Redemptions, Is.EqualTo(1), "The Cache redeems one fill permit.")

                Assert.That(Environment.CurrentDirectory, Is.EqualTo(startingDirectory), "Each copy restores the starting directory.")
                Assert.That(fileHash startingConfigFile, Is.EqualTo(startingConfigHash), "The starting directory's configuration is unchanged.")
                Assert.That(fileHash startingBackupFile, Is.EqualTo(startingBackupHash), "The starting directory's configuration backup is unchanged.")
            finally
                Environment.CurrentDirectory <- processDirectory
                resetConfiguration ()
                SqliteConnection.ClearAllPools()

                if Directory.Exists(testRoot) then
                    try
                        Directory.Delete(testRoot, true)
                    with
                    | _ -> ()
        }

/// Checks, through the real in-process Grace.Cache fill route, which callers a Cache with no free place still serves.
[<NonParallelizable>]
module CacheFullTests =
    /// One ZIP the fake source can serve, with the artifact identity the Cache must verify.
    type private SourceZip = { Artifact: DirectoryVersionZipCacheArtifact; Bytes: byte array }

    /// Creates one ZIP payload for a new DirectoryVersion. The Cache checks its hash and never opens it.
    let private createSourceZip repositoryId (text: string) =
        let bytes = Encoding.UTF8.GetBytes text
        { Artifact = DirectoryVersionZipCacheArtifact.Create(repositoryId, Guid.NewGuid(), ContentAddress.computeBlake3Hex bytes); Bytes = bytes }

    /// Plays the Grace Server and the approved source. A permit reads "<ZIP name>/<caller>". The Server refuses permits
    /// from the caller "refused", and every download waits until the test releases that ZIP.
    type private HeldUpstream(zips: Map<string, SourceZip>) =
        inherit HttpMessageHandler()

        let signalPerZip () =
            zips
            |> Map.map (fun _ _ -> TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))

        let started = signalPerZip ()
        let released = signalPerZip ()
        let redeemed = System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>()
        let sourceGets = System.Collections.Concurrent.ConcurrentQueue<string>()

        let redemptionSignal permit = redeemed.GetOrAdd(permit, (fun _ -> TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)))

        /// Completes when the Cache asks the source for this ZIP.
        member _.DownloadStarted name = started[name].Task

        /// Completes when the Cache asks the Server to redeem this permit.
        member _.RedemptionAsked permit = (redemptionSignal permit).Task

        /// Lets this ZIP's download finish.
        member _.Release name = released[ name ].SetResult()

        /// Lists the ZIPs the Cache downloaded, in order.
        member _.SourceGets = sourceGets.ToArray()

        override _.SendAsync(request: HttpRequestMessage, _: CancellationToken) =
            task {
                match request.RequestUri.Host with
                | "server" ->
                    let! redemption =
                        Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<RedeemDirectoryVersionZipFillParameters>(
                            request.Content,
                            Constants.JsonSerializerOptions
                        )

                    let permitParts = redemption.Permit.Split('/')

                    (redemptionSignal redemption.Permit)
                        .TrySetResult()
                    |> ignore

                    if permitParts[1] = "refused" then
                        return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    else
                        let source: DirectoryVersionZipFillSource =
                            {
                                Artifact = zips[permitParts[0]].Artifact
                                SourceUri = $"http://source/{permitParts[0]}"
                                SourceExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5.0)
                            }

                        let response = new HttpResponseMessage(HttpStatusCode.OK)

                        response.Content <-
                            Net.Http.Json.JsonContent.Create(GraceReturnValue.Create source "cache-full", options = Constants.JsonSerializerOptions)

                        return response
                | _ ->
                    let name = request.RequestUri.AbsolutePath.TrimStart('/')
                    sourceGets.Enqueue name
                    started[ name ].TrySetResult() |> ignore
                    // The limit only stops a broken Cache from hanging the test; a passing run never reaches it.
                    do!
                        released[name]
                            .Task.WaitAsync(TimeSpan.FromSeconds 30.0)

                    let response = new HttpResponseMessage(HttpStatusCode.OK)
                    response.Content <- new ByteArrayContent(zips[name].Bytes)
                    return response
            }

    /// A Cache with one place serves callers that don't need a place: one that joins the download in progress and one
    /// whose ZIP is already stored. It still refuses a second download, and a caller whose own permit the Server refuses.
    [<Test>]
    let ``a full Cache lets permitted callers join a download and refuses a different ZIP`` () =
        task {
            let repositoryId = Guid.NewGuid()

            let zips =
                Map.ofList [ "a", createSourceZip repositoryId "ZIP a"
                             "b", createSourceZip repositoryId "ZIP b" ]

            let testRoot = Path.Combine(Path.GetTempPath(), $"grace-cache-full-{Guid.NewGuid():N}")
            Directory.CreateDirectory(testRoot) |> ignore

            try
                use upstream = new HeldUpstream(zips)
                let upstreamClient = new HttpClient(upstream, disposeHandler = false)
                use baseFactory = new WebApplicationFactory<Grace.Cache.Program>()

                use factory =
                    baseFactory.WithWebHostBuilder (fun builder ->
                        builder
                            .UseSetting("Cache:DatabasePath", Path.Combine(testRoot, "cache.db"))
                            .UseSetting("Cache:ManagedRoot", Path.Combine(testRoot, "managed"))
                            .UseSetting("GRACE_SERVER_URI", "http://server/")
                            .UseSetting("GRACE_CACHE_MAX_CONCURRENT_FILLS", "1")
                            .ConfigureServices(
                                Action<IServiceCollection> (fun services ->
                                    services.AddSingleton<HttpClient>(upstreamClient)
                                    |> ignore)
                            )
                        |> ignore)

                use cacheClient = new HttpClient(factory.Server.CreateHandler(), BaseAddress = Uri("http://127.0.0.1/"))

                // Asks the Cache to fill one ZIP for one caller and returns the HTTP status.
                let fill name caller =
                    task {
                        let artifact = zips[name].Artifact

                        use content =
                            Net.Http.Json.JsonContent.Create(
                                { Grace.Cache.CacheFillRequest.Permit = $"{name}/{caller}" },
                                options = Constants.JsonSerializerOptions
                            )

                        use! response =
                            cacheClient.PostAsync($"repositories/{artifact.RepositoryId}/directory-version-zips/{artifact.DirectoryVersionId}/fill", content)

                        return response.StatusCode
                    }

                let first = fill "a" "first"
                let! _ = Task.WhenAny(first, upstream.DownloadStarted "a")
                let joining = fill "a" "joining"
                let! _ = Task.WhenAny(joining, upstream.RedemptionAsked "a/joining")
                Assert.That(joining.IsCompleted, Is.False, "A caller for the ZIP being downloaded waits for it instead of being refused.")

                let! refusedPermit = fill "a" "refused"
                let! differentZip = fill "b" "first"

                Assert.That(refusedPermit, Is.EqualTo(HttpStatusCode.Forbidden), "A caller can't join on someone else's permit.")
                Assert.That(differentZip, Is.EqualTo(HttpStatusCode.TooManyRequests), "A second download needs its own place.")

                upstream.Release "a"
                let! firstStatus = first
                let! joiningStatus = joining
                Assert.That(firstStatus, Is.EqualTo(HttpStatusCode.NoContent), "The first caller gets the ZIP.")
                Assert.That(joiningStatus, Is.EqualTo(HttpStatusCode.NoContent), "A caller with its own permit joins the download in progress.")

                let retried = fill "b" "retry"
                let! _ = Task.WhenAny(retried, upstream.DownloadStarted "b")
                let! storedZip = fill "a" "later"
                Assert.That(storedZip, Is.EqualTo(HttpStatusCode.NoContent), "A stored ZIP needs no place.")

                upstream.Release "b"
                let! retriedStatus = retried
                Assert.That(retriedStatus, Is.EqualTo(HttpStatusCode.NoContent), "The refused ZIP downloads once the place is free.")
                Assert.That(upstream.SourceGets, Is.EqualTo([| "a"; "b" |]), "Each ZIP is downloaded once.")
            finally
                SqliteConnection.ClearAllPools()

                if Directory.Exists(testRoot) then
                    try
                        Directory.Delete(testRoot, true)
                    with
                    | _ -> ()
        }
