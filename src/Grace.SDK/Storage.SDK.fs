namespace Grace.SDK

open Azure.Core.Pipeline
open Azure.Storage
open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Azure.Storage.Blobs.Specialized
open FSharpPlus
open Grace.SDK.Common
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Services
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open NodaTime.Text
open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Threading
open System.Threading.Tasks
open System.Text
open Grace.Shared.Parameters.Storage
open Grace.Types.ContentBlockMetadata
open Grace.Types.UploadSession
open Azure

/// SDK storage helpers for Grace Server storage routes and direct object-storage transfers.
module Storage =

    let internal blobAlreadyExistsErrorCode = "BlobAlreadyExists"

    /// Identifies Azure conflicts that mean a ContentBlock payload already exists and can be reused.
    let internal isExistingContentBlockUploadConflict (ex: RequestFailedException) =
        ex.Status = int HttpStatusCode.Conflict
        && String.Equals(ex.ErrorCode, blobAlreadyExistsErrorCode, StringComparison.OrdinalIgnoreCase)

    /// Extracts a named value from a URI fragment without treating query-string values as storage placement data.
    let private tryGetFragmentValue name (uri: Uri) =
        if isNull uri || String.IsNullOrWhiteSpace uri.Fragment then
            None
        else
            uri.Fragment.TrimStart('#').Split([| '&' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.tryPick (fun part ->
                let index = part.IndexOf('=')

                if index <= 0 then
                    None
                else
                    let key = Uri.UnescapeDataString(part.Substring(0, index))

                    if key.Equals(name, StringComparison.OrdinalIgnoreCase) then
                        Some(Uri.UnescapeDataString(part.Substring(index + 1)))
                    else
                        None)

    /// Derives storage account, container, object key, and ETag from a ContentBlock SAS URI.
    let internal contentBlockPlacementFromUriUsingConfiguredEndpoint (configuredBlobEndpoint: Uri) configuredAccountName (blobUriWithSasToken: Uri) etag =
        let pathSegments =
            blobUriWithSasToken.AbsolutePath.Trim('/').Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map Uri.UnescapeDataString

        let host = blobUriWithSasToken.Host

        let isPathStyleAzurite =
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host) |> fst

        let isConfiguredCustomEndpoint =
            not (isNull configuredBlobEndpoint)
            && host.Equals(configuredBlobEndpoint.Host, StringComparison.OrdinalIgnoreCase)

        let isAzureBlobEndpoint = host.IndexOf(".blob.", StringComparison.OrdinalIgnoreCase) > 0
        let fragmentAccountName = tryGetFragmentValue "graceStorageAccount" blobUriWithSasToken

        let hasFragmentAccountName =
            fragmentAccountName.IsSome
            && not (String.IsNullOrWhiteSpace fragmentAccountName.Value)

        let fragmentMatchesPathStyleAccount =
            hasFragmentAccountName
            && pathSegments.Length >= 3
            && pathSegments[0].Equals(fragmentAccountName.Value, StringComparison.OrdinalIgnoreCase)

        let usePathStyleParsing =
            isPathStyleAzurite
            && (not hasFragmentAccountName || fragmentMatchesPathStyleAccount)

        let accountName =
            if hasFragmentAccountName then
                fragmentAccountName.Value
            elif usePathStyleParsing && pathSegments.Length >= 3 then
                pathSegments[0]
            elif
                isConfiguredCustomEndpoint
                && not (String.IsNullOrWhiteSpace configuredAccountName)
            then
                configuredAccountName
            elif isAzureBlobEndpoint then
                let firstDot = host.IndexOf('.')
                if firstDot > 0 then host.Substring(0, firstDot) else host
            else
                String.Empty

        let containerIndex = if usePathStyleParsing then 1 else 0

        let containerName =
            if pathSegments.Length > containerIndex then
                pathSegments[containerIndex]
            else
                String.Empty

        let objectKey =
            if pathSegments.Length > containerIndex + 1 then
                String.Join("/", pathSegments |> Array.skip (containerIndex + 1))
            else
                String.Empty

        { StorageAccountName = accountName; StorageContainerName = StorageContainerName containerName; ObjectKey = objectKey; ETag = etag }

    /// Derives ContentBlock storage placement from a SAS URI using default endpoint inference.
    let internal contentBlockPlacementFromUri (blobUriWithSasToken: Uri) etag =
        contentBlockPlacementFromUriUsingConfiguredEndpoint null String.Empty blobUriWithSasToken etag

    /// Deserialized FileVersions can bypass CreateWithHashes. Check syntax before using a digest in a path or request.
    let internal hasValidFileBlake3 (fileVersion: FileVersion) =
        not (isNull (box fileVersion))
        && not (isNull fileVersion.Blake3Hash)
        && Constants.Blake3FullHashRegex.IsMatch fileVersion.Blake3Hash

    /// Builds the current cache name only for a FileVersion with a full BLAKE3 digest.
    let internal getLocalObjectCacheFileName (fileVersion: FileVersion) =
        if not (hasValidFileBlake3 fileVersion) then
            invalidArg (nameof fileVersion) "Expected a BLAKE3 hash of 64 lowercase hexadecimal characters."

        let file = FileInfo($"{fileVersion.RelativePath}")

        if file.Extension = String.Empty then
            $"{file.Name}_{fileVersion.Sha256Hash}_{fileVersion.Blake3Hash}"
        else
            $"{file.Name.Replace(file.Extension, String.Empty)}_{fileVersion.Sha256Hash}_{fileVersion.Blake3Hash}{file.Extension}"

    /// Reads a string response and attaches SDK lifecycle diagnostics to either success or error results.
    let internal readStringResponseWithLifecycle (response: HttpResponseMessage) correlationId errorPrefix =
        task {
            let! responseText = response.Content.ReadAsStringAsync()

            if response.IsSuccessStatusCode then
                return
                    GraceReturnValue.Create responseText correlationId
                    |> ClientIdentity.okWithLifecycleDiagnostics response
            else
                return
                    GraceError.Create $"{errorPrefix}; {responseText}" correlationId
                    |> ClientIdentity.errorWithLifecycleDiagnostics response
        }

    /// A permission outage returns a GraceError even though a successful download request returns a plain URI.
    let private readDownloadUriResponse (response: HttpResponseMessage) correlationId =
        task {
            if response.StatusCode = HttpStatusCode.ServiceUnavailable then
                let! error = ResponseErrors.fromResponse correlationId response.RequestMessage.RequestUri.AbsolutePath response

                error.enhance ("StatusCode", string response.StatusCode) |> ignore

                return ClientIdentity.errorWithLifecycleDiagnostics response error
            else
                return! readStringResponseWithLifecycle response correlationId (getErrorMessage StorageError.FailedCommunicatingWithObjectStorage)
        }

    /// Decompresses a downloaded gzip file into another file, and closes both.
    let private decompressFile (compressedPath: string) (targetPath: string) =
        task {
            use compressedStream = File.Open(compressedPath, fileStreamOptionsRead)
            use gzStream = new GZipStream(compressedStream, CompressionMode.Decompress)
            use fileWriter = File.Open(targetPath, fileStreamOptionsWrite)
            do! gzStream.CopyToAsync(fileWriter)
        }

    /// Checks the downloaded bytes against the recorded BLAKE3 digest before publishing the file.
    let private hasExpectedContent (fileVersion: FileVersion) (path: string) =
        task {
            use stream = File.Open(path, fileStreamOptionsRead)

            let! blake3Hash = computeBlake3ForFile stream
            return blake3Hash = fileVersion.Blake3Hash
        }

    /// Deletes a temporary file if it exists. One that can't be deleted is harmless, because its name is never used again.
    let private deleteTemporaryFile (path: string) =
        try
            File.Delete(path)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

    /// Use only fixed labels. Retry wrappers can contain signed URLs, file paths and provider details.
    let rec private downloadFailureReason (failure: exn) =
        match failure with
        | :? AggregateException as retries when retries.InnerExceptions.Count > 0 ->
            downloadFailureReason retries.InnerExceptions[retries.InnerExceptions.Count - 1]
        | :? RequestFailedException as provider when provider.Status = 0 && not (isNull provider.InnerException) ->
            downloadFailureReason provider.InnerException
        | :? OperationCanceledException when (failure.InnerException :? TimeoutException) -> "Timeout"
        | :? RequestFailedException as provider ->
            match provider.Status with
            | 401
            | 403 -> "AccessDenied"
            | 404 -> "NotFound"
            | 408
            | 504 -> "Timeout"
            | 429 -> "Throttled"
            | _ -> "Provider"
        | :? TimeoutException -> "Timeout"
        // A provider timeout can also surface as a cancellation without a typed timeout cause.
        | :? OperationCanceledException -> "CanceledOrTimedOut"
        | :? HttpRequestException -> "Network"
        | :? UnauthorizedAccessException -> "AccessDenied"
        | :? InvalidDataException -> "InvalidData"
        | :? IOException -> "IO"
        | _ -> "Unknown"

    /// Validate metadata before requesting a URI and keep transfer exceptions out of console output.
    let internal downloadWithTransfer fileVersion correlationId (transfer: unit -> Task<GraceResult<'T>>) =
        task {
            if hasValidFileBlake3 fileVersion then
                try
                    return! transfer ()
                with ex ->
                    let error = GraceError.Create (getErrorMessage StorageError.ObjectStorageException) correlationId
                    return Error(error.enhance ("FailureReason", downloadFailureReason ex))
            else
                return Error(GraceError.Create "A valid FileVersion BLAKE3 hash is required." correlationId)
        }

    /// Downloads a validated FileVersion into the local object cache.
    let private transferFile (getDownloadUriParameters: GetDownloadUriParameters) (fileVersion: FileVersion) correlationId () =
        task {
            let objectFileName = getLocalObjectCacheFileName fileVersion

            match Current().ObjectStorageProvider with
            | AzureBlobStorage ->
                // Get the URI to use when downloading the file. This includes a SAS token.
                let httpClient = ClientIdentity.getHttpClient correlationId
                do! Auth.addAuthorizationHeader httpClient
                let serviceUrl = $"{resolveGraceServerUri ()}/storage/getDownloadUri"
                let jsonContent = createJsonContent getDownloadUriParameters
                let! response = httpClient.PostAsync(serviceUrl, jsonContent)

                match! readStringResponseWithLifecycle response correlationId (getErrorMessage StorageError.FailedCommunicatingWithObjectStorage) with
                | Ok downloadUriReturnValue ->
                    let blobUriWithSasToken = downloadUriReturnValue.ReturnValue
                    //logToConsole $"response.StatusCode: {response.StatusCode}; blobUriWithSasToken: {blobUriWithSasToken}"

                    let objectFilePath = Path.Combine(Current().ObjectDirectory, fileVersion.RelativePath, objectFileName)

                    Directory.CreateDirectory(Path.GetDirectoryName(objectFilePath)) |> ignore

                    // Every later command trusts a file that has its final name in the object cache. So the file gets that name only
                    // when it is complete and its content hash is right, even if this process is killed.
                    let downloadPath = getTemporarySiblingPath objectFilePath
                    let decompressedPath = getTemporarySiblingPath objectFilePath

                    try
                        // Download the file from object storage.
                        let blobClient = BlobClient(Uri(blobUriWithSasToken))
                        let! azureResponse = blobClient.DownloadToAsync(downloadPath)

                        if not <| azureResponse.IsError then
                            if not fileVersion.IsBinary then
                                do! decompressFile downloadPath decompressedPath

                            let completedPath = if fileVersion.IsBinary then downloadPath else decompressedPath

                            match! hasExpectedContent fileVersion completedPath with
                            | true ->
                                File.Move(completedPath, objectFilePath, overwrite = true)

                                return
                                    GraceReturnValue.Create "Retrieved all files from object storage." correlationId
                                    |> fun value -> value.enhance downloadUriReturnValue.Properties |> Ok
                            | false ->
                                let error = GraceError.Create $"The downloaded content of {fileVersion.RelativePath} does not match its hash." correlationId

                                return error.enhance downloadUriReturnValue.Properties |> Error
                        else
                            let error = GraceError.Create (getErrorMessage StorageError.FailedCommunicatingWithObjectStorage) correlationId

                            error.Properties.Add("StatusCode", $"HTTP {azureResponse.Status}")
                            error.Properties.Add("ReasonPhrase", $"Reason: {azureResponse.ReasonPhrase}")

                            return error.enhance downloadUriReturnValue.Properties |> Error
                    finally
                        deleteTemporaryFile downloadPath
                        deleteTemporaryFile decompressedPath
                | Error error -> return Error error
            | AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
            | GoogleCloudStorage -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
            | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
        }

    /// Gets a file from object storage and saves it to the local object directory.
    let GetFileFromObjectStorage (getDownloadUriParameters: GetDownloadUriParameters) (fileVersion: FileVersion) correlationId =
        downloadWithTransfer fileVersion correlationId (transferFile getDownloadUriParameters fileVersion correlationId)

    /// Gets upload metadata (including upload URLs with SAS tokens) for a list of files to be uploaded to object storage.
    let GetUploadMetadataForFiles (parameters: GetUploadMetadataForFilesParameters) =
        task {
            let correlationId = parameters.CorrelationId

            try
                if parameters.FileVersions |> Array.exists (hasValidFileBlake3 >> not) then
                    return Error(GraceError.Create "A valid FileVersion BLAKE3 hash is required." correlationId)
                elif parameters.FileVersions.Length > 0 then
                    match Current().ObjectStorageProvider with
                    | AzureBlobStorage ->
                        let httpClient = ClientIdentity.getHttpClient correlationId
                        do! Auth.addAuthorizationHeader httpClient
                        let serviceUrl = $"{resolveGraceServerUri ()}/storage/getUploadMetadataForFiles"
                        let jsonContent = createJsonContent parameters
                        let! response = httpClient.PostAsync(serviceUrl, jsonContent)

                        if response.IsSuccessStatusCode then
                            let! uploadMetadata = response.Content.ReadFromJsonAsync<GraceReturnValue<List<UploadMetadata>>>(Constants.JsonSerializerOptions)

                            return ClientIdentity.okWithLifecycleDiagnostics response uploadMetadata
                        else
                            let! errorMessage = response.Content.ReadAsStringAsync()

                            let graceError = (GraceError.Create $"{getErrorMessage StorageError.FailedToGetUploadUrls}; {errorMessage}" correlationId)

                            let fileVersionList = StringBuilder()

                            for fileVersion in parameters.FileVersions do
                                fileVersionList.Append($"{fileVersion.RelativePath}; ") |> ignore

                            return
                                Error graceError
                                |> enhance "fileVersions" $"{fileVersionList}"
                                |> ClientIdentity.enhanceWithLifecycleDiagnostics response
                    | AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                    | GoogleCloudStorage -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                    | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                else
                    return Error(GraceError.Create (getErrorMessage StorageError.FilesMustNotBeEmpty) correlationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) correlationId)
        }

    let storageTransferOptions = StorageTransferOptions(MaximumConcurrency = Constants.ParallelOptions.MaxDegreeOfParallelism)

    /// Saves a file to object storage with the specified metadata.
    let SaveFileToObjectStorageWithMetadata
        (repositoryId: RepositoryId)
        (fileVersion: FileVersion)
        (blobUriWithSasToken: Uri)
        (metadata: Dictionary<string, string>)
        correlationId
        =
        task {
            try
                let objectFileName = getLocalObjectCacheFileName fileVersion
                let fileInfo = FileInfo(Path.Combine(Current().RootDirectory, fileVersion.RelativePath))

                metadata[nameof CorrelationId] <- correlationId
                metadata[nameof OwnerId] <- $"{Current().OwnerId}"
                metadata[nameof OrganizationId] <- $"{Current().OrganizationId}"
                metadata[nameof RepositoryName] <- $"{Current().RepositoryName}"
                metadata[nameof RepositoryId] <- $"{Current().RepositoryId}"
                metadata[nameof Sha256Hash] <- fileVersion.Sha256Hash
                metadata[nameof Blake3Hash] <- fileVersion.Blake3Hash

                match Current().ObjectStorageProvider with
                | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                | ObjectStorageProvider.AzureBlobStorage ->
                    try
                        // This client talks directly to Azure Blob Storage, not the Grace API, so it intentionally omits Grace client identity headers.
                        use client = BlobTransfer.createClient socketsHttpHandler BlobTransfer.idleTimeout correlationId
                        use transport = new HttpClientTransport(client)
                        let blobClientOptions = BlobClientOptions(Transport = transport)
                        blobClientOptions.Retry.NetworkTimeout <- Timeout.InfiniteTimeSpan

                        let blockBlobClient = BlockBlobClient(blobUriWithSasToken, blobClientOptions)

                        let blobUploadOptions = BlobUploadOptions(Metadata = metadata, Tags = metadata, TransferOptions = storageTransferOptions)
                        // Setting IfNoneMatch = "*" tells Azure Storage not to upload the file if it already exists.
                        //blobUploadOptions.Conditions <- new BlobRequestConditions(IfNoneMatch = ETag.All)

                        // Add well-known headers to the blob.
                        //   Content-Type: The MIME type of the file.
                        //   Cache-Control: The maximum amount of time the file should be cached by a browser or proxy server.
                        //   Content-Disposition: An attachment with the creation date of the file; setting this header tells a browser to use the SaveAs dialog, and to use correct name and original timestamp.
                        blobUploadOptions.HttpHeaders <-
                            BlobHttpHeaders(
                                ContentType = getContentType fileInfo (fileVersion.IsBinary),
                                CacheControl = Constants.BlobCacheControl,
                                ContentDisposition =
                                    $"""attachment; creation-date="{fileVersion.CreatedAt.ToString(InstantPattern.General.PatternText, CultureInfo.InvariantCulture)}" """
                            )

                        let objectFilePath = Path.Combine(Current().ObjectDirectory, string fileVersion.RelativePath, objectFileName)

                        let normalizedObjectFilePath = Path.GetFullPath(objectFilePath)

                        use fileStream = File.Open(normalizedObjectFilePath, fileStreamOptionsRead)

                        // We're setting Conditions in blobUploadOptions, so it won't overwrite existing files.
                        //   Unfortunately, it will still try to upload the file, which is a waste of time and bandwidth.
                        //   For larger files, I'm going to check if the file is already uploaded before trying to upload it.
                        //   This is a performance and cost optimization; each call to ExistsAsync() costs money.
                        //   By doing it this way, we trade some client upload bandwidth for saving time waiting for
                        //   ExistsAsync() to return false, plus we're saving the cost of the ExistsAsync() call.
                        let! status =
                            task {
                                // If the file is a binary file, stream it to Blob Storage without compressing it.
                                if fileVersion.IsBinary then
                                    if fileVersion.Size > 1024L * 1024L then
                                        // If the file is larger than 1 MB, check if it is already uploaded to Blob Storage.
                                        let! fileExists = blockBlobClient.ExistsAsync()

                                        if fileExists.Value = true then
                                            return int HttpStatusCode.Conflict
                                        else
                                            let! response = blockBlobClient.UploadAsync(fileStream, blobUploadOptions)
                                            return response.GetRawResponse().Status
                                    else
                                        let! response = blockBlobClient.UploadAsync(fileStream, blobUploadOptions)
                                        return response.GetRawResponse().Status
                                else
                                    // If the file is not a binary file, gzip it, and stream the compressed file to Blob Storage.
                                    blobUploadOptions.HttpHeaders.ContentEncoding <- "gzip"
                                    use memoryStream = new MemoryStream(64 * 1024) // Setting initial capacity larger than most files will need.

                                    // GZipStream writes the last block and the checksum only when it is disposed, so dispose it before uploading.
                                    do!
                                        task {
                                            use gzipStream = new GZipStream(memoryStream, CompressionLevel.SmallestSize, leaveOpen = true)
                                            do! fileStream.CopyToAsync(gzipStream, bufferSize = (64 * 1024))
                                        }

                                    memoryStream.Position <- 0

                                    if memoryStream.Length > 1024L * 1024L then
                                        // If the file is larger than 1 MB, check if it is already uploaded to Blob Storage.
                                        let! fileExists = blockBlobClient.ExistsAsync()

                                        if fileExists.Value = true then
                                            return int HttpStatusCode.Conflict
                                        else
                                            let! response = blockBlobClient.UploadAsync(memoryStream, blobUploadOptions)
                                            return response.GetRawResponse().Status
                                    else
                                        let! response = blockBlobClient.UploadAsync(memoryStream, blobUploadOptions)
                                        return response.GetRawResponse().Status
                            }

                        //logToConsole $"In SaveFileToObjectStorageWithMetadata: {fileVersion.RelativePath}; upload status: {status}."

                        if status = int HttpStatusCode.Created then
                            let returnValue = GraceReturnValue.Create "File successfully saved to object storage." correlationId

                            returnValue.Properties.Add(nameof Sha256Hash, fileVersion.Sha256Hash)
                            returnValue.Properties.Add(nameof Blake3Hash, fileVersion.Blake3Hash)
                            returnValue.Properties.Add(nameof RelativePath, fileVersion.RelativePath)
                            returnValue.Properties.Add(nameof RepositoryId, repositoryId)
                            return Ok returnValue
                        elif status = int HttpStatusCode.Conflict then
                            // If the file already exists in Blob Storage, we don't need to do anything.
                            let returnValue = GraceReturnValue.Create "File already exists in object storage." correlationId

                            returnValue.Properties.Add(nameof Sha256Hash, fileVersion.Sha256Hash)
                            returnValue.Properties.Add(nameof Blake3Hash, fileVersion.Blake3Hash)
                            returnValue.Properties.Add(nameof RelativePath, fileVersion.RelativePath)
                            returnValue.Properties.Add(nameof RepositoryId, repositoryId)
                            return Ok returnValue
                        else
                            let error = (GraceError.Create $"Failed to upload file {normalizedObjectFilePath} to object storage." correlationId)
                            return Error error
                    with ex ->
                        if ex.Message.Contains("The specified blob already exists.") then
                            // If the file already exists in Blob Storage, we don't need to do anything.
                            let returnValue = GraceReturnValue.Create "File already exists in object storage." correlationId
                            returnValue.Properties.Add(nameof Sha256Hash, fileVersion.Sha256Hash)
                            returnValue.Properties.Add(nameof Blake3Hash, fileVersion.Blake3Hash)
                            returnValue.Properties.Add(nameof RelativePath, fileVersion.RelativePath)
                            returnValue.Properties.Add(nameof RepositoryId, repositoryId)
                            return Ok returnValue
                        else
                            let exceptionResponse = ExceptionResponse.Create ex
                            return Error(GraceError.Create (exceptionResponse.ToString()) correlationId)
                | ObjectStorageProvider.AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                | ObjectStorageProvider.GoogleCloudStorage -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) correlationId)
        }

    /// Saves a file to object storage.
    let SaveFileToObjectStorage (repositoryId: RepositoryId) (fileVersion: FileVersion) (blobUriWithSasToken: Uri) correlationId =
        SaveFileToObjectStorageWithMetadata repositoryId fileVersion blobUriWithSasToken (Dictionary<string, string>()) correlationId

    /// The slowest rate, in bytes per second, at which one ContentBlock may still finish uploading before its request times
    /// out. Four blocks share the link, so this allows about 0.25 Mbps in total.
    [<Literal>]
    let private SlowestContentBlockUploadRate = 8192.0

    /// Extra time for a small request that Grace sends while other ContentBlocks of the file upload. On a slow link the
    /// request waits behind their bytes: three blocks of 700 KB take 17 seconds at 1 Mbps.
    let private timeToShareLink = TimeSpan.FromSeconds 60.0

    /// Extra time that all attempts to upload one ContentBlock share. The Azure client tries up to six times. Every attempt may
    /// take as long as the block's size allows, but together they get that time once, plus this allowance. That is usually
    /// enough to send the block again after a dropped connection, and dead storage is reported in minutes. On the slowest links,
    /// a connection that drops near the end of a large block can still run out of time.
    let private contentBlockRetryAllowance = TimeSpan.FromSeconds 60.0

    /// Allow one payload per attempt and bound the time shared by all attempts.
    let internal contentBlockUploadDeadline clock (client: HttpClient) (length: int) =
        client.Timeout <-
            client.Timeout
            + TimeSpan.FromSeconds(float length / SlowestContentBlockUploadRate)

        new CancellationTokenSource(client.Timeout + contentBlockRetryAllowance, clock)

    /// Uploads an encoded ContentBlock payload directly to object storage and returns its placement metadata.
    let SaveContentBlockToObjectStorage (contentBlockAddress: ContentBlockAddress) (payload: byte array) (blobUriWithSasToken: Uri) correlationId =
        task {
            try
                match Current().ObjectStorageProvider with
                | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                | ObjectStorageProvider.AzureBlobStorage ->
                    // This client talks directly to Azure Blob Storage, not the Grace API, so it intentionally omits Grace client identity headers.
                    use httpClient = getHttpClient correlationId
                    use deadline = contentBlockUploadDeadline TimeProvider.System httpClient payload.Length

                    use transport = new HttpClientTransport(httpClient)

                    let blobClientOptions = BlobClientOptions(Transport = transport)
                    blobClientOptions.Retry.NetworkTimeout <- TimeSpan.FromMinutes(60.0)

                    let blockBlobClient = BlockBlobClient(blobUriWithSasToken, blobClientOptions)
                    use payloadStream = new MemoryStream(payload, writable = false)

                    try
                        let! response = blockBlobClient.UploadAsync(payloadStream, cancellationToken = deadline.Token)

                        return
                            Ok(GraceReturnValue.Create (contentBlockPlacementFromUri blobUriWithSasToken (Some(response.Value.ETag.ToString()))) correlationId)
                    with
                    | :? RequestFailedException as ex when isExistingContentBlockUploadConflict ex ->
                        return Ok(GraceReturnValue.Create (contentBlockPlacementFromUri blobUriWithSasToken None) correlationId)
                    // Azure may wrap a cancelled retry in an exception about its retry settings.
                    | _ when deadline.IsCancellationRequested ->
                        return
                            Error(
                                GraceError.Create
                                    $"Object storage did not confirm ContentBlock {contentBlockAddress} ({payload.Length / 1024} KB) in time. Save again to retry."
                                    correlationId
                            )
                | ObjectStorageProvider.AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                | ObjectStorageProvider.GoogleCloudStorage -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) correlationId)
        }

    /// Downloads a ContentBlock payload directly from object storage using the supplied SAS URI.
    let DownloadContentBlockFromObjectStorage (contentBlockAddress: ContentBlockAddress) (blobUriWithSasToken: Uri) correlationId =
        task {
            try
                match Current().ObjectStorageProvider with
                | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                | ObjectStorageProvider.AzureBlobStorage ->
                    // This client talks directly to Azure Blob Storage, not the Grace API, so it intentionally omits Grace client identity headers.
                    use client = BlobTransfer.createClient socketsHttpHandler BlobTransfer.idleTimeout correlationId
                    use transport = new HttpClientTransport(client)
                    let blobClientOptions = BlobClientOptions(Transport = transport)
                    blobClientOptions.Retry.NetworkTimeout <- Timeout.InfiniteTimeSpan

                    let blobClient = BlobClient(blobUriWithSasToken, blobClientOptions)
                    let! response = blobClient.DownloadContentAsync()

                    return Ok(GraceReturnValue.Create (response.Value.Content.ToArray()) correlationId)
                | ObjectStorageProvider.AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
                | ObjectStorageProvider.GoogleCloudStorage -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) correlationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create $"Failed to download ContentBlock {contentBlockAddress}: {exceptionResponse.ToString()}" correlationId)
        }

    /// Gets an upload URI with a SAS token for uploading a file to object storage.
    let GetUploadUri (parameters: GetUploadUriParameters) =
        task {
            try
                match Current().ObjectStorageProvider with
                | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.AzureBlobStorage ->
                    let httpClient = ClientIdentity.getHttpClient parameters.CorrelationId
                    do! Auth.addAuthorizationHeader httpClient
                    let serviceUrl = $"{resolveGraceServerUri ()}/storage/getUploadUri"
                    let jsonContent = createJsonContent parameters
                    let! response = httpClient.PostAsync(serviceUrl, jsonContent)
                    return! readStringResponseWithLifecycle response parameters.CorrelationId (getErrorMessage StorageError.FailedToGetUploadUrls)
                | ObjectStorageProvider.AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.GoogleCloudStorage ->
                    return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) parameters.CorrelationId)
        }

    /// Gets a download URI with a SAS token for downloading a file from object storage.
    let GetDownloadUri (parameters: GetDownloadUriParameters) =
        task {
            try
                match Current().ObjectStorageProvider with
                | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.AzureBlobStorage ->
                    let httpClient = ClientIdentity.getHttpClient parameters.CorrelationId
                    do! Auth.addAuthorizationHeader httpClient
                    let serviceUrl = $"{resolveGraceServerUri ()}/storage/getDownloadUri"
                    let jsonContent = createJsonContent parameters
                    let! response = httpClient.PostAsync(serviceUrl, jsonContent)
                    return! readDownloadUriResponse response parameters.CorrelationId
                | ObjectStorageProvider.AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.GoogleCloudStorage ->
                    return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) parameters.CorrelationId)
        }

    /// Gets an upload URI with a SAS token for uploading a ContentBlock payload to object storage.
    let GetContentBlockUploadUri (parameters: GetContentBlockUploadUriParameters) =
        task {
            try
                match Current().ObjectStorageProvider with
                | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.AzureBlobStorage ->
                    let httpClient = ClientIdentity.getHttpClient parameters.CorrelationId
                    httpClient.Timeout <- httpClient.Timeout + timeToShareLink
                    do! Auth.addAuthorizationHeader httpClient
                    let serviceUrl = $"{resolveGraceServerUri ()}/storage/getContentBlockUploadUri"
                    let jsonContent = createJsonContent parameters
                    let! response = httpClient.PostAsync(serviceUrl, jsonContent)
                    return! readStringResponseWithLifecycle response parameters.CorrelationId (getErrorMessage StorageError.FailedToGetUploadUrls)
                | ObjectStorageProvider.AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.GoogleCloudStorage ->
                    return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) parameters.CorrelationId)
        }

    /// Gets a download URI with a SAS token for downloading a ContentBlock payload from object storage.
    let GetContentBlockDownloadUri (parameters: GetContentBlockDownloadUriParameters) =
        task {
            try
                match Current().ObjectStorageProvider with
                | ObjectStorageProvider.Unknown -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.AzureBlobStorage ->
                    let httpClient = ClientIdentity.getHttpClient parameters.CorrelationId
                    do! Auth.addAuthorizationHeader httpClient
                    let serviceUrl = $"{resolveGraceServerUri ()}/storage/getContentBlockDownloadUri"
                    let jsonContent = createJsonContent parameters
                    let! response = httpClient.PostAsync(serviceUrl, jsonContent)
                    return! readDownloadUriResponse response parameters.CorrelationId
                | ObjectStorageProvider.AWSS3 -> return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
                | ObjectStorageProvider.GoogleCloudStorage ->
                    return Error(GraceError.Create (getErrorMessage StorageError.NotImplemented) parameters.CorrelationId)
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) parameters.CorrelationId)
        }

    /// Discovers reusable ContentBlock candidates for key chunks without treating empty results as absence.
    let DiscoverContentBlocks (parameters: DiscoverContentBlocksParameters) =
        task {
            let correlationId = parameters.CorrelationId

            try
                let httpClient = ClientIdentity.getHttpClient correlationId
                do! Auth.addAuthorizationHeader httpClient
                let serviceUrl = $"{resolveGraceServerUri ()}/storage/discoverContentBlocks"
                let jsonContent = createJsonContent parameters
                let! response = httpClient.PostAsync(serviceUrl, jsonContent)

                if response.IsSuccessStatusCode then
                    let! discoveryResult = response.Content.ReadFromJsonAsync<GraceReturnValue<DiscoverContentBlocksResult>>(Constants.JsonSerializerOptions)

                    return ClientIdentity.okWithLifecycleDiagnostics response discoveryResult
                else
                    let! errorMessage = response.Content.ReadAsStringAsync()

                    return
                        GraceError.Create $"Failed to discover ContentBlocks; {errorMessage}" correlationId
                        |> ClientIdentity.errorWithLifecycleDiagnostics response
            with ex ->
                let exceptionResponse = ExceptionResponse.Create ex
                return Error(GraceError.Create (exceptionResponse.ToString()) correlationId)
        }

    /// Starts a server-side manifest upload session for planned ContentBlock registration and finalization.
    let StartManifestUploadSession (parameters: StartManifestUploadSessionParameters) =
        Common.postServer<StartManifestUploadSessionParameters, UploadSessionDecision>(
            parameters |> Common.ensureCorrelationIdIsSet,
            "storage/startManifestUploadSession"
        )

    /// Sends positive dedupe-candidate hints to the server for upload-session reuse decisions.
    let IssueDedupeDiscovery (parameters: IssueDedupeDiscoveryParameters) =
        Common.postServer<IssueDedupeDiscoveryParameters, UploadSessionDecision>(parameters |> Common.ensureCorrelationIdIsSet, "storage/issueDedupeDiscovery")

    /// Claims the reusable ContentBlock ranges accepted for a manifest upload session.
    let ClaimReuseRanges (parameters: ClaimReuseRangesParameters) =
        Common.postServer<ClaimReuseRangesParameters, UploadSessionDecision>(parameters |> Common.ensureCorrelationIdIsSet, "storage/claimReuseRanges")

    /// Registers a missing ContentBlock payload before the SDK uploads it to object storage.
    let RegisterContentBlockUpload (parameters: RegisterContentBlockUploadParameters) =
        Common.postServer<RegisterContentBlockUploadParameters, UploadSessionDecision>(
            parameters |> Common.ensureCorrelationIdIsSet,
            "storage/registerContentBlockUpload"
        )

    /// Confirms the object-storage placement for a ContentBlock payload uploaded by the SDK.
    let ConfirmContentBlockUpload (parameters: ConfirmContentBlockUploadParameters) =
        Common.postServerWithExtraTime<ConfirmContentBlockUploadParameters, UploadSessionDecision>
            timeToShareLink
            (parameters |> Common.ensureCorrelationIdIsSet, "storage/confirmContentBlockUpload")

    /// Finalizes a manifest upload session after all reused and uploaded blocks are accounted for. The server reads back and
    /// verifies every block of the file first, so the response may take an extra second per MiB.
    let FinalizeManifestUpload (parameters: FinalizeManifestUploadParameters) =
        let extraTime =
            if isNull (box parameters.Manifest) then
                TimeSpan.Zero
            else
                TimeSpan.FromSeconds(float parameters.Manifest.Size / 1048576.0)

        Common.postServerWithExtraTime<FinalizeManifestUploadParameters, UploadSessionDecision>
            extraTime
            (parameters |> Common.ensureCorrelationIdIsSet, "storage/finalizeManifestUpload")
