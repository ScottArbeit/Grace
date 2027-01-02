namespace Grace.Cache

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Grace.Cache.Storage
open Grace.Shared
open Grace.Shared.Parameters.Cache
open Grace.Types.ArtifactGrant
open Grace.Types.Common

/// Encodes the unpadded base64url values used by JWK coordinates, permits, and signatures.
module internal Base64Url =

    /// Encodes bytes without padding using the URL-safe alphabet.
    let encode (bytes: byte array) = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

/// Owns the one ephemeral Cache process key and its public JWK projection.
type CacheProcessKey private (key: ECDsa, publicJwk: P256PublicJwk) =

    /// Returns the public P-256 coordinates without private-key material.
    member _.PublicJwk = publicJwk

    /// Signs the exact opaque permit bytes using SHA-256 and IEEE P1363 encoding.
    member _.SignPermit(permit: string) =
        Encoding.UTF8.GetBytes(permit)
        |> fun bytes -> key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
        |> Base64Url.encode

    interface IDisposable with
        member _.Dispose() = key.Dispose()

    /// Generates a new P-256 identity for the current Cache process.
    static member Create() =
        let key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
        let parameters = key.ExportParameters(false)

        new CacheProcessKey(key, P256PublicJwk.Create(Base64Url.encode parameters.Q.X, Base64Url.encode parameters.Q.Y))

/// Classifies terminal fill results without carrying secrets or managed paths.
type CacheFillError =
    | CapacityExceeded
    | RedemptionFailed
    | ServerFailed
    | SourceFailed
    | SourceUnavailable
    | IntegrityFailed
    | TupleConflict
    | RecoveryRequired

[<assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Grace.Cache.Tests")>]
do ()

/// Shares one in-flight task per key. The caller decides whether to retry after it finishes.
type internal SharedOperations<'key, 'result>() =
    let operations = ConcurrentDictionary<'key, Lazy<Task<'result>>>()

    /// The winning operation removes itself even when every waiter has disconnected.
    member _.Join(key: 'key, start: Func<Task<'result>>, waiterCancellation: CancellationToken) =
        let operation =
            operations.GetOrAdd(
                key,
                fun _ ->
                    lazy
                        (task {
                            let owner = operations[key]

                            try
                                return! start.Invoke()
                            finally
                                operations.TryRemove(System.Collections.Generic.KeyValuePair(key, owner))
                                |> ignore
                        })
            )

        operation.Value.WaitAsync(waiterCancellation)

/// Shares verified artifact work between callers whose own permits the Server redeemed, and limits how many ZIPs download at once.
type CacheFillCoordinator(store: CacheArtifactStore, processKey: CacheProcessKey, serverUri: Uri, httpClient: HttpClient, maxConcurrentFills: int) =

    let capacity = new SemaphoreSlim(maxConcurrentFills, maxConcurrentFills)
    let fills = SharedOperations<string, Result<DirectoryVersionZipCacheArtifact, CacheFillError>>()
    let downloads = SharedOperations<CacheArtifactTuple, Result<DirectoryVersionZipCacheArtifact, CacheFillError>>()

    /// Only transient source statuses warrant preparing a new permit and trying the download again.
    let sourceError status =
        match status with
        | HttpStatusCode.RequestTimeout
        | HttpStatusCode.TooManyRequests
        | HttpStatusCode.InternalServerError
        | HttpStatusCode.BadGateway
        | HttpStatusCode.ServiceUnavailable
        | HttpStatusCode.GatewayTimeout -> SourceUnavailable
        | _ -> SourceFailed

    /// The initiating fill POST is already waiting when the source GET starts. Use the 15-second connectivity
    /// timeout from Utilities.getHttpClient for headers only, so the Cache can reply before the POST times out.
    let getSourceHeaders (uri: Uri) =
        task {
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15.0))

            try
                let! response = httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                return Some response
            with :? OperationCanceledException as ex when timeout.IsCancellationRequested || (ex.InnerException :? TimeoutException) ->
                return None
        }

    /// A fill after a failed GET checks the stored ZIP once. Reports that overlap share this check and any replacement.
    let retrieve (source: DirectoryVersionZipFillSource) tuple =
        task {
            let artifact = source.Artifact

            let outcome, damaged = CacheArtifactStore.inspectForFill store tuple

            match outcome with
            | Hit _ -> return Ok artifact
            | CacheArtifactOutcome.Conflict _ -> return Error TupleConflict
            | CacheArtifactOutcome.RecoveryRequired _ -> return Error CacheFillError.RecoveryRequired
            | Rejected _
            | Filled -> return Error IntegrityFailed
            | Absent ->
                if not (capacity.Wait(0)) then
                    return Error CapacityExceeded
                else
                    try
                        try
                            match! getSourceHeaders (Uri(source.SourceUri)) with
                            | None -> return Error SourceUnavailable
                            | Some response ->
                                use sourceResponse = response

                                if not sourceResponse.IsSuccessStatusCode then
                                    return Error(sourceError sourceResponse.StatusCode)
                                else
                                    use! sourceStream = sourceResponse.Content.ReadAsStreamAsync()

                                    match CacheArtifactStore.stage store tuple sourceStream with
                                    | Error _ -> return Error IntegrityFailed
                                    | Ok staged ->
                                        match CacheArtifactStore.publishAfterInspection store damaged staged with
                                        | Filled
                                        | Hit _ -> return Ok artifact
                                        | CacheArtifactOutcome.Conflict _ -> return Error TupleConflict
                                        | CacheArtifactOutcome.RecoveryRequired _ -> return Error CacheFillError.RecoveryRequired
                                        | CacheArtifactOutcome.Rejected _
                                        | CacheArtifactOutcome.Absent -> return Error IntegrityFailed
                        with
                        | :? HttpRequestException
                        | :? HttpIOException -> return Error SourceUnavailable
                        | :? IOException as ex when (ex.InnerException :? SocketException) -> return Error SourceUnavailable
                        | :? IOException -> return Error SourceFailed
                    finally
                        capacity.Release() |> ignore
        }

    /// Redeems this caller's own permit with the Server, then joins or starts the download it authorizes.
    let execute repositoryId directoryVersionId permit =
        task {
            let redemption = RedeemDirectoryVersionZipFillParameters()
            redemption.Permit <- permit
            redemption.Signature <- processKey.SignPermit permit

            use! response =
                httpClient.PostAsJsonAsync(
                    Uri(serverUri, "cache/redeemDirectoryVersionZipFill"),
                    redemption,
                    Constants.JsonSerializerOptions,
                    CancellationToken.None
                )

            if response.StatusCode = HttpStatusCode.InternalServerError then
                return Error ServerFailed
            elif not response.IsSuccessStatusCode then
                return Error RedemptionFailed
            else
                let! envelope =
                    response.Content.ReadFromJsonAsync<GraceReturnValue<DirectoryVersionZipFillSource>>(Constants.JsonSerializerOptions, CancellationToken.None)

                if isNull (box envelope) then
                    return Error RedemptionFailed
                else
                    let source = envelope.ReturnValue
                    let artifact = source.Artifact

                    if
                        artifact.RepositoryId <> repositoryId
                        || artifact.DirectoryVersionId <> directoryVersionId
                    then
                        return Error RedemptionFailed
                    else
                        let tuple =
                            {
                                Kind = CacheArtifactGrantContract.ArtifactKind
                                CanonicalIdentity = CacheArtifactStore.canonicalIdentity artifact.RepositoryId artifact.DirectoryVersionId artifact.Blake3Hash
                                RepositoryId = artifact.RepositoryId
                                DirectoryVersionId = artifact.DirectoryVersionId
                                ExpectedBlake3 = artifact.Blake3Hash
                            }

                        return! downloads.Join(tuple, (fun () -> retrieve source tuple), CancellationToken.None)
        }

    /// Fills one ZIP for a permit. Requests that carry the same permit share one redemption and its result.
    member _.Fill(repositoryId: string, directoryVersionId: string, permit: string, waiterCancellation: CancellationToken) =
        task {
            let permitIdentity = permit |> Encoding.UTF8.GetBytes |> ContentAddress.computeBlake3Hex

            let key = $"{repositoryId}/{directoryVersionId}/{permitIdentity}"

            return! fills.Join(key, (fun () -> execute repositoryId directoryVersionId permit), waiterCancellation)
        }

    /// Fills one ZIP for a permit without a detachable waiter token.
    member this.Fill(repositoryId: string, directoryVersionId: string, permit: string) =
        this.Fill(repositoryId, directoryVersionId, permit, CancellationToken.None)

    interface IDisposable with
        member _.Dispose() = capacity.Dispose()
