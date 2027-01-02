namespace Grace.Server.Tests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Grace.Server.Tests.Services
open Grace.Server.Tests.ZipDownloadTests
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Cache
open Grace.Shared.Utilities
open Grace.Types.ArtifactGrant
open Grace.Types.Common
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.Data.Sqlite
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NUnit.Framework

/// One request a counting proxy forwarded, with the response body bytes it carried back and the first byte it asked
/// for, so a ranged object-storage read can be told apart from the start of a download.
type ForwardedRequest = { Method: string; Path: string; Status: int; ResponseBytes: int64; RangeStart: int64 option }

/// Forwards loopback HTTP to one upstream and records every request, so the Connect tracer can count what each hop
/// sent. `rewrite` changes JSON and download URI response bodies; the tracer uses it to send object-storage URIs through another
/// counting proxy, so every ZIP byte read from object storage is counted against the process that read it.
type CountingProxy(upstream: Uri, rewrite: string -> string, ?expectedDownloadReference: Guid) =
    let downloadMatches = ConcurrentQueue<bool>()
    let mutable beforeRequest: string -> Task<unit> = fun _ -> Task.FromResult()
    let client = new HttpClient(new SocketsHttpHandler(AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None), true)
    let requests = ConcurrentQueue<ForwardedRequest>()
    let builder = WebApplication.CreateBuilder()

    do builder.WebHost.UseUrls("http://127.0.0.1:0") |> ignore

    do builder.Logging.ClearProviders() |> ignore
    let app = builder.Build()
    let mutable baseAddress: Uri = null

    /// Request headers that belong to one hop, plus Accept-Encoding so JSON bodies arrive uncompressed for `rewrite`.
    static let hopHeaders =
        set
            [
                "host"
                "content-length"
                "transfer-encoding"
                "connection"
                "accept-encoding"
            ]

    /// Reads the first byte a ranged GET asks for, from Range or the Azure Blob x-ms-range header.
    static let rangeStart (context: Microsoft.AspNetCore.Http.HttpContext) =
        [ "x-ms-range"; "Range" ]
        |> List.tryPick (fun name ->
            let value = string context.Request.Headers[name]

            if value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) then
                match Int64.TryParse(value.Substring(6).Split('-')[0]) with
                | true, start -> Some start
                | _ -> None
            else
                None)

    /// Copies the caller's request headers onto the forwarded request, leaving out hop headers.
    static let copyRequestHeaders (context: Microsoft.AspNetCore.Http.HttpContext) (forward: HttpRequestMessage) =
        for header in context.Request.Headers do
            if not (hopHeaders.Contains(header.Key.ToLowerInvariant())) then
                let values = header.Value.ToArray()

                if
                    not (forward.Headers.TryAddWithoutValidation(header.Key, values))
                    && not (isNull forward.Content)
                then
                    forward.Content.Headers.TryAddWithoutValidation(header.Key, values) |> ignore

    /// Copies the upstream response headers onto the caller's response, leaving out Content-Length when the body changes.
    static let copyResponseHeaders (response: HttpResponseMessage) (context: Microsoft.AspNetCore.Http.HttpContext) bodyChanges =
        let headers = Seq.append response.Headers (if isNull response.Content then Seq.empty else response.Content.Headers)

        for header in headers do
            let name = header.Key.ToLowerInvariant()

            if
                name <> "transfer-encoding"
                && name <> "connection"
                && not (bodyChanges && name = "content-length")
            then
                context.Response.Headers[header.Key] <- Microsoft.Extensions.Primitives.StringValues(Seq.toArray header.Value)

    /// Forwards one request to the upstream and records what it carried back.
    let forward (context: Microsoft.AspNetCore.Http.HttpContext) : Task =
        task {
            let relative =
                context.Request.Path.ToUriComponent()
                + context.Request.QueryString.ToUriComponent()

            // The path goes upstream exactly as it arrived. Resolving it against the upstream instead would read a path
            // like `//owner/Get` as a host name.
            use request = new HttpRequestMessage(HttpMethod(context.Request.Method), Uri(upstream.GetLeftPart(UriPartial.Authority) + relative))

            if context.Request.Method <> "GET" && context.Request.Method <> "HEAD" then
                use buffer = new MemoryStream()
                do! context.Request.Body.CopyToAsync(buffer)
                let bytes = buffer.ToArray()
                request.Content <- new ByteArrayContent(bytes)

                // Compare only the download ID. Never retain the body or authentication headers.
                match expectedDownloadReference with
                | Some expected when context.Request.Path.Value.Equals("/storage/getDownloadUri", StringComparison.OrdinalIgnoreCase) ->
                    use json = JsonDocument.Parse(ReadOnlyMemory<byte>(bytes))
                    downloadMatches.Enqueue(json.RootElement.GetProperty("ReferenceId").GetGuid() = expected)
                | _ -> ()

            copyRequestHeaders context request
            do! beforeRequest (string context.Request.Path)
            use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            context.Response.StatusCode <- int response.StatusCode

            let isJson =
                not (isNull response.Content)
                && not (isNull response.Content.Headers.ContentType)
                && response.Content.Headers.ContentType.MediaType.Contains("json", StringComparison.OrdinalIgnoreCase)

            // File downloads return a plain URI. Count them through the same proxy as ZIP downloads.
            let rewriteBody =
                isJson
                || (response.IsSuccessStatusCode
                    && context.Request.Path.Value.EndsWith("DownloadUri", StringComparison.OrdinalIgnoreCase))

            copyResponseHeaders response context rewriteBody
            let mutable total = 0L

            if rewriteBody then
                let! body = response.Content.ReadAsStringAsync()
                let bytes = Encoding.UTF8.GetBytes(rewrite body)
                do! context.Response.Body.WriteAsync(bytes, 0, bytes.Length)
                total <- int64 bytes.Length
            elif context.Request.Method <> "HEAD" && not (isNull response.Content) then
                use! body = response.Content.ReadAsStreamAsync()
                let buffer = Array.zeroCreate<byte> 81920
                let mutable read = 1

                while read > 0 do
                    let! count = body.ReadAsync(buffer, 0, buffer.Length)
                    read <- count

                    if count > 0 then
                        do! context.Response.Body.WriteAsync(buffer, 0, count)
                        total <- total + int64 count

            requests.Enqueue
                {
                    Method = context.Request.Method
                    Path = string context.Request.Path
                    Status = int response.StatusCode
                    ResponseBytes = total
                    RangeStart = rangeStart context
                }
        }

    do app.Run(Microsoft.AspNetCore.Http.RequestDelegate(forward))

    /// Starts listening on a port the OS picks and records the bound address.
    member _.StartAsync() =
        task {
            do! app.StartAsync()

            let address =
                app.Services
                    .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                    .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()
                    .Addresses
                |> Seq.head

            baseAddress <- Uri(address.TrimEnd('/') + "/")
        }

    /// The proxy's own address, with a trailing slash.
    member _.BaseAddress = baseAddress

    /// The proxy's own address as scheme and authority, with no trailing slash.
    member _.Authority = baseAddress.GetLeftPart(UriPartial.Authority)

    /// Every request forwarded since the last Clear, in arrival order.
    member _.Requests = requests.ToArray()

    /// Lets a hosted test change its own permissions at a selected request.
    member _.BeforeRequest
        with set callback = beforeRequest <- callback

    /// Forgets the recorded requests, so the next measurement starts from zero.
    member _.Clear() =
        requests.Clear()
        downloadMatches.Clear()

    /// One comparison per download request when the caller supplied an expected ReferenceId.
    member _.DownloadMatches = downloadMatches.ToArray()

    interface IDisposable with
        member _.Dispose() =
            app.StopAsync().GetAwaiter().GetResult()

            (app :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()

            client.Dispose()

/// What one `grace connect` cost: elapsed time, requests to each service, and ZIP reads from object storage.
type ConnectMeasurement =
    {
        Mode: string
        ElapsedMilliseconds: int64
        CliServerRequests: int
        CliCacheRequests: int
        CacheServerRequests: int
        CliZipDownloads: int
        CliZipBytes: int64
        CacheZipDownloads: int
        CacheZipBytes: int64
        ObjectStorageRequests: int
    }

/// Keeps the Cache connect tracer's baseline table where CI shows it: the GitHub job summary, when the run names one.
module CacheConnectTracerSummary =

    /// The variable GitHub Actions sets to the file behind a job's summary page.
    [<Literal>]
    let StepSummaryVariable = "GITHUB_STEP_SUMMARY"

    /// Appends the table to the file `getVariable StepSummaryVariable` names, and does nothing when it names none. It
    /// never throws: a summary that can't be written mustn't fail or skip the tracer.
    let appendToStepSummary (getVariable: string -> string) (table: string) =
        try
            match getVariable StepSummaryVariable with
            | path when not (String.IsNullOrWhiteSpace path) -> File.AppendAllText(path, table + Environment.NewLine + Environment.NewLine)
            | _ -> ()
        with _ ->
            ()

/// Exercises the supported development topology through real Cache, Server, Actor, and Blob boundaries.
[<Parallelizable(ParallelScope.Self)>]
[<TestFixture>]
type CacheServerIntegrationTests() =

    /// Creates a valid P-256 public JWK for preparation-only integration cases.
    let createPublicJwk () =
        use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
        publicJwk key

    /// Creates a Server client for the caller whose access is bound into the permit.
    let createCallerClient (userId: string) =
        let client = PublishedAnswerCheck.CreateClient Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Grants or revokes the repository reader role through the running Server authorization boundary.
    let changePrincipalReaderRole principalType grant userId repositoryId =
        task {
            let! response =
                if grant then
                    let parameters = Parameters.Access.GrantRoleParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.PrincipalType <- principalType
                    parameters.PrincipalId <- userId
                    parameters.ScopeKind <- "repo"
                    parameters.RoleId <- "RepositoryReader"
                    parameters.Source <- "cache-integration-test"
                    parameters.CorrelationId <- generateCorrelationId ()
                    Client.PostAsync("/authorize/grant-role", createJsonContent parameters)
                else
                    let parameters = Parameters.Access.RevokeRoleParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.PrincipalType <- principalType
                    parameters.PrincipalId <- userId
                    parameters.ScopeKind <- "repo"
                    parameters.RoleId <- "RepositoryReader"
                    parameters.CorrelationId <- generateCorrelationId ()
                    Client.PostAsync("/authorize/revoke-role", createJsonContent parameters)

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Content.ReadAsStringAsync().Result)
        }

    /// Changes the individual reader assignment used by permit tests.
    let changeReaderRole = changePrincipalReaderRole "User"

    /// Names the file where a disposable Cache process records the address it bound.
    let cacheAddressFile root = Path.Combine(root, "cache.address")

    /// Starts one disposable Cache process on port 0, so the OS picks its port at bind time, pointed at the given
    /// Grace Server address.
    let startCacheFor (serverUri: string) root =
        let assembly = typeof<Grace.Cache.Program>.Assembly.Location
        let info = ProcessStartInfo("dotnet", $"\"{assembly}\"")
        info.UseShellExecute <- false
        info.CreateNoWindow <- true
        // Nothing reads the Cache's console, so it isn't redirected: a full pipe would stall the process.
        info.RedirectStandardOutput <- false
        info.RedirectStandardError <- false
        info.Environment["Cache__DatabasePath"] <- Path.Combine(root, "cache.db")
        info.Environment["Cache__ManagedRoot"] <- Path.Combine(root, "managed")
        info.Environment["GRACE_SERVER_URI"] <- serverUri
        info.Environment["ASPNETCORE_URLS"] <- "http://127.0.0.1:0"

        info.Environment[Constants.EnvironmentVariables.GraceListenAddressFile] <- cacheAddressFile root

        Process.Start(info)

    /// Starts one disposable Cache process pointed at the Aspire-hosted Grace Server.
    let startCache root = startCacheFor graceServerBaseAddress root

    /// Points the client at the address the Cache process recorded once it bound, and fails if the process exits first.
    let useRecordedCacheAddress root (cache: Process) (client: HttpClient) =
        task {
            let addressFile = cacheAddressFile root
            let mutable address = tryReadListenAddress addressFile
            let mutable attempts = 0

            while address.IsNone && attempts < 600 do
                if cache.HasExited then
                    failwith $"Grace Cache exited with code {cache.ExitCode} before it recorded the address it bound."

                attempts <- attempts + 1
                do! Task.Delay(100)
                address <- tryReadListenAddress addressFile

            match address with
            | Some uri -> client.BaseAddress <- uri
            | None -> failwith "Grace Cache did not record the address it bound within 60 seconds."
        }

    /// Waits until the Cache public-key route is reachable.
    let waitForCache (client: HttpClient) =
        task {
            let mutable ready = false
            let mutable attempts = 0

            while not ready && attempts < 100 do
                attempts <- attempts + 1

                try
                    use! response = client.GetAsync("/fill-public-key")
                    ready <- response.IsSuccessStatusCode
                with :? HttpRequestException ->
                    do! Task.Delay(100)

            if not ready then
                failwith "Grace Cache did not become ready for the cross-service tracer."
        }

    /// Finds the CLI that the test project's build placed beside its own output, for the same configuration and target.
    let graceCliAssembly () =
        let testOutput = DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        let targetFramework = testOutput.Name
        let configuration = testOutput.Parent.Name

        let path = Path.GetFullPath(Path.Combine(testOutput.FullName, "..", "..", "..", "..", "Grace.CLI", "bin", configuration, targetFramework, "grace.dll"))

        if not (File.Exists path) then
            failwith $"The Grace CLI build output was not found at {path}."

        path

    /// Stops a process the test started, if it's still running, and waits until it has exited.
    let stopProcess (started: Process) =
        if not (isNull started) then
            if not started.HasExited then
                started.Kill(entireProcessTree = true)

            if not (started.WaitForExit(TimeSpan.FromSeconds(30.0))) then
                failwith $"Process {started.Id} did not exit within 30 seconds after it was stopped."

    /// Deletes a temporary folder the test created, leaving it only if something still holds a file in it.
    let deleteTree (path: string) =
        try
            if Directory.Exists path then
                Directory.Delete(path, true)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

    /// Reads all staged and complete entries without creating a database or retaining a pooled file handle.
    let cacheEntries root =
        let settings = SqliteConnectionStringBuilder(DataSource = Path.Combine(root, "cache.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false)
        use connection = new SqliteConnection(settings.ToString())
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT artifact_key, state FROM cache_artifact_states ORDER BY artifact_key"
        use reader = command.ExecuteReader()

        [|
            while reader.Read() do
                yield reader.GetString(0), reader.GetString(1)
        |]

    /// Runs the real CLI with the test's PAT, Server and optional Cache address scoped to the child process.
    let runGraceWithCache (cacheUri: Uri option) (token: string) (serverUri: string) workingDirectory (arguments: string array) =
        task {
            let info = ProcessStartInfo("dotnet")
            info.WorkingDirectory <- workingDirectory
            info.UseShellExecute <- false
            info.CreateNoWindow <- true
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true

            info.Environment[Constants.EnvironmentVariables.GraceToken] <- token

            info.Environment[Constants.EnvironmentVariables.GraceServerUri] <- serverUri

            match cacheUri with
            | Some uri -> info.Environment["GRACE_CACHE_URI"] <- string uri
            | None -> info.Environment.Remove("GRACE_CACHE_URI") |> ignore

            Grace.CLI.Tests.TestUserDirectory.addTo info
            info.ArgumentList.Add(graceCliAssembly ())
            arguments |> Array.iter info.ArgumentList.Add
            use cli = new Process(StartInfo = info)
            let stopwatch = Stopwatch.StartNew()

            if not (cli.Start()) then
                invalidOp "The Grace CLI process did not start."

            let standardOutput = cli.StandardOutput.ReadToEndAsync()
            let standardError = cli.StandardError.ReadToEndAsync()
            use timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3.0))

            try
                do! cli.WaitForExitAsync(timeout.Token)
            with :? OperationCanceledException ->
                stopProcess cli
                failwith $"""grace {String.Join(' ', arguments)} did not finish within three minutes."""

            stopwatch.Stop()
            let! output = standardOutput
            let! error = standardError
            return cli.ExitCode, output + error, stopwatch.ElapsedMilliseconds
        }

    /// Runs the CLI without inheriting the machine's Cache address.
    let runGrace = runGraceWithCache None

    /// Runs one `grace` command and fails the test with its output unless it succeeds.
    let requireGrace cacheUri token serverUri workingDirectory arguments =
        task {
            let! exitCode, output, elapsed = runGraceWithCache cacheUri token serverUri workingDirectory arguments
            Assert.That(exitCode, Is.EqualTo(0), $"""grace {String.Join(' ', (arguments: string array))}{Environment.NewLine}{output}""")
            return elapsed
        }

    /// Creates a personal access token for the fixture user, so CLI processes act as the user who owns the test data.
    let createTokenAsync () =
        task {
            let parameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            parameters.TokenName <- $"cache-connect-tracer-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/authenticate/token/create", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Content.ReadAsStringAsync().Result)
            let! created = deserializeContent<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> response
            return created.ReturnValue.Token
        }

    /// Writes the tracer's repository content: text and binary files in nested directories, the same bytes on every
    /// run, and returns their total size.
    let writeTracerFiles source =
        let directories =
            [|
                ""
                "src"
                "src/App"
                "src/App/Core"
                "src/App/Core/Deep"
                "src/Lib"
                "docs"
                "docs/images"
                "assets/data"
            |]

        let random = Random(1203)
        let mutable total = 0L

        for index in 0..23 do
            let directory = directories[index % directories.Length]
            let size = 16 * 1024 * (1 + index % 8)

            let bytes, extension =
                if index % 2 = 0 then
                    let line = $"Line of tracer text for file {index}, kept compressible like source code.\n"

                    Encoding.UTF8.GetBytes(String.replicate (size / line.Length + 1) line)
                    |> Array.take size,
                    "txt"
                else
                    let bytes = Array.zeroCreate<byte> size
                    random.NextBytes(bytes)
                    bytes, "dat"

            let path = Path.Combine(source, directory, $"file{index:D2}.{extension}")

            Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore

            File.WriteAllBytes(path, bytes)
            total <- total + int64 bytes.Length

        total

    /// Maps each file's relative path in a working directory to its BLAKE3 hash, leaving out Grace's own .grace folder.
    let workingDirectoryHashes root =
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        |> Seq.map (fun path -> Path.GetRelativePath(root, path).Replace('\\', '/'), path)
        |> Seq.filter (fun (relative, _) -> not (relative.StartsWith(Constants.GraceConfigDirectory + "/", StringComparison.Ordinal)))
        |> Seq.map (fun (relative, path) -> relative, BranchServerTestHelpers.blake3Hex (File.ReadAllBytes(path)))
        |> Map.ofSeq

    /// Counts the ZIP downloads a process started through an object-storage proxy, and the ZIP bytes it read. Only a
    /// successful GET (200 or 206) reads ZIP bytes; a failed GET's body is an error, not part of the ZIP. A download is
    /// a successful GET that starts at byte 0; later ranged GETs continue the same download.
    let zipReads (proxy: CountingProxy) =
        let zipGets =
            proxy.Requests
            |> Array.filter (fun request ->
                request.Method = "GET"
                && (request.Status = 200 || request.Status = 206)
                && request.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))

        let downloads =
            zipGets
            |> Array.filter (fun request -> request.RangeStart |> Option.forall (fun start -> start = 0L))
            |> Array.length

        downloads, zipGets |> Array.sumBy (fun request -> request.ResponseBytes)

    /// Creates a public Repository with two separately readable files in one root, saved under a visible Reference.
    /// Returns the `docs` sibling's FileVersion, its bytes and that ReferenceId too, so a test can show that file stays
    /// readable when `src` is denied.
    let createZipRoot () =
        task {
            let repositoryId = string (Guid.NewGuid())
            let create = Parameters.Repository.CreateRepositoryParameters()
            create.OwnerId <- ownerId
            create.OrganizationId <- organizationId
            create.RepositoryId <- repositoryId
            create.RepositoryName <- $"Zip{Guid.NewGuid():N}"
            use! created = Client.PostAsync("/repository/create", createJsonContent create)
            created.EnsureSuccessStatusCode() |> ignore
            let visibility = Parameters.Repository.SetRepositoryVisibilityParameters()
            visibility.OwnerId <- ownerId
            visibility.OrganizationId <- organizationId
            visibility.RepositoryId <- repositoryId
            visibility.Visibility <- "Public"
            use! visible = Client.PostAsync("/repository/setVisibility", createJsonContent visibility)
            visible.EnsureSuccessStatusCode() |> ignore

            /// Uploads distinct content for each sibling.
            let upload (folder: string) =
                task {
                    let payload = Encoding.UTF8.GetBytes($"zip-{Guid.NewGuid():N}")

                    let file =
                        FileVersion.CreateWithHashes
                            (RelativePath $"{folder}/sample.txt")
                            (BranchServerTestHelpers.sha256Hex payload)
                            (BranchServerTestHelpers.blake3Hex payload)
                            String.Empty
                            false
                            (int64 payload.Length)

                    do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload file
                    return BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath folder) file, file, payload
                }

            let! child, _, _ = upload "src"
            let! sibling, siblingFile, siblingPayload = upload "docs"
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ child; sibling ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; sibling; root ]

            // Direct ZIP reads and per-file downloads both prove the root through a visible Reference.
            use! initial = BranchServerTestHelpers.getBranchByNameResponseAsync Client repositoryId Constants.InitialBranchName
            initial.EnsureSuccessStatusCode() |> ignore
            let! initialBranch = deserializeContent<GraceReturnValue<Grace.Types.Branch.BranchDto>> initial

            let! rootBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    Client
                    repositoryId
                    initialBranch.ReturnValue
                    $"ZipRoot{Guid.NewGuid():N}"
                    "Public"
                    "RepositoryOwned"

            let! rootBranch = BranchServerTestHelpers.waitForBranchAsync repositoryId rootBranchId
            use! saved = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId rootBranch root.DirectoryVersionId root.Sha256Hash
            saved.EnsureSuccessStatusCode() |> ignore
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{rootBranch.BranchId}"
            return repositoryId, child, root, rootBranch.BranchId, (siblingFile, siblingPayload, savedBranch.LatestSave.ReferenceId)
        }

    /// Reads one permitted file's bytes through `/storage/getDownloadUri`, the per-file route Switch and Rebase use,
    /// which checks PathRead on that one path.
    let downloadPermittedFile (caller: HttpClient) repositoryId (referenceId: ReferenceId) (file: FileVersion) =
        task {
            let parameters = Parameters.Storage.GetDownloadUriParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ReferenceId <- referenceId
            parameters.RelativePath <- file.RelativePath
            parameters.Sha256Hash <- file.Sha256Hash
            parameters.Blake3Hash <- file.Blake3Hash
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = caller.PostAsync("/storage/getDownloadUri", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "permitted file download URI")
            let! downloadUri = response.Content.ReadAsStringAsync()

            let! content = Azure.Storage.Blobs.BlobClient(Uri(downloadUri)).DownloadContentAsync()

            // The fixture stores files gzipped with `Content-Encoding: gzip`, as the CLI does.
            use compressed = content.Value.Content.ToStream()
            use gzip = new Compression.GZipStream(compressed, Compression.CompressionMode.Decompress)
            use plain = new MemoryStream()
            do! gzip.CopyToAsync(plain)
            return plain.ToArray()
        }

    /// Builds a Cache preparation request, or a Direct ZIP request, for one root.
    let createZipRequest key repo directoryId prepare =
        let path, content =
            if prepare then
                let parameters = PrepareDirectoryVersionZipParameters()
                parameters.RepositoryId <- repo
                parameters.DirectoryVersionId <- string directoryId
                parameters.CachePublicKey <- key
                "/cache/prepareDirectoryVersionZip", createJsonContent parameters
            else
                let parameters = Parameters.DirectoryVersion.GetZipFileParameters()
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repo
                parameters.DirectoryVersionId <- string directoryId
                "/directory/getZipFile", createJsonContent parameters

        new HttpRequestMessage(HttpMethod.Post, (path: string), Content = content)

    /// Reads a ZIP answer's status and body without printing either. Direct denies with plain text.
    let readZipAnswer prepare (response: HttpResponseMessage) =
        task {
            if not prepare && response.StatusCode = HttpStatusCode.Forbidden then
                Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("text/plain"), "Direct denial")

            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Keep credentials out of assertion diagnostics even when an unexpected success occurs.
    let probeZip key (caller: HttpClient) repo directoryId prepare =
        task {
            use request = createZipRequest key repo directoryId prepare
            use! response = caller.SendAsync(request)
            return! readZipAnswer prepare response
        }

    /// Distinguishes access changes from other Cache failures without printing response values.
    let assertCacheDenial (label: string) (detail: string) (body: string) =
        let problem = deserialize<CacheProblem> body
        Assert.That(problem.Code = "CachePermitRedemptionFailed", Is.True, $"{label} code")
        Assert.That(problem.Detail = detail, Is.True, $"{label} detail")

    /// Inspect JSON property names only. Direct can also return plain text.
    let hasPermitProperty (body: string) =
        if body.TrimStart().StartsWith("{", StringComparison.Ordinal) then
            let mutable reader = Utf8JsonReader(ReadOnlySpan<byte>(Encoding.UTF8.GetBytes(body)))
            let mutable found = false

            while not found && reader.Read() do
                found <-
                    reader.TokenType = JsonTokenType.PropertyName
                    && String.Equals(reader.GetString(), "permit", StringComparison.OrdinalIgnoreCase)

            found
        else
            false

    /// Checks for disclosure and verifies the ordinary hidden response when visibility is lost.
    let assertZipRefusal (label: string) (expected: HttpStatusCode) (status: HttpStatusCode, body: string) =
        Assert.That(status, Is.EqualTo(expected), label)

        Assert.That(hasPermitProperty body, Is.False, $"{label} permit")

        for marker in [ "returnValue"; "artifactGrant"; "sourceUri"; "sig=" ] do
            Assert.That(body.Contains(marker, StringComparison.OrdinalIgnoreCase), Is.False, $"{label} {marker}")

        if status = HttpStatusCode.NotFound then
            let error = deserialize<GraceError> body

            Assert.That(
                error.Error = Grace.Server.Security.EntityNotFound.Message
                && error.Properties.Count = 0,
                Is.True,
                label
            )

    /// Applies one access change to a reader of `createZipRoot`'s Repository: `NoAccess` denies the caller's group one
    /// file and leaves its sibling readable; `RevokeRole` removes the reader's role.
    let changeZipAccess (change: string) (caller: HttpClient) userId groupId repositoryId =
        task {
            if change = "NoAccess" then
                do! PathPermissionTestHelpers.upsertPathPermissionAsync Client ownerId organizationId repositoryId "src/sample.txt" [ groupId, "NoAccess" ]
                let check = PathPermissionTestHelpers.checkPermissionAsync caller ownerId organizationId repositoryId "path" "PathRead"
                let! restricted = check "src/sample.txt"
                let! sibling = check "docs/sample.txt"

                match restricted, sibling with
                | Grace.Types.Authorization.Denied _, Grace.Types.Authorization.Allowed _ -> ()
                | _ -> Assert.Fail("Expected only src/sample.txt to be denied.")
            else
                do! changeReaderRole false userId repositoryId
        }

    /// The refusal code names the permit, but only a permit property discloses it.
    [<Test>]
    member _.CacheRefusalDistinguishesPermitPropertyFromProblemCode() =
        let problem = """{"code":"CachePermitRedemptionFailed","detail":"Repository access is required."}"""
        let disclosure = """{"code":"CachePermitRedemptionFailed","detail":"Repository access is required.","permit":"synthetic"}"""
        Assert.That(hasPermitProperty problem, Is.False, "ordinary Cache problem")
        Assert.That(hasPermitProperty disclosure, Is.True, "permit field")

    /// Verify the actual stored object independently of the CLI's gzip reader, which accepts a missing trailer.
    member private _.VerifyStoredCliText(id: Guid, expected: byte array) =
        task {
            let state = Option.get HostState
            let repositoryId = string id
            let root = Directory.CreateTempSubdirectory("grace-stored-gzip-").FullName
            let mutable keepRoot = false

            try
                let! token = createTokenAsync ()
                let config = GraceConfiguration()
                config.OwnerId <- Guid.Parse ownerId
                config.OrganizationId <- Guid.Parse organizationId
                config.ServerUri <- graceServerBaseAddress
                config.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                let directory = Directory.CreateDirectory(Path.Combine(root, Constants.GraceConfigDirectory))
                saveConfigFile (Path.Combine(directory.FullName, Constants.GraceConfigFileName)) config

                let name = "notes.txt"
                File.WriteAllBytes(Path.Combine(root, name), expected)

                /// Keep CLI output out of the assertion, including any storage addresses.
                let run arguments =
                    task {
                        let! code, _, _ = runGrace token graceServerBaseAddress root arguments
                        Assert.That(code, Is.Zero, $"repository {arguments[1]} failed")
                    }

                do!
                    run
                        [|
                            "repository"
                            "create"
                            "--repository-name"
                            $"Gzip{id:N}"
                            "--repository-id"
                            repositoryId
                            "--owner-id"
                            ownerId
                            "--organization-id"
                            organizationId
                        |]

                do! run [| "repository"; "init" |]

                let file =
                    FileVersion.CreateWithHashes
                        (RelativePath name)
                        (BranchServerTestHelpers.sha256Hex expected)
                        (BranchServerTestHelpers.blake3Hex expected)
                        String.Empty
                        false
                        (int64 expected.Length)

                let! container = AspireTestHost.getAzureStorageContainerClientAsync state repositoryId
                Assert.That(container.Uri.IsLoopback, Is.True, "Expected the isolated Azurite endpoint.")
                let blob = container.GetBlobClient(StorageKeys.wholeFileContentObjectKey file)
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30.0))
                let! stored = blob.DownloadContentAsync(timeout.Token)
                let bytes = stored.Value.Content.ToArray()
                let path = Path.Combine(root, "stored.gz")
                File.WriteAllBytes(path, bytes)
                let start = ProcessStartInfo(TestContext.Parameters.Get("GzipPath", "gzip"), UseShellExecute = false)
                start.ArgumentList.Add("-t")
                start.ArgumentList.Add(path)
                use check = Process.Start(start)

                if not (check.WaitForExit(TimeSpan.FromSeconds(10.0))) then
                    keepRoot <- true
                    Assert.Fail($"gzip PID {check.Id} timed out. Kept its working files.")

                Assert.That(check.ExitCode, Is.Zero, "gzip -t rejected the stored object.")
                use gzip = new Compression.GZipStream(new MemoryStream(bytes), Compression.CompressionMode.Decompress)
                use decoded = new MemoryStream()
                do! gzip.CopyToAsync(decoded)
                Assert.That(decoded.ToArray(), Is.EqualTo(expected))
            finally
                if not keepRoot then
                    deleteTree root
        }

    /// Check a small text file unique to this Repository.
    [<Test>]
    member this.StoredCliTextPassesGzipVerification() =
        let id = Guid.NewGuid()
        this.VerifyStoredCliText(id, Encoding.UTF8.GetBytes($"Stored text for {id:N}\n"))

    /// Even an empty file must have a complete gzip stream in storage.
    [<Test>]
    member this.StoredCliEmptyTextPassesGzipVerification() = this.VerifyStoredCliText(Guid.NewGuid(), Array.empty<byte>)

    /// Use seeded, varied text to span many DEFLATE blocks while staying below the default 1 MiB manifest threshold.
    [<Test>]
    member this.StoredCliMultiblockTextPassesGzipVerification() =
        let alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 \n"
        let random = Random(1680)
        let expected = Array.init (512 * 1024 + 1) (fun _ -> byte (alphabet[random.Next(alphabet.Length)]))
        this.VerifyStoredCliText(Guid.NewGuid(), expected)

    /// Proves the real `grace connect` gets a repository's files through a real Grace Cache process and Server: a cold
    /// connect fills the Cache with one ZIP download from object storage, a warm one reads none, and both write the
    /// same files as a Direct connect. It also records what each mode costs, as the baseline for #1200.
    [<Test>]
    member _.``grace connect through a real Cache matches Direct, downloads the ZIP once cold and never warm``() =
        task {
            let root = Path.Combine(Path.GetTempPath(), "grace-cache-connect-tracer", Guid.NewGuid().ToString("N"))
            let source = Path.Combine(root, "source")
            let cacheRoot = Path.Combine(root, "cache")
            let cacheProcess: Process ref = ref null

            try
                Directory.CreateDirectory(source) |> ignore
                Directory.CreateDirectory(cacheRoot) |> ignore

                let state =
                    HostState
                    |> Option.defaultWith (fun () -> failwith "Aspire host state is unavailable.")

                let! token = createTokenAsync ()

                // The repository is created, initialized and saved by the CLI itself, then promoted, as a user would.
                let configuration = GraceConfiguration()
                configuration.OwnerId <- Guid.Parse ownerId
                configuration.OrganizationId <- Guid.Parse organizationId
                configuration.ServerUri <- graceServerBaseAddress
                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                let configurationDirectory = Directory.CreateDirectory(Path.Combine(source, Constants.GraceConfigDirectory))

                saveConfigFile (Path.Combine(configurationDirectory.FullName, Constants.GraceConfigFileName)) configuration
                let repositorySize = writeTracerFiles source
                let sourceHashes = workingDirectoryHashes source
                let repositoryId = Guid.NewGuid()

                let! _ =
                    requireGrace
                        None
                        token
                        graceServerBaseAddress
                        source
                        [|
                            "repository"
                            "create"
                            "--repository-name"
                            $"CacheConnectTracer{repositoryId:N}"
                            "--repository-id"
                            string repositoryId
                            "--owner-id"
                            ownerId
                            "--organization-id"
                            organizationId
                        |]

                let! _ = requireGrace None token graceServerBaseAddress source [| "repository"; "init" |]

                let branchParameters = BranchServerTestHelpers.getBranchParameters (string repositoryId) ""
                branchParameters.BranchName <- "main"
                use! branchResponse = Client.PostAsync("/branch/get", createJsonContent branchParameters)
                Assert.That(branchResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchResponse.Content.ReadAsStringAsync().Result)
                let! branchEnvelope = deserializeContent<GraceReturnValue<Grace.Types.Branch.BranchDto>> branchResponse
                Assert.That(branchEnvelope.ReturnValue.LatestSave.DirectoryId, Is.Not.EqualTo(DirectoryVersionId.Empty))
                let! promoted = BranchServerTestHelpers.assignLatestSaveAsync (string repositoryId) branchEnvelope.ReturnValue
                let rootDirectoryId = promoted.LatestPromotion.DirectoryId
                Assert.That(rootDirectoryId, Is.EqualTo(branchEnvelope.ReturnValue.LatestSave.DirectoryId))

                // Every connect selects this Save, whose root is the promoted root. A default connect on `main` has no
                // ordered boundary until #1191 is fixed; this test doesn't fix or claim to fix default connect.
                let savedReferenceId = string branchEnvelope.ReturnValue.LatestSave.ReferenceId

                // Server builds the root ZIP before anything is measured, so no mode's numbers include building it.
                let zipParameters = Parameters.DirectoryVersion.GetZipFileParameters()
                zipParameters.OwnerId <- ownerId
                zipParameters.OrganizationId <- organizationId
                zipParameters.RepositoryId <- string repositoryId
                zipParameters.DirectoryVersionId <- string rootDirectoryId
                zipParameters.CorrelationId <- generateCorrelationId ()
                use! zipResponse = Client.PostAsync("/directory/getZipFile", createJsonContent zipParameters)
                Assert.That(zipResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), zipResponse.Content.ReadAsStringAsync().Result)

                // Object-storage URIs that Server hands out are rewritten to two counting proxies, one for the URIs the CLI
                // gets and one for those the Cache gets, so each ZIP read is counted against the process that made it.
                let! container = AspireTestHost.getAzureStorageContainerClientAsync state (string repositoryId)
                let objectStorage = Uri(container.Uri.GetLeftPart(UriPartial.Authority))
                let objectStoragePort = objectStorage.Port

                let throughProxy (proxy: CountingProxy) (body: string) =
                    body.Replace($"http://127.0.0.1:{objectStoragePort}", proxy.Authority).Replace($"http://localhost:{objectStoragePort}", proxy.Authority)

                use cliObjectStorage = new CountingProxy(objectStorage, id)
                use cacheObjectStorage = new CountingProxy(objectStorage, id)
                do! cliObjectStorage.StartAsync()
                do! cacheObjectStorage.StartAsync()
                let mutable observe = ignore<string>

                use cliServer =
                    new CountingProxy(
                        Uri(graceServerBaseAddress),
                        fun body ->
                            observe body
                            throughProxy cliObjectStorage body
                    )

                use cacheServer = new CountingProxy(Uri(graceServerBaseAddress), throughProxy cacheObjectStorage)
                do! cliServer.StartAsync()
                do! cacheServer.StartAsync()

                cacheProcess.Value <- startCacheFor (string cacheServer.BaseAddress) cacheRoot
                use cacheClient = new HttpClient()
                do! useRecordedCacheAddress cacheRoot cacheProcess.Value cacheClient
                do! waitForCache cacheClient
                use cliCache = new CountingProxy(cacheClient.BaseAddress, id)
                do! cliCache.StartAsync()

                let proxies = [ cliServer; cacheServer; cliCache; cliObjectStorage; cacheObjectStorage ]

                /// Runs one connect into a fresh directory and returns its measurement and the files it wrote.
                let connectAs token cacheUri mode (cacheArguments: string array) =
                    task {
                        proxies |> List.iter (fun proxy -> proxy.Clear())
                        let workingDirectory = Path.Combine(root, mode)

                        Directory.CreateDirectory(workingDirectory) |> ignore

                        let arguments =
                            Array.append
                                [|
                                    "connect"
                                    "--owner-id"
                                    ownerId
                                    "--organization-id"
                                    organizationId
                                    "--repository-id"
                                    string repositoryId
                                    "--server-address"
                                    cliServer.Authority
                                    "--reference-id"
                                    savedReferenceId
                                |]
                                cacheArguments

                        let! elapsed = requireGrace cacheUri token cliServer.Authority workingDirectory arguments

                        let catalogReads =
                            cliServer.Requests
                            |> Array.filter (fun request -> request.Path.Equals("/libraries/catalog/get", StringComparison.OrdinalIgnoreCase))

                        Assert.That(catalogReads, Has.Length.EqualTo(1), $"{mode}: Connect reads the Library catalog once.")

                        let cliZipDownloads, cliZipBytes = zipReads cliObjectStorage
                        let cacheZipDownloads, cacheZipBytes = zipReads cacheObjectStorage

                        let measurement =
                            {
                                Mode = mode
                                ElapsedMilliseconds = elapsed
                                CliServerRequests = cliServer.Requests.Length
                                CliCacheRequests = cliCache.Requests.Length
                                CacheServerRequests = cacheServer.Requests.Length
                                CliZipDownloads = cliZipDownloads
                                CliZipBytes = cliZipBytes
                                CacheZipDownloads = cacheZipDownloads
                                CacheZipBytes = cacheZipBytes
                                ObjectStorageRequests = cliObjectStorage.Requests.Length + cacheObjectStorage.Requests.Length
                            }

                        return measurement, workingDirectoryHashes workingDirectory
                    }

                let cacheArguments = [| "--cache-required"; "--cache-uri"; string cliCache.BaseAddress |]

                let connect = connectAs token None
                let! direct, directFiles = connect "direct" [||]
                let! cold, coldFiles = connect "cold" cacheArguments
                let! warm, warmFiles = connect "warm" cacheArguments

                Assert.That([ direct.CliServerRequests; cold.CliServerRequests; warm.CliServerRequests ], Is.EqualTo([ 8; 8; 8 ]))

                let row (measurement: ConnectMeasurement) =
                    let downloads = measurement.CliZipDownloads + measurement.CacheZipDownloads

                    let zipBytes = measurement.CliZipBytes + measurement.CacheZipBytes

                    String.Join(
                        " | ",
                        [
                            measurement.Mode
                            string measurement.ElapsedMilliseconds
                            string measurement.CliServerRequests
                            string measurement.CliCacheRequests
                            string measurement.CacheServerRequests
                            string downloads
                            string zipBytes
                            string measurement.ObjectStorageRequests
                        ]
                    )
                    |> sprintf "| %s |"

                let baseline =
                    String.Join(
                        Environment.NewLine,
                        [
                            $"Cache connect tracer baseline: {sourceHashes.Count} files, {repositorySize} bytes, root ZIP {direct.CliZipBytes} bytes."
                            ""
                            "| Mode | Elapsed ms | CLI to Server | CLI to Cache | Cache to Server | ZIP downloads | ZIP bytes from object storage | Object storage requests |"
                            "| --- | --- | --- | --- | --- | --- | --- | --- |"
                            row direct
                            row cold
                            row warm
                        ]
                    )

                // Progress shows the table live, Out keeps it in the test output (and in a TRX file when a run enables TRX logging),
                // and the job summary keeps it on the CI run. Like the #395 and #1162 receipts, standard error puts it in the CI job
                // log too, which default dotnet test console output shows for a passing test and the API can read. A standard error
                // write that fails is noted in Out and otherwise ignored, so the job summary and the assertions still run.
                TestContext.Progress.WriteLine(baseline)
                TestContext.Out.WriteLine(baseline)

                try
                    Console.Error.WriteLine(baseline)
                    Console.Error.Flush()
                with ex ->
                    try
                        TestContext.Out.WriteLine($"Cache connect tracer baseline wasn't written to standard error: {ex.Message}")
                    with _ ->
                        ()

                CacheConnectTracerSummary.appendToStepSummary Environment.GetEnvironmentVariable baseline

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(directFiles, Is.EqualTo(sourceHashes), "A Direct connect writes the repository's files.")
                        Assert.That(coldFiles, Is.EqualTo(directFiles), "A cold Cache connect writes the same files as Direct.")
                        Assert.That(warmFiles, Is.EqualTo(directFiles), "A warm Cache connect writes the same files as Direct.")

                        Assert.That(
                            directFiles.Keys |> Seq.exists (fun path -> path.Split('/').Length >= 4),
                            Is.True,
                            "The repository has files in nested directories."
                        )

                        Assert.That((direct.CliZipDownloads, direct.CacheZipDownloads), Is.EqualTo((1, 0)), "Direct: the CLI downloads the ZIP once.")
                        Assert.That(direct.CliCacheRequests, Is.EqualTo(0), "Direct: the CLI doesn't call the Cache.")

                        Assert.That(
                            (cold.CliZipDownloads, cold.CacheZipDownloads),
                            Is.EqualTo((0, 1)),
                            "Cold: the Cache downloads the ZIP once, and the CLI downloads nothing from object storage."
                        )

                        Assert.That(cold.CliCacheRequests, Is.GreaterThan(0), "Cold: the CLI gets the ZIP from the Cache.")
                        Assert.That(cold.CacheZipBytes, Is.EqualTo(direct.CliZipBytes), "Cold: the Cache reads the whole ZIP once.")
                        Assert.That(cold.CliZipBytes, Is.EqualTo(0L), "Cold: the CLI reads no ZIP bytes from object storage.")

                        Assert.That(
                            (warm.CliZipDownloads, warm.CacheZipDownloads, warm.ObjectStorageRequests),
                            Is.EqualTo((0, 0, 0)),
                            "Warm: nothing is read from object storage."
                        )

                        Assert.That(warm.CliCacheRequests, Is.GreaterThan(0), "Warm: the CLI gets the ZIP from the Cache."))

                )
                // A separate principal has only RepositoryReader and a denied subtree, with no parent grants.
                let user = string (Guid.NewGuid())
                use reader = createCallerClient user
                reader.DefaultRequestHeaders.Add("x-grace-claims", user)
                do! changeReaderRole true user (string repositoryId)
                do! PathPermissionTestHelpers.upsertPathPermissionAsync Client ownerId organizationId (string repositoryId) "src/App" [ user, "NoAccess" ]
                let request = Parameters.Auth.CreatePersonalAccessTokenParameters(TokenName = $"filtered-{user}", CorrelationId = generateCorrelationId ())
                use! issued = reader.PostAsync("/authenticate/token/create", createJsonContent request)
                issued.EnsureSuccessStatusCode() |> ignore
                let! credentials = deserializeContent<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> issued
                let readerToken = credentials.ReturnValue.Token

                // A required Cache never falls back to direct downloads for a filtered result.
                proxies |> List.iter (fun proxy -> proxy.Clear())

                let required = Directory.CreateDirectory(Path.Combine(root, "required")).FullName

                let! refused, reason, _ =
                    runGrace
                        readerToken
                        cliServer.Authority
                        required
                        (Array.append
                            [|
                                "connect"
                                "--owner-id"
                                ownerId
                                "--organization-id"
                                organizationId
                                "--repository-id"
                                string repositoryId
                                "--server-address"
                                cliServer.Authority
                                "--reference-id"
                                savedReferenceId
                            |]
                            cacheArguments)

                Assert.That(refused, Is.Not.Zero)
                Assert.That(reason, Does.Contain("--cache-required"))

                for proxy in [ cliCache; cacheServer; cliObjectStorage; cacheObjectStorage ] do
                    Assert.That(proxy.Requests, Is.Empty)

                Assert.That(
                    cliServer.Requests
                    |> Array.exists (fun r -> r.Path.EndsWith("DownloadUri", StringComparison.OrdinalIgnoreCase)),
                    Is.False
                )

                TestContext.Progress.WriteLine($"Filtered --cache-required: {cliServer.Requests.Length} Server requests, no Cache or object storage requests.")

                let visible =
                    sourceHashes
                    |> Map.filter (fun path _ -> not (path.StartsWith("src/App/", StringComparison.Ordinal)))

                Assert.That(visible.Count, Is.LessThan(sourceHashes.Count))
                let mutable disclosed = false

                observe <-
                    fun body ->
                        if
                            body.Contains("src/App", StringComparison.OrdinalIgnoreCase)
                            || body.Contains(string rootDirectoryId)
                        then
                            disclosed <- true

                // The warm full-reader ZIP proves we are observing the populated Cache. Direct ignores GRACE_CACHE_URI.
                let before = cacheEntries cacheRoot
                Assert.That(before |> Array.map snd, Is.EqualTo([| "Complete" |]))
                let! filtered, files = connectAs readerToken (Some cliCache.BaseAddress) "filtered" [||]
                let after = cacheEntries cacheRoot
                Assert.That(after, Is.EqualTo(before), "Filtered Connect must leave the Cache entries unchanged.")

                TestContext.Progress.WriteLine(
                    $"Filtered Connect with GRACE_CACHE_URI: {before.Length} Cache entries before, {after.Length} after, same keys and states."
                )

                Assert.That(disclosed, Is.False, "Filtered responses must omit hidden paths and the stored root identity.")
                Assert.That(files, Is.EqualTo(visible))

                Assert.That(
                    filtered.CliCacheRequests
                    + filtered.CacheServerRequests
                    + filtered.CliZipDownloads
                    + filtered.CacheZipDownloads,
                    Is.Zero
                )

                let fileUris =
                    cliServer.Requests
                    |> Array.filter (fun r -> r.Path.EndsWith("DownloadUri", StringComparison.OrdinalIgnoreCase))

                let storageMethods =
                    cliObjectStorage.Requests
                    |> Array.countBy (fun r -> r.Method)
                    |> Array.map (fun (methodName, count) -> $"{count} {methodName}")
                    |> String.concat ", "

                TestContext.Progress.WriteLine(
                    $"Filtered Connect: {visible.Count} files, {filtered.CliServerRequests} Server requests, {fileUris.Length} URI requests, {filtered.CliZipDownloads} ZIPs, object storage {storageMethods}."
                )

                Assert.That(
                    cliServer.Requests
                    |> Array.exists (fun r -> r.Path.Contains("/directory/", StringComparison.OrdinalIgnoreCase)),
                    Is.False
                )

                let working = Path.Combine(root, "filtered")
                let! status, report, _ = runGrace readerToken cliServer.Authority working [| "status" |]
                Assert.That(status, Is.Zero, report)
                Assert.That(report, Does.Contain("No differences"))
                Assert.That(report, Does.Not.Contain("src/App"))
                File.WriteAllText(Path.Combine(working, "change.txt"), "visible edit")
                let! changed, changes, _ = runGrace readerToken cliServer.Authority working [| "status" |]
                Assert.That(changed, Is.Zero, changes)
                Assert.That(changes, Does.Contain("change.txt"))
                cliServer.Clear()

                for command in [ [| "branch"; "save" |]; [| "watch" |] ] do
                    let! exitCode, message, _ = runGrace readerToken cliServer.Authority working command
                    Assert.That(exitCode, Is.Not.Zero)
                    Assert.That(message, Does.Contain("read-only"))

                // Both Branch reads must withhold a mixed root without changing the full reader's result.
                let readBranch (client: HttpClient) (route: string) =
                    task {
                        let parameters =
                            Parameters.Branch.ListContentsParameters(
                                OwnerId = ownerId,
                                OrganizationId = organizationId,
                                RepositoryId = string repositoryId,
                                BranchId = string branchEnvelope.ReturnValue.BranchId,
                                ReferenceId = savedReferenceId,
                                CorrelationId = generateCorrelationId ()
                            )

                        use! response = client.PostAsync(route, createJsonContent parameters)
                        response.EnsureSuccessStatusCode() |> ignore
                        return! response.Content.ReadAsStringAsync()
                    }

                let! fullContents = readBranch Client "/branch/listContents"
                let! fullSize = readBranch Client "/branch/getRecursiveSize"
                let! hiddenContents = readBranch reader "/branch/listContents"
                let! hiddenSize = readBranch reader "/branch/getRecursiveSize"

                let contents body = (deserialize<GraceReturnValue<Grace.Types.DirectoryVersion.DirectoryVersionDto array>> body).ReturnValue

                let size body = (deserialize<GraceReturnValue<int64>> body).ReturnValue

                Assert.That(
                    contents fullContents
                    |> Array.exists (fun item -> item.DirectoryVersion.DirectoryVersionId = rootDirectoryId),
                    Is.True
                )

                Assert.That(size fullSize, Is.GreaterThan(0L))

                Assert.Multiple(fun () ->
                    Assert.That(contents hiddenContents |> Array.length, Is.Zero)
                    Assert.That(size hiddenSize, Is.EqualTo(Constants.InitialDirectorySize)))

                Assert.That(
                    cliServer.Requests
                    |> Array.exists (fun r -> r.Path.Contains("/branch/save", StringComparison.OrdinalIgnoreCase)),
                    Is.False
                )
                // First narrow access after staging. Then revoke the role before the first file request.
                for late in [ true; false ] do
                    let mutable changedAccess = false
                    let mutable reads = 0
                    let mutable uriRequests = 0

                    cliServer.BeforeRequest <-
                        fun path ->
                            task {
                                if path.Equals("/branch/getConnect", StringComparison.OrdinalIgnoreCase) then
                                    reads <- reads + 1

                                if path.EndsWith("DownloadUri", StringComparison.OrdinalIgnoreCase) then
                                    uriRequests <- uriRequests + 1

                                if late && reads = 2 && not changedAccess then
                                    do!
                                        PathPermissionTestHelpers.upsertPathPermissionAsync
                                            Client
                                            ownerId
                                            organizationId
                                            (string repositoryId)
                                            "docs"
                                            [ user, "NoAccess" ]

                                    changedAccess <- true
                                elif not late && uriRequests = 1 && not changedAccess then
                                    do! changeReaderRole false user (string repositoryId)
                                    changedAccess <- true
                            }

                    let revoked = Path.Combine(root, $"revoked-{late}")
                    Directory.CreateDirectory revoked |> ignore
                    cliServer.Clear()

                    let! result, _, _ =
                        runGrace
                            readerToken
                            cliServer.Authority
                            revoked
                            [|
                                "connect"
                                "--owner-id"
                                ownerId
                                "--organization-id"
                                organizationId
                                "--repository-id"
                                string repositoryId
                                "--server-address"
                                cliServer.Authority
                                "--reference-id"
                                savedReferenceId
                            |]

                    Assert.That(changedAccess, Is.True)
                    Assert.That(result, Is.Not.Zero)
                    Assert.That(workingDirectoryHashes revoked, Is.Empty)

                    if late then
                        Assert.That(uriRequests, Is.GreaterThan(0))
                    else
                        Assert.That(
                            cliServer.Requests
                            |> Array.exists (fun r ->
                                r.Path.EndsWith("DownloadUri", StringComparison.OrdinalIgnoreCase)
                                && r.Status = 200),
                            Is.False
                        )
            finally
                stopProcess cacheProcess.Value
                deleteTree root
        }

    /// Confirms the live validation-key route returns the response envelope modeled for generated clients.
    [<Test>]
    member _.``validation key response matches the generated client envelope``() =
        task {
            use! response = Client.GetAsync("/cache/artifact-grant-validation-key")
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! body = response.Content.ReadAsStringAsync()
            use document = JsonDocument.Parse(body)

            Assert.That(
                document.RootElement.GetProperty("ReturnValue").GetProperty("KeyId").GetString(),
                Is.Not.Empty,
                "The live JSON must retain the property names consumed by generated clients."
            )

            let envelope = JsonSerializer.Deserialize<GraceReturnValue<CacheArtifactGrantValidationKey>>(body, Constants.JsonSerializerOptions)
            Assert.That(envelope, Is.Not.Null)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(envelope.CorrelationId, Is.Not.Empty)
                    Assert.That(envelope.ReturnValue.Issuer, Is.EqualTo(CacheArtifactGrantContract.Issuer))
                    Assert.That(envelope.ReturnValue.Audience, Is.EqualTo(CacheArtifactGrantContract.Audience))
                    Assert.That(envelope.ReturnValue.Algorithm, Is.EqualTo(CacheArtifactGrantContract.Algorithm))
                    Assert.That(envelope.ReturnValue.KeyId, Is.Not.Empty)
                    Assert.That(envelope.ReturnValue.PublicJwk.Kty, Is.EqualTo("EC"))
                    Assert.That(envelope.ReturnValue.PublicJwk.Crv, Is.EqualTo("P-256")))
            )
        }

    /// Exercises both ZIP entry points against one populated public Repository, without bootstrap privileges.
    [<Test>]
    member _.ZipRepositoryRead() =
        task {
            let! repositoryId, child, root, _, _ = createZipRoot ()

            let readerId = string (Guid.NewGuid())
            let groupId = string (Guid.NewGuid())
            do! changeReaderRole true readerId repositoryId
            do! changeReaderRole true readerId repositoryIds[1]
            do! changePrincipalReaderRole "Group" true groupId repositoryId
            use reader = createCallerClient readerId
            let memberId = string (Guid.NewGuid())
            use memberClient = createCallerClient memberId
            memberClient.DefaultRequestHeaders.Add("x-grace-groups", groupId)
            use denied = createCallerClient memberId
            let probe = probeZip (createPublicJwk ())

            use _checks = Assert.EnterMultipleScope()

            for prepare in [ false; true ] do
                let route = if prepare then "prepare" else "Direct"
                let! directReader = probe reader repositoryId root.DirectoryVersionId prepare
                let! groupReader = probe memberClient repositoryId root.DirectoryVersionId prepare
                let! hidden = probe denied repositoryId root.DirectoryVersionId prepare
                let! missing = probe denied (string (Guid.NewGuid())) root.DirectoryVersionId prepare
                let! unknownRoot = probe denied repositoryId (Guid.NewGuid()) prepare
                let! wrongRepository = probe reader repositoryIds[1] root.DirectoryVersionId prepare
                let! nonRoot = probe reader repositoryId child.DirectoryVersionId prepare


                for label, (status, body) in [ "reader", directReader; "group", groupReader ] do
                    Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{route} {label}")

                    if status = HttpStatusCode.OK then
                        if prepare then
                            let value = (deserialize<GraceReturnValue<DirectoryVersionZipPreparation>> body).ReturnValue

                            Assert.That(value.Artifact.RepositoryId, Is.EqualTo(repositoryId))
                            Assert.That(value.Artifact.DirectoryVersionId, Is.EqualTo(string root.DirectoryVersionId))

                            Assert.That(String.IsNullOrEmpty value.ArtifactGrant || String.IsNullOrEmpty value.Permit, Is.False)
                        else
                            let uri = (deserialize<GraceReturnValue<Uri>> body).ReturnValue

                            Assert.That(uri.IsAbsoluteUri && uri.AbsolutePath.Contains(string root.DirectoryVersionId), Is.True)

                for label, result, expected in
                    [
                        "hidden", hidden, HttpStatusCode.NotFound
                        "missing", missing, HttpStatusCode.NotFound
                        "unknown root", unknownRoot, HttpStatusCode.NotFound
                        "wrong repository", wrongRepository, HttpStatusCode.BadRequest
                        "child", nonRoot, HttpStatusCode.BadRequest
                    ] do
                    assertZipRefusal $"{route} {label}" expected result
        }

    /// RevokeRole characterizes stock behavior. NoAccess specifies the intended whole-root regression check.
    /// Fresh requests cannot exercise a change while Direct is already preparing a ZIP.
    [<TestCase("NoAccess")>]
    [<TestCase("RevokeRole")>]
    member _.ZipAccessChangesBeforeDelivery(change: string) =
        task {
            let! repositoryId, _, root, _, (siblingFile, siblingPayload, siblingReferenceId) = createZipRoot ()
            let userId = string (Guid.NewGuid())
            let groupId = string (Guid.NewGuid())
            do! changeReaderRole true userId repositoryId
            use caller = createCallerClient userId
            caller.DefaultRequestHeaders.Add("x-grace-groups", groupId)
            use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let probeRoot = probeZip (publicJwk key) caller repositoryId
            let probe = probeRoot root.DirectoryVersionId

            let! directStatus, directBody = probe false
            Assert.That(directStatus, Is.EqualTo(HttpStatusCode.OK))

            let uri = (deserialize<GraceReturnValue<Uri>> directBody).ReturnValue

            Assert.That(uri.IsAbsoluteUri && uri.AbsolutePath.Contains(string root.DirectoryVersionId), Is.True)

            let! prepareStatus, prepareBody = probe true
            Assert.That(prepareStatus, Is.EqualTo(HttpStatusCode.OK))

            let prepared = (deserialize<GraceReturnValue<DirectoryVersionZipPreparation>> prepareBody).ReturnValue

            let redemption = RedeemDirectoryVersionZipFillParameters()
            redemption.Permit <- prepared.Permit

            redemption.Signature <-
                key.SignData(Encoding.UTF8.GetBytes(prepared.Permit), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                |> encode

            do! changeZipAccess change caller userId groupId repositoryId

            use! response = caller.PostAsync("/cache/redeemDirectoryVersionZipFill", createJsonContent redemption)
            let! body = response.Content.ReadAsStringAsync()
            use _checks = Assert.EnterMultipleScope()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "prepared fill")

            // An expired permit or invalid signature also returns 403.
            if response.StatusCode = HttpStatusCode.Forbidden then
                assertCacheDenial "prepared fill" "Repository access changed." body
                Assert.That(hasPermitProperty body, Is.False, "prepared fill permit")

            for marker in [ "sourceUri"; "sig="; "SharedAccessSignature"; "returnValue" ] do
                Assert.That(body.Contains(marker, StringComparison.OrdinalIgnoreCase), Is.False, $"prepared fill {marker}")

            for prepare in [ false; true ] do
                let route = if prepare then "prepare" else "Direct"
                let! (status, body) = probe prepare

                if change = "RevokeRole" then
                    assertZipRefusal route HttpStatusCode.NotFound (status, body)
                    let! unknown = probeRoot (Guid.NewGuid()) prepare
                    assertZipRefusal $"{route} unknown root" HttpStatusCode.NotFound unknown
                else
                    assertZipRefusal route HttpStatusCode.Forbidden (status, body)

                    if status = HttpStatusCode.Forbidden then
                        if prepare then
                            assertCacheDenial route "Repository access is required." body
                        else
                            // The hosted guard can include a reason in place of the default forbidden text.
                            Assert.That(String.IsNullOrWhiteSpace body, Is.False, "Direct denial text")

            // The ZIP refusal must not cost the caller a file it may still read: the permitted sibling's bytes still
            // arrive, one file at a time.
            if change = "NoAccess" then
                let! permitted = downloadPermittedFile caller repositoryId siblingReferenceId siblingFile
                Assert.That(permitted, Is.EqualTo(siblingPayload), "permitted sibling bytes")
        }

    /// The creator can retrieve the private Save. A RepositoryReader gets each route's missing-root answer.
    [<Test>]
    member _.ZipVisibilityFollowsTheSavedReference() =
        task {
            let! repo, creatorId, readerId, root = PrivateDirectorySave.prepareAsync "RepositoryReader"
            use creator = createCallerClient creatorId
            do! ZipDownloadTests.verifyRetrievalAsync creator repo root.DirectoryVersionId
            use reader = createCallerClient readerId
            let read = probeZip (createPublicJwk ()) reader repo

            for prepare in [ false; true ] do
                let! missing = read (Guid.NewGuid()) prepare
                let! hidden = read root.DirectoryVersionId prepare
                assertZipRefusal "missing" HttpStatusCode.BadRequest missing
                assertZipRefusal "hidden" HttpStatusCode.BadRequest hidden

                let error (_, body: string) =
                    let value = deserialize<GraceError> body
                    value.Error, Seq.toList value.Properties.Keys

                Assert.That(error hidden = error missing, Is.True, "same missing message and properties")
        }

    /// Changes access while a request is paused after its early check and after the server holds the URL or artifact,
    /// and proves the request refuses with the answer a fresh request gets. Direct and prepare must recheck before
    /// issuing; redemption already rechecks after its descriptor.
    [<TestCase("Direct", "NoAccess")>]
    [<TestCase("Direct", "RevokeRole")>]
    [<TestCase("prepare", "NoAccess")>]
    [<TestCase("prepare", "RevokeRole")>]
    [<TestCase("redeem", "NoAccess")>]
    [<TestCase("Direct", "DeleteBranch")>]
    [<TestCase("prepare", "DeleteBranch")>]
    [<TestCase("redeem", "DeleteBranch")>]
    member _.ZipAccessChangesDuringIssue(route: string, change: string) =
        task {
            let! repositoryId, _, root, branchId, _ = createZipRoot ()
            let userId = string (Guid.NewGuid())
            let groupId = string (Guid.NewGuid())
            do! changeReaderRole true userId repositoryId
            use caller = createCallerClient userId
            caller.DefaultRequestHeaders.Add("x-grace-groups", groupId)
            use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let jwk = publicJwk key

            use! request =
                task {
                    match route with
                    | "redeem" ->
                        let! status, body = probeZip jwk caller repositoryId root.DirectoryVersionId true
                        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), "preparation before redemption")

                        let prepared = (deserialize<GraceReturnValue<DirectoryVersionZipPreparation>> body).ReturnValue

                        let redemption = RedeemDirectoryVersionZipFillParameters()
                        redemption.Permit <- prepared.Permit

                        redemption.Signature <-
                            key.SignData(Encoding.UTF8.GetBytes(prepared.Permit), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                            |> encode

                        let request = new HttpRequestMessage(HttpMethod.Post, "/cache/redeemDirectoryVersionZipFill")
                        request.Content <- createJsonContent redemption
                        return request
                    | _ -> return createZipRequest jwk repositoryId root.DirectoryVersionId (route = "prepare")
                }

            let header, ready =
                match route with
                | "Direct" -> "X-Grace-Test-Direct-Zip-Gate-Port", "direct-zip-ready"
                | "prepare" -> "X-Grace-Test-Cache-Preparation-Gate-Port", "cache-preparation-ready"
                | _ -> "X-Grace-Test-Cache-Redemption-Gate-Port", "cache-descriptor-ready"

            let gatePort, listener = AspireTestHost.getDescriptionClearPreAppendTestGate ()

            try
                request.Headers.Add(header, string gatePort)
                let responseTask = caller.SendAsync(request)
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20.0))
                use! serverGate = listener.AcceptTcpClientAsync(timeout.Token)
                use stream = serverGate.GetStream()
                use reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true)
                use writer = new StreamWriter(stream, Encoding.UTF8, 1024, true)
                let! paused = reader.ReadLineAsync(timeout.Token)
                Assert.That(paused, Is.EqualTo(ready), "gate")

                if change = "DeleteBranch" then
                    do! DirectoryVersionServerTestHelpers.deleteBranchReferencesAsync repositoryId branchId
                else
                    do! changeZipAccess change caller userId groupId repositoryId

                do! writer.WriteLineAsync("release".AsMemory(), timeout.Token)
                do! writer.FlushAsync(timeout.Token)
                use! response = responseTask
                let! status, body = readZipAnswer (route <> "Direct") response
                use _checks = Assert.EnterMultipleScope()

                match route, change with
                | "redeem", "DeleteBranch" ->
                    assertZipRefusal route HttpStatusCode.Forbidden (status, body)
                    assertCacheDenial route "Permit binding failed." body
                | _, "DeleteBranch" ->
                    assertZipRefusal route HttpStatusCode.BadRequest (status, body)
                    let! missing = probeZip jwk caller repositoryId (Guid.NewGuid()) (route = "prepare")
                    assertZipRefusal route HttpStatusCode.BadRequest missing
                    Assert.That((deserialize<GraceError> body).Error = (deserialize<GraceError>(snd missing)).Error, Is.True)
                | "redeem", _ ->
                    assertZipRefusal route HttpStatusCode.Forbidden (status, body)

                    if status = HttpStatusCode.Forbidden then
                        assertCacheDenial route "Repository access changed." body
                | _, "RevokeRole" -> assertZipRefusal route HttpStatusCode.NotFound (status, body)
                | "prepare", _ ->
                    assertZipRefusal route HttpStatusCode.Forbidden (status, body)

                    if status = HttpStatusCode.Forbidden then
                        assertCacheDenial route "Repository access is required." body
                | _ ->
                    assertZipRefusal route HttpStatusCode.Forbidden (status, body)

                    if status = HttpStatusCode.Forbidden then
                        Assert.That(String.IsNullOrWhiteSpace body, Is.False, "Direct denial text")

                // A denial must not name the path a rule restricts.
                for restricted in [ "src/"; "sample.txt" ] do
                    Assert.That(body.Contains(restricted, StringComparison.OrdinalIgnoreCase), Is.False, $"{route} names {restricted}")
            finally
                AspireTestHost.releaseDescriptionClearPreAppendTestGate listener
        }

    /// Reads the fixture payload through a new Cache with one reader assignment.
    [<TestCase("User")>]
    [<TestCase("Group")>]
    member _.RepositoryReaderCanFillColdCache(principalType: string) =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "CacheZip"
            let payload = Encoding.UTF8.GetBytes($"zip-{Guid.NewGuid():N}")

            let file =
                FileVersion.CreateWithHashes
                    (RelativePath "src/sample.txt")
                    (BranchServerTestHelpers.sha256Hex payload)
                    (BranchServerTestHelpers.blake3Hex payload)
                    String.Empty
                    false
                    (int64 payload.Length)

            let child = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "src") file
            let directoryVersion = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ child ]
            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload file
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch directoryVersion [ child; directoryVersion ]

            let callerId = string (Guid.NewGuid())
            let principalId = if principalType = "Group" then string (Guid.NewGuid()) else callerId
            do! changePrincipalReaderRole principalType true principalId repositoryId
            let root = Path.Combine(Path.GetTempPath(), "grace-cache-server-tests", Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root) |> ignore
            use cache = startCache root
            use cacheClient = new HttpClient()
            use caller = createCallerClient callerId

            try
                if principalType = "Group" then
                    caller.DefaultRequestHeaders.Add("x-grace-groups", principalId)

                do! useRecordedCacheAddress root cache cacheClient
                do! waitForCache cacheClient
                let artifactPath = $"/repositories/{repositoryId}/directory-version-zips/{directoryVersion.DirectoryVersionId}"
                let! publicKey = cacheClient.GetFromJsonAsync<P256PublicJwk>("/fill-public-key", Constants.JsonSerializerOptions)

                let getArtifact grant =
                    task {
                        use request = new HttpRequestMessage(HttpMethod.Get, artifactPath)
                        request.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", grant)
                        return! cacheClient.SendAsync(request)
                    }

                let parameters = PrepareDirectoryVersionZipParameters()
                parameters.RepositoryId <- repositoryId
                parameters.DirectoryVersionId <- string directoryVersion.DirectoryVersionId
                parameters.CachePublicKey <- publicKey
                use! response = caller.PostAsync("/cache/prepareDirectoryVersionZip", createJsonContent parameters)
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                let! result = deserializeContent<GraceReturnValue<DirectoryVersionZipPreparation>> response
                let prepared = result.ReturnValue
                Assert.That(prepared.Artifact.Route, Is.EqualTo(artifactPath))
                use! miss = getArtifact prepared.ArtifactGrant
                Assert.That(miss.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
                use! fill = cacheClient.PostAsJsonAsync(artifactPath + "/fill", {| Permit = prepared.Permit |}, Constants.JsonSerializerOptions)
                Assert.That(fill.StatusCode, Is.EqualTo(HttpStatusCode.NoContent))
                use! hit = getArtifact prepared.ArtifactGrant
                Assert.That(hit.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                Assert.That(hit.Content.Headers.ContentType.MediaType, Is.EqualTo("application/zip"))
                let! bytes = hit.Content.ReadAsByteArrayAsync()
                Assert.That(BranchServerTestHelpers.blake3Hex bytes, Is.EqualTo(prepared.Artifact.Blake3Hash))
                use stream = new MemoryStream(bytes)
                use zip = new System.IO.Compression.ZipArchive(stream)
                use entry = zip.GetEntry("src/sample.txt").Open()
                use content = new MemoryStream()
                use gzip = new System.IO.Compression.GZipStream(entry, System.IO.Compression.CompressionMode.Decompress)
                do! gzip.CopyToAsync(content)
                Assert.That(content.ToArray(), Is.EqualTo(payload))
                TestContext.Out.WriteLine($"{principalType} prepare 200 miss 404 fill 204 hit 200 ZIP {bytes.Length} bytes digest and payload match")
            finally
                if not cache.HasExited then
                    cache.Kill(true)

                cache.WaitForExit()
                Directory.Delete(root, true)
        }

    /// Proves stale preparation cannot issue a source, then runs one truthful miss-to-hit through both HTTP services.
    [<Test>]
    member _.``stale access fails before source and fresh permit fills through Cache``() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "CacheZip"
            let directoryVersion = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath []

            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch directoryVersion [ directoryVersion ]

            let callerId = string (Guid.NewGuid())
            do! changeReaderRole true callerId repositoryId

            let root = Path.Combine(Path.GetTempPath(), "grace-cache-server-tests", Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root) |> ignore
            use cache = startCache root
            use cacheClient = new HttpClient()
            use caller = createCallerClient callerId

            try
                do! useRecordedCacheAddress root cache cacheClient
                do! waitForCache cacheClient
                let artifactPath = $"/repositories/{repositoryId}/directory-version-zips/{directoryVersion.DirectoryVersionId}"
                let! publicKey = cacheClient.GetFromJsonAsync<P256PublicJwk>("/fill-public-key", Constants.JsonSerializerOptions)

                let getArtifact grant =
                    task {
                        use request = new HttpRequestMessage(HttpMethod.Get, artifactPath)
                        request.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", grant)
                        return! cacheClient.SendAsync(request)
                    }

                let prepare () =
                    task {
                        let parameters = PrepareDirectoryVersionZipParameters()
                        parameters.RepositoryId <- repositoryId
                        parameters.DirectoryVersionId <- string directoryVersion.DirectoryVersionId
                        parameters.CachePublicKey <- publicKey
                        use! response = caller.PostAsync("/cache/prepareDirectoryVersionZip", createJsonContent parameters)
                        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Content.ReadAsStringAsync().Result)
                        let! result = deserializeContent<GraceReturnValue<DirectoryVersionZipPreparation>> response
                        return result.ReturnValue
                    }

                let! stalePreparation = prepare ()
                use! miss = getArtifact stalePreparation.ArtifactGrant
                Assert.That(miss.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
                do! changeReaderRole false callerId repositoryId
                use! staleFill = cacheClient.PostAsJsonAsync(artifactPath + "/fill", {| Permit = stalePreparation.Permit |}, Constants.JsonSerializerOptions)
                Assert.That(staleFill.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
                use! stillMissing = getArtifact stalePreparation.ArtifactGrant
                Assert.That(stillMissing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

                do! changeReaderRole true callerId repositoryId
                let! freshPreparation = prepare ()
                use! fill = cacheClient.PostAsJsonAsync(artifactPath + "/fill", {| Permit = freshPreparation.Permit |}, Constants.JsonSerializerOptions)
                Assert.That(fill.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), fill.Content.ReadAsStringAsync().Result)
                use! hit = getArtifact freshPreparation.ArtifactGrant
                Assert.That(hit.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                Assert.That(hit.Content.Headers.ContentType.MediaType, Is.EqualTo("application/zip"))

                use! invalidHitPermit = cacheClient.PostAsJsonAsync(artifactPath + "/fill", {| Permit = "invalid-on-hit" |})
                Assert.That(invalidHitPermit.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

                let direct = Parameters.DirectoryVersion.GetZipFileParameters()
                direct.OwnerId <- ownerId
                direct.OrganizationId <- organizationId
                direct.RepositoryId <- repositoryId
                direct.DirectoryVersionId <- string directoryVersion.DirectoryVersionId
                direct.CorrelationId <- generateCorrelationId ()
                use! directResponse = Client.PostAsync("/directory/getZipFile", createJsonContent direct)
                Assert.That(directResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            finally
                if not cache.HasExited then
                    cache.Kill(true)

                cache.WaitForExit()
                Directory.Delete(root, true)
        }

    /// A missing nested payload must block both credentials until a complete rebuild succeeds.
    [<Test>]
    member _.MissingZipSourceBlocksDirectAndCache() =
        task {
            let! repositoryId, _, root, _, (file, _, _) = createZipRoot ()
            let! container = AspireTestHost.getAzureStorageContainerClientAsync (Option.get HostState) repositoryId
            let source = container.GetBlobClient(StorageKeys.wholeFileContentObjectKey file)
            let archive = container.GetBlobClient($"{Constants.GraceZipFilesFolderName}/{root.DirectoryVersionId}.zip")
            let! original = source.DownloadContentAsync()
            let probe = probeZip (createPublicJwk ()) Client repositoryId root.DirectoryVersionId
            let! _ = source.DeleteAsync()

            try
                for prepare in [ false; true ] do
                    let! answer = probe prepare
                    assertZipRefusal "missing ZIP source" HttpStatusCode.InternalServerError answer
                    let! exists = archive.ExistsAsync()
                    Assert.That(exists.Value, Is.False)
            finally
                source.Upload(original.Value.Content) |> ignore

            let! direct, _ = probe false
            Assert.That(direct, Is.EqualTo(HttpStatusCode.OK))
            let! first = archive.DownloadContentAsync()
            let! _ = archive.DeleteAsync()
            let! prepared, _ = probe true
            Assert.That(prepared, Is.EqualTo(HttpStatusCode.OK))
            let! rebuilt = archive.DownloadContentAsync()
            Assert.That(rebuilt.Value.Content.ToArray(), Is.EqualTo(first.Value.Content.ToArray()))

            let! _ = archive.DeleteAsync()

            for child in root.Directories do
                let! _ = container.GetBlobClient($"{Constants.GraceZipFilesFolderName}/{child}.zip").DeleteAsync()

                ()

            let! restored, _ = probe false
            Assert.That(restored, Is.EqualTo(HttpStatusCode.OK))
            let! fresh = archive.DownloadContentAsync()
            Assert.That(fresh.Value.Content.ToArray(), Is.EqualTo(first.Value.Content.ToArray()))
            use stream = fresh.Value.Content.ToStream()
            use zip = new Compression.ZipArchive(stream, Compression.ZipArchiveMode.Read)

            Assert.That(zip.Entries |> Seq.map (fun entry -> entry.FullName), Is.EquivalentTo([ "src/sample.txt"; "docs/sample.txt" ]))
        }

    /// Proves an existing ZIP without its exact artifact metadata has no compatibility preparation path.
    [<Test>]
    member _.``preparation rejects an existing ZIP without artifact metadata``() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "CacheZip"

            let directoryVersion = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath []

            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch directoryVersion [ directoryVersion ]

            let state =
                HostState
                |> Option.defaultWith (fun () -> failwith "Aspire host state is unavailable.")

            let! container = AspireTestHost.getAzureStorageContainerClientAsync state repositoryId
            do! container.CreateIfNotExistsAsync() :> Task
            let blob = container.GetBlobClient($"{Constants.GraceZipFilesFolderName}/{directoryVersion.DirectoryVersionId}.zip")
            use bytes = new MemoryStream([| 1uy; 2uy; 3uy |], false)
            do! blob.UploadAsync(bytes) :> Task

            let parameters = PrepareDirectoryVersionZipParameters()
            parameters.RepositoryId <- repositoryId
            parameters.DirectoryVersionId <- string directoryVersion.DirectoryVersionId
            parameters.CachePublicKey <- createPublicJwk ()
            use! response = Client.PostAsync("/cache/prepareDirectoryVersionZip", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain("artifact metadata is unavailable"))
            Assert.That(body, Does.Not.Contain("sig="))
            Assert.That(body, Does.Not.Contain("SharedAccessSignature"))
        }

    /// Proves a repository-owned non-root DirectoryVersion cannot prepare a permit through the shared artifact lookup.
    [<Test>]
    member _.``preparation rejects a repository child directory version``() =
        task {
            let repositoryId = repositoryIds[2]
            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/cache-child/" []
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync child

            let parameters = PrepareDirectoryVersionZipParameters()
            parameters.RepositoryId <- repositoryId
            parameters.DirectoryVersionId <- string child.DirectoryVersionId
            parameters.CachePublicKey <- createPublicJwk ()
            use! response = Client.PostAsync("/cache/prepareDirectoryVersionZip", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Not.Contain("\"permit\""))
            Assert.That(body, Does.Not.Contain("sourceUri"))
        }

    /// Proves both established Grace root representations prepare and redeem through the shared root lookup.
    [<TestCase(".")>]
    [<TestCase("/")>]
    member _.``supported root representation prepares and redeems``(relativePath: string) =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "CacheZip"
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId relativePath []
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ root ]

            use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let preparationParameters = PrepareDirectoryVersionZipParameters()
            preparationParameters.RepositoryId <- repositoryId
            preparationParameters.DirectoryVersionId <- string root.DirectoryVersionId
            preparationParameters.CachePublicKey <- publicJwk key
            use! preparationResponse = Client.PostAsync("/cache/prepareDirectoryVersionZip", createJsonContent preparationParameters)
            Assert.That(preparationResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! preparationEnvelope = deserializeContent<GraceReturnValue<DirectoryVersionZipPreparation>> preparationResponse
            let preparation = preparationEnvelope.ReturnValue

            let redemption = RedeemDirectoryVersionZipFillParameters()
            redemption.Permit <- preparation.Permit

            redemption.Signature <-
                key.SignData(Encoding.UTF8.GetBytes(preparation.Permit), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                |> encode

            use! redemptionResponse = Client.PostAsync("/cache/redeemDirectoryVersionZipFill", createJsonContent redemption)
            Assert.That(redemptionResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! redemptionEnvelope = deserializeContent<GraceReturnValue<DirectoryVersionZipFillSource>> redemptionResponse
            Assert.That(Uri.IsWellFormedUriString(redemptionEnvelope.ReturnValue.SourceUri, UriKind.Absolute), Is.True)

            if relativePath = "." then
                do! PublishedAnswerCheck.SaveForSdkDecoders("prepareDirectoryVersionZip.json", preparationResponse)
                do! PublishedAnswerCheck.SaveForSdkDecoders("redeemDirectoryVersionZipFill.json", redemptionResponse)
        }

    /// Proves access revoked after artifact preparation still prevents the prepared SAS from leaving Server.
    [<Test; NonParallelizable>]
    member _.``redemption rechecks access after artifact preparation before releasing source``() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "CacheZip"

            let rootDirectory = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath []

            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch rootDirectory [ rootDirectory ]

            let callerId = string (Guid.NewGuid())
            do! changeReaderRole true callerId repositoryId
            use caller = createCallerClient callerId
            use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let preparationParameters = PrepareDirectoryVersionZipParameters()
            preparationParameters.RepositoryId <- repositoryId
            preparationParameters.DirectoryVersionId <- string rootDirectory.DirectoryVersionId
            preparationParameters.CachePublicKey <- publicJwk key
            use! preparationResponse = caller.PostAsync("/cache/prepareDirectoryVersionZip", createJsonContent preparationParameters)
            Assert.That(preparationResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! preparationEnvelope = deserializeContent<GraceReturnValue<DirectoryVersionZipPreparation>> preparationResponse
            let preparation = preparationEnvelope.ReturnValue

            let signature =
                key.SignData(Encoding.UTF8.GetBytes(preparation.Permit), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                |> encode

            let redemption = RedeemDirectoryVersionZipFillParameters()
            redemption.Permit <- preparation.Permit
            redemption.Signature <- signature
            let gatePort, listener = AspireTestHost.getDescriptionClearPreAppendTestGate ()
            let cacheRoot = Path.Combine(Path.GetTempPath(), "grace-cache-late-revoke-tests", Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(cacheRoot) |> ignore
            use cache = startCache cacheRoot
            use cacheClient = new HttpClient()

            try
                do! useRecordedCacheAddress cacheRoot cache cacheClient
                do! waitForCache cacheClient
                let artifactPath = $"/repositories/{repositoryId}/directory-version-zips/{rootDirectory.DirectoryVersionId}"
                use initialMissRequest = new HttpRequestMessage(HttpMethod.Get, artifactPath)
                initialMissRequest.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", preparation.ArtifactGrant)
                use! initialMiss = cacheClient.SendAsync(initialMissRequest)
                Assert.That(initialMiss.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
                use request = new HttpRequestMessage(HttpMethod.Post, "/cache/redeemDirectoryVersionZipFill")
                request.Headers.Add("X-Grace-Test-Cache-Redemption-Gate-Port", string gatePort)
                request.Content <- createJsonContent redemption
                let responseTask = caller.SendAsync(request)
                use timeout = new Threading.CancellationTokenSource(TimeSpan.FromSeconds(20.0))
                use! serverGate = listener.AcceptTcpClientAsync(timeout.Token)
                use stream = serverGate.GetStream()
                use reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true)
                use writer = new StreamWriter(stream, Encoding.UTF8, 1024, true)
                let! ready = reader.ReadLineAsync(timeout.Token)
                Assert.That(ready, Is.EqualTo("cache-descriptor-ready"))
                do! changeReaderRole false callerId repositoryId
                do! writer.WriteLineAsync("release".AsMemory(), timeout.Token)
                do! writer.FlushAsync(timeout.Token)
                use! response = responseTask
                let! body = response.Content.ReadAsStringAsync()
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), body)
                Assert.That(body, Does.Not.Contain("sourceUri"))
                Assert.That(body, Does.Not.Contain("sig="))
                Assert.That(body, Does.Not.Contain("SharedAccessSignature"))
                use finalMissRequest = new HttpRequestMessage(HttpMethod.Get, artifactPath)
                finalMissRequest.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", preparation.ArtifactGrant)
                use! finalMiss = cacheClient.SendAsync(finalMissRequest)
                Assert.That(finalMiss.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
            finally
                AspireTestHost.releaseDescriptionClearPreAppendTestGate listener

                if not cache.HasExited then
                    cache.Kill(true)

                cache.WaitForExit()
                Directory.Delete(cacheRoot, true)
        }
