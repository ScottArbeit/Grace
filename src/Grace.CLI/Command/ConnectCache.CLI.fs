namespace Grace.CLI.Command

open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Parameters.Cache
open Grace.Types.ArtifactGrant
open Grace.Types.Common
open System
open System.CommandLine
open System.CommandLine.Parsing
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Threading
open System.Threading.Tasks

/// Owns Cache-required Connect option parsing and retrieval orchestration.
module internal ConnectCache =

    /// Selects either unchanged Direct retrieval or one validated Cache-required endpoint.
    type Retrieval =
        | Direct
        | Required of Uri

    /// Supplies the Cache transport, Server preparation, monotonic timer, and retry delay seams.
    type Dependencies =
        {
            Send: HttpRequestMessage -> CancellationToken -> Task<HttpResponseMessage>
            Prepare: PrepareDirectoryVersionZipParameters -> Task<Result<GraceReturnValue<DirectoryVersionZipPreparation>, GraceError>>
            StartTimer: unit -> (unit -> TimeSpan)
            Delay: TimeSpan -> CancellationToken -> Task
            UtcNow: unit -> DateTimeOffset
        }

    /// Carries only the opaque Server permit accepted by the Cache fill route.
    [<CLIMutable>]
    type private CacheFillRequest = { Permit: string }

    /// Defines the options that explicitly select and locate Cache-required retrieval.
    module internal Options =
        let cacheRequired =
            new Option<bool>(
                OptionName.CacheRequired,
                Required = false,
                Description = "Require Connect retrieval through a verified loopback Grace Cache.",
                Arity = ArgumentArity.Zero,
                DefaultValueFactory = (fun _ -> false)
            )

        let cacheUri =
            new Option<string>(
                OptionName.CacheUri,
                Required = false,
                Description = "The explicit loopback Grace Cache HTTP endpoint.",
                Arity = ArgumentArity.ExactlyOne
            )

    /// Requires the original URI authority to name one exact loopback host and an explicit numeric port.
    let private hasExactLoopbackHostAndPort (value: string) =
        let schemeSeparator = value.IndexOf("://", StringComparison.Ordinal)

        if schemeSeparator < 0 then
            false
        else
            let authorityStart = schemeSeparator + 3
            let remainder = value.Substring(authorityStart)
            let authorityEnd = remainder.IndexOfAny([| '/'; '?'; '#' |])

            let authority = if authorityEnd < 0 then remainder else remainder.Substring(0, authorityEnd)

            let hostText, portText =
                if authority.StartsWith("[", StringComparison.Ordinal) then
                    let closingBracket = authority.IndexOf(']')

                    if closingBracket >= 0
                       && closingBracket + 1 < authority.Length
                       && authority[closingBracket + 1] = ':' then
                        authority.Substring(0, closingBracket + 1), authority.Substring(closingBracket + 2)
                    else
                        String.Empty, String.Empty
                else
                    let separator = authority.LastIndexOf(':')

                    if separator > 0 then
                        authority.Substring(0, separator), authority.Substring(separator + 1)
                    else
                        String.Empty, String.Empty

            let hostAllowed =
                hostText.Equals("127.0.0.1", StringComparison.Ordinal)
                || hostText.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || hostText.Equals("[::1]", StringComparison.OrdinalIgnoreCase)

            match Int32.TryParse(portText) with
            | true, port -> hostAllowed && port >= 0 && port <= 65535
            | _ -> false

    /// Requires the original endpoint text to contain no path or exactly one root slash.
    let private hasAllowedPathText (value: string) =
        let schemeSeparator = value.IndexOf("://", StringComparison.Ordinal)

        if schemeSeparator < 0 then
            false
        else
            let suffixStart = value.IndexOfAny([| '/'; '?'; '#' |], schemeSeparator + 3)

            if suffixStart < 0 then true else value.Substring(suffixStart) = "/"

    /// Accepts only one absolute explicit-port HTTP endpoint on the calibrated loopback hosts.
    let internal validateCacheUri (value: string) =
        let invalid () =
            Error
                "Cache URI must be an absolute loopback HTTP URI with host 127.0.0.1, localhost, or [::1], an explicit port, an empty or / path, and no user info, query, or fragment."

        if String.IsNullOrWhiteSpace(value) then
            invalid ()
        else
            match Uri.TryCreate(value, UriKind.Absolute) with
            | false, _ -> invalid ()
            | true, uri ->
                if
                    not (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                    || not (hasExactLoopbackHostAndPort value)
                    || not (hasAllowedPathText value)
                    || not (String.IsNullOrEmpty(uri.UserInfo))
                    || not (String.IsNullOrEmpty(uri.Query))
                    || not (String.IsNullOrEmpty(uri.Fragment))
                then
                    invalid ()
                else
                    Ok uri

    /// Reads one option only when it was supplied explicitly on the command line.
    let private tryGetExplicitValue<'T> (parseResult: ParseResult) (option: Option<'T>) =
        let result = parseResult.GetResult(option)

        if isNull result || result.Implicit then
            None
        else
            Some(parseResult.GetValue(option))

    /// Resolves Cache-required selection without inspecting environment state for Direct or explicit CLI input.
    let internal selectRetrieval (parseResult: ParseResult) (getEnvironmentVariable: string -> string) =
        let cacheRequired = parseResult.GetValue(Options.cacheRequired)
        let explicitCacheUri = tryGetExplicitValue parseResult Options.cacheUri

        if not cacheRequired then
            match explicitCacheUri with
            | Some _ -> Error "--cache-uri requires --cache-required."
            | None -> Ok Direct
        else
            match explicitCacheUri with
            | Some value -> validateCacheUri value |> Result.map Required
            | None ->
                match getEnvironmentVariable "GRACE_CACHE_URI" with
                | value when String.IsNullOrWhiteSpace(value) -> Error "--cache-required needs --cache-uri or GRACE_CACHE_URI."
                | value -> validateCacheUri value |> Result.map Required

    /// Builds the exact Cache route for one repository and DirectoryVersion ZIP identity.
    let private artifactUri (cacheUri: Uri) (repositoryId: string) (directoryVersionId: string) =
        Uri(cacheUri, $"repositories/{Uri.EscapeDataString(repositoryId)}/directory-version-zips/{Uri.EscapeDataString(directoryVersionId)}")

    /// Builds the Cache route that exposes the current process public key.
    let private publicKeyUri (cacheUri: Uri) = Uri(cacheUri, "fill-public-key")

    /// Builds the permit-only fill route for one exact artifact identity.
    let private fillUri (cacheUri: Uri) (repositoryId: string) (directoryVersionId: string) =
        Uri(cacheUri, $"repositories/{Uri.EscapeDataString(repositoryId)}/directory-version-zips/{Uri.EscapeDataString(directoryVersionId)}/fill")

    /// Runs one Cache request with response streaming enabled.
    let private send (dependencies: Dependencies) (method': HttpMethod) (uri: Uri) (artifactGrant: string option) cancellationToken =
        task {
            use request = new HttpRequestMessage(method', uri)

            artifactGrant
            |> Option.iter (fun grant -> request.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", grant))

            return! dependencies.Send request cancellationToken
        }

    /// Sends one Cache fill request containing no data beyond the opaque permit.
    let private sendFill (dependencies: Dependencies) (uri: Uri) (permit: string) cancellationToken =
        task {
            use request = new HttpRequestMessage(HttpMethod.Post, uri)
            request.Content <- JsonContent.Create({ Permit = permit }, options = Constants.JsonSerializerOptions)
            return! dependencies.Send request cancellationToken
        }

    /// Returns a correlated terminal Cache error for an unexpected HTTP status.
    let private unexpectedStatus correlationId operation (statusCode: HttpStatusCode) =
        GraceError.Create $"{operation} failed with HTTP status {int statusCode}." correlationId

    /// Reads one typed Cache problem without treating malformed error content as retryable.
    let private readProblem (response: HttpResponseMessage) correlationId cancellationToken =
        task {
            try
                let! problem = response.Content.ReadFromJsonAsync<CacheProblem>(Constants.JsonSerializerOptions, cancellationToken)

                if
                    isNull (box problem)
                    || String.IsNullOrWhiteSpace(problem.Code)
                then
                    return Error(GraceError.Create "Cache returned an invalid problem response." correlationId)
                else
                    return Ok problem
            with
            | :? OperationCanceledException as ex -> return raise ex
            | _ -> return Error(GraceError.Create "Cache returned an invalid problem response." correlationId)
        }

    /// Projects a typed Cache problem as one correlated terminal CLI error.
    let private problemError correlationId operation (problem: CacheProblem) =
        GraceError.Create $"{operation} failed: {problem.Code}: {problem.Detail}" correlationId

    /// A full Cache delays the next attempt without spending a download retry.
    type private FillRetry = { Elapsed: unit -> TimeSpan; Attempt: int; DownloadRetries: int; Code: string }

    /// The first retry starts a 60-second window for starting further fills. In-flight fills and GETs may finish later.
    let private retryBudget = TimeSpan.FromSeconds(60.0)

    /// Source failures and hash mismatches spend the same two retries. Capacity only advances backoff.
    let private nextRetry dependencies (retry: FillRetry option) code =
        let attempt, downloads =
            match retry with
            | Some state -> state.Attempt, state.DownloadRetries
            | None -> 0, 0

        let capacity = code = "CacheFillCapacityExceeded"

        if not capacity && downloads >= 2 then
            None
        else
            Some
                {
                    Elapsed =
                        retry
                        |> Option.map (fun state -> state.Elapsed)
                        |> Option.defaultWith dependencies.StartTimer
                    Attempt = attempt + 1
                    DownloadRetries = if capacity then downloads else downloads + 1
                    Code = code
                }

    /// Cap exponential backoff at two seconds and never wait past the last permitted retry.
    let private backoff dependencies retry cancellationToken =
        let milliseconds = min 2000 (100 * (1 <<< min (retry.Attempt - 1) 5))
        let remaining = retryBudget - retry.Elapsed()

        if remaining <= TimeSpan.Zero then
            Task.CompletedTask
        else
            dependencies.Delay (min remaining (TimeSpan.FromMilliseconds(float milliseconds))) cancellationToken

    /// Reads the current Cache process public key from its loopback endpoint.
    let private readPublicKey dependencies cacheUri correlationId cancellationToken =
        task {
            use! response = send dependencies HttpMethod.Get (publicKeyUri cacheUri) None cancellationToken

            if response.StatusCode <> HttpStatusCode.OK then
                return Error(unexpectedStatus correlationId "Cache public-key GET" response.StatusCode)
            else
                let! publicKey = response.Content.ReadFromJsonAsync<P256PublicJwk>(Constants.JsonSerializerOptions, cancellationToken)

                if isNull (box publicKey) then
                    return Error(GraceError.Create "Cache public-key GET returned no key." correlationId)
                else
                    return Ok publicKey
        }

    /// Requests one fresh Server permit bound to the current Cache process key and artifact identity.
    let private prepareFill dependencies repositoryId directoryVersionId publicKey correlationId =
        let parameters =
            PrepareDirectoryVersionZipParameters(
                RepositoryId = repositoryId,
                DirectoryVersionId = directoryVersionId,
                CachePublicKey = publicKey,
                CorrelationId = correlationId
            )

        dependencies.Prepare parameters

    /// Wait cancellably for Server preparation within any remaining retry budget.
    let private awaitPreparation
        dependencies
        repositoryId
        directoryVersionId
        publicKey
        correlationId
        (remaining: TimeSpan option)
        (cancellationToken: CancellationToken)
        =
        task {
            let preparation = prepareFill dependencies repositoryId directoryVersionId publicKey correlationId

            match remaining with
            | None ->
                let! result = preparation.WaitAsync(cancellationToken)
                return Ok result
            | Some remaining ->
                try
                    let! result = preparation.WaitAsync(remaining, cancellationToken)
                    return Ok result
                with
                | :? TimeoutException -> return Error()
        }

    /// The deadline limits when a fill may start. A fill that has already started may finish.
    let rec private fillUntilAvailable
        (dependencies: Dependencies)
        (cacheUri: Uri)
        (repositoryId: string)
        (directoryVersionId: string)
        (publicKey: P256PublicJwk)
        (correlationId: string)
        (cancellationToken: CancellationToken)
        (retry: FillRetry option)
        (prepared: GraceReturnValue<DirectoryVersionZipPreparation> option)
        =
        task {
            cancellationToken.ThrowIfCancellationRequested()

            let remaining =
                retry
                |> Option.map (fun state -> retryBudget - state.Elapsed())

            let code =
                retry
                |> Option.map (fun state -> state.Code)
                |> Option.defaultValue "Cache fill"

            /// Name the failure that started this retry.
            let expired () = Error(GraceError.Create $"{code} retry budget expired after 60 seconds." correlationId)

            if remaining
               |> Option.exists (fun value -> value <= TimeSpan.Zero) then
                return expired ()
            else
                let! awaitedPreparation =
                    match prepared with
                    | Some preparation -> Task.FromResult(Ok(Ok preparation))
                    | None -> awaitPreparation dependencies repositoryId directoryVersionId publicKey correlationId remaining cancellationToken

                match awaitedPreparation with
                | Error () -> return expired ()
                | Ok _ when
                    retry
                    |> Option.exists (fun state -> state.Elapsed() >= retryBudget)
                    ->
                    return expired ()
                | Ok (Error error) -> return Error error
                | Ok (Ok preparation) ->
                    use! fillResponse =
                        sendFill dependencies (fillUri cacheUri repositoryId directoryVersionId) preparation.ReturnValue.Permit cancellationToken

                    if fillResponse.StatusCode = HttpStatusCode.NoContent then
                        return Ok(preparation, retry)
                    elif fillResponse.StatusCode = HttpStatusCode.TooManyRequests
                         || fillResponse.StatusCode = HttpStatusCode.ServiceUnavailable then
                        match! readProblem fillResponse correlationId cancellationToken with
                        | Error error -> return Error error
                        | Ok problem when
                            (fillResponse.StatusCode = HttpStatusCode.TooManyRequests
                             && problem.Code = "CacheFillCapacityExceeded")
                            || (fillResponse.StatusCode = HttpStatusCode.ServiceUnavailable
                                && problem.Code = "CacheSourceUnavailable")
                            ->
                            match nextRetry dependencies retry problem.Code with
                            | None -> return Error(problemError correlationId "Cache fill" problem)
                            | Some next ->
                                do! backoff dependencies next cancellationToken

                                return!
                                    fillUntilAvailable
                                        dependencies
                                        cacheUri
                                        repositoryId
                                        directoryVersionId
                                        publicKey
                                        correlationId
                                        cancellationToken
                                        (Some next)
                                        None
                        | Ok problem -> return Error(problemError correlationId "Cache fill" problem)
                    else
                        return Error(unexpectedStatus correlationId "Cache fill" fillResponse.StatusCode)
        }

    /// Only a complete response with a mismatched hash warrants a report.
    type private Download<'T> =
        | Verified of 'T
        | Missing
        | Mismatch of GraceError
        | GetFailed of GraceError

    /// Stages the complete Cache response, verifies only BLAKE3, then permits downstream ZIP consumption.
    let private consumeResponse (response: HttpResponseMessage) expectedBlake3 correlationId (cancellationToken: CancellationToken) consume =
        task {
            let temporaryPath = Path.GetTempFileName()

            try
                use! responseStream = response.Content.ReadAsStreamAsync(cancellationToken)
                use staged = new FileStream(temporaryPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.Asynchronous)
                do! responseStream.CopyToAsync(staged, cancellationToken)
                staged.Position <- 0L
                let! observedBlake3 = Services.computeBlake3ForFile staged

                if observedBlake3 <> expectedBlake3 then
                    return Mismatch(GraceError.Create "Cache artifact BLAKE3 verification failed before Connect consumed the ZIP." correlationId)
                else
                    staged.Position <- 0L
                    let! result = consume (staged :> Stream)
                    return Verified result
            finally
                if File.Exists(temporaryPath) then File.Delete(temporaryPath)
        }

    /// A fresh permit must still identify the ZIP whose GET failed, including its original BLAKE3.
    let private forArtifact dependencies artifact correlationId =
        { dependencies with
            Prepare =
                fun parameters ->
                    task {
                        match! dependencies.Prepare parameters with
                        | Ok prepared when prepared.ReturnValue.Artifact <> artifact ->
                            return Error(GraceError.Create "Cache preparation changed the requested ZIP during recovery." correlationId)
                        | result -> return result
                    }
        }

    /// Dispose the previous response and temporary file before asking for another fill.
    let private download dependencies uri grant expectedBlake3 correlationId cancellationToken consume initial =
        task {
            use! response = send dependencies HttpMethod.Get uri (Some grant) cancellationToken

            if response.StatusCode = HttpStatusCode.OK then
                return! consumeResponse response expectedBlake3 correlationId cancellationToken consume
            elif initial
                 && response.StatusCode = HttpStatusCode.NotFound then
                return Missing
            else
                let operation = if initial then "Cache GET" else "Post-fill Cache GET"
                return GetFailed(unexpectedStatus correlationId operation response.StatusCode)
        }

    /// Report a mismatch through the permit-only fill route. All retries share the first failure's clock.
    let private retrieve
        dependencies
        cacheUri
        repositoryId
        directoryVersionId
        publicKey
        correlationId
        (cancellationToken: CancellationToken)
        (preparation: GraceReturnValue<DirectoryVersionZipPreparation>)
        consume
        =
        let uri = artifactUri cacheUri repositoryId directoryVersionId
        let artifact = preparation.ReturnValue.Artifact
        let dependencies = forArtifact dependencies artifact correlationId

        /// A miss can use the original permit. Each mismatch needs a fresh permit, even after a successful fill.
        let rec get (current: GraceReturnValue<DirectoryVersionZipPreparation>) initial retry =
            task {
                let! result = download dependencies uri current.ReturnValue.ArtifactGrant artifact.Blake3Hash correlationId cancellationToken consume initial

                match result with
                | Verified value -> return Ok value
                | GetFailed error -> return Error error
                | Missing -> return! fill retry (Some current)
                | Mismatch error ->
                    cancellationToken.ThrowIfCancellationRequested()

                    match nextRetry dependencies retry "Cache artifact BLAKE3 verification failed" with
                    | None -> return Error error
                    | Some next ->
                        do! backoff dependencies next cancellationToken
                        return! fill (Some next) None
            }

        /// Keep the same retry state after a successful fill and refresh an expired grant before the GET.
        and fill retry prepared =
            task {
                let! result = fillUntilAvailable dependencies cacheUri repositoryId directoryVersionId publicKey correlationId cancellationToken retry prepared

                match result with
                | Error error -> return Error error
                | Ok (used, state) when dependencies.UtcNow() < used.ReturnValue.ArtifactGrantExpiresAt -> return! get used false state
                | Ok (_, state) ->
                    match! awaitPreparation dependencies repositoryId directoryVersionId publicKey correlationId None cancellationToken with
                    | Error () -> return Error(GraceError.Create "Cache grant refresh timed out." correlationId)
                    | Ok (Error error) -> return Error error
                    | Ok (Ok refreshed) -> return! get refreshed false state
            }

        get preparation true None

    /// Supplies only a complete, verified Cache GET stream to the caller.
    let internal useVerifiedZipWith (dependencies: Dependencies) cacheUri repositoryId directoryVersionId correlationId cancellationToken consume =
        task {
            match! readPublicKey dependencies cacheUri correlationId cancellationToken with
            | Error error -> return Error error
            | Ok publicKey ->
                match! awaitPreparation dependencies repositoryId directoryVersionId publicKey correlationId None cancellationToken with
                | Error () -> return Error(GraceError.Create "Cache fill preparation timed out." correlationId)
                | Ok (Error error) -> return Error error
                | Ok (Ok preparation) ->
                    return! retrieve dependencies cacheUri repositoryId directoryVersionId publicKey correlationId cancellationToken preparation consume
        }

    let private httpClient = new HttpClient()

    /// Uses the process-wide HTTP client, current authenticated SDK identity, monotonic timer, and cancellable delay.
    let private liveDependencies =
        {
            Send = fun request cancellationToken -> httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            Prepare = fun parameters -> Grace.SDK.Cache.PrepareDirectoryVersionZip(parameters)
            StartTimer =
                fun () ->
                    let stopwatch = Stopwatch.StartNew()
                    fun () -> stopwatch.Elapsed
            Delay = fun delay cancellationToken -> Task.Delay(delay, cancellationToken)
            UtcNow = fun () -> DateTimeOffset.UtcNow
        }

    /// Retrieves one exact DirectoryVersion ZIP through the selected loopback Cache and supplies its verified GET stream.
    let internal useVerifiedZip cacheUri repositoryId directoryVersionId correlationId cancellationToken consume =
        useVerifiedZipWith liveDependencies cacheUri repositoryId directoryVersionId correlationId cancellationToken consume
