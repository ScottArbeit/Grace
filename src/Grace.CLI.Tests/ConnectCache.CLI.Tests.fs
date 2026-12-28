namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Parameters.Cache
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Threading
open System.Threading.Tasks
open Blake3
open Grace.Types.ArtifactGrant
open Grace.Cache
open Grace.Cache.Storage
open System.IO.Compression

/// Covers Cache-required Connect selection and loopback endpoint validation.
module ConnectCacheTests =

    /// Parses Connect arguments through the public root command.
    let private parse arguments = GraceCommand.fullRootCommand.Value.Parse(Array.append [| "connect" |] arguments)

    /// Represents the deterministic public key returned by the fake Cache process.
    let private cachePublicKey = P256PublicJwk.Create("cache-x", "cache-y")

    /// Creates one deterministic Server preparation bound to the requested artifact and permit.
    let private createPreparation repositoryId directoryVersionId permit (bytes: byte array) =
        let blake3 = Hasher.Hash(bytes).ToString()

        {
            Artifact = DirectoryVersionZipCacheArtifact.Create(repositoryId, directoryVersionId, blake3)
            ArtifactGrant = $"grant-{permit}"
            ArtifactGrantExpiresAt = DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)
            Permit = permit
            PermitExpiresAt = DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)
            RedemptionBytes = "unused-by-cli"
        }

    /// Creates one HTTP response with JSON content serialized by Grace's shared settings.
    let private jsonResponse status value =
        let response = new HttpResponseMessage(status)
        response.Content <- JsonContent.Create(value, options = Constants.JsonSerializerOptions)
        response

    /// Creates one successful Cache artifact response containing the supplied ZIP bytes.
    let private zipResponse bytes =
        let response = new HttpResponseMessage(HttpStatusCode.OK)
        response.Content <- new ByteArrayContent(bytes)
        response

    /// Reads a supplied Cache ZIP stream into exact test bytes.
    let private readBytes (stream: Stream) =
        task {
            use target = new MemoryStream()
            do! stream.CopyToAsync(target)
            return target.ToArray()
        }

    /// Direct Connect does not inspect Cache environment configuration.
    [<Test>]
    let ``direct connect never reads the Cache environment`` () =
        let mutable environmentRead = false

        let result =
            ConnectCache.selectRetrieval (parse [||]) (fun _ ->
                environmentRead <- true
                invalidOp "Direct Connect must not inspect GRACE_CACHE_URI.")

        match result with
        | Ok ConnectCache.Direct -> ()
        | other -> Assert.Fail($"Unexpected Direct selection: {other}.")

        environmentRead |> should equal false

    /// An explicit Cache endpoint is meaningful only when Cache-required retrieval is selected.
    [<Test>]
    let ``cache uri without cache required is rejected without reading the environment`` () =
        let mutable environmentRead = false

        let result =
            ConnectCache.selectRetrieval
                (parse [| OptionName.CacheUri
                          "http://localhost:5341/" |])
                (fun _ ->
                    environmentRead <- true
                    "http://localhost:6341/")

        match result with
        | Ok selection -> Assert.Fail($"Expected Cache selection failure, got {selection}.")
        | Error error ->
            error
            |> should contain "requires --cache-required"

        environmentRead |> should equal false

    /// Explicit CLI configuration wins without consulting the environment.
    [<Test>]
    let ``cache required prefers the explicit Cache URI`` () =
        let mutable environmentRead = false

        let result =
            ConnectCache.selectRetrieval
                (parse [| OptionName.CacheRequired
                          OptionName.CacheUri
                          "http://127.0.0.1:5341/" |])
                (fun _ ->
                    environmentRead <- true
                    "http://localhost:6341/")

        match result with
        | Ok (ConnectCache.Required uri) ->
            uri.AbsoluteUri
            |> should equal "http://127.0.0.1:5341/"
        | other -> Assert.Fail($"Unexpected Cache selection: {other}.")

        environmentRead |> should equal false

    /// Invalid explicit input is terminal and cannot fall back to a valid environment endpoint.
    [<Test>]
    let ``cache required rejects invalid explicit Cache URI without environment fallback`` () =
        let mutable environmentRead = false

        let result =
            ConnectCache.selectRetrieval
                (parse [| OptionName.CacheRequired
                          OptionName.CacheUri
                          "https://localhost:5341/" |])
                (fun _ ->
                    environmentRead <- true
                    "http://localhost:6341/")

        match result with
        | Ok selection -> Assert.Fail($"Expected invalid explicit Cache URI, got {selection}.")
        | Error error ->
            error
            |> should contain "absolute loopback HTTP URI"

        environmentRead |> should equal false

    /// Cache-required Connect uses GRACE_CACHE_URI only when no explicit URI was supplied.
    [<Test>]
    let ``cache required uses the Cache environment URI when CLI URI is absent`` () =
        let mutable requestedName = String.Empty

        let result =
            ConnectCache.selectRetrieval (parse [| OptionName.CacheRequired |]) (fun name ->
                requestedName <- name
                "http://[::1]:5341/")

        match result with
        | Ok (ConnectCache.Required uri) ->
            uri.AbsoluteUri
            |> should equal "http://[::1]:5341/"
        | other -> Assert.Fail($"Unexpected Cache selection: {other}.")

        requestedName |> should equal "GRACE_CACHE_URI"

    /// Cache-required Connect accepts only the three explicit-port loopback HTTP forms.
    [<Test>]
    let ``cache URI validation accepts exact loopback HTTP endpoints`` () =
        let accepted =
            [|
                "http://127.0.0.1:5341"
                "http://localhost:5341/"
                "http://LOCALHOST:80/"
                "http://[::1]:5341/"
            |]

        for value in accepted do
            match ConnectCache.validateCacheUri value with
            | Ok _ -> ()
            | Error error -> Assert.Fail($"Expected '{value}' to be accepted: {error}")

    /// Cache URI validation rejects every endpoint shape outside the frozen loopback contract.
    [<Test>]
    let ``cache URI validation rejects unsupported endpoint shapes`` () =
        let rejected =
            [|
                "https://localhost:5341/"
                "http://localhost/"
                "http://example.com:5341/"
                "http://127.0.0.2:5341/"
                "http://127.1:5341/"
                "http://[0:0:0:0:0:0:0:1]:5341/"
                "http://user@localhost:5341/"
                "http://localhost:5341/cache"
                "http://localhost:5341/."
                "http://localhost:5341/cache/.."
                "http://localhost:5341/?query=true"
                "http://localhost:5341/#fragment"
                "not-a-uri"
            |]

        for value in rejected do
            match ConnectCache.validateCacheUri value with
            | Error _ -> ()
            | Ok uri -> Assert.Fail($"Expected '{value}' to be rejected, got {uri}.")

    /// A Cache hit prepares before the first authorized GET and never enters fill.
    [<Test>]
    let ``cache hit consumes one exact verified GET without fill`` () =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let expectedBytes = [| 1uy; 3uy; 5uy; 7uy |]
            let requests = ResizeArray<string>()
            let mutable preparationCalled = false
            let mutable consumed = 0
            let preparation = createPreparation repositoryId directoryVersionId "unused-hit-permit" expectedBytes

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun request _ ->
                            task {
                                requests.Add($"{request.Method} {request.RequestUri.AbsolutePath}")

                                if request.RequestUri.AbsolutePath = "/fill-public-key" then
                                    return jsonResponse HttpStatusCode.OK cachePublicKey
                                else
                                    request.Headers.Authorization.Scheme
                                    |> should equal "Bearer"

                                    request.Headers.Authorization.Parameter
                                    |> should equal preparation.ArtifactGrant

                                    return zipResponse expectedBytes
                            }
                    Prepare =
                        fun _ ->
                            preparationCalled <- true
                            Task.FromResult(Ok(GraceReturnValue.Create preparation "cache-hit"))
                    StartTimer = fun () -> fun () -> TimeSpan.Zero
                    Delay = fun _ _ -> Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-hit"
                    CancellationToken.None
                    (fun stream ->
                        consumed <- consumed + 1
                        readBytes stream)

            match result with
            | Error error -> Assert.Fail($"Unexpected Cache hit failure: {error.Error}")
            | Ok actualBytes -> actualBytes |> should equal expectedBytes

            requests
            |> Seq.toArray
            |> should
                equal
                [|
                    "GET /fill-public-key"
                    $"GET /repositories/{repositoryId}/directory-version-zips/{directoryVersionId}"
                |]

            preparationCalled |> should equal true
            consumed |> should equal 1
        }

    /// A complete response with the wrong BLAKE3 value never reaches ZIP consumption.
    [<Test>]
    let ``cache GET verifies BLAKE3 before consuming ZIP bytes`` () =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let expectedBytes = [| 1uy; 2uy; 3uy |]
            let wrongBytes = [| 4uy; 5uy; 6uy |]
            let preparation = createPreparation repositoryId directoryVersionId "unused-integrity-permit" expectedBytes
            let mutable consumed = false
            let mutable reports = 0

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun request _ ->
                            if request.RequestUri.AbsolutePath = "/fill-public-key" then
                                Task.FromResult(jsonResponse HttpStatusCode.OK cachePublicKey)
                            elif request.Method = HttpMethod.Post then
                                reports <- reports + 1
                                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
                            else
                                Task.FromResult(zipResponse wrongBytes)
                    Prepare = fun _ -> Task.FromResult(Ok(GraceReturnValue.Create preparation "cache-integrity"))
                    StartTimer = fun () -> fun () -> TimeSpan.Zero
                    Delay = fun _ _ -> Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-integrity"
                    CancellationToken.None
                    (fun _ ->
                        consumed <- true
                        Task.FromResult())

            match result with
            | Ok _ -> Assert.Fail("Expected Cache BLAKE3 verification failure.")
            | Error error ->
                error.Error
                |> should contain "BLAKE3 verification failed"

            consumed |> should equal false
            reports |> should equal 2
        }

    /// A mismatch uses the same permit-only request as a miss. Only the verified retry can reach the consumer.
    [<TestCase("hit")>]
    [<TestCase("post-fill")>]
    [<TestCase("denied")>]
    [<TestCase("changed-hash")>]
    [<TestCase("budget")>]
    [<TestCase("source-budget")>]
    [<TestCase("interrupted")>]
    let ``Connect reports the exact ZIP and bounds recovery`` (scenario: string) =
        task {
            let repository = Guid.NewGuid()
            let version = Guid.NewGuid()
            let path = $"/repositories/{repository}/directory-version-zips/{version}"
            let expected = [| 11uy; 12uy; 13uy |]
            let wrong = [| 11uy; 12uy; 14uy |]
            let mutable preparations = 0
            let mutable gets = 0
            let mutable fills = 0
            let mutable consumed = 0
            let mutable timers = 0
            let mutable elapsed = TimeSpan.Zero

            let dependencies: ConnectCache.Dependencies =
                {
                    Prepare =
                        fun _ ->
                            preparations <- preparations + 1
                            let bytes = if scenario = "changed-hash" && preparations > 1 then wrong else expected
                            let prepared = createPreparation repository version $"permit-{preparations}" bytes
                            Task.FromResult(Ok(GraceReturnValue.Create prepared "recovery"))
                    Send =
                        fun request token ->
                            task {
                                if request.RequestUri.AbsolutePath = "/fill-public-key" then
                                    return jsonResponse HttpStatusCode.OK cachePublicKey
                                elif request.Method = HttpMethod.Post then
                                    request.RequestUri.AbsolutePath
                                    |> should equal (path + "/fill")

                                    let! body = request.Content.ReadAsStringAsync(token)
                                    body |> should contain $"permit-{preparations}"
                                    fills <- fills + 1

                                    if scenario = "denied" then
                                        return new HttpResponseMessage(HttpStatusCode.Forbidden)
                                    elif scenario = "source-budget" then
                                        elapsed <- TimeSpan.FromSeconds(59.95)
                                        return jsonResponse HttpStatusCode.ServiceUnavailable { Code = "CacheSourceUnavailable"; Detail = "retry" }
                                    elif scenario = "budget" then
                                        elapsed <- TimeSpan.FromSeconds(59.95)
                                        return jsonResponse HttpStatusCode.TooManyRequests { Code = "CacheFillCapacityExceeded"; Detail = "full" }
                                    else
                                        return new HttpResponseMessage(HttpStatusCode.NoContent)
                                else
                                    request.RequestUri.AbsolutePath
                                    |> should equal path

                                    request.Headers.Authorization.Parameter
                                    |> should equal $"grant-permit-{preparations}"

                                    gets <- gets + 1

                                    if scenario = "interrupted" then
                                        return raise (IOException("interrupted"))
                                    elif scenario = "post-fill" && gets = 1 then
                                        return new HttpResponseMessage(HttpStatusCode.NotFound)
                                    elif gets = (if scenario = "post-fill" then 2 else 1) then
                                        return zipResponse wrong
                                    else
                                        return zipResponse expected
                            }
                    StartTimer =
                        fun () ->
                            timers <- timers + 1
                            fun () -> elapsed
                    Delay =
                        fun delay _ ->
                            elapsed <- elapsed + delay
                            Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset.UnixEpoch
                }

            /// Record every attempt to consume a ZIP, including one made before recovery.
            let run () =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repository)
                    (string version)
                    "recovery"
                    CancellationToken.None
                    (fun stream ->
                        consumed <- consumed + 1
                        readBytes stream)

            if scenario = "interrupted" then
                try
                    let! _ = run ()
                    Assert.Fail("Expected the Cache GET to be interrupted.")
                with
                | :? IOException -> ()

                fills |> should equal 0
                consumed |> should equal 0
            else
                let! result = run ()
                timers |> should equal 1
                preparations |> should equal 2

                match scenario, result with
                | ("hit"
                  | "post-fill"),
                  Ok bytes ->
                    bytes |> should equal expected
                    consumed |> should equal 1

                    fills
                    |> should equal (if scenario = "hit" then 1 else 2)
                | ("denied"
                  | "budget"
                  | "source-budget"
                  | "changed-hash"),
                  Error error ->
                    if scenario = "budget" || scenario = "source-budget" then
                        error.Error
                        |> should contain "expired after 60 seconds"

                        elapsed
                        |> should equal (TimeSpan.FromSeconds(60.0))

                    consumed |> should equal 0
                    gets |> should equal 1

                    fills
                    |> should equal (if scenario = "changed-hash" then 0 else 1)
                | _ -> Assert.Fail($"Unexpected {scenario} result {result}.")
        }

    /// A Cache miss binds one Server permit to the Cache key, fills with only that permit, then performs an independent GET.
    [<Test>]
    let ``cache miss prepares fills and independently gets the verified artifact`` () =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let expectedBytes = [| 2uy; 4uy; 6uy; 8uy |]
            let requests = ResizeArray<string>()
            let mutable requestNumber = 0
            let mutable preparationCount = 0

            let preparation = createPreparation repositoryId directoryVersionId "permit-1" expectedBytes

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun request cancellationToken ->
                            task {
                                requestNumber <- requestNumber + 1
                                requests.Add($"{request.Method} {request.RequestUri.AbsolutePath}")

                                match requestNumber with
                                | 1 -> return jsonResponse HttpStatusCode.OK cachePublicKey
                                | 2 ->
                                    request.Headers.Authorization.Parameter
                                    |> should equal preparation.ArtifactGrant

                                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | 3 ->
                                    let! body = request.Content.ReadAsStringAsync(cancellationToken)
                                    body |> should contain "permit-1"
                                    body |> should not' (contain "Descriptor")
                                    body |> should not' (contain "CachePublicKey")
                                    return new HttpResponseMessage(HttpStatusCode.NoContent)
                                | 4 -> return zipResponse expectedBytes
                                | other -> return raise (InvalidOperationException($"Unexpected Cache request {other}."))
                            }
                    Prepare =
                        fun parameters ->
                            task {
                                preparationCount <- preparationCount + 1

                                parameters.RepositoryId
                                |> should equal (string repositoryId)

                                parameters.DirectoryVersionId
                                |> should equal (string directoryVersionId)

                                parameters.CachePublicKey
                                |> should equal cachePublicKey

                                parameters.CorrelationId
                                |> should equal "cache-miss"

                                return Ok(GraceReturnValue.Create preparation "cache-miss")
                            }
                    StartTimer = fun () -> fun () -> TimeSpan.Zero
                    Delay = fun _ _ -> Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-miss"
                    CancellationToken.None
                    readBytes

            match result with
            | Error error -> Assert.Fail($"Unexpected Cache miss-to-hit failure: {error.Error}")
            | Ok actualBytes -> actualBytes |> should equal expectedBytes

            requests
            |> Seq.toArray
            |> should
                equal
                [|
                    "GET /fill-public-key"
                    $"GET /repositories/{repositoryId}/directory-version-zips/{directoryVersionId}"
                    $"POST /repositories/{repositoryId}/directory-version-zips/{directoryVersionId}/fill"
                    $"GET /repositories/{repositoryId}/directory-version-zips/{directoryVersionId}"
                |]

            preparationCount |> should equal 1
        }

    /// Capacity rejection retries with a fresh Server permit and bounded monotonic delay before the final GET.
    [<Test>]
    let ``cache fill capacity retries with a fresh Server permit`` () =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let expectedBytes = [| 9uy; 8uy; 7uy |]
            let postedPermits = ResizeArray<string>()
            let delays = ResizeArray<TimeSpan>()
            let mutable requestNumber = 0
            let mutable preparationCount = 0
            let mutable elapsed = TimeSpan.Zero

            let preparationForPermit permit = createPreparation repositoryId directoryVersionId permit expectedBytes

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun request cancellationToken ->
                            task {
                                requestNumber <- requestNumber + 1

                                match requestNumber with
                                | 1 -> return jsonResponse HttpStatusCode.OK cachePublicKey
                                | 2 -> return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | capacityResponse when capacityResponse >= 3 && capacityResponse <= 9 ->
                                    let! body = request.Content.ReadAsStringAsync(cancellationToken)
                                    postedPermits.Add(body)

                                    return
                                        jsonResponse
                                            HttpStatusCode.TooManyRequests
                                            { Code = "CacheFillCapacityExceeded"; Detail = "Distinct fill capacity is full." }
                                | 10 ->
                                    let! body = request.Content.ReadAsStringAsync(cancellationToken)
                                    postedPermits.Add(body)
                                    return new HttpResponseMessage(HttpStatusCode.NoContent)
                                | 11 -> return zipResponse expectedBytes
                                | other -> return raise (InvalidOperationException($"Unexpected Cache request {other}."))
                            }
                    Prepare =
                        fun _ ->
                            preparationCount <- preparationCount + 1
                            Task.FromResult(Ok(GraceReturnValue.Create (preparationForPermit $"permit-{preparationCount}") "cache-retry"))
                    StartTimer = fun () -> fun () -> elapsed
                    Delay =
                        fun delay _ ->
                            delays.Add(delay)
                            elapsed <- elapsed + delay
                            Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-retry"
                    CancellationToken.None
                    readBytes

            match result with
            | Error error -> Assert.Fail($"Unexpected Cache retry failure: {error.Error}")
            | Ok actualBytes -> actualBytes |> should equal expectedBytes

            preparationCount |> should equal 8
            postedPermits.Count |> should equal 8
            postedPermits[0] |> should contain "permit-1"
            postedPermits[7] |> should contain "permit-8"

            delays
            |> Seq.toArray
            |> should
                equal
                [|
                    TimeSpan.FromMilliseconds(100.0)
                    TimeSpan.FromMilliseconds(200.0)
                    TimeSpan.FromMilliseconds(400.0)
                    TimeSpan.FromMilliseconds(800.0)
                    TimeSpan.FromMilliseconds(1600.0)
                    TimeSpan.FromSeconds(2.0)
                    TimeSpan.FromSeconds(2.0)
                |]
        }

    /// A failed source and a mismatched GET share two retries, even across successful fills.
    [<TestCase("source,capacity,source,success", true)>]
    [<TestCase("source,source,source", false)>]
    [<TestCase("source,capacity,source,capacity,source", false)>]
    [<TestCase("source,capacity,bad-get,success", true)>]
    [<TestCase("bad-get,capacity,source,source", false)>]
    [<TestCase("source,bad-get,bad-get", false)>]
    let ``cache fill bounds source and integrity retries separately from capacity`` (sequence: string) (succeeds: bool) =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let bytes = [| 5uy; 8uy |]
            let replies = sequence.Split(',')
            let mutable preparations = 0
            let mutable posts = 0
            let mutable gets = 0
            let mutable timers = 0
            let delays = ResizeArray<TimeSpan>()

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun request token ->
                            task {
                                if request.RequestUri.AbsolutePath = "/fill-public-key" then
                                    return jsonResponse HttpStatusCode.OK cachePublicKey
                                elif request.Method = HttpMethod.Get then
                                    gets <- gets + 1

                                    if gets = 1 then return new HttpResponseMessage(HttpStatusCode.NotFound)
                                    elif replies[posts - 1] = "bad-get" then return zipResponse [| 5uy; 9uy |]
                                    else return zipResponse bytes
                                else
                                    let! body = request.Content.ReadAsStringAsync(token)
                                    posts <- posts + 1
                                    body |> should contain $"permit-{posts}"

                                    match replies[posts - 1] with
                                    | "bad-get"
                                    | "success" -> return new HttpResponseMessage(HttpStatusCode.NoContent)
                                    | "capacity" -> return jsonResponse HttpStatusCode.TooManyRequests { Code = "CacheFillCapacityExceeded"; Detail = "Full." }
                                    | _ ->
                                        return jsonResponse HttpStatusCode.ServiceUnavailable { Code = "CacheSourceUnavailable"; Detail = $"Failure {posts}." }
                            }
                    Prepare =
                        fun _ ->
                            preparations <- preparations + 1
                            let value = createPreparation repositoryId directoryVersionId $"permit-{preparations}" bytes
                            Task.FromResult(Ok(GraceReturnValue.Create value "source"))
                    StartTimer =
                        fun () ->
                            timers <- timers + 1
                            fun () -> TimeSpan.Zero
                    Delay =
                        fun delay _ ->
                            delays.Add(delay)
                            Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset.UnixEpoch
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "source"
                    CancellationToken.None
                    readBytes

            posts |> should equal replies.Length
            preparations |> should equal posts
            timers |> should equal 1
            delays.Count |> should equal (posts - 1)

            let mismatches =
                replies
                |> Array.filter ((=) "bad-get")
                |> Array.length

            gets
            |> should equal (1 + mismatches + (if succeeds then 1 else 0))

            delays[0]
            |> should equal (TimeSpan.FromMilliseconds(100.0))

            match result with
            | Ok actual when succeeds -> actual |> should equal bytes
            | Error error when not succeeds && Array.last replies = "bad-get" ->
                error.Error
                |> should contain "BLAKE3 verification failed"
            | Error error when not succeeds ->
                error.Error
                |> should contain $"CacheSourceUnavailable: Failure {posts}."
            | _ -> Assert.Fail($"Unexpected result for {sequence}.")
        }

    /// Only the agreed status and problem code together permit a retry.
    [<TestCase(429, "CacheRecoveryRequired")>]
    [<TestCase(429, "CacheSourceUnavailable")>]
    [<TestCase(503, "CacheFillCapacityExceeded")>]
    [<TestCase(503, "CacheArtifactGrantValidationKeyUnavailable")>]
    let ``cache fill does not retry other problem codes`` (status: int) (code: string) =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let mutable requestNumber = 0
            let mutable preparationCount = 0
            let mutable delayCount = 0

            let preparation = createPreparation repositoryId directoryVersionId "permit-terminal" [| 1uy |]

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun request _ ->
                            task {
                                requestNumber <- requestNumber + 1

                                match requestNumber with
                                | 1 -> return jsonResponse HttpStatusCode.OK cachePublicKey
                                | 2 -> return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | 3 -> return jsonResponse (enum<HttpStatusCode> status) { Code = code; Detail = "Terminal." }
                                | other -> return raise (InvalidOperationException($"Unexpected Cache request {other}."))
                            }
                    Prepare =
                        fun _ ->
                            preparationCount <- preparationCount + 1
                            Task.FromResult(Ok(GraceReturnValue.Create preparation "cache-terminal"))
                    StartTimer = fun () -> fun () -> TimeSpan.Zero
                    Delay =
                        fun _ _ ->
                            delayCount <- delayCount + 1
                            Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-terminal"
                    CancellationToken.None
                    (fun _ -> Task.FromResult())

            match result with
            | Ok _ -> Assert.Fail("Expected a terminal fill error.")
            | Error error -> error.Error |> should contain code

            preparationCount |> should equal 1
            delayCount |> should equal 0
            requestNumber |> should equal 3
        }

    /// Neither retry starts another permit attempt after the monotonic 60-second budget expires.
    [<TestCase(429, "CacheFillCapacityExceeded")>]
    [<TestCase(503, "CacheSourceUnavailable")>]
    let ``cache fill stops at the monotonic retry budget`` (status: int) (code: string) =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let mutable requestNumber = 0
            let mutable preparationCount = 0
            let mutable elapsed = TimeSpan.FromMilliseconds(59950.0)
            let delays = ResizeArray<TimeSpan>()

            let preparation = createPreparation repositoryId directoryVersionId "permit-budget" [| 1uy |]

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun _ _ ->
                            task {
                                requestNumber <- requestNumber + 1

                                match requestNumber with
                                | 1 -> return jsonResponse HttpStatusCode.OK cachePublicKey
                                | 2 -> return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | 3 -> return jsonResponse (enum<HttpStatusCode> status) { Code = code; Detail = "Retry." }
                                | other -> return raise (InvalidOperationException($"Unexpected Cache request {other}."))
                            }
                    Prepare =
                        fun _ ->
                            preparationCount <- preparationCount + 1
                            Task.FromResult(Ok(GraceReturnValue.Create preparation "cache-budget"))
                    StartTimer = fun () -> fun () -> elapsed
                    Delay =
                        fun delay _ ->
                            delays.Add(delay)
                            elapsed <- elapsed + delay
                            Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-budget"
                    CancellationToken.None
                    (fun _ -> Task.FromResult())

            match result with
            | Ok _ -> Assert.Fail("Expected Cache fill retry budget failure.")
            | Error error ->
                error.Error |> should contain code

                error.Error
                |> should contain "expired after 60 seconds"

            preparationCount |> should equal 1
            requestNumber |> should equal 3

            delays
            |> Seq.toArray
            |> should equal [| TimeSpan.FromMilliseconds(50.0) |]
        }

    /// A retry whose Server preparation consumes the remaining budget never reaches another Cache fill.
    [<Test>]
    let ``cache fill does not post when retry preparation crosses the deadline`` () =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let mutable requestNumber = 0
            let mutable preparationCount = 0
            let mutable elapsed = TimeSpan.Zero
            let delays = ResizeArray<TimeSpan>()

            let preparationForPermit permit = createPreparation repositoryId directoryVersionId permit [| 1uy |]

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun _ _ ->
                            task {
                                requestNumber <- requestNumber + 1

                                match requestNumber with
                                | 1 -> return jsonResponse HttpStatusCode.OK cachePublicKey
                                | 2 -> return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | 3 ->
                                    return
                                        jsonResponse
                                            HttpStatusCode.TooManyRequests
                                            { Code = "CacheFillCapacityExceeded"; Detail = "Distinct fill capacity is full." }
                                | other -> return raise (InvalidOperationException($"Unexpected Cache request {other}."))
                            }
                    Prepare =
                        fun _ ->
                            preparationCount <- preparationCount + 1

                            if preparationCount = 2 then elapsed <- TimeSpan.FromSeconds(60.0)

                            Task.FromResult(Ok(GraceReturnValue.Create (preparationForPermit $"permit-{preparationCount}") "cache-late-preparation"))
                    StartTimer = fun () -> fun () -> elapsed
                    Delay =
                        fun delay _ ->
                            delays.Add(delay)
                            elapsed <- elapsed + delay
                            Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-late-preparation"
                    CancellationToken.None
                    (fun _ -> Task.FromResult())

            match result with
            | Ok _ -> Assert.Fail("Expected Cache fill retry budget failure.")
            | Error error ->
                error.Error
                |> should contain "expired after 60 seconds"

            preparationCount |> should equal 2
            requestNumber |> should equal 3

            delays
            |> Seq.toArray
            |> should equal [| TimeSpan.FromMilliseconds(100.0) |]
        }

    /// Cancellation promptly detaches Connect from an unfinished Server preparation without starting later effects.
    [<Test>]
    let ``cache fill cancellation detaches from in-flight preparation`` () =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let mutable requestNumber = 0
            let mutable zipStagingCount = 0
            let mutable workingDirectoryUpdateCount = 0
            use cancellation = new CancellationTokenSource()

            let preparationStarted = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let preparationCompletion =
                TaskCompletionSource<Result<GraceReturnValue<DirectoryVersionZipPreparation>, GraceError>>(TaskCreationOptions.RunContinuationsAsynchronously)

            let preparation = createPreparation repositoryId directoryVersionId "permit-cancelled" [| 1uy |]

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun _ _ ->
                            task {
                                requestNumber <- requestNumber + 1

                                match requestNumber with
                                | 1 -> return jsonResponse HttpStatusCode.OK cachePublicKey
                                | 2 -> return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | other -> return raise (InvalidOperationException($"Unexpected Cache request {other}."))
                            }
                    Prepare =
                        fun _ ->
                            preparationStarted.SetResult()
                            preparationCompletion.Task
                    StartTimer = fun () -> fun () -> TimeSpan.Zero
                    Delay = fun _ _ -> Task.CompletedTask
                    UtcNow = fun () -> DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)
                }

            let operation =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-cancelled-preparation"
                    cancellation.Token
                    (fun _ ->
                        zipStagingCount <- zipStagingCount + 1
                        workingDirectoryUpdateCount <- workingDirectoryUpdateCount + 1
                        Task.FromResult())

            do! preparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(1.0))
            cancellation.Cancel()

            let! completion =
                task {
                    try
                        let! _ = operation.WaitAsync(TimeSpan.FromSeconds(1.0))
                        return Ok()
                    with
                    | ex -> return Error ex
                }

            match completion with
            | Error (:? OperationCanceledException) -> ()
            | Error ex -> Assert.Fail($"Expected prompt cancellation, got {ex.GetType().Name}: {ex.Message}")
            | Ok () -> Assert.Fail("Expected Cache preparation cancellation.")

            preparationCompletion.SetResult(Ok(GraceReturnValue.Create preparation "cache-cancelled-preparation"))
            do! Task.Yield()

            requestNumber |> should equal 1
            zipStagingCount |> should equal 0
            workingDirectoryUpdateCount |> should equal 0
        }

    /// Exercise Connect, the fill coordinator and storage together. Only Server replies and HTTP transport are synthetic.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``Connect repairs a ZIP with a fresh grant or cancels during mismatch backoff`` (cancel: bool) =
        task {
            let repository = Guid.NewGuid()
            let version = Guid.NewGuid()
            use buffer = new MemoryStream()

            do
                use archive = new ZipArchive(buffer, ZipArchiveMode.Create, true)
                use writer = new StreamWriter(archive.CreateEntry("example.txt").Open())
                writer.Write("verified content")

            let bytes = buffer.ToArray()
            let original = createPreparation repository version "permit-1" bytes
            let artifact = original.Artifact

            let tuple =
                {
                    Kind = CacheArtifactGrantContract.ArtifactKind
                    CanonicalIdentity = CacheArtifactStore.canonicalIdentity artifact.RepositoryId artifact.DirectoryVersionId artifact.Blake3Hash
                    RepositoryId = artifact.RepositoryId
                    DirectoryVersionId = artifact.DirectoryVersionId
                    ExpectedBlake3 = artifact.Blake3Hash
                }

            let root = Directory.CreateTempSubdirectory("connect-repair-")
            let database = Path.Combine(root.FullName, "cache.db")

            let store =
                match CacheStore.openStore database with
                | Opened store -> store
                | CacheDatabaseInUse -> failwith "The isolated Cache database is already in use."

            try
                let artifacts = CacheArtifactStore.create store (Path.Combine(root.FullName, "managed"))
                use initial = new MemoryStream(bytes, false)

                CacheArtifactStore.commit artifacts tuple initial
                |> should equal Filled

                let path = CacheArtifactStore.finalPathForTest artifacts tuple
                let damaged = Array.copy bytes
                damaged[0] <- damaged[0] ^^^ 1uy
                File.WriteAllBytes(path, damaged)
                let mutable sources = 0
                let mutable preparations = 0
                let mutable posts = 0
                let mutable gets = 0
                let mutable consumed = 0
                let mutable now = original.ArtifactGrantExpiresAt.AddSeconds(-1.0)
                use cancellation = new CancellationTokenSource()

                use handler =
                    { new HttpMessageHandler() with
                        override _.SendAsync(request, _) =
                            task {
                                match request.RequestUri.AbsolutePath with
                                | "/cache/redeemDirectoryVersionZipFill" ->
                                    let source = { Artifact = artifact; SourceUri = "https://source.invalid/file.zip"; SourceExpiresAt = now.AddMinutes(5.0) }
                                    return jsonResponse HttpStatusCode.OK (GraceReturnValue.Create source "repair")
                                | "/file.zip" ->
                                    sources <- sources + 1

                                    if sources = 1 then
                                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                                    else
                                        now <- original.ArtifactGrantExpiresAt
                                        return zipResponse bytes
                                | route -> return failwith $"Unexpected route {route}."
                            }
                    }

                use client = new HttpClient(handler, false)
                use key = CacheProcessKey.Create()
                use coordinator = new CacheFillCoordinator(artifacts, key, Uri("https://server.invalid/"), client, 1)

                let dependencies: ConnectCache.Dependencies =
                    {
                        Prepare =
                            fun _ ->
                                preparations <- preparations + 1
                                let value = createPreparation repository version $"permit-{preparations}" bytes
                                let prepared = { value with ArtifactGrantExpiresAt = now.AddSeconds(1.0) }
                                Task.FromResult(Ok(GraceReturnValue.Create prepared "repair"))
                        Send =
                            fun request token ->
                                task {
                                    if request.RequestUri.AbsolutePath = "/fill-public-key" then
                                        return jsonResponse HttpStatusCode.OK key.PublicJwk
                                    elif request.Method = HttpMethod.Post then
                                        posts <- posts + 1
                                        let! fill = request.Content.ReadFromJsonAsync<Grace.Cache.CacheFillRequest>(Constants.JsonSerializerOptions, token)
                                        fill.Permit |> should equal $"permit-{posts + 1}"

                                        match! coordinator.Fill(artifact.RepositoryId, artifact.DirectoryVersionId, fill.Permit, token) with
                                        | Ok _ -> return new HttpResponseMessage(HttpStatusCode.NoContent)
                                        | Error SourceUnavailable ->
                                            return jsonResponse HttpStatusCode.ServiceUnavailable { Code = "CacheSourceUnavailable"; Detail = "retry" }
                                        | Error error -> return failwith $"Unexpected fill error {error}."
                                    else
                                        gets <- gets + 1

                                        request.Headers.Authorization.Parameter
                                        |> should equal (if gets = 1 then "grant-permit-1" else "grant-permit-4")

                                        match CacheArtifactStore.locateForGet artifacts tuple with
                                        | Ok stream -> return new HttpResponseMessage(HttpStatusCode.OK, Content = new StreamContent(stream))
                                        | Error error -> return failwith $"Unexpected GET error {error}."
                                }
                        StartTimer = fun () -> fun () -> TimeSpan.Zero
                        Delay =
                            fun _ token ->
                                if cancel then cancellation.Cancel()
                                Task.Delay(TimeSpan.Zero, token)
                        UtcNow = fun () -> now
                    }

                /// Consumption must start at the beginning of the verified archive.
                let consume (stream: Stream) =
                    task {
                        consumed <- consumed + 1
                        stream.Position |> should equal 0L
                        use archive = new ZipArchive(stream, ZipArchiveMode.Read, true)
                        use reader = new StreamReader(archive.GetEntry("example.txt").Open())
                        return! reader.ReadToEndAsync()
                    }

                try
                    let! result =
                        ConnectCache.useVerifiedZipWith
                            dependencies
                            (Uri("http://localhost:5341/"))
                            artifact.RepositoryId
                            artifact.DirectoryVersionId
                            "repair"
                            cancellation.Token
                            consume

                    if cancel then Assert.Fail("Expected cancellation during mismatch recovery.")

                    match result with
                    | Ok content -> content |> should equal "verified content"
                    | Error error -> Assert.Fail(error.Error)
                with
                | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()

                (preparations, gets, posts, sources, consumed)
                |> should equal (if cancel then (1, 1, 0, 0, 0) else (4, 2, 2, 2, 1))

                File.ReadAllBytes(path)
                |> should equal (if cancel then damaged else bytes)
            finally
                use connection = CacheStore.openConnection database
                connection.Close()
                Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection)
                CacheStore.disposeStore store
                root.Delete(true)
        }

    /// An expired grant is replaced before the required independent post-fill GET.
    [<Test>]
    let ``post-fill Cache GET failure is terminal without consuming ZIP bytes`` () =
        task {
            let repositoryId = Guid.NewGuid()
            let directoryVersionId = Guid.NewGuid()
            let mutable requestNumber = 0
            let mutable preparationCount = 0
            let mutable consumed = false
            let mutable now = DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero)

            let firstPreparation = createPreparation repositoryId directoryVersionId "permit-post-fill" [| 1uy |]
            let replacementPreparation = createPreparation repositoryId directoryVersionId "permit-replacement" [| 1uy |]

            let dependencies: ConnectCache.Dependencies =
                {
                    Send =
                        fun request _ ->
                            task {
                                requestNumber <- requestNumber + 1

                                match requestNumber with
                                | 1 -> return jsonResponse HttpStatusCode.OK cachePublicKey
                                | 2 -> return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | 3 ->
                                    now <- DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero)
                                    return new HttpResponseMessage(HttpStatusCode.NoContent)
                                | 4 ->
                                    request.Headers.Authorization.Parameter
                                    |> should equal replacementPreparation.ArtifactGrant

                                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                                | other -> return raise (InvalidOperationException($"Unexpected Cache request {other}."))
                            }
                    Prepare =
                        fun _ ->
                            preparationCount <- preparationCount + 1

                            let preparation = if preparationCount = 1 then firstPreparation else replacementPreparation

                            Task.FromResult(Ok(GraceReturnValue.Create preparation "cache-post-fill"))
                    StartTimer = fun () -> fun () -> TimeSpan.Zero
                    Delay = fun _ _ -> Task.CompletedTask
                    UtcNow = fun () -> now
                }

            let! result =
                ConnectCache.useVerifiedZipWith
                    dependencies
                    (Uri("http://localhost:5341/"))
                    (string repositoryId)
                    (string directoryVersionId)
                    "cache-post-fill"
                    CancellationToken.None
                    (fun _ ->
                        consumed <- true
                        Task.FromResult())

            match result with
            | Ok _ -> Assert.Fail("Expected the failed post-fill Cache GET to be terminal.")
            | Error error ->
                error.Error
                |> should contain "Post-fill Cache GET"

            requestNumber |> should equal 4
            preparationCount |> should equal 2
            consumed |> should equal false
        }
