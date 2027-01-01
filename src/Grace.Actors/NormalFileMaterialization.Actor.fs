namespace Grace.Actors

open Azure
open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Azure.Storage.Blobs.Specialized
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Grace.Types.Repository
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Linq
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks

/// Verifies stored file content for downloads and directory archives.
module internal NormalFileMaterialization =

    [<Literal>]
    let private missingSourceKey = "Grace.DirectoryVersion.MissingZipSource"

    /// Use the Orleans exception codec so the missing-source distinction survives a remote actor call.
    let missingZipSource () =
        let error = FileNotFoundException("Cannot build the directory ZIP because a source file is missing from storage.")
        error.Data[missingSourceKey] <- true
        error

    /// Do not suppress other filesystem or provider failures during Commit warmup.
    let isMissingZipSource (error: FileNotFoundException) = Object.Equals(error.Data[missingSourceKey], true)

    /// Represents object payload reader used by Grace Server APIs and background services.
    type ObjectPayloadReader = string -> CorrelationId -> CancellationToken -> Task<Result<byte array, GraceError>>

    /// Represents object payload writer used by Grace Server APIs and background services.
    type ObjectPayloadWriter = string -> byte array -> CorrelationId -> CancellationToken -> Task<Result<unit, GraceError>>

    /// Represents content block metadata batch resolver used by Grace Server APIs and background services.
    type ContentBlockMetadataBatchResolver =
        FileManifest -> ContentBlockAddress array -> CorrelationId -> CancellationToken -> Task<Result<ContentBlockMetadata array, GraceError>>

    /// Represents content block placement payload reader used by Grace Server APIs and background services.
    type ContentBlockPlacementPayloadReader =
        ContentBlockStoragePlacement -> ContentBlockAddress -> CorrelationId -> CancellationToken -> Task<Result<byte array, GraceError>>

    /// Computes error data used by Grace Server.
    let private error correlationId message = GraceError.Create message correlationId

    /// Computes copy bytes data used by Grace Server.
    let private copyBytes (bytes: byte array) =
        let copy = Array.zeroCreate<byte> bytes.Length
        Array.Copy(bytes, copy, bytes.Length)
        copy

    /// Computes sha256 hex data used by Grace Server.
    let private sha256Hex (bytes: byte array) =
        SHA256.HashData(bytes)
        |> Convert.ToHexString
        |> fun value -> value.ToLowerInvariant()

    /// Computes blake3 hex data used by Grace Server.
    let private blake3Hex (bytes: byte array) = ContentAddress.computeBlake3Hex bytes

    /// Implements gzip bytes for the server request pipeline.
    let private gzipBytes (bytes: byte array) =
        use compressed = new MemoryStream()

        do
            use gzipStream = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen = true)
            gzipStream.Write(bytes, 0, bytes.Length)

        compressed.ToArray()

    /// ZIP entries and whole-file projections carry the same raw binary or gzip text bytes.
    let private storagePayload (file: FileVersion) bytes = if file.IsBinary then bytes else gzipBytes bytes

    /// Implements complete content block storage placement for the server request pipeline.
    let private completeContentBlockStoragePlacement (placement: ContentBlockStoragePlacement) =
        not (isNull (box placement))
        && not (String.IsNullOrWhiteSpace placement.StorageAccountName)
        && not (String.IsNullOrWhiteSpace placement.StorageContainerName)
        && not (String.IsNullOrWhiteSpace placement.ObjectKey)

    /// Validates validate file version shape inputs before server processing continues.
    let private validateFileVersionShape (fileVersion: FileVersion) correlationId =
        if isNull (box fileVersion) then
            Error(error correlationId "Normal file download FileVersion is required.")
        elif fileVersion.Size < 0L then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' has an invalid negative size.")
        elif String.IsNullOrWhiteSpace fileVersion.Sha256Hash then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' must include FileVersion.Sha256Hash before materialization.")
        elif String.IsNullOrWhiteSpace fileVersion.Blake3Hash then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' must include FileVersion.Blake3Hash before materialization.")
        elif isNull (box fileVersion.ContentReference) then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' has no ContentReference.")
        else
            Ok()

    /// Validates validate exact file bytes inputs before server processing continues.
    let private validateExactFileBytes (fileVersion: FileVersion) (bytes: byte array) correlationId =
        if isNull bytes then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' materialized null bytes.")
        elif int64 bytes.Length <> fileVersion.Size then
            Error(
                error
                    correlationId
                    $"Normal file download target '{fileVersion.RelativePath}' materialized {bytes.Length} bytes, but FileVersion.Size is {fileVersion.Size} bytes."
            )
        elif not (String.Equals(sha256Hex bytes, fileVersion.Sha256Hash, StringComparison.OrdinalIgnoreCase)) then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' materialized bytes do not match FileVersion.Sha256Hash.")
        elif not (String.Equals(blake3Hex bytes, fileVersion.Blake3Hash, StringComparison.OrdinalIgnoreCase)) then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' materialized bytes do not match FileVersion.Blake3Hash.")
        else
            Ok(copyBytes bytes)

    /// Implements describe manifest validation error for the server request pipeline.
    let private describeManifestValidationError validationError = $"Invalid manifest reconstruction: {validationError}."

    /// Validates validate manifest storage pool inputs before server processing continues.
    let private validateManifestStoragePool (fileVersion: FileVersion) (manifest: FileManifest) correlationId =
        if String.IsNullOrWhiteSpace manifest.StoragePoolId then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' FileManifest StoragePoolId is required.")
        else
            Ok()

    /// Implements manifest block addresses for the server request pipeline.
    let private manifestBlockAddresses (manifest: FileManifest) =
        let addresses = ResizeArray<ContentBlockAddress>()
        let seen = HashSet<ContentBlockAddress>()

        if not (isNull (box manifest)) && not (isNull manifest.Blocks) then
            let mutable index = 0

            while index < manifest.Blocks.Count do
                let block = manifest.Blocks[index]

                if not (isNull (box block)) && seen.Add block.Address then
                    addresses.Add block.Address

                index <- index + 1

        addresses.ToArray()

    /// Implements manifest blocks by address for the server request pipeline.
    let private manifestBlocksByAddress (manifest: FileManifest) =
        let blocks = Dictionary<ContentBlockAddress, ResizeArray<ContentBlock>>()

        if not (isNull (box manifest)) && not (isNull manifest.Blocks) then
            let mutable index = 0

            while index < manifest.Blocks.Count do
                let block = manifest.Blocks[index]

                if not (isNull (box block)) then
                    match blocks.TryGetValue block.Address with
                    | true, existing -> existing.Add block
                    | false, _ ->
                        let values = ResizeArray<ContentBlock>()
                        values.Add block
                        blocks[block.Address] <- values

                index <- index + 1

        blocks

    /// Implements has active physical range cover for the server request pipeline.
    let private hasActivePhysicalRangeCover expectedLength (metadata: ContentBlockMetadata) =
        if expectedLength <= 0L || isNull metadata.Ranges then
            false
        else
            let ranges =
                metadata.Ranges
                |> Array.filter (fun range ->
                    not (isNull (box range))
                    && range.ActiveManifestCount > 0
                    && range.OrdinalStart >= 0
                    && range.OrdinalCount > 0
                    && range.PhysicalOffset >= 0L
                    && range.PhysicalLength > 0L)
                |> Array.sortBy (fun range -> range.OrdinalStart, range.PhysicalOffset)

            let mutable coveredLength = 0L
            let mutable expectedOrdinal = 0
            let mutable error = false
            let mutable index = 0

            while index < ranges.Length && not error && coveredLength < expectedLength do
                let range = ranges[index]

                if range.OrdinalStart <> expectedOrdinal then
                    error <- true
                else
                    coveredLength <- coveredLength + range.PhysicalLength
                    expectedOrdinal <- expectedOrdinal + range.OrdinalCount

                    if coveredLength > expectedLength then
                        error <- true

                index <- index + 1

            not error && coveredLength = expectedLength

    /// Validates validate manifest block metadata inputs before server processing continues.
    let private validateManifestBlockMetadata
        (fileVersion: FileVersion)
        (manifest: FileManifest)
        (blocksForAddress: IDictionary<ContentBlockAddress, ResizeArray<ContentBlock>>)
        (metadata: ContentBlockMetadata)
        correlationId
        =
        if isNull (box metadata) then
            Error(error correlationId $"Normal file download target '{fileVersion.RelativePath}' ContentBlockMetadata is absent.")
        elif metadata.StoragePoolId <> manifest.StoragePoolId then
            Error(
                error
                    correlationId
                    $"Normal file download target '{fileVersion.RelativePath}' ContentBlockMetadata StoragePoolId does not match FileManifest.StoragePoolId for {metadata.ContentBlockAddress}."
            )
        elif not (blocksForAddress.ContainsKey metadata.ContentBlockAddress) then
            Error(
                error
                    correlationId
                    $"Normal file download target '{fileVersion.RelativePath}' ContentBlockMetadata ContentBlockAddress is not referenced by FileManifest."
            )
        elif metadata.BlockFormatVersion <= 0s then
            Error(
                error
                    correlationId
                    $"Normal file download target '{fileVersion.RelativePath}' ContentBlockMetadata BlockFormatVersion is required for manifest block {metadata.ContentBlockAddress}."
            )
        elif not (completeContentBlockStoragePlacement metadata.StoragePlacement) then
            Error(
                error
                    correlationId
                    $"Normal file download target '{fileVersion.RelativePath}' ContentBlockMetadata StoragePlacement is incomplete for manifest block {metadata.ContentBlockAddress}."
            )
        else
            let blocks = blocksForAddress[metadata.ContentBlockAddress]
            let mutable blockIndex = 0
            let mutable missingRangeCover = false

            while blockIndex < blocks.Count && not missingRangeCover do
                missingRangeCover <- not (hasActivePhysicalRangeCover blocks[blockIndex].Size metadata)
                blockIndex <- blockIndex + 1

            if missingRangeCover then
                Error(
                    error
                        correlationId
                        $"Normal file download target '{fileVersion.RelativePath}' ContentBlockMetadata active ranges do not cover manifest block {metadata.ContentBlockAddress}."
                )
            else
                Ok metadata.StoragePlacement

    /// Implements materialize whole file bytes for the server request pipeline.
    let private materializeWholeFileBytes
        (fileVersion: FileVersion)
        (objectKey: string)
        (readObjectPayload: ObjectPayloadReader)
        correlationId
        cancellationToken
        =
        task {
            match! readObjectPayload objectKey correlationId cancellationToken with
            | Ok bytes -> return validateExactFileBytes fileVersion bytes correlationId
            | Error readError -> return Error readError
        }

    // Manifest readers share one process-wide limit, including ZIP and single-block requests.
    // Leave room for another request even when the first read of a large file stalls.
    let private readLimit = Grace.Shared.Constants.ServerStorageParallelOptions.MaxDegreeOfParallelism
    let private readSlots = new SemaphoreSlim(readLimit, readLimit)
    let private readsPerFile = max 1 (readLimit - 1)

    /// A cache miss can create a container. Only overlap reads using the same storage location.
    let private sameContainer (left: ContentBlockStoragePlacement) (right: ContentBlockStoragePlacement) =
        left.StorageAccountName = right.StorageAccountName
        && left.StorageContainerName = right.StorageContainerName

    /// Capture synchronous provider throws as tasks and return the acquired permit as soon as this read finishes.
    let private readInSlot (readPayload: ContentBlockPlacementPayloadReader) placement address correlationId (cancellationToken: CancellationToken) =
        task {
            try
                cancellationToken.ThrowIfCancellationRequested()
                return! readPayload placement address correlationId cancellationToken
            finally
                readSlots.Release() |> ignore
        }

    /// Wait for one slot per file. Additional reads may use free slots but never queue ahead of another request.
    let private readManifestBlocks
        (fileVersion: FileVersion)
        (addresses: ContentBlockAddress array)
        (placements: Dictionary<ContentBlockAddress, ContentBlockStoragePlacement>)
        (readPayload: ContentBlockPlacementPayloadReader)
        correlationId
        (cancellationToken: CancellationToken)
        =
        task {
            let payloads = Array.zeroCreate<ManifestValidation.ManifestBlockPayload> addresses.Length
            let pending = ResizeArray<Task<Result<byte array, GraceError>>>(min addresses.Length readsPerFile)
            let mutable readError = None
            let mutable index = 0

            /// Do not issue further reads once a failure has been observed, even if an earlier read is still pending.
            let failed (operation: Task<Result<byte array, GraceError>>) =
                operation.IsCompleted
                && (not operation.IsCompletedSuccessfully || Result.isError operation.Result)

            while index < addresses.Length && readError.IsNone do
                let address = addresses[index]

                match placements.TryGetValue address with
                | false, _ ->
                    readError <-
                        Some(
                            error
                                correlationId
                                $"Normal file download target '{fileVersion.RelativePath}' has no finalized StoragePool placement evidence for FileManifest block {address}."
                        )
                | true, first ->
                    do! readSlots.WaitAsync(cancellationToken)
                    pending.Clear()
                    pending.Add(readInSlot readPayload first address correlationId cancellationToken)
                    let mutable more = true

                    while more && pending.Count < readsPerFile && index + pending.Count < addresses.Length do
                        let next = addresses[index + pending.Count]

                        match placements.TryGetValue next with
                        | true, placement when
                            sameContainer first placement
                            && not cancellationToken.IsCancellationRequested
                            && not (pending.Exists failed)
                            && readSlots.Wait(0)
                            ->
                            pending.Add(readInSlot readPayload placement next correlationId cancellationToken)
                        | _ -> more <- false

                    if pending.Count > 1 then
                        // Observe every started task. A later exception must not override an earlier Result.Error.
                        let drain = Task.WhenAll(pending) :> Task

                        do!
                            drain.ConfigureAwait(
                                ConfigureAwaitOptions.SuppressThrowing
                                ||| ConfigureAwaitOptions.ContinueOnCapturedContext
                            )

                    for operation in pending do
                        if readError.IsNone then
                            match! operation with
                            | Error err -> readError <- Some err
                            | Ok bytes ->
                                payloads[index] <- ManifestValidation.createBlockPayload addresses[index] bytes
                                index <- index + 1

            match readError with
            | Some err -> return Error err
            | None ->
                cancellationToken.ThrowIfCancellationRequested()
                return Ok payloads
        }

    /// Validate all supplied metadata before issuing a read, retaining the finalized placement for each address.
    let private manifestPayloads
        (fileVersion: FileVersion)
        (manifest: FileManifest)
        (resolveContentBlockMetadata: ContentBlockMetadataBatchResolver)
        (readContentBlockPayload: ContentBlockPlacementPayloadReader)
        correlationId
        (cancellationToken: CancellationToken)
        =
        task {
            let blockAddresses = manifestBlockAddresses manifest
            let blocksByAddress = manifestBlocksByAddress manifest

            match! resolveContentBlockMetadata manifest blockAddresses correlationId cancellationToken with
            | Error metadataError -> return Error metadataError
            | Ok metadataRecords ->
                let placements = Dictionary<ContentBlockAddress, ContentBlockStoragePlacement>()
                let mutable metadataError = None
                let mutable metadataIndex = 0

                while metadataIndex < metadataRecords.Length && Option.isNone metadataError do
                    let metadata = metadataRecords[metadataIndex]

                    if isNull (box metadata) then
                        metadataError <-
                            Some(error correlationId $"Normal file download target '{fileVersion.RelativePath}' resolved null ContentBlockMetadata.")
                    else
                        match validateManifestBlockMetadata fileVersion manifest blocksByAddress metadata correlationId with
                        | Error validationError -> metadataError <- Some validationError
                        | Ok placement -> placements[metadata.ContentBlockAddress] <- placement

                    metadataIndex <- metadataIndex + 1

                match metadataError with
                | Some validationError -> return Error validationError
                | None when blockAddresses.Length = 1 && placements.ContainsKey blockAddresses[0] ->
                    // A single distinct block still shares the limit, but needs no batch or drain.
                    let address = blockAddresses[0]
                    let placement = placements[address]
                    do! readSlots.WaitAsync(cancellationToken)

                    match! readInSlot readContentBlockPayload placement address correlationId cancellationToken with
                    | Error readError -> return Error readError
                    | Ok bytes ->
                        cancellationToken.ThrowIfCancellationRequested()
                        return Ok [| ManifestValidation.createBlockPayload address bytes |]
                | None -> return! readManifestBlocks fileVersion blockAddresses placements readContentBlockPayload correlationId cancellationToken
        }

    /// Implements materialize manifest bytes for the server request pipeline.
    let private materializeManifestBytes
        (fileVersion: FileVersion)
        (manifest: FileManifest)
        (resolveContentBlockMetadata: ContentBlockMetadataBatchResolver)
        (readContentBlockPayload: ContentBlockPlacementPayloadReader)
        correlationId
        cancellationToken
        =
        task {
            if isNull (box manifest) then
                return
                    Error(
                        error correlationId $"Normal file download target '{fileVersion.RelativePath}' FileManifest ContentReference is missing its manifest."
                    )
            elif manifest.Size <> fileVersion.Size then
                return
                    Error(
                        error
                            correlationId
                            $"Normal file download target '{fileVersion.RelativePath}' FileManifest.Size {manifest.Size} does not match FileVersion.Size {fileVersion.Size}."
                    )
            else
                match validateManifestStoragePool fileVersion manifest correlationId with
                | Error validationError -> return Error validationError
                | Ok() ->
                    match! manifestPayloads fileVersion manifest resolveContentBlockMetadata readContentBlockPayload correlationId cancellationToken with
                    | Error readError -> return Error readError
                    | Ok payloads ->
                        match ManifestValidation.validate RabinChunking.SuiteName manifest payloads with
                        | Ok bytes ->
                            let verified = validateExactFileBytes fileVersion bytes correlationId

                            if Result.isOk verified then
                                cancellationToken.ThrowIfCancellationRequested()

                            return verified
                        | Error validationError ->
                            return
                                Error(
                                    error
                                        correlationId
                                        $"Normal file download target '{fileVersion.RelativePath}' {describeManifestValidationError validationError}"
                                )
        }

    /// Implements materialize bytes with readers for the server request pipeline.
    let materializeBytesWithReaders
        (readWholeFileObjectPayload: ObjectPayloadReader)
        (resolveContentBlockMetadata: ContentBlockMetadataBatchResolver)
        (readContentBlockPayload: ContentBlockPlacementPayloadReader)
        (fileVersion: FileVersion)
        objectKey
        correlationId
        (cancellationToken: CancellationToken)
        =
        task {
            match validateFileVersionShape fileVersion correlationId with
            | Error validationError -> return Error validationError
            | Ok() ->
                match fileVersion.ContentReference.ReferenceType with
                | FileContentReferenceType.WholeFileContent ->
                    return! materializeWholeFileBytes fileVersion objectKey readWholeFileObjectPayload correlationId cancellationToken
                | FileContentReferenceType.FileManifest ->
                    match fileVersion.ContentReference.Manifest with
                    | Some manifest ->
                        return!
                            materializeManifestBytes fileVersion manifest resolveContentBlockMetadata readContentBlockPayload correlationId cancellationToken
                    | None ->
                        return
                            Error(
                                error
                                    correlationId
                                    $"Normal file download target '{fileVersion.RelativePath}' FileManifest ContentReference is missing its manifest."
                            )
                | unsupported ->
                    return
                        Error(
                            error
                                correlationId
                                $"Normal file download target '{fileVersion.RelativePath}' has unsupported ContentReference type '{unsupported}'."
                        )
        }

    /// Implements materialize for download with readers for the server request pipeline.
    let materializeForDownloadWithReaders
        (readWholeFileObjectPayload: ObjectPayloadReader)
        (writeWholeFileObjectPayload: ObjectPayloadWriter)
        (resolveContentBlockMetadata: ContentBlockMetadataBatchResolver)
        (readContentBlockPayload: ContentBlockPlacementPayloadReader)
        (fileVersion: FileVersion)
        objectKey
        correlationId
        (cancellationToken: CancellationToken)
        =
        task {
            match!
                materializeBytesWithReaders
                    readWholeFileObjectPayload
                    resolveContentBlockMetadata
                    readContentBlockPayload
                    fileVersion
                    objectKey
                    correlationId
                    cancellationToken
            with
            | Error materializationError -> return Error materializationError
            | Ok bytes ->
                match fileVersion.ContentReference.ReferenceType with
                | FileContentReferenceType.WholeFileContent -> return Ok()
                | FileContentReferenceType.FileManifest ->
                    let payload = storagePayload fileVersion bytes
                    cancellationToken.ThrowIfCancellationRequested()
                    return! writeWholeFileObjectPayload objectKey payload correlationId cancellationToken
                | unsupported ->
                    return
                        Error(
                            error
                                correlationId
                                $"Normal file download target '{fileVersion.RelativePath}' has unsupported ContentReference type '{unsupported}'."
                        )
        }

    /// Implements azure object payload reader for the server request pipeline.
    let private azureObjectPayloadReader (repositoryDto: RepositoryDto) objectKey correlationId (cancellationToken: CancellationToken) =
        task {
            match repositoryDto.ObjectStorageProvider with
            | AzureBlobStorage ->
                try
                    let! blobClient = getAzureBlobClient repositoryDto objectKey correlationId
                    let! download = blobClient.DownloadContentAsync(cancellationToken)
                    return Ok(download.Value.Content.ToArray())
                with :? RequestFailedException as ex ->
                    return Error(error correlationId $"Normal file content object '{objectKey}' could not be read from object storage: {ex.Message}")
            | AWSS3 -> return Error(error correlationId "Normal file content materialization is not implemented for AWS S3 object storage.")
            | GoogleCloudStorage -> return Error(error correlationId "Normal file content materialization is not implemented for Google Cloud Storage.")
            | ObjectStorageProvider.Unknown ->
                return Error(error correlationId "Normal file content materialization cannot use an unknown object storage provider.")
        }

    /// Implements azure object payload writer for the server request pipeline.
    let private azureObjectPayloadWriter (repositoryDto: RepositoryDto) objectKey (bytes: byte array) correlationId (cancellationToken: CancellationToken) =
        task {
            match repositoryDto.ObjectStorageProvider with
            | AzureBlobStorage ->
                try
                    let! blobClient = getAzureBlobClient repositoryDto objectKey correlationId
                    use payloadStream = new MemoryStream(bytes, writable = false)
                    let uploadOptions = BlobUploadOptions()
                    let! _ = blobClient.UploadAsync(payloadStream, uploadOptions, cancellationToken)
                    return Ok()
                with :? RequestFailedException as ex ->
                    return Error(error correlationId $"Normal file content object '{objectKey}' could not be written to object storage: {ex.Message}")
            | AWSS3 -> return Error(error correlationId "Normal file content materialization is not implemented for AWS S3 object storage.")
            | GoogleCloudStorage -> return Error(error correlationId "Normal file content materialization is not implemented for Google Cloud Storage.")
            | ObjectStorageProvider.Unknown ->
                return Error(error correlationId "Normal file content materialization cannot use an unknown object storage provider.")
        }

    /// One reader per request. The dispatch loop calls it in order, before awaiting any downloads.
    /// Share the in-flight container lookup so a cold cache cannot race multiple CreateIfNotExists calls.
    let private readPlacedBlock () : ContentBlockPlacementPayloadReader =
        let mutable current = None

        fun placement _ correlationId cancellationToken ->
            task {
                let container =
                    match current with
                    | Some(previous, client) when sameContainer previous placement -> client
                    | _ ->
                        let shard: StoragePoolRouting.StorageShard =
                            {
                                StorageAccountName = placement.StorageAccountName
                                StorageContainerName = placement.StorageContainerName
                                ObjectKeyPrefix = String.Empty
                            }

                        let client = getCasContainerClient shard correlationId
                        current <- Some(placement, client)
                        client

                match! container with
                | Error error -> return Error error
                | Ok client ->
                    cancellationToken.ThrowIfCancellationRequested()
                    let blobClient = client.GetBlockBlobClient placement.ObjectKey
                    let! download = blobClient.DownloadContentAsync(cancellationToken)
                    return Ok(download.Value.Content.ToArray())
            }

    /// Preserve the existing error response for single-file downloads.
    let private azureContentBlockPlacementPayloadReader () : ContentBlockPlacementPayloadReader =
        let read = readPlacedBlock ()

        fun placement contentBlockAddress correlationId cancellationToken ->
            task {
                try
                    return! read placement contentBlockAddress correlationId cancellationToken
                with :? RequestFailedException as ex ->
                    return
                        Error(
                            error
                                correlationId
                                $"Normal file ContentBlock payload '{contentBlockAddress}' could not be read from stored CAS placement: {ex.Message}"
                        )
            }

    /// Implements finalized manifest metadata resolver for the server request pipeline.
    let private finalizedManifestMetadataResolver
        (repositoryDto: RepositoryDto)
        (authorizedScope: string)
        (manifest: FileManifest)
        (contentBlockAddresses: ContentBlockAddress array)
        correlationId
        _
        =
        task {
            let! found =
                DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadatas
                    correlationId
                    manifest.StoragePoolId
                    repositoryDto.RepositoryId
                    authorizedScope
                    manifest.ManifestAddress
                    contentBlockAddresses

            match Array.tryFindIndex Option.isNone found with
            | Some index ->
                return
                    Error(
                        error
                            correlationId
                            $"Normal file download has no finalized StoragePool placement evidence for FileManifest block {contentBlockAddresses[index]}."
                    )
            | None -> return Ok(found |> Array.choose id)
        }

    /// A file without a content reference is stored as one whole Blob.
    let isWholeFile (file: FileVersion) =
        isNull (box file.ContentReference)
        || file.ContentReference.ReferenceType = FileContentReferenceType.WholeFileContent

    /// Read the authoritative manifest even when a previous download has left a whole-file projection.
    let openZipSourceWithReaders
        (openWhole: FileVersion -> Task<Stream option>)
        resolve
        (read: ContentBlockPlacementPayloadReader)
        correlationId
        (file: FileVersion)
        =
        task {
            if isWholeFile file then
                return! openWhole file
            else
                // Only an absent payload at the recorded placement is a confirmed missing source.
                let readBlock placement address correlation token =
                    task {
                        try
                            return! read placement address correlation token
                        with :? RequestFailedException as ex when ex.Status = 404 && ex.ErrorCode = "BlobNotFound" ->
                            return raise (missingZipSource ())
                    }

                let unverifiable () = IOException("Cannot build the directory ZIP because source content could not be verified.")

                match validateFileVersionShape file correlationId, file.ContentReference.ReferenceType, file.ContentReference.Manifest with
                | Ok(), FileContentReferenceType.FileManifest, Some manifest ->
                    match! materializeManifestBytes file manifest resolve readBlock correlationId CancellationToken.None with
                    | Ok bytes -> return Some(new MemoryStream(storagePayload file bytes, writable = false) :> Stream)
                    | Error _ -> return raise (unverifiable ())
                | _ -> return raise (unverifiable ())
        }

    /// Resolve the same Repository, path and manifest scope as the single-file download.
    let openZipSource repository openWhole correlationId (file: FileVersion) =
        let resolve = finalizedManifestMetadataResolver repository file.RelativePath
        openZipSourceWithReaders openWhole resolve (readPlacedBlock ()) correlationId file

    /// Implements materialize for download for the server request pipeline.
    let materializeForDownload (repositoryDto: RepositoryDto) (authorizedScope: string) (fileVersion: FileVersion) objectKey correlationId cancellationToken =
        /// Computes metadata resolver data used by Grace Server.
        let metadataResolver manifest contentBlockAddresses correlationId cancellationToken =
            finalizedManifestMetadataResolver repositoryDto authorizedScope manifest contentBlockAddresses correlationId cancellationToken

        materializeForDownloadWithReaders
            (azureObjectPayloadReader repositoryDto)
            (azureObjectPayloadWriter repositoryDto)
            metadataResolver
            (azureContentBlockPlacementPayloadReader ())
            fileVersion
            objectKey
            correlationId
            cancellationToken

    /// Reconstructs exact verified immutable bytes for an already-authorized server response without publishing a filesystem object.
    let materializeBytes (repositoryDto: RepositoryDto) (authorizedScope: string) (fileVersion: FileVersion) correlationId cancellationToken =
        /// Resolves only finalized ContentBlock metadata reachable through the retained synchronized scope and manifest.
        let metadataResolver manifest contentBlockAddresses correlationId cancellationToken =
            finalizedManifestMetadataResolver repositoryDto authorizedScope manifest contentBlockAddresses correlationId cancellationToken

        materializeBytesWithReaders
            (azureObjectPayloadReader repositoryDto)
            metadataResolver
            (azureContentBlockPlacementPayloadReader ())
            fileVersion
            $"synchronized/{fileVersion.Blake3Hash}"
            correlationId
            cancellationToken
