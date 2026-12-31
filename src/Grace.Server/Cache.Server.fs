namespace Grace.Server

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Azure.Storage.Blobs
open Giraffe
open Grace.Actors.Extensions.ActorProxy
open Grace.Server.Security
open Grace.Server.Services
open Grace.Shared
open Grace.Shared.Parameters.Cache
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.ArtifactGrant
open Grace.Types.Common
open Grace.Types.Repository
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection

/// Implements the two narrow Grace Server operations for a permit-bound DirectoryVersion ZIP fill.
module Cache =

    [<CLIMutable>]
    type private PermitPayload =
        {
            Principals: Principal list
            /// The caller's effective claims at preparation, which decide the path rules a redemption rechecks.
            Claims: string list
            PublicKey: P256PublicJwk
            Artifact: DirectoryVersionZipCacheArtifact
            ExpiresAtUnixSeconds: int64
        }

    /// Keep the authenticated principal set confidential from Cache and bound to this Server process.
    let private permitProtector =
        let provider = EphemeralDataProtectionProvider() :> IDataProtectionProvider
        provider.CreateProtector("Grace.Cache.DirectoryVersionZipFill")

    /// Encodes bytes without padding using the URL-safe alphabet.
    let private base64UrlEncode (bytes: byte array) = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    /// Decodes one unpadded base64url value.
    let private tryBase64UrlDecode (value: string) =
        try
            let padded = value.Replace('-', '+').Replace('_', '/')

            let padded = padded + String.replicate ((4 - padded.Length % 4) % 4) "="

            Some(Convert.FromBase64String(padded))
        with :? FormatException ->
            None

    /// Encrypts and authenticates one stateless 60-second permit.
    let private createPermit (payload: PermitPayload) =
        JsonSerializer.SerializeToUtf8Bytes(payload, Constants.JsonSerializerOptions)
        |> permitProtector.Protect
        |> base64UrlEncode

    /// Validates one permit before any authority or source lookup occurs.
    let private tryReadPermit (permit: string) =
        tryBase64UrlDecode permit
        |> Option.bind (fun protectedBody ->
            try
                let body = permitProtector.Unprotect protectedBody
                let payload = JsonSerializer.Deserialize<PermitPayload>(body, Constants.JsonSerializerOptions)
                if isNull (box payload) then None else Some payload
            with
            | :? CryptographicException
            | :? JsonException -> None)

    /// Imports the supported P-256 public JWK or rejects malformed coordinates and alternate curves.
    let private tryCreatePublicKey jwk =
        if jwk.Kty <> "EC" || jwk.Crv <> "P-256" then
            None
        else
            match tryBase64UrlDecode jwk.X, tryBase64UrlDecode jwk.Y with
            | Some x, Some y when x.Length = 32 && y.Length = 32 ->
                try
                    let parameters = ECParameters(Curve = ECCurve.NamedCurves.nistP256, Q = ECPoint(X = x, Y = y))
                    Some(ECDsa.Create(parameters))
                with :? CryptographicException ->
                    None
            | _ -> None

    /// Creates a permit through the production permit protector for focused binding tests.
    let internal createPermitForTest userId publicKey artifact (expiresAt: DateTimeOffset) =
        createPermit
            {
                Principals = [ { PrincipalType = PrincipalType.User; PrincipalId = userId } ]
                Claims = []
                PublicKey = publicKey
                Artifact = artifact
                ExpiresAtUnixSeconds = expiresAt.ToUnixTimeSeconds()
            }

    /// Verifies production permit authentication, expiry, and P-256 process binding without performing authority reads.
    let internal verifyPermitBindingForTest permit signature (now: DateTimeOffset) =
        match tryReadPermit permit, tryBase64UrlDecode signature with
        | Some payload, Some signatureBytes when payload.ExpiresAtUnixSeconds >= now.ToUnixTimeSeconds() ->
            match tryCreatePublicKey payload.PublicKey with
            | Some publicKey ->
                use publicKey = publicKey

                publicKey.VerifyData(
                    Encoding.UTF8.GetBytes(permit),
                    signatureBytes,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                )
            | None -> false
        | _ -> false

    /// Reads the Repository record a request names; `None` when no repository has that ID.
    let private loadRepository repositoryId correlationId =
        task {
            let repositoryProxy = Repository.CreateActorProxy repositoryId correlationId
            let! repository = repositoryProxy.Get correlationId
            return if repository.RepositoryId = repositoryId then Some repository else None
        }

    /// The answer for a repository or root DirectoryVersion that a permit can't be prepared or redeemed for.
    let private artifactNotFoundMessage = "Repository or immutable root directory version was not found."

    /// Loads repository and immutable directory facts and rejects cross-repository identities.
    let private loadArtifact repositoryId directoryVersionId correlationId =
        task {
            match! loadRepository repositoryId correlationId with
            | None -> return Error artifactNotFoundMessage
            | Some repository ->
                let! exists = Validations.DirectoryVersion.isZipRoot repositoryId directoryVersionId correlationId
                return if exists then Ok repository else Error artifactNotFoundMessage
        }

    /// The repository resource a cache permit is checked against.
    let private repositoryResource (repository: RepositoryDto) = Resource.Repository(repository.OwnerId, repository.OrganizationId, repository.RepositoryId)

    /// Answers a RepositoryRead recheck that could not run.
    let private permissionUnavailable (context: HttpContext) (repository: RepositoryDto) ex : HttpHandler =
        AuthorizationMiddleware.permissionUnavailable context Operation.RepositoryRead (repositoryResource repository) ex

    /// Returns a redacted forbidden response for invalid permits and changed access.
    let private forbidden detail : HttpHandler =
        setStatusCode StatusCodes.Status403Forbidden
        >=> json { Code = "CachePermitRedemptionFailed"; Detail = detail }

    /// A hidden root has the same answer as a missing root on this route.
    let private missingPreparationRoot: HttpHandler =
        fun _ context ->
            context
            |> result400BadRequest (GraceError.Create artifactNotFoundMessage (getCorrelationId context))

    /// Both Cache stages use Direct's visible-Reference decision for the original caller.
    let private visibleRoot context (repository: RepositoryDto) directoryVersionId principals claims =
        DirectoryVersion.zipRootIsObservable context principals claims repository.OwnerId repository.OrganizationId repository.RepositoryId directoryVersionId

    /// Recheck both rules for the permit's caller before reading and again before releasing the source.
    let private revalidateUserAccess (context: HttpContext) (payload: PermitPayload) (repository: RepositoryDto) directoryVersionId =
        task {
            let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
            let claims = Set.ofList payload.Claims
            let! evaluation, _ = WholeRootRead.check evaluator payload.Principals claims (repositoryResource repository)

            match evaluation with
            | CouldNotEvaluate ex -> return Error(permissionUnavailable context repository ex)
            | Decided(Denied _) -> return Error(forbidden "Repository access changed.")
            | Decided(Allowed _) ->
                let! visible = visibleRoot context repository directoryVersionId payload.Principals claims
                return if visible then Ok() else Error(forbidden "Permit binding failed.")
        }

    /// Checks the caller's whole-root ZIP access (`WholeRootRead`) against current role assignments and path rules for a
    /// preparation. A denial on a Repository the caller can't see gets the not-found answer a missing one gets (#1117).
    let private checkPreparationAccess (context: HttpContext) (repository: RepositoryDto) =
        task {
            let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
            let principals = PrincipalMapper.getPrincipals context.User
            let claims = PrincipalMapper.getEffectiveClaims context.User
            let! evaluation, visibility = WholeRootRead.check evaluator principals claims (repositoryResource repository)

            match evaluation with
            | CouldNotEvaluate ex -> return Error(permissionUnavailable context repository ex)
            | Decided(Denied reason) ->
                match DenialAnswer.decide visibility reason with
                | DenialAnswer.Forbidden _ -> return Error(forbidden "Repository access is required.")
                | DenialAnswer.NotFound -> return Error(fun _ context -> EntityNotFound.respond context)
            | Decided(Allowed _) -> return Ok(principals, claims)
        }

    /// Reads what a preparation needs in an order that can't tell a hidden repository from a missing one (#1117): the
    /// Repository record, then the caller's whole-root ZIP access (`checkPreparationAccess`), then the root
    /// DirectoryVersion. A missing repository and one the caller can't read get the same not-found answer, and only a
    /// caller who can read the repository learns anything about its DirectoryVersions. A caller who can read the
    /// repository also costs one read of its in-memory path rules.
    let private loadPreparation (context: HttpContext) repositoryId directoryVersionId =
        task {
            let correlationId = getCorrelationId context

            match! loadRepository repositoryId correlationId with
            | None -> return Error(fun _ context -> EntityNotFound.respond context)
            | Some repository ->
                match! checkPreparationAccess context repository with
                | Error refusal -> return Error refusal
                | Ok(principals, claims) ->
                    match! Validations.DirectoryVersion.isZipRoot repositoryId directoryVersionId correlationId with
                    | false -> return Error missingPreparationRoot
                    | true ->
                        let! visible = visibleRoot context repository directoryVersionId principals claims

                        return
                            if visible then
                                Ok(repository, principals, claims)
                            else
                                Error missingPreparationRoot
        }

    /// Repeat the checks after reading metadata, before issuing either credential.
    let private recheckPreparation context repository directoryVersionId =
        task {
            match! checkPreparationAccess context repository with
            | Error refusal -> return Error refusal
            | Ok(principals, claims) ->
                let! visible = visibleRoot context repository directoryVersionId principals claims
                return if visible then Ok() else Error missingPreparationRoot
        }

    /// Pauses only a selected GRACE_TESTING redemption after descriptor preparation and before final access revalidation.
    let private enterPostDescriptorTestGate (context: HttpContext) =
        enterRequestTestGate context "X-Grace-Test-Cache-Redemption-Gate-Port" "cache-descriptor-ready"

    /// Pauses only a selected GRACE_TESTING preparation after descriptor preparation and before final access revalidation.
    let private enterPreparationTestGate (context: HttpContext) =
        enterRequestTestGate context "X-Grace-Test-Cache-Preparation-Gate-Port" "cache-preparation-ready"

    /// Reads the immutable artifact identity from the exact ZIP Blob without returning its SAS.
    let private readArtifact repositoryId directoryVersionId (sourceUri: Uri) =
        task {
            let client = BlobClient(sourceUri)
            let! properties = client.GetPropertiesAsync()
            let metadata = properties.Value.Metadata
            let mutable blake3 = String.Empty

            if not (metadata.TryGetValue("zip_blake3hash", &blake3)) then
                return Error "DirectoryVersion ZIP artifact metadata is unavailable."
            else
                try
                    return Ok(DirectoryVersionZipCacheArtifact.Create(repositoryId, directoryVersionId, blake3))
                with :? ArgumentException ->
                    return Error "DirectoryVersion ZIP artifact metadata is invalid."
        }

    /// Returns the current process public key used by Cache for local grant validation.
    let GetArtifactGrantValidationKey: HttpHandler =
        fun next context ->
            context
            |> result200Ok (GraceReturnValue.Create (CacheArtifactGrantSigning.signer().ValidationKey) (getCorrelationId context))

    /// Prepares one exact artifact after current authenticated access and Blob descriptor validation.
    let PrepareDirectoryVersionZip: HttpHandler =
        fun next context ->
            task {
                try
                    let! parameters = context |> parse<PrepareDirectoryVersionZipParameters>

                    let mutable repositoryId = Guid.Empty
                    let mutable directoryVersionId = Guid.Empty

                    match
                        PrincipalMapper.tryGetUserId context.User,
                        Guid.TryParse(parameters.RepositoryId, &repositoryId),
                        Guid.TryParse(parameters.DirectoryVersionId, &directoryVersionId),
                        tryCreatePublicKey parameters.CachePublicKey
                    with
                    | Some _, true, true, Some publicKey ->
                        use _publicKey = publicKey

                        match! loadPreparation context repositoryId directoryVersionId with
                        | Error refusal -> return! refusal next context
                        | Ok(repository, principals, claims) ->
                            let directoryProxy = DirectoryVersion.CreateActorProxy directoryVersionId repositoryId (getCorrelationId context)
                            let! sourceUri = directoryProxy.GetZipFileUri(getCorrelationId context)

                            match! readArtifact repositoryId directoryVersionId sourceUri with
                            | Error message ->
                                return!
                                    context
                                    |> result400BadRequest (GraceError.Create message (getCorrelationId context))
                            | Ok artifact ->
                                do! enterPreparationTestGate context

                                // #1200: check access again just before the permit and grant are issued, so a change
                                // made while the artifact was read is honored. The answers match the first check's.
                                match! recheckPreparation context repository directoryVersionId with
                                | Error refusal -> return! refusal next context
                                | Ok _ ->
                                    let issuedAt = DateTimeOffset.UtcNow
                                    let expiresAt = issuedAt.AddSeconds(60.0)

                                    let payload =
                                        {
                                            Principals = principals
                                            Claims = Set.toList claims
                                            PublicKey = parameters.CachePublicKey
                                            Artifact = artifact
                                            ExpiresAtUnixSeconds = expiresAt.ToUnixTimeSeconds()
                                        }

                                    let permit = createPermit payload

                                    let issuedGrant = CacheArtifactGrantSigning.signer().Issue(artifact, issuedAt)

                                    let prepared =
                                        {
                                            Artifact = artifact
                                            ArtifactGrant = issuedGrant.Grant.Value
                                            ArtifactGrantExpiresAt = issuedGrant.ExpiresAt
                                            Permit = permit
                                            PermitExpiresAt = expiresAt
                                            RedemptionBytes = permit |> Encoding.UTF8.GetBytes |> base64UrlEncode
                                        }

                                    return!
                                        context
                                        |> result200Ok (GraceReturnValue.Create prepared (getCorrelationId context))
                    | _ ->
                        return!
                            context
                            |> result400BadRequest (
                                GraceError.Create "Repository, directory version, and valid P-256 public JWK are required." (getCorrelationId context)
                            )
                with ex ->
                    match AuthorizationMiddleware.tryTakeUnavailableVisibilityCheck context ex with
                    | Some unavailable -> return! unavailable earlyReturn context
                    | None ->
                        do! logRequestFailure context "/cache/prepareDirectoryVersionZip" (ex.GetType().Name)
                        return! result500ServerError (GraceError.Create "Cache preparation failed." (getCorrelationId context)) context
            }

    /// Keep storage details out of the response and raw exception messages out of the log.
    let private redemptionFailure context reason =
        task {
            do! logRequestFailure context "/cache/redeemDirectoryVersionZipFill" reason
            return! result500ServerError (GraceError.Create "Cache redemption failed." (getCorrelationId context)) context
        }

    /// Redeems one permit only after signature, expiry, artifact binding, and current access all revalidate.
    let internal redeemWith (loadArtifact: Guid -> Guid -> string -> Threading.Tasks.Task<Result<RepositoryDto, string>>) : HttpHandler =
        fun next context ->
            task {
                // Only exceptions during repository and ZIP reads change the existing refusal response.
                let mutable readingStorage = false

                try
                    let! parameters = context |> parse<RedeemDirectoryVersionZipFillParameters>

                    match tryReadPermit parameters.Permit, tryBase64UrlDecode parameters.Signature with
                    | Some payload, Some signature when payload.ExpiresAtUnixSeconds >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ->
                        match tryCreatePublicKey payload.PublicKey with
                        | None -> return! forbidden "Permit binding failed." next context
                        | Some publicKey ->
                            use publicKey = publicKey

                            let validSignature =
                                publicKey.VerifyData(
                                    Encoding.UTF8.GetBytes(parameters.Permit),
                                    signature,
                                    HashAlgorithmName.SHA256,
                                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                                )

                            if not validSignature then
                                return! forbidden "Permit binding failed." next context
                            else
                                let repositoryId = Guid.Parse(payload.Artifact.RepositoryId)
                                let directoryVersionId = Guid.Parse(payload.Artifact.DirectoryVersionId)
                                let correlationId = getCorrelationId context
                                readingStorage <- true
                                let! loaded = loadArtifact repositoryId directoryVersionId correlationId
                                readingStorage <- false

                                match loaded with
                                | Error _ -> return! forbidden "Permit binding failed." next context
                                | Ok repository ->
                                    match! revalidateUserAccess context payload repository directoryVersionId with
                                    | Error refusal -> return! refusal next context
                                    | Ok() ->
                                        let directoryProxy = DirectoryVersion.CreateActorProxy directoryVersionId repositoryId correlationId
                                        readingStorage <- true
                                        let! sourceUri = directoryProxy.GetZipFileUri(correlationId)
                                        let! descriptor = readArtifact repositoryId directoryVersionId sourceUri
                                        readingStorage <- false

                                        match descriptor with
                                        | Ok current when current = payload.Artifact ->
                                            do! enterPostDescriptorTestGate context

                                            match! revalidateUserAccess context payload repository directoryVersionId with
                                            | Error refusal -> return! refusal next context
                                            | Ok() ->
                                                let source =
                                                    {
                                                        Artifact = current
                                                        SourceUri = string sourceUri
                                                        SourceExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15.0)
                                                    }

                                                return!
                                                    context
                                                    |> result200Ok (GraceReturnValue.Create source (getCorrelationId context))
                                        | Error reason -> return! redemptionFailure context reason
                                        | Ok _ -> return! forbidden "Artifact binding changed." next context
                    | _ -> return! forbidden "Permit validation failed." next context
                with ex ->
                    match AuthorizationMiddleware.tryTakeUnavailableVisibilityCheck context ex with
                    | Some unavailable -> return! unavailable next context
                    | None when readingStorage -> return! redemptionFailure context (ex.GetType().Name)
                    | None -> return! forbidden "Permit validation failed." next context
            }

    /// Loads the repository and immutable root from the Server after permit verification.
    let RedeemDirectoryVersionZipFill: HttpHandler = redeemWith loadArtifact
