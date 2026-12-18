namespace Grace.Server.Tests

open Giraffe
open Grace.Server
open Grace.Server.Security
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Grace.Types.Repository
open Grace.Types.Library
open Grace.Types.UploadSession
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.IO
open Microsoft.AspNetCore.Http
open System.Reflection
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Covers storage Content Block Sdk Contract behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type StorageContentBlockSdkContract() =

    /// Extracts storage Parameter Type from the scenario result so assertions stay focused on server unit storage behavior.
    let getStorageParameterType typeName =
        typeof<Parameters.Storage.StorageParameters>.Assembly.GetType ($"Grace.Shared.Parameters.Storage+{typeName}", throwOnError = false)

    let bytes (value: string) = Encoding.UTF8.GetBytes value

    /// Builds expect Encoded Ok test data for the server unit storage scenarios in this file.
    let expectEncodedOk (result: Result<ContentBlockFormat.EncodedContentBlock, ContentBlockFormat.ContentBlockFormatError>) =
        match result with
        | Ok value -> value
        | Error error ->
            Assert.Fail($"Expected ContentBlockFormat.encode Ok but got {error}.")
            Unchecked.defaultof<ContentBlockFormat.EncodedContentBlock>

    /// Builds content Block Payload test data for the server unit storage scenarios in this file.
    let contentBlockPayload physicalOffset payloadBytes : ContentBlockFormat.EncodedContentBlock =
        ContentBlockFormat.encode [ ContentBlockFormat.createChunk physicalOffset payloadBytes ]
        |> expectEncodedOk

    /// Builds manifest fixtures used by the server unit storage assertions.
    let buildManifest chunkingSuiteId payloadBytes (blockPayloads: ContentBlockFormat.EncodedContentBlock array) =
        let mutable offset = 0L

        let blocks =
            blockPayloads
            |> Array.map (fun payload ->
                let contentLength =
                    payload.Chunks
                    |> Array.sumBy (fun chunk -> chunk.Length)
                    |> int64

                let block = ContentBlock.Create(payload.Address, offset, contentLength)
                offset <- offset + contentLength
                block)
            |> Array.toList

        let fileContentHash = FileContentHash(ContentAddress.computeBlake3Hex payloadBytes)
        let manifest = FileManifest.Create(ManifestAddress String.Empty, chunkingSuiteId, fileContentHash, int64 payloadBytes.Length, blocks)

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// Binds getDownloadUri JSON through the same canonical server path used by authorization and handler processing.
    let bindGetDownloadUriJson json =
        task {
            let context = DefaultHttpContext()
            context.Request.Body <- new MemoryStream(bytes json)
            return! StorageDownloadRequestBinding.bindGetDownloadUriParameters context "unit-test-correlation"
        }

    /// Builds one valid immutable manifest for Library upload-completion tests.
    let libraryManifest () =
        let payload = bytes "Library upload payload"
        buildManifest "fastcdc-v1" payload [| contentBlockPayload 0L payload |]

    /// Answers a scoped lookup the way the dedupe index does: a point read of the manifest record by its key, then of
    /// the block's metadata by its key. `records` and `metadata` stand in for the stored records.
    let scopedLookup
        (records: DedupeIndex.DedupeManifestRecord list)
        (metadata: ContentBlockMetadata list)
        (storagePoolId: StoragePoolId)
        (repositoryId: RepositoryId)
        (authorizedScope: RelativePath)
        (manifestAddress: ManifestAddress)
        (contentBlockAddress: ContentBlockAddress)
        =
        let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId manifestAddress

        let record =
            records
            |> List.tryFind (fun record -> DedupeIndex.manifestRecordKey record.StoragePoolId record.RepositoryId record.ManifestAddress = key)

        let blockMetadata =
            metadata
            |> List.tryFind (fun item ->
                item.StoragePoolId = storagePoolId
                && item.ContentBlockAddress = contentBlockAddress)

        match record with
        | Some record when DedupeIndex.manifestRecordAuthorizesBlock storagePoolId repositoryId authorizedScope manifestAddress contentBlockAddress record ->
            DedupeIndex.authoritativeMetadataForBlock storagePoolId contentBlockAddress blockMetadata
        | _ -> None

    /// Asserts the content Block Parameter Shape condition so failures identify the violated server unit storage invariant.
    let assertContentBlockParameterShape typeName =
        let parameterType = getStorageParameterType typeName
        Assert.That(parameterType, Is.Not.Null, $"{typeName} should be defined in Grace.Shared.Parameters.Storage.")
        Assert.That(parameterType.IsSubclassOf(typeof<Parameters.Storage.StorageParameters>), Is.True)
        Assert.That(parameterType.GetProperty("RelativePath"), Is.Null)
        Assert.That(parameterType.GetProperty("ContentBlockAddress"), Is.Not.Null)

    /// Asserts the sdk Method condition so failures identify the violated server unit storage invariant.
    let assertSdkMethod methodName parameterTypeName =
        let parameterType = getStorageParameterType parameterTypeName
        Assert.That(parameterType, Is.Not.Null)

        let storageType = typeof<Grace.SDK.AgentSession>.Assembly.GetType ("Grace.SDK.Storage", throwOnError = false)
        Assert.That(storageType, Is.Not.Null, "Grace.SDK.Storage should be available as an SDK module.")

        let methodInfo: MethodInfo = storageType.GetMethod(methodName, BindingFlags.Public ||| BindingFlags.Static)

        Assert.That(methodInfo, Is.Not.Null, $"Grace.SDK.Storage.{methodName} should be a public SDK method.")
        let parameters: ParameterInfo array = methodInfo.GetParameters()
        Assert.That(parameters, Has.Length.EqualTo(1))
        Assert.That(parameters[0].ParameterType, Is.EqualTo(parameterType))

    /// Verifies that content Block Sas Parameters Expose Address Without Caller Supplied Path.
    [<Test>]
    member _.ContentBlockSasParametersExposeAddressWithoutCallerSuppliedPath() =
        assertContentBlockParameterShape "GetContentBlockUploadUriParameters"
        assertContentBlockParameterShape "GetContentBlockDownloadUriParameters"

        Assert.That(
            (getStorageParameterType "GetContentBlockUploadUriParameters")
                .GetProperty("UploadSessionId"),
            Is.Not.Null
        )

        Assert.That(
            (getStorageParameterType "GetContentBlockUploadUriParameters")
                .GetProperty("AuthorizedScope"),
            Is.Not.Null
        )

        Assert.That(
            (getStorageParameterType "GetContentBlockDownloadUriParameters")
                .GetProperty("AuthorizedScope"),
            Is.Not.Null
        )

        Assert.That(
            (getStorageParameterType "GetContentBlockDownloadUriParameters")
                .GetProperty("ManifestAddress"),
            Is.Not.Null
        )

        Assert.That(
            (getStorageParameterType "GetContentBlockDownloadUriParameters")
                .GetProperty("StoragePoolId"),
            Is.Not.Null
        )

        Assert.That(
            (getStorageParameterType "GetContentBlockDownloadUriParameters")
                .GetProperty("Manifest"),
            Is.Null
        )

    /// Verifies that content Block Sas Sdk Methods Match Shared Parameter Contracts.
    [<Test>]
    member _.ContentBlockSasSdkMethodsMatchSharedParameterContracts() =
        assertSdkMethod "GetContentBlockUploadUri" "GetContentBlockUploadUriParameters"
        assertSdkMethod "GetContentBlockDownloadUri" "GetContentBlockDownloadUriParameters"

    /// Verifies that content Block Discovery Sdk Method Matches Shared Parameter Contract.
    [<Test>]
    member _.ContentBlockDiscoverySdkMethodMatchesSharedParameterContract() =
        let parameterType = getStorageParameterType "DiscoverContentBlocksParameters"
        Assert.That(parameterType, Is.Not.Null)
        Assert.That(parameterType.IsSubclassOf(typeof<Parameters.Storage.StorageParameters>), Is.True)
        Assert.That(parameterType.GetProperty("KeyChunkAddresses"), Is.Not.Null)
        Assert.That(parameterType.GetProperty("ContentBlockAddress"), Is.Null)
        assertSdkMethod "DiscoverContentBlocks" "DiscoverContentBlocksParameters"

    /// Verifies that get Download Uri Binding Rejects Duplicate Semantic Path Properties.
    [<Test>]
    member _.GetDownloadUriBindingRejectsDuplicateSemanticPathProperties() =
        task {
            let! result =
                bindGetDownloadUriJson
                    """
                    {
                      "ReferenceId": "11111111-1111-1111-1111-111111111111",
                      "RelativePath": "authorized/file.txt",
                      "relativePath": "other/file.txt",
                      "Sha256Hash": "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243"
                    }
                    """

            match result with
            | Error error ->
                Assert.That(error.Error, Does.Contain("Duplicate getDownloadUri request property"))
                Assert.That(error.Error, Does.Contain("RelativePath"))
            | Ok parameters -> Assert.Fail($"Expected duplicate semantic path properties to reject, but bound {parameters.RelativePath}.")
        }

    /// Verifies that get Download Uri Binding Uses Canonical Case Insensitive Request View.
    [<Test>]
    member _.GetDownloadUriBindingUsesCanonicalCaseInsensitiveRequestView() =
        task {
            let! result =
                bindGetDownloadUriJson
                    """
                    {
                      "referenceId": "11111111-1111-1111-1111-111111111111",
                      "relativePath": "src/download.fs",
                      "blake3Hash": "9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d"
                    }
                    """

            match result with
            | Error error -> Assert.Fail($"Expected canonical case-insensitive binding to succeed, got {error.Error}.")
            | Ok parameters ->
                Assert.That(parameters.ReferenceId, Is.EqualTo(Guid.Parse("11111111-1111-1111-1111-111111111111")))
                Assert.That(parameters.RelativePath, Is.EqualTo("src/download.fs"))
                Assert.That(parameters.Blake3Hash, Is.EqualTo("9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d"))
        }

    /// Verifies that get Download Uri Binding Keeps Malformed Reference Id As Bad Request Shape.
    [<Test>]
    member _.GetDownloadUriBindingKeepsMalformedReferenceIdAsBadRequestShape() =
        task {
            let! result =
                bindGetDownloadUriJson
                    """
                    {
                      "ReferenceId": "not-a-guid",
                      "RelativePath": "src/download.fs",
                      "Sha256Hash": "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243"
                    }
                    """

            match result with
            | Error error -> Assert.That(error.Error, Does.Contain("Malformed getDownloadUri request body"))
            | Ok parameters -> Assert.Fail($"Expected malformed ReferenceId to reject, but bound {parameters.ReferenceId}.")
        }

    /// Verifies that download Placement Resolution Uses Finalized Scoped Metadata Placement.
    [<Test>]
    member _.DownloadPlacementResolutionUsesFinalizedScopedMetadataPlacement() =
        let storagePoolId = StoragePoolId "pool-download-placement"
        let authorizedScope = "/download/recorded-placement.bin"
        let manifestAddress = ManifestAddress "manifest-recorded-placement"
        let contentBlockAddress = ContentBlockAddress "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"

        let recordedPlacement =
            {
                StorageAccountName = "recorded-account"
                StorageContainerName = StorageContainerName "recorded-container"
                ObjectKey = "compacted/cas/content/aaaaaaaa"
                ETag = Some "etag-recorded"
            }

        let metadata =
            { ContentBlockMetadata.Empty with
                StoragePoolId = storagePoolId
                ContentBlockAddress = contentBlockAddress
                StoragePlacement = recordedPlacement
                MetadataVersion = 7L
            }

        let repositoryId = Guid.Parse("36805fab-e95a-409e-84c2-4b02698d18c8")
        let otherRepositoryId = Guid.Parse("d12cf61c-d824-4199-98d0-b83b57e1ecc5")

        let recordAt (scope: string) : DedupeIndex.DedupeManifestRecord =
            {
                StoragePoolId = storagePoolId
                RepositoryId = repositoryId
                AuthorizedScopes =
                    [|
                        DedupeIndex.normalizeScopePath scope
                    |]
                ManifestAddress = manifestAddress
                ContentBlockAddresses = [| contentBlockAddress |]
            }

        let lookup records pool repo scope manifest block = scopedLookup records [ metadata ] pool repo scope manifest block

        let exact = [ recordAt authorizedScope ]

        Assert.That(lookup exact storagePoolId repositoryId authorizedScope manifestAddress contentBlockAddress, Is.EqualTo(Some metadata))

        let parentScope = [ recordAt "/download" ]
        Assert.That(lookup parentScope storagePoolId repositoryId authorizedScope manifestAddress contentBlockAddress, Is.EqualTo(None))
        Assert.That(lookup parentScope storagePoolId repositoryId "/download/sibling.bin" manifestAddress contentBlockAddress, Is.EqualTo(None))

        Assert.That(
            lookup parentScope storagePoolId repositoryId "/download-sibling/recorded-placement.bin" manifestAddress contentBlockAddress,
            Is.EqualTo(None)
        )

        let rootScope = [ recordAt "/" ]
        Assert.That(lookup rootScope storagePoolId repositoryId authorizedScope manifestAddress contentBlockAddress, Is.EqualTo(None))
        Assert.That(lookup rootScope storagePoolId repositoryId "/" manifestAddress contentBlockAddress, Is.EqualTo(Some metadata))

        Assert.That(lookup exact storagePoolId repositoryId "/other/scope.bin" manifestAddress contentBlockAddress, Is.EqualTo(None))

        Assert.That(lookup exact storagePoolId repositoryId "   " manifestAddress contentBlockAddress, Is.EqualTo(None))
        Assert.That(lookup exact storagePoolId repositoryId authorizedScope "manifest-other" contentBlockAddress, Is.EqualTo(None))
        Assert.That(lookup exact "pool-other" repositoryId authorizedScope manifestAddress contentBlockAddress, Is.EqualTo(None))
        Assert.That(lookup exact storagePoolId otherRepositoryId authorizedScope manifestAddress contentBlockAddress, Is.EqualTo(None))

    /// Verifies that the content block download handler asks the scoped lookup for exactly the request's storage pool,
    /// repository, scope, manifest, and block, and signs the placement that lookup returns.
    [<Test>]
    member _.ContentBlockDownloadHandlerLooksUpTheRequestScopeAndSignsItsPlacement() =
        task {
            let correlationId = "content-block-download-handler"
            let ownerId = Guid.Parse("5f0b4d7e-3c1a-4c55-9a51-0d8a3f6b2e11")
            let organizationId = Guid.Parse("8a2e6c90-77d4-4f3b-b1a8-6e5d0c4f9a22")
            let repositoryId = Guid.Parse("c3d9a1f4-2b6e-4d80-9e17-4a5b6c7d8e33")
            let storagePoolId = StoragePoolId "pool-download-handler"
            let authorizedScope = "/download/handler.bin"
            let manifestAddress = ManifestAddress(String('b', 64))
            let contentBlockAddress = ContentBlockAddress(String('c', 64))

            let placement =
                {
                    StorageAccountName = "handler-account"
                    StorageContainerName = StorageContainerName "handler-container"
                    ObjectKey = "cas/content/handler"
                    ETag = Some "etag-handler"
                }

            let metadata =
                { ContentBlockMetadata.Empty with
                    StoragePoolId = storagePoolId
                    ContentBlockAddress = contentBlockAddress
                    StoragePlacement = placement
                    MetadataVersion = 3L
                }

            let signedUri = Uri("https://handler-account.blob.core.windows.net/handler-container/cas/content/handler?sig=test")
            let lookups = ResizeArray<CorrelationId * StoragePoolId * RepositoryId * RelativePath * ManifestAddress * ContentBlockAddress>()
            let signed = ResizeArray<ContentBlockStoragePlacement * CorrelationId>()

            let scopedLookup correlationId pool repository scope manifest block =
                lookups.Add((correlationId, pool, repository, scope, manifest, block))
                Task.FromResult(Some metadata)

            let signReadUri placement correlationId =
                signed.Add((placement, correlationId))
                Task.FromResult(Ok signedUri)

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            let parameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
            parameters.OwnerId <- $"{ownerId}"
            parameters.OrganizationId <- $"{organizationId}"
            parameters.RepositoryId <- $"{repositoryId}"
            parameters.StoragePoolId <- storagePoolId
            parameters.AuthorizedScope <- authorizedScope
            parameters.ManifestAddress <- manifestAddress
            parameters.ContentBlockAddress <- contentBlockAddress
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.Sha256Hash <- String('a', 64)
            parameters.CorrelationId <- correlationId

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Request.Method <- "POST"
            context.Request.Path <- PathString "/storage/getContentBlockDownloadUri"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parameters, Constants.JsonSerializerOptions)))
            context.Response.Body <- new MemoryStream()
            context.Items[ Constants.CorrelationId ] <- correlationId

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = $"{ownerId}"
                    OrganizationId = organizationId
                    OrganizationIdString = $"{organizationId}"
                    RepositoryId = repositoryId
                    RepositoryIdString = $"{repositoryId}"
                    CorrelationId = correlationId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                }

            let handler = Storage.getContentBlockDownloadUriWith (fun _ _ _ _ -> Task.FromResult(Ok())) scopedLookup signReadUri
            let! _ = handler (fun ctx -> Task.FromResult(Some ctx)) context
            context.Response.Body.Position <- 0L
            use reader = new StreamReader(context.Response.Body)
            let! body = reader.ReadToEndAsync()

            Assert.That(
                List.ofSeq lookups,
                Is.EqualTo(
                    [
                        (correlationId, storagePoolId, repositoryId, authorizedScope, manifestAddress, contentBlockAddress)
                    ]
                ),
                "The handler must ask the scoped lookup once, for exactly the request's pool, repository, scope, manifest, and block."
            )

            Assert.That(List.ofSeq signed, Is.EqualTo([ (placement, correlationId) ]), "The handler must sign the placement the lookup returned.")
            Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK))
            Assert.That(body, Is.EqualTo(signedUri.AbsoluteUri))
        }
        :> Task

    /// Verifies that confirm Content Block Upload Rejects Blank Operation Id Before Materialization.
    [<Test>]
    member _.ConfirmContentBlockUploadRejectsBlankOperationIdBeforeMaterialization() =
        let parameters = Parameters.Storage.ConfirmContentBlockUploadParameters()
        parameters.OperationId <- "   "

        match Storage.validateConfirmCommandBeforeMaterialization parameters "corr-confirm-operation-id" with
        | Ok () -> Assert.Fail("Expected blank OperationId to be rejected before staged bytes can be materialized.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("UploadSession command requires a non-empty operation id."))

        parameters.OperationId <- "op-confirm-valid"

        match Storage.validateConfirmCommandBeforeMaterialization parameters "corr-confirm-operation-id" with
        | Ok () -> ()
        | Error error -> Assert.Fail($"Expected non-empty OperationId to pass pre-materialization validation, got {error.Error}.")

    /// Verifies that download Placement Resolution Keeps Historical Path Manifest Evidence After Replacement.
    [<Test>]
    member _.DownloadPlacementResolutionKeepsHistoricalPathManifestEvidenceAfterReplacement() =
        let repositoryId = Guid.Parse("2cd698a1-8642-4e0d-a963-e76f48afec1e")
        let authorizedScope = "/download/history-replaced.bin"
        let storagePoolId = StoragePoolId "pool-history"
        let otherStoragePoolId = StoragePoolId "pool-history-other"
        let oldManifestAddress = ManifestAddress "manifest-history-old"
        let newManifestAddress = ManifestAddress "manifest-history-new"
        let oldContentBlockAddress = ContentBlockAddress "1111111111111111111111111111111111111111111111111111111111111111"
        let newContentBlockAddress = ContentBlockAddress "2222222222222222222222222222222222222222222222222222222222222222"

        let metadata
            (storagePoolId: StoragePoolId)
            (contentBlockAddress: ContentBlockAddress)
            (account: StorageAccountName)
            (container: string)
            objectKey
            version
            =
            { ContentBlockMetadata.Empty with
                StoragePoolId = storagePoolId
                ContentBlockAddress = contentBlockAddress
                StoragePlacement =
                    {
                        StorageAccountName = account
                        StorageContainerName = StorageContainerName container
                        ObjectKey = objectKey
                        ETag = Some $"etag-{version}"
                    }
                MetadataVersion = version
            }

        let record
            (storagePoolId: StoragePoolId)
            (manifestAddress: ManifestAddress)
            (contentBlockAddress: ContentBlockAddress)
            : DedupeIndex.DedupeManifestRecord
            =
            {
                StoragePoolId = storagePoolId
                RepositoryId = repositoryId
                AuthorizedScopes = [| authorizedScope |]
                ManifestAddress = manifestAddress
                ContentBlockAddresses = [| contentBlockAddress |]
            }

        let oldMetadata = metadata storagePoolId oldContentBlockAddress "old-account" "old-container" "historical/cas/content/old" 11L
        let replacementMetadata = metadata storagePoolId newContentBlockAddress "new-account" "new-container" "historical/cas/content/new" 12L
        let otherPoolMetadata = metadata otherStoragePoolId oldContentBlockAddress "other-pool-account" "other-pool-container" "other-pool/cas/content/old" 21L

        let records =
            [
                record storagePoolId oldManifestAddress oldContentBlockAddress
                record storagePoolId newManifestAddress newContentBlockAddress
                record otherStoragePoolId oldManifestAddress oldContentBlockAddress
            ]

        let lookup =
            scopedLookup
                records
                [
                    oldMetadata
                    replacementMetadata
                    otherPoolMetadata
                ]

        Assert.That(lookup storagePoolId repositoryId authorizedScope oldManifestAddress oldContentBlockAddress, Is.EqualTo(Some oldMetadata))
        Assert.That(lookup storagePoolId repositoryId authorizedScope newManifestAddress newContentBlockAddress, Is.EqualTo(Some replacementMetadata))
        Assert.That(lookup otherStoragePoolId repositoryId authorizedScope oldManifestAddress oldContentBlockAddress, Is.EqualTo(Some otherPoolMetadata))
        Assert.That(lookup storagePoolId repositoryId "/download/other-path.bin" oldManifestAddress oldContentBlockAddress, Is.EqualTo(None))
        Assert.That(lookup storagePoolId repositoryId authorizedScope oldManifestAddress newContentBlockAddress, Is.EqualTo(None))

    /// Verifies that default Repository Dedupe Pool Resolution Uses Repository Storage Pool.
    [<Test>]
    member _.DefaultRepositoryDedupePoolResolutionUsesRepositoryStoragePool() =
        let repositoryId = Guid.Parse("9fce80dd-b0e5-462c-953d-1cc9e357d515")

        let repository = { RepositoryDto.Default with RepositoryId = repositoryId; StoragePoolId = StoragePoolRouting.defaultStoragePoolId }

        match Storage.resolveRepositoryDedupeStoragePoolId repository "corr-dedupe-pool" with
        | Error error -> Assert.Fail($"Expected default repository dedupe pool to resolve, got {error.Error}.")
        | Ok storagePoolId ->
            Assert.That(storagePoolId, Is.EqualTo(StoragePoolRouting.defaultStoragePoolId))
            Assert.That(storagePoolId, Is.Not.EqualTo(DedupeIndex.storagePoolIdForRepositoryId repositoryId))

    /// Verifies that storage Session Repository Validation Rejects Missing Or Mismatched Repository Before Routing.
    [<Test>]
    member _.StorageSessionRepositoryValidationRejectsMissingOrMismatchedRepositoryBeforeRouting() =
        let requestRepositoryId = Guid.Parse("5c213e86-a6c5-4961-95d6-c636b0592916")
        let otherRepositoryId = Guid.Parse("1a43c6b7-164d-47de-810e-940c61133365")

        match Storage.validateRepositoryExistsForStorageRequest requestRepositoryId RepositoryDto.Default "corr-missing-repo-session" with
        | Ok () -> Assert.Fail("Expected RepositoryDto.Default to be rejected before storage session routing.")
        | Error error ->
            Assert.That(error.Error, Does.Contain("RepositoryId does not exist"))
            Assert.That(error.CorrelationId, Is.EqualTo("corr-missing-repo-session"))

        let mismatchedRepository = { RepositoryDto.Default with RepositoryId = otherRepositoryId; UpdatedAt = Some Constants.DefaultTimestamp }

        match Storage.validateRepositoryExistsForStorageRequest requestRepositoryId mismatchedRepository "corr-mismatched-repo-session" with
        | Ok () -> Assert.Fail("Expected mismatched Repository.Get result to be rejected.")
        | Error error ->
            Assert.That(error.Error, Does.Contain($"{otherRepositoryId}"))
            Assert.That(error.Error, Does.Contain($"{requestRepositoryId}"))

        let matchingRepository = { mismatchedRepository with RepositoryId = requestRepositoryId }

        match Storage.validateRepositoryExistsForStorageRequest requestRepositoryId matchingRepository "corr-existing-repo-session" with
        | Error error -> Assert.Fail($"Expected existing repository to be accepted, got {error.Error}.")
        | Ok () -> Assert.Pass()

    /// Verifies that upload Session Repository Validation Rejects Cross Repository Session.
    [<Test>]
    member _.UploadSessionRepositoryValidationRejectsCrossRepositorySession() =
        let requestRepositoryId = Guid.Parse("89be65f0-fb98-45fb-bbcf-b11683948430")
        let recordedRepositoryId = Guid.Parse("77544495-e6f0-41cf-9dc5-3c23c7921ce9")

        let session =
            { UploadSessionDto.Default with UploadSessionId = Guid.Parse("b16cf0e8-ef17-49ea-92b6-9f9e3896594d"); RepositoryId = recordedRepositoryId }

        match Storage.validateUploadSessionRepositoryId requestRepositoryId session "corr-cross-repo-session" with
        | Ok () -> Assert.Fail("Expected a session from a different repository to be rejected.")
        | Error error ->
            Assert.That(error.Error, Does.Contain("RepositoryId must match the request repository"))
            Assert.That(error.Error, Does.Contain($"{recordedRepositoryId}"))
            Assert.That(error.Error, Does.Contain($"{requestRepositoryId}"))
            Assert.That(error.CorrelationId, Is.EqualTo("corr-cross-repo-session"))

        match Storage.validateUploadSessionRepositoryId recordedRepositoryId session "corr-same-repo-session" with
        | Error error -> Assert.Fail($"Expected matching repository session to be accepted, got {error.Error}.")
        | Ok () -> Assert.Pass()

    /// Verifies that start Manifest Upload Session Rejects Broad Authorized Scope.
    [<TestCase("/", "repository root")>]
    [<TestCase("/team/", "directory path")>]
    [<TestCase("/team//", "directory path")>]
    member _.StartManifestUploadSessionRejectsBroadAuthorizedScope(scope: string, expectedMessage: string) =
        match Storage.validateStartManifestUploadSessionAuthorizedScope "corr-broad-start-scope" scope with
        | Ok () -> Assert.Fail($"Expected broad AuthorizedScope '{scope}' to be rejected.")
        | Error error ->
            Assert.That(error.Error, Does.Contain(expectedMessage))
            Assert.That(error.CorrelationId, Is.EqualTo("corr-broad-start-scope"))

    /// Verifies that start Manifest Upload Session Accepts Exact File Authorized Scope.
    [<TestCase("/team/file.bin")>]
    [<TestCase("/Dockerfile")>]
    [<TestCase("/LICENSE")>]
    [<TestCase("/Makefile")>]
    [<TestCase("/team/Dockerfile")>]
    member _.StartManifestUploadSessionAcceptsExactFileAuthorizedScope(scope: string) =
        match Storage.validateStartManifestUploadSessionAuthorizedScope "corr-exact-start-scope" scope with
        | Error error -> Assert.Fail($"Expected exact file AuthorizedScope to be accepted, got {error.Error}.")
        | Ok () -> Assert.Pass()

    /// Verifies that content Block Address Validation Normalizes Uppercase Blake3 Before Route Use.
    [<Test>]
    member _.ContentBlockAddressValidationNormalizesUppercaseBlake3BeforeRouteUse() =
        let uppercaseAddress = ContentBlockAddress "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789"

        match Storage.validateContentBlockAddress "corr-normalize-content-block" uppercaseAddress with
        | Error error -> Assert.Fail($"Expected uppercase BLAKE3 ContentBlockAddress to normalize, got {error.Error}.")
        | Ok normalizedAddress ->
            Assert.That(normalizedAddress, Is.EqualTo(ContentBlockAddress "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789"))

    /// Verifies that start Manifest Upload Session Rejects Unsupported Chunking Suite Before Finalize Can Persist It.
    [<Test>]
    member _.StartManifestUploadSessionRejectsUnsupportedChunkingSuiteBeforeFinalizeCanPersistIt() =
        match Storage.validateSupportedManifestChunkingSuite "corr-start-suite" (ChunkingSuiteId "other-suite") with
        | Ok () -> Assert.Fail("Expected unsupported manifest chunking suite to be rejected before upload session start.")
        | Error error ->
            Assert.That(error.Error, Does.Contain("ChunkingSuiteId"))
            Assert.That(error.Error, Does.Contain(RabinChunking.SuiteName))
            Assert.That(error.CorrelationId, Is.EqualTo("corr-start-suite"))

        match Storage.validateSupportedManifestChunkingSuite "corr-start-rabin-suite" (ChunkingSuiteId RabinChunking.SuiteName) with
        | Error error -> Assert.Fail($"Expected Rabin suite to be accepted, got {error.Error}.")
        | Ok () -> Assert.Pass()

    /// Verifies that finalize Replay Pre Hydration Validation Accepts Payloadless Durable Manifest.
    [<Test>]
    member _.FinalizeReplayPreHydrationValidationAcceptsPayloadlessDurableManifest() =
        let payloadBytes = bytes "payload-less finalize replay"
        let block = contentBlockPayload 0L payloadBytes
        let manifest = buildManifest RabinChunking.SuiteName payloadBytes [| block |]

        let session =
            { UploadSessionDto.Default with
                StoragePoolId = manifest.StoragePoolId
                ExpectedSize = manifest.Size
                FileContentHash = manifest.FileContentHash
                ChunkingSuiteId = manifest.ChunkingSuiteId
            }

        match Storage.validateFinalizeReplayManifestBeforeHydration session manifest.ManifestAddress manifest "corr-payloadless-replay" with
        | Ok () -> Assert.Pass()
        | Error error -> Assert.Fail($"Expected payload-less replay manifest shape to validate before hydration, got {error.Error}.")

    /// Verifies that finalize Replay Pre Hydration Validation Rejects Tampered Block List Without Payloads.
    [<Test>]
    member _.FinalizeReplayPreHydrationValidationRejectsTamperedBlockListWithoutPayloads() =
        let payloadBytes = bytes "payload-less finalize replay"
        let block = contentBlockPayload 0L payloadBytes
        let manifest = buildManifest RabinChunking.SuiteName payloadBytes [| block |]

        let session =
            { UploadSessionDto.Default with
                StoragePoolId = manifest.StoragePoolId
                ExpectedSize = manifest.Size
                FileContentHash = manifest.FileContentHash
                ChunkingSuiteId = manifest.ChunkingSuiteId
            }

        let tamperedBlock = ContentBlock.Create(ContentBlockAddress "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", 0L, manifest.Size)

        let tamperedManifest =
            { manifest with
                Blocks =
                    [ tamperedBlock ]
                    |> System.Collections.Generic.List<ContentBlock>
            }

        match Storage.validateFinalizeReplayManifestBeforeHydration session manifest.ManifestAddress tamperedManifest "corr-tampered-replay" with
        | Ok () -> Assert.Fail("Expected payload-less replay with a tampered block list to fail before hydration.")
        | Error error ->
            Assert.That(error.Error, Does.Contain("stable replay manifest address"))
            Assert.That(error.CorrelationId, Is.EqualTo("corr-tampered-replay"))

    /// Verifies that finalize Manifest Hydrates And Validates Replay Evidence Before Actor Side Effects.
    [<Test>]
    member _.FinalizeManifestHydratesAndValidatesReplayEvidenceBeforeActorSideEffects() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let finalizeStart = storageServerSource.IndexOf("let FinalizeManifestUpload", StringComparison.Ordinal)
        let finalizeEnd = storageServerSource.IndexOf("let GetUploadUris", finalizeStart, StringComparison.Ordinal)

        Assert.That(finalizeStart, Is.GreaterThanOrEqualTo(0))
        Assert.That(finalizeEnd, Is.GreaterThan(finalizeStart))

        let finalizeSource = storageServerSource.Substring(finalizeStart, finalizeEnd - finalizeStart)
        let compactedStorageSource = String.Join(" ", storageServerSource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))
        let scopeValidationIndex = finalizeSource.IndexOf("validateUploadSessionScope requestContext parameters correlationId", StringComparison.Ordinal)

        let replayEventIndex = finalizeSource.IndexOf("getFinalizeReplayState requestContext parameters.OperationId correlationId", StringComparison.Ordinal)

        let replayPreHydrationValidateIndex =
            finalizeSource.IndexOf("validateFinalizeReplayManifestBeforeHydration", replayEventIndex, StringComparison.Ordinal)

        let replayHydrateIndex =
            finalizeSource.IndexOf("hydrateFinalizeReplayEvidence requestContext parameters parameters.Manifest correlationId", StringComparison.Ordinal)

        let replayValidateIndex = finalizeSource.IndexOf("validateFinalizeReplayEvidence", StringComparison.Ordinal)

        let actorHandleIndex =
            finalizeSource.IndexOf(
                "requestContext.UploadSessionActor.Handle (createFinalizeCommand evidence) requestContext.Metadata",
                StringComparison.Ordinal
            )

        let normalHydrateIndex =
            finalizeSource.IndexOf("hydrateFinalizeEvidence requestContext parameters parameters.Manifest true correlationId", StringComparison.Ordinal)

        Assert.That(scopeValidationIndex, Is.GreaterThanOrEqualTo(0))
        Assert.That(replayEventIndex, Is.GreaterThan(scopeValidationIndex))
        Assert.That(replayPreHydrationValidateIndex, Is.GreaterThan(replayEventIndex))
        Assert.That(replayHydrateIndex, Is.GreaterThan(replayPreHydrationValidateIndex))
        Assert.That(replayValidateIndex, Is.GreaterThan(replayHydrateIndex))
        Assert.That(actorHandleIndex, Is.GreaterThan(replayValidateIndex))
        Assert.That(normalHydrateIndex, Is.GreaterThan(actorHandleIndex))
        Assert.That(finalizeSource, Does.Not.Contain("hydrateFinalizeBlockPayloads context"))

        Assert.That(
            finalizeSource,
            Does.Not.Contain("ClaimedMetadata = Array.empty"),
            "Same-operation finalize replay side effects must not run with empty claimed metadata."
        )

        Assert.That(
            finalizeSource,
            Does.Not.Contain("BlockPayloads = parameters.BlockPayloads"),
            "Same-operation finalize replay side effects must not run with retry-supplied block payloads."
        )

        Assert.That(
            compactedStorageSource,
            Does.Contain(
                "validateFinalizeReplayManifestBeforeHydration requestContext.SessionForScope finalizedManifestAddress parameters.Manifest correlationId"
            ),
            "Finalize replay must validate retry manifest shape and address before reading authoritative metadata/blob placements."
        )

        Assert.That(
            compactedStorageSource,
            Does.Not.Contain(
                "validateFinalizeReplayManifestBeforeHydration requestContext.SessionForScope finalizedManifestAddress parameters.Manifest parameters.BlockPayloads correlationId"
            ),
            "Payload-less finalize replays must not validate request BlockPayloads before authoritative replay hydration."
        )

        Assert.That(
            finalizeSource,
            Does.Contain("operationAlreadyAppliedToDifferentUploadSessionEventError parameters.OperationId correlationId"),
            "Finalize must not let actor replay semantics turn a non-finalize operation-id collision into side effects."
        )

        Assert.That(
            compactedStorageSource,
            Does
                .Contain("&& not (isNull parameters.BlockPayloads)")
                .And.Contain("requestPayloads[payload.Address] <- payload")
                .And.Contain("match requestPayloads.TryGetValue address with"),
            "Fresh finalization may still use request payloads for non-claimed blocks; replay hydration opts out through the false flag."
        )

        let authoritativeUploadedHydrationIndex =
            compactedStorageSource.IndexOf(
                "manifestBlockWasUploaded requestContext.SessionForScope block -> match! tryReadFinalizeBlockPayloadFromAuthoritativeMetadata requestContext address correlationId",
                StringComparison.Ordinal
            )

        let confirmedUploadFallbackIndex = compactedStorageSource.IndexOf("confirmedBlockUploads |> Array.tryFind", StringComparison.Ordinal)

        Assert.That(
            authoritativeUploadedHydrationIndex,
            Is.GreaterThanOrEqualTo(0),
            "Uploaded replay hydration must prove session ownership before trying current authoritative metadata."
        )

        Assert.That(
            confirmedUploadFallbackIndex,
            Is.GreaterThan(authoritativeUploadedHydrationIndex),
            "ConfirmedBlockUploads must remain only a fallback after current authoritative uploaded metadata is unavailable."
        )

        Assert.That(
            compactedStorageSource,
            Does.Contain("| Some metadata -> match! readFinalizeBlockPayloadFromPlacement address metadata.StoragePlacement correlationId"),
            "Claimed reuse payload hydration must read authoritative storage placement even when request payloads exist."
        )

        Assert.That(
            finalizeSource,
            Does.Not.Contain("hydrateFinalizeEvidence requestContext parameters parameters.Manifest false correlationId"),
            "Same-operation finalize replay must not call the fresh claimed-metadata validation path."
        )

        Assert.That(
            storageServerSource,
            Does.Not.Contain("match! loadClaimedMetadataForFinalizeReplay requestContext manifest correlationId"),
            "Same-operation finalize replay must not rebuild repair evidence from upload-session claimed ranges that cleanup removes."
        )

        Assert.That(
            storageServerSource,
            Does.Not.Contain("{ authoritativeMetadata with MetadataVersion = claimedRange.MetadataVersion }"),
            "Finalize hydration must preserve current authoritative metadata versions so mixed-version claimed covers remain valid."
        )

    /// Verifies that finalize Manifest Loads Claimed Reuse Evidence From Authoritative Metadata Actor Key.
    [<Test>]
    member _.FinalizeManifestLoadsClaimedReuseEvidenceFromAuthoritativeMetadataActorKey() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let compactedSource = String.Join(" ", storageServerSource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

        Assert.That(
            compactedSource,
            Does.Contain("ContentBlockMetadataActorKey.Create claimedRange.StoragePoolId claimedRange.ContentBlockAddress"),
            "Finalize must load claimed reuse proof by the authoritative StoragePoolId + ContentBlockAddress key."
        )

        Assert.That(
            compactedSource,
            Does.Contain("readFinalizeBlockPayloadFromPlacement address metadata.StoragePlacement"),
            "Claimed reuse payload hydration must use authoritative metadata placement, not a recomputed route."
        )

    /// Verifies that finalize Claimed Reuse Evidence Allows Equivalent Current State But Fails Closed On Unsafe Drift.
    [<Test>]
    member _.FinalizeClaimedReuseEvidenceAllowsEquivalentCurrentStateButFailsClosedOnUnsafeDrift() =
        let storagePoolId = StoragePoolId "pool-finalize-replay"
        let contentBlockAddress = ContentBlockAddress "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"

        let placement =
            {
                StorageAccountName = "cas-account"
                StorageContainerName = StorageContainerName "cas-container"
                ObjectKey = "cas/content/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
                ETag = Some "etag-current"
            }

        let durableRange = { OrdinalStart = 4; OrdinalCount = 8; ActiveManifestCount = 1; PhysicalOffset = 1024L; PhysicalLength = 4096L }

        let claimedRange: ClaimedReuseRange =
            {
                StoragePoolId = storagePoolId
                ContentBlockAddress = contentBlockAddress
                OrdinalStart = durableRange.OrdinalStart
                OrdinalCount = durableRange.OrdinalCount
                PhysicalOffset = durableRange.PhysicalOffset
                PhysicalLength = durableRange.PhysicalLength
                MetadataVersion = 7L
                ClaimedAt = NodaTime.Instant.FromUtc(2026, 6, 1, 12, 0)
            }

        let currentMetadata =
            { ContentBlockMetadata.Empty with
                StoragePoolId = storagePoolId
                ContentBlockAddress = contentBlockAddress
                BlockFormatVersion = 1s
                StoragePlacement = placement
                Ranges = [| durableRange |]
                MetadataVersion = 8L
            }

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalizeReplay claimedRange currentMetadata,
            Is.True,
            "Replay hydration must not reject only because finalization advanced MetadataVersion after the original claim."
        )

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalize claimedRange currentMetadata,
            Is.True,
            "Fresh finalization must accept an already-finalized equivalent actor state when metadata version advanced."
        )

        let inactiveExactRange = { durableRange with ActiveManifestCount = 0 }

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalize claimedRange { currentMetadata with Ranges = [| inactiveExactRange |] },
            Is.True,
            "Fresh finalization may accept current exact range evidence even when metadata version advanced after the claim."
        )

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalizeReplay claimedRange { currentMetadata with StoragePoolId = StoragePoolId "pool-other" },
            Is.False,
            "Replay hydration must fail closed for the wrong storage pool."
        )

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalizeReplay
                claimedRange
                { currentMetadata with ContentBlockAddress = ContentBlockAddress "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc" },
            Is.False,
            "Replay hydration must fail closed for the wrong content block address."
        )

        let relocatedFinalizedRange = { durableRange with PhysicalOffset = durableRange.PhysicalOffset + 1L }

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalizeReplay claimedRange { currentMetadata with Ranges = [| relocatedFinalizedRange |] },
            Is.True,
            "Replay hydration must accept the actor's current finalized location after the original range was relocated."
        )

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalize claimedRange { currentMetadata with Ranges = [| relocatedFinalizedRange |] },
            Is.True,
            "Fresh finalization must accept a finalized equivalent logical range after benign metadata churn."
        )

        let inactiveRelocatedRange = { relocatedFinalizedRange with ActiveManifestCount = 0 }

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalizeReplay claimedRange { currentMetadata with Ranges = [| inactiveRelocatedRange |] },
            Is.False,
            "Replay hydration must fail closed when relocated metadata is not an active finalized range."
        )

        Assert.That(
            Storage.authoritativeClaimedRangeMatchesForFinalizeReplay
                claimedRange
                { currentMetadata with StoragePlacement = ContentBlockStoragePlacement.Empty },
            Is.False,
            "Replay hydration must fail closed when authoritative placement is missing."
        )

    /// Verifies that finalize Claimed Reuse Cover Uses Logical Ordinal Windows And Rejects Partial Covers.
    [<Test>]
    member _.FinalizeClaimedReuseCoverUsesLogicalOrdinalWindowsAndRejectsPartialCovers() =
        let storagePoolId = StoragePoolId "pool-cover"
        let contentBlockAddress = ContentBlockAddress "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"
        let claimedAt = NodaTime.Instant.FromUtc(2026, 6, 20, 12, 0)

        /// Builds claimed Range test data for the server unit storage scenarios in this file.
        let claimedRange ordinalStart ordinalCount physicalOffset physicalLength metadataVersion =
            {
                StoragePoolId = storagePoolId
                ContentBlockAddress = contentBlockAddress
                OrdinalStart = ordinalStart
                OrdinalCount = ordinalCount
                PhysicalOffset = physicalOffset
                PhysicalLength = physicalLength
                MetadataVersion = metadataVersion
                ClaimedAt = claimedAt.Plus(NodaTime.Duration.FromSeconds(int64 ordinalStart))
            }

        let wholeBlockWithSourceOffset = claimedRange 0 1 4096L 10L 11L

        Assert.That(
            Storage.claimedReuseRangesCoverManifestBlock 10L [| wholeBlockWithSourceOffset |],
            Is.True,
            "Fresh finalization must not treat a source PhysicalOffset as the manifest-local logical byte offset."
        )

        let first = claimedRange 0 1 4096L 4L 11L
        let second = claimedRange 1 1 16384L 6L 12L

        Assert.That(
            Storage.claimedReuseRangesCoverManifestBlock 10L [| second; first |],
            Is.True,
            "Fresh finalization must accept mixed-version claimed ranges that cover adjacent logical ordinal windows."
        )

        Assert.That(
            Storage.claimedReuseRangesCoverManifestBlock
                10L
                [|
                    first
                    { second with OrdinalStart = 2 }
                |],
            Is.False,
            "Fresh finalization must reject claimed-range covers with an ordinal gap."
        )

        Assert.That(
            Storage.claimedReuseRangesCoverManifestBlock
                10L
                [|
                    first
                    { second with OrdinalStart = 0 }
                |],
            Is.False,
            "Fresh finalization must reject overlapping ordinal windows that do not form a complete block cover."
        )

        Assert.That(
            Storage.claimedReuseRangesCoverManifestBlock
                10L
                [|
                    first
                    { second with PhysicalLength = 7L }
                |],
            Is.False,
            "Fresh finalization must reject claimed ranges that run past the manifest block length."
        )

    /// Verifies that finalize Claimed Reuse Fresh Hydration Selects Cover Without Whole Block Length Filter.
    [<Test>]
    member _.FinalizeClaimedReuseFreshHydrationSelectsCoverWithoutWholeBlockLengthFilter() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let compactedSource = String.Join(" ", storageServerSource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

        Assert.That(
            compactedSource,
            Does
                .Contain("claimedRangesForManifestBlockNewestFirst requestContext.SessionForScope block.Address")
                .And.Contain("trySelectClaimedRangeCover block.Size validatedClaims"),
            "Fresh finalization must validate the set of claimed ranges that covers the block."
        )

        Assert.That(
            compactedSource,
            Does.Not.Contain("&& claimedRange.PhysicalLength = physicalLength"),
            "Fresh finalization must not require a single claimed range to equal the whole manifest block length."
        )

    /// Verifies that finalize Replay Hydrates Repair Evidence From Current Manifest Metadata After Session Cleanup.
    [<Test>]
    member _.FinalizeReplayHydratesRepairEvidenceFromCurrentManifestMetadataAfterSessionCleanup() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let replayStart = storageServerSource.IndexOf("let private hydrateFinalizeReplayEvidenceFromCurrentMetadata", StringComparison.Ordinal)

        let replayEnd =
            storageServerSource.IndexOf(
                "let private hydrateFinalizeReplayEvidence",
                replayStart
                + "let private hydrateFinalizeReplayEvidenceFromCurrentMetadata"
                    .Length,
                StringComparison.Ordinal
            )

        Assert.That(replayStart, Is.GreaterThanOrEqualTo(0))
        Assert.That(replayEnd, Is.GreaterThan(replayStart))

        let replaySource = storageServerSource.Substring(replayStart, replayEnd - replayStart)
        let compactedReplaySource = String.Join(" ", replaySource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

        Assert.That(
            compactedReplaySource,
            Does
                .Contain("let manifestBlocks = manifestBlocksForPayloadHydration manifest")
                .And.Contain("tryLoadAuthoritativeContentBlockMetadataForFinalize requestContext block.Address correlationId")
                .And.Contain("readFinalizeBlockPayloadFromPlacement block.Address authoritativeMetadata.StoragePlacement correlationId")
                .And.Contain("confirmedBlockUploads |> Array.tryFind")
                .And.Contain("readFinalizeBlockPayloadFromPlacement confirmedBlock.ContentBlockAddress confirmedBlock.StoragePlacement correlationId")
                .And.Contain("no confirmed upload placement remains in the upload session")
                .And.Contain("ClaimedMetadata = metadata.ToArray()"),
            "Finalize replay repair must prefer current metadata, fall back to retained confirmed upload placement, and fail closed after cleanup."
        )

        Assert.That(
            replaySource,
            Does
                .Not
                .Contain("manifestBlocksRequiringClaimedMetadata")
                .And.Not.Contain("ClaimedReuseRanges"),
            "Cleanup removes transient claimed-reuse arrays, so replay repair cannot depend on them."
        )

    /// Verifies that finalize Manifest Hydrates Claimed Metadata Only For Blocks Not Satisfied By Confirmed Uploads.
    [<Test>]
    member _.FinalizeManifestHydratesClaimedMetadataOnlyForBlocksNotSatisfiedByConfirmedUploads() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let compactedSource = String.Join(" ", storageServerSource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

        Assert.That(compactedSource, Does.Contain("manifestBlocksRequiringClaimedMetadata requestContext.SessionForScope manifest"))

        Assert.That(
            compactedSource,
            Does.Contain("not (manifestBlockWasUploaded session block)"),
            "Claimed metadata hydration must skip stale claims for manifest blocks already satisfied by confirmed uploads."
        )

    /// Verifies that download authorization uses the keyed scoped lookup, never a snapshot of the index.
    [<Test>]
    member _.DownloadAuthorizationUsesTheKeyedScopedLookup() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)

        Assert.That(storageServerSource, Does.Contain("DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadata"))
        Assert.That(storageServerSource, Does.Not.Contain("Snapshot correlationId"))

    /// Verifies that content Block Download Sas Uses Finalized Placement Instead Of Current Route.
    [<Test>]
    member _.ContentBlockDownloadSasUsesFinalizedPlacementInsteadOfCurrentRoute() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let handlerStart = storageServerSource.IndexOf("let internal getContentBlockDownloadUriWith", StringComparison.Ordinal)
        let handlerEnd = storageServerSource.IndexOf("/// Discovers reusable ContentBlocks", handlerStart, StringComparison.Ordinal)

        Assert.That(handlerStart, Is.GreaterThanOrEqualTo(0))
        Assert.That(handlerEnd, Is.GreaterThan(handlerStart))

        let handlerSource = storageServerSource.Substring(handlerStart, handlerEnd - handlerStart)
        let compactedSource = String.Join(" ", handlerSource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

        Assert.That(
            compactedSource,
            Does.Contain("Ok storagePlacement -> match! signReadUri storagePlacement correlationId"),
            "Download URI generation must use the finalized ContentBlockMetadata.StoragePlacement returned by the DedupeIndex lookup."
        )

        Assert.That(
            compactedSource,
            Does.Contain(
                "getContentBlockDownloadUriWith validateReachableContentBlockDownloadPlan DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadata (fun placement correlationId -> createAzureContentBlockSasUriForPlacement placement azureBlobReadPermissions correlationId)"
            ),
            "The route must sign the placement with the read SAS signer and look it up through the scoped DedupeIndex lookup."
        )

        Assert.That(
            handlerSource,
            Does.Not.Contain("expectedContentBlockStoragePlacement"),
            "Download URI generation must not recompute the CAS object key from the current route after finalization."
        )

        Assert.That(
            handlerSource,
            Does.Not.Contain("resolveUploadSessionStoragePoolRoute"),
            "Download URI generation must not follow upload-session/current route state after finalized placement is recorded."
        )

    /// Verifies that upload Session Backed Sas Uses Recorded Session Pool Route.
    [<Test>]
    member _.UploadSessionBackedSasUsesRecordedSessionPoolRoute() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let compactedSource = String.Join(" ", storageServerSource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

        Assert.That(compactedSource, Does.Contain("resolveUploadSessionStoragePoolRoute session.RepositoryId session.StoragePoolId"))

        Assert.That(
            compactedSource,
            Does.Contain("resolveUploadSessionStoragePoolRoute requestContext.SessionForScope.RepositoryId requestContext.SessionForScope.StoragePoolId")
        )

        Assert.That(storageServerSource, Does.Contain("StoragePoolId = storagePoolId"))
        Assert.That(storageServerSource, Does.Contain("parameters.StoragePoolId"))
        Assert.That(storageServerSource, Does.Contain("validatePlan context repositoryId parameters correlationId"))
        Assert.That(storageServerSource, Does.Contain("validateManifestForContentBlockDownload scopedLookup repositoryId parameters"))
        Assert.That(storageServerSource, Does.Contain("DedupeIndexActor.discover correlationId storagePoolId keyChunkAddresses"))

        let planValidation = compactedSource.IndexOf("validatePlan context repositoryId parameters correlationId", StringComparison.Ordinal)

        let placementLookup =
            compactedSource.IndexOf("validateManifestForContentBlockDownload scopedLookup repositoryId parameters correlationId", StringComparison.Ordinal)

        Assert.That(planValidation, Is.GreaterThanOrEqualTo(0))
        Assert.That(placementLookup, Is.GreaterThan(planValidation))

    /// Verifies that discover Content Blocks Validates Repository Before Resolving Shared Dedupe Pool.
    [<Test>]
    member _.DiscoverContentBlocksValidatesRepositoryBeforeResolvingSharedDedupePool() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)
        let handlerStart = storageServerSource.IndexOf("let DiscoverContentBlocks: HttpHandler =", StringComparison.Ordinal)
        let handlerEnd = storageServerSource.IndexOf("let StartManifestUploadSession: HttpHandler =", handlerStart, StringComparison.Ordinal)

        Assert.That(handlerStart, Is.GreaterThanOrEqualTo(0))
        Assert.That(handlerEnd, Is.GreaterThan(handlerStart))

        let handlerSource = storageServerSource.Substring(handlerStart, handlerEnd - handlerStart)

        let repositoryValidation =
            handlerSource.IndexOf("validateRepositoryExistsForStorageRequest repositoryId repositoryDto correlationId", StringComparison.Ordinal)

        let poolResolution = handlerSource.IndexOf("resolveRepositoryDedupeStoragePoolId repositoryDto correlationId", StringComparison.Ordinal)
        let dedupeLookup = handlerSource.IndexOf("DedupeIndexActor.discover correlationId storagePoolId keyChunkAddresses", StringComparison.Ordinal)

        Assert.That(repositoryValidation, Is.GreaterThanOrEqualTo(0))
        Assert.That(poolResolution, Is.GreaterThan(repositoryValidation))
        Assert.That(dedupeLookup, Is.GreaterThan(poolResolution))

    /// Verifies that upload Session Staging Cleanup Uses Recorded Session Pool Route.
    [<Test>]
    member _.UploadSessionStagingCleanupUsesRecordedSessionPoolRoute() =
        let servicesPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors", "Services.Actor.fs"))
        let servicesSource = File.ReadAllText(servicesPath)
        let cleanupStart = servicesSource.IndexOf("let deleteUploadSessionStagingPayloads", StringComparison.Ordinal)
        let cleanupEnd = servicesSource.IndexOf("let getAzureBlobClientForFileVersion", cleanupStart, StringComparison.Ordinal)

        Assert.That(cleanupStart, Is.GreaterThanOrEqualTo(0))
        Assert.That(cleanupEnd, Is.GreaterThan(cleanupStart))

        let cleanupSource = servicesSource.Substring(cleanupStart, cleanupEnd - cleanupStart)
        let compactedSource = String.Join(" ", cleanupSource.Split([| '\r'; '\n'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

        Assert.That(
            compactedSource,
            Does.Contain("resolveUploadSessionStoragePoolRoute session.RepositoryId session.StoragePoolId"),
            "Cleanup must resolve the route from the session's recorded StoragePoolId, not current repository state."
        )

        Assert.That(
            compactedSource,
            Does.Not.Contain("StoragePoolRouting.resolveRepositoryRoute repositoryDto correlationId"),
            "Cleanup must not reload the repository and follow mutable route state after SAS issuance."
        )

    /// Verifies that confirm Actor Rejection Keeps Final Cas Placement.
    [<Test>]
    member _.ConfirmActorRejectionKeepsFinalCasPlacement() =
        let storageServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Storage.Server.fs"))
        let storageServerSource = File.ReadAllText(storageServerPath)

        let compactedSource =
            storageServerSource
                .Replace("\r", String.Empty)
                .Replace("\n", String.Empty)
                .Replace(" ", String.Empty)

        Assert.That(storageServerSource, Does.Not.Contain("shouldDeleteCreatedFinalContentBlockPayload"))
        Assert.That(compactedSource, Does.Not.Contain("deleteContentBlockPayloadBestEffortfinalMaterialization.StoragePlacement"))
        Assert.That(compactedSource, Does.Contain("deleteContentBlockStagingPayloadparameters.StoragePlacement"))
