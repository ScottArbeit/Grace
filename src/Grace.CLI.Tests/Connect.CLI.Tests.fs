namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Cache
open Grace.Shared.Utilities
open Grace.Types.ArtifactGrant
open Grace.Types.Common
open Grace.Types.Branch
open Grace.Types.Reference
open Microsoft.Data.Sqlite
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.IO.Compression
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Blake3

/// Groups connect coverage for the CLI test project.
[<NonParallelizable>]
module ConnectTests =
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

    /// Runs an asynchronous Connect producer-path test in an isolated repository and restores global CLI state.
    let private withConfiguredTempDir action =
        task {
            let tempDir = Path.Combine(Path.GetTempPath(), $"grace-connect-tests-{Guid.NewGuid():N}")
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

    /// Supplies one immutable in-memory prepared-content reader.
    type private ByteReader(path: string, bytes: byte array) =
        interface WorkingDirectoryUpdateContracts.IPreparedContentReader with
            member _.FilePaths = [ path ]
            member _.OpenReadAsync(_, _) = Task.FromResult(new MemoryStream(bytes, writable = false) :> Stream)
            member _.Dispose() = ()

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

    /// Creates the Server preparation required before the first Cache artifact GET.
    let private cachePreparation repositoryId directoryVersionId (bytes: byte array) =
        let artifact = DirectoryVersionZipCacheArtifact.Create(repositoryId, directoryVersionId, Hasher.Hash(bytes).ToString())

        {
            Artifact = artifact
            ArtifactGrant = "connect-cache-grant"
            ArtifactGrantExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5.0)
            Permit = "unused-cache-hit-permit"
            PermitExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1.0)
            RedemptionBytes = "unused"
        }

    /// Creates a complete one-file target status and its exact root metadata.
    let private oneFileStatus (configuration: GraceConfiguration) (path: string) (bytes: byte array) =
        let sha256, blake3 = hashes bytes

        let file = LocalFileVersion.CreateWithHashes (RelativePath path) sha256 blake3 false (int64 bytes.Length) (getCurrentInstant ()) true DateTime.UtcNow

        let entries =
            [|
                Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
            |]

        let root =
            LocalDirectoryVersion.CreateWithHashes
                (DirectoryVersionId.NewGuid())
                configuration.OwnerId
                configuration.OrganizationId
                configuration.RepositoryId
                (RelativePath Constants.RootDirectoryPath)
                (Services.computeSha256ForDirectoryEntries (RelativePath Constants.RootDirectoryPath) entries)
                (Services.computeBlake3ForDirectory (RelativePath Constants.RootDirectoryPath) entries)
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| file |]))
                file.Size
                DateTime.UtcNow

        let index = GraceIndex()
        index[root.DirectoryVersionId] <- root

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = root.DirectoryVersionId
            RootDirectorySha256Hash = root.Sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        },
        root,
        file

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

    /// Creates exact prepared bytes and the matching private WDU target for one Connect transaction.
    let private createConnectInput configuration path bytes =
        task {
            let targetStatus, _, targetFile = oneFileStatus configuration path bytes

            let manifest =
                WorkingDirectoryUpdateContracts.PreparedManifest.create [ WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(
                                                                              targetFile.RelativePath,
                                                                              targetFile.Sha256Hash,
                                                                              targetFile.Blake3Hash
                                                                          ) ]
                |> required

            let! preparedResult = WorkingDirectoryUpdateContracts.PreparedContent.create manifest (new ByteReader(path, bytes)) CancellationToken.None

            let target =
                WorkingDirectoryUpdateContracts.Target.create
                    configuration.RepositoryId
                    configuration.BranchId
                    targetStatus.RootDirectoryId
                    targetStatus.RootDirectorySha256Hash
                    targetStatus.RootDirectoryBlake3Hash
                |> required

            return targetStatus, targetFile, target, (preparedResult |> required)
        }

    /// Connect routes exact prepared bytes and its initial cursor through one terminal WDU transaction.
    [<Test>]
    let ``connect WDU force replaces only the selected path and atomically records its cursor`` () =
        withConfiguredTempDir (fun configuration ->
            task {
                let selectedPath = "selected.txt"
                let selectedBytes = Encoding.UTF8.GetBytes("selected bytes")
                let unrelatedBytes = Encoding.UTF8.GetBytes("unrelated bytes")
                let! targetStatus, targetFile, target, prepared = createConnectInput configuration selectedPath selectedBytes
                let! currentStatus = readFreshConnectStatus configuration
                File.WriteAllText(Path.Combine(configuration.RootDirectory, selectedPath), "conflicting bytes")
                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "unrelated.txt"), unrelatedBytes)

                let initialCursor = "branch-event-v1:845"

                let! outcome =
                    WorkingDirectoryUpdate.Connect.run
                        target
                        currentStatus
                        targetStatus
                        prepared
                        initialCursor
                        true
                        "connect-845"
                        CancellationToken.None
                        WorkingDirectoryUpdate.Connect.none

                match outcome with
                | WorkingDirectoryUpdateContracts.Outcome.Updated _ -> ()
                | other -> Assert.Fail($"Expected Connect WDU Updated, got {other}.")

                File.ReadAllBytes(Path.Combine(configuration.RootDirectory, selectedPath))
                |> should equal selectedBytes

                File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "unrelated.txt"))
                |> should equal unrelatedBytes

                let! persistedStatus = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                WorkingDirectoryUpdate.LocalApplication.statusFingerprintMatches targetStatus persistedStatus
                |> should equal true

                persistedStatus.RootDirectoryId
                |> should equal targetStatus.RootDirectoryId

                persistedStatus.RootDirectorySha256Hash
                |> should equal targetStatus.RootDirectorySha256Hash

                persistedStatus.RootDirectoryBlake3Hash
                |> should equal targetStatus.RootDirectoryBlake3Hash

                let objectPath =
                    Path.Combine(
                        configuration.ObjectDirectory,
                        string targetFile.RelativePath,
                        Services.getLocalObjectCacheFileName targetFile.RelativePath targetFile.Sha256Hash targetFile.Blake3Hash
                    )

                File.ReadAllBytes(objectPath)
                |> should equal selectedBytes

                let! objectMetadataCommitted = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile targetStatus.RootDirectoryId

                objectMetadataCommitted |> should equal true

                let! fileMetadataCommitted = LocalStateDb.isFileVersionInObjectCache configuration.GraceStatusFile targetFile

                fileMetadataCommitted |> should equal true

                let! boundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                boundary
                |> should
                    equal
                    (Some
                        { ReferenceMaterializationBoundaryDto.Default with
                            RepositoryId = configuration.RepositoryId
                            BranchId = configuration.BranchId
                            DirectoryId = targetStatus.RootDirectoryId
                            Sha256Hash = targetStatus.RootDirectorySha256Hash
                            Blake3Hash = targetStatus.RootDirectoryBlake3Hash
                            EventCursor = initialCursor
                        })

                let localRootScope =
                    WorkingDirectoryUpdateContracts.LocalRootScope.create configuration.RootDirectory
                    |> required

                let operation =
                    WorkingDirectoryUpdateContracts.Operation.connectBootstrap target initialCursor localRootScope
                    |> required

                let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation

                completion
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)
            })

    /// Connect without force rejects an exact untracked conflict without changing unrelated local content or terminal state.
    [<Test>]
    let ``connect WDU without force rejects the selected conflict and preserves local state`` () =
        withConfiguredTempDir (fun configuration ->
            task {
                let selectedPath = "selected.txt"
                let conflictingBytes = Encoding.UTF8.GetBytes("conflicting bytes")
                let unrelatedBytes = Encoding.UTF8.GetBytes("unrelated bytes")
                let! targetStatus, _, target, prepared = createConnectInput configuration selectedPath (Encoding.UTF8.GetBytes("selected bytes"))
                let! currentStatus = readFreshConnectStatus configuration
                let initialCursor = "branch-event-v1:846"

                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, selectedPath), conflictingBytes)
                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "unrelated.txt"), unrelatedBytes)

                let! outcome =
                    WorkingDirectoryUpdate.Connect.run
                        target
                        currentStatus
                        targetStatus
                        prepared
                        initialCursor
                        false
                        "connect-846"
                        CancellationToken.None
                        WorkingDirectoryUpdate.Connect.none

                match outcome with
                | WorkingDirectoryUpdateContracts.Outcome.Rejected _ -> ()
                | other -> Assert.Fail($"Expected Connect WDU Rejected, got {other}.")

                File.ReadAllBytes(Path.Combine(configuration.RootDirectory, selectedPath))
                |> should equal conflictingBytes

                File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "unrelated.txt"))
                |> should equal unrelatedBytes

                let! persistedStatus = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                WorkingDirectoryUpdate.LocalApplication.statusFingerprintMatches currentStatus persistedStatus
                |> should equal true

                persistedStatus.RootDirectoryId
                |> should equal currentStatus.RootDirectoryId

                let! boundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                boundary |> should equal None

                let! objectMetadataCommitted = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile targetStatus.RootDirectoryId

                objectMetadataCommitted |> should equal false
            })

    /// Connect force never recursively deletes unrelated content nested under an exact target collision.
    [<Test>]
    let ``connect WDU force rejects a nonempty target directory and preserves its contents`` () =
        withConfiguredTempDir (fun configuration ->
            task {
                let selectedPath = "selected.txt"
                let nestedBytes = Encoding.UTF8.GetBytes("keep nested content")
                let! targetStatus, _, target, prepared = createConnectInput configuration selectedPath (Encoding.UTF8.GetBytes("selected bytes"))
                let! currentStatus = readFreshConnectStatus configuration
                let selectedDirectory = Path.Combine(configuration.RootDirectory, selectedPath)

                Directory.CreateDirectory(selectedDirectory)
                |> ignore

                File.WriteAllBytes(Path.Combine(selectedDirectory, "keep.txt"), nestedBytes)

                let! outcome =
                    WorkingDirectoryUpdate.Connect.run
                        target
                        currentStatus
                        targetStatus
                        prepared
                        "branch-event-v1:846-force"
                        true
                        "connect-846-force"
                        CancellationToken.None
                        WorkingDirectoryUpdate.Connect.none

                match outcome with
                | WorkingDirectoryUpdateContracts.Outcome.Rejected _ -> ()
                | other -> Assert.Fail($"Expected Connect WDU Rejected, got {other}.")

                Directory.Exists(selectedDirectory)
                |> should equal true

                File.ReadAllBytes(Path.Combine(selectedDirectory, "keep.txt"))
                |> should equal nestedBytes

                let! persistedStatus = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                persistedStatus.RootDirectoryId
                |> should equal currentStatus.RootDirectoryId
            })

    /// A failure at the Connect commit boundary leaves status, object metadata, cursor, and completion uncommitted together.
    [<Test>]
    let ``connect WDU commits no terminal facts when the atomic commit fails`` () =
        withConfiguredTempDir (fun configuration ->
            task {
                let selectedPath = "selected.txt"
                let selectedBytes = Encoding.UTF8.GetBytes("selected bytes")
                let! targetStatus, targetFile, target, prepared = createConnectInput configuration selectedPath selectedBytes
                let! currentStatus = readFreshConnectStatus configuration
                let initialCursor = "branch-event-v1:847"

                let failureInjection =
                    { WorkingDirectoryUpdate.Connect.none with
                        ThrowAt =
                            fun point ->
                                if point = WorkingDirectoryUpdate.Connect.BeforeCommit then
                                    raise (InvalidOperationException("connect-before-commit"))
                    }

                let! outcome =
                    WorkingDirectoryUpdate.Connect.run
                        target
                        currentStatus
                        targetStatus
                        prepared
                        initialCursor
                        false
                        "connect-847"
                        CancellationToken.None
                        failureInjection

                match outcome with
                | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure ->
                    WorkingDirectoryUpdateContracts.Failure.reason failure
                    |> should contain "connect-before-commit"
                | other -> Assert.Fail($"Expected Connect WDU UpdateIncomplete, got {other}.")

                File.ReadAllBytes(Path.Combine(configuration.RootDirectory, selectedPath))
                |> should equal selectedBytes

                let! persistedStatus = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                WorkingDirectoryUpdate.LocalApplication.statusFingerprintMatches currentStatus persistedStatus
                |> should equal true

                persistedStatus.RootDirectoryId
                |> should equal currentStatus.RootDirectoryId

                let! boundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                boundary |> should equal None

                let! objectMetadataCommitted = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile targetStatus.RootDirectoryId

                objectMetadataCommitted |> should equal false

                let! fileMetadataCommitted = LocalStateDb.isFileVersionInObjectCache configuration.GraceStatusFile targetFile

                fileMetadataCommitted |> should equal false

                let localRootScope =
                    WorkingDirectoryUpdateContracts.LocalRootScope.create configuration.RootDirectory
                    |> required

                let operation =
                    WorkingDirectoryUpdateContracts.Operation.connectBootstrap target initialCursor localRootScope
                    |> required

                let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation

                completion |> should equal None
            })

    /// Cache-required Connect composes one Cache GET, real ZIP staging, and one force-aware WDU transaction.
    [<Test>]
    let ``cache required Connect stages and applies one verified ZIP without Direct retrieval`` () =
        withConfiguredTempDir (fun configuration ->
            task {
                let selectedPath = "selected.txt"
                let selectedBytes = Encoding.UTF8.GetBytes("cache selected bytes")
                let targetStatus, _, targetFile = oneFileStatus configuration selectedPath selectedBytes
                let! currentStatus = readFreshConnectStatus configuration

                let manifest =
                    WorkingDirectoryUpdateContracts.PreparedManifest.create [ WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(
                                                                                  targetFile.RelativePath,
                                                                                  targetFile.Sha256Hash,
                                                                                  targetFile.Blake3Hash
                                                                              ) ]
                    |> required

                let target =
                    WorkingDirectoryUpdateContracts.Target.create
                        configuration.RepositoryId
                        configuration.BranchId
                        targetStatus.RootDirectoryId
                        targetStatus.RootDirectorySha256Hash
                        targetStatus.RootDirectoryBlake3Hash
                    |> required

                let cacheUri = Uri("http://localhost:5341/")
                let eventCursor = "branch-event-v1:1031-cache"
                let correlationId = "connect-1031-cache-composition"
                let stagingDirectory = Path.Combine(Path.GetTempPath(), $"grace-cache-connect-composition-{Guid.NewGuid():N}")

                Directory.CreateDirectory(stagingDirectory)
                |> ignore

                File.WriteAllText(Path.Combine(configuration.RootDirectory, selectedPath), "conflicting Direct-era bytes")

                let mutable cacheGetCount = 0
                let mutable directLookupCount = 0
                let mutable directOpenCount = 0
                let mutable workingDirectoryUpdateCount = 0
                let mutable observedCursor = String.Empty
                let mutable observedForce = false
                let cacheBytes = createZip [ selectedPath, selectedBytes ]
                let preparation = cachePreparation configuration.RepositoryId targetStatus.RootDirectoryId cacheBytes
                let publicKey = P256PublicJwk.Create("cache-x", "cache-y")

                try
                    let cacheDependencies: ConnectCache.Dependencies =
                        {
                            Send =
                                fun request _ ->
                                    task {
                                        cacheGetCount <- cacheGetCount + 1

                                        request.Method |> should equal HttpMethod.Get

                                        if request.RequestUri.AbsolutePath = "/fill-public-key" then
                                            return jsonResponse publicKey
                                        else
                                            request.RequestUri.AbsolutePath
                                            |> should equal $"/repositories/{configuration.RepositoryId}/directory-version-zips/{targetStatus.RootDirectoryId}"

                                            return zipResponse cacheBytes
                                    }
                            Prepare = fun _ -> Task.FromResult(Ok(GraceReturnValue.Create preparation correlationId))
                            StartTimer = fun () -> fun () -> TimeSpan.Zero
                            Delay = fun _ _ -> Task.CompletedTask
                            UtcNow = fun () -> DateTimeOffset.UtcNow
                        }

                    let! sourceResult =
                        Connect.selectZipSourceWith
                            (fun () ->
                                directLookupCount <- directLookupCount + 1

                                Task.FromResult<Result<UriWithSharedAccessSignature, GraceError>>(
                                    Error(GraceError.Create "unexpected Direct ZIP lookup" correlationId)
                                ))
                            (ConnectCache.Required cacheUri)

                    let source =
                        match sourceResult with
                        | Ok source -> source
                        | Error error -> invalidOp error.Error

                    let dependencies: Connect.ZipApplicationDependencies =
                        {
                            OpenDirectZip =
                                fun _ _ ->
                                    directOpenCount <- directOpenCount + 1
                                    Task.FromException<Stream>(InvalidOperationException("unexpected Direct ZIP open"))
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
                                fun zipFile cancellationToken -> ConnectZipStaging.prepareInTempDirectory manifest zipFile stagingDirectory cancellationToken
                            ApplyPreparedContent =
                                fun preparedContent cursor force correlationId cancellationToken ->
                                    task {
                                        workingDirectoryUpdateCount <- workingDirectoryUpdateCount + 1
                                        observedCursor <- cursor
                                        observedForce <- force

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
                            (string configuration.RepositoryId)
                            (string targetStatus.RootDirectoryId)
                            eventCursor
                            true
                            correlationId
                            CancellationToken.None

                    match result with
                    | Ok (WorkingDirectoryUpdateContracts.Outcome.Updated _) -> ()
                    | Ok outcome -> Assert.Fail($"Expected Cache composition Updated, got {outcome}.")
                    | Error error -> Assert.Fail($"Unexpected Cache composition failure: {error.Error}")

                    File.ReadAllBytes(Path.Combine(configuration.RootDirectory, selectedPath))
                    |> should equal selectedBytes

                    let! persistedStatus = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                    WorkingDirectoryUpdate.LocalApplication.statusFingerprintMatches targetStatus persistedStatus
                    |> should equal true

                    let! boundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                    boundary
                    |> Option.map (fun value -> value.EventCursor)
                    |> should equal (Some eventCursor)

                    cacheGetCount |> should equal 2
                    directLookupCount |> should equal 0
                    directOpenCount |> should equal 0
                    workingDirectoryUpdateCount |> should equal 1
                    observedCursor |> should equal eventCursor
                    observedForce |> should equal true

                    Directory.EnumerateFileSystemEntries(stagingDirectory)
                    |> Seq.isEmpty
                    |> should equal true
                finally
                    if Directory.Exists(stagingDirectory) then
                        Directory.Delete(stagingDirectory, recursive = true)
            })

    /// Invalid Cache ZIP bytes are removed by real staging before WDU or Direct retrieval can run.
    [<Test>]
    let ``cache required Connect cleans an invalid ZIP without WDU or Direct retrieval`` () =
        withConfiguredTempDir (fun configuration ->
            task {
                let selectedPath = "selected.txt"
                let selectedBytes = Encoding.UTF8.GetBytes("expected selected bytes")
                let targetStatus, _, targetFile = oneFileStatus configuration selectedPath selectedBytes

                let manifest =
                    WorkingDirectoryUpdateContracts.PreparedManifest.create [ WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(
                                                                                  targetFile.RelativePath,
                                                                                  targetFile.Sha256Hash,
                                                                                  targetFile.Blake3Hash
                                                                              ) ]
                    |> required

                let cacheUri = Uri("http://localhost:5341/")
                let correlationId = "connect-1031-invalid-cache-zip"
                let stagingDirectory = Path.Combine(Path.GetTempPath(), $"grace-cache-connect-invalid-{Guid.NewGuid():N}")

                Directory.CreateDirectory(stagingDirectory)
                |> ignore

                let mutable directLookupCount = 0
                let mutable directOpenCount = 0
                let mutable workingDirectoryUpdateCount = 0
                let invalidBytes = Encoding.UTF8.GetBytes("not a ZIP archive")
                let preparation = cachePreparation configuration.RepositoryId targetStatus.RootDirectoryId invalidBytes
                let publicKey = P256PublicJwk.Create("cache-x", "cache-y")

                try
                    let cacheDependencies: ConnectCache.Dependencies =
                        {
                            Send =
                                fun request _ ->
                                    if request.RequestUri.AbsolutePath = "/fill-public-key" then
                                        Task.FromResult(jsonResponse publicKey)
                                    else
                                        Task.FromResult(zipResponse invalidBytes)
                            Prepare = fun _ -> Task.FromResult(Ok(GraceReturnValue.Create preparation correlationId))
                            StartTimer = fun () -> fun () -> TimeSpan.Zero
                            Delay = fun _ _ -> Task.CompletedTask
                            UtcNow = fun () -> DateTimeOffset.UtcNow
                        }

                    let! sourceResult =
                        Connect.selectZipSourceWith
                            (fun () ->
                                directLookupCount <- directLookupCount + 1

                                Task.FromResult<Result<UriWithSharedAccessSignature, GraceError>>(
                                    Error(GraceError.Create "unexpected Direct ZIP lookup" correlationId)
                                ))
                            (ConnectCache.Required cacheUri)

                    let source =
                        match sourceResult with
                        | Ok source -> source
                        | Error error -> invalidOp error.Error

                    let dependencies: Connect.ZipApplicationDependencies =
                        {
                            OpenDirectZip =
                                fun _ _ ->
                                    directOpenCount <- directOpenCount + 1
                                    Task.FromException<Stream>(InvalidOperationException("unexpected Direct ZIP open"))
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
                                fun zipFile cancellationToken -> ConnectZipStaging.prepareInTempDirectory manifest zipFile stagingDirectory cancellationToken
                            ApplyPreparedContent =
                                fun _ _ _ _ _ ->
                                    workingDirectoryUpdateCount <- workingDirectoryUpdateCount + 1

                                    Task.FromException<Result<WorkingDirectoryUpdateContracts.Outcome, GraceError>>(
                                        InvalidOperationException("unexpected WDU invocation")
                                    )
                        }

                    let! result =
                        Connect.applySelectedZipWith
                            dependencies
                            source
                            (string configuration.RepositoryId)
                            (string targetStatus.RootDirectoryId)
                            "branch-event-v1:1031-invalid"
                            true
                            correlationId
                            CancellationToken.None

                    match result with
                    | Ok outcome -> Assert.Fail($"Expected invalid Cache ZIP rejection, got {outcome}.")
                    | Error error ->
                        error.Error
                        |> should contain "Connect zip staging failed"

                    directLookupCount |> should equal 0
                    directOpenCount |> should equal 0
                    workingDirectoryUpdateCount |> should equal 0

                    Directory.EnumerateFileSystemEntries(stagingDirectory)
                    |> Seq.isEmpty
                    |> should equal true
                finally
                    if Directory.Exists(stagingDirectory) then
                        Directory.Delete(stagingDirectory, recursive = true)
            })

    /// A no-download Connect never enters the retrieval path that can persist a remote boundary.
    [<Test>]
    let ``connect no download does not invoke materialization`` () =
        task {
            let mutable invoked = false

            let! result =
                Connect.retrieveWhenRequested false (fun () ->
                    invoked <- true
                    Task.FromResult 0)

            Assert.That(result, Is.EqualTo(None))
            Assert.That(invoked, Is.False)
        }

    /// Sets ansi console output needed by the test scenario.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Captures console output while the supplied command runs.
    let private captureOutput (run: unit -> int) =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            let exitCode = run ()
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

    /// Runs with captured output for test scenarios.
    let private runWithCapturedOutput (args: string array) = captureOutput (fun () -> GraceCommand.main args)

    /// Runs the supplied action in a new directory below the parent, then restores the working directory and deletes it.
    /// Refuses to start when Connect would find a configuration in a parent directory, which could belong to a user's workspace.
    let private withTempDirUnder parent (action: string -> unit) =
        let tempDir = Path.Combine(parent, $"grace-cli-tests-{Guid.NewGuid():N}")
        Directory.CreateDirectory(tempDir) |> ignore
        let originalDir = Environment.CurrentDirectory

        try
            Environment.CurrentDirectory <- tempDir

            if configurationFileExists () then
                invalidOp $"A parent directory of '{tempDir}' has a Grace configuration. Set TEMP to a directory outside every Grace workspace."

            action tempDir
        finally
            Environment.CurrentDirectory <- originalDir

            if Directory.Exists(tempDir) then
                // Connect leases are in the user's Grace directory, so deleting the test's root does not remove them.
                for root in Array.append [| tempDir |] (Directory.GetDirectories tempDir) do
                    try
                        File.Delete(WorkingDirectoryUpdateCoordination.Lease.connectPath root)
                    with
                    | :? DirectoryNotFoundException -> ()

                try
                    Directory.Delete(tempDir, true)
                with
                | _ -> ()

    /// Runs the supplied action with temp dir applied.
    let private withTempDir (action: string -> unit) = withTempDirUnder (Path.GetTempPath()) action

    /// Gets grace config path needed by the test scenario.
    let private getGraceConfigPath root = Path.Combine(root, ".grace", "graceconfig.json")

    /// Lists every path below a root with its content hash, so a test can compare the whole directory before and after a command.
    let private directorySnapshot root =
        // Pooled connections keep grace-local.db open after a command finishes.
        SqliteConnection.ClearAllPools()

        Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
        |> Array.map (fun path ->
            let content =
                if Directory.Exists path then
                    "directory"
                else
                    ContentAddress.computeBlake3Hex (File.ReadAllBytes path)

            $"{Path.GetRelativePath(root, path)}={content}")
        |> Array.sort

    /// Describes the Repository that the loopback server offers to one Connect test.
    type private ConnectServer =
        {
            Uri: string
            Owner: Grace.Types.Owner.OwnerDto
            Organization: Grace.Types.Organization.OrganizationDto
            Repository: Grace.Types.Repository.RepositoryDto
            View: ConnectReadDto
            Bytes: byte array
            Requests: List<string>
        }

        /// Counts the requests already received for one API route.
        member this.Count route =
            this.Requests
            |> Seq.filter (fun request -> request = route)
            |> Seq.length

    /// Serves one Repository with the named files from loopback, so Connect runs its real SDK calls, downloads and working-directory update offline.
    /// `refuse` receives each route with its request count, including this request, and can return a failure for it.
    let private withConnectServerFor fileNames filtered (refuse: string -> int -> (HttpStatusCode * GraceError) option) (action: ConnectServer -> unit) =
        let bytes = Encoding.UTF8.GetBytes "permitted bytes"

        let file path =
            FileVersion.CreateWithHashes
                path
                (Convert.ToHexStringLower(SHA256.HashData bytes))
                (ContentAddress.computeBlake3Hex bytes)
                ""
                true
                (int64 bytes.Length)

        let files = fileNames |> Array.map file

        let entries =
            files
            |> Array.map (fun file -> Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)

        let owner = { Grace.Types.Owner.OwnerDto.Default with OwnerId = Guid.NewGuid(); OwnerName = "owner" }

        let organization =
            { Grace.Types.Organization.OrganizationDto.Default with
                OrganizationId = Guid.NewGuid()
                OrganizationName = "organization"
                OwnerId = owner.OwnerId
            }

        let repository =
            { Grace.Types.Repository.RepositoryDto.Default with
                OwnerId = owner.OwnerId
                OrganizationId = organization.OrganizationId
                RepositoryId = Guid.NewGuid()
                RepositoryName = "reader"
                DefaultBranchName = "main"
                ObjectStorageProvider = ObjectStorageProvider.AzureBlobStorage
            }

        let rootVersion =
            DirectoryVersion.CreateWithHashes
                (Guid.NewGuid())
                owner.OwnerId
                organization.OrganizationId
                repository.RepositoryId
                Constants.RootDirectoryPath
                (Services.computeSha256ForDirectoryEntries Constants.RootDirectoryPath entries)
                (Services.computeBlake3ForDirectory Constants.RootDirectoryPath entries)
                (List<DirectoryVersionId>())
                (List<FileVersion>(files))
                (files |> Array.sumBy (fun file -> file.Size))

        let view: ConnectReadDto =
            {
                BranchName = "main"
                ReferenceId = Guid.NewGuid()
                Boundary =
                    { ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = repository.RepositoryId
                        BranchId = Guid.NewGuid()
                        DirectoryId = rootVersion.DirectoryVersionId
                        Sha256Hash = rootVersion.Sha256Hash
                        Blake3Hash = rootVersion.Blake3Hash
                        EventCursor = "branch-event-v1:1201"
                    }
                Filtered = filtered
                RelativeDirectories = [| "." |]
                Files = files
            }

        let zip =
            files
            |> Array.toList
            |> List.map (fun file -> string file.RelativePath, bytes)
            |> createZip

        use port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)
        port.Start()
        let uri = $"http://127.0.0.1:{(port.LocalEndpoint :?> IPEndPoint).Port}"
        port.Stop()
        use listener = new HttpListener()
        listener.Prefixes.Add(uri + "/")
        listener.Start()
        use stop = new CancellationTokenSource()

        let connectServer =
            { Uri = uri; Owner = owner; Organization = organization; Repository = repository; View = view; Bytes = bytes; Requests = List<string>() }

        let server =
            task {
                try
                    while not stop.IsCancellationRequested do
                        let! context = listener.GetContextAsync().WaitAsync(stop.Token)
                        use response = context.Response
                        // Disposing a managed HttpListener response closes its socket; advertise that so clients never reuse it.
                        response.KeepAlive <- false
                        let request = context.Request
                        let route = request.Url.AbsolutePath.ToLowerInvariant()
                        connectServer.Requests.Add route
                        do! request.InputStream.CopyToAsync(Stream.Null)
                        response.ContentType <- "application/json"

                        /// Serializes one successful SDK response.
                        let envelope value = Encoding.UTF8.GetBytes(serialize (GraceReturnValue.Create value "loopback"))

                        /// Answers the Azure Blob client's ranged reads.
                        let blob (content: byte array) =
                            response.ContentType <- "application/octet-stream"
                            response.Headers[ "ETag" ] <- "\"loopback\""
                            response.Headers[ "Last-Modified" ] <- "Tue, 01 Jan 2030 00:00:00 GMT"
                            response.Headers[ "x-ms-blob-type" ] <- "BlockBlob"

                            if request.HttpMethod = "GET" then
                                response.StatusCode <- 206
                                response.Headers[ "Content-Range" ] <- $"bytes 0-{content.Length - 1}/{content.Length}"

                            content

                        let body =
                            match refuse route (connectServer.Count route) with
                            | Some (status, error) ->
                                response.StatusCode <- int status
                                Encoding.UTF8.GetBytes(serialize error)
                            | None ->
                                match route with
                                | "/owner/get" -> envelope owner
                                | "/organization/get" -> envelope organization
                                | "/repository/get" -> envelope repository
                                | "/libraries/catalog/get" ->
                                    envelope (
                                        Grace.Types.Library.LibraryCatalogDto.CreateInitial(repository.RepositoryId, NodaTime.Instant.MinValue, "loopback")
                                    )
                                | "/branch/get" -> envelope { BranchDto.Default with BranchId = view.Boundary.BranchId; BranchName = view.BranchName }
                                | "/branch/getconnect" -> envelope view
                                | "/directory/getdirectoryversionsrecursive" ->
                                    envelope [| { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = rootVersion } |]
                                | "/directory/getzipfile" -> envelope (Uri(uri + "/download/zip"))
                                | "/storage/getdownloaduri" ->
                                    response.ContentType <- "text/plain"
                                    Encoding.UTF8.GetBytes(uri + "/download/file")
                                | "/download/file" -> blob bytes
                                | "/download/zip" -> blob zip
                                | _ ->
                                    response.StatusCode <- 404
                                    Array.empty

                        response.ContentLength64 <- int64 body.Length

                        if request.HttpMethod <> "HEAD" then
                            do! response.OutputStream.WriteAsync(body, 0, body.Length)
                with
                | :? OperationCanceledException when stop.IsCancellationRequested -> ()
            }

        let savedToken = Environment.GetEnvironmentVariable("GRACE_TOKEN")
        let savedServer = Environment.GetEnvironmentVariable("GRACE_SERVER_URI")

        try
            Environment.SetEnvironmentVariable("GRACE_TOKEN", Grace.Types.PersonalAccessToken.formatToken "reader" (Guid.NewGuid()) (Array.zeroCreate 32))
            Environment.SetEnvironmentVariable("GRACE_SERVER_URI", uri)
            action connectServer
        finally
            Environment.SetEnvironmentVariable("GRACE_TOKEN", savedToken)
            Environment.SetEnvironmentVariable("GRACE_SERVER_URI", savedServer)
            resetConfiguration ()
            SqliteConnection.ClearAllPools()
            stop.Cancel()
            server.GetAwaiter().GetResult()

    /// Serves a Repository with two files, which is enough for every test that does not interrupt an update.
    let private withConnectServer filtered refuse action = withConnectServerFor [| "one.bin"; "two.bin" |] filtered refuse action

    /// Builds the Connect arguments that select the loopback Repository.
    let private connectArguments (server: ConnectServer) =
        [|
            "--output"
            "Json"
            "connect"
            "--owner-id"
            string server.Owner.OwnerId
            "--organization-id"
            string server.Organization.OrganizationId
            "--repository-id"
            string server.Repository.RepositoryId
            "--server-address"
            server.Uri
        |]

    /// Writes an earlier configuration, its backup and an object file, and returns the configuration.
    let private writeEarlierConfiguration root =
        let earlier = GraceConfiguration(ServerUri = "http://127.0.0.1:1", LineEndings = "CrLf", RepositoryName = "earlier")
        let objects = Path.Combine(root, ".grace", "objects", "prior")
        Directory.CreateDirectory(objects) |> ignore
        File.WriteAllText(Path.Combine(objects, "keep"), "earlier object")
        saveConfigFile (getGraceConfigPath root) earlier
        File.WriteAllText(getGraceConfigPath root + ".backup", "earlier backup")
        earlier

    /// Runs Connect with a cancellation token, which GraceCommand.main does not accept.
    let private connectWithToken (arguments: string array) cancellationToken =
        captureOutput (fun () ->
            let parsed = GraceCommand.fullRootCommand.Value.Parse arguments

            Connect
                .Connect()
                .InvokeAsync(parsed, cancellationToken)
                .GetAwaiter()
                .GetResult())

    /// Connect uses a configuration found in any parent directory, so a test must stop before it can reach a user's workspace.
    [<Test>]
    let ``test directory below a configured directory is refused before Connect runs`` () =
        withTempDir (fun ancestor ->
            withConnectServer
                false
                (fun _ _ -> None)
                (fun server ->
                    writeEarlierConfiguration ancestor |> ignore
                    let before = directorySnapshot ancestor

                    let refusal =
                        try
                            withTempDirUnder ancestor (fun _ ->
                                Array.append
                                    (connectArguments server)
                                    [|
                                        "--retrieve-default-branch"
                                        "false"
                                    |]
                                |> runWithCapturedOutput
                                |> ignore)

                            None
                        with
                        | :? InvalidOperationException as ex -> Some ex.Message

                    Assert.Multiple (fun () ->
                        Assert.That(directorySnapshot ancestor, Is.EqualTo before, "The test changed the configured parent directory.")
                        Assert.That(server.Requests, Is.Empty, "Connect ran below a configured parent directory.")
                        Assert.That(refusal |> Option.defaultValue "", Does.Contain "parent directory")
                        Assert.That(Environment.CurrentDirectory, Is.EqualTo ancestor))))

    /// A failure before selection writes nothing, with or without an earlier configuration, and the same command then succeeds.
    [<TestCase("sign-in", true, false)>]
    [<TestCase("sign-in", true, true)>]
    [<TestCase("sign-in", false, false)>]
    [<TestCase("/repository/get", true, false)>]
    [<TestCase("/repository/get", true, true)>]
    [<TestCase("/repository/get", false, false)>]
    [<TestCase("/repository/get", false, true)>]
    [<TestCase("/branch/getconnect", true, false)>]
    [<TestCase("/branch/getconnect", true, true)>]
    [<TestCase("/branch/get", false, false)>]
    [<TestCase("/branch/get", false, true)>]
    let ``Connect writes nothing when it fails before selection`` (failure: string, retrieve: bool, configured: bool) =
        withTempDir (fun root ->
            let mutable failing = true
            let message = $"{failure} is unavailable."

            let refuse route _ =
                if failing && route = failure then
                    Some(HttpStatusCode.ServiceUnavailable, GraceError.Create message "early-failure")
                else
                    None

            withConnectServer false refuse (fun server ->
                if configured then writeEarlierConfiguration root |> ignore

                let connect () =
                    [|
                        "--retrieve-default-branch"
                        string retrieve
                    |]
                    |> Array.append (connectArguments server)
                    |> runWithCapturedOutput

                let before = directorySnapshot root
                let token = Environment.GetEnvironmentVariable("GRACE_TOKEN")

                if failure = "sign-in" then
                    Environment.SetEnvironmentVariable("GRACE_TOKEN", "not-a-grace-token")

                let failed, error = connect ()
                Assert.That(failed, Is.Not.Zero, error)

                if failure = "sign-in" then
                    Assert.That(error, Does.Contain "GRACE_TOKEN accepts Grace PATs only")
                    Assert.That(server.Requests, Is.Empty)
                else
                    Assert.That(error, Does.Contain message)
                    Assert.That(server.Requests |> Seq.last, Is.EqualTo failure)

                Assert.That(directorySnapshot root, Is.EqualTo before, "Connect changed the directory before selection succeeded.")

                failing <- false
                Environment.SetEnvironmentVariable("GRACE_TOKEN", token)
                let retried, output = connect ()
                Assert.That(retried, Is.Zero, output)
                Assert.That(File.Exists(Path.Combine(root, "one.bin")), Is.EqualTo retrieve)))

    /// Cancelling unfiltered Connect while its last selection request succeeds writes nothing, and the same command then succeeds.
    [<TestCase(true, false)>]
    [<TestCase(true, true)>]
    [<TestCase(false, false)>]
    [<TestCase(false, true)>]
    let ``unfiltered Connect writes nothing when cancelled during the Branch lookup`` (retrieve: bool, configured: bool) =
        withTempDir (fun root ->
            use cancellation = new CancellationTokenSource()

            let cancelDuringBranchLookup route _ =
                if route = "/branch/get" then cancellation.Cancel()
                None

            withConnectServer false cancelDuringBranchLookup (fun server ->
                if configured then writeEarlierConfiguration root |> ignore

                let arguments =
                    [|
                        "--retrieve-default-branch"
                        string retrieve
                    |]
                    |> Array.append (connectArguments server)

                let before = directorySnapshot root
                let cancelled, output = connectWithToken arguments cancellation.Token

                Assert.Multiple (fun () ->
                    Assert.That(cancellation.IsCancellationRequested, Is.True)
                    Assert.That(server.Requests |> Seq.last, Is.EqualTo "/branch/get")
                    Assert.That(cancelled, Is.Not.Zero, $"Cancelled Connect reported success. {output}")
                    Assert.That(directorySnapshot root, Is.EqualTo before, "Cancelled Connect changed the directory."))

                let retried, output = runWithCapturedOutput arguments
                Assert.That(retried, Is.Zero, output)
                Assert.That(File.Exists(getGraceConfigPath root), Is.True)))

    /// A successful Connect saves every selected setting and keeps the earlier settings that it does not select.
    /// GRACE_SERVER_URI is unset, so every request reaches the server only through --server-address.
    [<TestCase("filtered", false)>]
    [<TestCase("filtered", true)>]
    [<TestCase("unfiltered", false)>]
    [<TestCase("unfiltered", true)>]
    [<TestCase("configuration only", false)>]
    [<TestCase("configuration only", true)>]
    let ``successful Connect saves the selected settings`` (workflow: string, configured: bool) =
        withTempDir (fun root ->
            let filtered = (workflow = "filtered")
            let retrieve = (workflow <> "configuration only")

            withConnectServer
                filtered
                (fun _ _ -> None)
                (fun server ->
                    let expected = if configured then writeEarlierConfiguration root else GraceConfiguration()
                    Environment.SetEnvironmentVariable("GRACE_SERVER_URI", null)

                    let exitCode, output =
                        [|
                            "--retrieve-default-branch"
                            string retrieve
                        |]
                        |> Array.append (connectArguments server)
                        |> runWithCapturedOutput

                    Assert.That(exitCode, Is.Zero, output)

                    expected.OwnerId <- server.Owner.OwnerId
                    expected.OrganizationId <- server.Organization.OrganizationId

                    // A filtered Connect does not read the Owner or Organization, so it saves their IDs without names.
                    expected.OwnerName <- if filtered then null else server.Owner.OwnerName
                    expected.OrganizationName <- if filtered then null else server.Organization.OrganizationName

                    expected.RepositoryId <- server.Repository.RepositoryId
                    expected.RepositoryName <- server.Repository.RepositoryName
                    expected.BranchId <- server.View.Boundary.BranchId
                    expected.BranchName <- server.View.BranchName
                    expected.DefaultBranchName <- server.Repository.DefaultBranchName
                    expected.ObjectStorageProvider <- server.Repository.ObjectStorageProvider
                    expected.FilteredReferenceId <- if filtered then server.View.ReferenceId else Guid.Empty
                    expected.ServerUri <- server.Uri
                    expected.RootDirectory <- root
                    expected.GraceDirectory <- Path.Combine(root, Constants.GraceConfigDirectory)
                    expected.ConfigurationDirectory <- expected.GraceDirectory
                    expected.ObjectDirectory <- Path.Combine(expected.GraceDirectory, Constants.GraceObjectsDirectory)
                    expected.DirectoryVersionCache <- Path.Combine(expected.GraceDirectory, Constants.GraceDirectoryVersionCacheName)
                    expected.GraceStatusFile <- Path.Combine(expected.GraceDirectory, Constants.GraceLocalStateDbFileName)
                    expected.GraceObjectCacheFile <- expected.GraceStatusFile

                    let savedText = File.ReadAllText(getGraceConfigPath root)

                    let savedVersion =
                        (deserialize<GraceConfiguration> savedText)
                            .ConfigurationVersionId

                    // Every save creates a new ConfigurationVersionId, so only its change can be predicted.
                    Assert.That(savedVersion, Is.Not.EqualTo Guid.Empty)
                    Assert.That(savedVersion, Is.Not.EqualTo expected.ConfigurationVersionId)
                    expected.ConfigurationVersionId <- savedVersion

                    Assert.That(savedText, Is.EqualTo(serialize expected))

                    for file in server.View.Files do
                        let path = Path.Combine(root, file.RelativePath)
                        Assert.That(File.Exists path, Is.EqualTo retrieve)
                        if retrieve then Assert.That(File.ReadAllBytes path, Is.EqualTo server.Bytes)))

    /// After Connect, a scan doesn't open the file Connect wrote, and still finds an edit made later that keeps the size. The test sets the write
    /// times itself, because a time that falls on a 10 ms step makes the scan hash the file.
    [<Test>]
    let ``scan after Connect reads no unchanged file and finds a later edit`` () =
        withConfiguredTempDir (fun configuration ->
            task {
                let path = Path.Combine(configuration.RootDirectory, "selected.txt")
                let selected = Encoding.UTF8.GetBytes "selected"

                let writtenAt =
                    DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                        .AddTicks 1_234_567L

                let! status, _, target, prepared = createConnectInput configuration "selected.txt" selected
                let! previous = readFreshConnectStatus configuration

                let setWriteTime point =
                    if point = WorkingDirectoryUpdate.LocalApplication.BeforeTargetVerification then
                        File.SetLastWriteTimeUtc(path, writtenAt)

                let! outcome =
                    WorkingDirectoryUpdate.Connect.run
                        target
                        previous
                        status
                        prepared
                        "branch-event-v1:1201"
                        false
                        "scan"
                        CancellationToken.None
                        { WorkingDirectoryUpdate.Connect.none with ThrowAt = setWriteTime }

                match outcome with
                | WorkingDirectoryUpdateContracts.Outcome.Updated _ -> ()
                | other -> Assert.Fail $"Connect returned {other}."

                let scan () =
                    task {
                        let! saved = Services.readGraceStatusFile ()

                        let scanInput: Services.WorkingTreeScanInput =
                            {
                                RootDirectory = configuration.RootDirectory
                                GraceDirectory = configuration.GraceDirectory
                                GraceStatusFile = configuration.GraceStatusFile
                                DirectoryIgnoreEntries = Array.empty
                                FileIgnoreEntries = Array.empty
                                Libraries = Array.empty
                            }

                        match! Services.scanWorkingTreeForDifferencesReadOnly scanInput saved with
                        | Ok differences ->
                            return
                                differences
                                |> Seq.map (fun difference -> difference.DifferenceType, difference.RelativePath)
                                |> Seq.toArray
                        | Error error -> return failwith $"The scan read a file: {error}"
                    }

                let locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

                try
                    let! whileLocked = scan ()
                    Assert.That(whileLocked, Is.Empty)
                finally
                    locked.Dispose()

                File.WriteAllBytes(path, Array.rev selected)
                File.SetLastWriteTimeUtc(path, writtenAt.AddSeconds 3.)
                let! afterEdit = scan ()

                Assert.That(
                    afterEdit,
                    Is.EqualTo<_ array>(
                        [|
                            DifferenceType.Change, RelativePath "selected.txt"
                        |]
                    )
                )
            })

    /// A filtered Connect that fails before its second selection check writes nothing, and the same command then succeeds.
    /// An untracked file that blocks the update is found after that check, so only the user's file is compared.
    [<TestCase("permission outage", false)>]
    [<TestCase("permission outage", true)>]
    [<TestCase("access removed", false)>]
    [<TestCase("access removed", true)>]
    [<TestCase("cancelled", false)>]
    [<TestCase("cancelled", true)>]
    [<TestCase("untracked conflict", false)>]
    let ``filtered Connect retries in the same directory`` (failure: string, configured: bool) =
        withTempDir (fun root ->
            let conflict = (failure = "untracked conflict")
            let message = "Permission could not be checked. Retry the request."
            use cancellation = new CancellationTokenSource()
            let mutable failing = true

            let refuse route count =
                match failure, route, count with
                | "permission outage", "/storage/getdownloaduri", 2 when failing ->
                    Some(HttpStatusCode.ServiceUnavailable, GraceError.Create message "permission-check")
                | "access removed", "/branch/getconnect", 2 when failing -> Some(HttpStatusCode.NotFound, GraceError.Create message "permission-check")
                | "cancelled", "/branch/getconnect", 2 when failing ->
                    cancellation.Cancel()
                    None
                | _ -> None

            withConnectServer true refuse (fun server ->
                if configured then writeEarlierConfiguration root |> ignore

                let arguments =
                    [|
                        "--reference-id"
                        string server.View.ReferenceId
                    |]
                    |> Array.append (connectArguments server)

                let connect () = runWithCapturedOutput arguments
                let conflictPath = Path.Combine(root, "two.bin")
                let localBytes = Encoding.UTF8.GetBytes "untracked local work"

                if conflict then File.WriteAllBytes(conflictPath, localBytes)

                let before = directorySnapshot root

                let failed, error =
                    if failure = "cancelled" then
                        connectWithToken arguments cancellation.Token
                    else
                        connect ()

                Assert.That(failed, Is.Not.Zero, error)
                Assert.That(server.Count "/storage/getdownloaduri", Is.EqualTo 2, error)

                if conflict then
                    let failure = deserialize<GraceError> error
                    Assert.That(failure.Error, Does.Contain "two.bin", error)
                    Assert.That(failure.Error, Does.Contain "Untracked", error)
                    Assert.That(string failure.Properties[Connect.updateOutcomeProperty], Is.EqualTo "Rejected")
                    Assert.That(failure.Properties.ContainsKey Connect.configurationOutcomeProperty, Is.False)
                    Assert.That(Directory.GetFiles(root), Is.EqualTo [| conflictPath |])
                    Assert.That(File.ReadAllBytes(conflictPath), Is.EqualTo localBytes)
                    File.Delete conflictPath
                else
                    if failure <> "cancelled" then
                        let failure = deserialize<GraceError> error
                        Assert.That(failure.Error, Is.EqualTo message)
                        Assert.That(failure.CorrelationId, Is.EqualTo "permission-check")
                        Assert.That(failure.Properties.ContainsKey Connect.configurationOutcomeProperty, Is.False)

                    Assert.That(directorySnapshot root, Is.EqualTo before, "Filtered Connect changed the directory before selection was confirmed.")

                failing <- false
                let retried, output = connect ()
                Assert.That(retried, Is.Zero, output)

                for file in server.View.Files do
                    Assert.That(File.ReadAllBytes(Path.Combine(root, file.RelativePath)), Is.EqualTo server.Bytes)

                Assert.That((Current()).FilteredReferenceId, Is.EqualTo server.View.ReferenceId)
                let requests = server.Requests.Count
                let refused, reason = connect ()
                Assert.That(refused, Is.Not.Zero)
                Assert.That(reason, Does.Contain "read-only")
                Assert.That(server.Requests.Count, Is.EqualTo requests)))

    /// Starts the built CLI as its own process, with its temporary files under the supplied directory.
    let private startGrace (workingDirectory: string) (temporary: string) (arguments: string array) =
        Directory.CreateDirectory temporary |> ignore

        let startInfo =
            Diagnostics.ProcessStartInfo(
                "dotnet",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        for name in [ "TEMP"; "TMP"; "TMPDIR" ] do
            startInfo.Environment[ name ] <- temporary

        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "grace.dll"))
        arguments |> Array.iter startInfo.ArgumentList.Add
        TestUserDirectory.addTo startInfo
        Diagnostics.Process.Start startInfo

    /// Runs the built CLI to completion and returns its exit code with everything it printed.
    let private runGrace workingDirectory temporary arguments =
        use child = startGrace workingDirectory temporary arguments
        let output = child.StandardOutput.ReadToEndAsync()
        let error = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit 60000) then
            child.Kill true
            Assert.Fail $"grace did not exit: {String.Join(' ', arguments)}"

        child.ExitCode, output.Result + error.Result

    /// Runs the built CLI's filtered Connect and kills it after it has written some, but not all, of its files.
    let private killWhileWriting root temporary connect fileCount =
        let writtenFiles () = Directory.GetFiles(root, "*.bin").Length
        use child = startGrace root temporary connect
        child.OutputDataReceived.Add ignore
        child.ErrorDataReceived.Add ignore
        child.BeginOutputReadLine()
        child.BeginErrorReadLine()
        let deadline = DateTime.UtcNow.AddSeconds 60.0

        while writtenFiles () < 3
              && not child.HasExited
              && DateTime.UtcNow < deadline do
            Thread.Sleep 1

        child.Kill()
        child.WaitForExit()
        Assert.That(writtenFiles (), Is.InRange(3, fileCount - 1), "Connect was not killed between its first and last file.")

    /// Lists the user's files and the saved configuration. Reading local state can touch SQLite's own files.
    let private preservedFiles root =
        directorySnapshot root
        |> Array.filter (fun entry ->
            not (entry.StartsWith ".grace")
            || entry.Contains "graceconfig.json")

    /// Kill the real CLI after filtered Connect has written some of its files. Every later command that depends on a finished
    /// directory must name the incomplete one, change nothing in it, and send the user to a new directory, where Connect works.
    [<Test>]
    let ``killed filtered Connect is reported as incomplete and a new directory connects`` () =
        withTempDir (fun parent ->
            let fileNames = Array.init 120 (fun index -> $"file-{index:D3}.bin")

            withConnectServerFor
                fileNames
                true
                (fun _ _ -> None)
                (fun server ->
                    let interrupted = Path.Combine(parent, "interrupted")
                    let temporary = Path.Combine(parent, "temporary")
                    Directory.CreateDirectory interrupted |> ignore

                    let connect =
                        [|
                            "--reference-id"
                            string server.View.ReferenceId
                        |]
                        |> Array.append (connectArguments server)

                    let writtenFiles () = Directory.GetFiles(interrupted, "*.bin")

                    killWhileWriting interrupted temporary connect fileNames.Length
                    let written = writtenFiles ()
                    File.WriteAllText(written[0], "local edit")
                    File.WriteAllText(Path.Combine(interrupted, "notes.txt"), "untracked local work")

                    let preserved () = preservedFiles interrupted
                    let before = preserved ()
                    let requests = server.Requests.Count

                    Assert.Multiple (fun () ->
                        for arguments in
                            [
                                connect
                                Array.append connect [| "--force" |]
                                [|
                                    "--output"
                                    "Json"
                                    "config"
                                    "write"
                                    "--overwrite"
                                |]
                                [| "--output"; "Json"; "status" |]
                                [| "status" |]
                                [|
                                    "--output"
                                    "Json"
                                    "branch"
                                    "save"
                                |]
                                [|
                                    "--output"
                                    "Json"
                                    "doctor"
                                    "--repair-local-state"
                                |]
                            ] do
                            let command = String.Join(' ', arguments)
                            let exitCode, output = runGrace interrupted temporary arguments
                            Assert.That(exitCode, Is.Not.Zero, $"{command}: {output}")
                            // The console wraps long lines, so compare the words without their line breaks.
                            let words = String.Join(' ', output.Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries))
                            Assert.That(words, Does.Contain "Connect did not finish", command)
                            Assert.That(words, Does.Contain "interrupted", command)
                            Assert.That(words, Does.Contain "Connect in a new directory", command)

                        // Naming the directory from outside it must give the same refusal as running inside it.
                        let exitCode, output =
                            runGrace
                                parent
                                temporary
                                [|
                                    "--output"
                                    "Json"
                                    "config"
                                    "write"
                                    "--overwrite"
                                    "--directory"
                                    interrupted
                                |]

                        Assert.That(exitCode, Is.Not.Zero, output)
                        Assert.That(output, Does.Contain "Connect did not finish")
                        Assert.That(preserved (), Is.EqualTo before, "A command changed the interrupted directory.")
                        Assert.That(server.Requests.Count, Is.EqualTo requests, "A command contacted the server from the interrupted directory."))

                    let replacement = Path.Combine(parent, "replacement")
                    Directory.CreateDirectory replacement |> ignore
                    let connected, output = runGrace replacement temporary connect
                    Assert.That(connected, Is.Zero, output)

                    for name in fileNames do
                        Assert.That(File.ReadAllBytes(Path.Combine(replacement, name)), Is.EqualTo server.Bytes)

                    let inspected, status = runGrace replacement temporary [| "--output"; "Json"; "status" |]
                    Assert.That(inspected, Is.Zero, status)
                    Assert.That(status, Does.Contain "No differences")
                    Assert.That(preserved (), Is.EqualTo before, "Connecting the new directory changed the interrupted one.")))

    /// Builds the Connect arguments for the second of two overlapping commands, and names a request it makes after its startup check
    /// and before it can change the directory.
    let private secondConnect kind server =
        match kind with
        | "configuration only" ->
            Array.append
                (connectArguments server)
                [|
                    "--retrieve-default-branch"
                    "false"
                |],
            "/branch/get"
        | "forced" -> Array.append (connectArguments server) [| "--force" |], "/branch/get"
        | "filtered" -> Array.append (connectArguments server) [| "--force" |], "/storage/getdownloaduri"
        | other -> invalidOp other

    /// Chooses where the second of two overlapping commands runs. Both commands use the same root. The second can have its own
    /// temporary directory, and can start in a subdirectory of a root that an earlier Connect configured.
    let private secondProcess place parent root =
        let other = Path.Combine(parent, "other-temporary")

        match place with
        | "same temp" -> root, Path.Combine(parent, "temporary")
        | "other temp" -> root, other
        | "other temp, subdirectory" ->
            writeEarlierConfiguration root |> ignore
            let nested = Path.Combine(root, "nested")
            Directory.CreateDirectory nested |> ignore
            nested, other
        | unknown -> invalidOp unknown

    /// A second real Connect passes its startup check, then a filtered Connect writes some files and is killed. The second one must
    /// change nothing, even though it selects another Repository and therefore uses another update lease.
    [<TestCase("configuration only", "same temp")>]
    [<TestCase("forced", "same temp")>]
    [<TestCase("filtered", "same temp")>]
    [<TestCase("configuration only", "other temp")>]
    [<TestCase("forced", "other temp")>]
    [<TestCase("filtered", "other temp")>]
    [<TestCase("forced", "other temp, subdirectory")>]
    let ``Connect that started first cannot replace an interrupted filtered Connect`` (kind: string, place: string) =
        withTempDir (fun parent ->
            let fileNames = Array.init 120 (fun index -> $"file-{index:D3}.bin")
            use reached = new ManualResetEventSlim(false)
            use resume = new ManualResetEventSlim(false)
            let mutable pauseAt = ""

            let pause route count =
                if route = pauseAt && count = 1 then
                    reached.Set()
                    resume.Wait(TimeSpan.FromSeconds 120.0) |> ignore

                None

            withConnectServerFor
                fileNames
                true
                (fun _ _ -> None)
                (fun first ->
                    withConnectServer (kind = "filtered") pause (fun second ->
                        Environment.SetEnvironmentVariable("GRACE_SERVER_URI", null)
                        let root = Path.Combine(parent, "shared")
                        let temporary = Path.Combine(parent, "temporary")
                        Directory.CreateDirectory root |> ignore
                        let secondDirectory, secondTemporary = secondProcess place parent root
                        let arguments, route = secondConnect kind second
                        pauseAt <- route
                        use overlapping = startGrace secondDirectory secondTemporary arguments
                        let output = overlapping.StandardOutput.ReadToEndAsync()
                        let error = overlapping.StandardError.ReadToEndAsync()

                        try
                            Assert.That(reached.Wait(TimeSpan.FromSeconds 60.0), Is.True, "The second Connect did not reach its pause.")
                            killWhileWriting root temporary (connectArguments first) fileNames.Length
                            File.WriteAllText(Path.Combine(root, fileNames[0]), "local edit")
                            File.WriteAllText(Path.Combine(root, "notes.txt"), "untracked local work")
                            let before = preservedFiles root
                            resume.Set()
                            Assert.That(overlapping.WaitForExit 60000, Is.True, "The second Connect did not exit.")

                            Assert.Multiple (fun () ->
                                Assert.That(overlapping.ExitCode, Is.Not.Zero, output.Result)

                                // The interrupted Connect's marker is in its own temporary directory, so only a command using that one can name it.
                                let refusal = if place = "same temp" then "Connect did not finish" else "read-only"
                                Assert.That(output.Result + error.Result, Does.Contain refusal)
                                Assert.That(preservedFiles root, Is.EqualTo before, "The second Connect changed the interrupted directory."))

                            let inspected, status = runGrace root temporary [| "--output"; "Json"; "status" |]
                            Assert.That(inspected, Is.Not.Zero, status)
                            Assert.That(status, Does.Contain "Connect did not finish")
                        finally
                            resume.Set()
                            if not overlapping.HasExited then overlapping.Kill())))

    /// A second real Connect waits while a filtered Connect is working in the directory, then leaves the finished directory alone.
    [<TestCase("configuration only", "same temp")>]
    [<TestCase("forced", "same temp")>]
    [<TestCase("filtered", "same temp")>]
    [<TestCase("configuration only", "other temp")>]
    [<TestCase("forced", "other temp")>]
    [<TestCase("filtered", "other temp")>]
    [<TestCase("forced", "other temp, subdirectory")>]
    let ``overlapping Connect waits for filtered Connect and then changes nothing`` (kind: string, place: string) =
        withTempDir (fun parent ->
            use reached = new ManualResetEventSlim(false)
            use resume = new ManualResetEventSlim(false)
            use firstReached = new ManualResetEventSlim(false)
            use resumeFirst = new ManualResetEventSlim(false)
            let mutable pauseAt = ""

            /// Holds the filtered Connect at its last access check, after it has taken the directory.
            let pauseFirst route count =
                if route = "/branch/getconnect" && count = 2 then
                    firstReached.Set()

                    resumeFirst.Wait(TimeSpan.FromSeconds 120.0)
                    |> ignore

                None

            let pause route count =
                if route = pauseAt && count = 1 then
                    reached.Set()
                    resume.Wait(TimeSpan.FromSeconds 120.0) |> ignore

                None

            withConnectServerFor [| "first.bin" |] true pauseFirst (fun first ->
                withConnectServer (kind = "filtered") pause (fun second ->
                    Environment.SetEnvironmentVariable("GRACE_SERVER_URI", null)
                    let root = Path.Combine(parent, "shared")
                    let temporary = Path.Combine(parent, "temporary")
                    Directory.CreateDirectory root |> ignore
                    let secondDirectory, secondTemporary = secondProcess place parent root
                    let arguments, route = secondConnect kind second
                    pauseAt <- route
                    use overlapping = startGrace secondDirectory secondTemporary arguments
                    let output = overlapping.StandardOutput.ReadToEndAsync()
                    let error = overlapping.StandardError.ReadToEndAsync()
                    Assert.That(reached.Wait(TimeSpan.FromSeconds 60.0), Is.True, "The second Connect did not reach its pause.")
                    use filtered = startGrace root temporary (connectArguments first)
                    let filteredOutput = filtered.StandardOutput.ReadToEndAsync()
                    let filteredError = filtered.StandardError.ReadToEndAsync()

                    try
                        Assert.That(firstReached.Wait(TimeSpan.FromSeconds 60.0), Is.True, "The filtered Connect did not reach its pause.")
                        let before = directorySnapshot root
                        resume.Set()
                        let exitedEarly = overlapping.WaitForExit 3000

                        Assert.Multiple (fun () ->
                            Assert.That(exitedEarly, Is.False, "The second Connect did not wait.")
                            Assert.That(directorySnapshot root, Is.EqualTo before, "The second Connect changed the directory without waiting."))

                        resumeFirst.Set()
                        Assert.That(filtered.WaitForExit 60000, Is.True, "The filtered Connect did not exit.")
                        Assert.That(filtered.ExitCode, Is.Zero, filteredOutput.Result + filteredError.Result)
                        Assert.That(overlapping.WaitForExit 60000, Is.True, "The second Connect did not exit.")
                        Assert.That(overlapping.ExitCode, Is.Not.Zero, output.Result)
                        Assert.That(output.Result + error.Result, Does.Contain "read-only")
                        Assert.That(Directory.GetFiles root, Is.EqualTo [| Path.Combine(root, "first.bin") |])
                        let inspected, status = runGrace root temporary [| "--output"; "Json"; "status" |]
                        Assert.That(inspected, Is.Zero, status)
                        // The subdirectory that the second Connect started in is the only untracked entry.
                        Assert.That(
                            status,
                            Does.Contain(
                                if secondDirectory = root then
                                    "No differences"
                                else
                                    "\"ReturnValue\": \"nested\""
                            )
                        )

                        Assert.That(File.ReadAllText(getGraceConfigPath root), Does.Contain(string first.View.ReferenceId))
                    finally
                        resume.Set()
                        resumeFirst.Set()

                        for child in [ overlapping; filtered ] do
                            if not child.HasExited then child.Kill())))

    /// Losing the local database does not show that a finished Connect was interrupted, on the first command or on later ones.
    [<Test>]
    let ``finished filtered Connect is not called incomplete after its local database is lost`` () =
        withTempDir (fun parent ->
            withConnectServer
                true
                (fun _ _ -> None)
                (fun server ->
                    let root = Path.Combine(parent, "finished")
                    let temporary = Path.Combine(parent, "temporary")
                    Directory.CreateDirectory root |> ignore
                    let connected, output = runGrace root temporary (connectArguments server)
                    Assert.That(connected, Is.Zero, output)

                    for path in Directory.GetFiles(Path.Combine(root, ".grace"), Constants.GraceLocalStateDbFileName + "*") do
                        File.Delete path

                    let before = preservedFiles root

                    for attempt in 1..2 do
                        let inspected, status = runGrace root temporary [| "--output"; "Json"; "status" |]
                        Assert.That(inspected, Is.Zero, $"Attempt {attempt}: {status}")
                        let refused, reason = runGrace root temporary (connectArguments server)
                        Assert.That(refused, Is.Not.Zero, reason)
                        Assert.That(reason, Does.Contain "read-only")
                        Assert.That(status + reason, Does.Not.Contain "did not finish")

                    Assert.That(preservedFiles root, Is.EqualTo before)))

    /// Stop filtered Connect at each step in a directory that an earlier Connect had finished. The earlier Connect's saved
    /// completion must not make the interrupted one look finished, and a Connect that saved its own completion is finished.
    [<TestCase("DuringApplication", false)>]
    [<TestCase("BeforeTargetVerification", false)>]
    [<TestCase("BeforeCommit", false)>]
    [<TestCase("AfterCommit", true)>]
    [<TestCase("MarkerCleanup", true)>]
    let ``filtered Connect over an earlier Connect is finished only after its own completion is saved`` (stopAt: string, finished: bool) =
        withConfiguredTempDir (fun configuration ->
            task {
                let connect bytes injection =
                    task {
                        let! status, _, target, prepared = createConnectInput configuration "selected.txt" (Encoding.UTF8.GetBytes(bytes: string))
                        let! previous = Services.readGraceStatusFile ()

                        return!
                            WorkingDirectoryUpdate.Connect.run
                                target
                                previous
                                status
                                prepared
                                "branch-event-v1:1201"
                                false
                                "interrupted"
                                CancellationToken.None
                                injection
                    }

                match! connect "earlier" WorkingDirectoryUpdate.Connect.none with
                | WorkingDirectoryUpdateContracts.Outcome.Updated _ -> ()
                | other -> Assert.Fail $"The earlier Connect returned {other}."

                configuration.FilteredReferenceId <- Guid.NewGuid()

                let! outcome =
                    connect
                        "filtered"
                        { WorkingDirectoryUpdate.Connect.none with ThrowAt = fun point -> if string point = stopAt then invalidOp "Stopped by the test." }

                match outcome with
                | WorkingDirectoryUpdateContracts.Outcome.Updated _ when finished -> ()
                | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete _ when not finished -> ()
                | other -> Assert.Fail $"Stopping at {stopAt} returned {other}."

                resetConfiguration ()

                let status () =
                    runWithCapturedOutput [| "--output"
                                             "Json"
                                             "status" |]

                if finished then
                    // Only a completed Connect reaches the working-tree scan and needs a Library catalog.
                    withConnectServer
                        true
                        (fun _ _ -> None)
                        (fun server ->
                            let exitCode, output = status ()
                            Assert.That(exitCode, Is.Zero, output)
                            Assert.That(output, Does.Contain "No differences")
                            Assert.That(server.Count "/libraries/catalog/get", Is.EqualTo 1)

                            if stopAt = "MarkerCleanup" then
                                // The marker is still there, so only the sidecar shows that Connect finished once the database is lost.
                                SqliteConnection.ClearAllPools()
                                File.Delete configuration.GraceStatusFile
                                let afterLoss, listing = status ()
                                Assert.That(afterLoss, Is.Zero, listing)
                                Assert.That(listing, Does.Not.Contain "did not finish"))
                else
                    let exitCode, output = status ()
                    Assert.That(exitCode, Is.Not.Zero, output)
                    Assert.That(output, Does.Contain "Connect did not finish")

                    // Connect holds this lease while it writes, so the same saved state means that it is still running.
                    let scope =
                        WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                        |> required

                    use! lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope CancellationToken.None
                    let running, progress = status ()
                    Assert.That(running, Is.Not.Zero, progress)
                    Assert.That(progress, Does.Contain "still running")
                    Assert.That(progress, Does.Not.Contain "did not finish")
            })

    /// Inspection must work alongside local refusal for commands that would publish or replace a filtered tree.
    [<Test>]
    let ``filtered inspection is available while workspace writes are refused locally`` () =
        withConfiguredTempDir (fun config ->
            task {
                config.FilteredReferenceId <- Guid.NewGuid()
                updateConfiguration config

                for args in
                    [
                        [| "maintenance"; "stats" |]
                        [| "watch"; "--check" |]
                    ] do
                    let exit, report = runWithCapturedOutput (Array.append [| "--output"; "Json" |] args)
                    if args[0] = "maintenance" then Assert.That(exit, Is.Zero, report)
                    Assert.That(report, Does.Not.Contain "read-only", args[0])
                    use document = JsonDocument.Parse report
                    Assert.That(document.RootElement.ValueKind, Is.EqualTo JsonValueKind.Object)

                for args in
                    [
                        [| "branch"; "save" |]
                        [|
                            "br"
                            "commit"
                            "--message"
                            "filtered"
                        |]
                        [| "watch" |]
                        [| "maintenance"; "update-index" |]
                        [| "diff"; "save" |]
                        [| "config"; "write" |]
                        [| "doctor"; "--repair-local-state" |]
                    ] do
                    let code, error = runWithCapturedOutput (Array.append [| "--output"; "Json" |] args)
                    Assert.That(code, Is.Not.Zero)
                    Assert.That(error, Does.Contain "read-only", String.Join(" ", args))
            })

    /// An unselected Cache URI is rejected before Connect creates or changes local configuration.
    [<Test>]
    let ``connect rejects cache uri without cache required before configuration`` () =
        withTempDir (fun root ->
            let exitCode, output =
                runWithCapturedOutput [| "connect"
                                         OptionName.CacheUri
                                         "http://localhost:5341/" |]

            exitCode |> should equal -1

            output
            |> should contain "requires --cache-required"

            File.Exists(getGraceConfigPath root)
            |> should equal false)

    /// Cache-required Connect rejects a missing CLI and environment URI before local configuration.
    [<Test>]
    let ``connect cache required needs a Cache URI before configuration`` () =
        let originalCacheUri = Environment.GetEnvironmentVariable("GRACE_CACHE_URI")

        try
            Environment.SetEnvironmentVariable("GRACE_CACHE_URI", null)

            withTempDir (fun root ->
                let exitCode, output =
                    runWithCapturedOutput [| "connect"
                                             OptionName.CacheRequired |]

                exitCode |> should equal -1

                output
                |> should contain "needs --cache-uri or GRACE_CACHE_URI"

                File.Exists(getGraceConfigPath root)
                |> should equal false)
        finally
            Environment.SetEnvironmentVariable("GRACE_CACHE_URI", originalCacheUri)

    /// Creates the persisted Connect configuration result used by output projection tests.
    let private outputConfiguration repositoryId branchId : Grace.CLI.Common.LocalOutputDto.ConnectDto =
        {
            OwnerId = Guid.NewGuid()
            OwnerName = "owner"
            OrganizationId = Guid.NewGuid()
            OrganizationName = "organization"
            RepositoryId = repositoryId
            RepositoryName = "repository"
            BranchId = branchId
            BranchName = "main"
            DefaultBranchName = "main"
            RetrievedDefaultBranch = false
        }

    /// Change the file between the final plan check and target verification, with and without a prior Connect write.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``filtered Connect final verification reports only durable configuration and preserves local edits`` (writesFile: bool) =
        withConfiguredTempDir (fun configuration ->
            task {
                let path = "selected.txt"
                let fullPath = Path.Combine(configuration.RootDirectory, path)
                let selected = Encoding.UTF8.GetBytes "selected"
                let original = if writesFile then Encoding.UTF8.GetBytes "previous" else selected
                let edited = Encoding.UTF8.GetBytes "local edit"
                File.WriteAllBytes(fullPath, original)
                let previous, _, _ = oneFileStatus configuration path original
                let! _ = LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile previous
                let! status, _, target, prepared = createConnectInput configuration path selected

                let scope =
                    WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                    |> required

                let marker = WorkingDirectoryUpdateCoordination.Scope.markerPath scope
                let configPath = getGraceConfigPath configuration.RootDirectory
                let saved = File.ReadAllBytes configPath
                let referenceId = Guid.NewGuid()
                configuration.FilteredReferenceId <- referenceId

                let injection =
                    { WorkingDirectoryUpdate.Connect.none with
                        ThrowAt =
                            fun point ->
                                if point = WorkingDirectoryUpdate.LocalApplication.BeforeTargetVerification then
                                    File.WriteAllBytes(fullPath, edited)
                    }

                let! outcome =
                    WorkingDirectoryUpdate.Connect.run target previous status prepared "branch-event-v1:1201" false "verify" CancellationToken.None injection

                use writer = new StringWriter()
                let originalOut = Console.Out

                try
                    Console.SetOut writer
                    setAnsiConsoleOutput writer
                    let parsed = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json"; "connect" |])
                    let output = outputConfiguration configuration.RepositoryId configuration.BranchId

                    Connect.renderFilteredWorkingDirectoryOutcome parsed output "verify" outcome
                    |> should equal -1
                finally
                    Console.SetOut originalOut
                    setAnsiConsoleOutput originalOut

                let error = deserialize<GraceError> (writer.ToString())
                let! persisted = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                let! boundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId
                resetConfiguration ()
                Assert.That(error.Error, Does.Contain "failed final BLAKE3 verification")
                Assert.That(File.ReadAllBytes fullPath, Is.EqualTo edited)
                Assert.That(persisted.RootDirectoryId, Is.EqualTo previous.RootDirectoryId)
                boundary |> should equal None

                Assert.Multiple (fun () ->
                    Assert.That(File.Exists marker, Is.EqualTo writesFile)

                    if writesFile then
                        Assert.That(string error.Properties[Connect.updateOutcomeProperty], Is.EqualTo "UpdateIncomplete")
                        Assert.That(error.Error, Does.Contain "Connect in a new directory")
                        Assert.That(string error.Properties[Connect.configurationOutcomeProperty], Is.EqualTo "Configured")
                        Assert.That((Current()).FilteredReferenceId, Is.EqualTo referenceId)
                    else
                        Assert.That(string error.Properties[Connect.updateOutcomeProperty], Is.EqualTo "Rejected")
                        Assert.That(error.Properties.ContainsKey Connect.configurationOutcomeProperty, Is.False)
                        Assert.That(File.ReadAllBytes configPath, Is.EqualTo saved)
                        Assert.That((Current()).FilteredReferenceId, Is.EqualTo Guid.Empty))
            })

    /// Reads one named Connect fact from the common JSON envelope properties.
    let private jsonPropertyValue (root: JsonElement) (name: string) =
        let properties = root.GetProperty("Properties")

        match properties.ValueKind with
        | JsonValueKind.Object -> properties.GetProperty(name).GetString()
        | JsonValueKind.Array ->
            properties.EnumerateArray()
            |> Seq.find (fun property -> property.GetProperty("Key").GetString() = name)
            |> fun property -> property.GetProperty("Value").GetString()
        | kind -> invalidOp $"Unexpected JSON Properties shape: {kind}."

    /// Connect without a selected Repository fails validation and leaves an empty directory empty.
    [<Test>]
    let ``connect without a Repository leaves an empty directory empty`` () =
        withTempDir (fun root ->
            let exitCode, _ = runWithCapturedOutput [| "connect" |]
            exitCode |> should equal -1
            Assert.That(directorySnapshot root, Is.Empty))

    /// A failed optional update reports persisted configuration and update failure separately in the JSON error envelope.
    [<Test>]
    let ``connect JSON separates configured repository from failed update outcome`` () =
        use writer = new StringWriter()
        let originalOut = Console.Out
        let repositoryId = Guid.NewGuid()
        let branchId = Guid.NewGuid()

        let configuration = outputConfiguration repositoryId branchId

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json"; "connect" |])
            let error = GraceError.Create "local update failed" "connect-output-json"

            Connect.renderConfiguredUpdateFailure parseResult configuration "UpdateIncomplete" error
            |> should equal -1
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

        use document = JsonDocument.Parse(writer.ToString())
        let root = document.RootElement

        root.GetProperty("Error").GetString()
        |> should equal "local update failed"

        jsonPropertyValue root Connect.configurationOutcomeProperty
        |> should equal "Configured"

        jsonPropertyValue root Connect.updateOutcomeProperty
        |> should equal "UpdateIncomplete"

        jsonPropertyValue root "Connect.RepositoryId"
        |> should equal (string repositoryId)

        jsonPropertyValue root "Connect.BranchId"
        |> should equal (string branchId)

        writer.ToString()
        |> should not' (contain "configuration remains saved")

    /// A successful optional update reports configuration and update outcomes separately in one JSON success envelope.
    [<Test>]
    let ``connect JSON separates configured repository from successful update outcome`` () =
        use writer = new StringWriter()
        let originalOut = Console.Out
        let repositoryId = Guid.NewGuid()
        let branchId = Guid.NewGuid()
        let configuration = outputConfiguration repositoryId branchId

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json"; "connect" |])

            Connect.renderConfiguredUpdateSuccess parseResult configuration "Unchanged" "connect-output-json-success"
            |> should equal 0
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

        use document = JsonDocument.Parse(writer.ToString())
        let root = document.RootElement
        let returnValue = root.GetProperty("ReturnValue")

        returnValue.GetProperty("RepositoryId").GetGuid()
        |> should equal repositoryId

        returnValue.GetProperty("BranchId").GetGuid()
        |> should equal branchId

        returnValue
            .GetProperty("RetrievedDefaultBranch")
            .GetBoolean()
        |> should equal true

        jsonPropertyValue root Connect.configurationOutcomeProperty
        |> should equal "Configured"

        jsonPropertyValue root Connect.updateOutcomeProperty
        |> should equal "Unchanged"

    /// A failed optional update repeats the durable configuration result before the human-readable update error.
    [<Test>]
    let ``connect human output keeps configuration success separate from update failure`` () =
        use writer = new StringWriter()
        let originalOut = Console.Out

        let configuration = outputConfiguration (Guid.NewGuid()) (Guid.NewGuid())

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "connect" |])
            let error = GraceError.Create "local update failed" "connect-output-human"

            Connect.renderConfiguredUpdateFailure parseResult configuration "Rejected" error
            |> should equal -1
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

        writer.ToString()
        |> should contain "Grace repository configuration remains saved."

        writer.ToString()
        |> should contain "local update failed"

    /// Verifies that a typed default sentinel is reported as no Reference even if another field is adversarially populated.
    [<Test>]
    let ``typed reference lookup rejects canonical sentinel and wrong type`` () =
        let promotion =
            { ReferenceDto.Default with
                ReferenceId = ReferenceId.NewGuid()
                DirectoryId = DirectoryVersionId.NewGuid()
                ReferenceType = ReferenceType.Promotion
            }

        let branch = { BranchDto.Default with LatestPromotion = promotion; LatestCommit = ReferenceDto.Default }

        Connect.tryGetDirectoryIdFromBranch ReferenceType.Commit branch
        |> should equal None

        Connect.tryGetDirectoryIdFromBranch ReferenceType.Promotion branch
        |> should equal (Some promotion.DirectoryId)
