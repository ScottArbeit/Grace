namespace Grace.CLI.Tests

open Azure
open Grace.CLI
open Grace.SDK
open Grace.Shared
open Grace.Shared.Parameters.Storage
open Grace.Shared.Utilities
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open Grace.Types.UploadSession
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks

/// Exercises manifest upload sdk behavior.
[<NonParallelizable>]
type ManifestUploadSdkTests() =
    static member private PseudoRandomBytes length =
        let bytes = Array.zeroCreate<byte> length
        /// Tracks state changes so this scenario can assert the resulting side effect explicitly.
        let mutable state = 0x4567abcdu

        for index in 0 .. length - 1 do
            state <- state ^^^ (state <<< 13)
            state <- state ^^^ (state >>> 17)
            state <- state ^^^ (state <<< 5)
            bytes[index] <- byte (state &&& 0xffu)

        bytes

    /// Builds a file of `chunkCount` different chunks a little over the 8 KiB minimum, so a small file has many ContentBlocks.
    /// Rabin cuts depend only on the last 64 bytes, so ending each chunk with the bytes that ended a natural chunk cuts there.
    static member private SmallChunkBytes chunkCount =
        let sample = ManifestUploadSdkTests.PseudoRandomBytes(RabinChunking.MaximumChunkSize * 4)

        let natural =
            RabinChunking.chunkBytes sample
            |> Array.find (fun chunk -> chunk.Length < RabinChunking.MaximumChunkSize)

        let naturalEnd = int natural.Offset + natural.Length
        let ending = sample[naturalEnd - RabinChunking.WindowSize .. naturalEnd - 1]
        let body = ManifestUploadSdkTests.PseudoRandomBytes(RabinChunking.MinimumChunkSize)

        Array.init chunkCount (fun index ->
            let chunk = Array.append body ending

            BitConverter.TryWriteBytes(Span<byte>(chunk), index)
            |> ignore

            chunk)
        |> Array.concat

    static member private TextLikePseudoRandomBytes length =
        ManifestUploadSdkTests.PseudoRandomBytes length
        |> Array.map (fun value -> if value = 0uy then 1uy else value)

    static member private BinaryPolicy thresholdBytes = { ManifestEligibilityPolicy.Default with ThresholdBytes = thresholdBytes; BinaryScanBytes = 16 }

    static member private ComputeSha256Hash(bytes: byte array) = Sha256Hash(byteArrayToString (SHA256.HashData(bytes).AsSpan()))

    static member private UploadParameters correlationId fileVersions =
        let parameters = GetUploadMetadataForFilesParameters()
        parameters.OwnerId <- "22222222-2222-2222-2222-222222222222"
        parameters.OwnerName <- "owner"
        parameters.OrganizationId <- "33333333-3333-3333-3333-333333333333"
        parameters.OrganizationName <- "org"
        parameters.RepositoryId <- "11111111-1111-1111-1111-111111111111"
        parameters.RepositoryName <- "repo"
        parameters.CorrelationId <- correlationId
        parameters.FileVersions <- fileVersions
        parameters

    static member private Decision correlationId sessionId operationId =
        let session =
            { UploadSessionDto.Default with
                UploadSessionId = sessionId
                RepositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111")
                LastOperationId = Some operationId
            }

        let decision = { Session = session; OperationId = operationId; Events = []; WasIdempotentReplay = false; Message = "accepted" }

        Task.FromResult(Ok(GraceReturnValue.Create decision correlationId))

    static member private ClaimDecision correlationId sessionId operationId claimedRanges =
        let session =
            { UploadSessionDto.Default with
                UploadSessionId = sessionId
                RepositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111")
                ClaimedReuseRanges = claimedRanges
                LastOperationId = Some operationId
            }

        let decision = { Session = session; OperationId = operationId; Events = []; WasIdempotentReplay = false; Message = "accepted" }

        Task.FromResult(Ok(GraceReturnValue.Create decision correlationId))

    static member private DiscoveryPolicy minimumReuseRunLength =
        {
            MaxKeyChunkAddresses = 256
            MaxCandidateWindowsPerKeyChunk = 4
            MaxWindowChunks = 256
            MaxResponseProtectedChunks = 16384
            ResponseTtlSeconds = 300
            MinimumAcceptedReuseRunLength = minimumReuseRunLength
            PositiveCandidatesEnabled = true
            EmptyResponseMeansAbsent = false
            IsAuthoritative = false
        }

    static member private EmptyDiscovery correlationId requested =
        {
            RequestedKeyChunkCount = requested
            AcceptedKeyChunkCount = requested
            Policy = ManifestUploadSdkTests.DiscoveryPolicy 8
            CandidateContentBlocks = Array.empty
            IsPartial = false
            Message = "empty discovery is non-authoritative"
        }
        |> fun discovery -> Task.FromResult(Ok(GraceReturnValue.Create discovery correlationId))

    static member private ProtectedChunkAddress storagePoolId chunkAddress =
        let preimage = $"grace.dedupe-index.v1.protected-window\n{storagePoolId}\n{chunkAddress}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(preimage))
        $"protected-sha256:{Convert.ToHexString(hash).ToLowerInvariant()}"

    static member private Placement contentBlockAddress eTag =
        {
            StorageAccountName = "cas-account"
            StorageContainerName = StorageContainerName "cas-container"
            ObjectKey = StorageKeys.contentBlockObjectKey contentBlockAddress
            ETag = eTag
        }

    static member private CreateRequest tempPath (fileVersion: FileVersion) correlationId : ManifestUpload.ManifestUploadRequest =
        {
            OwnerId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            OwnerName = "owner"
            OrganizationId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            OrganizationName = "org"
            RepositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            RepositoryName = "repo"
            BranchId = "44444444-4444-4444-4444-444444444444"
            AuthorizedScope = fileVersion.RelativePath
            FileVersion = fileVersion
            LocalFilePath = tempPath
            CorrelationId = correlationId
            PlannerOptions = { LocalPlanner.Options.Default with EligibilityPolicy = ManifestUploadSdkTests.BinaryPolicy 1024L }
        }

    /// Creates the client configuration, the Library preparation, and the matching prepared session for one file's bytes.
    static member private PreparedLibraryUpload(bytes: byte array) =
        let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
        configuration.OwnerId <- Guid.NewGuid()
        configuration.OrganizationId <- Guid.NewGuid()
        configuration.RepositoryId <- Guid.NewGuid()
        let operationId = Guid.NewGuid()
        let sessionId = Guid.NewGuid()

        let prepared: Grace.Types.Library.LibraryContentPreparationDto =
            {
                UploadSessionId = sessionId
                AuthorizedScope = $"Library/{sessionId:D}"
                StoragePoolId = "prepared"
                Size = bytes.LongLength
                Sha256Hash = ManifestUploadSdkTests.ComputeSha256Hash bytes
                Blake3Hash = ContentAddress.computeBlake3Hex bytes
            }

        let session =
            { UploadSessionDto.Default with
                UploadSessionId = sessionId
                OwnerId = configuration.OwnerId
                OrganizationId = configuration.OrganizationId
                RepositoryId = configuration.RepositoryId
                StoragePoolId = prepared.StoragePoolId
                AuthorizedScope = prepared.AuthorizedScope
                FileContentHash = prepared.Blake3Hash
                ExpectedSize = prepared.Size
                ChunkingSuiteId = RabinChunking.SuiteName
                LibraryPreparation = Some { OperationId = operationId; PrincipalId = "writer"; ExpectedSha256 = prepared.Sha256Hash }
            }

        configuration, operationId, prepared, session

    /// Verifies that content block upload conflict detection only accepts azure blob already exists conflict.
    [<Test>]
    member _.ContentBlockUploadConflictDetectionOnlyAcceptsAzureBlobAlreadyExistsConflict() =
        let existingBlob = RequestFailedException(409, "The specified blob already exists.", "BlobAlreadyExists", null)
        let leaseConflict = RequestFailedException(409, "There is a lease conflict.", "LeaseAlreadyPresent", null)
        let forbidden = RequestFailedException(403, "Forbidden.", "BlobAlreadyExists", null)

        Assert.That(Storage.isExistingContentBlockUploadConflict existingBlob, Is.True)
        Assert.That(Storage.isExistingContentBlockUploadConflict leaseConflict, Is.False)
        Assert.That(Storage.isExistingContentBlockUploadConflict forbidden, Is.False)

    /// A bad second entry must refuse the entire metadata request before provider selection.
    [<Test>]
    member _.UploadMetadataRejectsMixedBlake3Batch() =
        task {
            let valid = FileVersion.CreateWithHashes "a.bin" (String.replicate 64 "a") (String.replicate 64 "b") "" true 1L
            let invalid = FileVersion(RelativePath = "b.bin", Sha256Hash = valid.Sha256Hash, Blake3Hash = "bad")
            let parameters = ManifestUploadSdkTests.UploadParameters "invalid-batch" [| valid; invalid |]

            match! Storage.GetUploadMetadataForFiles parameters with
            | Ok _ -> Assert.Fail "Accepted a batch containing an invalid digest."
            | Error error -> Assert.That(error.Error, Does.Contain "BLAKE3")
        }

    /// Reject the missing digest before looking for a local file or starting a session.
    [<Test>]
    member _.ManifestUploadRejectsMissingBlake3BeforePlanning() =
        task {
            let file = FileVersion(RelativePath = "a.bin", Sha256Hash = String.replicate 64 "a")
            let request = ManifestUploadSdkTests.CreateRequest "" file "missing-blake3"

            match! ManifestUpload.uploadFileWithClient Unchecked.defaultof<_> request with
            | Ok _ -> Assert.Fail "Accepted a manifest upload without BLAKE3."
            | Error error -> Assert.That(error.Error, Does.Contain "BLAKE3")
        }

    /// An invalid digest must leave caller-supplied metadata untouched.
    [<Test>]
    member _.WholeFileUploadRejectsInvalidBlake3BeforeMetadataChanges() =
        task {
            let file = FileVersion(RelativePath = "a.bin", Sha256Hash = String.replicate 64 "a", Blake3Hash = "bad")
            let metadata = Dictionary<string, string>()

            match! Storage.SaveFileToObjectStorageWithMetadata RepositoryId.Empty file (Uri "https://example.invalid/") metadata "invalid-upload" with
            | Ok _ -> Assert.Fail "Accepted an invalid upload digest."
            | Error error -> Assert.That(error.Error, Does.Contain "BLAKE3")

            Assert.That(metadata, Is.Empty)
        }

    /// A missing digest must stop the download before requesting a URI or transferring bytes.
    [<Test>]
    member _.WholeFileDownloadRejectsMissingBlake3() =
        task {
            let file = FileVersion(RelativePath = "a.bin", Sha256Hash = String.replicate 64 "a")
            let parameters = GetDownloadUriParameters(CorrelationId = "invalid-download")
            let mutable transfers = 0

            let transfer () =
                transfers <- transfers + 1
                Task.FromResult(Error(GraceError.Create "Unexpected transfer" parameters.CorrelationId))

            let! result = Storage.downloadWithTransfer file parameters.CorrelationId transfer
            Assert.That(transfers, Is.Zero)

            let! publicResult = Storage.GetFileFromObjectStorage parameters file parameters.CorrelationId

            for response in [ result; publicResult ] do
                match response with
                | Ok _ -> Assert.Fail "Accepted a download without BLAKE3."
                | Error error -> Assert.That(error.Error, Does.Contain "BLAKE3")
        }

    /// Verifies that whole file local object cache name includes blake3.
    [<Test>]
    member _.WholeFileLocalObjectCacheNameIncludesBlake3() =
        let fileVersion =
            FileVersion.CreateWithHashes
                (RelativePath "src/cache/whole-file.txt")
                (Sha256Hash "sha256-value")
                (Blake3Hash(String.replicate 64 "a"))
                String.Empty
                false
                10L

        Assert.That(fileVersion.GetObjectFileName, Is.EqualTo("whole-file_sha256-value.txt"))
        Assert.That(Storage.getLocalObjectCacheFileName fileVersion, Is.EqualTo($"whole-file_sha256-value_{fileVersion.Blake3Hash}.txt"))

    /// Verifies that whole file local object cache name includes blake3 for extensionless files.
    [<Test>]
    member _.WholeFileLocalObjectCacheNameIncludesBlake3ForExtensionlessFiles() =
        let fileVersion =
            FileVersion.CreateWithHashes (RelativePath "Dockerfile") (Sha256Hash "sha256-value") (Blake3Hash(String.replicate 64 "a")) String.Empty false 10L

        Assert.That(fileVersion.GetObjectFileName, Is.EqualTo("Dockerfile_sha256-value"))
        Assert.That(Storage.getLocalObjectCacheFileName fileVersion, Is.EqualTo($"Dockerfile_sha256-value_{fileVersion.Blake3Hash}"))

    /// Verifies that upload metadata matching includes blake3 when path and sha collide.
    [<Test>]
    member _.UploadMetadataMatchingIncludesBlake3WhenPathAndShaCollide() =
        let firstFileVersion =
            FileVersion.CreateWithHashes
                (RelativePath "src/cache/collision.txt")
                (Sha256Hash "same-sha256")
                (Blake3Hash(String.replicate 64 "a"))
                String.Empty
                false
                10L

        let secondFileVersion =
            FileVersion.CreateWithHashes
                (RelativePath "src/cache/collision.txt")
                (Sha256Hash "same-sha256")
                (Blake3Hash(String.replicate 64 "b"))
                String.Empty
                false
                10L

        let uploadMetadata: Parameters.Storage.UploadMetadata =
            {
                RelativePath = secondFileVersion.RelativePath
                BlobUriWithSasToken = Uri("https://example.test/upload")
                Sha256Hash = secondFileVersion.Sha256Hash
                Blake3Hash = secondFileVersion.Blake3Hash
                ContentReference = FileContentReference.WholeFileContent
            }

        let matchedFileVersion =
            Services.findFileVersionForUploadMetadata
                [|
                    firstFileVersion
                    secondFileVersion
                |]
                uploadMetadata

        Assert.That(matchedFileVersion, Is.EqualTo(secondFileVersion))

    /// Verifies that upload metadata identity includes path sha256 and blake3 for whole file lookup.
    [<Test>]
    member _.UploadMetadataIdentityIncludesPathSha256AndBlake3ForWholeFileLookup() =
        let localFileVersion =
            LocalFileVersion.CreateWithHashes
                (RelativePath "src/cache/collision.txt")
                (Sha256Hash "same-sha256")
                (Blake3Hash(String.replicate 64 "d"))
                false
                10L
                (NodaTime.Instant.FromUtc(2026, 6, 22, 12, 0))
                true
                DateTime.UtcNow

        let uploadMetadata: Parameters.Storage.UploadMetadata =
            {
                RelativePath = localFileVersion.RelativePath
                BlobUriWithSasToken = Uri("https://example.test/upload")
                Sha256Hash = localFileVersion.Sha256Hash
                Blake3Hash = localFileVersion.Blake3Hash
                ContentReference = FileContentReference.WholeFileContent
            }

        Assert.That(Services.localFileVersionIdentity localFileVersion, Is.EqualTo(Services.uploadMetadataIdentity uploadMetadata))

    /// Verifies that manifest upload flow starts uploads confirms and finalizes new blocks only.
    [<Test>]
    member _.ManifestUploadFlowStartsUploadsConfirmsAndFinalizesNewBlocksOnly() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 0uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload"
            let sessionIds = ResizeArray<UploadSessionId>()
            let calls = ResizeArray<string>()
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            let confirmedBlocks = Dictionary<ContentBlockAddress, byte array>()
            let confirmedPlacements = Dictionary<ContentBlockAddress, ContentBlockStoragePlacement>()
            /// Tracks finalized Manifest changes so this scenario can assert the resulting side effect explicitly.
            let mutable finalizedManifest = None

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession =
                            fun parameters ->
                                Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                calls.Add("start")
                                sessionIds.Add(parameters.UploadSessionId)
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                calls.Add("discover")
                                ManifestUploadSdkTests.EmptyDiscovery correlationId parameters.KeyChunkAddresses.Length
                        IssueDedupeDiscovery =
                            fun parameters ->
                                Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                                calls.Add("issue-discovery")
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                                calls.Add("claim")
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        RegisterBlockUpload =
                            fun parameters ->
                                Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                calls.Add($"register:{parameters.ContentBlockAddress}")
                                Assert.That(parameters.ExpectedPayloadLength, Is.GreaterThan(0L))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                Assert.That(parameters.UploadSessionId, Is.EqualTo(sessionIds[0]))
                                calls.Add($"upload:{parameters.ContentBlockAddress}")
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement =
                                    { ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}") with
                                        StorageAccountName = "custom-shard-account"
                                        ObjectKey = $"staging/custom/{parameters.UploadSessionId:N}/{parameters.ContentBlockAddress}"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded =
                            fun parameters ->
                                Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                calls.Add($"confirm:{parameters.ContentBlockAddress}")
                                confirmedBlocks[parameters.ContentBlockAddress] <- parameters.Payload
                                confirmedPlacements[parameters.ContentBlockAddress] <- parameters.StoragePlacement
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest =
                            fun parameters ->
                                Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                calls.Add("finalize")
                                finalizedManifest <- Some parameters.Manifest
                                Assert.That(parameters.BlockPayloads, Is.Empty)
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client (ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId)

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    let uploadResult = returnValue.ReturnValue
                    Assert.That(uploadResult.UsedManifestUpload, Is.True)
                    Assert.That(uploadResult.UploadedBlockCount, Is.EqualTo(uploadedBlocks.Count))
                    Assert.That(uploadResult.FileVersion.ContentReference.ReferenceType, Is.EqualTo(FileContentReferenceType.FileManifest))
                    Assert.That(uploadResult.Manifest, Is.EqualTo(finalizedManifest))
                    Assert.That(uploadResult.FileVersion.Blake3Hash, Is.EqualTo(Blake3Hash(ContentAddress.computeBlake3Hex payload)))
                    Assert.That(sessionIds |> Seq.distinct |> Seq.length, Is.EqualTo(1))
                    Assert.That(calls[0], Is.EqualTo("start"))
                    Assert.That(calls[calls.Count - 1], Is.EqualTo("finalize"))

                    Assert.That(calls, Does.Contain("discover"))
                    Assert.That(calls, Does.Not.Contain("issue-discovery"))
                    Assert.That(calls, Does.Not.Contain("claim"))

                    Assert.That(uploadedBlocks.Keys, Is.EquivalentTo(confirmedBlocks.Keys))

                    Assert.That(
                        uploadedBlocks.Values
                        |> Seq.forall (fun bytes -> bytes.Length > 0),
                        Is.True
                    )

                    Assert.That(confirmedBlocks.Values |> Seq.sumBy Array.length, Is.Zero, "Confirm must not transmit the uploaded bytes again.")

                    Assert.That(
                        confirmedPlacements.Values
                        |> Seq.map (fun placement -> placement.StorageAccountName),
                        Is.All.EqualTo("custom-shard-account")
                    )

                    Assert.That(
                        confirmedPlacements.Values
                        |> Seq.forall (fun placement -> placement.ObjectKey.StartsWith("staging/custom/")),
                        Is.True
                    )
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that small source file uses whole file content without starting manifest session.
    [<Test>]
    member _.SmallSourceFileUsesWholeFileContentWithoutStartingManifestSession() =
        task {
            let payload = Encoding.UTF8.GetBytes("module Tiny\n\nlet answer = 42\n")
            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-small-source-{Guid.NewGuid():N}.fs")
            let correlationId = "corr-sdk-manifest-small-source"

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "Tiny.fs"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        false
                        (int64 payload.Length)

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun _ -> failwith "Small source files must not start manifest upload sessions."
                        DiscoverContentBlocks = fun _ -> failwith "Small source files must not discover manifest blocks."
                        IssueDedupeDiscovery = fun _ -> failwith "Small source files must not issue dedupe discovery."
                        ClaimReuseRanges = fun _ -> failwith "Small source files must not claim manifest ranges."
                        RegisterBlockUpload = fun _ -> failwith "Small source files must not register manifest blocks."
                        UploadContentBlock = fun _ _ -> failwith "Small source files must not upload manifest blocks."
                        ConfirmBlockUploaded = fun _ -> failwith "Small source files must not confirm manifest blocks."
                        FinalizeManifest = fun _ -> failwith "Small source files must not finalize manifests."
                    }

                let! result = ManifestUpload.uploadFileWithClient client (ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId)

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    let uploadResult = returnValue.ReturnValue
                    Assert.That(uploadResult.UsedManifestUpload, Is.False)
                    Assert.That(uploadResult.UploadedBlockCount, Is.EqualTo(0))
                    Assert.That(uploadResult.FileVersion.Blake3Hash, Is.EqualTo(fileVersion.Blake3Hash))
                    Assert.That(uploadResult.FileVersion.ContentReference.ReferenceType, Is.EqualTo(FileContentReferenceType.WholeFileContent))
                    Assert.That(uploadResult.Manifest, Is.EqualTo(None))
                    Assert.That(uploadResult.UploadSessionId, Is.EqualTo(None))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that large compressed text uses manifest upload by default policy.
    [<Test>]
    member _.LargeCompressedTextUsesManifestUploadByDefaultPolicy() =
        task {
            let payload =
                ManifestUploadSdkTests.TextLikePseudoRandomBytes(
                    int ManifestEligibilityPolicy.Default.ThresholdBytes
                    + 65536
                )

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-large-text-{Guid.NewGuid():N}.txt")
            let correlationId = "corr-sdk-manifest-large-text"
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "large.txt"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        false
                        (int64 payload.Length)

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks = fun parameters -> ManifestUploadSdkTests.EmptyDiscovery correlationId parameters.KeyChunkAddresses.Length
                        IssueDedupeDiscovery = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        RegisterBlockUpload = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client (ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId)

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    let uploadResult = returnValue.ReturnValue
                    Assert.That(uploadResult.UsedManifestUpload, Is.True)
                    Assert.That(uploadResult.UploadedBlockCount, Is.EqualTo(uploadedBlocks.Count))
                    Assert.That(uploadResult.FileVersion.ContentReference.ReferenceType, Is.EqualTo(FileContentReferenceType.FileManifest))
                    Assert.That(uploadResult.Manifest, Is.Not.EqualTo(None))
                    Assert.That(uploadResult.UploadSessionId, Is.Not.EqualTo(None))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that upload files to object storage falls back only for non manifest results.
    [<Test>]
    member _.UploadFilesToObjectStorageFallsBackOnlyForNonManifestResults() =
        task {
            let correlationId = "corr-cli-manifest-fallback-routing"

            let manifestFile =
                FileVersion.CreateWithHashes "large.bin" (Sha256Hash "manifest-sha") (Blake3Hash(String.replicate 64 "e")) String.Empty true 2048L

            let ineligibleFile =
                FileVersion.CreateWithHashes "small.fs" (Sha256Hash "ineligible-sha") (Blake3Hash(String.replicate 64 "f")) String.Empty false 128L

            let manifestAttempts = ResizeArray<string>()
            let wholeFileFallbacks = ResizeArray<FileVersion array>()

            /// Builds manifest upload test data used to exercise CLI manifest Upload behavior.
            let manifestUpload (fileVersion: FileVersion) : Task<GraceResult<ManifestUpload.ManifestUploadResult>> =
                task {
                    manifestAttempts.Add(fileVersion.RelativePath)

                    let result: ManifestUpload.ManifestUploadResult =
                        {
                            FileVersion = fileVersion
                            Manifest = None
                            UploadSessionId = None
                            UploadedBlockCount = if fileVersion.RelativePath = manifestFile.RelativePath then 1 else 0
                            UsedManifestUpload = fileVersion.RelativePath = manifestFile.RelativePath
                        }

                    return Ok(GraceReturnValue.Create result correlationId)
                }

            /// Builds whole file upload test data used to exercise CLI manifest Upload behavior.
            let wholeFileUpload (parameters: GetUploadMetadataForFilesParameters) =
                task {
                    Assert.That(parameters.BranchId, Is.EqualTo("44444444-4444-4444-4444-444444444444"))
                    wholeFileFallbacks.Add(parameters.FileVersions)
                    return Ok(GraceReturnValue.Create parameters.FileVersions correlationId)
                }

            let parameters = ManifestUploadSdkTests.UploadParameters correlationId [| manifestFile; ineligibleFile |]
            parameters.BranchId <- "44444444-4444-4444-4444-444444444444"

            let! result = Services.uploadFilesToObjectStorageWithClients manifestUpload wholeFileUpload parameters

            match result with
            | Error error -> Assert.Fail($"{error.Error}{Environment.NewLine}{serialize error.Properties}")
            | Ok returnValue ->
                Assert.That(returnValue.ReturnValue, Is.EquivalentTo([| manifestFile; ineligibleFile |]))

                Assert.That(
                    manifestAttempts,
                    Is.EquivalentTo(
                        [|
                            manifestFile.RelativePath
                            ineligibleFile.RelativePath
                        |]
                    )
                )

                Assert.That(wholeFileFallbacks.Count, Is.EqualTo(1))
                Assert.That(wholeFileFallbacks[0].Length, Is.EqualTo(1))
                Assert.That(wholeFileFallbacks[0][0], Is.EqualTo(ineligibleFile))
        }

    /// Verifies that manifest upload claims valid discovery candidate and skips uploading claimed block.
    [<Test>]
    member _.ManifestUploadClaimsValidDiscoveryCandidateAndSkipsUploadingClaimedBlock() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 1uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-reuse-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-reuse"
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            let confirmedBlocks = Dictionary<ContentBlockAddress, byte array>()
            let claimedHints = ResizeArray<ContentBlockReuseRangeHint>()

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "reuse-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath
                let claimedBlock = plan.Blocks[0]
                let storagePoolId = StoragePoolId $"{request.RepositoryId}"
                let protectedKeyChunkAddress = ManifestUploadSdkTests.ProtectedChunkAddress storagePoolId claimedBlock.KeyChunkAddress

                Assert.That(protectedKeyChunkAddress, Does.StartWith("protected-sha256:"))
                Assert.That(protectedKeyChunkAddress, Is.Not.EqualTo($"{storagePoolId}|{claimedBlock.KeyChunkAddress}"))

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                Assert.That(parameters.KeyChunkAddresses, Does.Contain(claimedBlock.KeyChunkAddress))

                                let candidate =
                                    {
                                        StoragePoolId = storagePoolId
                                        ManifestAddress = ManifestAddress "manifest-reuse-candidate"
                                        ContentBlockAddress = claimedBlock.Address
                                        OrdinalStart = 0
                                        OrdinalCount = 8
                                        MetadataVersion = 7L
                                        MatchingKeyChunkCount = 1
                                        ProtectedChunkAddresses = [| protectedKeyChunkAddress |]
                                    }

                                let discovery =
                                    {
                                        RequestedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        AcceptedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        Policy = ManifestUploadSdkTests.DiscoveryPolicy 8
                                        CandidateContentBlocks = [| candidate |]
                                        IsPartial = false
                                        Message = "candidate"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create discovery correlationId))
                        IssueDedupeDiscovery =
                            fun parameters ->
                                Assert.That(parameters.KeyChunkAddresses, Does.Contain(claimedBlock.KeyChunkAddress))
                                Assert.That(parameters.Hints, Has.Length.EqualTo(1))
                                Assert.That(parameters.Hints[0].ContentBlockAddress, Is.EqualTo(claimedBlock.Address))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                Assert.That(parameters.Hints, Has.Length.EqualTo(1))
                                claimedHints.AddRange(parameters.Hints)

                                let claimedRange =
                                    {
                                        StoragePoolId = storagePoolId
                                        ContentBlockAddress = claimedBlock.Address
                                        OrdinalStart = parameters.Hints[0].OrdinalStart
                                        OrdinalCount = parameters.Hints[0].OrdinalCount
                                        PhysicalOffset = 0L
                                        PhysicalLength = claimedBlock.Size
                                        MetadataVersion = parameters.Hints[0].MetadataVersion
                                        ClaimedAt = getCurrentInstant ()
                                    }

                                ManifestUploadSdkTests.ClaimDecision correlationId parameters.UploadSessionId parameters.OperationId [| claimedRange |]
                        RegisterBlockUpload =
                            fun parameters ->
                                Assert.That(parameters.ContentBlockAddress, Is.Not.EqualTo(claimedBlock.Address))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                Assert.That(parameters.ContentBlockAddress, Is.Not.EqualTo(claimedBlock.Address))
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded =
                            fun parameters ->
                                Assert.That(parameters.ContentBlockAddress, Is.Not.EqualTo(claimedBlock.Address))
                                confirmedBlocks[parameters.ContentBlockAddress] <- parameters.Payload
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(claimedHints, Has.Count.EqualTo(1))
                    Assert.That(uploadedBlocks.ContainsKey claimedBlock.Address, Is.False)
                    Assert.That(confirmedBlocks.ContainsKey claimedBlock.Address, Is.False)
                    Assert.That(uploadedBlocks.Count, Is.EqualTo(plan.ContentBlockUploads.Length - 1))
                    Assert.That(returnValue.ReturnValue.UploadedBlockCount, Is.EqualTo(uploadedBlocks.Count))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that manifest upload claims whole one chunk candidate when discovery policy allows it.
    [<Test>]
    member _.ManifestUploadClaimsWholeOneChunkCandidateWhenDiscoveryPolicyAllowsIt() =
        task {
            // Twelve zero-filled chunks fill the first block, so the short last chunk is a block of its own.
            let payload = Array.zeroCreate<byte> (RabinChunking.MaximumChunkSize * 12 + 4096)
            payload[payload.Length - 1] <- 9uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-one-chunk-reuse-{Guid.NewGuid():N}.bin")

            let correlationId = "corr-sdk-manifest-upload-one-chunk-reuse"
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            /// Tracks issued Minimum Reuse Run Length changes so this scenario can assert the resulting side effect explicitly.
            let mutable issuedMinimumReuseRunLength = 0
            let claimedHints = ResizeArray<ContentBlockReuseRangeHint>()

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "one-chunk-reuse-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath
                let claimedBlock = plan.Blocks[1]
                let storagePoolId = StoragePoolId $"{request.RepositoryId}"

                Assert.That(
                    claimedBlock.ChunkAddresses,
                    Has.Length.EqualTo(1),
                    "The last block must have one chunk; this is the whole-block one-chunk reuse case."
                )

                let protectedKeyChunkAddress = ManifestUploadSdkTests.ProtectedChunkAddress storagePoolId claimedBlock.KeyChunkAddress

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                let candidate =
                                    {
                                        StoragePoolId = storagePoolId
                                        ManifestAddress = ManifestAddress "manifest-one-chunk-reuse-candidate"
                                        ContentBlockAddress = claimedBlock.Address
                                        OrdinalStart = 0
                                        OrdinalCount = 1
                                        MetadataVersion = 17L
                                        MatchingKeyChunkCount = 1
                                        ProtectedChunkAddresses = [| protectedKeyChunkAddress |]
                                    }

                                let discovery =
                                    {
                                        RequestedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        AcceptedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        Policy = ManifestUploadSdkTests.DiscoveryPolicy 1
                                        CandidateContentBlocks = [| candidate |]
                                        IsPartial = false
                                        Message = "whole one-chunk candidate"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create discovery correlationId))
                        IssueDedupeDiscovery =
                            fun parameters ->
                                issuedMinimumReuseRunLength <- parameters.MinimumReuseRunLength
                                Assert.That(parameters.Hints, Has.Length.EqualTo(1))
                                Assert.That(parameters.Hints[0].OrdinalCount, Is.EqualTo(1))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                Assert.That(parameters.Hints, Has.Length.EqualTo(1))
                                claimedHints.AddRange(parameters.Hints)

                                let claimedRange =
                                    {
                                        StoragePoolId = storagePoolId
                                        ContentBlockAddress = claimedBlock.Address
                                        OrdinalStart = parameters.Hints[0].OrdinalStart
                                        OrdinalCount = parameters.Hints[0].OrdinalCount
                                        PhysicalOffset = 0L
                                        PhysicalLength = claimedBlock.Size
                                        MetadataVersion = parameters.Hints[0].MetadataVersion
                                        ClaimedAt = getCurrentInstant ()
                                    }

                                ManifestUploadSdkTests.ClaimDecision correlationId parameters.UploadSessionId parameters.OperationId [| claimedRange |]
                        RegisterBlockUpload =
                            fun parameters ->
                                Assert.That(parameters.ContentBlockAddress, Is.Not.EqualTo(claimedBlock.Address))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                Assert.That(parameters.ContentBlockAddress, Is.Not.EqualTo(claimedBlock.Address))
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-one-chunk-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(issuedMinimumReuseRunLength, Is.EqualTo(1))
                    Assert.That(claimedHints, Has.Count.EqualTo(1))
                    Assert.That(claimedHints[0].ContentBlockAddress, Is.EqualTo(claimedBlock.Address))
                    Assert.That(claimedHints[0].OrdinalCount, Is.EqualTo(1))
                    Assert.That(uploadedBlocks.ContainsKey claimedBlock.Address, Is.False)
                    Assert.That(uploadedBlocks.Count, Is.EqualTo(plan.ContentBlockUploads.Length - 1))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that manifest upload uploads block when reuse claim covers only partial window.
    [<Test>]
    member _.ManifestUploadUploadsBlockWhenReuseClaimCoversOnlyPartialWindow() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 6uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-partial-reuse-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-partial-reuse"
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            let confirmedBlocks = Dictionary<ContentBlockAddress, byte array>()
            /// Tracks attempted Claim changes so this scenario can assert the resulting side effect explicitly.
            let mutable attemptedClaim = false

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "partial-reuse-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath
                let partiallyClaimedBlock = plan.Blocks[0]
                let storagePoolId = StoragePoolId $"{request.RepositoryId}"

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                let candidate =
                                    {
                                        StoragePoolId = storagePoolId
                                        ManifestAddress = ManifestAddress "manifest-partial-candidate"
                                        ContentBlockAddress = partiallyClaimedBlock.Address
                                        OrdinalStart = 0
                                        OrdinalCount = 8
                                        MetadataVersion = 7L
                                        MatchingKeyChunkCount = 1
                                        ProtectedChunkAddresses =
                                            [|
                                                ManifestUploadSdkTests.ProtectedChunkAddress storagePoolId partiallyClaimedBlock.KeyChunkAddress
                                            |]
                                    }

                                let discovery =
                                    {
                                        RequestedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        AcceptedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        Policy = ManifestUploadSdkTests.DiscoveryPolicy 8
                                        CandidateContentBlocks = [| candidate |]
                                        IsPartial = false
                                        Message = "partial candidate"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create discovery correlationId))
                        IssueDedupeDiscovery =
                            fun parameters ->
                                Assert.That(parameters.KeyChunkAddresses, Does.Contain(partiallyClaimedBlock.KeyChunkAddress))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                attemptedClaim <- true

                                let partialRange =
                                    {
                                        StoragePoolId = storagePoolId
                                        ContentBlockAddress = partiallyClaimedBlock.Address
                                        OrdinalStart = parameters.Hints[0].OrdinalStart
                                        OrdinalCount = parameters.Hints[0].OrdinalCount
                                        PhysicalOffset = 0L
                                        PhysicalLength = partiallyClaimedBlock.Size - 1L
                                        MetadataVersion = parameters.Hints[0].MetadataVersion
                                        ClaimedAt = getCurrentInstant ()
                                    }

                                ManifestUploadSdkTests.ClaimDecision correlationId parameters.UploadSessionId parameters.OperationId [| partialRange |]
                        RegisterBlockUpload = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded =
                            fun parameters ->
                                confirmedBlocks[parameters.ContentBlockAddress] <- parameters.Payload
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(attemptedClaim, Is.True)
                    Assert.That(uploadedBlocks.ContainsKey partiallyClaimedBlock.Address, Is.True)
                    Assert.That(confirmedBlocks.ContainsKey partiallyClaimedBlock.Address, Is.True)
                    Assert.That(uploadedBlocks.Count, Is.EqualTo(plan.ContentBlockUploads.Length))
                    Assert.That(returnValue.ReturnValue.UploadedBlockCount, Is.EqualTo(uploadedBlocks.Count))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that manifest upload treats discovery failure as non authoritative and uploads blocks.
    [<Test>]
    member _.ManifestUploadTreatsDiscoveryFailureAsNonAuthoritativeAndUploadsBlocks() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 3uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-discovery-failure-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-discovery-failure"
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            /// Tracks issued Discovery changes so this scenario can assert the resulting side effect explicitly.
            let mutable issuedDiscovery = false
            /// Tracks claimed Reuse changes so this scenario can assert the resulting side effect explicitly.
            let mutable claimedReuse = false

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "discovery-failure-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks = fun _parameters -> Task.FromResult(Error(GraceError.Create "discovery unavailable" correlationId))
                        IssueDedupeDiscovery =
                            fun parameters ->
                                issuedDiscovery <- true
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                claimedReuse <- true
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        RegisterBlockUpload = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(issuedDiscovery, Is.False)
                    Assert.That(claimedReuse, Is.False)
                    Assert.That(uploadedBlocks.Count, Is.EqualTo(plan.ContentBlockUploads.Length))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that manifest upload duplicates discovery candidates below minimum reuse run length.
    [<Test>]
    member _.ManifestUploadDuplicatesDiscoveryCandidatesBelowMinimumReuseRunLength() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 4uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-short-reuse-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-short-reuse"
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            /// Tracks issued Discovery changes so this scenario can assert the resulting side effect explicitly.
            let mutable issuedDiscovery = false
            /// Tracks claimed Reuse changes so this scenario can assert the resulting side effect explicitly.
            let mutable claimedReuse = false

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "short-reuse-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath
                let candidateBlock = plan.Blocks[0]
                let storagePoolId = StoragePoolId $"{request.RepositoryId}"

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                let candidate =
                                    {
                                        StoragePoolId = storagePoolId
                                        ManifestAddress = ManifestAddress "manifest-short-candidate"
                                        ContentBlockAddress = candidateBlock.Address
                                        OrdinalStart = 0
                                        OrdinalCount = 7
                                        MetadataVersion = 7L
                                        MatchingKeyChunkCount = 1
                                        ProtectedChunkAddresses =
                                            [|
                                                ManifestUploadSdkTests.ProtectedChunkAddress storagePoolId candidateBlock.KeyChunkAddress
                                            |]
                                    }

                                let discovery =
                                    {
                                        RequestedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        AcceptedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        Policy = ManifestUploadSdkTests.DiscoveryPolicy 8
                                        CandidateContentBlocks = [| candidate |]
                                        IsPartial = false
                                        Message = "short candidate"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create discovery correlationId))
                        IssueDedupeDiscovery =
                            fun parameters ->
                                Assert.That(parameters.KeyChunkAddresses, Does.Contain(candidateBlock.KeyChunkAddress))
                                issuedDiscovery <- true
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                claimedReuse <- true
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        RegisterBlockUpload = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(issuedDiscovery, Is.False)
                    Assert.That(claimedReuse, Is.False)
                    Assert.That(uploadedBlocks.ContainsKey candidateBlock.Address, Is.True)
                    Assert.That(uploadedBlocks.Count, Is.EqualTo(plan.ContentBlockUploads.Length))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// A file the server already stores must send nothing, however many blocks it has. Discovery accepts a bounded number of
    /// chunk addresses per request, the session keeps only its latest discovery, and a claim that repeats a claimed range is
    /// rejected whole, so the SDK has to ask, issue and claim in batches. The server also refuses to issue a discovery whose
    /// chunk addresses don't match its hints. The synthetic server copies the first three rules, and the test checks the fourth.
    [<Test>]
    member _.ManifestUploadReusesBlocksAcrossTheWholeFileInBoundedRequests() =
        task {
            let payload = ManifestUploadSdkTests.SmallChunkBytes 2400

            // The file ends with a copy of its first quarter, so the same blocks belong to an early and a late request.
            let payload = Array.append payload payload[.. payload.Length / 4]
            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-whole-file-reuse-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-whole-file-reuse"
            let requestSizes = ResizeArray<int>()
            let mutable discoveredKeyChunks: ChunkAddress array = Array.empty
            let claimedAddresses = HashSet<ContentBlockAddress>()
            let mutable latestDiscovery: IssueDedupeDiscoveryParameters option = None
            let mutable rejectedClaims = 0
            let mutable finalized: FileManifest option = None

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "whole-file-reuse.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath
                let storagePoolId = StoragePoolId $"{request.RepositoryId}"

                let storedBlocks =
                    plan.Blocks
                    |> Array.distinctBy (fun block -> block.Address)

                Assert.That(storedBlocks.Length, Is.GreaterThan(MaxDiscoveryKeyChunkAddresses), "The file must need more than one discovery request.")
                Assert.That(plan.Blocks.Length, Is.GreaterThan(storedBlocks.Length), "The file must repeat some blocks.")

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                requestSizes.Add parameters.KeyChunkAddresses.Length
                                discoveredKeyChunks <- parameters.KeyChunkAddresses
                                let requested = HashSet<ChunkAddress>(parameters.KeyChunkAddresses)

                                // Like the server, return every stored block that contains any requested chunk.
                                let candidates =
                                    storedBlocks
                                    |> Array.filter (fun block ->
                                        block.ChunkAddresses
                                        |> Array.exists requested.Contains)
                                    |> Array.map (fun block ->
                                        {
                                            StoragePoolId = storagePoolId
                                            ManifestAddress = ManifestAddress "manifest-whole-file-reuse"
                                            ContentBlockAddress = block.Address
                                            OrdinalStart = 0
                                            OrdinalCount = block.ChunkAddresses.Length
                                            MetadataVersion = 11L
                                            MatchingKeyChunkCount = 1
                                            ProtectedChunkAddresses =
                                                block.ChunkAddresses
                                                |> Array.map (ManifestUploadSdkTests.ProtectedChunkAddress storagePoolId)
                                        })

                                let discovery =
                                    {
                                        RequestedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        AcceptedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        Policy = ManifestUploadSdkTests.DiscoveryPolicy 1
                                        CandidateContentBlocks = candidates
                                        IsPartial = false
                                        Message = "candidates"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create discovery correlationId))
                        IssueDedupeDiscovery =
                            fun parameters ->
                                Assert.That(
                                    parameters.KeyChunkAddresses,
                                    Is.EqualTo(discoveredKeyChunks),
                                    "The issued discovery must carry the chunk addresses that were just looked up."
                                )

                                latestDiscovery <- Some parameters
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                let addresses =
                                    parameters.Hints
                                    |> Array.map (fun hint -> hint.ContentBlockAddress)

                                if latestDiscovery.Value.OperationId
                                   <> parameters.DiscoveryOperationId
                                   || addresses
                                      |> Array.exists claimedAddresses.Contains then
                                    rejectedClaims <- rejectedClaims + 1
                                    Task.FromResult(Error(GraceError.Create "reuse claim rejected" correlationId))
                                else
                                    claimedAddresses.UnionWith addresses

                                    let claimedRanges =
                                        parameters.Hints
                                        |> Array.map (fun hint ->
                                            let block =
                                                storedBlocks
                                                |> Array.find (fun block -> block.Address = hint.ContentBlockAddress)

                                            {
                                                StoragePoolId = hint.StoragePoolId
                                                ContentBlockAddress = hint.ContentBlockAddress
                                                OrdinalStart = hint.OrdinalStart
                                                OrdinalCount = hint.OrdinalCount
                                                PhysicalOffset = 0L
                                                PhysicalLength = block.Size
                                                MetadataVersion = hint.MetadataVersion
                                                ClaimedAt = getCurrentInstant ()
                                            })

                                    ManifestUploadSdkTests.ClaimDecision correlationId parameters.UploadSessionId parameters.OperationId claimedRanges
                        RegisterBlockUpload = fun parameters -> failwith $"Stored block {parameters.ContentBlockAddress} must not be registered."
                        UploadContentBlock = fun parameters _ -> failwith $"Stored block {parameters.ContentBlockAddress} must not be sent."
                        ConfirmBlockUploaded = fun parameters -> failwith $"Stored block {parameters.ContentBlockAddress} must not be confirmed."
                        FinalizeManifest =
                            fun parameters ->
                                finalized <- Some parameters.Manifest
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(returnValue.ReturnValue.UploadedBlockCount, Is.Zero)
                    Assert.That(rejectedClaims, Is.Zero)
                    Assert.That(requestSizes, Is.All.LessThanOrEqualTo(MaxDiscoveryKeyChunkAddresses))

                    Assert.That(
                        claimedAddresses,
                        Is.EquivalentTo(
                            storedBlocks
                            |> Array.map (fun block -> block.Address)
                        )
                    )

                    Assert.That(
                        finalized.Value.Blocks
                        |> Seq.map (fun block -> block.Address, block.Offset),
                        Is.EqualTo(
                            plan.Blocks
                            |> Array.map (fun block -> block.Address, block.Offset)
                        )
                    )
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// One block fails while others are being sent. The blocks in flight finish, no new block starts, the first failure is the
    /// one reported even if later blocks throw or return an error, and the manifest is not finalized.
    [<Test>]
    member _.ManifestUploadStopsAtTheFirstFailedBlock() =
        task {
            let payload = ManifestUploadSdkTests.SmallChunkBytes 160
            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-first-failure-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-first-failure"
            let gate = obj ()
            let started = ResizeArray<ContentBlockAddress>()
            let confirmed = ResizeArray<ContentBlockAddress>()
            /// Completes once the SDK has the most blocks in flight that it will start.
            let allInFlight = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            /// Completes after the first failure has been returned to the SDK.
            let releaseOthers = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "first-failure.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath
                Assert.That(plan.ContentBlockUploads.Length, Is.GreaterThan(8), "Blocks must be left to start after the failure.")

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks = fun parameters -> ManifestUploadSdkTests.EmptyDiscovery correlationId parameters.KeyChunkAddresses.Length
                        IssueDedupeDiscovery = fun _ -> failwith "No candidates."
                        ClaimReuseRanges = fun _ -> failwith "No candidates."
                        RegisterBlockUpload = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters _ ->
                                task {
                                    let order =
                                        lock gate (fun () ->
                                            started.Add parameters.ContentBlockAddress
                                            if started.Count = 4 then allInFlight.TrySetResult() |> ignore
                                            started.Count)

                                    do! allInFlight.Task.WaitAsync(TimeSpan.FromSeconds 30.0)

                                    if order = 2 then
                                        // Let this failure reach the SDK before the other blocks finish.
                                        Task
                                            .Delay(200)
                                            .ContinueWith(fun (_: Task) -> releaseOthers.TrySetResult())
                                        |> ignore

                                        return Error(GraceError.Create "first failure" correlationId)
                                    else
                                        do! releaseOthers.Task

                                        if order = 3 then
                                            return failwith "later exception"
                                        elif order = 4 then
                                            return Error(GraceError.Create "later error" correlationId)
                                        else
                                            return
                                                Ok(GraceReturnValue.Create (ManifestUploadSdkTests.Placement parameters.ContentBlockAddress None) correlationId)
                                }
                        ConfirmBlockUploaded =
                            fun parameters ->
                                lock gate (fun () -> confirmed.Add parameters.ContentBlockAddress)
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun _ -> failwith "A failed upload must not finalize its manifest."
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Ok _ -> Assert.Fail("An upload with a failed block must fail.")
                | Error error -> Assert.That(error.Error, Is.EqualTo("first failure"))

                Assert.That(started, Has.Count.EqualTo(4), "No block may start after the first failure.")
                Assert.That(confirmed, Is.EquivalentTo([| started[0] |]), "A block already in flight must finish.")
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that manifest upload falls back to uploading blocks when reuse claim is stale.
    [<Test>]
    member _.ManifestUploadFallsBackToUploadingBlocksWhenReuseClaimIsStale() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 5uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-stale-reuse-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-stale-reuse"
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            /// Tracks issued Discovery changes so this scenario can assert the resulting side effect explicitly.
            let mutable issuedDiscovery = false
            /// Tracks attempted Claim changes so this scenario can assert the resulting side effect explicitly.
            let mutable attemptedClaim = false

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "stale-reuse-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let request = ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId
                let plan = LocalPlanner.analyzeFile request.PlannerOptions tempPath
                let candidateBlock = plan.Blocks[0]
                let storagePoolId = StoragePoolId $"{request.RepositoryId}"

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                let candidate =
                                    {
                                        StoragePoolId = storagePoolId
                                        ManifestAddress = ManifestAddress "manifest-stale-candidate"
                                        ContentBlockAddress = candidateBlock.Address
                                        OrdinalStart = 0
                                        OrdinalCount = 8
                                        MetadataVersion = 6L
                                        MatchingKeyChunkCount = 1
                                        ProtectedChunkAddresses =
                                            [|
                                                ManifestUploadSdkTests.ProtectedChunkAddress storagePoolId candidateBlock.KeyChunkAddress
                                            |]
                                    }

                                let discovery =
                                    {
                                        RequestedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        AcceptedKeyChunkCount = parameters.KeyChunkAddresses.Length
                                        Policy = ManifestUploadSdkTests.DiscoveryPolicy 8
                                        CandidateContentBlocks = [| candidate |]
                                        IsPartial = false
                                        Message = "stale candidate"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create discovery correlationId))
                        IssueDedupeDiscovery =
                            fun parameters ->
                                issuedDiscovery <- true
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun _parameters ->
                                attemptedClaim <- true
                                Task.FromResult(Error(GraceError.Create "stale reuse range hint rejected" correlationId))
                        RegisterBlockUpload = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(issuedDiscovery, Is.True)
                    Assert.That(attemptedClaim, Is.True)
                    Assert.That(uploadedBlocks.ContainsKey candidateBlock.Address, Is.True)
                    Assert.That(uploadedBlocks.Count, Is.EqualTo(plan.ContentBlockUploads.Length))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that manifest upload can confirm existing content block placement without new etag.
    [<Test>]
    member _.ManifestUploadCanConfirmExistingContentBlockPlacementWithoutNewEtag() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 2uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-existing-block-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-existing-block"
            let existingPlacements = ResizeArray<ContentBlockStoragePlacement>()
            let confirmedBlocks = Dictionary<ContentBlockAddress, ContentBlockStoragePlacement>()
            /// Tracks manifest Block Count changes so this scenario can assert the resulting side effect explicitly.
            let mutable manifestBlockCount = 0

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "existing-block-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks = fun parameters -> ManifestUploadSdkTests.EmptyDiscovery correlationId parameters.KeyChunkAddresses.Length
                        IssueDedupeDiscovery = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        RegisterBlockUpload =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters _payload ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress None

                                existingPlacements.Add(placement)
                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                confirmedBlocks[parameters.ContentBlockAddress] <- parameters.StoragePlacement
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                manifestBlockCount <- parameters.Manifest.Blocks.Count
                                Assert.That(parameters.BlockPayloads, Is.Empty)
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client (ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId)

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(existingPlacements, Is.Not.Empty)
                    Assert.That(confirmedBlocks.Values, Is.EquivalentTo(existingPlacements))
                    Assert.That(manifestBlockCount, Is.GreaterThanOrEqualTo(confirmedBlocks.Count))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// A Library retry learns about confirmed A from registration, even though Start only supplies the prepared session.
    [<TestCase(true, true)>]
    [<TestCase(false, true)>]
    [<TestCase(true, false)>]
    member _.ManifestUploadRetriesOnlyMissingPayloads(sameSession: bool, matchingLength: bool) =
        task {
            let bytes = Array.zeroCreate<byte> (RabinChunking.MaximumChunkSize * 12 + 4096)
            bytes[bytes.Length - 1] <- 1uy
            let path = Path.Combine(Path.GetTempPath(), $"grace-retry-{Guid.NewGuid():N}.bin")
            let correlationId = "retry"

            try
                File.WriteAllBytes(path, bytes)

                let file =
                    FileVersion.CreateWithHashes
                        "retry.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash bytes)
                        (Blake3Hash(ContentAddress.computeBlake3Hex bytes))
                        String.Empty
                        true
                        bytes.LongLength

                let request = ManifestUploadSdkTests.CreateRequest path file correlationId

                let prepared =
                    { UploadSessionDto.Default with
                        UploadSessionId = Guid.NewGuid()
                        RepositoryId = request.RepositoryId
                        AuthorizedScope = request.AuthorizedScope
                        StoragePoolId = StoragePoolId "prepared"
                    }

                let registrationId = if sameSession then prepared.UploadSessionId else Guid.NewGuid()
                let registered = ResizeArray<ContentBlockAddress>()
                let sent = ResizeArray<ContentBlockAddress>()
                let confirmed = ResizeArray<ContentBlockAddress>()
                let mutable prior = None

                /// Return the prepared identity instead of the SDK's new attempt ID.
                let decision session operationId =
                    let result = { Session = session; OperationId = operationId; Events = []; WasIdempotentReplay = false; Message = "accepted" }
                    Task.FromResult(Ok(GraceReturnValue.Create result correlationId))

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession = fun p -> decision prepared p.OperationId
                        DiscoverContentBlocks = fun p -> ManifestUploadSdkTests.EmptyDiscovery correlationId p.KeyChunkAddresses.Length
                        IssueDedupeDiscovery = fun _ -> failwith "No candidates."
                        ClaimReuseRanges = fun _ -> failwith "No candidates."
                        RegisterBlockUpload =
                            fun p ->
                                registered.Add p.ContentBlockAddress

                                if prior.IsNone then
                                    prior <-
                                        Some
                                            {
                                                ContentBlockAddress = p.ContentBlockAddress
                                                PayloadLength = if matchingLength then p.ExpectedPayloadLength else p.ExpectedPayloadLength + 1L
                                                StoragePlacement = ManifestUploadSdkTests.Placement p.ContentBlockAddress None
                                                Ranges = Array.empty
                                                ConfirmedAt = NodaTime.Instant.FromUnixTimeSeconds 1L
                                            }

                                decision { prepared with UploadSessionId = registrationId; ConfirmedBlockUploads = Option.toArray prior } p.OperationId
                        UploadContentBlock =
                            fun p _ ->
                                sent.Add p.ContentBlockAddress
                                Task.FromResult(Ok(GraceReturnValue.Create (ManifestUploadSdkTests.Placement p.ContentBlockAddress None) correlationId))
                        ConfirmBlockUploaded =
                            fun p ->
                                confirmed.Add p.ContentBlockAddress
                                decision prepared p.OperationId
                        FinalizeManifest =
                            fun p ->
                                Assert.That(
                                    p.Manifest.Blocks
                                    |> Seq.map (fun block -> block.Address),
                                    Is.EqualTo(registered)
                                )

                                decision prepared p.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client request

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok response ->
                    Assert.That(registered, Has.Count.EqualTo(2))

                    let expected =
                        if sameSession && matchingLength then
                            [| registered[1] |]
                        else
                            registered.ToArray()

                    Assert.That(sent, Is.EqualTo(expected), "Only matching confirmation in the prepared session permits skipping A.")
                    Assert.That(confirmed, Is.EqualTo(expected))
                    Assert.That(response.ReturnValue.UploadedBlockCount, Is.EqualTo(expected.Length))
            finally
                if File.Exists path then File.Delete path
        }

    /// Verifies that manifest upload registers every duplicate block occurrence but uploads payload once.
    [<Test>]
    member _.ManifestUploadRegistersEveryDuplicateBlockOccurrenceButUploadsPayloadOnce() =
        task {
            let payload = Array.zeroCreate<byte> (RabinChunking.MaximumChunkSize * 24)
            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-duplicates-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-sdk-manifest-upload-duplicates"
            let registeredRanges = ResizeArray<ContentBlockAddress * int64 * int64>()
            let uploadedBlocks = Dictionary<ContentBlockAddress, byte array>()
            let confirmedBlocks = Dictionary<ContentBlockAddress, byte array>()
            /// Tracks manifest Block Count changes so this scenario can assert the resulting side effect explicitly.
            let mutable manifestBlockCount = 0

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "duplicate-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks = fun parameters -> ManifestUploadSdkTests.EmptyDiscovery correlationId parameters.KeyChunkAddresses.Length
                        IssueDedupeDiscovery = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges = fun parameters -> ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        RegisterBlockUpload =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                registeredRanges.Add(parameters.ContentBlockAddress, parameters.LogicalOffset, parameters.LogicalLength)
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters payload ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                uploadedBlocks[parameters.ContentBlockAddress] <- payload

                                let placement = ManifestUploadSdkTests.Placement parameters.ContentBlockAddress (Some $"etag-{uploadedBlocks.Count}")

                                Task.FromResult(Ok(GraceReturnValue.Create placement correlationId))
                        ConfirmBlockUploaded =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                confirmedBlocks[parameters.ContentBlockAddress] <- parameters.Payload
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest =
                            fun parameters ->
                                Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                                manifestBlockCount <- parameters.Manifest.Blocks.Count
                                Assert.That(parameters.BlockPayloads, Is.Empty)
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let! result = ManifestUpload.uploadFileWithClient client (ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId)

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok returnValue ->
                    Assert.That(returnValue.ReturnValue.UsedManifestUpload, Is.True)
                    Assert.That(manifestBlockCount, Is.GreaterThan(uploadedBlocks.Count))
                    Assert.That(registeredRanges, Has.Count.EqualTo(manifestBlockCount))
                    Assert.That(uploadedBlocks, Has.Count.EqualTo(1))
                    Assert.That(confirmedBlocks, Has.Count.EqualTo(1))

                    Assert.That(
                        registeredRanges
                        |> Seq.map (fun (_, offset, length) -> offset, length),
                        Is.EquivalentTo(
                            [|
                                0L, int64 RabinChunking.MaximumChunkSize * 12L
                                int64 RabinChunking.MaximumChunkSize * 12L, int64 RabinChunking.MaximumChunkSize * 12L
                            |]
                        )
                    )
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// Verifies that a whole-file upload whose caller loses confidence while the upload metadata is requested starts no blob write.
    [<Test>]
    member _.WholeFileUploadStartsNoBlobWriteWhenConfidenceIsLostDuringTheMetadataRequest() =
        task {
            let correlationId = "corr-cli-whole-file-confidence-lost"
            let first = FileVersion.CreateWithHashes "first.fs" (Sha256Hash "first-sha") (Blake3Hash(String.replicate 64 "a")) String.Empty false 64L
            let second = FileVersion.CreateWithHashes "second.fs" (Sha256Hash "second-sha") (Blake3Hash(String.replicate 64 "b")) String.Empty false 64L
            /// Watch's confidence in the save, dropped while the upload metadata request is in flight.
            let mutable trusted = true
            let mutable metadataRequests = 0
            let mutable blobWrites = 0

            let uploadMetadata (fileVersion: FileVersion) : Parameters.Storage.UploadMetadata =
                {
                    RelativePath = fileVersion.RelativePath
                    BlobUriWithSasToken = Uri($"https://example.test/upload/{fileVersion.RelativePath}")
                    Sha256Hash = fileVersion.Sha256Hash
                    Blake3Hash = fileVersion.Blake3Hash
                    ContentReference = FileContentReference.WholeFileContent
                }

            let getUploadMetadata (parameters: GetUploadMetadataForFilesParameters) =
                task {
                    metadataRequests <- metadataRequests + 1
                    trusted <- false
                    let metadata = List<Parameters.Storage.UploadMetadata>(parameters.FileVersions |> Seq.map uploadMetadata)
                    return Ok(GraceReturnValue.Create metadata correlationId)
                }

            let saveFile (_: RepositoryId) (_: FileVersion) (_: Uri) (_: CorrelationId) =
                Threading.Interlocked.Increment(&blobWrites)
                |> ignore

                Task.FromResult(Ok(GraceReturnValue.Create "saved" correlationId))

            let parameters = ManifestUploadSdkTests.UploadParameters correlationId [| first; second |]

            let! result = Services.uploadWholeFilesToAzureBlobStorageWithClients (fun () -> trusted) getUploadMetadata saveFile parameters

            Assert.That(metadataRequests, Is.EqualTo(1))
            Assert.That(blobWrites, Is.EqualTo(0))

            match result with
            | Ok _ -> Assert.Fail("A whole-file upload without confidence must fail.")
            | Error error -> Assert.That(serialize error.Properties, Does.Contain("Watch confidence lost before file-content upload."))
        }

    /// Verifies that an upload whose caller loses confidence during one file's upload starts no later file upload.
    [<Test>]
    member _.UploadStartsNoLaterFileWhenConfidenceIsLostDuringAnEarlierFile() =
        task {
            let correlationId = "corr-cli-upload-loop-confidence-lost"
            let first = FileVersion.CreateWithHashes "first.bin" (Sha256Hash "first-sha") (Blake3Hash(String.replicate 64 "a")) String.Empty true 2048L
            let second = FileVersion.CreateWithHashes "second.bin" (Sha256Hash "second-sha") (Blake3Hash(String.replicate 64 "b")) String.Empty true 2048L
            let third = FileVersion.CreateWithHashes "third.fs" (Sha256Hash "third-sha") (Blake3Hash(String.replicate 64 "c")) String.Empty false 64L
            /// Watch's confidence in the save, dropped while the first file uploads.
            let mutable trusted = true
            let manifestAttempts = ResizeArray<string>()
            let mutable wholeFileUploads = 0

            let manifestUpload (fileVersion: FileVersion) : Task<GraceResult<ManifestUpload.ManifestUploadResult>> =
                task {
                    manifestAttempts.Add(fileVersion.RelativePath)
                    trusted <- false

                    let result: ManifestUpload.ManifestUploadResult =
                        { FileVersion = fileVersion; Manifest = None; UploadSessionId = None; UploadedBlockCount = 0; UsedManifestUpload = false }

                    return Ok(GraceReturnValue.Create result correlationId)
                }

            let wholeFileUpload (parameters: GetUploadMetadataForFilesParameters) =
                wholeFileUploads <- wholeFileUploads + 1
                Task.FromResult(Ok(GraceReturnValue.Create parameters.FileVersions correlationId))

            let parameters = ManifestUploadSdkTests.UploadParameters correlationId [| first; second; third |]

            let! result = Services.uploadFilesToObjectStorageWithClientsWhile (fun () -> trusted) manifestUpload wholeFileUpload parameters

            Assert.That(manifestAttempts, Is.EqualTo([| first.RelativePath |]))
            Assert.That(wholeFileUploads, Is.EqualTo(0))

            match result with
            | Ok _ -> Assert.Fail("An upload without confidence must fail.")
            | Error error -> Assert.That(serialize error.Properties, Does.Contain("Watch confidence lost before file-content upload."))
        }

    /// Verifies that a guarded manifest upload whose caller loses confidence after its session starts writes no ContentBlock.
    [<Test>]
    member _.GuardedManifestUploadWritesNoContentBlockAfterConfidenceIsLost() =
        task {
            let payload = ManifestUploadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 11uy

            let tempPath = Path.Combine(Path.GetTempPath(), $"grace-manifest-upload-confidence-{Guid.NewGuid():N}.bin")
            let correlationId = "corr-cli-manifest-confidence-lost"
            let calls = ResizeArray<string>()
            /// Watch's confidence in the save, dropped while the upload session starts.
            let mutable trusted = true

            try
                File.WriteAllBytes(tempPath, payload)

                let fileVersion =
                    FileVersion.CreateWithHashes
                        "confidence-large.bin"
                        (ManifestUploadSdkTests.ComputeSha256Hash payload)
                        (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                        String.Empty
                        true
                        (int64 payload.Length)

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession =
                            fun parameters ->
                                calls.Add("start")
                                trusted <- false
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        DiscoverContentBlocks =
                            fun parameters ->
                                calls.Add("discover")
                                ManifestUploadSdkTests.EmptyDiscovery correlationId parameters.KeyChunkAddresses.Length
                        IssueDedupeDiscovery =
                            fun parameters ->
                                calls.Add("issue-discovery")
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        ClaimReuseRanges =
                            fun parameters ->
                                calls.Add("claim")
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        RegisterBlockUpload =
                            fun parameters ->
                                calls.Add("register")
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        UploadContentBlock =
                            fun parameters _ ->
                                calls.Add("upload")

                                Task.FromResult(
                                    Ok(GraceReturnValue.Create (ManifestUploadSdkTests.Placement parameters.ContentBlockAddress None) correlationId)
                                )
                        ConfirmBlockUploaded =
                            fun parameters ->
                                calls.Add("confirm")
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                        FinalizeManifest =
                            fun parameters ->
                                calls.Add("finalize")
                                ManifestUploadSdkTests.Decision correlationId parameters.UploadSessionId parameters.OperationId
                    }

                let guardedClient = Services.guardManifestUploadClient (fun () -> trusted) client

                let! result = ManifestUpload.uploadFileWithClient guardedClient (ManifestUploadSdkTests.CreateRequest tempPath fileVersion correlationId)

                Assert.That(calls, Is.EqualTo([| "start"; "discover" |]))

                match result with
                | Ok _ -> Assert.Fail("A manifest upload without confidence must fail.")
                | Error error -> Assert.That(error.Error, Does.Contain("Watch confidence lost before file-content upload."))
            finally
                if File.Exists(tempPath) then File.Delete(tempPath)
        }

    /// A dropped completion reply must lead back to the same manifest without sending the file twice.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.LibraryRetriesLostCompletion(verified: bool) =
        task {
            let bytes = Array.create 64000 7uy
            let configuration, operationId, prepared, initialSession = ManifestUploadSdkTests.PreparedLibraryUpload bytes
            let sessionId = prepared.UploadSessionId
            let path = Path.GetTempFileName()
            let mutable session = initialSession

            /// Return the current durable snapshot for this operation.
            let reply id replay =
                let result = { Session = session; OperationId = id; Events = []; WasIdempotentReplay = replay; Message = "ok" }
                Task.FromResult(Ok(GraceReturnValue.Create result "retry"))

            let mutable transfers = 0
            let mutable completions = []

            let client: ManifestUpload.ManifestUploadClient =
                {
                    StartSession =
                        fun p ->
                            Assert.That(p.OperationId, Is.EqualTo($"Library-prepare:{operationId:D}"))
                            Assert.That(p.UploadSessionId, Is.EqualTo(sessionId))
                            reply p.OperationId true
                    DiscoverContentBlocks = fun p -> ManifestUploadSdkTests.EmptyDiscovery "retry" p.KeyChunkAddresses.Length
                    IssueDedupeDiscovery = fun _ -> failwith "No candidates."
                    ClaimReuseRanges = fun _ -> failwith "No candidates."
                    RegisterBlockUpload = fun p -> reply p.OperationId false
                    UploadContentBlock =
                        fun p _ ->
                            transfers <- transfers + 1
                            Task.FromResult(Ok(GraceReturnValue.Create (ManifestUploadSdkTests.Placement p.ContentBlockAddress None) "retry"))
                    ConfirmBlockUploaded = fun p -> reply p.OperationId false
                    FinalizeManifest =
                        fun p ->
                            completions <- (p.OperationId, p.Manifest) :: completions

                            if session.FinalizedManifest.IsNone then
                                session <-
                                    { session with
                                        LifecycleState = UploadSessionLifecycleState.RetentionPending
                                        CompletedAt = Some(NodaTime.Instant.FromUnixTimeSeconds 10L)
                                        FinalizedManifest = Some p.Manifest
                                        FinalizedManifestAddress = Some p.Manifest.ManifestAddress
                                    }

                                Task.FromResult(Error(GraceError.Create "lost reply" "retry"))
                            else
                                reply p.OperationId verified
                }

            /// Model the caller keeping its frozen request after a failed attempt.
            let attempt retry =
                task {
                    try
                        do! Grace.CLI.Command.LibraryManifestUpload.uploadPrepared client retry configuration operationId prepared "retry.bin" path "retry"
                        return None
                    with
                    | :? InvalidOperationException as error -> return Some error.Message
                }

            try
                File.WriteAllBytes(path, bytes)
                let! first = attempt false
                Assert.That(first, Is.EqualTo(Some "lost reply"))
                let! second = attempt true
                Assert.That(transfers, Is.EqualTo(1))
                Assert.That(completions, Has.Length.EqualTo(2))
                Assert.That(completions.Head = completions[1], Is.True)
                Assert.That(second.IsNone, Is.EqualTo(verified))
            finally
                File.Delete path
        }

    /// A retry whose earlier attempt already claimed block 0 must send block 0 itself, because the server rejects a second claim.
    /// The server here is synthetic. It applies the shared UploadSessionDto reducer and copies the UploadSession actor's claim
    /// checks, which ClaimReuseRangesRejectsAlreadyClaimedHintWithNewOperationId covers against the real actor decision.
    [<Test>]
    member _.LibraryRetryUploadsBlockClaimedByFailedAttempt() =
        task {
            // Twelve zero-filled chunks fill the first ContentBlock and the short last chunk is the second.
            let bytes = Array.zeroCreate<byte> (RabinChunking.MaximumChunkSize * 12 + 4096)
            bytes[bytes.Length - 1] <- 1uy
            let configuration, operationId, prepared, initialSession = ManifestUploadSdkTests.PreparedLibraryUpload bytes
            let path = Path.GetTempFileName()
            let mutable session = { initialSession with LifecycleState = UploadSessionLifecycleState.Started }
            let mutable failBlock1 = true
            let starts = ResizeArray<string>()
            let discoveries = ResizeArray<string>()
            /// Each claim's operation ID, the discovery it names, and whether the server accepted it.
            let claims = ResizeArray<string * string * bool>()
            let registered = ResizeArray<ContentBlockAddress>()
            let sent = ResizeArray<ContentBlockAddress>()
            let confirmed = ResizeArray<ContentBlockAddress>()
            let completions = ResizeArray<string * FileManifest>()

            /// Every session call must name the prepared session and scope, never the SDK's generated session ID.
            let checkSession (sessionId: UploadSessionId) (scope: RelativePath) =
                Assert.That(sessionId, Is.EqualTo(prepared.UploadSessionId))
                Assert.That(string scope, Is.EqualTo(string prepared.AuthorizedScope))

            /// Return the saved session for this operation.
            let reply operationId replay =
                let result = { Session = session; OperationId = operationId; Events = []; WasIdempotentReplay = replay; Message = "ok" }
                Task.FromResult(Ok(GraceReturnValue.Create result "retry"))

            /// Save an event's effect on the session, then return the session.
            let accept operationId event =
                session <- UploadSessionDto.UpdateDto { Event = event; Metadata = EventMetadata.New "retry" "writer" } session
                reply operationId false

            try
                File.WriteAllBytes(path, bytes)

                let blocks =
                    (LocalPlanner.analyzeFile { LocalPlanner.Options.Default with EligibilityPolicy = ManifestUploadSdkTests.BinaryPolicy 1L } path)
                        .Blocks

                Assert.That(blocks, Has.Length.EqualTo(2))
                let block0, block1 = blocks[0], blocks[1]
                Assert.That(block0.Address, Is.Not.EqualTo(block1.Address))

                let client: ManifestUpload.ManifestUploadClient =
                    {
                        StartSession =
                            fun p ->
                                checkSession p.UploadSessionId p.AuthorizedScope
                                starts.Add p.OperationId
                                reply p.OperationId true
                        DiscoverContentBlocks =
                            fun p ->
                                let discovery =
                                    {
                                        RequestedKeyChunkCount = p.KeyChunkAddresses.Length
                                        AcceptedKeyChunkCount = p.KeyChunkAddresses.Length
                                        Policy = ManifestUploadSdkTests.DiscoveryPolicy 1
                                        CandidateContentBlocks =
                                            [|
                                                {
                                                    StoragePoolId = prepared.StoragePoolId
                                                    ManifestAddress = ManifestAddress "manifest-with-block-0"
                                                    ContentBlockAddress = block0.Address
                                                    OrdinalStart = 0
                                                    OrdinalCount = block0.ChunkAddresses.Length
                                                    MetadataVersion = 7L
                                                    MatchingKeyChunkCount = 1
                                                    ProtectedChunkAddresses =
                                                        [|
                                                            ManifestUploadSdkTests.ProtectedChunkAddress prepared.StoragePoolId block0.KeyChunkAddress
                                                        |]
                                                }
                                            |]
                                        IsPartial = false
                                        Message = "candidate"
                                    }

                                Task.FromResult(Ok(GraceReturnValue.Create discovery "retry"))
                        IssueDedupeDiscovery =
                            fun p ->
                                checkSession p.UploadSessionId p.AuthorizedScope
                                discoveries.Add p.OperationId

                                accept
                                    p.OperationId
                                    (UploadSessionEventType.DedupeDiscoveryIssued(
                                        p.OperationId,
                                        {
                                            OperationId = p.OperationId
                                            ExpiresAt = p.ExpiresAt
                                            MinimumReuseRunLength = p.MinimumReuseRunLength
                                            Hints = p.Hints
                                        }
                                    ))
                        ClaimReuseRanges =
                            fun p ->
                                checkSession p.UploadSessionId p.AuthorizedScope
                                Assert.That(p.Hints, Has.Length.EqualTo(1))
                                let hint = p.Hints[0]
                                Assert.That(session.DedupeDiscovery.Value.OperationId, Is.EqualTo(p.DiscoveryOperationId))
                                Assert.That(session.DedupeDiscovery.Value.Hints, Does.Contain(hint))

                                let alreadyClaimed =
                                    session.ClaimedReuseRanges
                                    |> Array.exists (fun range ->
                                        range.StoragePoolId = hint.StoragePoolId
                                        && range.ContentBlockAddress = hint.ContentBlockAddress
                                        && range.OrdinalStart = hint.OrdinalStart
                                        && range.OrdinalCount = hint.OrdinalCount
                                        && range.MetadataVersion = hint.MetadataVersion)

                                claims.Add(p.OperationId, p.DiscoveryOperationId, not alreadyClaimed)

                                if alreadyClaimed then
                                    Task.FromResult(Error(GraceError.Create "Reuse range hint has already been claimed." "retry"))
                                else
                                    accept
                                        p.OperationId
                                        (UploadSessionEventType.ReuseRangesClaimed(
                                            p.OperationId,
                                            [|
                                                {
                                                    StoragePoolId = hint.StoragePoolId
                                                    ContentBlockAddress = hint.ContentBlockAddress
                                                    OrdinalStart = hint.OrdinalStart
                                                    OrdinalCount = hint.OrdinalCount
                                                    PhysicalOffset = 0L
                                                    PhysicalLength = block0.Size
                                                    MetadataVersion = hint.MetadataVersion
                                                    ClaimedAt = getCurrentInstant ()
                                                }
                                            |]
                                        ))
                        RegisterBlockUpload =
                            fun p ->
                                checkSession p.UploadSessionId p.AuthorizedScope
                                registered.Add p.ContentBlockAddress

                                accept
                                    p.OperationId
                                    (UploadSessionEventType.BlockUploadIntentRegistered(
                                        p.OperationId,
                                        {
                                            ContentBlockAddress = p.ContentBlockAddress
                                            LogicalOffset = p.LogicalOffset
                                            LogicalLength = p.LogicalLength
                                            ExpectedPayloadLength = p.ExpectedPayloadLength
                                            RegisteredAt = getCurrentInstant ()
                                        }
                                    ))
                        UploadContentBlock =
                            fun p _ ->
                                checkSession p.UploadSessionId p.AuthorizedScope
                                sent.Add p.ContentBlockAddress

                                if failBlock1
                                   && p.ContentBlockAddress = block1.Address then
                                    Task.FromResult(Error(GraceError.Create "block 1 upload failed" "retry"))
                                else
                                    Task.FromResult(Ok(GraceReturnValue.Create (ManifestUploadSdkTests.Placement p.ContentBlockAddress None) "retry"))
                        ConfirmBlockUploaded =
                            fun p ->
                                checkSession p.UploadSessionId p.AuthorizedScope
                                confirmed.Add p.ContentBlockAddress

                                let intent =
                                    session.BlockUploadIntents
                                    |> Array.find (fun intent -> intent.ContentBlockAddress = p.ContentBlockAddress)

                                accept
                                    p.OperationId
                                    (UploadSessionEventType.BlockUploadConfirmed(
                                        p.OperationId,
                                        {
                                            ContentBlockAddress = p.ContentBlockAddress
                                            PayloadLength = intent.ExpectedPayloadLength
                                            StoragePlacement = p.StoragePlacement
                                            Ranges = Array.empty
                                            ConfirmedAt = getCurrentInstant ()
                                        }
                                    ))
                        FinalizeManifest =
                            fun p ->
                                checkSession p.UploadSessionId p.AuthorizedScope
                                completions.Add(p.OperationId, p.Manifest)
                                accept p.OperationId (UploadSessionEventType.Finalized(p.OperationId, p.Manifest))
                    }

                /// Run the production adapter for the same preparation and return its failure message, if any.
                let attempt retry =
                    task {
                        try
                            do! Grace.CLI.Command.LibraryManifestUpload.uploadPrepared client retry configuration operationId prepared "retry.bin" path "retry"
                            return None
                        with
                        | :? InvalidOperationException as error -> return Some error.Message
                    }

                let! first = attempt false
                Assert.That(first, Is.EqualTo(Some "block 1 upload failed"))
                Assert.That(sent, Is.EqualTo([| block1.Address |]), "The accepted claim covers block 0 in the first attempt.")
                Assert.That(confirmed, Is.Empty)
                Assert.That(completions, Is.Empty)
                Assert.That(session.ClaimedReuseRanges, Has.Length.EqualTo(1))

                failBlock1 <- false
                registered.Clear()
                sent.Clear()
                let! second = attempt true

                Assert.That(second, Is.EqualTo(None: string option))
                Assert.That(starts, Is.EqualTo([| $"Library-prepare:{operationId:D}" |]), "Only the retry reads the saved session.")
                Assert.That(discoveries, Has.Count.EqualTo(2))
                Assert.That(discoveries, Is.Unique)

                Assert.That(
                    claims
                    |> Seq.map (fun (_, discoveryId, accepted) -> discoveryId, accepted),
                    Is.EqualTo(
                        [|
                            discoveries[0], true
                            discoveries[1], false
                        |]
                    ),
                    "The server accepts the first claim and rejects the retry's claim."
                )

                Assert.That(claims |> Seq.map (fun (id, _, _) -> id), Is.Unique)
                let both = [| block0.Address; block1.Address |]
                Assert.That(sent, Is.EquivalentTo(both), "The retry must send block 0 once after its claim is rejected.")
                Assert.That(registered, Is.EquivalentTo(both))
                Assert.That(confirmed, Is.EquivalentTo(both))
                Assert.That(completions, Has.Count.EqualTo(1))
                let completionId, manifest = completions[0]
                Assert.That(completionId, Is.EqualTo($"Library-finalize:{operationId:D}"))

                Assert.That(
                    manifest.Blocks
                    |> Seq.map (fun block -> block.Address),
                    Is.EqualTo(both)
                )

                Assert.That(string manifest.FileContentHash, Is.EqualTo(string prepared.Blake3Hash))
                Assert.That(manifest.StoragePoolId, Is.EqualTo(prepared.StoragePoolId))
            finally
                File.Delete path
        }
