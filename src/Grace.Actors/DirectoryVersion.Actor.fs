namespace Grace.Actors

open Azure
open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Azure.Storage.Blobs.Specialized
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Events
open Grace.Types.ManifestContributionAccounting
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.RepositoryContentCounter
open Grace.Types.DirectoryVersion
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Concurrency
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Linq
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks
open MessagePack
open System.Threading

/// Handles state writes and the error returned by the DirectoryVersion actor.
module internal DirectoryVersionWrite =
    /// Provider fields safe to record in the actor log.
    type Diagnostic = { Status: System.Net.HttpStatusCode; SubStatus: int; ActivityId: Guid option; RequestCharge: float }

    // GraceActorStorage is shared. Creation and writes with temporary groups opt in to size diagnostics.
    let private currentReport = AsyncLocal<(Diagnostic -> unit) option>()

    /// Restore the caller's scope before the actor updates its DTO or publishes the event.
    let writeWithDiagnostics report (save: unit -> Task) =
        task {
            let previous = currentReport.Value
            currentReport.Value <- Some report

            try
                do! save ()
            finally
                currentReport.Value <- previous
        }
        :> Task

    /// Ordinary updates without temporary groups keep their original error handling.
    let write event report save =
        match event with
        | Created _
        | AccountingGroup _ -> writeWithDiagnostics report save
        | _ -> save ()

    /// Orleans preserves an existing WrappedException. Carry the reason without SDK text or headers.
    type private SizeRejection() =
        inherit WrappedException("Cosmos DB rejected the request.")

    /// Recognize only a direct SDK rejection after the provider executor has handled retries.
    let execute (run: unit -> Task<'T>) =
        match currentReport.Value with
        | None -> run ()
        | Some report ->
            task {
                try
                    return! run ()
                with :? Microsoft.Azure.Cosmos.CosmosException as ex when ex.StatusCode = System.Net.HttpStatusCode.RequestEntityTooLarge ->
                    try
                        let activityId =
                            match Guid.TryParseExact(ex.ActivityId, "D") with
                            | true, id -> Some id
                            | _ -> None

                        report { Status = ex.StatusCode; SubStatus = ex.SubStatusCode; ActivityId = activityId; RequestCharge = ex.RequestCharge }
                    with _ ->
                        () // A logging failure must not replace the write error.

                    return raise (SizeRejection())
            }

    /// A mixed aggregate must retain every cause in the existing exception response.
    let rec isSizeRejection (ex: exn) =
        match ex with
        | :? SizeRejection -> true
        | :? AggregateException as errors when errors.InnerExceptions.Count = 1 -> isSizeRejection errors.InnerException
        | _ -> false

    /// The in-process store can report the SDK rejection directly.
    let isDefiniteSizeRejection (ex: exn) =
        match ex with
        | :? Microsoft.Azure.Cosmos.CosmosException as rejected -> rejected.StatusCode = System.Net.HttpStatusCode.RequestEntityTooLarge
        | _ -> isSizeRejection ex

    /// Check for an embedded manifest without walking its blocks or requiring a content reference.
    let private hasManifest (file: FileVersion) =
        not (isNull (box file))
        && not (isNull (box file.ContentReference))
        && file.ContentReference.Manifest.IsSome

    /// A manifest's block list can exceed the item limit even when there are few files.
    let private sizeMessage (version: DirectoryVersion) =
        match version.Files.Count with
        | 1 -> $"Directory '{version.RelativePath}' has 1 file and is too large to save"
        | count ->
            let formatted = count.ToString("N0", Globalization.CultureInfo.InvariantCulture)
            let description = $"Directory '{version.RelativePath}' has {formatted} files"

            if count = 0 || version.Files.Exists(hasManifest) then
                $"{description} and is too large to save"
            else
                $"{description}. That's too many for one directory"

    /// The error properties describe the previous state. Match the exact diagnostic for this attempted Create.
    let isSizeError (attempted: DirectoryVersion) (error: GraceError) =
        match error.Properties.TryGetValue(nameof DirectoryVersionEventType) with
        | true, eventType when string eventType = getDiscriminatedUnionFullName (Created attempted) ->
            error.Exception.IsDefault() && error.Error = sizeMessage attempted
        | _ -> false

    /// Preserve the properties of the current DTO even when the attempted event failed.
    let error (current: DirectoryVersion) (directoryVersionEvent: DirectoryVersionEvent) ex =
        let graceError =
            match directoryVersionEvent.Event with
            | Created attempted when isSizeRejection ex -> GraceError.Create (sizeMessage attempted) directoryVersionEvent.Metadata.CorrelationId
            | _ ->
                GraceError.CreateWithException
                    ex
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.FailedWhileApplyingEvent)
                    directoryVersionEvent.Metadata.CorrelationId

        graceError
            .enhance(nameof RepositoryId, current.RepositoryId)
            .enhance(nameof DirectoryVersionId, current.DirectoryVersionId)
            .enhance(nameof Sha256Hash, current.Sha256Hash)
            .enhance(nameof DirectoryVersionEventType, getDiscriminatedUnionFullName directoryVersionEvent.Event)

/// Groups Orleans actor helpers for directory version keys, proxies, state, or workflow transitions.
module DirectoryVersion =

    /// How many ZIP sources one build reads at the same time.
    [<Literal>]
    let private zipReadAheadCount = 8

    /// Bytes that all ZIP builds in this process may hold before their turn. Small files gain the most and need little room,
    /// and production servers have 1 GiB of memory.
    [<Literal>]
    let private zipReadAheadBytes = 4194304L

    /// Bytes currently promised to or held by read-ahead sources.
    let mutable private zipReadAheadHeld = 0L

    /// Takes room for read-ahead bytes without waiting. A negative count gives room back and always succeeds.
    let private tryHoldZipBytes (count: int64) =
        if Interlocked.Add(&zipReadAheadHeld, count) > zipReadAheadBytes && count > 0L then
            Interlocked.Add(&zipReadAheadHeld, -count) |> ignore

            false
        else
            true

    /// Serves read-ahead bytes and gives their room back when disposed.
    type private ReadAheadStream(bytes: byte array) =
        inherit MemoryStream(bytes, false)

        let mutable room = bytes.LongLength

        /// ZipArchive and its caller both dispose a child stream, so give the room back once.
        override _.Dispose(disposing) =
            tryHoldZipBytes -(Interlocked.Exchange(&room, 0L)) |> ignore

            base.Dispose disposing

    /// Reads a whole Blob into memory before its turn in the ZIP. Returns None when it doesn't fit or doesn't exist, so the
    /// caller opens it at its turn instead. Disposing the stream gives its room back.
    let internal tryReadAhead (client: BlockBlobClient) (expectedBytes: int64) (cancellationToken: CancellationToken) =
        task {
            if not (tryHoldZipBytes expectedBytes) then
                return None
            else
                let mutable held = expectedBytes
                let mutable result = None

                try
                    try
                        let! response = client.DownloadStreamingAsync(cancellationToken = cancellationToken)
                        use download = response.Value
                        let length = download.Details.ContentLength

                        // Gzip can store a little more than the declared size, and a child ZIP's size is unknown until now.
                        if tryHoldZipBytes (length - held) then
                            held <- length
                            let bytes = GC.AllocateUninitializedArray<byte>(int length)
                            do! download.Content.ReadExactlyAsync(bytes.AsMemory(), cancellationToken)
                            result <- Some(new ReadAheadStream(bytes) :> Stream)
                    with :? RequestFailedException as ex when ex.Status = 404 ->
                        ()
                finally
                    if result.IsNone then
                        tryHoldZipBytes -held |> ignore

                return result
        }

    /// Publishes a finished directory archive after copying child entries and stored file payloads. Sources are read ahead
    /// through readAhead; one that returns None is opened at its turn.
    let internal buildZip
        (directoryVersionId: DirectoryVersionId)
        (children: seq<DirectoryVersionId>)
        (files: seq<FileVersion>)
        (readAhead: Choice<DirectoryVersionId, FileVersion> -> CancellationToken -> Task<Stream option>)
        (openChild: DirectoryVersionId -> Task<Stream>)
        (openFile: FileVersion -> Task<Stream option>)
        (publish: Stream -> BlobUploadOptions -> Task<unit>)
        =
        task {
            let zipFileName = $"{directoryVersionId}.zip"
            let tempZipPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())
            use output = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose)
            use archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen = true)

            // ZIP stores local wall time. Use the first representable date on every build.
            let copyEntry path comment (input: Stream) =
                task {
                    let entry = archive.CreateEntry(path, CompressionLevel.NoCompression)
                    entry.LastWriteTime <- DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero)
                    entry.Comment <- comment
                    use destination = entry.Open()
                    do! input.CopyToAsync(destination)
                }

            // Child production can finish in any order. Only the immutable IDs determine traversal.
            let sources =
                [|
                    yield! children |> Seq.sort |> Seq.map Choice1Of2
                    yield!
                        files
                        |> Seq.sortWith (fun a b -> String.CompareOrdinal(a.RelativePath, b.RelativePath))
                        |> Seq.map Choice2Of2
                |]

            let reads = Queue<Task<Stream option>>()
            use cancellation = new CancellationTokenSource()

            // After a failure, stop the reads that were not used and give back what they hold.
            use _ =
                { new IAsyncDisposable with
                    member _.DisposeAsync() =
                        ValueTask(
                            task {
                                cancellation.Cancel()

                                for read in reads do
                                    try
                                        let! unused = read

                                        unused |> Option.iter (fun stream -> stream.Dispose())
                                    with _ ->
                                        ()
                            }
                        )
                }

            let mutable started = 0

            for source in sources do
                while started < sources.Length && reads.Count < zipReadAheadCount do
                    reads.Enqueue(readAhead sources[started] cancellation.Token)
                    started <- started + 1

                let! early = reads.Dequeue()

                match source with
                | Choice1Of2 child ->
                    use! childStream =
                        match early with
                        | Some stream -> Task.FromResult stream
                        | None -> openChild child

                    use childZip = new ZipArchive(childStream, ZipArchiveMode.Read)

                    // The child already wrote a stable order. Reordering by path would seek back and forth through the Blob.
                    for entry in childZip.Entries do
                        if not (String.IsNullOrEmpty(entry.Name)) then
                            use input = entry.Open()
                            do! copyEntry entry.FullName entry.Comment input
                | Choice2Of2 file ->
                    let! opened =
                        match early with
                        | Some _ -> Task.FromResult early
                        | None -> openFile file

                    match opened with
                    | None -> raise (NormalFileMaterialization.missingZipSource ())
                    | Some stream ->
                        use input = stream
                        do! copyEntry file.RelativePath file.GetObjectFileName input

            // Flush the central directory before describing and publishing these exact bytes.
            archive.Dispose()
            output.Position <- 0L
            let! sha256, blake3 = computeHashesForFile output zipFileName
            output.Position <- 0L
            let metadata = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            metadata["zip_sha256hash"] <- sha256
            metadata["zip_blake3hash"] <- blake3
            metadata["zip_size"] <- string output.Length
            do! publish output (BlobUploadOptions(Metadata = metadata))
        }

    /// Result of validating a single whole-file content reference.
    type FileValidationResult =
        | Valid of fileVersion: FileVersion * computedSha256Hash: Sha256Hash * computedBlake3Hash: Blake3Hash * elapsedMs: float
        | HashMismatch of
            fileVersion: FileVersion *
            expectedSha256Hash: Sha256Hash *
            computedSha256Hash: Sha256Hash *
            expectedBlake3Hash: Blake3Hash *
            computedBlake3Hash: Blake3Hash *
            elapsedMs: float
        | MissingInStorage of fileVersion: FileVersion * elapsedMs: float
        | ValidationError of fileVersion: FileVersion * errorMessage: string * elapsedMs: float

    /// Validates recursive directory versions complete before the operation continues.
    let validateRecursiveDirectoryVersionsComplete rootDirectoryVersionId (directoryVersionDtos: DirectoryVersionDto seq) correlationId =
        let directoryVersionDtoArray = directoryVersionDtos |> Seq.toArray

        let directoryVersionIds =
            HashSet<DirectoryVersionId>(
                directoryVersionDtoArray
                |> Seq.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.DirectoryVersionId)
            )

        if not (directoryVersionIds.Contains rootDirectoryVersionId) then
            Error(
                (GraceError.Create "Recursive directory traversal did not include the root DirectoryVersion." correlationId)
                    .enhance(nameof DirectoryVersionId, rootDirectoryVersionId)
            )
        else
            let missingChild =
                directoryVersionDtoArray
                |> Seq.collect (fun directoryVersionDto ->
                    directoryVersionDto.DirectoryVersion.Directories
                    |> Seq.map (fun childDirectoryVersionId -> directoryVersionDto.DirectoryVersion, childDirectoryVersionId))
                |> Seq.tryFind (fun (_, childDirectoryVersionId) -> not (directoryVersionIds.Contains childDirectoryVersionId))

            match missingChild with
            | Some(parentDirectoryVersion, childDirectoryVersionId) ->
                Error(
                    (GraceError.Create "Recursive directory traversal did not include a declared child DirectoryVersion." correlationId)
                        .enhance(nameof DirectoryVersionId, rootDirectoryVersionId)
                        .enhance("ParentDirectoryVersionId", parentDirectoryVersion.DirectoryVersionId)
                        .enhance("ChildDirectoryVersionId", childDirectoryVersionId)
                )
            | None -> Ok directoryVersionDtoArray

    /// Checks the decoded whole-file stream supplied by Save. The caller owns the stream.
    let validateWholeFileStream (fileVersion: FileVersion) (blobStream: Stream) (stopwatch: Stopwatch) =
        task {
            /// Decode gzip before hashing so Size describes the original bytes.
            let computeHashesFromBlob () =
                task {
                    if fileVersion.IsBinary then
                        return! computeHashesAndSizeForFile blobStream
                    else
                        use gzStream = new GZipStream(stream = blobStream, mode = CompressionMode.Decompress, leaveOpen = true)
                        return! computeHashesAndSizeForFile gzStream
                }

            let! computedSha256Hash, computedBlake3Hash, decodedSize = computeHashesFromBlob ()

            stopwatch.Stop()

            if
                computedSha256Hash = fileVersion.Sha256Hash
                && not (String.IsNullOrWhiteSpace fileVersion.Blake3Hash)
                && computedBlake3Hash = fileVersion.Blake3Hash
            then
                if decodedSize <> fileVersion.Size then
                    let message = $"size mismatch (declared {fileVersion.Size} bytes, decoded {decodedSize} bytes)"
                    return ValidationError(fileVersion, message, stopwatch.Elapsed.TotalMilliseconds)
                else
                    return Valid(fileVersion, computedSha256Hash, computedBlake3Hash, stopwatch.Elapsed.TotalMilliseconds)
            else
                return
                    HashMismatch(
                        fileVersion,
                        fileVersion.Sha256Hash,
                        computedSha256Hash,
                        fileVersion.Blake3Hash,
                        computedBlake3Hash,
                        stopwatch.Elapsed.TotalMilliseconds
                    )
        }

    /// Validates both hashes and the decoded size using one storage request, whose answer also reports missing content.
    /// Note: Non-binary files are stored as GZip-compressed streams, so we need to decompress them first.
    let validateFileSha256 (repositoryDto: RepositoryDto) (fileVersion: FileVersion) (correlationId: CorrelationId) =
        task {
            let stopwatch = Stopwatch.StartNew()

            try
                let! blobClient = getReadableAzureBlobClientForFileVersion repositoryDto fileVersion correlationId

                // Only the first answer can say the content is missing. A later failure, while reading, is a validation error.
                let! download =
                    task {
                        try
                            let! response = blobClient.DownloadStreamingAsync(BlobDownloadOptions(), CancellationToken.None)
                            return Some response.Value
                        with :? RequestFailedException as ex when
                            ex.ErrorCode = BlobErrorCode.BlobNotFound.ToString()
                            || ex.ErrorCode = BlobErrorCode.ContainerNotFound.ToString() ->
                            return None
                    }

                match download with
                | None ->
                    stopwatch.Stop()
                    return MissingInStorage(fileVersion, stopwatch.Elapsed.TotalMilliseconds)
                | Some download ->
                    use blobStream = download.Content
                    return! validateWholeFileStream fileVersion blobStream stopwatch
            with ex ->
                stopwatch.Stop()
                return ValidationError(fileVersion, ex.Message, stopwatch.Elapsed.TotalMilliseconds)
        }

    /// Coordinates normalize content reference logic for the DirectoryVersion actor.
    let private normalizeContentReference (fileVersion: FileVersion) =
        if isNull (box fileVersion.ContentReference) then
            FileContentReference.WholeFileContent
        else
            fileVersion.ContentReference

    /// Determines which files need validation by comparing with a previously validated DirectoryVersion.
    /// Returns the list of files that need to be validated.
    let getFilesToValidate (newFiles: List<FileVersion>) (previouslyValidatedFiles: List<FileVersion>) : FileVersion array =
        if previouslyValidatedFiles.Count > 0 then
            /// Builds the identity tuple used to compare file content references across directory versions.
            let contentReferenceIdentity (fileVersion: FileVersion) =
                let contentReference = normalizeContentReference fileVersion

                match contentReference.ReferenceType, contentReference.Manifest with
                | FileContentReferenceType.FileManifest, Some manifest -> $"{contentReference.ReferenceType}:{manifest.ManifestAddress}"
                | referenceType, _ -> $"{referenceType}"

            /// Builds the identity tuple used to compare files. IsBinary decides whether readers decompress the stored bytes.
            let fileIdentity (fileVersion: FileVersion) =
                (fileVersion.RelativePath,
                 fileVersion.Sha256Hash,
                 fileVersion.Blake3Hash,
                 fileVersion.IsBinary,
                 fileVersion.Size,
                 contentReferenceIdentity fileVersion)

            let previousFilesLookup = HashSet<RelativePath * Sha256Hash * Blake3Hash * bool * int64 * string>()

            previouslyValidatedFiles
            |> Seq.iter (fun previousFile -> previousFilesLookup.Add(fileIdentity previousFile) |> ignore)

            // Return files that are not in the old set (new or changed)
            newFiles.Where(fun f -> not (previousFilesLookup.Contains(fileIdentity f))).ToArray()
        else
            newFiles.ToArray()

    /// Checks whether a file version stores whole-file content instead of manifest-backed content.
    let private isWholeFileContentReference (fileVersion: FileVersion) =
        (normalizeContentReference fileVersion).ReferenceType = FileContentReferenceType.WholeFileContent

    /// Selects files whose content references still need save-boundary validation.
    let getFilesToValidateForSaveBoundary (newFiles: List<FileVersion>) (previouslyValidatedFiles: List<FileVersion>) : FileVersion array =
        getFilesToValidate newFiles previouslyValidatedFiles
        |> Array.filter isWholeFileContentReference

    /// Coordinates directory version hash error logic for the DirectoryVersion actor.
    let private directoryVersionHashError correlationId (directoryVersion: DirectoryVersion) message =
        GraceError.Create $"DirectoryVersion '{directoryVersion.RelativePath}' {message}" correlationId

    /// Checks whether legacy file metadata is missing one of the expected hashes.
    let private hasMissingHash (value: string) = String.IsNullOrWhiteSpace value

    /// Normalizes directory-version children and files before save-boundary validation.
    let normalizeDirectoryVersionForSaveBoundary (directoryVersion: DirectoryVersion) =
        if directoryVersion.Size <> Constants.InitialDirectorySize then
            directoryVersion
        else
            let normalizedDirectoryVersion = DirectoryVersion()
            normalizedDirectoryVersion.Class <- directoryVersion.Class
            normalizedDirectoryVersion.DirectoryVersionId <- directoryVersion.DirectoryVersionId
            normalizedDirectoryVersion.OwnerId <- directoryVersion.OwnerId
            normalizedDirectoryVersion.OrganizationId <- directoryVersion.OrganizationId
            normalizedDirectoryVersion.RepositoryId <- directoryVersion.RepositoryId
            normalizedDirectoryVersion.RelativePath <- directoryVersion.RelativePath
            normalizedDirectoryVersion.Sha256Hash <- directoryVersion.Sha256Hash
            normalizedDirectoryVersion.Blake3Hash <- directoryVersion.Blake3Hash
            normalizedDirectoryVersion.Directories <- directoryVersion.Directories
            normalizedDirectoryVersion.Files <- directoryVersion.Files
            normalizedDirectoryVersion.Size <- getDirectorySize directoryVersion.Files
            normalizedDirectoryVersion.CreatedAt <- directoryVersion.CreatedAt
            normalizedDirectoryVersion.HashesValidated <- directoryVersion.HashesValidated
            normalizedDirectoryVersion

    /// Computes directory hashes from child directory-version and file hashes.
    let computeDirectoryVersionHashesFromChildren (relativePath: RelativePath) (childDirectoryVersions: seq<DirectoryVersion>) (files: seq<FileVersion>) =
        let directoryEntries =
            childDirectoryVersions
            |> Seq.map (fun directoryVersion ->
                DirectoryVersionPreimageEntry.Directory
                    directoryVersion.RelativePath
                    directoryVersion.Size
                    directoryVersion.Blake3Hash
                    directoryVersion.Sha256Hash)

        let fileEntries =
            files
            |> Seq.map (fun fileVersion ->
                DirectoryVersionPreimageEntry.File fileVersion.RelativePath fileVersion.Size fileVersion.Blake3Hash fileVersion.Sha256Hash)

        let entries = Seq.append directoryEntries fileEntries |> Seq.toArray

        computeSha256ForDirectoryEntries relativePath entries, computeBlake3ForDirectory relativePath entries

    /// Validates directory version hashes with children before the operation continues.
    let validateDirectoryVersionHashesWithChildren correlationId (directoryVersion: DirectoryVersion) (childDirectoryVersions: seq<DirectoryVersion>) =
        let mutable error: GraceError option = None
        let childDirectoryVersions = childDirectoryVersions |> Seq.toArray

        if hasMissingHash directoryVersion.Sha256Hash then
            error <- Some(directoryVersionHashError correlationId directoryVersion "must include DirectoryVersion.Sha256Hash before Save.")
        elif hasMissingHash directoryVersion.Blake3Hash then
            error <- Some(directoryVersionHashError correlationId directoryVersion "must include DirectoryVersion.Blake3Hash before Save.")
        else
            let mutable childIndex = 0

            while childIndex < childDirectoryVersions.Length && error.IsNone do
                let childDirectoryVersion = childDirectoryVersions[childIndex]

                if hasMissingHash childDirectoryVersion.Sha256Hash then
                    error <-
                        Some(
                            directoryVersionHashError
                                correlationId
                                directoryVersion
                                $"has child directory '{childDirectoryVersion.RelativePath}' without Sha256Hash."
                        )
                elif hasMissingHash childDirectoryVersion.Blake3Hash then
                    error <-
                        Some(
                            directoryVersionHashError
                                correlationId
                                directoryVersion
                                $"has child directory '{childDirectoryVersion.RelativePath}' without Blake3Hash."
                        )

                childIndex <- childIndex + 1

            let mutable fileIndex = 0

            while fileIndex < directoryVersion.Files.Count && error.IsNone do
                let fileVersion = directoryVersion.Files[fileIndex]

                if hasMissingHash fileVersion.Sha256Hash then
                    error <- Some(directoryVersionHashError correlationId directoryVersion $"has child file '{fileVersion.RelativePath}' without Sha256Hash.")
                elif hasMissingHash fileVersion.Blake3Hash then
                    error <- Some(directoryVersionHashError correlationId directoryVersion $"has child file '{fileVersion.RelativePath}' without Blake3Hash.")

                fileIndex <- fileIndex + 1

        if error.IsNone then
            let paths =
                seq {
                    for child in childDirectoryVersions do
                        yield child.RelativePath

                    for file in directoryVersion.Files do
                        yield file.RelativePath
                }

            error <-
                tryFindRepositoryPathCollision paths
                |> Option.map (directoryVersionHashError correlationId directoryVersion)

        match error with
        | Some error -> Error error
        | None ->
            /// Coordinates expected sha256 hash logic for the DirectoryVersion actor.
            let expectedSha256Hash, expectedBlake3Hash =
                computeDirectoryVersionHashesFromChildren directoryVersion.RelativePath childDirectoryVersions directoryVersion.Files

            if expectedSha256Hash <> directoryVersion.Sha256Hash then
                Error(
                    directoryVersionHashError
                        correlationId
                        directoryVersion
                        $"has mismatched Sha256Hash. Expected {expectedSha256Hash}; received {directoryVersion.Sha256Hash}."
                )
            elif expectedBlake3Hash <> directoryVersion.Blake3Hash then
                Error(
                    directoryVersionHashError
                        correlationId
                        directoryVersion
                        $"has mismatched Blake3Hash. Expected {expectedBlake3Hash}; received {directoryVersion.Blake3Hash}."
                )
            else
                Ok()

    /// Reads each child a new DirectoryVersion names, through `tryGetChild`, for save-boundary validation.
    ///
    /// `tryGetChild` returns None when the child's actor holds no state. An absent child and a condemned child (DeletedAt
    /// set) are both missing: the answer lists every one in `MissingDirectoryVersionIds`, so the CLI can rebuild them all
    /// before its single retry.
    let collectChildDirectoryVersionsForValidation
        (tryGetChild: DirectoryVersionId -> Task<DirectoryVersionDto option>)
        correlationId
        (directoryVersion: DirectoryVersion)
        =
        task {
            let childDirectoryVersions = ResizeArray<DirectoryVersion>()
            let missingChildDirectoryIds = ResizeArray<DirectoryVersionId>()

            for childDirectoryId in directoryVersion.Directories do
                match! tryGetChild childDirectoryId with
                | None -> missingChildDirectoryIds.Add childDirectoryId
                | Some childDirectoryDto when MissingDirectoryVersionChecks.isMissingOrCondemned childDirectoryDto ->
                    missingChildDirectoryIds.Add childDirectoryId
                | Some childDirectoryDto ->
                    let childDirectoryVersion = normalizeDirectoryVersionForSaveBoundary childDirectoryDto.DirectoryVersion

                    if
                        hasMissingHash childDirectoryVersion.Blake3Hash
                        && not (hasMissingHash childDirectoryVersion.Sha256Hash)
                    then
                        // The child came from an existing actor, so this local DTO can carry the persisted-child marker
                        // that lets parent saves tolerate immutable SHA-only legacy children without relaxing new creates.
                        childDirectoryVersion.HashesValidated <- true

                    childDirectoryVersions.Add childDirectoryVersion

            if missingChildDirectoryIds.Count = 0 then
                return Ok(childDirectoryVersions.ToArray())
            else
                let missingIdsText = String.Join(", ", missingChildDirectoryIds |> Seq.map (fun id -> $"'{id}'"))

                return
                    directoryVersionHashError correlationId directoryVersion $"references missing child DirectoryVersionIds {missingIdsText}."
                    |> MissingDirectoryVersions.addTo missingChildDirectoryIds
                    |> Error
        }

    /// Returns child directory versions for validation data from the DirectoryVersion actor state or related storage.
    let private getChildDirectoryVersionsForValidation repositoryId correlationId (directoryVersion: DirectoryVersion) =
        /// Reads one child's state, returning None when its actor holds none.
        let tryGetChild childDirectoryId =
            task {
                let childDirectoryActor = DirectoryVersion.CreateActorProxy childDirectoryId repositoryId correlationId
                let! exists = childDirectoryActor.Exists correlationId

                if not exists then
                    return None
                else
                    let! childDirectoryDto = childDirectoryActor.Get correlationId
                    return Some childDirectoryDto
            }

        collectChildDirectoryVersionsForValidation tryGetChild correlationId directoryVersion

    /// Coordinates manifest validation error logic for the DirectoryVersion actor.
    let private manifestValidationError correlationId (fileVersion: FileVersion) message =
        GraceError.Create $"FileManifest reference for '{fileVersion.RelativePath}' {message}" correlationId

    /// Validates manifest blocks before the operation continues.
    let private validateManifestBlocks correlationId (fileVersion: FileVersion) (manifest: FileManifest) =
        if isNull (box manifest.Blocks) || manifest.Blocks.Count = 0 then
            Error(manifestValidationError correlationId fileVersion "must include at least one ContentBlock before Save.")
        else
            let mutable expectedOffset = 0L
            let mutable index = 0
            let mutable error: GraceError option = None

            while index < manifest.Blocks.Count && error.IsNone do
                let block = manifest.Blocks[index]

                if isNull (box block) then
                    error <- Some(manifestValidationError correlationId fileVersion $"has a null ContentBlock at index {index}.")
                elif not (ContentAddress.isValidAddress block.Address) then
                    error <- Some(manifestValidationError correlationId fileVersion $"has an invalid ContentBlockAddress at index {index}.")
                elif block.Offset <> expectedOffset then
                    error <- Some(manifestValidationError correlationId fileVersion $"must have contiguous ContentBlock offsets before Save.")
                elif block.Size <= 0L then
                    error <- Some(manifestValidationError correlationId fileVersion $"has a non-positive ContentBlock size at index {index}.")
                else
                    expectedOffset <- expectedOffset + block.Size

                index <- index + 1

            match error with
            | Some error -> Error error
            | None when expectedOffset <> manifest.Size ->
                Error(manifestValidationError correlationId fileVersion "must have ContentBlocks that cover the full manifest size before Save.")
            | None -> Ok()

    /// Validates manifest backed file for save boundary before the operation continues.
    let validateManifestBackedFileForSaveBoundary correlationId (fileVersion: FileVersion) (manifest: FileManifest) =
        try
            if isNull (box manifest) then
                Error(manifestValidationError correlationId fileVersion "is required before Save.")
            elif String.IsNullOrWhiteSpace manifest.ManifestAddress then
                Error(manifestValidationError correlationId fileVersion "must be finalized before Save.")
            elif not (ContentAddress.isValidAddress manifest.ManifestAddress) then
                Error(manifestValidationError correlationId fileVersion "has an invalid ManifestAddress before Save.")
            elif String.IsNullOrWhiteSpace manifest.StoragePoolId then
                Error(manifestValidationError correlationId fileVersion "must include a StoragePoolId before Save.")
            elif String.IsNullOrWhiteSpace manifest.ChunkingSuiteId then
                Error(manifestValidationError correlationId fileVersion "must include a ChunkingSuiteId before Save.")
            elif not (ContentAddress.isValidAddress manifest.FileContentHash) then
                Error(manifestValidationError correlationId fileVersion "has an invalid FileContentHash before Save.")
            elif String.IsNullOrWhiteSpace fileVersion.Blake3Hash then
                Error(manifestValidationError correlationId fileVersion "must include FileVersion.Blake3Hash before Save.")
            elif fileVersion.Blake3Hash <> manifest.FileContentHash then
                Error(manifestValidationError correlationId fileVersion "must match FileVersion.Blake3Hash before Save.")
            elif manifest.Size <= 0L then
                Error(manifestValidationError correlationId fileVersion "must have a positive size before Save.")
            elif fileVersion.Size <> manifest.Size then
                Error(manifestValidationError correlationId fileVersion "must match the FileVersion size before Save.")
            else
                validateManifestBlocks correlationId fileVersion manifest
                |> Result.bind (fun () ->
                    let expectedAddress = ContentAddress.computeManifestAddressForManifest manifest

                    if expectedAddress <> manifest.ManifestAddress then
                        Error(
                            manifestValidationError
                                correlationId
                                fileVersion
                                "must have a finalized ManifestAddress that matches its reconstruction contract before Save."
                        )
                    else
                        Ok())
        with ex ->
            Error(GraceError.CreateWithException ex $"FileManifest reference for '{fileVersion.RelativePath}' is invalid before Save." correlationId)

    /// Wraps manifest reference for save boundary records exchanged by actor queries or projections.
    type ManifestReferenceForSaveBoundary = { Manifest: FileManifest; AuthorizedScope: RelativePath }

    /// Returns manifest references for save boundary data from the DirectoryVersion actor state or related storage.
    let getManifestReferencesForSaveBoundary (directoryVersion: DirectoryVersion) correlationId =
        let manifests = Dictionary<StoragePoolId * ManifestAddress * RelativePath, ManifestReferenceForSaveBoundary>()
        let mutable index = 0
        let mutable error: GraceError option = None

        while index < directoryVersion.Files.Count && error.IsNone do
            let fileVersion = directoryVersion.Files[index]
            let contentReference = normalizeContentReference fileVersion

            if contentReference.ReferenceType = FileContentReferenceType.FileManifest then
                match contentReference.Manifest with
                | None -> error <- Some(manifestValidationError correlationId fileVersion "is required before Save.")
                | Some manifest ->
                    match validateManifestBackedFileForSaveBoundary correlationId fileVersion manifest with
                    | Ok() ->
                        let manifestKey = manifest.StoragePoolId, manifest.ManifestAddress, fileVersion.RelativePath

                        if not (manifests.ContainsKey manifestKey) then
                            manifests.Add(manifestKey, { Manifest = manifest; AuthorizedScope = fileVersion.RelativePath })
                    | Error graceError -> error <- Some graceError

            index <- index + 1

        match error with
        | Some graceError -> Error graceError
        | None -> Ok(manifests.Values |> Seq.toList)

    let validateManifestReferencesForSaveBoundaryWithResolver
        (getScopedRangePresence:
            StoragePoolId -> RepositoryId -> RelativePath -> ManifestAddress -> ContentBlockAddress -> ContentBlockRangeQuery -> Task<ContentBlockRangePresence>)
        repositoryId
        correlationId
        (manifestReferences: ManifestReferenceForSaveBoundary seq)
        =
        task {
            let manifestReferenceArray = manifestReferences |> Seq.toArray
            let mutable manifestIndex = 0
            let mutable error: GraceError option = None

            while manifestIndex < manifestReferenceArray.Length && error.IsNone do
                let manifestReference = manifestReferenceArray[manifestIndex]
                let manifest = manifestReference.Manifest
                let mutable blockIndex = 0

                while blockIndex < manifest.Blocks.Count && error.IsNone do
                    let block = manifest.Blocks[blockIndex]
                    let query: ContentBlockRangeQuery = { OrdinalStart = 0; OrdinalCount = 1 }

                    let! presence =
                        getScopedRangePresence
                            manifest.StoragePoolId
                            repositoryId
                            manifestReference.AuthorizedScope
                            manifest.ManifestAddress
                            block.Address
                            query

                    if presence = ContentBlockRangePresence.Absent then
                        error <-
                            Some(
                                GraceError.Create
                                    $"FileManifest '{manifest.ManifestAddress}' references ContentBlock '{block.Address}' at manifest block index {blockIndex}, but no finalized scoped ContentBlock metadata range exists for repository '{repositoryId}' and authorized scope '{manifestReference.AuthorizedScope}' at content-block ordinal 0."
                                    correlationId
                            )

                    blockIndex <- blockIndex + 1

                manifestIndex <- manifestIndex + 1

            return
                match error with
                | Some graceError -> Error graceError
                | None -> Ok()
        }

    /// Validates manifest references for save boundary before the operation continues. Each manifest record is read once.
    let private validateManifestReferencesForSaveBoundary repositoryId correlationId manifestReferences =
        validateManifestReferencesForSaveBoundaryWithResolver
            (DedupeIndexActor.scopedRangePresenceResolver correlationId)
            repositoryId
            correlationId
            manifestReferences

    /// Reports whether physical deletion must wait or may clear the DirectoryVersion actor state.
    type PhysicalDeletionDisposition =
        | BlockedByIncomingRelationship
        | OutgoingRelationshipStillPresent
        /// A manifest's counter already holds its maximum unconfirmed removals; deletion stopped before releasing it
        /// and retries later.
        | WaitingForManifestCounterCapacity
        /// An admitted writer can still add an outgoing relationship after the walk passes it.
        | WaitingForAccounting
        /// This delivery handled as many positions as it may; the next delivery continues from where it stopped.
        | BatchLimitReached
        | ReadyToClear

    /// What one reclaim delivery decided, and the position its reminder's next delivery continues from.
    ///
    /// A DirectoryVersion with n files' manifests and child links has positions 0 to 2n - 1. Position i < n handles
    /// item i: removes its edge if present and confirms its manifest release or hands its child its reclaim. Position
    /// n + i verifies item i's edge is still gone. 2n means every edge was verified absent after the last was removed.
    type ReclaimOutcome = { Disposition: PhysicalDeletionDisposition; NextPosition: int }

    /// Reports whether the counter applied a manifest release or refused it because its pending list is full.
    type ManifestReleaseOutcome =
        | Released
        | CounterAtCapacity

    /// Supplies exact relationship and manifest-release effects to the restart-safe deletion loop.
    type PhysicalDeletionDependencies =
        {
            EnumerateIncoming: RepositoryId -> DirectoryVersionId -> CancellationToken -> Task<ExactRelationship array>
            Verify: ExactRelationship -> CancellationToken -> Task<ExactRelationshipPresence>
            EnsureAbsent: ExactRelationship -> CancellationToken -> Task<ExactRelationshipWriteOutcome>
            ReleaseManifest: DirectoryVersionManifestRelationship -> FileManifest -> EventMetadata -> CancellationToken -> Task<ManifestReleaseOutcome>
            /// Tells the counter the manifest edge is gone, so it can drop the release's pending entry.
            ConfirmManifestRelease: DirectoryVersionManifestRelationship -> EventMetadata -> CancellationToken -> Task
            /// The most positions one delivery handles, so the most edges it reads, removes or follows up; positive.
            BatchLimit: int
        }

    /// How many steps one reclaim delivery takes when `grace__reclaim__batch_size` is unset (see `ReclaimOutcome`).
    [<Literal>]
    let DefaultReclaimBatchSize = 100

    /// Parses `grace__reclaim__batch_size`: unset or blank uses the default; anything but a positive integer is an error.
    let parseReclaimBatchSize (configured: string) : Result<int, string> =
        if String.IsNullOrWhiteSpace configured then
            Ok DefaultReclaimBatchSize
        else
            match Int32.TryParse(configured.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture) with
            | true, value when value > 0 -> Ok value
            | _ -> Error $"Configuration '{Grace.Shared.Constants.EnvironmentVariables.GraceReclaimBatchSize}' must be a positive integer."

    /// Builds the counter operation id for releasing one exact DirectoryVersion-manifest relationship. The release and
    /// its confirmation use the same id.
    let manifestReleaseOperationId (relationship: DirectoryVersionManifestRelationship) =
        RepositoryContentCounterOperationId
            $"directory-version:{relationship.DirectoryVersionId:N}:{relationship.StoragePoolId}:{relationship.ManifestAddress}:remove"

    /// Caps each incoming page at one relationship for both retention and deletion.
    let private oneIncomingRelationshipBound =
        match ExactRelationshipReadBound.create 1 with
        | Ok bound -> bound
        | Error error -> invalidOp error

    /// Stop on the first relationship. Empty pages prove absence only when the partition is exhausted.
    let readIncomingRelationship (store: IExactRelationshipStore) repositoryId directoryVersionId (cancellationToken: CancellationToken) =
        task {
            let partition = ExactRelationshipPartition.IncomingDirectoryVersion(repositoryId, directoryVersionId)
            let tokens = HashSet<string>(StringComparer.Ordinal)
            let mutable token = None
            let mutable reading = true
            let mutable relationships = Array.empty

            while reading do
                cancellationToken.ThrowIfCancellationRequested()
                let! page = store.EnumerateAsync(partition, oneIncomingRelationshipBound, token, cancellationToken)
                relationships <- page.Relationships

                match page.ContinuationToken with
                | Some next when relationships.Length = 0 ->
                    if String.IsNullOrWhiteSpace next || not (tokens.Add next) then
                        invalidOp "Incoming relationship enumeration returned a blank or repeated continuation token."

                    token <- Some next
                | _ -> reading <- false

            return relationships
        }

    /// Builds the shared repository, storage-pool, and manifest actor key.
    let private manifestAccountingPrimaryKey (repositoryId: RepositoryId) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) =
        $"{repositoryId:N}|{storagePoolId}|{manifestAddress}"

    /// Reconstructs exact outgoing evidence from immutable DirectoryVersion actor state.
    let private outgoingPhysicalDeletionEvidence (directoryVersionDto: DirectoryVersionDto) correlationId =
        let directoryVersion = directoryVersionDto.DirectoryVersion

        let manifestEvidence =
            match getManifestReferencesForSaveBoundary directoryVersion correlationId with
            | Error graceError -> invalidOp graceError.Error
            | Ok manifestReferences ->
                manifestReferences
                |> Seq.map (fun manifestReference -> manifestReference.Manifest)
                |> Seq.distinctBy (fun manifest -> manifest.StoragePoolId, manifest.ManifestAddress)
                |> Seq.map (fun manifest ->
                    ExactRelationship.DirectoryVersionManifest
                        {
                            RepositoryId = directoryVersion.RepositoryId
                            StoragePoolId = manifest.StoragePoolId
                            ManifestAddress = manifest.ManifestAddress
                            DirectoryVersionId = directoryVersion.DirectoryVersionId
                        },
                    manifest)
                |> Seq.toArray

        let childEvidence =
            directoryVersion.Directories
            |> Seq.distinct
            |> Seq.map (fun childDirectoryVersionId ->
                ExactRelationship.ParentChild
                    {
                        RepositoryId = directoryVersion.RepositoryId
                        ParentDirectoryVersionId = directoryVersion.DirectoryVersionId
                        ChildDirectoryVersionId = childDirectoryVersionId
                    })
            |> Seq.toArray

        manifestEvidence, childEvidence

    /// Handles one delivery's positions of a reclaim walk, starting at `position` (see `ReclaimOutcome`): at most
    /// `BatchLimit` positions, so at most that many edge reads, removals, manifest releases, and confirmations and
    /// hand-offs together. The items are the DirectoryVersion's distinct manifests, then its distinct child links, an
    /// order fixed by its immutable state.
    ///
    /// Working through an item reads its edge. A present manifest edge is released, removed and confirmed; a present
    /// child link is removed and its child handed its reclaim. An absent edge still gets its confirmation or hand-off,
    /// which are idempotent: an interrupted delivery may have removed it and lost that step, and a child link accounting
    /// never wrote is still a child. A position outside the walk starts it over.
    ///
    /// A verifying read that finds an edge present again sends the walk back to that item and answers
    /// `OutgoingRelationshipStillPresent`; the walk then verifies every edge again. `afterChildEdgeRemoved` runs once a
    /// `ParentChild` edge is absent.
    let private reclaimPositionsWith
        (dependencies: PhysicalDeletionDependencies)
        (afterChildEdgeRemoved: ParentChildRelationship -> Task)
        (directoryVersionDto: DirectoryVersionDto)
        (metadata: EventMetadata)
        (position: int)
        (cancellationToken: CancellationToken)
        =
        task {
            let manifestEvidence, childEvidence = outgoingPhysicalDeletionEvidence directoryVersionDto metadata.CorrelationId

            let evidence =
                Array.append
                    (manifestEvidence
                     |> Array.map (fun (relationship, manifest) -> relationship, Some manifest))
                    (childEvidence |> Array.map (fun relationship -> relationship, None))

            let itemCount = evidence.Length
            let walkEnd = 2 * itemCount
            let start = if position < 0 || position > walkEnd then 0 else position

            let stop =
                if dependencies.BatchLimit >= walkEnd - start then
                    walkEnd
                else
                    start + dependencies.BatchLimit

            /// What follows an item's removal: the counter's confirmation, or the child's reclaim hand-off.
            let followUp relationship =
                match relationship with
                | ExactRelationship.DirectoryVersionManifest manifestRelationship ->
                    dependencies.ConfirmManifestRelease manifestRelationship metadata cancellationToken
                | ExactRelationship.ParentChild parentChild -> afterChildEdgeRemoved parentChild
                | _ -> invalidOp "DirectoryVersion physical deletion expected manifest or child evidence."

            let mutable current = start
            let mutable outcome = None

            while current < stop && outcome.IsNone do
                cancellationToken.ThrowIfCancellationRequested()

                if current < itemCount then
                    let relationship, manifest = evidence[current]

                    match! dependencies.Verify relationship cancellationToken with
                    | ExactRelationshipPresence.Absent -> do! followUp relationship
                    | ExactRelationshipPresence.Present ->
                        match relationship, manifest with
                        | ExactRelationship.DirectoryVersionManifest manifestRelationship, Some manifest ->
                            match! dependencies.ReleaseManifest manifestRelationship manifest metadata cancellationToken with
                            | CounterAtCapacity -> outcome <- Some { Disposition = WaitingForManifestCounterCapacity; NextPosition = current }
                            | Released ->
                                let! _ = dependencies.EnsureAbsent relationship cancellationToken
                                do! followUp relationship
                        | ExactRelationship.ParentChild _, None ->
                            let! _ = dependencies.EnsureAbsent relationship cancellationToken
                            do! followUp relationship
                        | _ -> invalidOp "DirectoryVersion physical deletion expected manifest or child evidence."
                else
                    let item = current - itemCount
                    let relationship, _ = evidence[item]

                    match! dependencies.Verify relationship cancellationToken with
                    | ExactRelationshipPresence.Absent -> ()
                    | ExactRelationshipPresence.Present -> outcome <- Some { Disposition = OutgoingRelationshipStillPresent; NextPosition = item }

                if outcome.IsNone then
                    current <- current + 1

            match outcome with
            | Some outcome -> return outcome
            | None when current >= walkEnd -> return { Disposition = ReadyToClear; NextPosition = walkEnd }
            | None -> return { Disposition = BatchLimitReached; NextPosition = current }
        }

    /// Converges physical deletion from current exact evidence in one call, without recording deletion progress: it walks
    /// every position from the start, `BatchLimit` at a time, and answers the first disposition that isn't
    /// `BatchLimitReached`.
    let private convergePhysicalDeletionAfter
        (stopAccounting: unit -> Task<bool>)
        (dependencies: PhysicalDeletionDependencies)
        (directoryVersionDto: DirectoryVersionDto)
        (metadata: EventMetadata)
        cancellationToken
        =
        task {
            let directoryVersion = directoryVersionDto.DirectoryVersion

            let! incoming = dependencies.EnumerateIncoming directoryVersion.RepositoryId directoryVersion.DirectoryVersionId cancellationToken

            if incoming.Length > 0 then
                return BlockedByIncomingRelationship
            else
                let! ready = stopAccounting ()
                let mutable outcome = { Disposition = (if ready then BatchLimitReached else WaitingForAccounting); NextPosition = 0 }

                while outcome.Disposition = BatchLimitReached do
                    let! next =
                        reclaimPositionsWith dependencies (fun _ -> Task.CompletedTask) directoryVersionDto metadata outcome.NextPosition cancellationToken

                    outcome <- next

                return outcome.Disposition
        }

    /// Runs the walk in isolation when the caller has already stopped outgoing accounting.
    let convergePhysicalDeletionWith dependencies directoryVersionDto metadata cancellationToken =
        convergePhysicalDeletionAfter (fun () -> Task.FromResult true) dependencies directoryVersionDto metadata cancellationToken

    /// Reclaims a DirectoryVersion with no recorded incoming relationships, one delivery of its reminder at a time from
    /// `position`, the position the reminder saved. Background accounting can still be recording a new Reference or
    /// parent when this check runs. Once `condemn` commits, later deliveries skip the check and subsequent Reference
    /// and Save validation rejects the directory. Reclaim then releases each manifest, removes each child edge and calls
    /// `scheduleChildReclaim` for that child, and verifies every outgoing edge is gone (see `reclaimPositionsWith`).
    /// Still reachable, it answers `BlockedByIncomingRelationship` and changes nothing.
    let reclaimWith
        (dependencies: PhysicalDeletionDependencies)
        (hasOutstandingAccounting: bool)
        (condemn: unit -> Task)
        (scheduleChildReclaim: ParentChildRelationship -> Task)
        (directoryVersionDto: DirectoryVersionDto)
        (metadata: EventMetadata)
        (position: int)
        cancellationToken
        =
        task {
            let directoryVersion = directoryVersionDto.DirectoryVersion
            let condemned = directoryVersionDto.DeletedAt.IsSome

            let! incoming =
                if condemned then
                    Task.FromResult Array.empty
                else
                    dependencies.EnumerateIncoming directoryVersion.RepositoryId directoryVersion.DirectoryVersionId cancellationToken

            if incoming.Length > 0 then
                return { Disposition = BlockedByIncomingRelationship; NextPosition = position }
            else
                if not condemned then
                    do! condemn ()

                if hasOutstandingAccounting then
                    return { Disposition = WaitingForAccounting; NextPosition = position }
                else
                    return! reclaimPositionsWith dependencies scheduleChildReclaim directoryVersionDto metadata position cancellationToken
        }

    /// Converts a retained physical-deletion disposition into a retryable actor error.
    let physicalDeletionError disposition correlationId =
        let message =
            match disposition with
            | BlockedByIncomingRelationship -> "DirectoryVersion physical deletion is blocked by a current incoming relationship."
            | WaitingForAccounting -> "DirectoryVersion physical deletion is waiting for outgoing accounting writes."
            | OutgoingRelationshipStillPresent -> "DirectoryVersion physical deletion retained state because outgoing exact evidence is still present."
            | WaitingForManifestCounterCapacity ->
                "DirectoryVersion physical deletion is waiting for a manifest counter to confirm earlier removals; retry later."
            | BatchLimitReached -> "DirectoryVersion reclaim reached its limit of files and child links for one delivery; it continues on its next delivery."
            | ReadyToClear -> invalidArg (nameof disposition) "Ready-to-clear physical deletion is not an error."

        (GraceError.Create message correlationId).enhance("IsRetryable", "true")

    /// The retryable error a reclaim delivery answers when it hasn't finished, carrying the position its reminder's next
    /// delivery continues from.
    let reclaimError (outcome: ReclaimOutcome) correlationId =
        (physicalDeletionError outcome.Disposition correlationId).enhance(Reminder.ReclaimPositionProperty, string outcome.NextPosition)

    /// Derives a stable reminder id from a seed, so scheduling the same reclaim twice addresses one reminder.
    let private deterministicReminderId (seed: string) =
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed))
        let guidBytes = hash[0..15]
        guidBytes[7] <- (guidBytes[7] &&& 0x0Fuy) ||| 0x50uy
        guidBytes[8] <- (guidBytes[8] &&& 0x3Fuy) ||| 0x80uy
        ReminderId(guidBytes)

    /// The reminder id for reclaiming a deleted Reference's root: one per Reference and root.
    let rootReclaimReminderId (repositoryId: RepositoryId) (referenceId: ReferenceId) (rootDirectoryVersionId: DirectoryVersionId) =
        deterministicReminderId $"grace.directory-version-reclaim.root.v1|{repositoryId:N}|{referenceId:N}|{rootDirectoryVersionId:N}"

    /// The reminder id for reclaiming a child once its parent's edge is gone: one per parent and child.
    let childReclaimReminderId (relationship: ParentChildRelationship) =
        deterministicReminderId
            $"grace.directory-version-reclaim.child.v1|{relationship.RepositoryId:N}|{relationship.ParentDirectoryVersionId:N}|{relationship.ChildDirectoryVersionId:N}"

    /// Schedules a DirectoryVersion's physical-deletion reminder, due now, under a stable id. A reminder already
    /// stored under that id is kept, so a retried hand-off schedules nothing new.
    let scheduleReclaimAsync
        (reminderId: ReminderId)
        (directoryVersionId: DirectoryVersionId)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        (deleteReason: DeleteReason)
        (correlationId: CorrelationId)
        =
        task {
            let directoryVersionGrainId = (DirectoryVersion.CreateActorProxy directoryVersionId repositoryId correlationId).GetGrainId()

            let reminder =
                ReminderDto.CreateWithId
                    reminderId
                    ActorName.DirectoryVersion
                    $"{directoryVersionGrainId}"
                    ownerId
                    organizationId
                    repositoryId
                    ReminderTypes.PhysicalDeletion
                    (getCurrentInstant ())
                    (ReminderState.DirectoryVersionPhysicalDeletion { DeleteReason = deleteReason; CorrelationId = correlationId; ReclaimPosition = 0 })
                    correlationId

            let reminderActor = Reminder.CreateActorProxy reminderId correlationId
            let! _ = reminderActor.GetOrAdd reminder correlationId
            ()
        }
        :> Task

    /// The reclaim reminder that replaces `stored`: `requested`, created just after `stored` when the requester's clock
    /// reads the same or an earlier instant. ReminderDto equality covers `CreatedAt`, and storage and grain calls keep
    /// an Instant to the nanosecond, so the replacement never equals the reminder stored when it was chosen.
    let reclaimReplacement (stored: ReminderDto) (requested: ReminderDto) =
        if
            stored.ReminderId = requested.ReminderId
            && requested.CreatedAt <= stored.CreatedAt
        then
            { requested with CreatedAt = stored.CreatedAt.Plus Duration.Epsilon }
        else
            requested

    /// Requests a DirectoryVersion's reclaim again, due now, after an incoming edge it may already have seen is gone.
    /// A delivery whose DirectoryVersion saw that edge answers Ok, and the reminder service then deletes its reminder
    /// only while it is still the one delivered. So this reads the stored reminder and saves a replacement that differs
    /// from it, through `reminderActor`, which may first finish a delivery of the stored one: that delivery then keeps
    /// the replacement. Use it only after the edge is gone; a hand-off that must not move a stored reminder uses
    /// `scheduleReclaimAsync`.
    let replaceReclaimWithAsync
        (reminderActor: IReminderActor)
        (directoryVersionActorId: string)
        (reminderId: ReminderId)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        (deleteReason: DeleteReason)
        (correlationId: CorrelationId)
        =
        task {
            let! stored = reminderActor.Get correlationId

            let requested =
                ReminderDto.CreateWithId
                    reminderId
                    ActorName.DirectoryVersion
                    directoryVersionActorId
                    ownerId
                    organizationId
                    repositoryId
                    ReminderTypes.PhysicalDeletion
                    (getCurrentInstant ())
                    (ReminderState.DirectoryVersionPhysicalDeletion { DeleteReason = deleteReason; CorrelationId = correlationId; ReclaimPosition = 0 })
                    correlationId

            do! reminderActor.Create (reclaimReplacement stored requested) correlationId
        }
        :> Task

    /// Requests a DirectoryVersion's reclaim again under its stable id; see `replaceReclaimWithAsync`.
    let replaceReclaimAsync
        (reminderId: ReminderId)
        (directoryVersionId: DirectoryVersionId)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        (deleteReason: DeleteReason)
        (correlationId: CorrelationId)
        =
        let directoryVersionGrainId = (DirectoryVersion.CreateActorProxy directoryVersionId repositoryId correlationId).GetGrainId()

        replaceReclaimWithAsync
            (Reminder.CreateActorProxy reminderId correlationId)
            $"{directoryVersionGrainId}"
            reminderId
            ownerId
            organizationId
            repositoryId
            deleteReason
            correlationId

    /// Implements the Orleans grain for directory version actor.
    type DirectoryVersionActor
        (
            [<PersistentState(StateName.DirectoryVersion, Constants.GraceActorStorage)>] state: IPersistentState<List<DirectoryVersionEvent>>,
            exactRelationships: IExactRelationshipStore
        ) =
        inherit Grain()

        static let actorName = ActorName.DirectoryVersion

        let log = loggerFactory.CreateLogger("DirectoryVersion.Actor")

        let mutable directoryVersionDto = DirectoryVersionDto.Default

        /// What this activation knows about storage after its last state write. A failed write leaves it `Unknown`
        /// until a later turn resolves it.
        let mutable stateWrite = StateWriteOutcome.Known

        /// Gets the name of the blob file that holds the cached recursive directory version list.
        let getRecursiveDirectoryVersionsCacheFileName (directoryVersionId: DirectoryVersionId) = $"{directoryVersionId}.msgpack"

        /// Gets the name of the blob file that holds the .zip file for the directory version.
        let getZipFileBlobName (directoryVersionId: DirectoryVersionId) = $"{GraceZipFilesFolderName}/{directoryVersionId}.zip"

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Releases one direct manifest contribution before removing its exact relationship evidence. The counter keeps
        /// the release pending until `ConfirmManifestRelease`, and answers `CounterAtCapacity` when its list is full.
        member private this.ReleaseManifestContribution
            (relationship: DirectoryVersionManifestRelationship, manifest: FileManifest, metadata: EventMetadata, cancellationToken: CancellationToken)
            =
            let grainFactory = this.GrainFactory

            task {
                cancellationToken.ThrowIfCancellationRequested()

                let counterActor =
                    grainFactory.GetGrain<IRepositoryContentCounterActor>(
                        manifestAccountingPrimaryKey relationship.RepositoryId relationship.StoragePoolId relationship.ManifestAddress
                    )

                let ranges () : ManifestContributionWorkflowRange array =
                    manifest.Blocks
                    |> Seq.distinctBy (fun block -> block.Address)
                    |> Seq.map (fun block -> { StoragePoolId = manifest.StoragePoolId; ContentBlockAddress = block.Address })
                    |> Seq.toArray

                match!
                    withFirstFanOutRecovery counterActor ranges metadata (fun () ->
                        counterActor.RemoveTrackedReference
                            (manifestReleaseOperationId relationship)
                            relationship.RepositoryId
                            relationship.StoragePoolId
                            relationship.ManifestAddress
                            metadata)
                with
                | Error graceError -> return invalidOp graceError.Error
                | Ok removal ->
                    match removal.ReturnValue with
                    | RepositoryContentCounterRemoval.AtCapacity _ -> return CounterAtCapacity
                    | RepositoryContentCounterRemoval.Removed decision ->
                        do! this.StartManifestReleaseWorkflow(relationship, manifest, decision, metadata)
                        return Released
            }

        /// Tells the manifest's counter that this DirectoryVersion's manifest edge is gone, so it drops the pending release.
        member private this.ConfirmManifestRelease(relationship: DirectoryVersionManifestRelationship, metadata: EventMetadata) =
            let grainFactory = this.GrainFactory

            task {
                let counterActor =
                    grainFactory.GetGrain<IRepositoryContentCounterActor>(
                        manifestAccountingPrimaryKey relationship.RepositoryId relationship.StoragePoolId relationship.ManifestAddress
                    )

                match! counterActor.CompleteRelationshipChange (manifestReleaseOperationId relationship) metadata with
                | Error graceError -> invalidOp graceError.Error
                | Ok _ -> ()
            }
            :> Task

        /// Starts the content-block release workflow when the counter's decision, applied or replayed, crossed 1 to 0.
        member private this.StartManifestReleaseWorkflow
            (relationship: DirectoryVersionManifestRelationship, manifest: FileManifest, decision: RepositoryContentCounterDecision, metadata: EventMetadata)
            =
            let grainFactory = this.GrainFactory

            task {
                let decrementRevision =
                    decision.Intents
                    |> List.tryPick (function
                        | RepositoryContentCounterIntent.DecrementManifestReferenceCount(repositoryId, storagePoolId, manifestAddress, counterRevision) when
                            repositoryId = relationship.RepositoryId
                            && storagePoolId = relationship.StoragePoolId
                            && manifestAddress = relationship.ManifestAddress
                            ->
                            Some counterRevision
                        | _ -> None)

                match decrementRevision with
                | None -> ()
                | Some counterRevision ->
                    let ranges =
                        manifest.Blocks
                        |> Seq.distinctBy (fun block -> block.Address)
                        |> Seq.map (fun block -> { StoragePoolId = manifest.StoragePoolId; ContentBlockAddress = block.Address })
                        |> Seq.toArray

                    let workflowActor =
                        grainFactory.GetGrain<IManifestContributionWorkflowActor>(
                            manifestAccountingPrimaryKey relationship.RepositoryId relationship.StoragePoolId relationship.ManifestAddress
                        )

                    let workflowOperationId =
                        ManifestContributionWorkflowOperationId
                            $"directory-version:{relationship.DirectoryVersionId:N}:{relationship.StoragePoolId}:{relationship.ManifestAddress}:release"

                    match!
                        workflowActor.Start
                            workflowOperationId
                            relationship.RepositoryId
                            relationship.StoragePoolId
                            relationship.ManifestAddress
                            ManifestContributionDirection.Decrement
                            ranges
                            counterRevision
                            metadata
                    with
                    | Ok _ -> ()
                    | Error graceError -> invalidOp graceError.Error
            }

        /// Supplies the exact relationship store and manifest counter to physical deletion.
        member private this.PhysicalDeletionDependencies() : PhysicalDeletionDependencies =
            {
                EnumerateIncoming = readIncomingRelationship exactRelationships
                Verify = fun relationship cancellationToken -> exactRelationships.VerifyAsync(relationship, cancellationToken)
                EnsureAbsent = fun relationship cancellationToken -> exactRelationships.EnsureAbsentAsync(relationship, cancellationToken)
                ReleaseManifest =
                    fun relationship manifest metadata cancellationToken ->
                        this.ReleaseManifestContribution(relationship, manifest, metadata, cancellationToken)
                ConfirmManifestRelease = fun relationship metadata _ -> this.ConfirmManifestRelease(relationship, metadata)
                BatchLimit = reclaimBatchSize
            }

        /// Both deletion paths stop new accounting before releasing the first outgoing relationship.
        member private this.Condemn(metadata: EventMetadata) =
            task {
                let condemned: DirectoryVersionEvent =
                    { Event = DirectoryVersionEventType.LogicalDeleted "Reclaimed: no retained Reference reaches it."; Metadata = metadata }

                // A failed write leaves this activation's state unresolved, so its next turn reads storage before
                // it releases anything or returns a snapshot for Reference or Save validation.
                match! this.ApplyEvent condemned with
                | Ok _ -> ()
                | Error graceError -> invalidOp graceError.Error
            }
            :> Task

        /// A read of an absent relationship cannot resolve a request that may still commit.
        member private this.HasOutstandingAccounting =
            state.State.Exists(fun entry ->
                match entry.Event with
                | AccountingGroup _ -> true
                | _ -> false)

        /// Direct deletion also waits for previously admitted writes.
        member private this.ConvergePhysicalDeletion(metadata: EventMetadata, cancellationToken: CancellationToken) =
            let stopAccounting () =
                task {
                    if directoryVersionDto.DeletedAt.IsNone then
                        do! this.Condemn metadata

                    return not this.HasOutstandingAccounting
                }

            convergePhysicalDeletionAfter stopAccounting (this.PhysicalDeletionDependencies()) directoryVersionDto metadata cancellationToken

        /// Defer the existing reminder at its current position while admitted accounting work is outstanding.
        member private this.Reclaim(metadata: EventMetadata, position: int, cancellationToken: CancellationToken) =
            let directoryVersion = directoryVersionDto.DirectoryVersion

            let scheduleChildReclaim (relationship: ParentChildRelationship) =
                scheduleReclaimAsync
                    (childReclaimReminderId relationship)
                    relationship.ChildDirectoryVersionId
                    directoryVersion.OwnerId
                    directoryVersion.OrganizationId
                    relationship.RepositoryId
                    $"Parent DirectoryVersion {relationship.ParentDirectoryVersionId} was reclaimed."
                    metadata.CorrelationId

            reclaimWith
                (this.PhysicalDeletionDependencies())
                this.HasOutstandingAccounting
                (fun () -> this.Condemn metadata)
                scheduleChildReclaim
                directoryVersionDto
                metadata
                position
                cancellationToken

        /// Converts a retained physical-deletion disposition into a retryable actor error.
        member private this.PhysicalDeletionError(disposition, correlationId) = physicalDeletionError disposition correlationId

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            // Apply the events to build the current Dto.
            directoryVersionDto <-
                state.State
                |> Seq.fold
                    (fun directoryVersionDto directoryVersionEvent -> directoryVersionDto |> DirectoryVersionDto.UpdateDto directoryVersionEvent)
                    DirectoryVersionDto.Default

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            Task.CompletedTask

        interface IGraceReminderWithGuidKey with
            /// Schedules a Grace reminder.
            member this.ScheduleReminderAsync reminderType delay state correlationId =
                task {
                    let reminder =
                        ReminderDto.Create
                            actorName
                            $"{this.IdentityString}"
                            directoryVersionDto.DirectoryVersion.OwnerId
                            directoryVersionDto.DirectoryVersion.OrganizationId
                            directoryVersionDto.DirectoryVersion.RepositoryId
                            reminderType
                            (getFutureInstant delay)
                            state
                            correlationId

                    do! createReminder reminder
                }
                :> Task

            /// Receives a Grace reminder.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                task {
                    do! this.EnsureStateResolvedAsync()

                    match reminder.ReminderType, reminder.State with
                    | ReminderTypes.DeleteCachedState, ReminderState.DirectoryVersionDeleteCachedState reminderState ->
                        // Reclaim can clear the DTO before delivery. Use the same identities that routed the reminder.
                        let repositoryId = reminder.RepositoryId
                        let directoryVersionId = this.GetPrimaryKey()

                        let repositoryActorProxy = Repository.CreateActorProxy repositoryId reminderState.CorrelationId

                        let! repositoryDto = repositoryActorProxy.Get reminderState.CorrelationId

                        if
                            repositoryId = Guid.Empty
                            || directoryVersionId = Guid.Empty
                            || repositoryDto.RepositoryId <> repositoryId
                        then
                            invalidOp "Cannot resolve the repository and directory version for recursive cache cleanup."

                        // Delete the recursive directory version cache for this actor.
                        let! directoryVersionBlobClient =
                            getAzureBlobClient repositoryDto (getRecursiveDirectoryVersionsCacheFileName directoryVersionId) reminderState.CorrelationId

                        let! deleted = directoryVersionBlobClient.DeleteIfExistsAsync()

                        if deleted.HasValue && deleted.Value then
                            log.LogInformation(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Deleted cached state for directory version; RepositoryId: {RepositoryId}; DirectoryVersionId: {DirectoryVersionId}; deleteReason: {deleteReason}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                reminderState.CorrelationId,
                                repositoryId,
                                directoryVersionId,
                                reminderState.DeleteReason
                            )
                        else
                            log.LogWarning(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Failed to delete cached state for directory version (it may have already been deleted); RepositoryId: {RepositoryId}; DirectoryVersionId: {DirectoryVersionId}; deleteReason: {deleteReason}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                reminderState.CorrelationId,
                                repositoryId,
                                directoryVersionId,
                                reminderState.DeleteReason
                            )

                        return Ok()
                    | ReminderTypes.DeleteZipFile, ReminderState.DirectoryVersionDeleteZipFile reminderState ->
                        // Reclaim can clear the DTO before delivery. Use the same identities that routed the reminder.
                        let repositoryId = reminder.RepositoryId
                        let directoryVersionId = this.GetPrimaryKey()

                        let repositoryActorProxy = Repository.CreateActorProxy repositoryId reminderState.CorrelationId

                        let! repositoryDto = repositoryActorProxy.Get reminderState.CorrelationId

                        if
                            repositoryId = Guid.Empty
                            || directoryVersionId = Guid.Empty
                            || repositoryDto.RepositoryId <> repositoryId
                        then
                            invalidOp "Cannot resolve the repository and directory version for ZIP cleanup."

                        let blobName = getZipFileBlobName directoryVersionId
                        let! zipFileBlobClient = getAzureBlobClient repositoryDto blobName reminderState.CorrelationId

                        let! deleted = zipFileBlobClient.DeleteIfExistsAsync()

                        if deleted.HasValue && deleted.Value then
                            log.LogInformation(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Deleted cache for directory version; RepositoryId: {RepositoryId}; DirectoryVersionId: {DirectoryVersionId}; deleteReason: {deleteReason}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                reminderState.CorrelationId,
                                repositoryId,
                                directoryVersionId,
                                reminderState.DeleteReason
                            )
                        else
                            log.LogWarning(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Failed to delete cache for directory version (it may have already been deleted); RepositoryId: {RepositoryId}; DirectoryVersionId: {DirectoryVersionId}; deleteReason: {deleteReason}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                reminderState.CorrelationId,
                                repositoryId,
                                directoryVersionId,
                                reminderState.DeleteReason
                            )

                        return Ok()
                    | ReminderTypes.PhysicalDeletion, ReminderState.DirectoryVersionPhysicalDeletion reminderState when stateWrite <> StateWriteOutcome.Known ->
                        // An unconfirmed condemn cannot authorize releasing any outgoing relationships.
                        return
                            Error(
                                (GraceError.Create "DirectoryVersion state is still being confirmed after a failed write; retry." reminderState.CorrelationId)
                                    .enhance("IsRetryable", "true")
                            )
                    | ReminderTypes.PhysicalDeletion, ReminderState.DirectoryVersionPhysicalDeletion reminderState ->
                        let metadata = EventMetadata.New reminderState.CorrelationId "DirectoryVersionPhysicalDeletionReminder"

                        if directoryVersionDto.DirectoryVersion.CreatedAt = DirectoryVersion.Default.CreatedAt then
                            // Nothing is stored for this DirectoryVersion: an earlier reminder already deleted it, so
                            // this one is complete. Converging again would query with an empty RepositoryId and fail
                            // on every delivery, leaving the reminder due forever.
                            log.LogInformation(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Physical-deletion reminder {ReminderId} found the directory version already deleted; Actor: {ActorId}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                reminderState.CorrelationId,
                                reminder.ReminderId,
                                reminder.ActorId
                            )

                            return Ok()
                        else
                            let! outcome = this.Reclaim(metadata, reminderState.ReclaimPosition, CancellationToken.None)

                            match outcome.Disposition with
                            | BlockedByIncomingRelationship ->
                                // A retained Reference still reaches this DirectoryVersion, so this reminder is done.
                                // Whichever deletion makes it unreachable schedules the next one.
                                log.LogInformation(
                                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Kept directory version that a retained Reference still reaches; RepositoryId: {RepositoryId}; DirectoryVersionId: {DirectoryVersionId}.",
                                    getCurrentInstantExtended (),
                                    getMachineName,
                                    reminderState.CorrelationId,
                                    directoryVersionDto.DirectoryVersion.RepositoryId,
                                    directoryVersionDto.DirectoryVersion.DirectoryVersionId
                                )

                                return Ok()
                            | ReadyToClear ->
                                do! state.ClearStateAsync()

                                log.LogInformation(
                                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Deleted state for directory version; RepositoryId: {RepositoryId}; DirectoryVersionId: {DirectoryVersionId}; deleteReason: {deleteReason}.",
                                    getCurrentInstantExtended (),
                                    getMachineName,
                                    reminderState.CorrelationId,
                                    directoryVersionDto.DirectoryVersion.RepositoryId,
                                    directoryVersionDto.DirectoryVersion.DirectoryVersionId,
                                    reminderState.DeleteReason
                                )

                                // This activation now reflects the deleted state, so a later reminder here completes too.
                                directoryVersionDto <- DirectoryVersionDto.Default
                                this.DeactivateActorOnIdle()
                                return Ok()
                            | disposition ->
                                // Every other disposition, a full manifest counter included, is a retryable wait. This
                                // grain calls no other reminder from its turn: the delivering reminder itself defers its
                                // next attempt once this answer reaches it, so a reminder that is waiting on this grain
                                // can never also be waited on by it.
                                return Error(reclaimError { outcome with Disposition = disposition } reminderState.CorrelationId)
                    | reminderType, state ->
                        return
                            Error(
                                (GraceError.Create
                                    $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminderType} with state {getDiscriminatedUnionCaseName state}."
                                    reminder.CorrelationId)
                                    .enhance("IsRetryable", "false")
                            )
                }

        /// Rebuilds the snapshot from the winning events. Until a read confirms them, keep the tentative
        /// snapshot for validation and defer reclaim and further writes.
        member private this.EnsureStateResolvedAsync() : Task =
            task {
                if stateWrite <> StateWriteOutcome.Known then
                    let! knowledge = StateWriteOutcome.resolveAsync state stateWrite

                    stateWrite <- knowledge

                    directoryVersionDto <-
                        state.State
                        |> Seq.fold
                            (fun directoryVersionDto directoryVersionEvent -> directoryVersionDto |> DirectoryVersionDto.UpdateDto directoryVersionEvent)
                            DirectoryVersionDto.Default
            }

        /// Applies one persisted DirectoryVersion event to this activation's in-memory state.
        member private this.ApplyEvent directoryVersionEvent =
            task {
                try
                    // A write waits until storage is known to hold this activation's state and its ETag is current.
                    if stateWrite <> StateWriteOutcome.Known then
                        invalidOp "DirectoryVersion state is still being confirmed after a failed write; retry."

                    // Add the event to the list of events, and save it to actor state.
                    state.State.Add(directoryVersionEvent)
                    stateWrite <- StateWriteOutcome.Unknown
                    // Keep provider diagnostics in the actor log, separate from the public error.
                    let report (diagnostic: DirectoryVersionWrite.Diagnostic) =
                        log.LogWarning(
                            "Cosmos DB rejected a DirectoryVersion write. CorrelationId {CorrelationId}, status {StatusCode}, substatus {SubStatusCode}, activity {ActivityId}, request charge {RequestCharge}.",
                            directoryVersionEvent.Metadata.CorrelationId,
                            int diagnostic.Status,
                            diagnostic.SubStatus,
                            Option.toNullable diagnostic.ActivityId,
                            diagnostic.RequestCharge
                        )

                    let hasGroups = this.HasOutstandingAccounting

                    try
                        if hasGroups then
                            do! DirectoryVersionWrite.writeWithDiagnostics report (fun () -> state.WriteStateAsync())
                        else
                            do! DirectoryVersionWrite.write directoryVersionEvent.Event report (fun () -> state.WriteStateAsync())
                    with ex when hasGroups && DirectoryVersionWrite.isDefiniteSizeRejection ex ->
                        // A rejected append must not prevent the group from finishing and freeing space.
                        state.State.RemoveAt(state.State.Count - 1)
                        stateWrite <- StateWriteOutcome.Known
                        raise ex

                    stateWrite <- StateWriteOutcome.Known

                    // Update the Dto with the event.
                    directoryVersionDto <- directoryVersionDto |> DirectoryVersionDto.UpdateDto directoryVersionEvent

                    // Publish the event to the rest of the world. A Created message carries IDs instead of the complete DirectoryVersion.
                    let graceEvent = GraceEvent.DirectoryVersionEvent(DirectoryVersionNotification.FromEvent directoryVersionEvent)
                    do! publishGraceEvent graceEvent directoryVersionEvent.Metadata

                    let returnValue = GraceReturnValue.Create "Directory version command succeeded." directoryVersionEvent.Metadata.CorrelationId

                    returnValue
                        .enhance(nameof RepositoryId, directoryVersionDto.DirectoryVersion.RepositoryId)
                        .enhance(nameof DirectoryVersionId, directoryVersionDto.DirectoryVersion.DirectoryVersionId)
                        .enhance(nameof Sha256Hash, directoryVersionDto.DirectoryVersion.Sha256Hash)
                        .enhance(nameof DirectoryVersionEventType, getDiscriminatedUnionFullName directoryVersionEvent.Event)
                    |> ignore

                    return Ok returnValue
                with ex ->
                    return Error(DirectoryVersionWrite.error directoryVersionDto.DirectoryVersion directoryVersionEvent ex)
            }

        /// Group changes share the parent's ETag with LogicalDeleted. Never publish these temporary records.
        member private this.SaveAccountingGroups() =
            task {
                stateWrite <- StateWriteOutcome.Unknown
                do! state.WriteStateAsync()
                stateWrite <- StateWriteOutcome.Known
            }

        interface IDirectoryVersionActor with
            /// A fresh id identifies one admission, even for two deliveries of the same Reference.
            member this.BeginAccountingGroup repositoryId keys correlationId =
                task {
                    do! this.EnsureStateResolvedAsync()
                    let parent = directoryVersionDto.DirectoryVersion

                    let belongsToParent key =
                        match ExactRelationshipKey.tryParse key with
                        | Ok(ExactRelationship.ParentChild child) ->
                            child.RepositoryId = repositoryId
                            && child.ParentDirectoryVersionId = parent.DirectoryVersionId
                        | Ok(ExactRelationship.DirectoryVersionManifest manifest) ->
                            manifest.RepositoryId = repositoryId
                            && manifest.DirectoryVersionId = parent.DirectoryVersionId
                        | _ -> false

                    if stateWrite <> StateWriteOutcome.Known then
                        invalidOp "DirectoryVersion state is uncertain."

                    if
                        parent.DirectoryVersionId = DirectoryVersionId.Empty
                        || parent.RepositoryId <> repositoryId
                        || directoryVersionDto.DeletedAt.IsSome
                    then
                        return None
                    else
                        if keys.Length < 1 || keys.Length > 100 || not (Array.forall belongsToParent keys) then
                            invalidArg (nameof keys) "Expected 1 to 100 outgoing relationships for this DirectoryVersion."

                        let id = Guid.NewGuid()
                        let mutable count = keys.Length
                        let mutable saved = false

                        while not saved do
                            let group = AccountingGroup(id, keys[.. count - 1])
                            state.State.Add { Event = group; Metadata = EventMetadata.New correlationId "DirectoryVersionActor" }

                            try
                                do! DirectoryVersionWrite.write group ignore (fun () -> this.SaveAccountingGroups() :> Task)
                                saved <- true
                            with ex when DirectoryVersionWrite.isDefiniteSizeRejection ex ->
                                // A definite 413 committed nothing, even when the last key cannot fit.
                                state.State.RemoveAt(state.State.Count - 1)
                                stateWrite <- StateWriteOutcome.Known

                                if count = 1 then
                                    raise ex

                                count <- count / 2

                        return Some(id, count)
                }

            /// Only the caller that observed every write finish can release its own admission.
            member this.CompleteAccountingGroup groupId =
                task {
                    do! this.EnsureStateResolvedAsync()

                    if stateWrite <> StateWriteOutcome.Known then
                        invalidOp "DirectoryVersion state is uncertain."

                    let removed =
                        state.State.RemoveAll(fun entry ->
                            match entry.Event with
                            | AccountingGroup(id, _) -> id = groupId
                            | _ -> false)

                    if removed > 0 then
                        do! this.SaveAccountingGroups()
                }

            /// Reports whether this DirectoryVersion actor has persisted state.
            member this.Exists correlationId =
                task {
                    do! this.EnsureStateResolvedAsync()

                    return
                        directoryVersionDto.DirectoryVersion.DirectoryVersionId
                        <> DirectoryVersion.Default.DirectoryVersionId
                }

            /// Removes or invalidates delete data from the DirectoryVersion actor state.
            member this.Delete correlationId =
                GraceResult.Error(GraceError.Create "Not implemented" correlationId)
                |> returnTask

            /// Returns the current DirectoryVersion actor state snapshot.
            member this.Get correlationId =
                task {
                    do! this.EnsureStateResolvedAsync()
                    return directoryVersionDto
                }

            /// Reports whether accounting may still write edges out of this DirectoryVersion. One grain turn answers for
            /// existence, Repository and DeletedAt together, because a DirectoryVersion cleared by reclaim has no DeletedAt.
            member this.AcceptsOutgoingEdges repositoryId correlationId =
                task {
                    do! this.EnsureStateResolvedAsync()

                    return
                        directoryVersionDto.DirectoryVersion.DirectoryVersionId
                        <> DirectoryVersion.Default.DirectoryVersionId
                        && directoryVersionDto.DirectoryVersion.RepositoryId = repositoryId
                        && directoryVersionDto.DeletedAt.IsNone
                }

            /// Returns this DirectoryVersion and every one below it, and raises when any of them can't be read. A child that
            /// doesn't exist isn't a failed read: the list leaves it out, and its parent still names it. Callers that need
            /// the whole tree check that with `validateRecursiveDirectoryVersionsComplete`.
            member this.GetRecursiveDirectoryVersions (forceRegenerate: bool) correlationId =
                task {
                    try
                        let directoryVersion = directoryVersionDto.DirectoryVersion
                        let repositoryActorProxy = Repository.CreateActorProxy directoryVersion.RepositoryId correlationId
                        let! repositoryDto = repositoryActorProxy.Get correlationId

                        // Get the blob client for the cached recursive directory versions file.
                        let! directoryVersionBlobClient =
                            getAzureBlobClient
                                repositoryDto
                                (getRecursiveDirectoryVersionsCacheFileName directoryVersionDto.DirectoryVersion.DirectoryVersionId)
                                correlationId

                        // Only a missing Blob at open permits regeneration. Once the stream opens, any read failure must reach the caller.
                        let cachedSubdirectoryVersions =
                            task {
                                let! download =
                                    task {
                                        if forceRegenerate then
                                            return None
                                        else
                                            try
                                                let! response = directoryVersionBlobClient.DownloadStreamingAsync()
                                                return Some response.Value
                                            with :? RequestFailedException as ex when ex.Status = 404 && ex.ErrorCode = BlobErrorCode.BlobNotFound.ToString() ->
                                                return None
                                    }

                                match download with
                                | None -> return None
                                | Some result ->
                                    use blobStream = result.Content

                                    let! directoryVersions =
                                        MessagePackSerializer.DeserializeAsync<DirectoryVersionDto array>(blobStream, messagePackSerializerOptions)

                                    return Some directoryVersions
                            }

                        // If they have already been generated, return them.
                        match! cachedSubdirectoryVersions with
                        | Some subdirectoryVersionDtos ->
                            log.LogTrace(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): Retrieved SubdirectoryVersions from cache.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                correlationId,
                                this.IdentityString
                            )

                            return Immutable subdirectoryVersionDtos
                        // If they haven't, generate them by calling each subdirectory in parallel.
                        | None ->
                            log.LogTrace(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): subdirectoryVersions will be generated. forceRegenerate: {forceRegenerate}",
                                getCurrentInstantExtended (),
                                getMachineName,
                                correlationId,
                                directoryVersionDto.DirectoryVersion.DirectoryVersionId,
                                forceRegenerate
                            )

                            let subdirectoryVersionDtos = ConcurrentDictionary<RelativePath, DirectoryVersionDto>()

                            log.LogTrace(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): Adding current directory version. RelativePath: {relativePath}",
                                getCurrentInstantExtended (),
                                getMachineName,
                                correlationId,
                                this.GetPrimaryKey(),
                                directoryVersionDto.DirectoryVersion.RelativePath
                            )

                            // First, add the current directory version to the dictionary.
                            subdirectoryVersionDtos.TryAdd(directoryVersionDto.DirectoryVersion.RelativePath, directoryVersionDto)
                            |> ignore

                            // The trace arguments serialize whole subtrees, so build them only when Trace is on.
                            let traceEnabled = log.IsEnabled LogLevel.Trace

                            // Then, get the subdirectory versions in parallel and add them to the dictionary.
                            do!
                                Parallel.ForEachAsync(
                                    directoryVersionDto.DirectoryVersion.Directories,
                                    Constants.NestedServerStorageParallelOptions,
                                    (fun subdirectoryVersionId ct ->
                                        ValueTask(
                                            task {
                                                try
                                                    let subdirectoryActor =
                                                        DirectoryVersion.CreateActorProxy
                                                            subdirectoryVersionId
                                                            directoryVersionDto.DirectoryVersion.RepositoryId
                                                            correlationId

                                                    // Get the contents of the subdirectory itself.
                                                    let! subdirectoryVersion = subdirectoryActor.Get correlationId

                                                    if traceEnabled then
                                                        log.LogTrace(
                                                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): subdirectoryVersionId: {subdirectoryVersionId}. RelativePath: {relativePath}\n{directoryVersion}",
                                                            getCurrentInstantExtended (),
                                                            getMachineName,
                                                            correlationId,
                                                            directoryVersionDto.DirectoryVersion.DirectoryVersionId,
                                                            subdirectoryVersionId,
                                                            subdirectoryVersion.DirectoryVersion.RelativePath,
                                                            serialize subdirectoryVersion
                                                        )

                                                    // Get the full recursive contents of the subdirectory. One that doesn't exist has none.
                                                    let! subdirectoryResult =
                                                        if subdirectoryVersion.DirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
                                                            Task.FromResult(Immutable Array.empty)
                                                        else
                                                            subdirectoryActor.GetRecursiveDirectoryVersions forceRegenerate correlationId

                                                    let subdirectoryContents = subdirectoryResult.Value

                                                    if traceEnabled then
                                                        log.LogTrace(
                                                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): subdirectoryVersionId: {subdirectoryVersionId}; Retrieved {count} subdirectory versions for RelativePath: {relativePath}\n{subdirectoryContents}",
                                                            getCurrentInstantExtended (),
                                                            getMachineName,
                                                            correlationId,
                                                            directoryVersionDto.DirectoryVersion.DirectoryVersionId,
                                                            subdirectoryVersionId,
                                                            subdirectoryContents.Length,
                                                            subdirectoryVersion.DirectoryVersion.RelativePath,
                                                            serialize subdirectoryContents
                                                        )

                                                    for directoryVersionDto in subdirectoryContents do
                                                        let directoryVersion = directoryVersionDto.DirectoryVersion

                                                        if traceEnabled then
                                                            log.LogTrace(
                                                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): subdirectoryVersionId: {subdirectoryVersionId}; Adding subdirectories. RelativePath: {relativePath}",
                                                                getCurrentInstantExtended (),
                                                                getMachineName,
                                                                correlationId,
                                                                directoryVersion.DirectoryVersionId,
                                                                subdirectoryVersionId,
                                                                directoryVersion.RelativePath
                                                            )

                                                        subdirectoryVersionDtos.AddOrUpdate(
                                                            directoryVersion.RelativePath,
                                                            directoryVersionDto,
                                                            (fun _ _ -> directoryVersionDto)
                                                        )
                                                        |> ignore
                                                with ex ->
                                                    log.LogError(
                                                        "{CurrentInstant}: Error in {methodName}; DirectoryId: {directoryId}; Exception: {exception}",
                                                        getCurrentInstantExtended (),
                                                        "GetRecursiveDirectoryVersions",
                                                        subdirectoryVersionId,
                                                        ExceptionResponse.Create ex
                                                    )

                                                    raise ex
                                            }
                                        ))
                                )

                            // Sort the subdirectory versions by their relative path.
                            let subdirectoryVersionsList =
                                subdirectoryVersionDtos.Values.OrderBy(fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.RelativePath).ToArray()

                            match validateRecursiveDirectoryVersionsComplete directoryVersion.DirectoryVersionId subdirectoryVersionsList correlationId with
                            | Error graceError ->
                                log.LogWarning(
                                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): Skipping recursive directory version cache write because traversal was incomplete. Error: {error}",
                                    getCurrentInstantExtended (),
                                    getMachineName,
                                    correlationId,
                                    this.GetPrimaryKey(),
                                    graceError
                                )
                            | Ok completeSubdirectoryVersionsList ->
                                // Save the recursive results to Azure Blob Storage only after completeness is known. The saved listing is only a
                                // cache, so a failure here is logged and the complete list is still returned. If only the Reminder fails, the
                                // listing stays: it is correct, but nothing deletes it until a forced regeneration schedules another Reminder.
                                try
                                    let repositoryActorProxy = Repository.CreateActorProxy directoryVersionDto.DirectoryVersion.RepositoryId correlationId

                                    let! repositoryDto = repositoryActorProxy.Get correlationId

                                    // Azure rejects the blob if a tag value holds characters such as @ or #, so no tag may hold a path.
                                    let tags = Dictionary<string, string>()
                                    tags.Add(nameof OwnerId, $"{repositoryDto.OwnerId}")
                                    tags.Add(nameof OrganizationId, $"{repositoryDto.OrganizationId}")
                                    tags.Add(nameof RepositoryId, $"{repositoryDto.RepositoryId}")
                                    tags.Add(nameof DirectoryVersionId, $"{directoryVersionDto.DirectoryVersion.DirectoryVersionId}")
                                    tags.Add(nameof Sha256Hash, $"{directoryVersionDto.DirectoryVersion.Sha256Hash}")
                                    tags.Add("RecursiveSize", $"{directoryVersionDto.RecursiveSize}")

                                    // Write the listing using MessagePack serialization for efficiency.
                                    let uploadOptions = BlobUploadOptions(Tags = tags, HttpHeaders = BlobHttpHeaders(ContentType = "application/msgpack"))

                                    let conditionsSummary =
                                        let conditionsProperty = typeof<BlobUploadOptions>.GetProperty("Conditions")

                                        if isNull conditionsProperty then
                                            "not supported"
                                        else
                                            let conditionsValue = conditionsProperty.GetValue(uploadOptions)

                                            if isNull conditionsValue then
                                                "null"
                                            else
                                                let conditionProperties = conditionsValue.GetType().GetProperties()

                                                conditionProperties
                                                |> Seq.map (fun propertyInfo ->
                                                    let value = propertyInfo.GetValue(conditionsValue)
                                                    $"{propertyInfo.Name}={value}")
                                                |> String.concat "; "

                                    log.LogDebug(
                                        "In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}); Blob write conditions: {conditionsSummary}.",
                                        this.GetPrimaryKey(),
                                        conditionsSummary
                                    )

                                    // Upload the listing whole. OpenWriteAsync stores an empty blob first, so a write that failed partway, or
                                    // one still running, would leave every later read of this listing nothing to deserialize.
                                    use listing =
                                        new MemoryStream(MessagePackSerializer.Serialize(completeSubdirectoryVersionsList, messagePackSerializerOptions))

                                    let! _ = directoryVersionBlobClient.UploadAsync(listing, uploadOptions)

                                    log.LogDebug(
                                        "In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}); Saving cached list of directory versions. RelativePath: {relativePath}.",
                                        this.GetPrimaryKey(),
                                        directoryVersionDto.DirectoryVersion.RelativePath
                                    )

                                    // Create a reminder to delete the cached state after the configured number of cache days.
                                    let deletionReminderState: PhysicalDeletionReminderState =
                                        {
                                            DeleteReason = getDiscriminatedUnionCaseName ReminderTypes.DeleteCachedState
                                            CorrelationId = correlationId
                                            ReclaimPosition = 0
                                        }

                                    do!
                                        (this :> IGraceReminderWithGuidKey).ScheduleReminderAsync
                                            ReminderTypes.DeleteCachedState
                                            (Duration.FromDays(float repositoryDto.DirectoryVersionCacheDays))
                                            (ReminderState.DirectoryVersionDeleteCachedState deletionReminderState)
                                            correlationId

                                    log.LogDebug(
                                        "In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}); Delete cached state reminder was set.",
                                        this.GetPrimaryKey()
                                    )
                                with ex ->
                                    log.LogError(
                                        ex,
                                        "In DirectoryVersionActor.GetRecursiveDirectoryVersions({id}): Failed to save the recursive listing or schedule its cleanup. CorrelationId: {correlationId}.",
                                        this.GetPrimaryKey(),
                                        correlationId
                                    )

                            return Immutable subdirectoryVersionsList
                    with ex ->
                        log.LogError(
                            "{CurrentInstant}: Error in {methodName}. Exception: {exception}",
                            getCurrentInstantExtended (),
                            "GetRecursiveDirectoryVersions",
                            ExceptionResponse.Create ex
                        )

                        // The log has the cause. Raise a plain exception because Orleans can't serialize every library's exceptions.
                        return invalidOp $"DirectoryVersion {this.GetPrimaryKey()} could not be read completely."
                }

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                /// Checks whether command validation succeeded before emitting the domain event.
                let isValid command (metadata: EventMetadata) =
                    task {
                        match command with
                        | DirectoryVersionCommand.Create(directoryVersion, repositoryDto) ->
                            if
                                state.State.Any(fun e ->
                                    match e.Event with
                                    | DirectoryVersionEventType.Created _ -> true
                                    | _ -> false)
                            then
                                return
                                    Error(
                                        GraceError.Create
                                            (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryAlreadyExists)
                                            metadata.CorrelationId
                                    )
                            else
                                match! getChildDirectoryVersionsForValidation repositoryDto.RepositoryId metadata.CorrelationId directoryVersion with
                                | Error graceError -> return Error graceError
                                | Ok childDirectoryVersions ->
                                    match validateDirectoryVersionHashesWithChildren metadata.CorrelationId directoryVersion childDirectoryVersions with
                                    | Error graceError -> return Error graceError
                                    | Ok() -> return Ok command

                        | _ ->
                            if directoryVersionDto.DirectoryVersion.CreatedAt = DirectoryVersion.Default.CreatedAt then
                                return Error(GraceError.Create (DirectoryVersionError.getErrorMessage DirectoryDoesNotExist) metadata.CorrelationId)
                            else
                                return Ok command
                    }

                /// Runs DirectoryVersion command decisions, applies emitted events, and persists the result.
                let processCommand (command: DirectoryVersionCommand) (metadata: EventMetadata) =
                    task {
                        try
                            let! event =
                                task {
                                    match command with
                                    | Create(directoryVersion, repositoryDto) ->
                                        match getManifestReferencesForSaveBoundary directoryVersion metadata.CorrelationId with
                                        | Error graceError -> return Error graceError
                                        | Ok manifests ->
                                            match! validateManifestReferencesForSaveBoundary repositoryDto.RepositoryId metadata.CorrelationId manifests with
                                            | Error graceError -> return Error graceError
                                            | Ok() ->

                                                // Determine which whole-file entries need validation using incremental validation logic.
                                                // Manifest-backed files are accepted only after their ContentBlock metadata ranges exist.
                                                let! mostRecentDirectoryVersion =
                                                    getMostRecentDirectoryVersionByRelativePath
                                                        repositoryDto.RepositoryId
                                                        directoryVersion.RelativePath
                                                        metadata.CorrelationId

                                                let filesToValidate =
                                                    match mostRecentDirectoryVersion with
                                                    | Some previousDirectoryVersion ->
                                                        getFilesToValidateForSaveBoundary directoryVersion.Files previousDirectoryVersion.Files
                                                    | None -> getFilesToValidateForSaveBoundary directoryVersion.Files (List<FileVersion>())

                                                log.LogDebug(
                                                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Starting SHA-256 validation for DirectoryVersion; DirectoryVersionId: {DirectoryVersionId}; RelativePath: {RelativePath}; FileCount: {FileCount}; FilesToValidate: {FilesToValidate}.",
                                                    getCurrentInstantExtended (),
                                                    getMachineName,
                                                    metadata.CorrelationId,
                                                    directoryVersion.DirectoryVersionId,
                                                    directoryVersion.RelativePath,
                                                    directoryVersion.Files.Count,
                                                    filesToValidate.Length
                                                )

                                                let validationResults = ConcurrentQueue<FileValidationResult>()

                                                // Validate files in parallel
                                                do!
                                                    Parallel.ForEachAsync(
                                                        filesToValidate,
                                                        Constants.ServerStorageParallelOptions,
                                                        (fun fileVersion ct ->
                                                            ValueTask(
                                                                task {
                                                                    let! result = validateFileSha256 repositoryDto fileVersion metadata.CorrelationId
                                                                    validationResults.Enqueue result
                                                                }
                                                            ))
                                                    )

                                                let validationResults = validationResults.ToArray()

                                                // Collect failures
                                                let failures =
                                                    validationResults
                                                    |> Array.filter (fun result ->
                                                        match result with
                                                        | Valid _ -> false
                                                        | _ -> true)
                                                    |> Array.toList

                                                let validCount =
                                                    validationResults
                                                    |> Array.filter (fun result ->
                                                        match result with
                                                        | Valid _ -> true
                                                        | _ -> false)
                                                    |> Array.length

                                                let totalElapsedMs =
                                                    validationResults
                                                    |> Array.sumBy (fun result ->
                                                        match result with
                                                        | Valid(_, _, _, ms) -> ms
                                                        | HashMismatch(_, _, _, _, _, ms) -> ms
                                                        | MissingInStorage(_, ms) -> ms
                                                        | ValidationError(_, _, ms) -> ms)

                                                // Log validation results
                                                for result in validationResults do
                                                    match result with
                                                    | Valid(fv, computedSha256Hash, computedBlake3Hash, elapsedMs) ->
                                                        log.LogDebug(
                                                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; file version hash validation passed; File: {RelativePath}; Sha256Hash: {Sha256Hash}; Blake3Hash: {Blake3Hash}; ElapsedMs: {ElapsedMs}.",
                                                            getCurrentInstantExtended (),
                                                            getMachineName,
                                                            metadata.CorrelationId,
                                                            fv.RelativePath,
                                                            computedSha256Hash,
                                                            computedBlake3Hash,
                                                            elapsedMs
                                                        )
                                                    | HashMismatch(fv, expectedSha256Hash, computedSha256Hash, expectedBlake3Hash, computedBlake3Hash, elapsedMs) ->
                                                        log.LogWarning(
                                                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; file version hash mismatch; File: {RelativePath}; ExpectedSha256Hash: {ExpectedSha256Hash}; ComputedSha256Hash: {ComputedSha256Hash}; ExpectedBlake3Hash: {ExpectedBlake3Hash}; ComputedBlake3Hash: {ComputedBlake3Hash}; ElapsedMs: {ElapsedMs}.",
                                                            getCurrentInstantExtended (),
                                                            getMachineName,
                                                            metadata.CorrelationId,
                                                            fv.RelativePath,
                                                            expectedSha256Hash,
                                                            computedSha256Hash,
                                                            expectedBlake3Hash,
                                                            computedBlake3Hash,
                                                            elapsedMs
                                                        )
                                                    | MissingInStorage(fv, elapsedMs) ->
                                                        log.LogWarning(
                                                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; File not found in object storage; File: {RelativePath}; ExpectedHash: {ExpectedHash}; ElapsedMs: {ElapsedMs}.",
                                                            getCurrentInstantExtended (),
                                                            getMachineName,
                                                            metadata.CorrelationId,
                                                            fv.RelativePath,
                                                            fv.Sha256Hash,
                                                            elapsedMs
                                                        )
                                                    | ValidationError(fv, errorMessage, elapsedMs) ->
                                                        log.LogError(
                                                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; SHA-256 validation error; File: {RelativePath}; Error: {ErrorMessage}; ElapsedMs: {ElapsedMs}.",
                                                            getCurrentInstantExtended (),
                                                            getMachineName,
                                                            metadata.CorrelationId,
                                                            fv.RelativePath,
                                                            errorMessage,
                                                            elapsedMs
                                                        )

                                                // Check if any validation failed
                                                if failures.Length > 0 then
                                                    // Build error message with details about failures
                                                    let errorDetails =
                                                        failures
                                                        |> List.map (fun failure ->
                                                            match failure with
                                                            | HashMismatch(fv, expectedSha256, computedSha256, expectedBlake3, computedBlake3, _) ->
                                                                $"File '{fv.RelativePath}': hash mismatch (expected SHA-256: {expectedSha256}, computed SHA-256: {computedSha256}, expected BLAKE3: {expectedBlake3}, computed BLAKE3: {computedBlake3})"
                                                            | MissingInStorage(fv, _) -> $"File '{fv.RelativePath}': not found in object storage"
                                                            | ValidationError(fv, msg, _) -> $"File '{fv.RelativePath}': validation error ({msg})"
                                                            | _ -> "Unknown error")
                                                        |> String.concat "; "

                                                    log.LogWarning(
                                                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; SHA-256 validation failed for DirectoryVersion; DirectoryVersionId: {DirectoryVersionId}; RelativePath: {RelativePath}; FailedCount: {FailedCount}; ValidCount: {ValidCount}; TotalElapsedMs: {TotalElapsedMs}.",
                                                        getCurrentInstantExtended (),
                                                        getMachineName,
                                                        metadata.CorrelationId,
                                                        directoryVersion.DirectoryVersionId,
                                                        directoryVersion.RelativePath,
                                                        failures.Length,
                                                        validCount,
                                                        totalElapsedMs
                                                    )

                                                    // Determine the appropriate error type
                                                    let hasHashMismatch =
                                                        failures
                                                        |> List.exists (fun f ->
                                                            match f with
                                                            | HashMismatch _ -> true
                                                            | _ -> false)

                                                    let hasMissing =
                                                        failures
                                                        |> List.exists (fun f ->
                                                            match f with
                                                            | MissingInStorage _ -> true
                                                            | _ -> false)

                                                    let errorMessage =
                                                        if hasMissing then
                                                            DirectoryVersionError.getErrorMessage DirectoryVersionError.FileNotFoundInObjectStorage
                                                            + " "
                                                            + errorDetails
                                                        elif hasHashMismatch then
                                                            DirectoryVersionError.getErrorMessage DirectoryVersionError.FileSha256HashDoesNotMatch
                                                            + " "
                                                            + errorDetails
                                                        else
                                                            $"File integrity check failed: {errorDetails}"

                                                    return Error(GraceError.Create errorMessage metadata.CorrelationId)
                                                else
                                                    log.LogInformation(
                                                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; SHA-256 validation succeeded for DirectoryVersion; DirectoryVersionId: {DirectoryVersionId}; RelativePath: {RelativePath}; ValidatedCount: {ValidatedCount}; TotalElapsedMs: {TotalElapsedMs}.",
                                                        getCurrentInstantExtended (),
                                                        getMachineName,
                                                        metadata.CorrelationId,
                                                        directoryVersion.DirectoryVersionId,
                                                        directoryVersion.RelativePath,
                                                        validCount,
                                                        totalElapsedMs
                                                    )

                                                    let newDirectoryVersion = DirectoryVersion()
                                                    newDirectoryVersion.Class <- directoryVersion.Class
                                                    newDirectoryVersion.DirectoryVersionId <- directoryVersion.DirectoryVersionId
                                                    newDirectoryVersion.OwnerId <- directoryVersion.OwnerId
                                                    newDirectoryVersion.OrganizationId <- directoryVersion.OrganizationId
                                                    newDirectoryVersion.RepositoryId <- directoryVersion.RepositoryId
                                                    newDirectoryVersion.RelativePath <- directoryVersion.RelativePath
                                                    newDirectoryVersion.Sha256Hash <- directoryVersion.Sha256Hash
                                                    newDirectoryVersion.Blake3Hash <- directoryVersion.Blake3Hash
                                                    newDirectoryVersion.Directories <- directoryVersion.Directories
                                                    newDirectoryVersion.Files <- directoryVersion.Files
                                                    newDirectoryVersion.Size <- directoryVersion.Size
                                                    newDirectoryVersion.CreatedAt <- directoryVersion.CreatedAt
                                                    newDirectoryVersion.HashesValidated <- true
                                                    return Ok(Created newDirectoryVersion)
                                    | SetRecursiveSize recursiveSize -> return Ok(RecursiveSizeSet recursiveSize)
                                    | DeleteLogical deleteReason ->
                                        let repositoryActorProxy =
                                            Repository.CreateActorProxy directoryVersionDto.DirectoryVersion.RepositoryId metadata.CorrelationId

                                        let! repositoryDto = repositoryActorProxy.Get metadata.CorrelationId

                                        let physicalDeletionReminderState =
                                            {
                                                DeleteReason = getDiscriminatedUnionCaseName deleteReason
                                                CorrelationId = metadata.CorrelationId
                                                ReclaimPosition = 0
                                            }

                                        do!
                                            (this :> IGraceReminderWithGuidKey).ScheduleReminderAsync
                                                ReminderTypes.PhysicalDeletion
                                                (Duration.FromDays(float repositoryDto.LogicalDeleteDays))
                                                (ReminderState.DirectoryVersionPhysicalDeletion physicalDeletionReminderState)
                                                metadata.CorrelationId

                                        return Ok(LogicalDeleted deleteReason)
                                    | DeletePhysical ->
                                        match! this.ConvergePhysicalDeletion(metadata, CancellationToken.None) with
                                        | ReadyToClear -> return Ok PhysicalDeleted
                                        | disposition -> return Error(this.PhysicalDeletionError(disposition, metadata.CorrelationId))
                                    | Undelete -> return Ok(Undeleted)
                                }

                            match event with
                            | Ok PhysicalDeleted ->
                                let directoryVersion = directoryVersionDto.DirectoryVersion
                                let directoryVersionEvent: DirectoryVersionEvent = { Event = PhysicalDeleted; Metadata = metadata }
                                do! publishGraceEvent (GraceEvent.DirectoryVersionEvent(DirectoryVersionNotification.FromEvent directoryVersionEvent)) metadata

                                if stateWrite <> StateWriteOutcome.Known then
                                    invalidOp "DirectoryVersion state is still being confirmed after a failed write; retry."

                                do! state.ClearStateAsync()
                                directoryVersionDto <- DirectoryVersionDto.Default
                                this.DeactivateActorOnIdle()

                                return
                                    Ok(
                                        (GraceReturnValue.Create "Directory version command succeeded." metadata.CorrelationId)
                                            .enhance(nameof RepositoryId, directoryVersion.RepositoryId)
                                            .enhance(nameof DirectoryVersionId, directoryVersion.DirectoryVersionId)
                                            .enhance(nameof Sha256Hash, directoryVersion.Sha256Hash)
                                            .enhance(nameof DirectoryVersionEventType, getDiscriminatedUnionFullName PhysicalDeleted)
                                    )
                            | Ok event -> return! this.ApplyEvent { Event = event; Metadata = metadata }
                            | Error error -> return Error error
                        with ex ->
                            let metadataObj = Dictionary<string, obj>(metadata.Properties.Select(fun kvp -> KeyValuePair<string, obj>(kvp.Key, kvp.Value)))
                            return Error(GraceError.CreateWithMetadata ex String.Empty metadata.CorrelationId metadataObj)
                    }

                task {
                    try
                        do! this.EnsureStateResolvedAsync()

                        let normalizedCommand =
                            match command with
                            | DirectoryVersionCommand.Create(directoryVersion, repositoryDto) ->
                                DirectoryVersionCommand.Create(normalizeDirectoryVersionForSaveBoundary directoryVersion, repositoryDto)
                            | _ -> command

                        match! isValid normalizedCommand metadata with
                        | Ok command -> return! processCommand command metadata
                        | Error error -> return Error error
                    with ex ->
                        logToConsole $"Exception in DirectoryVersionActor.Handle(): {ExceptionResponse.Create ex}"
                        return Error(GraceError.CreateWithException ex "Exception in DirectoryVersionActor.Handle()" metadata.CorrelationId)
                }

            /// Calculates recursive byte size from this directory version and its children. It raises, and stores no size, unless
            /// it reads the whole tree.
            member this.GetRecursiveSize correlationId =
                task {
                    if directoryVersionDto.RecursiveSize = Constants.InitialDirectorySize then
                        let! directoryVersions = (this :> IDirectoryVersionActor).GetRecursiveDirectoryVersions false correlationId

                        match validateRecursiveDirectoryVersionsComplete (this.GetPrimaryKey()) directoryVersions.Value correlationId with
                        | Error error -> invalidOp error.Error
                        | Ok _ -> ()

                        let recursiveSize =
                            directoryVersions.Value
                            |> Seq.sumBy (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.Size)

                        match! (this :> IDirectoryVersionActor).Handle (SetRecursiveSize recursiveSize) (EventMetadata.New correlationId "GraceSystem") with
                        | Ok returnValue -> return recursiveSize
                        | Error error -> return Constants.InitialDirectorySize
                    else
                        return directoryVersionDto.RecursiveSize
                }

            /// Creates a readable URI for the zip artifact associated with this directory version.
            member this.GetZipFileUri(correlationId: CorrelationId) : Task<UriWithSharedAccessSignature> =
                let directoryVersion = directoryVersionDto.DirectoryVersion

                /// Ensure all child archives exist before composing the parent.
                let createDirectoryVersionZipFile (repositoryDto: RepositoryDto) (target: BlockBlobClient) =
                    let openChild child =
                        task {
                            let! client = getAzureBlobClient repositoryDto (getZipFileBlobName child) correlationId
                            return! client.OpenReadAsync()
                        }

                    let openWholeFile file =
                        task {
                            let! client = getReadableAzureBlobClientForFileVersion repositoryDto file correlationId
                            let! exists = client.ExistsAsync()

                            if exists.Value then
                                let! stream = client.OpenReadAsync()
                                return Some stream
                            else
                                return None
                        }

                    // A manifest file needs several times its size in memory while it is rebuilt, so it waits for its turn.
                    let readAhead source cancellationToken =
                        task {
                            match source with
                            | Choice1Of2 child ->
                                let! client = getAzureBlobClient repositoryDto (getZipFileBlobName child) correlationId
                                return! tryReadAhead client 0L cancellationToken
                            | Choice2Of2 file when NormalFileMaterialization.isWholeFile file ->
                                let! client = getReadableAzureBlobClientForFileVersion repositoryDto file correlationId
                                return! tryReadAhead client file.Size cancellationToken
                            | Choice2Of2 _ -> return None
                        }

                    let publish (stream: Stream) (options: BlobUploadOptions) =
                        task {
                            let! _ = target.UploadAsync(stream, options)
                            ()
                        }

                    let openFile = NormalFileMaterialization.openZipSource repositoryDto openWholeFile correlationId

                    task {
                        do!
                            Parallel.ForEachAsync(
                                directoryVersion.Directories,
                                Constants.ParallelOptions,
                                fun child _ ->
                                    ValueTask(
                                        task {
                                            let proxy = DirectoryVersion.CreateActorProxy child directoryVersion.RepositoryId correlationId
                                            let! _ = proxy.GetZipFileUri correlationId
                                            ()
                                        }
                                    )
                            )

                        do!
                            buildZip
                                directoryVersion.DirectoryVersionId
                                directoryVersion.Directories
                                directoryVersion.Files
                                readAhead
                                openChild
                                openFile
                                publish
                    }

                task {
                    logToConsole $"In GetZipFileUri: DirectoryVersionId: {directoryVersion.DirectoryVersionId}; RelativePath: {directoryVersion.RelativePath}."
                    let repositoryActorProxy = Repository.CreateActorProxy directoryVersion.RepositoryId correlationId
                    let! repositoryDto = repositoryActorProxy.Get correlationId

                    let blobName = getZipFileBlobName directoryVersion.DirectoryVersionId
                    let! zipFileBlobClient = getAzureBlobClient repositoryDto blobName correlationId

                    let! zipFileExists = zipFileBlobClient.ExistsAsync()

                    if zipFileExists.Value = true then
                        // We already have this .zip file, so just return the URI with SAS.
                        logToConsole
                            $"In GetZipFileUri: .zip file already exists for DirectoryVersionId: {directoryVersion.DirectoryVersionId}; RelativePath: {directoryVersion.RelativePath}."

                        let! uriWithSas = getUriWithReadSharedAccessSignature repositoryDto blobName correlationId
                        return uriWithSas
                    else
                        // We don't have the .zip file saved, so let's create it.
                        logToConsole
                            $"In GetZipFileUri: Creating .zip file for DirectoryVersionId: {directoryVersion.DirectoryVersionId}; RelativePath: {directoryVersion.RelativePath}."

                        do! createDirectoryVersionZipFile repositoryDto zipFileBlobClient

                        // Schedule a reminder to delete the .zip file after the cache days have passed.
                        let deletionReminderState: PhysicalDeletionReminderState =
                            { DeleteReason = getDiscriminatedUnionCaseName DeleteZipFile; CorrelationId = correlationId; ReclaimPosition = 0 }

                        do!
                            (this :> IGraceReminderWithGuidKey).ScheduleReminderAsync
                                DeleteZipFile
                                (Duration.FromDays(float repositoryDto.DirectoryVersionCacheDays))
                                (ReminderState.DirectoryVersionDeleteZipFile deletionReminderState)
                                correlationId

                        let! uriWithSas = getUriWithReadSharedAccessSignature repositoryDto blobName correlationId
                        return uriWithSas
                }
