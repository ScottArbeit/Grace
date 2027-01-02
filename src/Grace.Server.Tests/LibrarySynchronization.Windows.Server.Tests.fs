namespace Grace.Server.Tests

open Grace.CLI.Command
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Library
open Microsoft.Data.Sqlite
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Builder
open System.Linq
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks

/// Runs the Windows two-working-copy Library tracer against the shared Aspire server.
[<NonParallelizable>]
module LibrarySynchronizationWindowsServerTests =

    /// Captures one external Grace CLI process result without hiding its diagnostics.
    type internal ProcessResult = { ExitCode: int; StandardOutput: string; StandardError: string }

    /// Forwards real SDK requests through Kestrel with the fixture principal and bounded failure injection.
    type private AuthenticatedProxy(serverBaseAddress: string, principalId: string) =
        let client = new HttpClient()
        let requestTrace = ConcurrentQueue<string>()
        let mutable recoveryObserver: (string -> string -> HttpStatusCode -> string -> bool) option = None
        let mutable dropNextAcceptedSubmit = 0
        let mutable refuseSubmissions = 0
        let mutable droppedAcceptedSubmitCount = 0
        let mutable submitRequestCount = 0
        let mutable manifestUploadCount = 0
        let manifestCallbackLock = obj ()
        let mutable afterNextManifestUpload: (unit -> unit) option = None
        let mutable afterNextContentRead: (unit -> unit) option = None
        let mutable afterNextBootstrap: (unit -> Task) option = None
        let mutable beforeNextChangesGet: (unit -> unit) option = None
        let mutable beforeNextSubmit: (unit -> Task) option = None
        let mutable singleItemBootstrapPages = false
        let mutable singleChangePages = false
        let mutable injectGap = 0
        let mutable replacementCursor: string option = None
        let mutable lastChangesStatus = 0
        let requestedCursors = ConcurrentQueue<string>()

        let port =
            use probe = new TcpListener(IPAddress.Loopback, 0)
            probe.Start()
            (probe.LocalEndpoint :?> IPEndPoint).Port

        let prefix = $"http://127.0.0.1:{port}"
        let builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder()
        do builder.WebHost.UseUrls(prefix) |> ignore
        let app = builder.Build()

        /// Keeps signed read paths unchanged while replacing only test authentication and selected responses.
        let forwardAsync (context: Microsoft.AspNetCore.Http.HttpContext) =
            task {
                let relative = context.Request.Path.ToString() + context.Request.QueryString.ToString()

                let tracePath =
                    if context.Request.Method = "GET" then
                        "/libraries/content/<signed>"
                    else
                        context.Request.Path.Value

                requestTrace.Enqueue($"{DateTime.UtcNow:O} start {context.Request.Method} {tracePath}")
                use forward = new HttpRequestMessage(HttpMethod(context.Request.Method), Uri(Uri(serverBaseAddress), relative))

                if context.Request.Method <> "GET" && context.Request.Method <> "HEAD" then
                    use buffer = new MemoryStream()
                    do! context.Request.Body.CopyToAsync(buffer)
                    forward.Content <- new ByteArrayContent(buffer.ToArray())

                for header in context.Request.Headers do
                    if
                        not (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        && not (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        && not (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    then
                        if
                            not (forward.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                            && not (isNull forward.Content)
                        then
                            forward.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray())
                            |> ignore

                forward.Headers.Remove("x-grace-user-id") |> ignore

                forward.Headers.TryAddWithoutValidation("x-grace-user-id", principalId)
                |> ignore

                let path = context.Request.Path.Value

                if
                    singleItemBootstrapPages
                    && (path = "/libraries/bootstrap/start" || path = "/libraries/bootstrap/continue")
                then
                    let! json = forward.Content.ReadAsStringAsync()

                    if path = "/libraries/bootstrap/start" then
                        let request = deserialize<Parameters.Library.StartLibraryBootstrapParameters> json
                        request.PageSize <- 1
                        forward.Content <- createJsonContent request
                    else
                        let request = deserialize<Parameters.Library.ContinueLibraryBootstrapParameters> json
                        request.PageSize <- 1
                        forward.Content <- createJsonContent request

                if path = "/libraries/changes/submit" then
                    Interlocked.Increment(&submitRequestCount) |> ignore

                    let callback =
                        lock manifestCallbackLock (fun () ->
                            let next = beforeNextSubmit in
                            beforeNextSubmit <- None
                            next)

                    match callback with
                    | Some action -> do! action ()
                    | None -> ()

                let mutable requestedCursor = ""

                if path = "/libraries/changes/get" then
                    let callback =
                        lock manifestCallbackLock (fun () ->
                            let next = beforeNextChangesGet in
                            beforeNextChangesGet <- None
                            next)

                    callback |> Option.iter (fun action -> action ())
                    let! requestJson = forward.Content.ReadAsStringAsync()
                    let request = deserialize<Parameters.Library.GetLibraryChangesParameters> requestJson
                    requestedCursor <- request.AfterCursor
                    requestedCursors.Enqueue request.AfterCursor

                    if singleChangePages then
                        request.PageSize <- 1
                        forward.Content <- createJsonContent request

                    let replacement =
                        lock manifestCallbackLock (fun () ->
                            let next = replacementCursor in
                            replacementCursor <- None
                            next)

                    replacement |> Option.iter (fun cursor -> request.AfterCursor <- cursor)

                    forward.Content <- createJsonContent request

                use! response =
                    if path = "/libraries/changes/submit" && Volatile.Read(&refuseSubmissions) = 1 then
                        Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
                    else
                        client.SendAsync(forward)

                requestTrace.Enqueue($"{DateTime.UtcNow:O} response {int response.StatusCode} {tracePath}")
                let! receivedBytes = response.Content.ReadAsByteArrayAsync()
                let mutable bytes = receivedBytes

                let! dropResponse =
                    task {
                        match recoveryObserver with
                        | Some observe when path = "/libraries/content/prepare" || path = "/libraries/changes/submit" ->
                            let! request = forward.Content.ReadAsStringAsync()
                            return observe path request response.StatusCode (System.Text.Encoding.UTF8.GetString receivedBytes)
                        | _ -> return false
                    }

                if response.IsSuccessStatusCode && path = "/libraries/bootstrap/start" then
                    let callback =
                        lock manifestCallbackLock (fun () ->
                            let next = afterNextBootstrap in
                            afterNextBootstrap <- None
                            next)

                    match callback with
                    | Some action -> do! action ()
                    | None -> ()

                if path = "/libraries/changes/get" then
                    Volatile.Write(&lastChangesStatus, int response.StatusCode)

                if
                    response.IsSuccessStatusCode
                    && path = "/libraries/changes/get"
                    && Interlocked.CompareExchange(&injectGap, 0, 1) = 1
                then
                    let envelope = deserialize<GraceReturnValue<LibraryChangePageDto>>(System.Text.Encoding.UTF8.GetString(bytes))
                    let empty = { envelope.ReturnValue with Changes = [||]; LastCursor = requestedCursor; HasMore = true }
                    bytes <- System.Text.Encoding.UTF8.GetBytes(serialize { envelope with ReturnValue = empty })

                if response.IsSuccessStatusCode && path = "/libraries/content/read" then
                    let callback =
                        lock manifestCallbackLock (fun () ->
                            let next = afterNextContentRead
                            afterNextContentRead <- None
                            next)

                    callback |> Option.iter (fun action -> action ())

                if response.IsSuccessStatusCode && path = "/storage/finalizeManifestUpload" then
                    Interlocked.Increment(&manifestUploadCount) |> ignore

                    let callback =
                        lock manifestCallbackLock (fun () ->
                            let next = afterNextManifestUpload in
                            afterNextManifestUpload <- None
                            next)

                    callback |> Option.iter (fun action -> action ())

                if
                    response.IsSuccessStatusCode
                    && path = "/libraries/changes/submit"
                    && Interlocked.CompareExchange(&dropNextAcceptedSubmit, 0, 1) = 1
                then
                    Interlocked.Increment(&droppedAcceptedSubmitCount) |> ignore

                    context.Response.StatusCode <- 502
                elif dropResponse then
                    context.Response.StatusCode <- 502
                else
                    context.Response.StatusCode <- int response.StatusCode

                    for header in response.Headers do
                        if not (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) then
                            context.Response.Headers[header.Key] <- Microsoft.Extensions.Primitives.StringValues(header.Value |> Seq.toArray)

                    for header in response.Content.Headers do
                        if not (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) then
                            context.Response.Headers[header.Key] <- Microsoft.Extensions.Primitives.StringValues(header.Value |> Seq.toArray)

                    context.Response.ContentLength <- Nullable(int64 bytes.Length)
                    do! context.Response.Body.WriteAsync(bytes)

                TestContext.Progress.WriteLine($"Library proxy {context.Request.Method} response {context.Response.StatusCode}")
            }

        do
            app.Run(Microsoft.AspNetCore.Http.RequestDelegate(fun context -> forwardAsync context :> Task))
            app.StartAsync().GetAwaiter().GetResult()

        /// Observe Prepare and Submit after the server replies. Return true to withhold that response from the CLI.
        member _.ObserveRecovery(observer) = recoveryObserver <- Some observer

        /// Simulates the former server error before any part of the submitted change commits.
        member _.RefuseSubmissions(enabled) = Volatile.Write(&refuseSubmissions, if enabled then 1 else 0)

        /// Supplies the isolated CLI process endpoint.
        member _.BaseAddress = prefix

        /// Drops one real accepted response without changing the server operation.
        member _.DropNextAcceptedSubmitResponse() = Interlocked.Exchange(&dropNextAcceptedSubmit, 1) |> ignore

        /// Counts the deliberately lost accepted response.
        member _.DroppedAcceptedSubmitCount = Volatile.Read(&droppedAcceptedSubmitCount)
        /// Captures a saved edit while its earlier immutable source is uploading.
        member _.AfterNextManifestUpload(action) = lock manifestCallbackLock (fun () -> afterNextManifestUpload <- Some action)
        /// Saves a local edit after the server has prepared a real exact-revision content read.
        member _.AfterNextContentRead(action) = lock manifestCallbackLock (fun () -> afterNextContentRead <- Some action)
        /// Accepts a real remote edit after an immutable baseline was selected and before its first page reaches the joining copy.
        member _.AfterNextBootstrap(action) = lock manifestCallbackLock (fun () -> afterNextBootstrap <- Some action)
        /// Observes the installed baseline immediately before the joining copy asks for later accepted changes.
        member _.BeforeNextChangesGet(action) = lock manifestCallbackLock (fun () -> beforeNextChangesGet <- Some action)
        /// Runs one competing real mutation after local intent/request persistence and before submission reaches the server.
        member _.BeforeNextSubmit(action) = lock manifestCallbackLock (fun () -> beforeNextSubmit <- Some action)
        /// Exercises the actual server's immutable continuation route with one item per page.
        member _.UseSingleItemBootstrapPages() = singleItemBootstrapPages <- true

        /// Makes every change page hold one change, so a pull of several changes spans several pages.
        member _.UseSingleChangePages() = singleChangePages <- true
        /// Simulates one empty visibility page in place of the real response; the real changes stay on the server.
        member _.InjectEmptyVisibilityPage() = Interlocked.Exchange(&injectGap, 1) |> ignore
        /// Sends the next change request with this cursor instead of the copy's own, so the real server judges it.
        member _.ReplaceNextChangesCursor(cursor: string) = lock manifestCallbackLock (fun () -> replacementCursor <- Some cursor)
        /// Exposes the cursors the copy requested changes after, in order, without interpreting them.
        member _.RequestedCursors = requestedCursors.ToArray()
        /// Returns the HTTP status of the most recent change request the real server answered.
        member _.LastChangesStatus = Volatile.Read(&lastChangesStatus)
        /// Counts actual submissions, including idempotent retries.
        member _.SubmitRequestCount = Volatile.Read(&submitRequestCount)
        /// Counts finalized source uploads.
        member _.ManifestUploadCount = Volatile.Read(&manifestUploadCount)

        interface IDisposable with
            member _.Dispose() =
                requestTrace.ToArray() |> Array.iter Console.WriteLine

                app.StopAsync().GetAwaiter().GetResult()

                app.DisposeAsync().AsTask().GetAwaiter().GetResult()

                client.Dispose()

    /// Requires one HTTP response to carry the expected typed Grace envelope.
    let private requireReturnValueAsync<'T> (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            return (deserialize<GraceReturnValue<'T>> body).ReturnValue
        }

    /// Creates an isolated repository with the given id and grants the shared Aspire principal repository administration.
    let private createRepositoryWithIdAsync (repositoryId: Guid) =
        task {
            let create = Parameters.Repository.CreateRepositoryParameters()
            create.OwnerId <- ownerId
            create.OrganizationId <- organizationId
            create.RepositoryId <- repositoryId.ToString("D")
            create.RepositoryName <- $"LibraryTracer{repositoryId:N}"
            create.CorrelationId <- generateCorrelationId ()
            use! createResponse = Client.PostAsync("/repository/create", createJsonContent create)
            let! _ = requireReturnValueAsync<Grace.Types.Repository.CreateRepositoryResult> createResponse

            let grant = Parameters.Access.GrantRoleParameters()
            grant.OwnerId <- ownerId
            grant.OrganizationId <- organizationId
            grant.RepositoryId <- repositoryId.ToString("D")
            grant.PrincipalType <- "User"
            grant.PrincipalId <- testUserId
            grant.ScopeKind <- "repo"
            grant.RoleId <- "RepositoryAdmin"
            grant.Source <- "test"
            grant.CorrelationId <- generateCorrelationId ()
            use! grantResponse = Client.PostAsync("/authorize/grant-role", createJsonContent grant)
            let! grantBody = grantResponse.Content.ReadAsStringAsync()
            Assert.That(grantResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), grantBody)
            return repositoryId
        }

    /// Creates an isolated repository and grants the shared Aspire principal repository administration.
    let private createRepositoryAsync () = createRepositoryWithIdAsync (Guid.NewGuid())

    /// Reads the repository's current Library catalog through the public route.
    let private catalogAsync (repositoryId: Guid) =
        task {
            let catalog = Parameters.Library.GetLibraryCatalogParameters()
            catalog.OwnerId <- ownerId
            catalog.OrganizationId <- organizationId
            catalog.RepositoryId <- repositoryId.ToString("D")
            catalog.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/catalog/get", createJsonContent catalog)
            return! requireReturnValueAsync<LibraryCatalogDto> response
        }

    /// Adds or removes one Library as an administrator would, against the catalog's current version.
    let private changeLibraryAsync (repositoryId: Guid) add (library: string) =
        task {
            let! current = catalogAsync repositoryId

            /// Scopes one catalog request to this repository.
            let scope (parameters: Parameters.Library.LibraryParameters) =
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId.ToString("D")
                parameters.CorrelationId <- generateCorrelationId ()

            let route, content =
                if add then
                    let request = Parameters.Library.AddLibraryParameters()
                    scope request
                    request.ExpectedVersion <- current.Version
                    request.LibraryPath <- library
                    request.OperationId <- Guid.NewGuid()
                    "/libraries/add", createJsonContent request
                else
                    let request = Parameters.Library.RemoveLibraryParameters()
                    scope request
                    request.ExpectedVersion <- current.Version
                    request.LibraryPath <- library
                    request.OperationId <- Guid.NewGuid()
                    "/libraries/remove", createJsonContent request

            use! response = Client.PostAsync(route, content)
            let! result = requireReturnValueAsync<LibraryCatalogChangeResultDto> response
            Assert.That(result.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize result)
            return result.LibraryCatalog
        }

    /// Adds the initially empty Library root using the unchanged public catalog contract.
    let private addLibraryAsync (repositoryId: Guid) =
        task {
            let catalog = Parameters.Library.GetLibraryCatalogParameters()
            catalog.OwnerId <- ownerId
            catalog.OrganizationId <- organizationId
            catalog.RepositoryId <- repositoryId.ToString("D")
            catalog.CorrelationId <- generateCorrelationId ()
            use! catalogResponse = Client.PostAsync("/libraries/catalog/get", createJsonContent catalog)
            let! current = requireReturnValueAsync<LibraryCatalogDto> catalogResponse

            let add = Parameters.Library.AddLibraryParameters()
            add.OwnerId <- ownerId
            add.OrganizationId <- organizationId
            add.RepositoryId <- repositoryId.ToString("D")
            add.ExpectedVersion <- current.Version
            add.LibraryPath <- "Library"
            add.OperationId <- Guid.NewGuid()
            add.CorrelationId <- generateCorrelationId ()
            use! addResponse = Client.PostAsync("/libraries/add", createJsonContent add)
            let! _ = requireReturnValueAsync<LibraryCatalogChangeResultDto> addResponse
            ()
        }

    /// Occupies one conflict candidate through the public namespace contract before the stale edit submits.
    let private occupyDirectoryAsync (repositoryId: Guid) parent name =
        task {
            let create = Parameters.Library.SubmitLibraryChangeParameters()
            create.OwnerId <- ownerId
            create.OrganizationId <- organizationId
            create.RepositoryId <- repositoryId.ToString("D")
            create.OperationId <- Guid.NewGuid()
            create.ChangeKind <- ChangeKind.CreateDirectory
            create.ItemKind <- ItemKind.Directory
            create.DestinationParent <- Some parent
            create.DestinationName <- name
            create.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent create)
            let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
            Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
            return receipt.Change.Value.Item
        }

    /// Frees an occupied name through the public namespace contract, as another person deleting the directory would.
    let private freeDirectoryAsync (repositoryId: Guid) (directory: LibraryItemDto) =
        task {
            let delete = Parameters.Library.SubmitLibraryChangeParameters()
            delete.OwnerId <- ownerId
            delete.OrganizationId <- organizationId
            delete.RepositoryId <- repositoryId.ToString("D")
            delete.OperationId <- Guid.NewGuid()
            delete.ChangeKind <- ChangeKind.Delete
            delete.ItemKind <- ItemKind.Directory
            delete.ItemId <- Nullable directory.ItemId
            delete.NamespacePrecondition <- Some { ItemId = directory.ItemId; ExpectedNamespaceVersion = directory.Namespace.Value.NamespaceVersion }
            delete.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent delete)
            let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
            Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
        }

    /// Writes the minimal repository configuration consumed by a fresh Grace CLI process.
    let private configureWorkingCopy root repositoryId serverUri =
        let graceDirectory = Directory.CreateDirectory(Path.Combine(root, Constants.GraceConfigDirectory))

        Directory.CreateDirectory(Path.Combine(root, "Library")) |> ignore

        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.Parse ownerId
        configuration.OrganizationId <- Guid.Parse organizationId
        configuration.RepositoryId <- repositoryId
        configuration.ServerUri <- serverUri
        configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
        saveConfigFile (Path.Combine(graceDirectory.FullName, Constants.GraceConfigFileName)) configuration

    /// Runs one real CLI process from the selected working copy, with extra environment variables, and preserves bounded
    /// failure output.
    let private runGraceWithEnvironmentAsync (environment: (string * string) list) token workingDirectory serverUri arguments =
        task {
            let cliAssembly =
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))

            let startInfo = ProcessStartInfo("dotnet")
            startInfo.WorkingDirectory <- workingDirectory
            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            startInfo.UseShellExecute <- false

            token
            |> Option.iter (fun value -> startInfo.Environment[Constants.EnvironmentVariables.GraceToken] <- value)

            startInfo.Environment[Constants.EnvironmentVariables.GraceServerUri] <- serverUri

            for name, value in environment do
                startInfo.Environment[name] <- value

            Grace.CLI.Tests.TestUserDirectory.addTo startInfo
            startInfo.ArgumentList.Add(cliAssembly)

            for argument in arguments do
                startInfo.ArgumentList.Add(argument)

            use cliProcess = new Process(StartInfo = startInfo)

            if not (cliProcess.Start()) then
                invalidOp "Grace CLI process did not start."

            let standardOutput = cliProcess.StandardOutput.ReadToEndAsync()
            let standardError = cliProcess.StandardError.ReadToEndAsync()
            use timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2.0))

            try
                do! cliProcess.WaitForExitAsync(timeout.Token)
            with :? OperationCanceledException ->
                cliProcess.Kill(entireProcessTree = true)
                invalidOp $"Grace CLI timed out: {String.Join(' ', arguments)}"

            let! output = standardOutput
            let! error = standardError
            return { ExitCode = cliProcess.ExitCode; StandardOutput = output; StandardError = error }
        }

    /// Runs one real CLI process from the selected working copy and preserves bounded failure output.
    let internal runGraceWithTokenAsync token workingDirectory serverUri arguments = runGraceWithEnvironmentAsync [] token workingDirectory serverUri arguments

    /// Runs the fixture-authenticated CLI without changing the parent test process authentication.
    let private runGraceAsync workingDirectory serverUri arguments = runGraceWithTokenAsync None workingDirectory serverUri arguments

    /// Requires one successful CLI command and returns its JSON output for state assertions.
    let private requireGraceSuccessAsync workingDirectory serverUri arguments =
        task {
            let! result = runGraceAsync workingDirectory serverUri arguments

            Assert.That(
                result.ExitCode,
                Is.EqualTo(0),
                $"stdout:{Environment.NewLine}{result.StandardOutput}{Environment.NewLine}stderr:{Environment.NewLine}{result.StandardError}"
            )

            return result.StandardOutput
        }

    /// Switches to the hosted initial Promotion and compares it from a fresh CLI process after a local Library edit.
    [<Test>]
    let ``hosted Switch and Diff preserve local Library files`` () =
        task {
            let! repository, branch = ReferenceLibraryAnchorServerTests.createLibraryRepositoryAsync ()
            let reference = branch.LatestPromotion
            Assert.That(reference.ReferenceId, Is.Not.EqualTo Guid.Empty)
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            // Switch requires a complete predecessor tree. The initial Promotion has no tracked files to materialize.
            let getTree = DirectoryVersion.GetParameters()
            LibraryHttp.scope repository getTree
            getTree.DirectoryVersionId <- string reference.DirectoryId
            getTree.CorrelationId <- generateCorrelationId ()
            let! tree, _ = LibraryHttp.post<Grace.Types.DirectoryVersion.DirectoryVersionDto array> "/directory/GetDirectoryVersionsRecursive" getTree

            let status =
                Branch.validatedSelectedTreeStatus GraceStatus.Default tree
                |> Result.defaultWith invalidOp

            Assert.That(status.RootDirectoryId, Is.EqualTo reference.DirectoryId)
            Assert.That(status.Index.Count, Is.EqualTo 1)
            Assert.That(status.Index[status.RootDirectoryId].Files, Is.Empty)

            for selector, value in
                [
                    "--reference-id", string reference.ReferenceId
                    "--sha256-hash", string reference.Sha256Hash
                    "--blake3-hash", string reference.Blake3Hash
                    "--to-branch-name", string branch.BranchName
                    "--to-branch-id", string branch.BranchId
                ] do
                TestContext.Progress.WriteLine(selector)
                // Each selector starts with its own working copy and completion history.
                let root = Directory.CreateTempSubdirectory("grace-switch-library-").FullName
                let directory = Directory.CreateDirectory(Path.Combine(root, Constants.GraceConfigDirectory))
                let configuration = GraceConfiguration()
                configuration.OwnerId <- Guid.Parse ownerId
                configuration.OrganizationId <- Guid.Parse organizationId
                configuration.RepositoryId <- Guid.Parse repository
                configuration.BranchId <- branch.BranchId
                configuration.BranchName <- branch.BranchName
                configuration.ServerUri <- proxy.BaseAddress
                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                saveConfigFile (Path.Combine(directory.FullName, Constants.GraceConfigFileName)) configuration

                let! _ = Grace.CLI.LocalStateDb.replaceStatusSnapshot (Path.Combine(directory.FullName, Constants.GraceLocalStateDbFileName)) status
                let library = Directory.CreateDirectory(Path.Combine(root, "Library"))
                let file = Path.Combine(library.FullName, "private.bin")

                /// Record the filesystem's timestamp precision and check both contents and modification time.
                let writeAndCapture (bytes: byte array) =
                    File.WriteAllBytes(file, bytes)
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1.0))
                    let timestamp = File.GetLastWriteTimeUtc file

                    fun () ->
                        Assert.That(File.ReadAllBytes file, Is.EqualTo bytes)
                        Assert.That(File.GetLastWriteTimeUtc file, Is.EqualTo timestamp)

                let run = requireGraceSuccessAsync root proxy.BaseAddress
                let beforeSwitch = writeAndCapture [| 0uy; 255uy |]
                let! _ = run [| "branch"; "switch"; selector; value |]
                beforeSwitch ()
                let beforeDiff = writeAndCapture [| 17uy |]

                let! output =
                    run
                        [|
                            "diff"
                            "directoryid"
                            "--directory-version-id-1"
                            string reference.DirectoryId
                        |]

                beforeDiff ()
                Assert.That(output, Does.Contain "No differences found.")
                Assert.That(output, Does.Not.Contain "private.bin")
        }

    /// Counts durable WDU completions to prove Library synchronization did not create a fourth caller.
    let private countWduCompletions root =
        let path = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
        use connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly")
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT COUNT(*) FROM working_directory_update_completions;"
        Convert.ToInt32(command.ExecuteScalar())

    /// Executes a fixture-only SQLite assertion or failure trigger against one disposable copy.
    let private localSql root sql =
        let path = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
        use connection = new SqliteConnection($"Data Source={path};Pooling=False")
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteScalar()

    /// Supplies the public local synchronization verb with machine-readable output.
    let private syncCommand verb = [| "library"; "sync"; verb; "--output"; "Json" |]

    /// Locates the existing shared local database for assertions against a disposable copy.
    let private localDb root = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

    /// Pauses through a fresh CLI and verifies restart preserves every repository and operation field except pause.
    let private pauseRetainingAsync root repositoryId (proxy: AuthenticatedProxy) =
        task {
            let before =
                Grace.CLI.LibraryLocalState.readRepository (localDb root) repositoryId
                |> Option.get

            let operations = Grace.CLI.LibraryLocalState.readOperations (localDb root) repositoryId
            let uploads, submits = proxy.ManifestUploadCount, proxy.SubmitRequestCount
            let! _ = requireGraceSuccessAsync root proxy.BaseAddress (syncCommand "pause")
            let! status = requireGraceSuccessAsync root proxy.BaseAddress (syncCommand "status")
            Assert.That(status, Does.Contain("\"Paused\": true"))
            Assert.That(Grace.CLI.LibraryLocalState.readRepository (localDb root) repositoryId, Is.EqualTo(Some { before with Paused = true }))

            Assert.That(
                Grace.CLI.LibraryLocalState.readOperations (localDb root) repositoryId,
                Is.EqualTo<Grace.CLI.LibraryLocalState.PendingOperation>(operations)
            )

            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploads))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submits))
        }

    /// Renames one item over HTTP, as another copy or a tool would.
    let private renameOverHttpAsync (repositoryId: Guid) (item: LibraryItemDto) (name: string) =
        task {
            let request = Parameters.Library.SubmitLibraryChangeParameters()
            request.OwnerId <- ownerId
            request.OrganizationId <- organizationId
            request.RepositoryId <- repositoryId.ToString("D")
            request.OperationId <- Guid.NewGuid()
            request.ChangeKind <- ChangeKind.Rename
            request.ItemKind <- item.ItemKind
            request.ItemId <- Nullable item.ItemId
            request.NamespacePrecondition <- Some { ItemId = item.ItemId; ExpectedNamespaceVersion = item.Namespace.Value.NamespaceVersion }
            request.DestinationName <- name
            request.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent request)
            let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
            Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
        }

    /// Orders a real file rename or deletion ahead of a saved edit in the other working copy.
    let private changeNamespaceAsync (repositoryId: Guid) (item: LibraryItemDto) deleted =
        task {
            let request = Parameters.Library.SubmitLibraryChangeParameters()
            request.OwnerId <- ownerId
            request.OrganizationId <- organizationId
            request.RepositoryId <- repositoryId.ToString("D")
            request.OperationId <- Guid.NewGuid()
            request.ItemId <- Nullable item.ItemId
            request.ItemKind <- ItemKind.File
            request.NamespacePrecondition <- Some { ItemId = item.ItemId; ExpectedNamespaceVersion = item.Namespace.Value.NamespaceVersion }
            request.CorrelationId <- generateCorrelationId ()

            if deleted then
                request.ChangeKind <- ChangeKind.Delete

                request.ContentPrecondition <-
                    Some
                        {
                            ItemId = item.ItemId
                            ExpectedContentVersionId = item.Content.Value.ContentVersionId
                            ExpectedContentRevision = item.ContentRevision.Value
                        }
            else
                request.ChangeKind <- ChangeKind.Rename
                request.DestinationName <- "renamed.txt"

            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent request)
            let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
            Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
            return receipt.Change.Value
        }

    /// Creates two enabled empty copies of a new repository with the given id before any positive or excluded file is
    /// observed.
    let private enableCopiesWithRepositoryAsync label (repositoryId: Guid) =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-library-{label}-{Guid.NewGuid():N}")
            Console.WriteLine($"Library working copies: {root}")
            let copyA, copyB = Path.Combine(root, "A"), Path.Combine(root, "B")
            Directory.CreateDirectory(copyA) |> ignore
            Directory.CreateDirectory(copyB) |> ignore
            let! repositoryId = createRepositoryWithIdAsync repositoryId
            do! addLibraryAsync repositoryId
            let proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copyA repositoryId proxy.BaseAddress
            configureWorkingCopy copyB repositoryId proxy.BaseAddress
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "enable")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "enable")
            return copyA, copyB, repositoryId, proxy
        }

    /// Creates two enabled empty copies before any positive or excluded file is observed.
    let private enableCopiesAsync label = enableCopiesWithRepositoryAsync label (Guid.NewGuid())

    /// Retains exact local state when resume meets a changed remote catalog or a cursor the server didn't issue.
    [<TestCase("removedLibrary"); TestCase("unrecognizedCursor")>]
    let ``resume stops active with retained state when remote participation boundary changes`` scenario =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, _, repositoryId, createdProxy = enableCopiesAsync ("pause-" + scenario)
            use proxy = createdProxy

            // An added Library is followed automatically, so the change this copy can't follow is a removal.
            if scenario = "removedLibrary" then
                let! _ = changeLibraryAsync repositoryId true "OtherLibrary"
                ()

            File.WriteAllText(Path.Combine(copyA, "Library", "retained.txt"), "retained original")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            do! pauseRetainingAsync copyA repositoryId proxy

            let before =
                Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId
                |> Option.get

            let operations = Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId

            if scenario = "removedLibrary" then
                let! _ = changeLibraryAsync repositoryId false "OtherLibrary"
                ()
            else
                proxy.ReplaceNextChangesCursor("fixture-unrecognized-cursor")

            let! blocked = runGraceAsync copyA proxy.BaseAddress (syncCommand "resume")
            Assert.That(blocked.ExitCode, Is.Not.Zero)

            if scenario = "unrecognizedCursor" then
                Assert.That(proxy.LastChangesStatus, Is.EqualTo(400))

            Assert.That(
                Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId,
                Is.EqualTo(Some { before with Paused = false; State = "blocked" })
            )

            Assert.That(
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId,
                Is.EqualTo<Grace.CLI.LibraryLocalState.PendingOperation>(operations)
            )

            Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", "retained.txt")), Is.EqualTo("retained original"))
        }

    /// Connects a fresh working copy to the repository's main branch with saves enabled, as Watch requires, and returns
    /// the branch, its initial root directory version and the token that Watch and the copy's CLI calls use.
    let private connectWatchedCopyAsync (repositoryId: Guid) (copyA: string) =
        task {
            Directory.CreateDirectory(copyA) |> ignore
            // Watch requires an actual Reference boundary; the Library-only fixture starts with no branch content.
            let branchParameters = BranchServerTestHelpers.getBranchParameters (string repositoryId) ""
            branchParameters.BranchName <- "main"
            use! branchResponse = Client.PostAsync("/branch/get", createJsonContent branchParameters)
            let! branch = requireReturnValueAsync<Grace.Types.Branch.BranchDto> branchResponse
            let enableSave = Parameters.Branch.EnableFeatureParameters()
            enableSave.OwnerId <- ownerId
            enableSave.OrganizationId <- organizationId
            enableSave.RepositoryId <- string repositoryId
            enableSave.BranchId <- string branch.BranchId
            enableSave.Enabled <- true
            enableSave.CorrelationId <- generateCorrelationId ()
            use! saveEnabled = Client.PostAsync("/branch/enableSave", createJsonContent enableSave)
            let! _ = requireReturnValueAsync<string> saveEnabled
            let initialRoot = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) (string repositoryId) (RelativePath ".") []
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync (string repositoryId) [ initialRoot ]
            use! saved = BranchServerTestHelpers.saveReferenceResponseAsync (string repositoryId) branch initialRoot.DirectoryVersionId initialRoot.Sha256Hash
            let! savedBody = saved.Content.ReadAsStringAsync()
            Assert.That(saved.IsSuccessStatusCode, Is.True, savedBody)
            let! seededBranch = BranchServerTestHelpers.getBranchAsync (string repositoryId) (string branch.BranchId)
            Assert.That(seededBranch.LatestSave.DirectoryId, Is.EqualTo(initialRoot.DirectoryVersionId))
            let tokenParameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            tokenParameters.TokenName <- $"library-watch-{Guid.NewGuid():N}"
            tokenParameters.CorrelationId <- generateCorrelationId ()
            use! tokenResponse = Client.PostAsync("/authenticate/token/create", createJsonContent tokenParameters)
            let! token = requireReturnValueAsync<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated> tokenResponse

            let! connected =
                runGraceWithTokenAsync
                    (Some token.Token)
                    copyA
                    graceServerBaseAddress
                    [|
                        "connect"
                        "--owner-id"
                        ownerId
                        "--organization-id"
                        organizationId
                        "--repository-id"
                        string repositoryId
                        "--server-address"
                        graceServerBaseAddress
                        "--reference-id"
                        string seededBranch.LatestSave.ReferenceId
                    |]

            Assert.That(connected.ExitCode, Is.Zero, connected.StandardOutput + connected.StandardError)

            Directory.CreateDirectory(Path.Combine(copyA, "Library")) |> ignore

            return branch, initialRoot, token.Token
        }

    /// Starts `grace watch` in a working copy with real credentials and collects its output lines.
    let internal startWatch (copyA: string) (token: string) =
        let startInfo = ProcessStartInfo("dotnet")
        startInfo.WorkingDirectory <- copyA
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true

        startInfo.Environment[Constants.EnvironmentVariables.GraceServerUri] <- graceServerBaseAddress

        startInfo.Environment[Constants.EnvironmentVariables.GraceToken] <- token

        Grace.CLI.Tests.TestUserDirectory.addTo startInfo

        startInfo.ArgumentList.Add(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))
        )

        startInfo.ArgumentList.Add("watch")
        startInfo.ArgumentList.Add("--output")
        startInfo.ArgumentList.Add("Verbose")
        let watch = new Process(StartInfo = startInfo)
        let output = ConcurrentQueue<string>()

        watch.OutputDataReceived.Add(fun line ->
            if not (isNull line.Data) then
                output.Enqueue(line.Data))

        watch.ErrorDataReceived.Add(fun line ->
            if not (isNull line.Data) then
                output.Enqueue(line.Data))

        Assert.That(watch.Start(), Is.True)
        watch.BeginOutputReadLine()
        watch.BeginErrorReadLine()
        watch, output

    /// Waits for an observable condition while Watch keeps running, with Watch's output on failure.
    let private waitWhileWatchRuns (watch: Process) (output: ConcurrentQueue<string>) condition =
        task {
            let timer = Stopwatch.StartNew()

            while not (condition ())
                  && not watch.HasExited
                  && timer.Elapsed < TimeSpan.FromSeconds(45.0) do
                do! Task.Delay(100)

            Assert.That(watch.HasExited, Is.False, String.Join(Environment.NewLine, output))
            Assert.That(condition (), Is.True, String.Join(Environment.NewLine, output))
        }

    /// Creates a child with its own Commit and a newer Promotion on its parent.
    let private prepareRebaseAsync repositoryId =
        task {
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parent = BranchServerTestHelpers.createBranchAsync repositoryId main $"Parent{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId parent
            do! BranchServerTestHelpers.enableAssignAsync repositoryId parent
            let! common = BranchServerTestHelpers.uploadTextFileAsync repositoryId "base.txt" "base"
            let! initial = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ common ]
            let! baseId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" parent initial
            let! updated = BranchServerTestHelpers.getBranchAsync repositoryId (string parent.BranchId)
            let! child = BranchServerTestHelpers.createBranchAsync repositoryId updated $"Child{Guid.NewGuid():N}"
            Assert.That(child.BasedOn.ReferenceId, Is.EqualTo(baseId))

            for route in [ "/branch/enableSave"; "/branch/enableCheckpoint"; "/branch/enableCommit" ] do
                do! BranchServerTestHelpers.enableBranchFeatureAsync repositoryId child route (generateCorrelationId ())

            let! local = BranchServerTestHelpers.uploadTextFileAsync repositoryId "child.txt" "local"
            let! childRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ common; local ]
            let! commit = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" child childRoot
            let! promoted = BranchServerTestHelpers.uploadTextFileAsync repositoryId "parent.txt" "promoted"
            let! parentRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ common; promoted ]
            let! promotion = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" updated parentRoot
            return child, commit, promotion
        }

    /// Reads the exact root named by the new Reference, even when Watch has since created another Save.
    let private checkPostRebaseRootAsync repositoryId childContent (reference: Grace.Types.Reference.ReferenceDto) =
        task {
            let request =
                Parameters.DirectoryVersion.GetParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    DirectoryVersionId = string reference.DirectoryId,
                    CorrelationId = generateCorrelationId ()
                )

            use! response = Client.PostAsync("/directory/get", createJsonContent request)
            let! result = requireReturnValueAsync<Grace.Types.DirectoryVersion.DirectoryVersionDto> response
            let root = result.DirectoryVersion
            Assert.That(root.DirectoryVersionId, Is.EqualTo(reference.DirectoryId))

            let expected =
                [|
                    "base.txt", "base"
                    "child.txt", childContent
                    "parent.txt", "promoted"
                    "after.txt", "after rebase"
                |]
                |> Array.map (fun (path, content) ->
                    let bytes = System.Text.Encoding.UTF8.GetBytes(content)
                    path, BranchServerTestHelpers.sha256Hex bytes, BranchServerTestHelpers.blake3Hex bytes)

            let actual =
                root.Files
                |> Seq.map (fun file -> string file.RelativePath, string file.Sha256Hash, string file.Blake3Hash)
                |> Seq.toArray

            Assert.That(actual, Is.EquivalentTo(expected))
        }

    /// Runs each command first after its own Rebase so Diff's implicit Save cannot supply another case's edit.
    [<TestCase("save", false); TestCase("checkpoint", false); TestCase("commit", false); TestCase("diff", false); TestCase("commit", true)>]
    let ``first command after Rebase includes the new file`` (command: string, withWatch: bool) =
        task {
            let repositoryId = repositoryIds[0]
            let! child, commit, promotion = prepareRebaseAsync repositoryId
            let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()
            let root = Directory.CreateTempSubdirectory("grace-post-rebase-").FullName
            let ipc = Grace.CLI.Services.IpcFileNameForRootDirectory root
            let mutable running: (Process * ConcurrentQueue<string>) option = None

            /// Uses the shared disposable-profile child launcher for every command.
            let run args =
                task {
                    let! result = runGraceWithTokenAsync (Some token) root graceServerBaseAddress args
                    Assert.That(result.ExitCode, Is.Zero, result.StandardOutput + result.StandardError)
                    return result.StandardOutput
                }

            /// Check Watch's mode and work queue along with the root it reports.
            let hasCleanRoot matchesRoot =
                try
                    let status = deserialize<Grace.CLI.Services.GraceWatchStatus>(File.ReadAllText ipc)

                    status.BranchId = child.BranchId
                    && matchesRoot status
                    && status.Mode = Grace.CLI.Services.GraceWatchRuntimeMode.HealthyIncremental
                    && status.IsWorkingTreeClean
                    && not status.HasPendingWatchWork
                with
                | :? IOException
                | :? System.Text.Json.JsonException -> false

            try
                let! _ =
                    run
                        [|
                            "connect"
                            "--owner-id"
                            ownerId
                            "--organization-id"
                            organizationId
                            "--repository-id"
                            repositoryId
                            "--branch-id"
                            string child.BranchId
                            "--server-address"
                            graceServerBaseAddress
                            "--reference-id"
                            string commit
                        |]

                let! _ = run [| "branch"; "checkpoint"; "-m"; "before rebase" |]
                let! before = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                Assert.That(before.LatestCheckpoint.ReferenceId, Is.Not.EqualTo(Guid.Empty))

                if withWatch then
                    let watch, output = startWatch root token
                    running <- Some(watch, output)

                    do! waitWhileWatchRuns watch output (fun () -> hasCleanRoot (fun status -> status.RootDirectoryId = before.LatestCheckpoint.DirectoryId))

                let elapsed = Stopwatch.StartNew()
                let! _ = run [| "branch"; "rebase" |]
                let! rebased = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                Assert.That(rebased.BasedOn.ReferenceId, Is.EqualTo(promotion))
                Assert.That(File.ReadAllText(Path.Combine(root, "parent.txt")), Is.EqualTo("promoted"))

                match running with
                | None -> Assert.That(File.Exists(ipc), Is.False)
                | Some(watch, output) ->
                    Assert.That(rebased.LatestSave.DirectoryId, Is.Not.EqualTo(before.LatestCheckpoint.DirectoryId))
                    do! waitWhileWatchRuns watch output (fun () -> hasCleanRoot (fun status -> status.RootDirectoryId = rebased.LatestSave.DirectoryId))

                File.WriteAllText(Path.Combine(root, "after.txt"), "after rebase")

                if command = "diff" then
                    let! output = run [| "diff"; "checkpoint"; "--output"; "Json" |]
                    use document = System.Text.Json.JsonDocument.Parse(output)

                    let diff =
                        document.RootElement.GetProperty("ReturnValue").GetRawText()
                        |> deserialize<Grace.Types.Diff.DiffDto>

                    // The server echoes request order in Properties. The cached Diff uses the actor key's GUID order.
                    let requestedRoot name =
                        let property =
                            document.RootElement.GetProperty("Properties").EnumerateArray()
                            |> Seq.filter (fun item -> item.GetProperty("Key").GetString() = name)
                            |> Seq.exactlyOne

                        property.GetProperty("Value").GetGuid()

                    let checkpointRoot = requestedRoot "DirectoryVersionId1"
                    let savedRoot = requestedRoot "DirectoryVersionId2"
                    Assert.That(checkpointRoot, Is.EqualTo(before.LatestCheckpoint.DirectoryId))
                    Assert.That(savedRoot, Is.Not.EqualTo(Guid.Empty))
                    Assert.That(savedRoot, Is.Not.EqualTo(checkpointRoot))
                    Assert.That(savedRoot, Is.Not.EqualTo(rebased.LatestSave.DirectoryId))
                    Assert.That([| diff.DirectoryVersionId1; diff.DirectoryVersionId2 |], Is.EquivalentTo([| checkpointRoot; savedRoot |]))

                    let additions =
                        diff.Differences
                        |> Seq.filter (fun change ->
                            change.DifferenceType = DifferenceType.Add
                            && change.FileSystemEntryType = FileSystemEntryType.File)
                        |> Seq.map (fun change -> string change.RelativePath)
                        |> Seq.toArray

                    Assert.That(additions, Is.EquivalentTo([| "parent.txt"; "after.txt" |]))
                else
                    let id = Guid.NewGuid()
                    let! _ = run [| "branch"; command; "-m"; "after rebase"; "--reference-id"; string id |]
                    let! reference = BranchServerTestHelpers.getReferenceAsync repositoryId child.BranchId id
                    Assert.That(reference.ReferenceId, Is.EqualTo(id))

                    let expectedType =
                        match command with
                        | "save" -> ReferenceType.Save
                        | "checkpoint" -> ReferenceType.Checkpoint
                        | "commit" -> ReferenceType.Commit
                        | _ -> invalidArg (nameof command) command

                    Assert.That(reference.ReferenceType, Is.EqualTo(expectedType))
                    do! checkPostRebaseRootAsync repositoryId "local" reference

                    match running with
                    | None -> ()
                    | Some(watch, output) ->
                        // A concurrent Watch Save can name a different DirectoryVersion for the same files.
                        do!
                            waitWhileWatchRuns watch output (fun () ->
                                hasCleanRoot (fun status ->
                                    status.RootDirectorySha256Hash = reference.Sha256Hash
                                    && status.RootDirectoryBlake3Hash = reference.Blake3Hash))

                if not withWatch then
                    Assert.That(File.Exists(ipc), Is.False, $"The {command} command left a Watch status file.")

                Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromMinutes(5.0)))

                running
                |> Option.iter (fun (watch, _) -> Assert.That(watch.HasExited, Is.False))
            finally
                running
                |> Option.iter (fun (watch, _) ->
                    use owned = watch

                    if not owned.HasExited then
                        owned.Kill(true)

                    owned.WaitForExit())

                Directory.Delete(root, true)
        }

    /// Hold Watch's lock and leave its upload queue undrained while the CLI rebases the same working copy.
    [<Test>]
    let ``Rebase refreshes the root while Watch has a pending edit and Commit includes both edits`` () =
        task {
            let repositoryId = repositoryIds[0]
            let! child, commit, promotion = prepareRebaseAsync repositoryId
            let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()
            let originalDirectory = Environment.CurrentDirectory
            let originalParseResult = Grace.CLI.Services.parseResult
            let root = Directory.CreateTempSubdirectory("grace-watch-pending-").FullName
            let path = Path.Combine(root, "child.txt")
            let edited = "child edit waiting for Watch"

            /// Use a separate CLI process so only Watch owns the lock and the pending queue.
            let run args =
                task {
                    let! result = runGraceWithTokenAsync (Some token) root graceServerBaseAddress args
                    Assert.That(result.ExitCode, Is.Zero, result.StandardOutput + result.StandardError)
                }

            /// Check the queued path and the state visible to other commands without draining or republishing it.
            let assertPending (expectedRoot: DirectoryVersionId) =
                task {
                    let work = Watch.pendingWatchWorkSnapshotWithoutCandidateDrainForTests ()
                    Assert.That(work.FilesToProcess, Does.Contain(path))
                    let! inspection = Grace.CLI.Services.inspectGraceWatchStatus ()
                    Assert.That(inspection.WatchIsRunning, Is.True)
                    Assert.That(inspection.EffectiveMode, Is.EqualTo(Some Grace.CLI.Services.GraceWatchRuntimeMode.HealthyIncremental))

                    let status =
                        inspection.Status
                        |> Option.defaultWith (fun () -> failwith "Missing Watch status.")

                    Assert.That(status.BranchId, Is.EqualTo(child.BranchId))
                    Assert.That(status.RootDirectoryId, Is.EqualTo(expectedRoot))
                    Assert.That(status.HasPendingWatchWork, Is.True)
                    Assert.That(status.IsWorkingTreeClean, Is.False)
                }

            try
                do!
                    run
                        [|
                            "connect"
                            "--owner-id"
                            ownerId
                            "--organization-id"
                            organizationId
                            "--repository-id"
                            repositoryId
                            "--branch-id"
                            string child.BranchId
                            "--server-address"
                            graceServerBaseAddress
                            "--reference-id"
                            string commit
                        |]

                Environment.CurrentDirectory <- root
                resetConfiguration ()
                Assert.That((Current()).BranchId, Is.EqualTo(child.BranchId))
                Grace.CLI.Services.parseResult <- Grace.CLI.GraceCommand.fullRootCommand.Value.Parse([| "watch" |])
                Watch.clearPendingWatchWorkForTests ()
                Watch.resetWatchIgnoreSnapshotForWatchTests ()
                let! claim = Grace.CLI.Services.claimGraceWatchInterprocessFile ()
                Assert.That(claim.Claimed, Is.True)

                try
                    match Watch.tryActivateWatchIgnoreSnapshotForWatchTests () with
                    | Error error -> failwith $"{error}"
                    | Ok() -> ()

                    let! initial = Grace.CLI.Services.readGraceStatusFile ()
                    Watch.setGraceStatusForWatchTests initial
                    Watch.updateGraceStatusDirectoryIds initial
                    File.WriteAllText(path, edited)
                    let! scan = Watch.tryScanForDifferencesWithWatchIgnoreSnapshotForWatchTests initial
                    let differences = scan |> Result.defaultWith (fun error -> failwith $"{error}")

                    for difference in differences do
                        Watch.queueStartupDifferenceForWatch difference

                    Watch.publishPendingWatchWorkTransitionIfNeededForWatchTests ()
                    do! assertPending initial.RootDirectoryId
                    let elapsed = Stopwatch.StartNew()
                    do! run [| "branch"; "rebase" |]
                    let! rebased = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                    Assert.That(rebased.BasedOn.ReferenceId, Is.EqualTo(promotion))
                    Assert.That(rebased.LatestSave.DirectoryId, Is.Not.EqualTo(initial.RootDirectoryId))
                    do! assertPending rebased.LatestSave.DirectoryId
                    Assert.That(File.ReadAllText(path), Is.EqualTo(edited))
                    File.WriteAllText(Path.Combine(root, "after.txt"), "after rebase")
                    let id = Guid.NewGuid()

                    do!
                        run
                            [|
                                "branch"
                                "commit"
                                "-m"
                                "while Watch has work"
                                "--reference-id"
                                string id
                            |]

                    let! reference = BranchServerTestHelpers.getReferenceAsync repositoryId child.BranchId id
                    Assert.That(reference.ReferenceId, Is.EqualTo(id))
                    Assert.That(reference.ReferenceType, Is.EqualTo(ReferenceType.Commit))
                    do! checkPostRebaseRootAsync repositoryId edited reference
                    do! assertPending rebased.LatestSave.DirectoryId
                    Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromMinutes(5.0)))
                finally
                    Grace.CLI.Services.releaseGraceWatchLock ()
                    Watch.clearPendingWatchWorkForTests ()
                    Watch.resetWatchIgnoreSnapshotForWatchTests ()
            finally
                Grace.CLI.Services.parseResult <- originalParseResult
                Environment.CurrentDirectory <- originalDirectory
                resetConfiguration ()
                // Release the pooled handle from readGraceStatusFile before Windows deletes the working copy.
                SqliteConnection.ClearAllPools()
                Directory.Delete(root, true)
        }

    /// Reads the complete tree from the Save's root, independently of Watch's working copy and object cache.
    let private savedFilesAsync (repositoryId: Guid) (rootId: DirectoryVersionId) =
        task {
            let request = Parameters.DirectoryVersion.GetParameters()
            request.OwnerId <- ownerId
            request.OrganizationId <- organizationId
            request.RepositoryId <- string repositoryId
            request.DirectoryVersionId <- string rootId
            request.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/directory/getDirectoryVersionsRecursive", createJsonContent request)
            let! tree = requireReturnValueAsync<Grace.Types.DirectoryVersion.DirectoryVersionDto array> response

            return
                tree
                |> Seq.collect (fun dto -> dto.DirectoryVersion.Files)
                |> Seq.map (fun file -> string file.RelativePath, string file.Blake3Hash)
                |> Seq.sort
                |> Seq.toArray
        }

    /// Watches a single bulk addition, checks the resulting Save, then proves Watch still accepts another change.
    [<Test>]
    let ``live Watch saves all 200 long paths and continues after shortening the message`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! repositoryId = createRepositoryAsync ()
            let root = Path.Combine(Path.GetTempPath(), $"bulk-{Guid.NewGuid():N}")
            let copy = Path.Combine(root, "copy")
            let! branch, initialRoot, token = connectWatchedCopyAsync repositoryId copy

            // Move a complete subtree into the watched copy so a timer tick cannot split the writes into small batches.
            let staging = Directory.CreateDirectory(Path.Combine(root, "staging"))
            let padding = String('x', 87)

            let expected =
                [|
                    for index in 1..200 do
                        let name = $"{index:D3}-{padding}.txt"
                        let bytes = System.Text.Encoding.UTF8.GetBytes($"contents of file {index}")
                        File.WriteAllBytes(Path.Combine(staging.FullName, name), bytes)
                        yield $"bulk/{name}", BranchServerTestHelpers.blake3Hex bytes
                |]

            let clock = Stopwatch.StartNew()

            /// Capture only this test's identifiers and paths in the NUnit result, including on assertion failure.
            let record (message: string) = TestContext.Out.WriteLine($"{clock.ElapsedMilliseconds}ms {message}")

            /// Read the connected copy without initializing or updating Watch's SQLite database.
            let readBoundary () =
                let settings = SqliteConnectionStringBuilder(DataSource = localDb copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1)
                use connection = new SqliteConnection(settings.ConnectionString)
                connection.Open()
                use command = connection.CreateCommand()

                command.CommandText <-
                    "SELECT event_cursor, root_directory_version_id FROM remote_reference_boundaries WHERE repository_id = $repo AND branch_id = $branch"

                command.Parameters.AddWithValue("$repo", string repositoryId) |> ignore
                command.Parameters.AddWithValue("$branch", string branch.BranchId) |> ignore
                use reader = command.ExecuteReader()
                if reader.Read() then Some(reader.GetString(0), reader.GetString(1)) else None

            let initialCursor, initialDirectory =
                readBoundary ()
                |> Option.defaultWith (fun () -> failwith "Connect did not persist a replay cursor.")

            record $"Connected cursor={initialCursor} root={initialDirectory}"
            let paths = Array.append (Array.map fst expected) [| "next.txt" |]
            let mutable previous = None

            /// Sample only generated paths. A cursor read and a filesystem scan are separate observations.
            let observeCopy () =
                let boundary =
                    try
                        readBoundary ()
                    with :? SqliteException as ex ->
                        record $"Cursor read unavailable code={ex.SqliteErrorCode}"
                        None

                let present = paths |> Array.filter (fun path -> File.Exists(Path.Combine(copy, path)))
                let snapshot = boundary, Directory.Exists(Path.Combine(copy, "bulk")), present

                if previous <> Some snapshot then
                    let _, bulkExists, _ = snapshot
                    let names = if present.Length = paths.Length then "all" else String.concat "," present
                    record $"Copy cursor/root={boundary} bulk={bulkExists} count={present.Length} paths={names}"
                    previous <- Some snapshot

            /// Recover server order from Connect's cursor, including Saves missed by LatestSave polling.
            let recordReplay () =
                task {
                    let request = Parameters.Branch.ReplayReferenceEventsParameters()
                    request.OwnerId <- ownerId
                    request.OrganizationId <- organizationId
                    request.RepositoryId <- string repositoryId
                    request.BranchId <- string branch.BranchId
                    request.CursorRepositoryId <- request.RepositoryId
                    request.CursorBranchId <- request.BranchId
                    request.EventCursor <- initialCursor
                    request.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync("/branch/replayReferenceEvents", createJsonContent request)

                    if response.StatusCode <> HttpStatusCode.OK then
                        record $"Replay unavailable HTTP {int response.StatusCode}"
                    else
                        let! body = response.Content.ReadAsStringAsync()
                        let replay = (deserialize<GraceReturnValue<Grace.Types.Reference.ReferenceReplayDto>> body).ReturnValue

                        for entry in replay.Events do
                            record $"Server cursor={entry.EventCursor} reference={entry.Reference.ReferenceId} root={entry.Reference.DirectoryId}"

                        record $"Scanned through {replay.ScannedThroughCursor}"
                }

            let watch, output = startWatch copy token
            use _watchProcess = watch

            /// Ignore earlier Saves while waiting for one Reference that reaches every expected file.
            let waitForSave previousRoot (files: (string * string) array) =
                task {
                    let timer = Stopwatch.StartNew()
                    let mutable observedRoot = previousRoot
                    let mutable observed = Array.empty<string * string>
                    let mutable found = None

                    while found.IsNone && not watch.HasExited && timer.Elapsed < TimeSpan.FromMinutes(5.0) do
                        observeCopy ()
                        let! current = BranchServerTestHelpers.getBranchAsync (string repositoryId) (string branch.BranchId)
                        let save = current.LatestSave

                        if save.DirectoryId <> observedRoot then
                            observedRoot <- save.DirectoryId
                            let! actual = savedFilesAsync repositoryId observedRoot
                            observed <- actual

                            let names =
                                actual
                                |> Array.map fst
                                |> Array.filter (fun path -> Array.contains path paths)
                                |> String.concat ","

                            record $"Save reference={save.ReferenceId} root={observedRoot} count={actual.Length} paths={names}"

                            if actual = files then
                                found <- Some save

                        if found.IsNone then
                            do! Task.Delay(1000)

                    observeCopy ()
                    // Avoid delaying the follow-up edit with a server round trip. Keep the original failure if replay is unavailable.
                    if found.IsNone || previousRoot <> initialRoot.DirectoryVersionId then
                        try
                            do! recordReplay ()
                        with ex ->
                            record $"Replay unavailable: {ex.GetType().Name}"

                    Assert.That(watch.HasExited, Is.False, "Watch exited while waiting for the Save.")
                    Assert.That(observed, Is.EqualTo(files), $"Unexpected paths or BLAKE3 hashes at root {observedRoot}.")
                    return Option.get found
                }

            try
                do! waitWhileWatchRuns watch output (fun () -> output |> Seq.exists (fun line -> line.Contains("Starting timer.")))
                Directory.Move(staging.FullName, Path.Combine(copy, "bulk"))
                let! bulk = waitForSave initialRoot.DirectoryVersionId expected
                let message = string bulk.ReferenceText
                Assert.That(message.Length, Is.LessThanOrEqualTo(4096))
                let lines = message.Split(Environment.NewLine)
                let listed = lines.Length - 1
                Assert.That(listed, Is.InRange(1, expected.Length - 1))
                let additions = expected |> Array.map (fun (path, _) -> $"Add {path}")
                Assert.That(lines[0 .. listed - 1], Is.Unique)
                Assert.That(lines[0 .. listed - 1], Is.SubsetOf(additions))
                Assert.That(lines[listed], Is.EqualTo($"and {expected.Length - listed} more files"))

                let probe = System.Text.Encoding.UTF8.GetBytes("after the bulk Save")
                File.WriteAllBytes(Path.Combine(copy, "next.txt"), probe)
                record $"Verified bulk Save {bulk.ReferenceId} and message, wrote next.txt"
                let finalFiles = Array.append expected [| "next.txt", BranchServerTestHelpers.blake3Hex probe |]
                let! next = waitForSave bulk.DirectoryId finalFiles
                Assert.That(next.ReferenceId, Is.Not.EqualTo(bulk.ReferenceId))

                TestContext.Progress.WriteLine(
                    $"Verified 200 files at Save {bulk.ReferenceId}, root {bulk.DirectoryId}, and follow-up Save {next.ReferenceId}."
                )
            finally
                if not watch.HasExited then
                    watch.Kill(true)

                Assert.That(watch.WaitForExit(10000), Is.True, "Watch did not exit after termination.")
        }


    /// Exercises a running Watch process with real authentication while CLI pause/resume races its periodic work.
    [<Test>]
    let ``live Watch and CLI pause retain local saves while another copy continues`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! _, copyB, repositoryId, createdProxy = enableCopiesAsync "live-pause"
            use proxy = createdProxy
            let copyA = Path.Combine(Path.GetDirectoryName(copyB), "Watched")
            let! branch, initialRoot, token = connectWatchedCopyAsync repositoryId copyA

            /// Uses the same real credentials for Watch and every CLI call from its directly configured copy.
            let requireWatched arguments =
                task {
                    let! result = runGraceWithTokenAsync (Some token) copyA graceServerBaseAddress arguments
                    Assert.That(result.ExitCode, Is.Zero, result.StandardOutput + result.StandardError)
                    return result.StandardOutput
                }

            let! _ = requireWatched (syncCommand "enable")
            let pathA = Path.Combine(copyA, "Library", "local.txt")
            let remoteA = Path.Combine(copyA, "Library", "remote.txt")
            let watch, output = startWatch copyA token
            use _watchProcess = watch

            /// Waits for an observable runtime condition with bounded process diagnostics on failure.
            let waitUntil condition = waitWhileWatchRuns watch output condition

            try
                do! waitUntil (fun () -> output |> Seq.exists (fun line -> line.Contains("Starting timer.")))

                File.WriteAllText(pathA, "positive Watch capture")

                do!
                    waitUntil (fun () ->
                        Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                        |> Array.exists (fun item -> item.Namespace |> Option.exists (fun ns -> ns.Name = "local.txt")))

                let! paused = requireWatched (syncCommand "pause")
                Assert.That(paused, Does.Contain("\"Paused\": true"))

                let! human = requireGraceSuccessAsync copyA proxy.BaseAddress [| "library"; "sync"; "pause"; "--output"; "Normal" |]

                Assert.That(human, Does.Contain("Enabled=True, Paused=True, State="))
                let frozen = Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                let before = Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId
                File.WriteAllText(pathA, "intermediate paused save")
                File.WriteAllText(pathA, "latest paused save")
                File.WriteAllText(Path.Combine(copyB, "Library", "remote.txt"), "other copy continues")
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

                let! _ =
                    requireGraceSuccessAsync
                        copyB
                        proxy.BaseAddress
                        [|
                            "library"
                            "rename"
                            "Library/local.txt"
                            "remote-renamed.txt"
                            "--output"
                            "Json"
                        |]

                let verbs = [| "run"; "enable" |]
                let mutable index = 0

                while index < verbs.Length do
                    let! blocked = runGraceWithTokenAsync (Some token) copyA graceServerBaseAddress (syncCommand verbs[index])
                    Assert.That(blocked.ExitCode, Is.Not.Zero)
                    Assert.That(blocked.StandardOutput, Does.Contain("sync resume"))
                    index <- index + 1

                let! rename =
                    runGraceAsync
                        copyA
                        proxy.BaseAddress
                        [|
                            "library"
                            "rename"
                            "Library/local.txt"
                            "renamed.txt"
                            "--output"
                            "Json"
                        |]

                Assert.That(rename.ExitCode, Is.Not.Zero)
                Assert.That(rename.StandardOutput, Does.Contain("sync resume"))
                do! Task.Delay(6500)
                Assert.That(watch.HasExited, Is.False, String.Join(Environment.NewLine, output))
                Assert.That(File.Exists(remoteA), Is.False)
                Assert.That(Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId, Is.EqualTo(before))

                Assert.That(
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId,
                    Is.EqualTo<Grace.CLI.LibraryLocalState.PendingOperation>(frozen)
                )

                let! _ = requireWatched (syncCommand "resume")
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
                Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", "remote-renamed.txt")), Is.EqualTo("latest paused save"))
                Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", "remote-renamed.txt")), Is.EqualTo("latest paused save"))
                Assert.That(File.Exists(pathA), Is.False)
                Assert.That(File.ReadAllText(remoteA), Is.EqualTo("other copy continues"))
                let! _ = requireWatched (syncCommand "pause")
                let completedWrite = File.GetLastWriteTimeUtc(remoteA)
                let! _ = requireWatched (syncCommand "resume")
                Assert.That(File.GetLastWriteTimeUtc(remoteA), Is.EqualTo(completedWrite))
                Assert.That(watch.HasExited, Is.False, String.Join(Environment.NewLine, output))
                let! afterBranch = BranchServerTestHelpers.getBranchAsync (string repositoryId) (string branch.BranchId)

                Assert.That(
                    afterBranch.LatestSave.DirectoryId,
                    Is.EqualTo(initialRoot.DirectoryVersionId),
                    "Library content entered version-control Save history."
                )
            finally
                if not watch.HasExited then
                    watch.Kill(true)

                watch.WaitForExit()
                output |> Seq.iter TestContext.Progress.WriteLine
        }

    /// A Library failure never stops Watch: while the Watched copy holds two spellings of one folder name (#1133), which
    /// stops Library sync until the person renames or removes one, Watch keeps saving version-controlled work, and
    /// status says what failed, where, and what to do next.
    [<Test>]
    let ``Watch keeps saving version-controlled work after a Library change is rejected`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! _, copyB, repositoryId, createdProxy = enableCopiesAsync "watch-survives"
            use proxy = createdProxy
            let copyA = Path.Combine(Path.GetDirectoryName(copyB), "Watched")
            let! branch, initialRoot, token = connectWatchedCopyAsync repositoryId copyA

            /// Runs one CLI command in the Watched copy with the credentials Watch uses.
            let runWatched arguments = runGraceWithTokenAsync (Some token) copyA graceServerBaseAddress arguments

            let! enabled = runWatched (syncCommand "enable")
            Assert.That(enabled.ExitCode, Is.Zero, enabled.StandardOutput + enabled.StandardError)

            // The Watched copy holds both spellings of one folder name, so Grace can't tell which one the person means.
            let composed, decomposed = "caf" + string (char 0x00E9), "cafe" + string (char 0x0301)
            let composedA = Path.Combine(copyA, "Library", composed)
            Directory.CreateDirectory(composedA) |> ignore
            File.WriteAllText(Path.Combine(composedA, "a.txt"), "composed folder")
            let decomposedA = Path.Combine(copyA, "Library", decomposed)
            Directory.CreateDirectory(decomposedA) |> ignore
            File.WriteAllText(Path.Combine(decomposedA, "b.txt"), "decomposed folder")

            let watch, output = startWatch copyA token
            use _watchProcess = watch

            try
                // Watch's first Library sync stops on the two spellings. Watch records it and keeps running.
                do!
                    waitWhileWatchRuns watch output (fun () ->
                        (Grace.CLI.LibraryLocalState.readHealth (localDb copyA) repositoryId).LastFailure
                        |> Option.exists (fun failure -> failure.Path = Some $"Library/{decomposed}"))

                do! waitWhileWatchRuns watch output (fun () -> output |> Seq.exists (fun line -> line.Contains("Library sync failed")))

                // Version-controlled work saved after the failure still produces a save reference.
                File.WriteAllText(Path.Combine(copyA, "notes.txt"), "version-controlled work after the Library failure")
                let timer = Stopwatch.StartNew()
                let mutable saved = false

                while not saved && not watch.HasExited && timer.Elapsed < TimeSpan.FromSeconds(60.0) do
                    let! current = BranchServerTestHelpers.getBranchAsync (string repositoryId) (string branch.BranchId)

                    saved <- current.LatestSave.DirectoryId <> initialRoot.DirectoryVersionId

                    if not saved then
                        do! Task.Delay(250)

                Assert.That(watch.HasExited, Is.False, String.Join(Environment.NewLine, output))

                Assert.That(
                    saved,
                    Is.True,
                    "Watch didn't save version-controlled work after the Library failure."
                    + Environment.NewLine
                    + String.Join(Environment.NewLine, output)
                )

                // Status says the copy is blocked and why. The path and next step, which JSON escapes, are checked in
                // the recorded failure that status reads.
                let! status = runWatched (syncCommand "status")
                Assert.That(status.ExitCode, Is.Zero, status.StandardOutput + status.StandardError)
                Assert.That(status.StandardOutput, Does.Contain("\"State\": \"blocked\""))
                Assert.That(status.StandardOutput, Does.Contain("holds two spellings of one name"))

                let failure = (Grace.CLI.LibraryLocalState.readHealth (localDb copyA) repositoryId).LastFailure.Value

                Assert.That(failure.Path, Is.EqualTo(Some $"Library/{decomposed}"))
                Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))

                // The Watched copy keeps both folders as they were.
                Assert.That(File.ReadAllText(Path.Combine(composedA, "a.txt")), Is.EqualTo("composed folder"))
                Assert.That(File.ReadAllText(Path.Combine(decomposedA, "b.txt")), Is.EqualTo("decomposed folder"))
                Assert.That(watch.HasExited, Is.False, String.Join(Environment.NewLine, output))
            finally
                if not watch.HasExited then
                    watch.Kill(true)

                watch.WaitForExit()
                output |> Seq.iter TestContext.Progress.WriteLine
        }

    /// A failed sync run is shown in status with its path and next step, and a later successful run clears it.
    [<Test>]
    let ``failed sync run is shown in status until a later run succeeds`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, _, repositoryId, createdProxy = enableCopiesAsync "status-recovery"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "status.txt"), "saved while the server is unreachable")
            proxy.BeforeNextSubmit(fun () -> Task.FromException(InvalidOperationException("Injected submit failure.")))

            let! failed = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(failed.ExitCode, Is.Not.Zero, failed.StandardOutput + failed.StandardError)

            let! blocked = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "status")
            Assert.That(blocked, Does.Contain("\"State\": \"blocked\""))

            let failure = (Grace.CLI.LibraryLocalState.readHealth (localDb copyA) repositoryId).LastFailure

            Assert.That(failure.IsSome, Is.True, blocked)
            Assert.That(failure.Value.Path, Is.EqualTo(Some "Library/status.txt"))
            Assert.That(failure.Value.NextStep, Is.EqualTo(LibrarySynchronization.retryNextStep))

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! current = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "status")
            Assert.That(current, Does.Contain("\"State\": \"current\""))
            let health = Grace.CLI.LibraryLocalState.readHealth (localDb copyA) repositoryId
            Assert.That(health.LastFailure, Is.EqualTo(None))
            Assert.That(health.LastSuccessAtUnixTicks.IsSome, Is.True)
        }

    /// Fills the repository locator shared by every Library request. It lives outside the test's task because a generic
    /// function inside one stops the task from compiling to a state machine.
    let private scopedTo (repositoryId: Guid) (parameters: #Parameters.Library.LibraryParameters) =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId.ToString("D")
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// A contributor with no Library role can read the catalog, which Watch needs on every copy, and still can't
    /// call a Library content route.
    [<Test>]
    let ``repository contributor without a Library role reads the catalog but not Library content`` () =
        task {
            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            let contributor = $"{Guid.NewGuid()}"
            let grant = Parameters.Access.GrantRoleParameters()
            grant.OwnerId <- ownerId
            grant.OrganizationId <- organizationId
            grant.RepositoryId <- repositoryId.ToString("D")
            grant.PrincipalType <- "User"
            grant.PrincipalId <- contributor
            grant.ScopeKind <- "repo"
            grant.RoleId <- "RepositoryContributor"
            grant.Source <- "test"
            grant.CorrelationId <- generateCorrelationId ()
            use! grantResponse = Client.PostAsync("/authorize/grant-role", createJsonContent grant)
            let! grantBody = grantResponse.Content.ReadAsStringAsync()
            Assert.That(grantResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), grantBody)

            use contributorClient = new HttpClient()
            contributorClient.BaseAddress <- Client.BaseAddress
            contributorClient.DefaultRequestHeaders.Add("x-grace-user-id", contributor)

            use! catalogResponse =
                contributorClient.PostAsync(
                    "/libraries/catalog/get",
                    createJsonContent (scopedTo repositoryId (Parameters.Library.GetLibraryCatalogParameters()))
                )

            let! catalog = requireReturnValueAsync<LibraryCatalogDto> catalogResponse
            Assert.That(catalog.Libraries, Is.EqualTo([| "Library" |]))

            use! changesResponse =
                contributorClient.PostAsync(
                    "/libraries/changes/get",
                    createJsonContent (scopedTo repositoryId (Parameters.Library.GetLibraryChangesParameters()))
                )

            Assert.That(changesResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let prepare = scopedTo repositoryId (Parameters.Library.PrepareLibraryContentParameters())
            prepare.OperationId <- Guid.NewGuid()
            prepare.Blake3Hash <- String('a', 64)
            prepare.Sha256Hash <- String('b', 64)
            prepare.Size <- 1L
            use! prepareResponse = contributorClient.PostAsync("/libraries/content/prepare", createJsonContent prepare)
            Assert.That(prepareResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            // A caller with no role in the repository can't see it, so the catalog route answers not-found, the same answer
            // a nonexistent repository gets (#1117).
            use outsiderClient = new HttpClient()
            outsiderClient.BaseAddress <- Client.BaseAddress
            outsiderClient.DefaultRequestHeaders.Add("x-grace-user-id", $"{Guid.NewGuid()}")

            use! outsiderResponse =
                outsiderClient.PostAsync("/libraries/catalog/get", createJsonContent (scopedTo repositoryId (Parameters.Library.GetLibraryCatalogParameters())))

            let! outsiderBody = outsiderResponse.Content.ReadAsStringAsync()
            Assert.That(outsiderResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), outsiderBody)
            Assert.That(outsiderBody, Does.Not.Contain("Library"), "The denial revealed catalog content.")
        }

    /// Proves committed object discovery, frozen-object upload and missing-reference blocking through actual CLI processes and the hosted server.
    [<TestCase("complete"); TestCase("missing"); TestCase("corrupt")>]
    let ``committed saved object resumes without caller identity and uploads frozen content`` scenario =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, proxy = enableCopiesAsync ("saved-object-" + scenario)
            use proxy = proxy
            let source = Path.Combine(copyA, "Library", "object.txt")
            let frozenBytes = Array.init 196609 (fun index -> byte (index % 251))
            File.WriteAllBytes(source, frozenBytes)
            let configuration = GraceConfiguration()
            configuration.RootDirectory <- copyA
            configuration.ObjectDirectory <- Path.Combine(copyA, ".grace", "objects")
            configuration.GraceStatusFile <- localDb copyA
            configuration.RepositoryId <- repositoryId
            let before = Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId

            /// Interrupts after the actual insert, discarding the caller's operation identity.
            let interruptCapture () =
                LibrarySynchronization.captureSavedWith (fun _ -> raise (OperationCanceledException())) configuration
                |> ignore

            Assert.That(Action interruptCapture, Throws.TypeOf<OperationCanceledException>())

            let pending =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.exactlyOne

            let locator = LibraryFilesystem.objectPath configuration pending.SourceObject.Value
            let timestamp = File.GetLastWriteTimeUtc locator
            do! pauseRetainingAsync copyA repositoryId proxy
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)

            Assert.That(
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId,
                Is.EqualTo<Grace.CLI.LibraryLocalState.PendingOperation>([| pending |])
            )

            Assert.That(File.GetLastWriteTimeUtc locator, Is.EqualTo(timestamp))
            File.WriteAllText(source, "distinct working bytes after committed capture")

            if scenario <> "complete" then
                if scenario = "missing" then
                    File.Delete(locator)
                else
                    File.WriteAllText(locator, "corrupt partial object")

                let! blocked = runGraceAsync copyA proxy.BaseAddress (syncCommand "resume")
                Assert.That(blocked.ExitCode, Is.Not.Zero)

                Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.Paused, Is.False)

                Assert.That(proxy.ManifestUploadCount, Is.Zero)
                Assert.That(proxy.SubmitRequestCount, Is.Zero)

                Assert.That(
                    (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor,
                    Is.EqualTo(before.Value.AppliedCursor)
                )

                let retained =
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                    |> Array.find (fun operation -> operation.OperationId = pending.OperationId)

                Assert.That(retained, Is.EqualTo(pending))
                Assert.That(File.ReadAllText(source), Is.EqualTo("distinct working bytes after committed capture"))
                // Restore the exact test backup explicitly; production never repairs from changed working bytes.
                File.WriteAllBytes(locator, frozenBytes)

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "resume")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let completed =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.find (fun operation -> operation.OperationId = pending.OperationId)

            Assert.That(completed.Terminal, Is.True)
            Assert.That(completed.SourceObject, Is.EqualTo(pending.SourceObject))
            Assert.That(completed.Accepted.Value.Item.Content.Value.Size, Is.EqualTo(int64 frozenBytes.Length))
            Assert.That(completed.Accepted.Value.Item.Content.Value.Sha256Hash, Is.EqualTo(pending.SourceObject.Value.Content.Sha256Hash))
            Assert.That(File.ReadAllBytes(locator), Is.EqualTo<byte>(frozenBytes))
            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(2))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(2))
            Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", "object.txt")), Is.EqualTo("distinct working bytes after committed capture"))
            let finalWrite = File.GetLastWriteTimeUtc(source)
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(2))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(2))
            Assert.That(File.GetLastWriteTimeUtc(source), Is.EqualTo(finalWrite))
        }

    /// Invokes the actual explicit command through real server acceptance, ordered predecessors, saved edits and receipt replay in two Windows copies.
    [<TestCase("normal");
      TestCase("nested");
      TestCase("human");
      TestCase("occupied");
      TestCase("canceled");
      TestCase("lost");
      TestCase("compatible-edit");
      TestCase("saved-source");
      TestCase("saved-target");
      TestCase("competing-rename");
      TestCase("deleted");
      TestCase("lost-rejection")>]
    let ``explicit rename command converges or retires its exact namespace intent`` scenario =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, proxy = enableCopiesAsync ("rename-" + scenario)
            use proxy = proxy
            let parent = if scenario = "nested" then "Library/nested" else "Library"

            Directory.CreateDirectory(Path.Combine(copyA, parent)) |> ignore

            let pathA = Path.Combine(copyA, parent, "ordinary.txt")
            let pathB = Path.Combine(copyB, parent, "ordinary.txt")
            let targetA = Path.Combine(copyA, parent, "new.txt")
            File.WriteAllText(pathA, "original nonempty bytes")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                |> Array.find (fun item -> item.ItemKind = ItemKind.File)

            let beforeState = (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value

            let catalog = (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.Catalog.Version

            let beforeUploads = proxy.ManifestUploadCount

            let rejected =
                scenario = "competing-rename"
                || scenario = "deleted"
                || scenario = "lost-rejection"
                || scenario = "occupied"

            if scenario = "lost" || scenario = "lost-rejection" then
                proxy.DropNextAcceptedSubmitResponse()

            // The source moved or went away on the server, so the rerun's sync brings that in and it finds nothing to rename.
            let moved = scenario = "competing-rename" || scenario = "deleted"

            let obstruction = ref None

            if rejected then
                proxy.BeforeNextSubmit(fun () ->
                    task {
                        if scenario = "occupied" then
                            let! directory = occupyDirectoryAsync repositoryId original.Namespace.Value.Parent "new.txt"
                            obstruction.Value <- Some directory
                        else
                            let! _ = changeNamespaceAsync repositoryId original (scenario = "deleted")
                            ()

                        return ()
                    }
                    :> Task)

            if scenario = "compatible-edit" then
                proxy.BeforeNextSubmit(fun () ->
                    task {
                        File.WriteAllText(pathB, "compatible accepted content")
                        let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
                        return ()
                    }
                    :> Task)

            if scenario = "saved-source" || scenario = "saved-target" then
                proxy.AfterNextContentRead(fun () -> File.WriteAllText((if scenario = "saved-source" then pathA else targetA), "saved during rename"))

            let command =
                [|
                    "library"
                    "rename"
                    parent + "/ordinary.txt"
                    "new.txt"
                    "--output"
                    (if scenario = "human" then "Normal" else "Json")
                |]

            let! first =
                if scenario = "canceled" then
                    task {
                        use cancellation = new CancellationTokenSource()
                        proxy.AfterNextContentRead(fun () -> cancellation.Cancel())
                        let previousDirectory = Directory.GetCurrentDirectory()
                        let previousUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)

                        try
                            Directory.SetCurrentDirectory(copyA)
                            resetConfiguration ()
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, proxy.BaseAddress)

                            let! result =
                                Grace.CLI.Command.LibrarySynchronization.rename
                                    (Current())
                                    (generateCorrelationId ())
                                    (parent + "/ordinary.txt")
                                    "new.txt"
                                    cancellation.Token

                            let exitCode = if result.Outcome = LibrarySynchronization.RenameOutcome.Completed then 0 else 1

                            return
                                { ExitCode = exitCode; StandardOutput = serialize (Grace.CLI.Command.LibraryCommand.renameOutput result); StandardError = "" }
                        finally
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, previousUri)
                            Directory.SetCurrentDirectory(previousDirectory)
                            resetConfiguration ()
                    }
                else
                    runGraceAsync copyA proxy.BaseAddress command

            /// Reads the exact generated operation after each external CLI process has exited.
            let intent () =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.find (fun operation -> operation.Rename)

            let selected = intent ()
            let frozen = selected.RequestJson.Value
            let request = deserialize<Parameters.Library.SubmitLibraryChangeParameters> frozen
            Assert.That(request.ChangeKind, Is.EqualTo(ChangeKind.Rename))
            Assert.That(request.NamespacePrecondition.Value.ExpectedNamespaceVersion, Is.EqualTo(original.Namespace.Value.NamespaceVersion))

            Assert.That(
                request.ContentPrecondition.IsNone
                && not request.UploadSessionId.HasValue
                && request.DestinationParent.IsNone,
                Is.True
            )

            Assert.That(selected.SourceObject.IsNone && not selected.Uploaded, Is.True)

            if scenario = "lost" || scenario = "lost-rejection" then
                Assert.That(first.ExitCode, Is.Not.Zero)
                Assert.That(first.StandardOutput, Does.Contain("ambiguous"))
                Assert.That(File.Exists(pathA), Is.True)
                Assert.That(File.Exists(targetA), Is.False)
            elif scenario = "saved-source" || scenario = "saved-target" || scenario = "canceled" then
                Assert.That(first.ExitCode, Is.Not.Zero)
                Assert.That(first.StandardOutput, Does.Contain("acceptedButObstructed"))

                if scenario = "canceled" then
                    Assert.That(File.Exists(pathA), Is.True)
                    Assert.That(File.Exists(targetA), Is.False)

                    Assert.That(
                        (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor,
                        Is.EqualTo(beforeState.AppliedCursor)
                    )
            elif rejected then
                Assert.That(first.StandardOutput, Does.Contain("rejected"))
            else
                Assert.That(first.ExitCode, Is.Zero, first.StandardOutput + first.StandardError)

            /// Reads every rename operation this copy has recorded, so a rerun's fresh attempt is visible beside the retired one.
            let renames () =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.Rename)

            /// Reads one rename operation by its generated ID.
            let renameOperation operationId = renames () |> Array.find (fun operation -> operation.OperationId = operationId)

            /// Proves a rejected rename withdrew: no filenames, items or cursor changed, and the operation retired with its receipt.
            let assertWithdrawn operationId =
                let withdrawn = renameOperation operationId
                Assert.That(File.ReadAllText(pathA), Is.EqualTo("original nonempty bytes"))
                Assert.That(File.Exists(targetA), Is.False)
                Assert.That(Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId, Is.EqualTo<LibraryItemDto>([| original |]))

                Assert.That(
                    (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor,
                    Is.EqualTo(beforeState.AppliedCursor)
                )

                Assert.That(withdrawn.Terminal && withdrawn.Accepted.IsNone && not withdrawn.EchoPending, Is.True)

                Assert.That(withdrawn.Receipt.Value.ReasonCode.IsSome, Is.True)

            // A definitive rejection retires at once; a lost rejection response leaves the operation to resume.
            if rejected && scenario <> "lost-rejection" then
                assertWithdrawn selected.OperationId

            let retiredRecord =
                if rejected && scenario <> "lost-rejection" then
                    Some(renameOperation selected.OperationId)
                else
                    None

            if scenario = "occupied" then
                // Someone frees the taken name; the rejected rename was withdrawn, so running it again tries again.
                do! freeDirectoryAsync repositoryId obstruction.Value.Value

            /// Reads this copy's repository state, which a failed run leaves blocked.
            let copyState () = (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.State

            if rejected && scenario <> "lost-rejection" then
                Assert.That(copyState (), Is.EqualTo("blocked"))

            let submissionsBeforeRerun = proxy.SubmitRequestCount

            let! resumed = runGraceAsync copyA proxy.BaseAddress command

            if scenario = "occupied" then
                // The rejection left this copy blocked, so the rerun syncs first, then makes a fresh attempt under a new
                // operation with one submission. The rejected one stays retired with its receipt.
                Assert.That(resumed.ExitCode, Is.Zero, resumed.StandardOutput + resumed.StandardError)
                Assert.That(resumed.StandardOutput, Does.Contain("completed"))
                Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissionsBeforeRerun + 1))
                Assert.That(copyState (), Is.EqualTo("current"))
                Assert.That(renames().Length, Is.EqualTo(2))
                Assert.That(renameOperation selected.OperationId, Is.EqualTo(retiredRecord.Value))

                let retry =
                    renames ()
                    |> Array.find (fun operation -> operation.OperationId <> selected.OperationId)

                Assert.That(resumed.StandardOutput, Does.Contain(retry.OperationId.ToString()))
                Assert.That(resumed.StandardOutput, Does.Not.Contain(selected.OperationId.ToString()))
            elif moved then
                // The rejection left this copy blocked, so the rerun syncs first, bringing in the move or deletion. It then
                // checks again like a first run, reports why it can't rename instead of the old rejection, and submits nothing.
                let output = resumed.StandardOutput + resumed.StandardError
                Assert.That(resumed.ExitCode, Is.Not.Zero, output)
                Assert.That(output, Does.Contain("Library rename requires a materialized file."))
                Assert.That(output, Does.Not.Contain(selected.OperationId.ToString()))
                Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissionsBeforeRerun))
                Assert.That(File.Exists(pathA), Is.False)
                Assert.That(renames().Length, Is.EqualTo(1))
                Assert.That(renameOperation selected.OperationId, Is.EqualTo(retiredRecord.Value))
                File.WriteAllText(Path.Combine(copyB, "Library", "unrelated.txt"), "later unrelated content")
            elif scenario = "lost-rejection" then
                // The rerun resumes the same operation and receives its retained rejection.
                Assert.That(renames().Length, Is.EqualTo(1))
                Assert.That((renameOperation selected.OperationId).RequestJson, Is.EqualTo(Some frozen))
                Assert.That(resumed.ExitCode, Is.Not.Zero)
                Assert.That(resumed.StandardOutput, Does.Contain("rejected"))
                Assert.That(resumed.StandardOutput, Does.Contain(selected.OperationId.ToString()))
                assertWithdrawn selected.OperationId
                let retired = renameOperation selected.OperationId

                // The retired rejection left this copy blocked, so the third run syncs first. The sync brings in the
                // competing rename, so first-run checks find no source and nothing is submitted or recorded.
                Assert.That(copyState (), Is.EqualTo("blocked"))
                let submissions = proxy.SubmitRequestCount
                let! third = runGraceAsync copyA proxy.BaseAddress command
                let output = third.StandardOutput + third.StandardError
                Assert.That(third.ExitCode, Is.Not.Zero, output)
                Assert.That(output, Does.Contain("Library rename requires a materialized file."))
                Assert.That(output, Does.Not.Contain(selected.OperationId.ToString()))
                Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissions))
                Assert.That(renames().Length, Is.EqualTo(1))
                Assert.That(renameOperation selected.OperationId, Is.EqualTo(retired))
                Assert.That(File.Exists(pathA), Is.False)
                Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", "renamed.txt")), Is.EqualTo("original nonempty bytes"))
                File.WriteAllText(Path.Combine(copyB, "Library", "unrelated.txt"), "later unrelated content")
            else
                // An unknown or obstructed outcome resumes the same operation and never sends a second rename.
                Assert.That(renames().Length, Is.EqualTo(1))
                Assert.That((renameOperation selected.OperationId).RequestJson, Is.EqualTo(Some frozen))
                Assert.That(resumed.ExitCode, Is.Zero, resumed.StandardOutput + resumed.StandardError)
                Assert.That(resumed.StandardOutput, Does.Contain("completed"))

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            if rejected && scenario <> "occupied" then
                Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", "unrelated.txt")), Is.EqualTo("later unrelated content"))
                Assert.That(File.Exists(targetA), Is.False)
                Assert.That(Directory.Exists(targetA), Is.False)
            else
                let expected =
                    if scenario = "compatible-edit" then
                        "compatible accepted content"
                    elif scenario = "saved-source" || scenario = "saved-target" then
                        "saved during rename"
                    else
                        "original nonempty bytes"

                let targetB = Path.Combine(copyB, parent, "new.txt")
                Assert.That(File.Exists(pathA) || File.Exists(pathB), Is.False)
                Assert.That(File.ReadAllText(targetA), Is.EqualTo(expected))
                Assert.That(File.ReadAllText(targetB), Is.EqualTo(expected))

                let a =
                    Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                    |> Array.find (fun item -> item.ItemId = original.ItemId)

                let b =
                    Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                    |> Array.find (fun item -> item.ItemId = original.ItemId)

                Assert.That(a, Is.EqualTo(b))

                if scenario = "normal" || scenario = "lost" then
                    Assert.That(a.ContentRevision, Is.EqualTo(original.ContentRevision))
                    Assert.That(proxy.ManifestUploadCount, Is.EqualTo(beforeUploads))

                let writes = [| File.GetLastWriteTimeUtc(targetA); File.GetLastWriteTimeUtc(targetB) |]

                let submissions, uploads = proxy.SubmitRequestCount, proxy.ManifestUploadCount
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress command
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

                Assert.That([| File.GetLastWriteTimeUtc(targetA); File.GetLastWriteTimeUtc(targetB) |], Is.EqualTo<DateTime>(writes))

                Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissions))
                Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploads))

            Assert.That(countWduCompletions copyA + countWduCompletions copyB, Is.Zero)
        }

    /// Keeps a destination created before preparation as an obstruction, then resumes the same genuine acceptance after deliberate resolution.
    [<TestCase(true); TestCase(false)>]
    let ``accepted unprepared rename preserves new destination without capturing a stuck create`` cancelBeforePreparation =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, proxy = enableCopiesAsync ("rename-unprepared-" + string cancelBeforePreparation)

            use proxy = proxy
            let sourceA = Path.Combine(copyA, "Library", "ordinary.txt")
            let targetA = Path.Combine(copyA, "Library", "new.txt")
            let targetB = Path.Combine(copyB, "Library", "new.txt")
            let originalBytes = "original accepted nonempty bytes"
            let obstructionBytes = "distinct locally created obstruction bytes"
            File.WriteAllText(sourceA, originalBytes)
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let originalItems = Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
            let originalState = Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId
            let uploads = proxy.ManifestUploadCount
            let submissions = proxy.SubmitRequestCount

            let command = [| "library"; "rename"; "Library/ordinary.txt"; "new.txt"; "--output"; "Json" |]

            let! first =
                if cancelBeforePreparation then
                    task {
                        use cancellation = new CancellationTokenSource()
                        proxy.BeforeNextChangesGet(fun () -> cancellation.Cancel())
                        let previousDirectory = Directory.GetCurrentDirectory()
                        let previousUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)

                        try
                            Directory.SetCurrentDirectory(copyA)
                            resetConfiguration ()
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, proxy.BaseAddress)

                            let! result =
                                Grace.CLI.Command.LibrarySynchronization.rename
                                    (Current())
                                    (generateCorrelationId ())
                                    "Library/ordinary.txt"
                                    "new.txt"
                                    cancellation.Token

                            let exitCode = if result.Outcome = LibrarySynchronization.RenameOutcome.Completed then 0 else 1

                            return
                                { ExitCode = exitCode; StandardOutput = serialize (Grace.CLI.Command.LibraryCommand.renameOutput result); StandardError = "" }
                        finally
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, previousUri)
                            Directory.SetCurrentDirectory(previousDirectory)
                            resetConfiguration ()
                    }
                else
                    proxy.BeforeNextChangesGet(fun () -> File.WriteAllText(targetA, obstructionBytes))
                    runGraceAsync copyA proxy.BaseAddress command

            /// Reloads the selected durable intent after each command releases its working-root lease.
            let intent () =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.find (fun operation -> operation.Rename)

            let accepted = intent ()
            Assert.That(first.ExitCode, Is.Not.Zero)
            Assert.That(first.StandardOutput, Does.Contain("acceptedButObstructed"))

            Assert.That(accepted.Accepted.IsSome && accepted.Receipt.IsSome && not accepted.Prepared, Is.True)

            Assert.That(accepted.RequestJson.IsSome, Is.True)

            if cancelBeforePreparation then
                Assert.That(File.Exists(targetA), Is.False)
                File.WriteAllText(targetA, obstructionBytes)

            let! obstructed = runGraceAsync copyA proxy.BaseAddress command
            Assert.That(obstructed.ExitCode, Is.Not.Zero)
            Assert.That(obstructed.StandardOutput, Does.Contain("acceptedButObstructed"))
            Assert.That(File.ReadAllText(sourceA), Is.EqualTo(originalBytes))
            Assert.That(File.ReadAllText(targetA), Is.EqualTo(obstructionBytes))
            Assert.That(Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId, Is.EqualTo<LibraryItemDto>(originalItems))

            Assert.That(
                Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId,
                Is.EqualTo(Some { originalState.Value with State = "blocked" })
            )

            Assert.That(intent (), Is.EqualTo(accepted))

            let pending =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> not operation.Terminal)

            Assert.That(pending, Is.EqualTo<Grace.CLI.LibraryLocalState.PendingOperation>([| accepted |]))
            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploads))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissions + 1))

            let preserved = Path.Combine(copyA, "preserved-obstruction.txt")
            File.Move(targetA, preserved)
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress command
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let completed = intent ()
            Assert.That(completed.Terminal, Is.True)
            Assert.That(completed.OperationId, Is.EqualTo(accepted.OperationId))
            Assert.That(completed.RequestJson, Is.EqualTo(accepted.RequestJson))
            Assert.That(completed.Receipt, Is.EqualTo(accepted.Receipt))
            Assert.That(File.ReadAllText(preserved), Is.EqualTo(obstructionBytes))
            Assert.That(File.ReadAllText(targetA), Is.EqualTo(originalBytes))
            Assert.That(File.ReadAllText(targetB), Is.EqualTo(originalBytes))

            Assert.That(
                File.Exists(sourceA)
                || File.Exists(Path.Combine(copyB, "Library", "ordinary.txt")),
                Is.False
            )

            let itemA =
                Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                |> Array.exactlyOne

            let itemB =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            Assert.That(itemA, Is.EqualTo(itemB))
            Assert.That(itemA.ItemId, Is.EqualTo(originalItems[0].ItemId))
            Assert.That(itemA.ContentRevision, Is.EqualTo(originalItems[0].ContentRevision))

            let writes = [| File.GetLastWriteTimeUtc(targetA); File.GetLastWriteTimeUtc(targetB) |]

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress command
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            Assert.That([| File.GetLastWriteTimeUtc(targetA); File.GetLastWriteTimeUtc(targetB) |], Is.EqualTo<DateTime>(writes))

            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploads))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissions + 1))
        }

    /// Joins an already populated Library through real commands, installs retained revisions, then catches up and restarts without publication.
    [<Test>]
    let ``populated A and new B install selected baseline then later accepted edit without duplicate publication on restart`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-library-populated-{Guid.NewGuid():N}")
            let copyA, copyB = Path.Combine(root, "A"), Path.Combine(root, "B")
            Directory.CreateDirectory(copyA) |> ignore
            Directory.CreateDirectory(copyB) |> ignore
            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copyA repositoryId proxy.BaseAddress
            configureWorkingCopy copyB repositoryId proxy.BaseAddress
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "enable")
            let nestedA = Directory.CreateDirectory(Path.Combine(copyA, "Library", "one", "two"))
            let pathA = Path.Combine(nestedA.FullName, "selected.txt")
            let pathB = Path.Combine(copyB, "Library", "one", "two", "selected.txt")
            File.WriteAllText(pathA, "selected retained baseline bytes")
            File.WriteAllBytes(Path.Combine(copyA, "Library", "other.bin"), [| 0uy; 255uy; 7uy |])
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let selected = Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId

            let selectedCursor = (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor

            Assert.That(selected.Length, Is.EqualTo(4))
            let mutable installedSelectionObserved = false
            let mutable submissionsAfterEdit = 0
            let mutable uploadsAfterEdit = 0
            proxy.UseSingleItemBootstrapPages()

            proxy.AfterNextBootstrap(fun () ->
                task {
                    File.WriteAllText(pathA, "later accepted bytes after baseline selection")
                    let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                    submissionsAfterEdit <- proxy.SubmitRequestCount
                    uploadsAfterEdit <- proxy.ManifestUploadCount

                    proxy.BeforeNextChangesGet(fun () ->
                        Assert.That(File.ReadAllText(pathB), Is.EqualTo("selected retained baseline bytes"))

                        let installed =
                            Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                            |> Array.sortBy (fun item -> item.ItemId)

                        Assert.That(installed, Is.EqualTo(box (selected |> Array.sortBy (fun item -> item.ItemId))))

                        let state = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

                        Assert.That(state.AppliedCursor, Is.EqualTo(selectedCursor))
                        Assert.That(state.Baseline.Value.Applied, Is.True)

                        Assert.That(
                            Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                            |> Array.forall (fun op -> op.Direction = "baseline" && op.Terminal && op.Accepted.IsNone),
                            Is.True
                        )

                        installedSelectionObserved <- true)
                })

            let! enabled = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "enable")
            Assert.That(installedSelectionObserved, Is.True)
            Assert.That(enabled, Does.Contain("current"))
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("later accepted bytes after baseline selection"))
            Assert.That(File.ReadAllBytes(Path.Combine(copyB, "Library", "other.bin")), Is.EqualTo(box [| 0uy; 255uy; 7uy |]))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissionsAfterEdit))
            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploadsAfterEdit))
            let beforeA, beforeB = File.GetLastWriteTimeUtc(pathA), File.GetLastWriteTimeUtc(pathB)
            let otherA = File.GetLastWriteTimeUtc(Path.Combine(copyA, "Library", "other.bin"))
            let otherB = File.GetLastWriteTimeUtc(Path.Combine(copyB, "Library", "other.bin"))
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            do! pauseRetainingAsync copyB repositoryId proxy
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "resume")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "enable")
            Assert.That(File.GetLastWriteTimeUtc(pathA), Is.EqualTo(beforeA))
            Assert.That(File.GetLastWriteTimeUtc(pathB), Is.EqualTo(beforeB))
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(copyA, "Library", "other.bin")), Is.EqualTo(otherA))
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(copyB, "Library", "other.bin")), Is.EqualTo(otherB))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submissionsAfterEdit))
            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploadsAfterEdit))

            let stateA = (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value

            let stateB = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

            Assert.That(stateB.AppliedCursor, Is.EqualTo(stateA.AppliedCursor))
            Assert.That(stateB.Baseline.IsNone, Is.True)
            Assert.That(stateB.State, Is.EqualTo("current"))
            TestContext.Progress.WriteLine($"Populated Library copies: {root}")
        }

    /// Excludes empty observations without losing presence, the original edit base, or a previously captured positive request.
    [<Test>]
    let ``nonempty boundary preserves zero files and frozen positive work across restart`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "nonempty"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "source.txt"), Path.Combine(copyB, "Library", "source.txt")
            let zero = Path.Combine(copyA, "Library", "zero.txt")
            File.WriteAllBytes(zero, [||])
            File.WriteAllText(pathA, "original positive")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(File.Exists(zero), Is.True)
            Assert.That(FileInfo(zero).Length, Is.Zero)
            Assert.That(File.Exists(Path.Combine(copyB, "Library", "zero.txt")), Is.False)

            Assert.That(
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.length,
                Is.EqualTo(1)
            )

            Assert.That(
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.length,
                Is.EqualTo(1)
            )

            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(1))

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                |> Array.exactlyOne

            let before = Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId
            let submitted = proxy.SubmitRequestCount
            File.WriteAllBytes(pathA, [||])
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(File.Exists(pathA), Is.True)
            Assert.That(FileInfo(pathA).Length, Is.Zero)

            Assert.That(
                Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                |> Array.exactlyOne,
                Is.EqualTo(original)
            )

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor, Is.EqualTo(before.Value.AppliedCursor))

            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submitted))
            File.WriteAllText(pathA, "positive after zero")
            proxy.AfterNextManifestUpload(fun () -> File.WriteAllBytes(pathA, [||]))
            proxy.DropNextAcceptedSubmitResponse()
            let! lost = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(lost.ExitCode, Is.Not.EqualTo(0))

            let pending =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.find (fun operation -> not operation.Terminal)

            let frozen = deserialize<Parameters.Library.SubmitLibraryChangeParameters> pending.RequestJson.Value
            Assert.That(frozen.ContentPrecondition.Value.ExpectedContentRevision, Is.EqualTo(original.ContentRevision.Value))
            let! blocked = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(blocked.ExitCode, Is.Not.EqualTo(0))
            Assert.That(blocked.StandardOutput, Does.Contain("excluded empty"))
            Assert.That(FileInfo(pathA).Length, Is.Zero)

            let retained =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.find (fun operation -> not operation.Terminal)

            Assert.That(retained.OperationId, Is.EqualTo(pending.OperationId))
            Assert.That(retained.SourceObject, Is.EqualTo(pending.SourceObject))
            Assert.That(retained.RequestJson, Is.EqualTo(pending.RequestJson))
            Assert.That(retained.Accepted.IsSome, Is.True)

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor, Is.EqualTo(before.Value.AppliedCursor))

            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(2))
            File.WriteAllText(pathA, "positive after zero")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("positive after zero"))
            Assert.That(File.Exists(zero), Is.True)

            Assert.That(
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> not operation.Terminal)
                |> Array.length,
                Is.Zero
            )

            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(2))

            let completed = (Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value

            File.WriteAllText(pathA, "publication source")
            proxy.AfterNextManifestUpload(fun () -> File.WriteAllText(pathA, "distinct later positive"))

            localSql
                copyA
                "CREATE TRIGGER fail_zero_checkpoint BEFORE UPDATE OF applied_cursor ON library_repository_state WHEN NEW.applied_cursor <> OLD.applied_cursor BEGIN SELECT RAISE(ABORT, 'zero publication checkpoint'); END;"
            |> ignore

            let! published = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(published.ExitCode, Is.Not.EqualTo(0))
            Assert.That(published.StandardOutput, Does.Contain("zero publication checkpoint"))
            Assert.That(File.ReadAllText(pathA), Is.EqualTo("publication source"))

            let prepared =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> not operation.Terminal)

            Assert.That(prepared.Length, Is.EqualTo(2))

            Assert.That(
                prepared[0].Prepared
                && prepared[0].Accepted.IsSome
                && prepared[0].RequestJson.IsSome,
                Is.True
            )

            Assert.That(
                File.ReadAllBytes(Path.Combine(copyA, ".grace", "objects", prepared[1].SourceObject.Value.ObjectPath)),
                Is.EqualTo<byte>(System.Text.Encoding.UTF8.GetBytes("distinct later positive"))
            )

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor, Is.EqualTo(completed.AppliedCursor))

            File.WriteAllBytes(pathA, [||])

            localSql copyA "DROP TRIGGER fail_zero_checkpoint;" |> ignore

            let! zeroAfterPublication = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(zeroAfterPublication.ExitCode, Is.Not.EqualTo(0))
            Assert.That(File.Exists(pathA), Is.True)
            Assert.That(FileInfo(pathA).Length, Is.Zero)

            let afterZero =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> not operation.Terminal)

            Assert.That(afterZero.Length, Is.EqualTo(2))
            Assert.That(afterZero[0], Is.EqualTo(prepared[0]))
            Assert.That(afterZero[1].OperationId, Is.EqualTo(prepared[1].OperationId))
            Assert.That(afterZero[1].SourceObject, Is.EqualTo(prepared[1].SourceObject))

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyA) repositoryId).Value.AppliedCursor, Is.EqualTo(completed.AppliedCursor))

            File.WriteAllText(pathA, "publication source")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            // #1146: the later save chained on the publication source, so it lands after it as a plain edit.
            let later =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.find (fun operation -> operation.OperationId = prepared[1].OperationId)

            Assert.That(later.Accepted.Value.Conflict.IsNone, Is.True)
            Assert.That(later.Accepted.Value.Item.ItemId, Is.EqualTo(prepared[0].Accepted.Value.Item.ItemId))
            Assert.That(File.ReadAllText(pathA), Is.EqualTo("distinct later positive"))
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("distinct later positive"))
            Assert.That(Directory.GetFiles(Path.Combine(copyB, "Library")), Is.EquivalentTo([| pathB |]))
        }

    /// Keeps empty files at actual incoming mutation sources and destinations intact until an explicit local recovery.
    [<TestCase("update"); TestCase("rename-source"); TestCase("rename-target"); TestCase("delete")>]
    let ``incoming changes preserve excluded zero files`` mutation =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync mutation
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "source.txt"), Path.Combine(copyB, "Library", "source.txt")
            let renamed = Path.Combine(copyB, "Library", "renamed.txt")
            File.WriteAllText(pathA, "original positive")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let before = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            let protectedPath = if mutation = "rename-target" then renamed else pathB
            File.WriteAllBytes(protectedPath, [||])

            if mutation = "update" then
                File.WriteAllText(pathA, "incoming positive")
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                ()
            else
                let! _ = changeNamespaceAsync repositoryId original (mutation = "delete")
                ()

            do! pauseRetainingAsync copyB repositoryId proxy
            let! failed = runGraceAsync copyB proxy.BaseAddress (syncCommand "resume")
            Assert.That(failed.ExitCode, Is.Not.EqualTo(0))

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value.Paused, Is.False)

            Assert.That(File.Exists(protectedPath), Is.True)
            Assert.That(FileInfo(protectedPath).Length, Is.Zero)

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value.AppliedCursor, Is.EqualTo(before.AppliedCursor))

            Assert.That(
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne,
                Is.EqualTo(original)
            )

            Assert.That(
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local")
                |> Array.length,
                Is.Zero
            )

            if mutation = "rename-target" then
                File.Delete(renamed)
            else
                File.WriteAllText(pathB, "original positive")

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            if mutation = "delete" then
                Assert.That(File.Exists(pathB), Is.False)
            elif mutation.StartsWith("rename") then
                Assert.That(File.Exists(pathB), Is.False)
                Assert.That(File.ReadAllText(renamed), Is.EqualTo("original positive"))
            else
                Assert.That(File.ReadAllText(pathB), Is.EqualTo("incoming positive"))
        }

    /// Interrupts a real rename between publication and removal, then lands a later save at either path as a plain edit
    /// of the accepted save it chains on (#1146).
    [<TestCase(false); TestCase(true)>]
    let ``accepted saved edit and later partial rename save survive process restart`` saveAtDestination =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "rename-saved"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "source.txt"), Path.Combine(copyB, "Library", "source.txt")
            let renamed = Path.Combine(copyB, "Library", "renamed.txt")
            File.WriteAllText(pathA, "X")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let before = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            let! rename = changeNamespaceAsync repositoryId original false
            File.WriteAllText(pathB, "Z1")
            let mutable held: FileStream option = None
            proxy.AfterNextContentRead(fun () -> held <- Some(new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")

            held |> Option.iter (fun stream -> stream.Dispose())

            Assert.That(interrupted.ExitCode, Is.Not.EqualTo(0))
            Assert.That(File.ReadAllText(renamed), Is.EqualTo("X"))
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("Z1"))

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value.AppliedCursor, Is.EqualTo(before.AppliedCursor))

            let first =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.find (fun operation -> operation.Direction = "local" && not operation.Terminal)

            Assert.That(first.Accepted.IsSome, Is.True)
            Assert.That(first.Accepted.Value.Item.ItemId, Is.EqualTo(original.ItemId))
            let configuration = GraceConfiguration()
            configuration.RootDirectory <- copyB
            configuration.ObjectDirectory <- Path.Combine(copyB, ".grace", "objects")
            configuration.GraceStatusFile <- localDb copyB
            configuration.RepositoryId <- repositoryId
            let operationsBeforeCapture = Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
            let uploadsBeforeCapture = proxy.ManifestUploadCount
            do! Grace.CLI.Command.LibrarySynchronization.classifyWatchObservations ignore configuration [| renamed |] CancellationToken.None

            let scope =
                Grace.CLI.Command.WorkingDirectoryUpdateCoordination.Scope.create repositoryId copyB
                |> Result.defaultWith invalidOp

            do!
                task {
                    use! captureLease = Grace.CLI.Command.WorkingDirectoryUpdateCoordination.Lease.acquire scope CancellationToken.None
                    Assert.That(Grace.CLI.Command.LibrarySynchronization.captureSaved configuration, Is.False)

                    Assert.That(
                        Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId,
                        Is.EqualTo<Grace.CLI.LibraryLocalState.PendingOperation>(operationsBeforeCapture)
                    )

                    File.WriteAllText(Path.Combine(copyB, "Library", "capture-control.txt"), "positive untracked capture")
                    Assert.That(Grace.CLI.Command.LibrarySynchronization.captureSaved configuration, Is.True)
                }

            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploadsBeforeCapture))
            do! pauseRetainingAsync copyB repositoryId proxy
            File.WriteAllText((if saveAtDestination then renamed else pathB), "Z2")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "resume")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let local =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun operation ->
                    operation.Direction = "local"
                    && operation.SourcePath <> "Library/capture-control.txt")

            Assert.That(local.Length, Is.EqualTo(2))

            let control =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.find (fun operation -> operation.SourcePath = "Library/capture-control.txt")

            Assert.That(control.Terminal && control.Uploaded && control.Accepted.IsSome, Is.True)

            Assert.That(control.Accepted.Value.ChangeKind, Is.EqualTo(ChangeKind.CreateFile))
            Assert.That(proxy.ManifestUploadCount, Is.EqualTo(uploadsBeforeCapture + 2))
            Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", "capture-control.txt")), Is.EqualTo("positive untracked capture"))
            Assert.That(local[0].RequestJson, Is.EqualTo(first.RequestJson))
            let second = local[1]
            let request = deserialize<Parameters.Library.SubmitLibraryChangeParameters> second.RequestJson.Value
            Assert.That(request.ChangeKind, Is.EqualTo(ChangeKind.UpdateContent))
            Assert.That(request.ItemId.Value, Is.EqualTo(original.ItemId))
            // #1146: the later save chained on the accepted first save, so it edits that save's revision and lands after it.
            let accepted = first.Accepted.Value.Item
            Assert.That(request.ContentPrecondition.Value.ExpectedContentVersionId, Is.EqualTo(accepted.Content.Value.ContentVersionId))
            Assert.That(request.ContentPrecondition.Value.ExpectedContentRevision, Is.EqualTo(accepted.ContentRevision.Value))
            Assert.That(second.Accepted.Value.Conflict.IsNone, Is.True)
            Assert.That(second.Accepted.Value.Item.ItemId, Is.EqualTo(original.ItemId))
            Assert.That(File.ReadAllText(renamed), Is.EqualTo("Z2"))
            Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", "renamed.txt")), Is.EqualTo("Z2"))
            Assert.That(File.Exists(pathB), Is.False)

            Assert.That(
                Directory.GetFiles(Path.Combine(copyB, "Library")),
                Is.EquivalentTo([| renamed; Path.Combine(copyB, "Library", "capture-control.txt") |])
            )

            Assert.That(local |> Array.forall (fun operation -> operation.Terminal), Is.True)

            Assert.That(
                (Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                 |> Array.find (fun operation -> operation.OperationId = rename.OperationId)
                 |> fun operation -> operation.Terminal),
                Is.True
            )
        }

    /// Reads every copy's state for one item and checks it's live at the expected name with the expected bytes.
    let private requireRestored copy (repositoryId: Guid) (itemId: Guid) (name: string) (text: string) =
        let item =
            Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
            |> Array.find (fun item -> item.ItemId = itemId)

        Assert.Multiple(
            Action(fun () ->
                Assert.That(item.Tombstone.IsNone, Is.True, $"{copy}: the item is still deleted.")
                Assert.That(item.Namespace.Value.Name, Is.EqualTo(name), copy)
                Assert.That(File.ReadAllText(Path.Combine(copy, "Library", name)), Is.EqualTo(text), copy)

                Assert.That(
                    Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
                    |> Array.filter (fun operation -> not operation.Terminal),
                    Is.Empty,
                    $"{copy}: work is still pending."
                ))
        )

    /// #1143: B saves a file another copy has deleted. The edit wins: the deleted item comes back with B's bytes and its
    /// own identity on every copy. When another file took the name meanwhile, it keeps the name, and B's edit comes back
    /// beside it under the conflict-copy name. On main, the server rejects the edit with itemTombstoned and B stops on
    /// every run.
    [<TestCase(false); TestCase(true)>]
    let ``an edit made after another copy deleted the file brings it back`` (nameTaken: bool) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync (if nameTaken then "edit-after-delete-taken" else "edit-after-delete")
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "source.txt"), Path.Combine(copyB, "Library", "source.txt")
            File.WriteAllText(pathA, "X")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            let! _ = changeNamespaceAsync repositoryId original true

            if nameTaken then
                // A pulls the delete, then creates a different file at the freed name.
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                Assert.That(File.Exists(pathA), Is.False)
                File.WriteAllText(pathA, "created at the freed name")
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                ()

            File.WriteAllText(pathB, "saved after server deletion")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let save =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.find (fun operation ->
                    operation.Direction = "local"
                    && (operation.MaterializedBase
                        |> Option.exists (fun item -> item.ItemId = original.ItemId)))

            let name =
                if nameTaken then
                    Validation.Library.conflictName "Library" "source.txt" save.OperationId 0
                else
                    "source.txt"

            Assert.That(save.Receipt.Value.Outcome, Is.EqualTo(if nameTaken then OutcomeKind.ConflictCopy else OutcomeKind.Accepted))

            for copy in [ copyA; copyB ] do
                requireRestored copy repositoryId original.ItemId name "saved after server deletion"

                if nameTaken then
                    Assert.That(File.ReadAllText(Path.Combine(copy, "Library", "source.txt")), Is.EqualTo("created at the freed name"), copy)
                else
                    Assert.That(Directory.GetFiles(Path.Combine(copy, "Library")).Length, Is.EqualTo(1), copy)

            for copy in [ copyA; copyB ] do
                let! status = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "status")
                Assert.That(status, Does.Contain("\"State\": \"current\""), copy)
        }

    /// #1143: B saves after its submit step and before it pulls the delete, so the delete reaches B first. B keeps the
    /// file, completes the delete, and its save then brings the item back in the same run. On main, B stops with
    /// "Library deletion would remove locally changed bytes."
    [<Test>]
    let ``an edit saved as the delete arrives brings the file back`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "delete-arrives-first"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "source.txt"), Path.Combine(copyB, "Library", "source.txt")
            File.WriteAllText(pathA, "X")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            let! _ = changeNamespaceAsync repositoryId original true
            proxy.BeforeNextChangesGet(fun () -> File.WriteAllText(pathB, "saved as the delete arrived"))

            // B's save reaches the server only after B has applied the delete, and before anything brings the file
            // back, so what the delete itself did can be read here.
            let beforeRestore = ref None

            proxy.BeforeNextSubmit(fun () ->
                let deleteOnB =
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                    |> Array.find (fun operation ->
                        operation.Direction = "remote"
                        && operation.Accepted |> Option.exists (fun change -> change.Item.Tombstone.IsSome))

                let item =
                    Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                    |> Array.exactlyOne

                let bytes = if File.Exists(pathB) then Some(File.ReadAllText(pathB)) else None

                beforeRestore.Value <- Some(deleteOnB, item.Tombstone.IsSome, bytes)
                Task.CompletedTask)

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            // B completed the delete and kept the file, so it left no removal for Watch to treat as its own echo.
            match beforeRestore.Value with
            | Some(deleteOnB, tombstoned, bytes) ->
                Assert.That(deleteOnB.Terminal, Is.True)
                Assert.That(deleteOnB.EchoPending, Is.False)
                Assert.That(tombstoned, Is.True)
                Assert.That(bytes, Is.EqualTo(Some "saved as the delete arrived"))
            | None -> Assert.Fail("B didn't submit its save.")

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            for copy in [ copyA; copyB ] do
                requireRestored copy repositoryId original.ItemId "source.txt" "saved as the delete arrived"

            Assert.That(File.ReadAllText(pathA), Is.EqualTo("saved as the delete arrived"))
        }

    /// Deletes a file or a folder over HTTP at its current placement (and, for a file, its current bytes), as another
    /// copy's delete would reach the server.
    let private deleteOverHttpAsync (repositoryId: Guid) (item: LibraryItemDto) =
        task {
            let request = Parameters.Library.SubmitLibraryChangeParameters()
            request.OwnerId <- ownerId
            request.OrganizationId <- organizationId
            request.RepositoryId <- repositoryId.ToString("D")
            request.OperationId <- Guid.NewGuid()
            request.ChangeKind <- ChangeKind.Delete
            request.ItemId <- Nullable item.ItemId
            request.ItemKind <- item.ItemKind
            request.NamespacePrecondition <- Some { ItemId = item.ItemId; ExpectedNamespaceVersion = item.Namespace.Value.NamespaceVersion }

            request.ContentPrecondition <-
                item.Content
                |> Option.map (fun content ->
                    { ItemId = item.ItemId; ExpectedContentVersionId = content.ContentVersionId; ExpectedContentRevision = item.ContentRevision.Value })

            request.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent request)
            let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
            Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
        }

    /// The folders above one item, top down: each folder is the parent of the next, and the last holds the item.
    let private foldersAbove (items: LibraryItemDto array) (item: LibraryItemDto) =
        let rec chain (child: LibraryItemDto) acc =
            match child.Namespace.Value.Parent.ItemId with
            | Some parentId ->
                let parent = items |> Array.find (fun candidate -> candidate.ItemId = parentId)

                chain parent (parent :: acc)
            | None -> acc

        chain item [] |> List.toArray

    /// #1144: A and B have `notes.txt` in `depth` nested folders under the Library. Returns B's items for those folders,
    /// top down, and the file, after another copy deleted the file and then each folder, deepest first, over HTTP.
    let private deleteFileAndFoldersAsync (repositoryId: Guid) copyA copyB proxy (depth: int) =
        task {
            let folders = [ 1..depth ] |> List.map (fun level -> $"F{level}")

            let pathA = Path.Combine(copyA :: "Library" :: folders @ [ "notes.txt" ] |> List.toArray)

            Directory.CreateDirectory(Path.GetDirectoryName(pathA)) |> ignore

            File.WriteAllText(pathA, "X")
            let! _ = requireGraceSuccessAsync copyA (proxy: AuthenticatedProxy).BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let items = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId

            let file = items |> Array.find (fun item -> item.ItemKind = ItemKind.File)

            let folderItems = foldersAbove items file
            Assert.That(folderItems.Length, Is.EqualTo depth)
            do! deleteOverHttpAsync repositoryId file

            for folder in Array.rev folderItems do
                do! deleteOverHttpAsync repositoryId folder

            return folderItems, file, Path.Combine(copyB :: "Library" :: folders @ [ "notes.txt" ] |> List.toArray)
        }

    /// #1144: on one copy, every folder on the file's path and the file itself are live with their original item IDs,
    /// at their original names, the file holds `text`, and nothing is pending.
    let private requireRestoredInFolders copy (repositoryId: Guid) (folders: LibraryItemDto array) (file: LibraryItemDto) (text: string) =
        let items = Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId

        let find (itemId: Guid) = items |> Array.find (fun item -> item.ItemId = itemId)

        let names = folders |> Array.map (fun folder -> folder.Namespace.Value.Name) |> Array.toList

        let path = Path.Combine(copy :: "Library" :: names @ [ "notes.txt" ] |> List.toArray)

        Assert.Multiple(
            Action(fun () ->
                for folder in folders do
                    let local = find folder.ItemId
                    Assert.That(local.Tombstone.IsNone, Is.True, $"{copy}: folder {folder.Namespace.Value.Name} is still deleted.")
                    Assert.That(local.Namespace.Value.Name, Is.EqualTo(folder.Namespace.Value.Name), copy)
                    Assert.That(local.Namespace.Value.Parent, Is.EqualTo(folder.Namespace.Value.Parent), copy)

                let local = find file.ItemId
                Assert.That(local.Tombstone.IsNone, Is.True, $"{copy}: the file is still deleted.")
                Assert.That(local.Namespace.Value.Parent, Is.EqualTo(file.Namespace.Value.Parent), copy)
                Assert.That(File.ReadAllText(path), Is.EqualTo(text), copy)

                Assert.That(
                    Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
                    |> Array.filter (fun operation -> not operation.Terminal),
                    Is.Empty,
                    $"{copy}: work is still pending."
                ))
        )

    /// #1144 "Folder comes back" and "Two levels": B saves a file whose folders another copy deleted, after the file.
    /// The edit wins: each folder comes back as the same item, and the file in it with B's bytes, on both copies. On
    /// main, B's run fails with itemTombstoned.
    [<TestCase(1); TestCase(2)>]
    let ``an edit made after another copy deleted the file and its folders brings them all back`` (depth: int) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync $"folders-deleted-{depth}"
            use proxy = createdProxy
            let! folders, file, pathB = deleteFileAndFoldersAsync repositoryId copyA copyB proxy depth
            File.WriteAllText(pathB, "saved after the folders were deleted")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            for copy in [ copyA; copyB ] do
                requireRestoredInFolders copy repositoryId folders file "saved after the folders were deleted"
                let! status = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "status")
                Assert.That(status, Does.Contain("\"State\": \"current\""), copy)
        }

    /// #1144 "The folder delete arrives first": B saves after its submit step and before it pulls, so B pulls the file's
    /// delete and the folder's delete before its save reaches the server. B keeps the folder and the file on disk and
    /// completes both deletes, then submits, and both copies end with the folder and the file back. On main, B stops
    /// when the folder delete can't remove a folder that isn't empty.
    [<Test>]
    let ``an edit saved as its folder's delete arrives brings both back`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "folder-delete-arrives-first"
            use proxy = createdProxy
            let! folders, file, pathB = deleteFileAndFoldersAsync repositoryId copyA copyB proxy 1
            let folder = folders[0]
            proxy.BeforeNextChangesGet(fun () -> File.WriteAllText(pathB, "saved as the deletes arrived"))

            // B's save reaches the server only after B has applied both deletes, and before anything brings them back.
            let beforeRestore = ref None

            proxy.BeforeNextSubmit(fun () ->
                let deletes =
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                    |> Array.filter (fun operation ->
                        operation.Direction = "remote"
                        && operation.Accepted |> Option.exists (fun change -> change.Item.Tombstone.IsSome))

                let items = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId

                let deleted (itemId: Guid) = (items |> Array.find (fun item -> item.ItemId = itemId)).Tombstone.IsSome

                let bytes = if File.Exists(pathB) then Some(File.ReadAllText(pathB)) else None
                beforeRestore.Value <- Some(deletes, deleted folder.ItemId && deleted file.ItemId, bytes)
                Task.CompletedTask)

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            match beforeRestore.Value with
            | Some(deletes, bothDeleted, bytes) ->
                Assert.That(deletes.Length, Is.EqualTo 2, "B applied the file's delete and the folder's delete.")

                Assert.That(deletes |> Array.forall (fun operation -> operation.Terminal), Is.True)

                Assert.That(deletes |> Array.exists (fun operation -> operation.EchoPending), Is.False)

                Assert.That(bothDeleted, Is.True)
                Assert.That(bytes, Is.EqualTo(Some "saved as the deletes arrived"))
            | None -> Assert.Fail("B didn't submit its save.")

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            for copy in [ copyA; copyB ] do
                requireRestoredInFolders copy repositoryId folders file "saved as the deletes arrived"
        }

    /// #1143: B saves `Drafts/notes.txt` while another copy deletes it and renames `Drafts` to `Archive`, in either
    /// order, and in "replaced" also puts a different file at `Archive/notes.txt`. B's pull moves the kept save with
    /// the folder, and B still finds it there: the edit brings the file back in `Archive` on both copies, beside the
    /// replacement under the conflict-copy name when there is one, and B captures the one save once. Found in review of
    /// PR #1150: with the rename first, B stopped on every run with "uncaptured local bytes"; with the delete first, B
    /// captured the save twice; with a replacement, B stopped on every run when the replacement arrived. In
    /// "interrupted", B's folder move reaches the disk but its completion fails, and the next run still finds the save
    /// in `Archive` instead of capturing it again. In "replacement-deleted", the replacement has B's exact bytes and is
    /// deleted before B pulls: B removes it as the materialized file it is, so the removal is left for Watch to echo.
    [<TestCase("delete-first"); TestCase("rename-first"); TestCase("replaced"); TestCase("interrupted"); TestCase("replacement-deleted")>]
    let ``an edit made after its file was deleted and its folder renamed brings it back in the renamed folder`` (scenario: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync ("folder-renamed-" + scenario)
            use proxy = createdProxy

            Directory.CreateDirectory(Path.Combine(copyA, "Library", "Drafts")) |> ignore

            File.WriteAllText(Path.Combine(copyA, "Library", "Drafts", "notes.txt"), "X")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let items = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId

            let file = items |> Array.find (fun item -> item.ItemKind = ItemKind.File)

            let folder = items |> Array.find (fun item -> item.ItemKind = ItemKind.Directory)

            /// Renames the folder over HTTP, as another copy or a tool would.
            let renameFolder () =
                task {
                    let request = Parameters.Library.SubmitLibraryChangeParameters()
                    request.OwnerId <- ownerId
                    request.OrganizationId <- organizationId
                    request.RepositoryId <- repositoryId.ToString("D")
                    request.OperationId <- Guid.NewGuid()
                    request.ChangeKind <- ChangeKind.Rename
                    request.ItemKind <- ItemKind.Directory
                    request.ItemId <- Nullable folder.ItemId
                    request.NamespacePrecondition <- Some { ItemId = folder.ItemId; ExpectedNamespaceVersion = folder.Namespace.Value.NamespaceVersion }
                    request.DestinationName <- "Archive"
                    request.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent request)
                    let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
                    Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
                }

            if scenario = "rename-first" then
                do! renameFolder ()
                let! _ = changeNamespaceAsync repositoryId file true
                ()
            else
                let! _ = changeNamespaceAsync repositoryId file true
                do! renameFolder ()

            let replaced = scenario = "replaced"
            let replacementDeleted = scenario = "replacement-deleted"

            if replaced || replacementDeleted then
                // A pulls both changes, then puts a different file at the renamed path.
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                let replacement = Path.Combine(copyA, "Library", "Archive", "notes.txt")
                File.WriteAllText(replacement, (if replaced then "replacement on A" else "saved on B"))
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

                if replacementDeleted then
                    // Deleted over HTTP, as another copy or a tool would.
                    let replacementItem =
                        Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                        |> Array.find (fun item -> item.ItemKind = ItemKind.File && item.ItemId <> file.ItemId)

                    let! _ = changeNamespaceAsync repositoryId replacementItem true
                    ()

            File.WriteAllText(Path.Combine(copyB, "Library", "Drafts", "notes.txt"), "saved on B")

            if scenario = "interrupted" then
                // The folder rename's completion fails after its move reached the disk.
                localSql
                    copyB
                    $"CREATE TRIGGER fail_folder_completion BEFORE UPDATE OF item_json ON library_items WHEN NEW.item_id='{folder.ItemId:D}' BEGIN SELECT RAISE(ABORT,'folder completion interrupted'); END;"
                |> ignore

                let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
                Assert.That(interrupted.ExitCode, Is.Not.EqualTo(0))
                Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", "Archive", "notes.txt")), Is.EqualTo("saved on B"))

                Assert.That(
                    (Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                     |> Array.find (fun item -> item.ItemId = folder.ItemId))
                        .Namespace.Value.Name,
                    Is.EqualTo("Drafts")
                )

                localSql copyB "DROP TRIGGER fail_folder_completion;" |> ignore

            if replacementDeleted then
                // B's save lands later at the same path and retires earlier echoes there, so stop before it completes
                // and read the replacement's removal while its echo still stands.
                localSql
                    copyB
                    $"CREATE TRIGGER fail_restore_completion BEFORE UPDATE OF item_json ON library_items WHEN NEW.item_id='{file.ItemId:D}' AND NEW.item_json LIKE '%%\"Tombstone\": null%%' BEGIN SELECT RAISE(ABORT,'restore completion interrupted'); END;"
                |> ignore

                let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
                Assert.That(interrupted.ExitCode, Is.Not.EqualTo(0))

                let removal =
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                    |> Array.find (fun operation ->
                        operation.Direction = "remote"
                        && operation.Accepted
                           |> Option.exists (fun change -> change.Item.Tombstone.IsSome && change.Item.ItemId <> file.ItemId))

                Assert.That(removal.Terminal, Is.True)
                Assert.That(removal.EchoPending, Is.True, "B removed the replacement, so Watch should see that removal as its own.")

                localSql copyB "DROP TRIGGER fail_restore_completion;" |> ignore

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let localOnB =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local")

            // B captured its one save once.
            Assert.That(localOnB.Length, Is.EqualTo(1))


            let name =
                if replaced then
                    Validation.Library.conflictName "Library" "notes.txt" localOnB[0].OperationId 0
                else
                    "notes.txt"

            for copy in [ copyA; copyB ] do
                let restored =
                    Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                    |> Array.find (fun item -> item.ItemId = file.ItemId)

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(restored.Tombstone.IsNone, Is.True, copy)
                        Assert.That(restored.Namespace.Value.Name, Is.EqualTo(name), copy)
                        Assert.That(File.ReadAllText(Path.Combine(copy, "Library", "Archive", name)), Is.EqualTo("saved on B"), copy)

                        if replaced then
                            Assert.That(File.ReadAllText(Path.Combine(copy, "Library", "Archive", "notes.txt")), Is.EqualTo("replacement on A"), copy)

                        Assert.That(Directory.Exists(Path.Combine(copy, "Library", "Drafts")), Is.False, copy)

                        Assert.That(
                            Directory.GetFiles(Path.Combine(copy, "Library"), "*", SearchOption.AllDirectories).Length,
                            Is.EqualTo(if replaced then 2 else 1),
                            copy
                        )

                        Assert.That(
                            Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
                            |> Array.filter (fun operation -> not operation.Terminal),
                            Is.Empty,
                            copy
                        ))
                )
        }

    /// #1164: A and B have `Drafts/notes.txt` and `Drafts/other.txt`. The notes are deleted over HTTP, B saves them before
    /// it pulls the delete, and then `other.txt` is renamed onto `notes.txt`, so a different file arrives at the kept
    /// save's path. In "folder renamed", `Drafts` is renamed to `Archive` before that, so B's pull moves the kept save
    /// first. B's run stops after preparing the arriving file and before writing it: the arriving file's publication
    /// can't replace the kept file while the test holds it open. On the next runs both copies hold A's file at
    /// `notes.txt` with its own bytes and B's bytes under the conflict-copy name, and B captures its save once. On main,
    /// with the folder renamed, B's next run captured its save again as an edit of the arriving file, and that edit
    /// replaced the arriving file's bytes on every copy. With the folder unchanged, main already found the save by the
    /// path it was captured at.
    [<TestCase("same folder"); TestCase("folder renamed")>]
    let ``an interrupted sync never captures a kept save as an edit of the file arriving at its path`` (scenario: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let folderRenamed = scenario = "folder renamed"

            let! copyA, copyB, repositoryId, createdProxy =
                enableCopiesAsync (
                    if folderRenamed then
                        "kept-save-arrival-renamed-folder"
                    else
                        "kept-save-arrival"
                )

            use proxy = createdProxy

            Directory.CreateDirectory(Path.Combine(copyA, "Library", "Drafts")) |> ignore

            File.WriteAllText(Path.Combine(copyA, "Library", "Drafts", "notes.txt"), "X")
            File.WriteAllText(Path.Combine(copyA, "Library", "Drafts", "other.txt"), "the file A put at notes.txt")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let items = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId

            let named name = items |> Array.find (fun item -> item.Namespace.Value.Name = name)

            let notes, other, folder = named "notes.txt", named "other.txt", named "Drafts"

            let! _ = changeNamespaceAsync repositoryId notes true
            File.WriteAllText(Path.Combine(copyB, "Library", "Drafts", "notes.txt"), "saved on B")

            if folderRenamed then
                do! renameOverHttpAsync repositoryId folder "Archive"

            do! renameOverHttpAsync repositoryId other "notes.txt"
            let folderName = if folderRenamed then "Archive" else "Drafts"
            let keptB = Path.Combine(copyB, "Library", folderName, "notes.txt")

            // The arriving file is the only content B reads in this run, so holding the kept file from that read on stops
            // its publication after preparation, before anything is written.
            let mutable held: FileStream option = None
            proxy.AfterNextContentRead(fun () -> held <- Some(new FileStream(keptB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")

            held |> Option.iter (fun stream -> stream.Dispose())

            Assert.That(held.IsSome, Is.True, "B never read the arriving file's content.")
            Assert.That(interrupted.ExitCode, Is.Not.EqualTo(0), interrupted.StandardOutput)
            Assert.That(File.ReadAllText(keptB), Is.EqualTo("saved on B"))

            let arriving =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.find (fun operation ->
                    operation.Direction = "remote"
                    && operation.Accepted
                       |> Option.exists (fun change ->
                           change.Item.ItemId = other.ItemId
                           && change.Item.Namespace |> Option.exists (fun ns -> ns.Name = "notes.txt")))

            Assert.That(arriving.Prepared && not arriving.Terminal, Is.True, "B's run didn't stop between preparing and writing the arriving file.")

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let localOnB =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local")

            /// Names each local operation's path and base item, so a failure shows what B captured.
            let described =
                String.Join(
                    "; ",
                    localOnB
                    |> Array.map (fun operation ->
                        let baseItem =
                            operation.MaterializedBase
                            |> Option.map (fun item -> if item.ItemId = other.ItemId then "the arriving file" else string item.ItemId)
                            |> Option.defaultValue "none"

                        $"{operation.SourcePath} (base: {baseItem})")
                )

            // The bug's signature: B captured its kept save again, as an edit of the arriving file. These are checked
            // together with the bytes on both copies, so a red run shows every effect of the bug in one report.
            Assert.Multiple(
                Action(fun () ->
                    Assert.That(
                        localOnB
                        |> Array.exists (fun operation ->
                            operation.MaterializedBase
                            |> Option.exists (fun item -> item.ItemId = other.ItemId)),
                        Is.False,
                        $"#1164: B captured its kept save as an edit of the arriving file. B's local operations: {described}"
                    )

                    Assert.That(localOnB.Length, Is.EqualTo(1), $"#1164: B captured its one save more than once. B's local operations: {described}")

                    for copy in [ copyA; copyB ] do
                        Assert.That(
                            File.ReadAllText(Path.Combine(copy, "Library", folderName, "notes.txt")),
                            Is.EqualTo("the file A put at notes.txt"),
                            $"#1164: the arriving file's bytes were replaced on {copy}."
                        ))
            )

            let save =
                localOnB
                |> Array.find (fun operation ->
                    operation.MaterializedBase
                    |> Option.exists (fun item -> item.ItemId = notes.ItemId))

            let conflict = Validation.Library.conflictName $"Library/{folderName}" "notes.txt" save.OperationId 0

            for copy in [ copyA; copyB ] do
                let current = Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId

                let restored = current |> Array.find (fun item -> item.ItemId = notes.ItemId)

                let arrived = current |> Array.find (fun item -> item.ItemId = other.ItemId)

                let library = Path.Combine(copy, "Library", folderName)

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(arrived.Namespace.Value.Name, Is.EqualTo("notes.txt"), copy)
                        Assert.That(File.ReadAllText(Path.Combine(library, "notes.txt")), Is.EqualTo("the file A put at notes.txt"), copy)
                        Assert.That(restored.Tombstone.IsNone, Is.True, copy)
                        Assert.That(restored.Namespace.Value.Name, Is.EqualTo(conflict), copy)
                        Assert.That(File.ReadAllText(Path.Combine(library, conflict)), Is.EqualTo("saved on B"), copy)

                        Assert.That(Directory.GetFiles(Path.Combine(copy, "Library"), "*", SearchOption.AllDirectories).Length, Is.EqualTo(2), copy)

                        Assert.That(
                            Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
                            |> Array.filter (fun operation -> not operation.Terminal),
                            Is.Empty,
                            copy
                        ))
                )
        }

    /// #1151: A and B have `Drafts/notes.txt`. Before B pulls, `Drafts` is renamed to `Archive` and then the file is
    /// renamed to `plan.txt` ("rename") or moved to `Other` ("move"), over HTTP as A or a tool would. B saves its edit
    /// at `Drafts/notes.txt`, and B's run submits it, then pulls the folder rename, which moves the saved file to
    /// `Archive/notes.txt`, and the file's rename or move. B finds its accepted save by its item there, so its runs
    /// exit 0, and both copies end with B's bytes at the file's new path. On main, B stopped on every run with "Moved
    /// Library source has no exact accepted saved content," because the save was looked up at the path it was captured at.
    [<TestCase("rename"); TestCase("move")>]
    let ``an accepted edit moved by a folder rename still follows a later rename or move of its file`` (scenario: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let moved = scenario = "move"
            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync ("moved-save-later-" + scenario)
            use proxy = createdProxy

            Directory.CreateDirectory(Path.Combine(copyA, "Library", "Drafts")) |> ignore

            Directory.CreateDirectory(Path.Combine(copyA, "Library", "Other")) |> ignore

            File.WriteAllText(Path.Combine(copyA, "Library", "Drafts", "notes.txt"), "X")
            File.WriteAllText(Path.Combine(copyA, "Library", "Other", "keep.txt"), "keeps Other on disk")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let items = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId

            let named name = items |> Array.find (fun item -> item.Namespace.Value.Name = name)

            let notes, drafts, other = named "notes.txt", named "Drafts", named "Other"

            /// Submits one namespace change over HTTP, as another copy or a tool would.
            let submitAsync (item: LibraryItemDto) (configure: Parameters.Library.SubmitLibraryChangeParameters -> unit) =
                task {
                    let request = Parameters.Library.SubmitLibraryChangeParameters()
                    request.OwnerId <- ownerId
                    request.OrganizationId <- organizationId
                    request.RepositoryId <- repositoryId.ToString("D")
                    request.OperationId <- Guid.NewGuid()
                    request.ItemKind <- item.ItemKind
                    request.ItemId <- Nullable item.ItemId
                    request.NamespacePrecondition <- Some { ItemId = item.ItemId; ExpectedNamespaceVersion = item.Namespace.Value.NamespaceVersion }
                    request.CorrelationId <- generateCorrelationId ()
                    configure request
                    use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent request)
                    let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
                    Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
                }

            do!
                submitAsync drafts (fun request ->
                    request.ChangeKind <- ChangeKind.Rename
                    request.DestinationName <- "Archive")

            do!
                submitAsync notes (fun request ->
                    if moved then
                        request.ChangeKind <- ChangeKind.Move
                        request.DestinationParent <- Some { Kind = "item"; LibraryPath = None; ItemId = Some other.ItemId }
                    else
                        request.ChangeKind <- ChangeKind.Rename
                        request.DestinationName <- "plan.txt")

            File.WriteAllText(Path.Combine(copyB, "Library", "Drafts", "notes.txt"), "saved on B")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let folder, name = if moved then "Other", "notes.txt" else "Archive", "plan.txt"

            let localOnB =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local")

            // B captured its one save once, as an accepted edit of the file, not a conflict copy.
            Assert.That(localOnB.Length, Is.EqualTo(1))
            Assert.That(localOnB[0].Accepted.Value.Item.ItemId, Is.EqualTo(notes.ItemId))
            Assert.That(localOnB[0].Accepted.Value.Conflict.IsNone, Is.True)

            for copy in [ copyA; copyB ] do
                let current =
                    Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                    |> Array.find (fun item -> item.ItemId = notes.ItemId)

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(current.Tombstone.IsNone, Is.True, copy)
                        Assert.That(current.Namespace.Value.Name, Is.EqualTo(name), copy)
                        Assert.That(File.ReadAllText(Path.Combine(copy, "Library", folder, name)), Is.EqualTo("saved on B"), copy)
                        Assert.That(Directory.Exists(Path.Combine(copy, "Library", "Drafts")), Is.False, copy)

                        Assert.That(
                            Directory.GetFiles(Path.Combine(copy, "Library", "Archive")),
                            Is.EqualTo(
                                if moved then
                                    Array.empty<string>
                                else
                                    [| Path.Combine(copy, "Library", "Archive", "plan.txt") |]
                            ),
                            copy
                        )

                        Assert.That(Directory.GetFiles(Path.Combine(copy, "Library"), "*", SearchOption.AllDirectories).Length, Is.EqualTo(2), copy)

                        Assert.That(
                            Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
                            |> Array.filter (fun operation -> not operation.Terminal),
                            Is.Empty,
                            copy
                        ))
                )

            for copy in [ copyA; copyB ] do
                let! status = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "status")
                Assert.That(status, Does.Contain("\"State\": \"current\""), copy)
        }

    /// Proves an empty page and a later interruption between two item completions don't skip accepted changes, because
    /// every pull restarts from the applied cursor.
    [<Test>]
    let ``empty visibility page and partial page restart preserve every change`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-library-page-{Guid.NewGuid():N}")
            Console.WriteLine($"Page-restart working copies: {root}")
            let copyA, copyB = Path.Combine(root, "A"), Path.Combine(root, "B")
            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copyA repositoryId proxy.BaseAddress
            configureWorkingCopy copyB repositoryId proxy.BaseAddress
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "enable")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "enable")

            for name in [ "one"; "two"; "three" ] do
                File.WriteAllText(Path.Combine(copyA, "Library", name), $"exact {name} bytes")

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let original = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

            proxy.UseSingleChangePages()
            proxy.InjectEmptyVisibilityPage()
            let! emptyOutput = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            use emptyStatus = System.Text.Json.JsonDocument.Parse(emptyOutput)

            Assert.That(emptyStatus.RootElement.GetProperty("ReturnValue").GetProperty("State").GetString(), Is.EqualTo("catchingUp"))

            let gap = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

            Assert.That(gap.AppliedCursor, Is.EqualTo(original.AppliedCursor))
            Assert.That(proxy.RequestedCursors |> Array.last, Is.EqualTo(original.AppliedCursor))

            Assert.That((Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId).Length, Is.Zero)

            localSql
                copyB
                "CREATE TRIGGER fail_second_library_completion BEFORE UPDATE OF applied_cursor ON library_repository_state WHEN (SELECT COUNT(*) FROM library_items)>1 BEGIN SELECT RAISE(ABORT,'second item completion interrupted'); END;"
            |> ignore

            let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(interrupted.ExitCode, Is.Not.EqualTo(0))

            let partial = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

            let completed = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
            Assert.That(completed.Length, Is.EqualTo(1))
            Assert.That(partial.AppliedCursor, Is.EqualTo(completed[0].LastChangeCursor))
            // The interrupted run asked for its second page from the cursor of the change it had just applied.
            Assert.That(proxy.RequestedCursors |> Array.last, Is.EqualTo(partial.AppliedCursor))

            localSql copyB "DROP TRIGGER fail_second_library_completion;" |> ignore

            let requestsBeforeResume = proxy.RequestedCursors.Length
            let! output = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let resumed = proxy.RequestedCursors |> Array.skip requestsBeforeResume

            // The resumed run starts at the partial cursor and moves forward one page at a time, never asking for a page twice.
            Assert.That(resumed |> Array.head, Is.EqualTo(partial.AppliedCursor))
            Assert.That(resumed |> Array.distinct, Is.EqualTo(resumed))
            Assert.That(resumed.Length, Is.EqualTo(2), "One request for each of the two remaining one-change pages.")
            use status = System.Text.Json.JsonDocument.Parse(output)

            Assert.That(status.RootElement.GetProperty("ReturnValue").GetProperty("State").GetString(), Is.EqualTo("current"))

            Assert.That(proxy.RequestedCursors |> Array.contains partial.AppliedCursor, Is.True)

            for name in [ "one"; "two"; "three" ] do
                Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", name)), Is.EqualTo($"exact {name} bytes"))

            Assert.That((Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId).Length, Is.EqualTo(3))

            let operations = Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
            Assert.That(operations.Length, Is.EqualTo(3))

            Assert.That(operations |> Array.forall (fun operation -> operation.Terminal), Is.True)

            Assert.That(countWduCompletions copyB, Is.Zero)
        }

    /// Proves an incoming directory rename recovers after its real Windows move without inventing child edits or revisions.
    [<Test>]
    let ``directory move survives SQLite interruption with unchanged child revision`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-library-directory-{Guid.NewGuid():N}")
            Console.WriteLine($"Directory-restart working copies: {root}")
            let copyA, copyB = Path.Combine(root, "A"), Path.Combine(root, "B")
            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copyA repositoryId proxy.BaseAddress
            configureWorkingCopy copyB repositoryId proxy.BaseAddress
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "enable")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "enable")

            Directory.CreateDirectory(Path.Combine(copyA, "Library", "before")) |> ignore

            File.WriteAllText(Path.Combine(copyA, "Library", "before", "child.txt"), "child original bytes")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let items = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId

            let directory = items |> Array.find (fun item -> item.ItemKind = ItemKind.Directory)

            let child = items |> Array.find (fun item -> item.ItemKind = ItemKind.File)

            let catalog = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value.Catalog

            let rename = Parameters.Library.SubmitLibraryChangeParameters()
            rename.OwnerId <- ownerId
            rename.OrganizationId <- organizationId
            rename.RepositoryId <- repositoryId.ToString("D")
            rename.OperationId <- Guid.NewGuid()
            rename.ChangeKind <- ChangeKind.Rename
            rename.ItemKind <- ItemKind.Directory
            rename.ItemId <- Nullable directory.ItemId
            rename.NamespacePrecondition <- Some { ItemId = directory.ItemId; ExpectedNamespaceVersion = directory.Namespace.Value.NamespaceVersion }
            rename.DestinationName <- "after"
            rename.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent rename)
            let! _ = requireReturnValueAsync<LibraryOperationReceiptDto> response

            localSql
                copyB
                "CREATE TRIGGER fail_directory_completion BEFORE UPDATE OF applied_cursor ON library_repository_state BEGIN SELECT RAISE(ABORT,'directory completion interrupted'); END;"
            |> ignore

            let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(interrupted.ExitCode, Is.Not.EqualTo(0))
            let moved = Path.Combine(copyB, "Library", "after", "child.txt")
            Assert.That(Directory.Exists(Path.Combine(copyB, "Library", "before")), Is.False)
            Assert.That(File.ReadAllText(moved), Is.EqualTo("child original bytes"))
            let written = File.GetLastWriteTimeUtc(moved)

            localSql copyB "DROP TRIGGER fail_directory_completion;" |> ignore

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let afterChild =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.find (fun item -> item.ItemId = child.ItemId)

            Assert.That(afterChild.ContentRevision, Is.EqualTo(child.ContentRevision))
            Assert.That(File.GetLastWriteTimeUtc(moved), Is.EqualTo(written))
            Assert.That(Convert.ToInt32(localSql copyB "SELECT COUNT(*) FROM library_operations WHERE direction='local';"), Is.Zero)
            File.WriteAllText(moved, "edited through renamed parent")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", "after", "child.txt")), Is.EqualTo("edited through renamed parent"))
            Assert.That(countWduCompletions copyB, Is.Zero)
        }

    /// Preserves a save made after remote read preparation and retries it against its original materialized content revision.
    [<Test>]
    let ``save during remote preparation survives restart as a real stale edit`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-library-read-save-{Guid.NewGuid():N}")
            Console.WriteLine($"Remote-read save working copies: {root}")
            let copyA, copyB = Path.Combine(root, "A"), Path.Combine(root, "B")
            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copyA repositoryId proxy.BaseAddress
            configureWorkingCopy copyB repositoryId proxy.BaseAddress
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "enable")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "enable")
            let pathA, pathB = Path.Combine(copyA, "Library", "saved.txt"), Path.Combine(copyB, "Library", "saved.txt")
            File.WriteAllText(pathA, "original materialized source")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let before = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value

            let originalItems = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
            let original = originalItems[0]
            File.WriteAllText(pathA, "remote accepted source")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            proxy.AfterNextContentRead(fun () -> File.WriteAllText(pathB, "save after remote preparation"))
            let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(interrupted.ExitCode, Is.Not.EqualTo(0))
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("save after remote preparation"))

            Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value.AppliedCursor, Is.EqualTo(before.AppliedCursor))

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            for copy in [ copyA; copyB ] do
                Assert.That(File.ReadAllText(Path.Combine(copy, "Library", "saved.txt")), Is.EqualTo("remote accepted source"))

                let conflicts =
                    Directory.GetFiles(Path.Combine(copy, "Library"))
                    |> Array.filter (fun path -> Path.GetFileName(path) <> "saved.txt")

                Assert.That(conflicts.Length, Is.EqualTo(1))
                Assert.That(File.ReadAllText(conflicts[0]), Is.EqualTo("save after remote preparation"))

            let saved =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.find (fun operation -> operation.Direction = "local")

            let request = deserialize<Parameters.Library.SubmitLibraryChangeParameters> saved.RequestJson.Value
            Assert.That(request.ContentPrecondition.Value.ExpectedContentRevision, Is.EqualTo(original.ContentRevision.Value))
            Assert.That(saved.Terminal, Is.True)
        }

    /// Proves real create, upload, accepted replay, pull, completion, edit and fresh-process restart across two Windows copies.
    [<Test>]
    let ``two Windows copies converge exact Library bytes and restart current`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Issue #1039 executes only on Windows 11.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-library-two-copy-{Guid.NewGuid():N}")
            let copyA = Path.Combine(root, "A")
            let copyB = Path.Combine(root, "B")
            Directory.CreateDirectory(copyA) |> ignore
            Directory.CreateDirectory(copyB) |> ignore
            TestContext.Progress.WriteLine($"Library tracer working copies: {root}")
            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copyA repositoryId proxy.BaseAddress
            configureWorkingCopy copyB repositoryId proxy.BaseAddress

            let command verb = [| "library"; "sync"; verb; "--output"; "Json" |]

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (command "enable")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "enable")
            let pathA = Path.Combine(copyA, "Library", "ordinary.txt")
            let pathB = Path.Combine(copyB, "Library", "ordinary.txt")

            let firstBytes = [| 0uy; 1uy; 2uy; 127uy; 128uy; 254uy; 255uy |]

            File.WriteAllBytes(pathA, firstBytes)
            proxy.DropNextAcceptedSubmitResponse()
            let! lost = runGraceAsync copyA proxy.BaseAddress (command "run")
            Assert.That(lost.ExitCode, Is.Not.EqualTo(0), lost.StandardOutput + lost.StandardError)
            Assert.That(proxy.DroppedAcceptedSubmitCount, Is.EqualTo(1))
            do! pauseRetainingAsync copyA repositoryId proxy
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (command "resume")
            let beforeCursor = localSql copyB "SELECT applied_cursor FROM library_repository_state;" :?> string

            localSql
                copyB
                "CREATE TRIGGER fail_library_completion BEFORE UPDATE OF applied_cursor ON library_repository_state BEGIN SELECT RAISE(ABORT,'injected SQLite completion failure'); END;"
            |> ignore

            let! incompleteB = runGraceAsync copyB proxy.BaseAddress (command "run")

            Assert.That(incompleteB.ExitCode, Is.Not.EqualTo(0), incompleteB.StandardOutput + incompleteB.StandardError)

            Assert.That(File.ReadAllBytes(pathB).AsSpan().SequenceEqual(firstBytes), Is.True)

            let publishedAt = File.GetLastWriteTimeUtc(pathB)
            Assert.That(localSql copyB "SELECT applied_cursor FROM library_repository_state;" :?> string, Is.EqualTo(beforeCursor))
            Assert.That(Convert.ToInt32(localSql copyB "SELECT COUNT(*) FROM library_items;"), Is.Zero)
            Assert.That(Convert.ToInt32(localSql copyB "SELECT COUNT(*) FROM library_operations WHERE terminal=1;"), Is.Zero)

            localSql copyB "DROP TRIGGER fail_library_completion;" |> ignore

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "run")
            Assert.That(File.GetLastWriteTimeUtc(pathB), Is.EqualTo(publishedAt))

            Assert.That(File.ReadAllBytes(pathB).AsSpan().SequenceEqual(firstBytes), Is.True)

            let editedBytes = [| 255uy; 0uy; 67uy; 19uy; 202uy |]
            File.WriteAllBytes(pathB, editedBytes)
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (command "run")

            Assert.That(File.ReadAllBytes(pathA).AsSpan().SequenceEqual(editedBytes), Is.True)

            let writeA = File.GetLastWriteTimeUtc(pathA)
            let writeB = File.GetLastWriteTimeUtc(pathB)
            let submits = proxy.SubmitRequestCount
            let! restartedA = requireGraceSuccessAsync copyA proxy.BaseAddress (command "run")
            let! restartedB = requireGraceSuccessAsync copyB proxy.BaseAddress (command "run")
            use statusA = System.Text.Json.JsonDocument.Parse(restartedA)
            use statusB = System.Text.Json.JsonDocument.Parse(restartedB)

            Assert.That(statusA.RootElement.GetProperty("ReturnValue").GetProperty("State").GetString(), Is.EqualTo("current"))

            Assert.That(statusB.RootElement.GetProperty("ReturnValue").GetProperty("State").GetString(), Is.EqualTo("current"))

            Assert.That(File.GetLastWriteTimeUtc(pathA), Is.EqualTo(writeA))
            Assert.That(File.GetLastWriteTimeUtc(pathB), Is.EqualTo(writeB))
            Assert.That(proxy.SubmitRequestCount, Is.EqualTo(submits))
            Assert.That(countWduCompletions copyA, Is.Zero)
            Assert.That(countWduCompletions copyB, Is.Zero)

            for copy in [ copyA; copyB ] do
                use connection =
                    new SqliteConnection($"Data Source={Path.Combine(copy, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)};Mode=ReadOnly")

                connection.Open()
                use command = connection.CreateCommand()
                command.CommandText <- "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE 'library_%';"
                Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(4))
                command.CommandText <- "SELECT COUNT(*) FROM library_operations WHERE terminal=0;"
                Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.Zero)
                command.CommandText <- "SELECT COUNT(*) FROM library_operations WHERE direction='local';"
                Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(1))
        }

    /// Preserves an initial-create successor across upload/response loss, then proves stale edits and repeated bytes retain their real bases.
    [<Test>]
    let ``saved create successor and stale edits preserve exact causal content`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-library-saved-edit-{Guid.NewGuid():N}")
            Console.WriteLine($"Saved-edit working copies: {root}")
            let copyA = Path.Combine(root, "A")
            let copyB = Path.Combine(root, "B")
            Directory.CreateDirectory(copyA) |> ignore
            Directory.CreateDirectory(copyB) |> ignore
            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copyA repositoryId proxy.BaseAddress
            configureWorkingCopy copyB repositoryId proxy.BaseAddress

            let command verb = [| "library"; "sync"; verb; "--output"; "Json" |]

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (command "enable")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "enable")
            let pathA = Path.Combine(copyA, "Library", "saved.txt")
            let pathB = Path.Combine(copyB, "Library", "saved.txt")
            File.WriteAllText(pathA, "first create source")
            proxy.AfterNextManifestUpload(fun () -> File.WriteAllText(pathA, "second save during create upload"))
            proxy.DropNextAcceptedSubmitResponse()
            let! lost = runGraceAsync copyA proxy.BaseAddress (command "run")
            Assert.That(lost.ExitCode, Is.Not.EqualTo(0))
            Assert.That(File.ReadAllText(pathA), Is.EqualTo("second save during create upload"))
            do! pauseRetainingAsync copyA repositoryId proxy
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (command "resume")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "run")
            Assert.That(File.ReadAllText(pathA), Is.EqualTo("second save during create upload"))
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("second save during create upload"))
            let dbA = Path.Combine(copyA, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

            let created =
                Grace.CLI.LibraryLocalState.readOperations dbA repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local")

            Assert.That(created.Length, Is.EqualTo(2))
            Assert.That(created[1].PredecessorId, Is.EqualTo(Some created[0].OperationId))
            let successor = deserialize<Parameters.Library.SubmitLibraryChangeParameters> created[1].RequestJson.Value
            Assert.That(successor.ChangeKind, Is.EqualTo(ChangeKind.UpdateContent))
            Assert.That(successor.ItemId.Value, Is.EqualTo(created[0].Accepted.Value.Item.ItemId))

            Assert.That(successor.ContentPrecondition.Value.ExpectedContentRevision, Is.EqualTo(created[0].Accepted.Value.Item.ContentRevision.Value))

            File.WriteAllText(pathA, "Alice saved against her materialized base")
            File.WriteAllText(pathB, "Bob accepted before Alice uploaded")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "run")
            let mutable occupiedName = ""

            proxy.AfterNextManifestUpload(fun () ->
                let saved =
                    Grace.CLI.LibraryLocalState.readOperations dbA repositoryId
                    |> Array.find (fun operation -> operation.Direction = "local" && not operation.Terminal)

                occupiedName <- Grace.Shared.Validation.Library.conflictName "Library" "saved.txt" saved.OperationId 0

                occupyDirectoryAsync repositoryId saved.Placement.Parent occupiedName
                |> fun work -> work.GetAwaiter().GetResult() |> ignore)

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (command "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "run")
            Assert.That(File.ReadAllText(pathA), Is.EqualTo("Bob accepted before Alice uploaded"))
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("Bob accepted before Alice uploaded"))

            let conflictsA =
                Directory.GetFiles(Path.Combine(copyA, "Library"))
                |> Array.filter (fun path -> path <> pathA)

            let conflictsB =
                Directory.GetFiles(Path.Combine(copyB, "Library"))
                |> Array.filter (fun path -> path <> pathB)

            Assert.That(conflictsA.Length, Is.EqualTo(1))
            Assert.That(conflictsB.Length, Is.EqualTo(1))
            Assert.That(Directory.Exists(Path.Combine(copyA, "Library", occupiedName)), Is.True)
            Assert.That(Directory.Exists(Path.Combine(copyB, "Library", occupiedName)), Is.True)
            Assert.That(Path.GetFileName(conflictsA[0]), Is.Not.EqualTo(occupiedName))
            Assert.That(Path.GetFileName(conflictsA[0]), Is.EqualTo(Path.GetFileName(conflictsB[0])))
            Assert.That(File.ReadAllText(conflictsA[0]), Is.EqualTo("Alice saved against her materialized base"))
            Assert.That(File.ReadAllText(conflictsB[0]), Is.EqualTo("Alice saved against her materialized base"))

            let revisions = ResizeArray<string>()

            for text in [ "X"; "Y"; "X" ] do
                File.WriteAllText(pathA, text)
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (command "run")
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (command "run")
                Assert.That(File.ReadAllText(pathB), Is.EqualTo(text))

                let item =
                    Grace.CLI.LibraryLocalState.readItems dbA repositoryId
                    |> Array.find (fun item -> item.Namespace.Value.Name = "saved.txt")

                revisions.Add(item.ContentRevision.Value)

            Assert.That(revisions |> Seq.distinct |> Seq.length, Is.EqualTo(3))
            let all = Grace.CLI.LibraryLocalState.readOperations dbA repositoryId

            Assert.That(all |> Array.filter (fun operation -> not operation.Terminal) |> Array.length, Is.Zero)

            Assert.That(
                all
                |> Array.map (fun operation -> operation.OperationId)
                |> Array.distinct
                |> Array.length,
                Is.EqualTo(all.Length)
            )
        }

    /// Reads one copy's file in a Library, or None while it isn't there yet.
    let private libraryFile (copy: string) (relative: string) =
        let path = Path.Combine(copy, relative.Replace('/', Path.DirectorySeparatorChar))
        if File.Exists(path) then Some(File.ReadAllText(path)) else None

    /// Connects another working copy to the same main-branch save as a copy from connectWatchedCopyAsync, with the same
    /// token, so a second Watch can run against the same repository.
    let private connectAnotherWatchedCopyAsync (repositoryId: Guid) (branch: Grace.Types.Branch.BranchDto) token (copy: string) =
        task {
            Directory.CreateDirectory(copy) |> ignore
            let! current = BranchServerTestHelpers.getBranchAsync (string repositoryId) (string branch.BranchId)

            let! connected =
                runGraceWithTokenAsync
                    (Some token)
                    copy
                    graceServerBaseAddress
                    [|
                        "connect"
                        "--owner-id"
                        ownerId
                        "--organization-id"
                        organizationId
                        "--repository-id"
                        string repositoryId
                        "--server-address"
                        graceServerBaseAddress
                        "--reference-id"
                        string current.LatestSave.ReferenceId
                    |]

            Assert.That(connected.ExitCode, Is.Zero, connected.StandardOutput + connected.StandardError)

            Directory.CreateDirectory(Path.Combine(copy, "Library")) |> ignore
        }

    /// Issue #1682. Only the writer changes files. The receiver must fetch each version, including both missed Saves.
    [<Test>]
    let ``Watch downloads unfamiliar Branch files and catches up after restart`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! repository = BranchServerTestHelpers.createRepositoryAsync "WatchDownload"
            let repositoryId = Guid.Parse repository
            let root = Directory.CreateTempSubdirectory("watch-download-")
            let writer = Path.Combine(root.FullName, "writer")
            let receiver = Path.Combine(root.FullName, "receiver")
            let processes = ResizeArray<Process>()

            /// Stop only a child created here, and wait for its redirected output to drain.
            let stop (child: Process) =
                if not child.HasExited then
                    child.Kill(true)

                child.WaitForExit()

            try
                let! branch, seed, token = connectWatchedCopyAsync repositoryId writer
                do! connectAnotherWatchedCopyAsync repositoryId branch token receiver

                // The shared connection helpers create an empty Library path outside the seed.
                for copy in [ writer; receiver ] do
                    Directory.Delete(Path.Combine(copy, "Library"))

                let branchId = string branch.BranchId
                let! initial = BranchServerTestHelpers.getBranchReferencesAsync repository branchId

                /// Wait for the process to publish the expected clean root, including after replay on restart.
                let waitClean copy (child, output: ConcurrentQueue<string>) directoryId =
                    let ipc = Grace.CLI.Services.IpcFileNameForRootDirectory copy

                    waitWhileWatchRuns child output (fun () ->
                        try
                            let status = File.ReadAllText(ipc) |> deserialize<Grace.CLI.Services.GraceWatchStatus>

                            output |> Seq.exists (fun line -> line.Contains("Starting timer."))
                            && status.RepositoryId = repositoryId
                            && status.BranchId = branch.BranchId
                            && status.Mode = Grace.CLI.Services.GraceWatchRuntimeMode.HealthyIncremental
                            && status.IsWorkingTreeClean
                            && not status.HasPendingWatchWork
                            && status.RootDirectoryId = directoryId
                        with
                        | :? IOException
                        | :? System.Text.Json.JsonException -> false)

                /// Register the child for cleanup before waiting for startup.
                let start copy directoryId =
                    task {
                        let child, output = startWatch copy token
                        processes.Add child
                        do! waitClean copy (child, output) directoryId
                        return child, output
                    }

                let! source = start writer seed.DirectoryVersionId
                let! destination = start receiver seed.DirectoryVersionId

                /// Read the Branch history until the writer's next automatic Save is visible.
                let waitSave count =
                    task {
                        let timer = Stopwatch.StartNew()
                        let mutable history = initial

                        while history.Length < initial.Length + count
                              && timer.Elapsed < TimeSpan.FromSeconds(60.0) do
                            do! Task.Delay(250)
                            let! current = BranchServerTestHelpers.getBranchReferencesAsync repository branchId
                            history <- current

                        Assert.That(history.Length, Is.EqualTo(initial.Length + count))
                        let! current = BranchServerTestHelpers.getBranchAsync repository branchId
                        return current.LatestSave.DirectoryId
                    }

                /// Compute the exact object name before creating the file, so a warm receiver cannot pass.
                let publish count (name: string) (bytes: byte array) (manifest: bool) =
                    task {
                        use stream = new MemoryStream(bytes)
                        let relative = RelativePath name
                        let! sha = Grace.Shared.Services.computeSha256ForFile stream relative
                        stream.Position <- 0L
                        let! blake = Grace.Shared.Services.computeBlake3ForFile stream
                        let objectName = Grace.CLI.Services.getLocalObjectCacheFileName relative sha blake
                        /// Resolve the cache under each independent working copy.
                        let cache copy = Path.Combine(copy, Constants.GraceConfigDirectory, Constants.GraceObjectsDirectory, name, objectName)
                        Assert.That(File.Exists(cache receiver), Is.False)
                        File.WriteAllBytes(Path.Combine(writer, name), bytes)
                        let! id = waitSave count
                        do! waitClean writer source id
                        let request = Parameters.DirectoryVersion.GetParameters()
                        request.OwnerId <- ownerId
                        request.OrganizationId <- organizationId
                        request.RepositoryId <- repository
                        request.DirectoryVersionId <- string id
                        request.CorrelationId <- generateCorrelationId ()
                        use! response = Client.PostAsync("/directory/get", createJsonContent request)
                        let! dto = requireReturnValueAsync<Grace.Types.DirectoryVersion.DirectoryVersionDto> response

                        let file =
                            dto.DirectoryVersion.Files
                            |> Seq.find (fun file -> file.RelativePath = relative)

                        Assert.That(file.Sha256Hash, Is.EqualTo sha)
                        Assert.That(file.Blake3Hash, Is.EqualTo blake)
                        Assert.That(file.ContentReference.Manifest.IsSome, Is.EqualTo manifest)
                        Assert.That(File.ReadAllBytes(cache writer), Is.EqualTo bytes)
                        TestContext.Progress.WriteLine($"Save {count} root {id}, {name}, {bytes.Length} bytes, manifest {manifest}")
                        return id, cache receiver
                    }

                /// Read both copies of the bytes only after Watch reports the new root as clean.
                let deliver count name bytes manifest =
                    task {
                        let! id, cached = publish count name bytes manifest
                        do! waitClean receiver destination id
                        Assert.That(File.ReadAllBytes(cached), Is.EqualTo bytes)
                        Assert.That(File.ReadAllBytes(Path.Combine(receiver, name)), Is.EqualTo bytes)
                    }

                let path = Path.Combine(receiver, "note.txt")
                Assert.That(File.Exists path, Is.False)
                do! deliver 1 "note.txt" "new"B false
                do! deliver 2 "note.txt" "changed"B false
                let binary = Array.zeroCreate<byte>(2 * 1024 * 1024)
                Random(1682).NextBytes(binary)
                binary[0] <- 0uy
                do! deliver 3 "blocks.bin" binary true

                stop (fst destination)
                let! _, middle = publish 4 "note.txt" "missed"B false
                let! last, final = publish 5 "note.txt" "latest"B false
                Assert.That(File.ReadAllText path, Is.EqualTo "changed")
                Assert.That(File.Exists middle || File.Exists final, Is.False)
                let! restarted = start receiver last
                Assert.That(File.ReadAllText middle, Is.EqualTo "missed")
                Assert.That(File.ReadAllText final, Is.EqualTo "latest")
                Assert.That(File.ReadAllText path, Is.EqualTo "latest")
                Assert.That(File.ReadAllBytes(Path.Combine(receiver, "blocks.bin")), Is.EqualTo binary)

                // Give both processes several timer passes to expose a Save caused by replay.
                do! Task.Delay(TimeSpan.FromSeconds(10.0))
                do! waitClean writer source last
                do! waitClean receiver restarted last
                let! history = BranchServerTestHelpers.getBranchReferencesAsync repository branchId
                Assert.That(history.Length, Is.EqualTo(initial.Length + 5))
            finally
                for child in processes do
                    stop child
                    child.Dispose()

                root.Delete(true)
        }


    /// #1081: copies A and B both run Watch. An administrator runs `grace library add`. Both copies create the empty
    /// folder within seconds, with no restart and no extra command, and a file A then saves in the new Library reaches B.
    [<Test>]
    let ``a Library added while Watch runs on two copies appears on both and carries files`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            let root = Path.Combine(Path.GetTempPath(), $"grace-library-added-watch-{Guid.NewGuid():N}")
            Console.WriteLine($"Library working copies: {root}")
            let copyA, copyB = Path.Combine(root, "A"), Path.Combine(root, "B")
            let! branch, initialRoot, token = connectWatchedCopyAsync repositoryId copyA
            do! connectAnotherWatchedCopyAsync repositoryId branch token copyB

            /// Runs one CLI command in a copy with the credentials Watch uses.
            let runIn copy arguments =
                task {
                    let! result = runGraceWithTokenAsync (Some token) copy graceServerBaseAddress arguments
                    Assert.That(result.ExitCode, Is.Zero, result.StandardOutput + result.StandardError)
                    return result.StandardOutput
                }

            let! _ = runIn copyA (syncCommand "enable")
            let! _ = runIn copyB (syncCommand "enable")
            let watchA, outputA = startWatch copyA token
            use _watchA = watchA
            let watchB, outputB = startWatch copyB token
            use _watchB = watchB

            /// Describes both Watch processes for a failure message.
            let diagnostics () =
                String.Join(Environment.NewLine, Seq.append (Seq.map (fun line -> "A: " + line) outputA) (Seq.map (fun line -> "B: " + line) outputB))

            /// Waits for a condition while both Watch processes keep running, and returns how long it took.
            let within (limit: TimeSpan) condition =
                task {
                    let timer = Stopwatch.StartNew()

                    while not (condition ())
                          && not watchA.HasExited
                          && not watchB.HasExited
                          && timer.Elapsed < limit do
                        do! Task.Delay(100)

                    Assert.That(watchA.HasExited || watchB.HasExited, Is.False, diagnostics ())
                    Assert.That(condition (), Is.True, $"Not met within {limit.TotalSeconds} s.{Environment.NewLine}{diagnostics ()}")
                    return timer.Elapsed
                }

            try
                let! _ =
                    within (TimeSpan.FromSeconds 45.0) (fun () ->
                        [ outputA; outputB ]
                        |> List.forall (Seq.exists (fun line -> line.Contains("Starting timer."))))

                let! _ = runIn copyA [| "library"; "add"; "Second"; "--output"; "Json" |]

                // Both waits rely on prompt notifications. The 60-second idle fallback exceeds both timeouts.
                let! folders =
                    within (TimeSpan.FromSeconds 15.0) (fun () ->
                        Directory.Exists(Path.Combine(copyA, "Second"))
                        && Directory.Exists(Path.Combine(copyB, "Second")))

                File.WriteAllText(Path.Combine(copyA, "Second", "hello.txt"), "saved in the added Library")

                // A's Watch captures and submits it, and B's Watch pulls it.
                let! arrived = within (TimeSpan.FromSeconds 20.0) (fun () -> libraryFile copyB "Second/hello.txt" = Some "saved in the added Library")

                TestContext.Progress.WriteLine(
                    $"Both folders appeared after {folders.TotalSeconds:n1} s; the file reached B after {arrived.TotalSeconds:n1} s."
                )

                // B's file appears during its Library sync, before B's Watch processes version-control changes for that
                // tick. Let both Watches run several more ticks first. LatestSave only moves forward, so if either one
                // saved anything since the seed, including Library content, it no longer points at the seed.
                do! Task.Delay(TimeSpan.FromSeconds 10.0)
                Assert.That(watchA.HasExited || watchB.HasExited, Is.False, diagnostics ())
                let! afterBranch = BranchServerTestHelpers.getBranchAsync (string repositoryId) (string branch.BranchId)

                Assert.That(
                    afterBranch.LatestSave.DirectoryId,
                    Is.EqualTo(initialRoot.DirectoryVersionId),
                    "Library content entered version-control Save history."
                )
            finally
                for watch in [ watchA; watchB ] do
                    if not watch.HasExited then
                        watch.Kill(true)

                    watch.WaitForExit()

                TestContext.Progress.WriteLine(diagnostics ())
        }

    /// Submits one Library change as an administrator would and returns its accepted change.
    let private submitAcceptedAsync (repositoryId: Guid) (request: Parameters.Library.SubmitLibraryChangeParameters) =
        task {
            request.OwnerId <- ownerId
            request.OrganizationId <- organizationId
            request.RepositoryId <- repositoryId.ToString("D")
            request.OperationId <- Guid.NewGuid()
            request.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent request)
            let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
            Assert.That(receipt.Change.IsSome, Is.True, serialize receipt)
            return receipt.Change.Value
        }

    /// #1081 review: while a copy is away, a Library is added, a directory is created and deleted in it, and the Library
    /// is removed again. The copy's catalog only gained a version, but the journal still holds that create. The copy stops
    /// with the removal next step before writing anything, even where an ordinary folder of that name exists. When a
    /// Library is then added at the deleted item's own path, the old create and delete flatten to that new Library's
    /// path; they still belong to the removed root, so replay stops before deleting the new folder.
    [<TestCase(false); TestCase(true)>]
    let ``a change in a Library removed while a copy was away stops without writing outside the Libraries`` readded =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! _, copyB, repositoryId, createdProxy = enableCopiesAsync "removed-away"
            use proxy = createdProxy

            let ordinary = Directory.CreateDirectory(Path.Combine(copyB, "Gone")).FullName

            let! _ = changeLibraryAsync repositoryId true "Gone"
            let parent = { Kind = "root"; LibraryPath = Some "Gone"; ItemId = None }

            let create = Parameters.Library.SubmitLibraryChangeParameters()
            create.ChangeKind <- ChangeKind.CreateDirectory
            create.ItemKind <- ItemKind.Directory
            create.DestinationParent <- Some parent
            create.DestinationName <- "temporary"
            let! created = submitAcceptedAsync repositoryId create

            let delete = Parameters.Library.SubmitLibraryChangeParameters()
            delete.ChangeKind <- ChangeKind.Delete
            delete.ItemKind <- ItemKind.Directory
            delete.ItemId <- Nullable created.Item.ItemId
            delete.NamespacePrecondition <- Some { ItemId = created.Item.ItemId; ExpectedNamespaceVersion = created.Item.Namespace.Value.NamespaceVersion }
            let! _ = submitAcceptedAsync repositoryId delete
            let! _ = changeLibraryAsync repositoryId false "Gone"

            if readded then
                let! _ = changeLibraryAsync repositoryId true "Gone/temporary"
                ()

            let before =
                Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId
                |> Option.get

            let! stopped = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            let! status = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "status")

            let after =
                Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId
                |> Option.get

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput)
                    Assert.That(status, Does.Contain("A Library was removed from this repository or moved"))

                    if readded then
                        Assert.That(Directory.Exists(Path.Combine(ordinary, "temporary")), Is.True, "Replay deleted the Library added later at that path.")
                    else
                        Assert.That(Directory.Exists(Path.Combine(ordinary, "temporary")), Is.False, "Sync wrote outside every Library.")

                    Assert.That(after.AppliedCursor, Is.EqualTo(before.AppliedCursor)))
            )
        }

    /// #1081: a copy that wasn't running while two Libraries were added and filled creates both folders and downloads
    /// their files on its next run, and finishes current.
    [<Test>]
    let ``a copy that was away while two Libraries were added catches up`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "added-away"
            use proxy = createdProxy
            let! _ = changeLibraryAsync repositoryId true "Second"
            let! _ = changeLibraryAsync repositoryId true "Third"
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            Directory.CreateDirectory(Path.Combine(copyA, "Third", "nested")) |> ignore

            File.WriteAllText(Path.Combine(copyA, "Second", "second.txt"), "in Second")
            File.WriteAllText(Path.Combine(copyA, "Third", "nested", "third.txt"), "in Third")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let! status = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! latest = catalogAsync repositoryId

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(libraryFile copyB "Second/second.txt", Is.EqualTo(Some "in Second"))
                    Assert.That(libraryFile copyB "Third/nested/third.txt", Is.EqualTo(Some "in Third"))
                    Assert.That(status, Does.Contain("\"State\": \"current\""))

                    Assert.That((Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value.Catalog, Is.EqualTo(latest)))
            )
        }

    /// #1081, PR #1082's captured-save case: a save is captured and its request frozen, an administrator adds another
    /// Library before the request reaches the server, and the accepted response is lost. The save keeps its operation,
    /// the next run resubmits the same request and gets its receipt, and the file lands on the other copy.
    [<Test>]
    let ``a save captured before a Library is added lands after it`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "added-captured"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "captured.txt"), "captured before the addition")

            proxy.BeforeNextSubmit(fun () ->
                task {
                    let! _ = changeLibraryAsync repositoryId true "Second"
                    ()
                })

            proxy.DropNextAcceptedSubmitResponse()
            let! interrupted = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(interrupted.ExitCode, Is.Not.Zero, interrupted.StandardOutput)
            Assert.That(proxy.DroppedAcceptedSubmitCount, Is.EqualTo(1))

            let captured =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local")

            Assert.That(captured.Length, Is.EqualTo(1))

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let finished =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local")

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(
                        finished |> Array.map (fun operation -> operation.OperationId),
                        Is.EqualTo(captured |> Array.map (fun operation -> operation.OperationId))
                    )

                    Assert.That(finished |> Array.forall (fun operation -> operation.Terminal), Is.True)

                    Assert.That(proxy.SubmitRequestCount, Is.EqualTo(2), "The save is submitted once and resubmitted once, under one operation.")
                    Assert.That(Directory.Exists(Path.Combine(copyA, "Second")), Is.True)
                    Assert.That(libraryFile copyB "Library/captured.txt", Is.EqualTo(Some "captured before the addition")))
            )
        }

    /// #1081: when an added Library's folder already has the user's own files on a copy, that copy waits, says which
    /// folder and what to do, and never touches the files. The other copy keeps syncing. Once the folder is empty, the
    /// waiting copy picks the Library up.
    [<Test>]
    let ``an added Library whose folder already has files on a copy waits there and keeps the files`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "added-occupied"
            use proxy = createdProxy

            let mine = Path.Combine(Directory.CreateDirectory(Path.Combine(copyB, "Second")).FullName, "mine.txt")

            File.WriteAllText(mine, "the user's own file")
            let! _ = changeLibraryAsync repositoryId true "Second"
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            File.WriteAllText(Path.Combine(copyA, "Second", "shared.txt"), "shared in Second")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let! waiting = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            let! status = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "status")

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(waiting.ExitCode, Is.Not.Zero)
                    Assert.That(status, Does.Contain("\"LastErrorPath\": \"Second\""))
                    Assert.That(status, Does.Contain("Move the files out of \\u0027Second\\u0027"))
                    Assert.That(File.ReadAllText(mine), Is.EqualTo("the user's own file"))
                    Assert.That(libraryFile copyB "Second/shared.txt", Is.EqualTo(None)))
            )

            File.Delete(mine)
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(libraryFile copyB "Second/shared.txt", Is.EqualTo(Some "shared in Second"))
            Assert.That(libraryFile copyA "Second/mine.txt", Is.EqualTo(None), "The user's own file must never sync.")
        }

    /// #1081: a repository that already has two Libraries can enable sync, and enable creates both folders.
    [<Test>]
    let ``enable works in a repository with two Libraries`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-library-two-{Guid.NewGuid():N}")

            let copy = Directory.CreateDirectory(Path.Combine(root, "A")).FullName

            let! repositoryId = createRepositoryAsync ()
            do! addLibraryAsync repositoryId
            let! _ = changeLibraryAsync repositoryId true "Second"
            use proxy = new AuthenticatedProxy(graceServerBaseAddress, testUserId)
            configureWorkingCopy copy repositoryId proxy.BaseAddress
            let! enabled = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "enable")

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(enabled, Does.Contain("\"Enabled\": true"))
                    Assert.That(Directory.Exists(Path.Combine(copy, "Library")), Is.True)
                    Assert.That(Directory.Exists(Path.Combine(copy, "Second")), Is.True))
            )
        }

    /// Runs one sync command in a copy with an editor's save landing in a Library file just after sync's last check of
    /// it and just before sync replaces, moves aside or deletes it (#1122). The name limits the save to that file.
    let private runWithSaveBeforeDisplaceAsync copy serverUri (text: string) (name: string) =
        runGraceWithEnvironmentAsync
            [
                "GRACE_TESTING", "1"
                Grace.CLI.Command.LibraryFilesystem.SaveBeforeDisplaceVariable, text
                Grace.CLI.Command.LibraryFilesystem.SaveBeforeDisplaceNameVariable, name
            ]
            None
            copy
            serverUri
            (syncCommand "run")

    /// Lists a copy's Library files other than the named ones.
    let private otherLibraryFiles copy (names: string list) =
        Directory.GetFiles(Path.Combine(copy, "Library"))
        |> Array.filter (fun path -> not (names |> List.contains (Path.GetFileName path)))

    /// #1122: A edits a synced file, and B saves its own version at the instant B's sync run replaces the file with A's,
    /// after sync's last check. B ends with A's version at the path and its own save next to it under the conflict-copy
    /// name, and the next runs carry that copy to A.
    [<Test>]
    let ``a save that lands as an incoming edit replaces the file is kept as a conflict copy`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, _, createdProxy = enableCopiesAsync "displace-edit"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "plan.txt"), Path.Combine(copyB, "Library", "plan.txt")
            File.WriteAllText(pathA, "first version")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            File.WriteAllText(pathA, "edited on A")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let! applied = runWithSaveBeforeDisplaceAsync copyB proxy.BaseAddress "saved on B" "plan.txt"
            Assert.That(applied.ExitCode, Is.Zero, applied.StandardOutput + applied.StandardError)
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("edited on A"))
            let kept = otherLibraryFiles copyB [ "plan.txt" ]
            Assert.That(kept.Length, Is.EqualTo(1), "B's save wasn't kept next to the file.")
            Assert.That(File.ReadAllText(kept[0]), Is.EqualTo("saved on B"))

            Assert.That(Path.GetFileName(kept[0]), Does.StartWith("plan.conflict-").And.EndWith(".txt"))

            // The kept copy is an ordinary Library file, so it syncs.
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(File.ReadAllText(Path.Combine(copyA, "Library", Path.GetFileName(kept[0]))), Is.EqualTo("saved on B"))
            Assert.That(File.ReadAllText(pathA), Is.EqualTo("edited on A"))
        }

    /// #1126: the same as above for a file whose repository-relative path is 1,010 bytes, deep in folders. B's save is
    /// kept under a conflict-copy name whose stem is shortened to fit the 1,024-byte Library limit, and the next runs
    /// carry it to A. Then both copies edit the file from the same version, and the server's own conflict copy of B's
    /// later edit fits the limit too and reaches both copies.
    [<Test>]
    let ``a save kept beside a file near the path limit reaches the other copy`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "near-limit"
            use proxy = createdProxy

            // "Library/" and the folders are 900 bytes, and the file name 109, so the file's path is 1,010 bytes.
            let folderRelative =
                "Library/"
                + String.init 892 (fun index -> if index % 201 = 200 then "/" else "p")

            let name = String.replicate 105 "n" + ".txt"
            Assert.That(Text.Encoding.UTF8.GetByteCount(folderRelative + "/" + name), Is.EqualTo(1010))
            let folderOn copy = Path.Combine(copy, folderRelative.Replace('/', Path.DirectorySeparatorChar))
            let pathA, pathB = Path.Combine(folderOn copyA, name), Path.Combine(folderOn copyB, name)

            /// Lists the conflict copies next to the file on one copy, checking that each one's path fits the limit.
            let conflictCopies copy =
                Directory.GetFiles(folderOn copy)
                |> Array.map Path.GetFileName
                |> Array.filter (fun file -> file <> name)
                |> Array.map (fun file ->
                    Assert.That(
                        Text.Encoding.UTF8.GetByteCount(folderRelative + "/" + file),
                        Is.LessThanOrEqualTo(Grace.Shared.Validation.Library.MaximumPathBytes),
                        file
                    )

                    Assert.That(file, Does.StartWith("nnnn").And.Contains(".conflict-").And.EndWith(".txt"))

                    file, File.ReadAllText(Path.Combine(folderOn copy, file)))
                |> Array.sort

            Directory.CreateDirectory(folderOn copyA) |> ignore

            File.WriteAllText(pathA, "first version")

            // Each folder syncs once the folder it's in has, so a few runs bring the whole chain and the file to B.
            let mutable runs = 0

            while runs < 8 && not (File.Exists pathB) do
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
                runs <- runs + 1

            Assert.That(File.ReadAllText(pathB), Is.EqualTo("first version"))

            // A save B keeps as an incoming edit replaces its file.
            File.WriteAllText(pathA, "edited on A")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! applied = runWithSaveBeforeDisplaceAsync copyB proxy.BaseAddress "saved on B" name
            Assert.That(applied.ExitCode, Is.Zero, applied.StandardOutput + applied.StandardError)
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("edited on A"))
            let keptOnB = conflictCopies copyB
            Assert.That(keptOnB |> Array.map snd, Is.EqualTo([| "saved on B" |]), "B's save wasn't kept next to the file.")

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(conflictCopies copyA, Is.EqualTo(keptOnB), "B's kept save didn't reach A.")
            Assert.That(File.ReadAllText(pathA), Is.EqualTo("edited on A"))

            // Both copies edit the file from the same version. A's edit lands first, so the server keeps B's as its own
            // conflict copy.
            File.WriteAllText(pathA, "A again")
            File.WriteAllText(pathB, "B again")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            // The server, not B, made this copy: B's edit came back as a conflict copy placed under a name that fits.
            let edits =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun operation ->
                    operation.Direction = "local"
                    && operation.SourcePath = folderRelative + "/" + name)

            Assert.That(edits.Length, Is.EqualTo(1), "B should have captured exactly its one edit of the file.")
            let receipt = edits[0].Receipt
            Assert.That(receipt.IsSome, Is.True, "B's edit has no receipt.")
            Assert.That(receipt.Value.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy), $"Got {receipt.Value.Outcome} {receipt.Value.ReasonCode}.")
            let serverCopy = receipt.Value.Change.Value.Item.Namespace.Value.Name

            Assert.That(
                Text.Encoding.UTF8.GetByteCount(folderRelative + "/" + serverCopy),
                Is.LessThanOrEqualTo(Grace.Shared.Validation.Library.MaximumPathBytes)
            )

            Assert.That(serverCopy, Is.EqualTo(Grace.Shared.Validation.Library.conflictName folderRelative name edits[0].OperationId 0))

            let copies = [| copyA; copyB |]
            let mutable index = 0

            while index < copies.Length do
                let copy = copies[index]
                let kept = conflictCopies copy

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(File.ReadAllText(Path.Combine(folderOn copy, name)), Is.EqualTo("A again"), copy)
                        Assert.That(kept |> Array.map snd |> Array.sort, Is.EqualTo([| "B again"; "saved on B" |]), copy)
                        Assert.That(kept, Is.EqualTo(conflictCopies copyA), copy)
                        Assert.That(File.ReadAllText(Path.Combine(folderOn copy, serverCopy)), Is.EqualTo("B again"), copy))
                )

                let! status = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "status")
                Assert.That(status, Does.Contain("\"PendingOperationCount\": 0"), status)
                index <- index + 1
        }

    /// #1126: when the folder a file sits in leaves no room for any conflict-copy name under the 1,024-byte Library limit,
    /// a save B keeps as an incoming edit replaces the file stays on B where sync put it. The same run submits it, the
    /// server refuses it as too long, and 'grace library sync status' reports that refusal with the copy's path. A never
    /// gets it. The command output is written to the test log as the transcript.
    [<Test>]
    let ``a save kept where its folder leaves no room stays on that copy and status reports it`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "no-room"
            use proxy = createdProxy

            // "Library/" and the folders are 1,001 bytes, so a.txt fits at 1,007 and no conflict-copy name does.
            let folderRelative =
                "Library/"
                + String.init 993 (fun index -> if index % 201 = 200 then "/" else "p")

            let name = "a.txt"
            let folderOn copy = Path.Combine(copy, folderRelative.Replace('/', Path.DirectorySeparatorChar))
            let pathA, pathB = Path.Combine(folderOn copyA, name), Path.Combine(folderOn copyB, name)

            Directory.CreateDirectory(folderOn copyA) |> ignore

            File.WriteAllText(pathA, "first version")
            let mutable runs = 0

            while runs < 8 && not (File.Exists pathB) do
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
                runs <- runs + 1

            Assert.That(File.ReadAllText(pathB), Is.EqualTo("first version"))
            File.WriteAllText(pathA, "edited on A")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            // The run that applies A's edit keeps B's save, then, in the same run, captures that copy and submits it, and
            // the server refuses it as too long. So this run is the refusal step and fails with that refusal.
            let! refused = runWithSaveBeforeDisplaceAsync copyB proxy.BaseAddress "saved on B" name
            let refusedOutput = refused.StandardOutput + refused.StandardError
            Console.WriteLine($"> grace library sync run (B){Environment.NewLine}{refusedOutput}")
            Assert.That(refused.ExitCode, Is.Not.Zero, refusedOutput)
            Assert.That(refusedOutput, Does.Contain("pathTooLong"), refusedOutput)
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("edited on A"))

            let kept =
                Directory.GetFiles(folderOn copyB)
                |> Array.map Path.GetFileName
                |> Array.filter (fun file -> file <> name)

            Assert.That(kept.Length, Is.EqualTo(1), "B's save wasn't kept next to the file.")
            let keptRelative = folderRelative + "/" + kept[0]
            Assert.That(Text.Encoding.UTF8.GetByteCount keptRelative, Is.GreaterThan(Grace.Shared.Validation.Library.MaximumPathBytes))

            let! status = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "status")
            Console.WriteLine($"> grace library sync status (B){Environment.NewLine}{status}")

            let failure = (Grace.CLI.LibraryLocalState.readHealth (localDb copyB) repositoryId).LastFailure

            Assert.That(failure.IsSome, Is.True, status)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(status, Does.Contain("pathTooLong"), status)
                    Assert.That(failure.Value.Message, Does.Contain("pathTooLong"))
                    Assert.That(failure.Value.Path, Is.EqualTo(Some keptRelative))
                    Assert.That(File.ReadAllText(Path.Combine(folderOn copyB, kept[0])), Is.EqualTo("saved on B")))
            )

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            Assert.That(Directory.GetFiles(folderOn copyA) |> Array.map Path.GetFileName, Is.EqualTo([| name |]), "A got a copy the server never placed.")
        }

    /// #1122: A deletes a synced file, and B saves it at the instant B's sync run deletes it, after sync's last check.
    /// B's save stays at its path, and sync stops with the existing message instead of deleting it. #1143: the next run
    /// captures the save as an edit, the edit wins over the delete, and A gets the file back.
    [<Test>]
    let ``a save that lands as an incoming delete removes the file is put back`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "displace-delete"
            use proxy = createdProxy
            let pathB = Path.Combine(copyB, "Library", "plan.txt")
            File.WriteAllText(Path.Combine(copyA, "Library", "plan.txt"), "first version")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            let! _ = changeNamespaceAsync repositoryId original true

            let! stopped = runWithSaveBeforeDisplaceAsync copyB proxy.BaseAddress "saved on B" "plan.txt"
            Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput + stopped.StandardError)
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("saved on B"))
            Assert.That(otherLibraryFiles copyB [ "plan.txt" ], Is.Empty)
            let! status = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "status")
            Assert.That(status, Does.Contain("would remove locally changed bytes"))

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            for copy in [ copyA; copyB ] do
                requireRestored copy repositoryId original.ItemId "plan.txt" "saved on B"
        }

    /// #1122: A renames a synced file, and B saves the old path at the instant B's sync run removes it, after sync's last
    /// check. The renamed file arrives, and B's save stays at the old path.
    [<Test>]
    let ``a save to a renamed file's old path that lands as sync removes it is put back`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "displace-rename"
            use proxy = createdProxy
            let pathB = Path.Combine(copyB, "Library", "source.txt")
            File.WriteAllText(Path.Combine(copyA, "Library", "source.txt"), "first version")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            let! _ = changeNamespaceAsync repositoryId original false

            let! stopped = runWithSaveBeforeDisplaceAsync copyB proxy.BaseAddress "saved on B" "source.txt"
            Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput + stopped.StandardError)
            Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", "renamed.txt")), Is.EqualTo("first version"))
            Assert.That(File.ReadAllText(pathB), Is.EqualTo("saved on B"))
            Assert.That(otherLibraryFiles copyB [ "source.txt"; "renamed.txt" ], Is.Empty)
        }

    /// Orders a copy's Library files, as Library-relative path and text, the same way for every copy.
    let private sortContents (contents: (string * string) array) =
        contents
        |> Array.sortWith (fun (left, _) (right, _) -> String.CompareOrdinal(left, right))

    /// Lists every file under a copy's Library folder as its Library-relative path and text.
    let private libraryContents copy =
        let library = Path.Combine(copy, "Library")

        Directory.GetFiles(library, "*", SearchOption.AllDirectories)
        |> Array.map (fun path -> Path.GetRelativePath(library, path).Replace('\\', '/'), File.ReadAllText path)
        |> sortContents

    /// Requires every copy to hold exactly these Library files, with no extra folder, and to be current with nothing
    /// pending.
    let private requireConvergedAsync serverUri (copies: string array) (expected: (string * string) array) (folders: string array) =
        task {
            let mutable index = 0

            while index < copies.Length do
                let copy = copies[index]
                let library = Path.Combine(copy, "Library")

                let actualFolders =
                    Directory.GetDirectories(library, "*", SearchOption.AllDirectories)
                    |> Array.map (fun path -> Path.GetRelativePath(library, path).Replace('\\', '/'))
                    |> Array.sort

                Assert.That(libraryContents copy, Is.EqualTo<(string * string) array>(sortContents expected), copy)
                Assert.That(actualFolders, Is.EqualTo<string array>(Array.sort folders), copy)
                let! status = requireGraceSuccessAsync copy serverUri (syncCommand "status")
                Assert.That(status, Does.Contain("\"State\": \"current\""), status)
                Assert.That(status, Does.Contain("\"PendingOperationCount\": 0"), status)
                index <- index + 1
        }

    /// Returns the operation of a copy's own create at one repository-relative Library path.
    let private localCreateId copy repositoryId (path: string) =
        let create =
            Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
            |> Array.find (fun operation -> operation.Direction = "local" && operation.SourcePath = path)

        create.OperationId

    /// Names the conflict copy a create's own operation gives a taken name. Every name here is short, so the folder it's
    /// in doesn't change it.
    let private conflictCopyName name operationId = Grace.Shared.Validation.Library.conflictName "Library" name operationId 0

    /// Creates a file over HTTP, as another copy would, and returns its accepted item.
    let private createFileOverHttpAsync (repositoryId: Guid) name (text: string) =
        task {
            let operation = Guid.NewGuid()
            let! prepared = LibraryHttp.prepare (repositoryId.ToString("D")) operation (Text.Encoding.UTF8.GetBytes text)
            let create = Parameters.Library.SubmitLibraryChangeParameters()
            create.OwnerId <- ownerId
            create.OrganizationId <- organizationId
            create.RepositoryId <- repositoryId.ToString("D")
            create.OperationId <- operation
            create.ChangeKind <- ChangeKind.CreateFile
            create.ItemKind <- ItemKind.File
            create.UploadSessionId <- Nullable prepared.UploadSessionId
            create.DestinationParent <- Some { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }
            create.DestinationName <- name
            create.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent create)
            let! receipt = requireReturnValueAsync<LibraryOperationReceiptDto> response
            Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize receipt)
            return receipt.Change.Value.Item
        }

    /// #1127: A and B create notes.txt before either syncs, and every run succeeds. With different bytes, both copies
    /// end with A's version at the name and B's beside it, under the conflict-copy name of B's create. With the same
    /// bytes, both copies end with one file and one item.
    [<TestCase(false); TestCase(true)>]
    let ``two copies that create the same file name both keep their version`` identical =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync (if identical then "same-name-same" else "same-name-different")
            use proxy = createdProxy
            let textA = "created on A"
            let textB = if identical then textA else "created on B"
            File.WriteAllText(Path.Combine(copyA, "Library", "notes.txt"), textA)
            File.WriteAllText(Path.Combine(copyB, "Library", "notes.txt"), textB)
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let createB = localCreateId copyB repositoryId "Library/notes.txt"

            let expected =
                if identical then
                    [| "notes.txt", textA |]
                else
                    [| "notes.txt", textA; conflictCopyName "notes.txt" createB, textB |]

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] expected [||]

            if identical then
                let liveItems copy =
                    Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                    |> Array.filter (fun item -> item.Tombstone.IsNone)
                    |> Array.map (fun item -> item.ItemId)

                Assert.That(liveItems copyA, Has.Length.EqualTo(1))
                Assert.That(liveItems copyB, Is.EqualTo<Guid array>(liveItems copyA))
        }

    /// #1127: A's create of the same name lands after B has frozen its own create and just before B's request reaches
    /// the server. B still keeps both versions, exactly as if A had synced first.
    [<Test>]
    let ``a same-name create that lands while the other copy submits keeps both versions`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "same-name-race"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "notes.txt"), "created on A")
            File.WriteAllText(Path.Combine(copyB, "Library", "notes.txt"), "created on B")

            proxy.BeforeNextSubmit(fun () ->
                task {
                    let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                    ()
                }
                :> Task)

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let createB = localCreateId copyB repositoryId "Library/notes.txt"

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB |]
                    [|
                        "notes.txt", "created on A"
                        conflictCopyName "notes.txt" createB, "created on B"
                    |]
                    [||]
        }

    /// #1127: B's create fails to reach the server once, and meanwhile another copy takes the name and gives it up. The
    /// name is free again, so B's create lands there.
    [<Test>]
    let ``a create waiting to submit takes a name that was used and freed meanwhile`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "same-name-freed"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyB, "Library", "notes.txt"), "created on B")
            let freed = ref None

            proxy.BeforeNextSubmit(fun () ->
                task {
                    let! held = createFileOverHttpAsync repositoryId "notes.txt" "held briefly elsewhere"
                    let! deleted = changeNamespaceAsync repositoryId held true
                    freed.Value <- Some deleted
                    return raise (InvalidOperationException("Injected submit failure."))
                }
                :> Task)

            let! failed = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(failed.ExitCode, Is.Not.Zero, failed.StandardOutput + failed.StandardError)

            // The name really was taken and given up while B's create waited.
            Assert.That(
                freed.Value |> Option.exists (fun deleted -> deleted.Item.Tombstone.IsSome),
                Is.True,
                "The other copy's create and delete didn't commit."
            )

            let createB = localCreateId copyB repositoryId "Library/notes.txt"
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "notes.txt", "created on B" |] [||]

            // The file at the name is B's own frozen create, not a new one.
            let liveAtName copy =
                Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                |> Array.filter (fun item -> item.Tombstone.IsNone)
                |> Array.map (fun item -> item.ItemId)

            let createdByB = Grace.Actors.LibraryDecision.deterministicGuid repositoryId createB "item"
            Assert.That(liveAtName copyA, Is.EqualTo<Guid array>([| createdByB |]))
            Assert.That(liveAtName copyB, Is.EqualTo<Guid array>([| createdByB |]))
        }

    /// #1127: A and B both create Photos. A adds a.txt, B adds b.txt, and both add cover.txt with different bytes. Every
    /// copy ends with one Photos folder holding all of them and one conflict copy of cover.txt.
    [<Test>]
    let ``two copies that create the same folder end with one folder holding both sets of files`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "same-name-folder"
            use proxy = createdProxy
            let photosA, photosB = Path.Combine(copyA, "Library", "Photos"), Path.Combine(copyB, "Library", "Photos")
            Directory.CreateDirectory(photosA) |> ignore
            Directory.CreateDirectory(photosB) |> ignore
            File.WriteAllText(Path.Combine(photosA, "a.txt"), "only on A")
            File.WriteAllText(Path.Combine(photosA, "cover.txt"), "cover from A")
            File.WriteAllText(Path.Combine(photosB, "b.txt"), "only on B")
            File.WriteAllText(Path.Combine(photosB, "cover.txt"), "cover from B")

            // A copy captures a folder's files once the folder has synced, so each copy needs two runs.
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let coverB = localCreateId copyB repositoryId "Library/Photos/cover.txt"

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB |]
                    [|
                        "Photos/a.txt", "only on A"
                        "Photos/b.txt", "only on B"
                        "Photos/cover.txt", "cover from A"
                        "Photos/" + conflictCopyName "cover.txt" coverB, "cover from B"
                    |]
                    [| "Photos" |]
        }

    /// #1148, file first: A creates the file Photos, and B creates the folder Photos holding a.txt, before either syncs.
    /// Runs on A, B, A all succeed. Both copies end with A's file at Photos and B's folder, with a.txt, under the
    /// conflict-copy name of B's create.
    [<Test>]
    let ``a file and a folder created with the same name on two copies both survive`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "file-first-folder"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "Photos"), "file from A")
            let photosB = Path.Combine(copyB, "Library", "Photos")
            Directory.CreateDirectory(photosB) |> ignore
            File.WriteAllText(Path.Combine(photosB, "a.txt"), "a.txt from B")

            // The issue's own sequence (#1148, File first), kept on purpose with no extra run. If hosted CI shows B needs
            // another pass to bring a.txt along, that's a finding against the clause, not something to add here.
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            // B's folder create, the one local folder create whose receipt is a conflict copy of A's file. Its
            // SourcePath follows the move, so it's found by its receipt, not by the path it was created at.
            let fileA =
                Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                |> Array.filter (fun item ->
                    item.Tombstone.IsNone
                    && item.Namespace |> Option.exists (fun ns -> ns.Name = "Photos"))

            Assert.That(fileA, Has.Length.EqualTo(1), "A holds one live item named Photos.")

            let createB =
                let creates =
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                    |> Array.filter (fun operation ->
                        operation.Direction = "local"
                        && operation.Kind = Grace.Types.Common.ItemKind.Directory
                        && operation.Accepted
                           |> Option.exists (fun change ->
                               change.OperationId = operation.OperationId
                               && change.Conflict
                                  |> Option.exists (fun conflict -> conflict.OriginalItemId = fileA[0].ItemId)))

                if creates.Length <> 1 then
                    Assert.Fail($"Expected exactly one folder create on B kept as a conflict copy of A's Photos; found {creates.Length}.")

                creates[0].OperationId

            let copy = conflictCopyName "Photos" createB

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "Photos", "file from A"; copy + "/a.txt", "a.txt from B" |] [| copy |]

            // The exact bytes each copy wrote: File.WriteAllText without an encoding writes UTF-8 with no BOM. Comparing
            // whole byte arrays fails a BOM or another encoding that decodes to the same text.
            let written (text: string) = Text.UTF8Encoding(false).GetBytes(text)

            for library in [ Path.Combine(copyA, "Library"); Path.Combine(copyB, "Library") ] do
                Assert.That(File.ReadAllBytes(Path.Combine(library, "Photos")), Is.EqualTo(written "file from A"), library)
                Assert.That(File.ReadAllBytes(Path.Combine(library, copy, "a.txt")), Is.EqualTo(written "a.txt from B"), library)
        }

    /// #1148: a copy's one live item with this name in the Library folder.
    let private liveItemNamed copy repositoryId (name: string) =
        let items =
            Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
            |> Array.filter (fun item ->
                item.Tombstone.IsNone
                && item.Namespace |> Option.exists (fun ns -> ns.Name = name))

        Assert.That(items, Has.Length.EqualTo(1), $"{copy} holds one live item named {name}.")
        items[0]

    /// One run on each copy carries the readable edits. Releasing the lock is the only change before the retry.
    [<Test>]
    let ``a locked Library edit waits while other edits reach the second copy`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "locked-edit"
            use proxy = createdProxy
            let sync copy = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "run")
            let path name = Path.Combine(copyA, "Library", name)

            let initial = [| "a.txt", "first"; "b.txt", "accepted"; "c.txt", "third" |]

            let changed = [| "a.txt", "one"; "b.txt", "held edit"; "c.txt", "three" |]

            for name, text in initial do
                File.WriteAllText(path name, text)

            let! _ = sync copyA
            let! _ = sync copyB
            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] initial [||]
            let accepted = liveItemNamed copyB repositoryId "b.txt"

            for name, text in changed do
                File.WriteAllText(path name, text)

            do!
                task {
                    use held = File.Open(path "b.txt", FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    let failure = Assert.Throws<IOException>(Action(fun () -> File.ReadAllBytes(path "b.txt") |> ignore))
                    Assert.That(failure.HResult, Is.EqualTo(0x80070020))
                    Console.WriteLine($"Exclusive lock refused a second read of Library/b.txt (HRESULT {failure.HResult:X8}).")
                    let! partial = sync copyA
                    Assert.That(partial, Does.Contain("Library/b.txt"))
                    Assert.That(partial, Does.Contain("locked"))
                    Assert.That(partial, Does.Contain("\"State\": \"catchingUp\""))
                    let! _ = sync copyB

                    let expected = [| "a.txt", "one"; "b.txt", "accepted"; "c.txt", "three" |]

                    Assert.That(libraryContents copyB, Is.EqualTo<(string * string) array>(expected))
                    Assert.That(liveItemNamed copyB repositoryId "b.txt", Is.EqualTo(accepted))
                }

            Assert.That(libraryContents copyA, Is.EqualTo<(string * string) array>(changed))
            let! retry = sync copyA
            Assert.That(retry, Does.Not.Contain("locked"))
            let! _ = sync copyB
            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] changed [||]

            for copy in [| copyA; copyB |] do
                Assert.That((liveItemNamed copy repositoryId "b.txt").ItemId, Is.EqualTo(accepted.ItemId))

                Assert.That((Grace.CLI.LibraryLocalState.readHealth (localDb copy) repositoryId).LastFailure, Is.EqualTo(None))
        }

    /// #1148: the one local create of this kind on a copy whose receipt is a conflict copy of the given item. Its
    /// SourcePath follows the move, so it's found by its receipt, not by the path it was created at.
    let private conflictCopyCreate copy repositoryId (kind: Grace.Types.Common.ItemKind) (originalItemId: Guid) =
        let creates =
            Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
            |> Array.filter (fun operation ->
                operation.Direction = "local"
                && operation.Kind = kind
                && operation.Accepted
                   |> Option.exists (fun change ->
                       change.OperationId = operation.OperationId
                       && change.Conflict
                          |> Option.exists (fun conflict -> conflict.OriginalItemId = originalItemId)))

        if creates.Length <> 1 then
            Assert.Fail($"Expected exactly one {kind} create on {copy} kept as a conflict copy of {originalItemId}; found {creates.Length}.")

        creates[0]

    /// #1148, folder first: A creates the folder Photos holding a.txt, and B creates the file Photos, before either syncs.
    /// Runs on A, B, A all succeed. Both copies end with A's folder at Photos and B's file under the conflict-copy name of
    /// B's create. On main, B stops at apply: the incoming folder create meets B's own file at Photos.
    [<Test>]
    let ``a folder accepted first and a file created with its name on another copy both survive`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "folder-first-file"
            use proxy = createdProxy
            let photosA = Path.Combine(copyA, "Library", "Photos")
            Directory.CreateDirectory(photosA) |> ignore
            File.WriteAllText(Path.Combine(photosA, "a.txt"), "a.txt from A")
            File.WriteAllText(Path.Combine(copyB, "Library", "Photos"), "file from B")

            // The issue's own sequence (#1148, Folder first), as for File first.
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let folderA = liveItemNamed copyA repositoryId "Photos"
            Assert.That(folderA.ItemKind, Is.EqualTo(ItemKind.Directory))
            let createB = conflictCopyCreate copyB repositoryId Grace.Types.Common.ItemKind.File folderA.ItemId
            let copy = conflictCopyName "Photos" createB.OperationId

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "Photos/a.txt", "a.txt from A"; copy, "file from B" |] [| "Photos" |]
        }

    /// #1148, files saved inside meanwhile: as File first, and B saves b.txt into its Photos folder after its folder
    /// create came back as a conflict copy and before sync moves the folder to that name. b.txt ends up in the
    /// conflict-copy folder on both copies, with a.txt.
    [<Test>]
    let ``a file saved into a folder before it moves to its conflict copy moves with it`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "file-first-save-during-move"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "Photos"), "file from A")
            let photosB = Path.Combine(copyB, "Library", "Photos")
            Directory.CreateDirectory(photosB) |> ignore
            File.WriteAllText(Path.Combine(photosB, "a.txt"), "a.txt from B")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let fileA = liveItemNamed copyA repositoryId "Photos"

            // B's run submits before it pulls. At its first pull, B's folder create is accepted as a conflict copy and the
            // folder is still at Photos, so the save lands in the window the issue names.
            let beforeMove = ref None

            proxy.BeforeNextChangesGet(fun () ->
                let accepted =
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                    |> Array.exists (fun operation ->
                        operation.Direction = "local"
                        && operation.Kind = Grace.Types.Common.ItemKind.Directory
                        && operation.Accepted
                           |> Option.exists (fun change ->
                               change.Conflict
                               |> Option.exists (fun conflict -> conflict.OriginalItemId = fileA.ItemId)))

                beforeMove.Value <- Some(accepted, Directory.Exists(photosB))
                File.WriteAllText(Path.Combine(photosB, "b.txt"), "b.txt from B"))

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            match beforeMove.Value with
            | Some(accepted, folderInPlace) ->
                Assert.That(accepted, Is.True, "B's folder create wasn't accepted as a conflict copy before the save.")
                Assert.That(folderInPlace, Is.True, "B's folder had already moved before the save.")
            | None -> Assert.Fail("B didn't pull.")

            let createB = conflictCopyCreate copyB repositoryId Grace.Types.Common.ItemKind.Directory fileA.ItemId
            let copy = conflictCopyName "Photos" createB.OperationId

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB |]
                    [|
                        "Photos", "file from A"
                        copy + "/a.txt", "a.txt from B"
                        copy + "/b.txt", "b.txt from B"
                    |]
                    [| copy |]
        }

    /// #1148, a folder replaces a file someone is editing (review of PR #1150): A deletes notes.txt and creates the folder
    /// notes.txt at the freed name, while B edits the file. The server brings B's edit back under the conflict-copy name
    /// of B's save. Runs on B and A succeed, and both copies end with the folder notes.txt and B's bytes beside it. On
    /// main, the server rejects B's edit with itemTombstoned and B stops on every run.
    [<Test>]
    let ``a folder that replaces a file another copy edits keeps the edit beside it`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "folder-replaces-edited-file"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "notes.txt"), Path.Combine(copyB, "Library", "notes.txt")
            File.WriteAllText(pathA, "original notes")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let original = liveItemNamed copyB repositoryId "notes.txt"

            // A deletes the file, then creates a folder at the freed name. Sync captures no local delete, so the delete
            // reaches the server over HTTP, as in #1143's tests, and A's run applies it.
            let! _ = changeNamespaceAsync repositoryId original true
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(File.Exists(pathA), Is.False, "A didn't apply the delete.")
            Directory.CreateDirectory(pathA) |> ignore
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            Assert.That((liveItemNamed copyA repositoryId "notes.txt").ItemKind, Is.EqualTo(ItemKind.Directory))

            File.WriteAllText(pathB, "edited on B")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let save =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.find (fun operation ->
                    operation.Direction = "local"
                    && (operation.MaterializedBase
                        |> Option.exists (fun item -> item.ItemId = original.ItemId)))

            Assert.That(save.Receipt.Value.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy))
            let copy = conflictCopyName "notes.txt" save.OperationId

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| copy, "edited on B" |] [| "notes.txt" |]

            for library in [ Path.Combine(copyA, "Library"); Path.Combine(copyB, "Library") ] do
                Assert.That(File.ReadAllBytes(Path.Combine(library, copy)), Is.EqualTo(Text.UTF8Encoding(false).GetBytes("edited on B")), library)
        }

    /// #1148, review of ace74f72: as above, and B's run stops after A's delete applied and B moved its edit to the
    /// conflict-copy name and recorded the move, before A's folder is published there (a SQLite trigger fails the
    /// folder's preparation). An editor then saves notes.txt again on B. That save is captured as its own edit and kept
    /// under its own receipt's name, not taken for the moved edit, and both copies end with the folder notes.txt and both
    /// of B's versions.
    [<Test>]
    let ``a save at a replaced file's name after its edit moved away is kept too`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "folder-replaces-edited-file-saved-again"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "notes.txt"), Path.Combine(copyB, "Library", "notes.txt")
            File.WriteAllText(pathA, "original notes")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let original = liveItemNamed copyB repositoryId "notes.txt"
            // As above: the delete reaches the server over HTTP, A applies it, then A creates the folder.
            let! _ = changeNamespaceAsync repositoryId original true
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(File.Exists(pathA), Is.False, "A didn't apply the delete.")
            Directory.CreateDirectory(pathA) |> ignore
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let folder = liveItemNamed copyA repositoryId "notes.txt"
            Assert.That(folder.ItemKind, Is.EqualTo(ItemKind.Directory))

            File.WriteAllText(pathB, "edited on B")

            // Only the stored row of A's folder arriving carries its item id; its preparation comes after the move's
            // record and before the folder is made.
            localSql
                copyB
                $"CREATE TRIGGER fail_folder_preparation BEFORE UPDATE OF operation_json ON library_operations WHEN OLD.direction = 'remote' AND instr(OLD.operation_json, '{folder.ItemId}') > 0 BEGIN SELECT RAISE(ABORT,'folder preparation interrupted'); END;"
            |> ignore

            let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")

            Assert.That(interrupted.ExitCode, Is.Not.Zero, interrupted.StandardOutput + interrupted.StandardError)

            let edit =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.find (fun operation ->
                    operation.Direction = "local"
                    && (operation.MaterializedBase
                        |> Option.exists (fun item -> item.ItemId = original.ItemId)))

            let copy = conflictCopyName "notes.txt" edit.OperationId
            let movedTo: string = edit.SourcePath

            // The edit moved and its move is recorded; A's folder isn't made yet, so nothing is at notes.txt.
            Assert.That(movedTo, Is.EqualTo("Library/" + copy))
            Assert.That(Path.Exists(pathB), Is.False, "B's edit or A's folder is at notes.txt.")
            Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", copy)), Is.EqualTo("edited on B"))

            localSql copyB "DROP TRIGGER fail_folder_preparation;" |> ignore

            File.WriteAllText(pathB, "saved again on B")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let again =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun operation ->
                    operation.Direction = "local"
                    && operation.OperationId <> edit.OperationId
                    && operation.Kind = Grace.Types.Common.ItemKind.File)

            Assert.That(again, Has.Length.EqualTo(1), "The second save wasn't captured as its own operation.")

            // The second save is its own edit, not chained on the moved one.
            Assert.That(again[0].PredecessorId, Is.EqualTo(None))
            Assert.That(again[0].Accepted.IsSome, Is.True)

            let keptAs = again[0].Accepted.Value.Item.Namespace.Value.Name

            Assert.That(keptAs, Is.Not.EqualTo("notes.txt"))

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| copy, "edited on B"; keptAs, "saved again on B" |] [| "notes.txt" |]
        }

    /// #1148, crash during the local move: as File first, and B's run stops after it moves its folder to the conflict-copy
    /// name and before it records the move. A SQLite trigger fails the transaction that records it, which leaves the
    /// local state a crash there leaves. B's next run records the move and finishes, and both copies end as File first
    /// does, with nothing lost.
    [<Test>]
    let ``a crash between a conflict-copy move and its record leaves the same final state`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "file-first-move-crash"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "Photos"), "file from A")
            let photosB = Path.Combine(copyB, "Library", "Photos")
            Directory.CreateDirectory(photosB) |> ignore
            File.WriteAllText(Path.Combine(photosB, "a.txt"), "a.txt from B")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let fileA = liveItemNamed copyA repositoryId "Photos"

            // Only the record of the move rewrites a SourcePath to the conflict-copy path.
            localSql
                copyB
                "CREATE TRIGGER fail_conflict_copy_record BEFORE UPDATE OF operation_json ON library_operations WHEN instr(NEW.operation_json, 'Library/Photos.conflict-') > 0 AND instr(OLD.operation_json, 'Library/Photos.conflict-') = 0 BEGIN SELECT RAISE(ABORT,'conflict-copy record interrupted'); END;"
            |> ignore

            let! interrupted = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")

            Assert.That(interrupted.ExitCode, Is.Not.Zero, interrupted.StandardOutput + interrupted.StandardError)

            // The folder moved, with a.txt, and the move isn't recorded: the create's SourcePath is still Photos.
            let createB = conflictCopyCreate copyB repositoryId Grace.Types.Common.ItemKind.Directory fileA.ItemId
            let copy = conflictCopyName "Photos" createB.OperationId
            let unrecorded: string = createB.SourcePath
            Assert.That(unrecorded, Is.EqualTo("Library/Photos"))
            Assert.That(Path.Exists(photosB), Is.False, "B's folder is still at Photos.")
            Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", copy, "a.txt")), Is.EqualTo("a.txt from B"))

            localSql copyB "DROP TRIGGER fail_conflict_copy_record;" |> ignore

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let recorded: string = (conflictCopyCreate copyB repositoryId Grace.Types.Common.ItemKind.Directory fileA.ItemId).SourcePath

            Assert.That(recorded, Is.EqualTo("Library/" + copy))

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "Photos", "file from A"; copy + "/a.txt", "a.txt from B" |] [| copy |]
        }

    /// #1127, and the case PR #1123 couldn't verify: A edits plan.txt, and B and C each keep a late save as sync replaces
    /// it (#1122). Both kept files get the same conflict-copy name, from A's edit. The second to sync keeps both again,
    /// under its own create's conflict-copy name, and all three copies end with all four versions.
    [<Test>]
    let ``two copies that keep a late save for the same incoming edit both keep it`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "same-name-late-saves"
            use proxy = createdProxy
            let copyC = Path.Combine(Path.GetDirectoryName(copyB), "C")
            Directory.CreateDirectory(copyC) |> ignore
            configureWorkingCopy copyC repositoryId proxy.BaseAddress
            let! _ = requireGraceSuccessAsync copyC proxy.BaseAddress (syncCommand "enable")
            File.WriteAllText(Path.Combine(copyA, "Library", "plan.txt"), "first version")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyC proxy.BaseAddress (syncCommand "run")
            File.WriteAllText(Path.Combine(copyA, "Library", "plan.txt"), "edited on A")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let! savedB = runWithSaveBeforeDisplaceAsync copyB proxy.BaseAddress "saved on B" "plan.txt"
            Assert.That(savedB.ExitCode, Is.Zero, savedB.StandardOutput + savedB.StandardError)

            let keptB = Path.GetFileName((otherLibraryFiles copyB [ "plan.txt" ] |> Array.exactlyOne))

            // C keeps its save under the same name, because both are named from A's edit, so C's create of it meets B's.
            let! savedC = runWithSaveBeforeDisplaceAsync copyC proxy.BaseAddress "saved on C" "plan.txt"
            Assert.That(savedC.ExitCode, Is.Zero, savedC.StandardOutput + savedC.StandardError)

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyC proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let createC = localCreateId copyC repositoryId ("Library/" + keptB)

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB; copyC |]
                    [|
                        "plan.txt", "edited on A"
                        keptB, "saved on B"
                        conflictCopyName keptB createC, "saved on C"
                    |]
                    [||]
        }

    /// #1127: the proxy loses the receipt for B's conflict copy. B's next run resubmits the same request, gets the same
    /// receipt, and every copy ends with exactly one conflict copy.
    [<Test>]
    let ``a lost conflict-copy receipt leaves exactly one conflict copy`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "same-name-lost-receipt"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "notes.txt"), "created on A")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            File.WriteAllText(Path.Combine(copyB, "Library", "notes.txt"), "created on B")
            proxy.DropNextAcceptedSubmitResponse()
            let! lost = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(lost.ExitCode, Is.Not.Zero, lost.StandardOutput + lost.StandardError)
            Assert.That(proxy.DroppedAcceptedSubmitCount, Is.EqualTo(1))
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let createB = localCreateId copyB repositoryId "Library/notes.txt"

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB |]
                    [|
                        "notes.txt", "created on A"
                        conflictCopyName "notes.txt" createB, "created on B"
                    |]
                    [||]
        }

    /// Reads a copy's own saved files, oldest first.
    let private localSaves copy repositoryId =
        Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
        |> Array.filter (fun operation -> operation.Direction = "local" && operation.SourceObject.IsSome)

    /// Reads the request a copy froze for one of its own operations.
    let private frozenRequest (operation: Grace.CLI.LibraryLocalState.PendingOperation) =
        deserialize<Parameters.Library.SubmitLibraryChangeParameters> operation.RequestJson.Value

    /// Requires a copy to have applied these accepted changes, in this order.
    let private requireAppliedInOrder copy repositoryId (operationIds: Guid array) =
        let applied =
            Grace.CLI.LibraryLocalState.readOperations (localDb copy) repositoryId
            |> Array.filter (fun operation -> operation.Terminal && operationIds |> Array.contains operation.OperationId)
            |> Array.map (fun operation -> operation.OperationId)

        Assert.That(applied, Is.EqualTo<Guid array>(operationIds), copy)

    /// #1146: B saves notes.txt again while its first save uploads, so capture records both before the first applies.
    /// Every run exits 0. Both copies end with notes.txt holding the second save and no conflict copy, and the journal
    /// has both saves as accepted edits of the item, the second made on the first. On main, the second save becomes
    /// notes.conflict-<second op>.txt.
    [<Test>]
    let ``two saves of one file before it syncs land in order`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "two-saves"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "notes.txt"), Path.Combine(copyB, "Library", "notes.txt")
            File.WriteAllText(pathA, "original")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            File.WriteAllText(pathB, "first save")
            proxy.AfterNextManifestUpload(fun () -> File.WriteAllText(pathB, "second save"))
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "notes.txt", "second save" |] [||]

            let saves = localSaves copyB repositoryId
            Assert.That(saves.Length, Is.EqualTo(2))

            for save in saves do
                Assert.That(save.Receipt.Value.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                Assert.That(save.Accepted.Value.Item.ItemId, Is.EqualTo(original.ItemId))
                Assert.That((frozenRequest save).ChangeKind, Is.EqualTo(ChangeKind.UpdateContent))

            Assert.That(
                (frozenRequest saves[1]).ContentPrecondition.Value.ExpectedContentRevision,
                Is.EqualTo(saves[0].Accepted.Value.Item.ContentRevision.Value)
            )

            requireAppliedInOrder copyA repositoryId [| saves[0].OperationId; saves[1].OperationId |]
        }

    /// #1146: A edits notes.txt and syncs. B then saves twice without pulling. B's first save becomes
    /// notes.conflict-<first op>.txt, and the second save edits that conflict copy. Both copies end with notes.txt
    /// holding A's bytes and exactly one conflict copy holding B's second save. On main, there are two conflict copies.
    [<Test>]
    let ``two saves made after another copy's edit edit one conflict copy`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "two-saves-conflict"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "notes.txt"), Path.Combine(copyB, "Library", "notes.txt")
            File.WriteAllText(pathA, "original")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            File.WriteAllText(pathA, "edited on A")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            File.WriteAllText(pathB, "first save")
            proxy.AfterNextManifestUpload(fun () -> File.WriteAllText(pathB, "second save"))
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let saves = localSaves copyB repositoryId
            Assert.That(saves.Length, Is.EqualTo(2))
            Assert.That(saves[0].Receipt.Value.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy))
            Assert.That(saves[1].Receipt.Value.Outcome, Is.EqualTo(OutcomeKind.Accepted))
            Assert.That(saves[1].Accepted.Value.Item.ItemId, Is.EqualTo(saves[0].Accepted.Value.Item.ItemId))

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB |]
                    [|
                        "notes.txt", "edited on A"
                        conflictCopyName "notes.txt" saves[0].OperationId, "second save"
                    |]
                    [||]
        }

    /// #1146: B creates new.txt and saves it again before the create applies. The second save already chains on the
    /// create, so it's an edit of the created item. Holds on main; it guards the create chain.
    [<Test>]
    let ``a new file saved again before its create applies is edited, not created again`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "two-saves-new"
            use proxy = createdProxy
            let pathB = Path.Combine(copyB, "Library", "new.txt")
            File.WriteAllText(pathB, "created")
            proxy.AfterNextManifestUpload(fun () -> File.WriteAllText(pathB, "saved again"))
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "new.txt", "saved again" |] [||]
            let saves = localSaves copyB repositoryId
            Assert.That(saves.Length, Is.EqualTo(2))
            Assert.That((frozenRequest saves[0]).ChangeKind, Is.EqualTo(ChangeKind.CreateFile))
            let second = frozenRequest saves[1]
            Assert.That(second.ChangeKind, Is.EqualTo(ChangeKind.UpdateContent))
            Assert.That(second.ItemId.Value, Is.EqualTo(saves[0].Accepted.Value.Item.ItemId))
            Assert.That(saves[1].Receipt.Value.Outcome, Is.EqualTo(OutcomeKind.Accepted))
        }

    /// #1146 with #1143: another copy deletes source.txt. B saves as the delete arrives, so the delete applies and
    /// keeps the file, and B saves again while its first save submits. The second save chains on the first, and the
    /// item comes back with the second save's bytes and the same item ID on both copies. On main, the second save is a
    /// create, so it lands as a conflict copy beside the first.
    [<Test>]
    let ``a second save after a delete kept the file brings the item back with it`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "two-saves-deleted"
            use proxy = createdProxy
            let pathA, pathB = Path.Combine(copyA, "Library", "source.txt"), Path.Combine(copyB, "Library", "source.txt")
            File.WriteAllText(pathA, "X")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let original =
                Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                |> Array.exactlyOne

            let! _ = changeNamespaceAsync repositoryId original true
            proxy.BeforeNextChangesGet(fun () -> File.WriteAllText(pathB, "first save"))
            let deletedWhenSavedAgain = ref None

            proxy.BeforeNextSubmit(fun () ->
                let item =
                    Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId
                    |> Array.exactlyOne

                deletedWhenSavedAgain.Value <- Some item.Tombstone.IsSome
                File.WriteAllText(pathB, "second save")
                Task.CompletedTask)

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(deletedWhenSavedAgain.Value, Is.EqualTo(Some true), "B didn't apply the delete before it saved again.")

            for copy in [ copyA; copyB ] do
                requireRestored copy repositoryId original.ItemId "source.txt" "second save"

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "source.txt", "second save" |] [||]
            let saves = localSaves copyB repositoryId
            Assert.That(saves.Length, Is.EqualTo(2))

            for save in saves do
                Assert.That((frozenRequest save).ChangeKind, Is.EqualTo(ChangeKind.UpdateContent))
                Assert.That(save.Accepted.Value.Item.ItemId, Is.EqualTo(original.ItemId))
        }

    /// The composed (NFC) and decomposed spellings of 'caf' + U+00E9, built from code points so a formatter or an editor
    /// that normalizes text can't make them equal.
    let private composedCafe, decomposedCafe = "caf" + string (char 0x00E9), "cafe" + string (char 0x0301)

    /// #1133: B creates a folder or a file whose name is decomposed, as names from macOS often are. Every copy ends with
    /// it under the composed name the server stores, and nothing is left under the decomposed one.
    [<TestCase(true); TestCase(false)>]
    let ``a decomposed Library name syncs under its composed spelling`` folder =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, _, createdProxy = enableCopiesAsync (if folder then "nfd-folder" else "nfd-file")
            use proxy = createdProxy
            let libraryB = Path.Combine(copyB, "Library")

            if folder then
                Directory.CreateDirectory(Path.Combine(libraryB, decomposedCafe)) |> ignore

                File.WriteAllText(Path.Combine(libraryB, decomposedCafe, "cover.txt"), "cover from B")
            else
                File.WriteAllText(Path.Combine(libraryB, decomposedCafe + ".txt"), "notes from B")

            // A copy captures a folder's files once the folder has synced, so B needs two runs.
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            if folder then
                do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| composedCafe + "/cover.txt", "cover from B" |] [| composedCafe |]
            else
                do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| composedCafe + ".txt", "notes from B" |] [||]
        }

    /// #1133: A creates 'café' and B creates its decomposed spelling, each with a file inside, before either syncs. B's
    /// folder takes the composed name, the server merges the two folders, and every copy ends with one folder holding
    /// both files.
    [<Test>]
    let ``a composed folder and a decomposed folder made on two copies end as one folder`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, _, createdProxy = enableCopiesAsync "nfd-two-copies"
            use proxy = createdProxy
            let folderA = Path.Combine(copyA, "Library", composedCafe)
            let folderB = Path.Combine(copyB, "Library", decomposedCafe)
            Directory.CreateDirectory(folderA) |> ignore
            Directory.CreateDirectory(folderB) |> ignore
            File.WriteAllText(Path.Combine(folderA, "a.txt"), "only on A")
            File.WriteAllText(Path.Combine(folderB, "b.txt"), "only on B")

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB |]
                    [| composedCafe + "/a.txt", "only on A"; composedCafe + "/b.txt", "only on B" |]
                    [| composedCafe |]
        }

    /// #1133: a copy that holds both spellings side by side can't tell which one the person means, so sync stops with a
    /// message naming both and renames or loses nothing. Once the person keeps one, sync carries on.
    [<Test>]
    let ``a copy holding both spellings of one name stops and changes neither`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "nfd-both-spellings"
            use proxy = createdProxy
            let composedA = Path.Combine(copyA, "Library", composedCafe)
            Directory.CreateDirectory(composedA) |> ignore
            File.WriteAllText(Path.Combine(composedA, "a.txt"), "only on A")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let composedB = Path.Combine(copyB, "Library", composedCafe)
            let decomposedB = Path.Combine(copyB, "Library", decomposedCafe)
            Directory.CreateDirectory(decomposedB) |> ignore
            File.WriteAllText(Path.Combine(decomposedB, "b.txt"), "only on B")

            let! stopped = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput + stopped.StandardError)

            let failure = (Grace.CLI.LibraryLocalState.readHealth (localDb copyB) repositoryId).LastFailure

            Assert.That(failure.IsSome, Is.True, stopped.StandardOutput + stopped.StandardError)
            let message = failure.Value.Message
            Assert.That(message.Contains($"'{composedCafe}'", StringComparison.Ordinal), Is.True, message)
            Assert.That(message.Contains("'cafe' + U+0301", StringComparison.Ordinal), Is.True, message)
            Assert.That(failure.Value.Path, Is.EqualTo(Some $"Library/{decomposedCafe}"))
            Assert.That(failure.Value.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))

            // Nothing was renamed, moved, or lost.
            Assert.That(
                libraryContents copyB,
                Is.EqualTo<(string * string) array>(
                    sortContents
                        [|
                            composedCafe + "/a.txt", "only on A"
                            decomposedCafe + "/b.txt", "only on B"
                        |]
                )
            )

            // The person keeps the composed folder, and sync carries on.
            File.Move(Path.Combine(decomposedB, "b.txt"), Path.Combine(composedB, "b.txt"))
            Directory.Delete(decomposedB)
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            do!
                requireConvergedAsync
                    proxy.BaseAddress
                    [| copyA; copyB |]
                    [| composedCafe + "/a.txt", "only on A"; composedCafe + "/b.txt", "only on B" |]
                    [| composedCafe |]
        }

    /// #1133: B holds a local entry under the decomposed spelling of a name A syncs, so Grace never makes the second
    /// spelling itself. B leaves the incoming change unapplied, keeps its entry as it is, and says which entry to rename
    /// or remove. The entry is an empty file (#1039 keeps it untouched), an empty file named like an incoming folder, or
    /// an editor's save that lands while B downloads A's file. Once the person resolves it, both copies converge.
    [<TestCase("empty-file"); TestCase("folder"); TestCase("saved-during-download")>]
    let ``another local spelling keeps an incoming change out`` (scenario: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync $"nfd-incoming-{scenario}"
            use proxy = createdProxy
            let folder = scenario = "folder"
            let name = if folder then "" else ".txt"
            let localB = Path.Combine(copyB, "Library", decomposedCafe + name)
            let incomingB = Path.Combine(copyB, "Library", composedCafe + name)

            if folder then
                let folderA = Path.Combine(copyA, "Library", composedCafe)
                Directory.CreateDirectory(folderA) |> ignore
                File.WriteAllText(Path.Combine(folderA, "cover.txt"), "cover from A")
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                ()
            else
                File.WriteAllText(Path.Combine(copyA, "Library", composedCafe + ".txt"), "notes from A")

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            if scenario = "saved-during-download" then
                proxy.AfterNextContentRead(fun () -> File.WriteAllText(localB, "saved on B"))
            else
                File.WriteAllBytes(localB, [||])

            let! stopped = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput + stopped.StandardError)

            let failure = (Grace.CLI.LibraryLocalState.readHealth (localDb copyB) repositoryId).LastFailure

            Assert.That(failure.IsSome, Is.True, stopped.StandardOutput + stopped.StandardError)
            let message = failure.Value.Message
            Assert.That(message.Contains("'cafe' + U+0301", StringComparison.Ordinal), Is.True, message)
            Assert.That(message.Contains($"incoming '{composedCafe}{name}'", StringComparison.Ordinal), Is.True, message)
            Assert.That(failure.Value.Path, Is.EqualTo(Some $"Library/{decomposedCafe}{name}"))
            Assert.That(failure.Value.NextStep, Is.EqualTo(LibrarySynchronization.incomingSpellingNextStep))

            // Nothing incoming was written, and B's entry is as it was.
            Assert.That(File.Exists(incomingB) || Directory.Exists(incomingB), Is.False)

            Assert.That(File.ReadAllText(localB), Is.EqualTo(if scenario = "saved-during-download" then "saved on B" else ""))

            if scenario = "saved-during-download" then
                // The person keeps the save under another name.
                File.Move(localB, Path.Combine(copyB, "Library", "kept on B.txt"))
            else
                File.Delete(localB)

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            match scenario with
            | "folder" -> do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| composedCafe + "/cover.txt", "cover from A" |] [| composedCafe |]
            | "saved-during-download" ->
                do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| composedCafe + ".txt", "notes from A"; "kept on B.txt", "saved on B" |] [||]
            | _ -> do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| composedCafe + ".txt", "notes from A" |] [||]
        }

    /// #1133: B's saved edit inside 'café' is waiting to submit when the folder's name turns decomposed on disk, as when a
    /// tool from macOS rewrites it. Capture gives the folder its composed name back before applying anything, so the
    /// edit's recorded path still names the file, the edit lands, and nothing is captured twice.
    [<Test>]
    let ``a pending edit inside a folder whose name turns decomposed still lands`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, _, createdProxy = enableCopiesAsync "nfd-pending-edit"
            use proxy = createdProxy
            let composedA = Path.Combine(copyA, "Library", composedCafe)
            Directory.CreateDirectory(composedA) |> ignore
            File.WriteAllText(Path.Combine(composedA, "cover.txt"), "first version")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            let composedB = Path.Combine(copyB, "Library", composedCafe)
            File.WriteAllText(Path.Combine(composedB, "cover.txt"), "edited on B")

            proxy.BeforeNextSubmit(fun () ->
                Directory.Move(composedB, Path.Combine(copyB, "Library", decomposedCafe))
                Task.CompletedTask)

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| composedCafe + "/cover.txt", "edited on B" |] [| composedCafe |]
        }

    /// #1145 "Expired, then prepared again": a save is uploaded, and its submit reaches the server after its window. The
    /// hosted server's test-only clock offset (AspireTestHost.libraryUploadExpiredRepositoryId) makes the first upload it
    /// checks in this repository past its window, without waiting. The run exits 0. The expired operation is retired and
    /// keeps its preparedContentExpired receipt, and a new operation carries the same saved object and base and is
    /// accepted. The other copy gets the bytes. On main, every run fails with preparedContentExpired.
    [<Test>]
    let ``a save whose upload expired before its submit is prepared again and syncs`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesWithRepositoryAsync "expired-upload" AspireTestHost.libraryUploadExpiredRepositoryId

            use proxy = createdProxy
            let bytes = Array.init 70000 (fun index -> byte (index % 251))
            File.WriteAllBytes(Path.Combine(copyA, "Library", "expired.bin"), bytes)

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let saves =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.SourcePath = "Library/expired.bin" && operation.SourceObject.IsSome)

            let retired =
                saves
                |> Array.filter (fun operation -> (Grace.CLI.LibraryOperation.replacementOf operation).IsSome)
                |> Array.exactlyOne

            let replacement = Grace.CLI.LibraryOperation.carrying saves retired.OperationId |> Option.get

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(saves.Length, Is.EqualTo 2, "The save is carried by its expired operation and one replacement.")
                    Assert.That(retired.Terminal, Is.True, "The expired operation is retired.")
                    Assert.That(retired.Receipt.Value.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                    Assert.That(replacement.OperationId, Is.Not.EqualTo retired.OperationId)
                    Assert.That(replacement.SourceObject, Is.EqualTo retired.SourceObject, "The replacement carries the same saved object.")

                    match replacement.Work, retired.Work with
                    | Grace.CLI.LibraryOperation.OperationWork.SavedFile(replaced, _), Grace.CLI.LibraryOperation.OperationWork.SavedFile(expired, _) ->
                        Assert.That(replaced, Is.EqualTo expired, "The replacement carries the same source, saved object and base.")
                    | _ -> Assert.Fail("The save isn't a saved file.")

                    Assert.That(replacement.Accepted.IsSome, Is.True, "The replacement is accepted.")
                    Assert.That(replacement.Terminal, Is.True, "The replacement applied."))
            )

            let! status = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "status")
            Assert.That(status, Does.Contain("\"State\": \"current\""))
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(File.ReadAllBytes(Path.Combine(copyB, "Library", "expired.bin")), Is.EqualTo bytes, "The other copy got the bytes.")
        }

    /// #1145, found in review: A's saved edit of `plan.txt` is uploaded, and before A submits it, B renames the file to
    /// `renamed.txt` with `grace library rename`. A's submit then reaches the server after its window (the hosted server's
    /// test-only clock offset, AspireTestHost.libraryUploadSecondExpiredRepositoryId, expires the repository's second
    /// upload check, so the file's create isn't affected). A's one run replaces the expired save, submits the
    /// replacement, and then pulls B's rename with that accepted save holding the edited bytes. The run exits 0 and both
    /// copies end with A's bytes at `renamed.txt`. Before the fix, the replacement waited until after the pull, so the
    /// rename found no accepted save of A's bytes and A's run stopped.
    [<Test>]
    let ``an expired save of a file renamed before its replacement submits still syncs in one run`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy =
                enableCopiesWithRepositoryAsync "expired-then-renamed" AspireTestHost.libraryUploadSecondExpiredRepositoryId

            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "plan.txt"), "first version")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", "plan.txt")), Is.EqualTo "first version")

            File.WriteAllText(Path.Combine(copyA, "Library", "plan.txt"), "edited on A")

            proxy.BeforeNextSubmit(fun () ->
                task {
                    let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress [| "library"; "rename"; "Library/plan.txt"; "renamed.txt"; "--output"; "Json" |]

                    ()
                }
                :> Task)

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let saves =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.Direction = "local" && operation.SourceObject.IsSome)

            let retired =
                saves
                |> Array.filter (fun operation -> (Grace.CLI.LibraryOperation.replacementOf operation).IsSome)
                |> Array.exactlyOne

            let replacement = Grace.CLI.LibraryOperation.carrying saves retired.OperationId |> Option.get

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(retired.Receipt.Value.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                    Assert.That(replacement.Accepted.IsSome, Is.True, "The replacement is accepted.")
                    Assert.That(replacement.Terminal, Is.True, "The replacement applied."))
            )

            let! status = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "status")
            Assert.That(status, Does.Contain("\"State\": \"current\""))
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "renamed.txt", "edited on A" |] [||]
        }

    /// A real unfinished Start needs the full inactivity hour. Run separately from the regular Windows suite.
    [<Test; Explicit("Waits one hour for an unfinished Library upload to expire.")>]
    let ``a lost Prepare and lost expiry receipt carry one Save to both copies`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "lost-prepare"
            use proxy = createdProxy
            let bytes = Array.init 70000 (fun index -> byte ((index * 7) % 251))
            let path root = Path.Combine(root, "Library", "lost.bin")

            let saves () =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun op -> op.SourcePath = "Library/lost.bin")

            let preparations = ConcurrentQueue<Guid * Guid>()
            let refusals = ConcurrentQueue<Guid * string>()
            let submissions = ConcurrentQueue<string * LibraryOperationReceiptDto>()

            proxy.ObserveRecovery(fun route request status body ->
                match route, status with
                | "/libraries/content/prepare", HttpStatusCode.OK ->
                    let p = deserialize<Parameters.Library.PrepareLibraryContentParameters> request

                    let prepared = (deserialize<GraceReturnValue<LibraryContentPreparationDto>> body).ReturnValue

                    preparations.Enqueue((p.OperationId, prepared.UploadSessionId))
                    preparations.Count = 1
                | "/libraries/content/prepare", HttpStatusCode.Gone ->
                    let p = deserialize<Parameters.Library.PrepareLibraryContentParameters> request
                    refusals.Enqueue((p.OperationId, string (deserialize<GraceError> body).Properties["ReasonCode"]))
                    false
                | "/libraries/changes/submit", HttpStatusCode.OK ->
                    let receipt = (deserialize<GraceReturnValue<LibraryOperationReceiptDto>> body).ReturnValue

                    submissions.Enqueue((request, receipt))

                    submissions.Count = 1
                    && receipt.ReasonCode = Some RejectionReason.PreparedContentExpired
                | _ -> false)

            File.WriteAllBytes(path copyA, bytes)
            let! lost = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(lost.ExitCode, Is.Not.Zero)
            let save = saves () |> Array.exactlyOne
            let operation, session = preparations.ToArray() |> Array.exactlyOne
            Assert.That(operation, Is.EqualTo save.OperationId)

            Assert.That(save.RequestJson.IsNone && not save.Uploaded && not save.Terminal, Is.True)

            Assert.That(proxy.SubmitRequestCount, Is.Zero)

            do! Task.Delay(TimeSpan.FromHours 1.)
            let mutable beforeSend = None

            proxy.BeforeNextSubmit(fun () ->
                beforeSend <- (saves () |> Array.exactlyOne).RequestJson
                Task.CompletedTask)

            let! lostReceipt = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(lostReceipt.ExitCode, Is.Not.Zero)
            Assert.That(refusals.ToArray() |> Array.exactlyOne, Is.EqualTo((operation, RejectionReason.PreparedContentExpired)))
            let pending = saves () |> Array.exactlyOne
            let frozen = pending.RequestJson.Value
            Assert.That(beforeSend, Is.EqualTo(Some frozen))

            Assert.That(pending.Receipt.IsNone && not pending.Terminal && not pending.Uploaded, Is.True)

            Assert.That(proxy.ManifestUploadCount, Is.Zero)
            let request = deserialize<Parameters.Library.SubmitLibraryChangeParameters> frozen
            Assert.That(request.UploadSessionId.Value, Is.EqualTo session)
            Assert.That(request.OperationId, Is.EqualTo operation)
            let sent, rejected = submissions.ToArray() |> Array.exactlyOne
            Assert.That(serialize (deserialize<Parameters.Library.SubmitLibraryChangeParameters> sent), Is.EqualTo frozen)
            Assert.That(rejected.OperationId, Is.EqualTo operation)
            Assert.That(rejected.Outcome, Is.EqualTo OutcomeKind.Rejected)
            Assert.That(rejected.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let attempts = submissions.ToArray()
            Assert.That(attempts.Length, Is.EqualTo 3)
            Assert.That(attempts[1], Is.EqualTo((sent, rejected)))
            let all = saves ()
            Assert.That(all.Length, Is.EqualTo 2)

            let retired = all |> Array.find (fun op -> op.OperationId = operation)

            Assert.That(retired.Terminal, Is.True)
            Assert.That(retired.Receipt.Value, Is.EqualTo rejected)

            let replacement = Grace.CLI.LibraryOperation.carrying all operation |> Option.get

            Assert.That(replacement.OperationId, Is.Not.EqualTo operation)
            Assert.That(replacement.SourceObject, Is.EqualTo save.SourceObject)

            Assert.That(replacement.Accepted.IsSome && replacement.Terminal, Is.True)

            Assert.That((snd attempts[2]).OperationId, Is.EqualTo replacement.OperationId)
            Assert.That(proxy.ManifestUploadCount, Is.EqualTo 1)
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(File.ReadAllBytes(path copyA), Is.EqualTo bytes)
            Assert.That(File.ReadAllBytes(path copyB), Is.EqualTo bytes)
        }

    /// #1145 "Prepare after the window": A's save uploads, and the copy loses the answer to the upload's finish, so it
    /// never records the upload. By the time it prepares again, the finished upload's window has passed (the hosted
    /// server's test-only clock offset, AspireTestHost.libraryUploadPreparedAgainRepositoryId, expires the first
    /// finished upload it checks in the repository). Prepare answers 410 Gone with ReasonCode preparedContentExpired,
    /// the reason code a submit's receipt carries, instead of handing back the expired session. A's next run submits
    /// the frozen request without uploading, takes Grace's permanent preparedContentExpired receipt, and replaces the
    /// save, whose replacement is prepared, uploaded, and accepted in that same run. Both copies end with A's bytes.
    /// Before, Prepare handed back the expired session.
    [<Test>]
    let ``a save prepared again after its upload's window passed is answered expired and syncs`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy =
                enableCopiesWithRepositoryAsync "prepared-again" AspireTestHost.libraryUploadPreparedAgainRepositoryId

            use proxy = createdProxy
            let bytes = Array.init 70000 (fun index -> byte ((index * 7) % 251))
            File.WriteAllBytes(Path.Combine(copyA, "Library", "again.bin"), bytes)
            proxy.AfterNextManifestUpload(fun () -> raise (InvalidOperationException "Injected loss of the upload's finish response."))
            let! lost = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(lost.ExitCode, Is.Not.EqualTo(0), "The run that lost its upload's finish fails.")

            let save =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.SourcePath = "Library/again.bin")
                |> Array.exactlyOne

            Assert.That(save.RequestJson.IsSome, Is.True, "The save's request is frozen.")
            Assert.That(save.Uploaded, Is.False, "The copy never recorded the upload.")

            let content = save.SourceObject.Value.Content
            let prepare = Parameters.Library.PrepareLibraryContentParameters()
            prepare.OwnerId <- ownerId
            prepare.OrganizationId <- organizationId
            prepare.RepositoryId <- repositoryId.ToString("D")
            prepare.OperationId <- save.OperationId
            prepare.Blake3Hash <- content.Blake3Hash
            prepare.Sha256Hash <- content.Sha256Hash
            prepare.Size <- content.Size
            prepare.CorrelationId <- generateCorrelationId ()
            use! prepared = Client.PostAsync("/libraries/content/prepare", createJsonContent prepare)
            let! body = prepared.Content.ReadAsStringAsync()
            Assert.That(prepared.StatusCode, Is.EqualTo HttpStatusCode.Gone, body)
            let error = deserialize<GraceError> body

            let reasonCode =
                match error.Properties.TryGetValue "ReasonCode" with
                | true, reason -> string reason
                | _ -> String.Empty

            Assert.That(reasonCode, Is.EqualTo RejectionReason.PreparedContentExpired, body)

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let saves =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.SourcePath = "Library/again.bin")

            let retired = saves |> Array.find (fun operation -> operation.OperationId = save.OperationId)

            let replacement = Grace.CLI.LibraryOperation.carrying saves save.OperationId |> Option.get

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(saves.Length, Is.EqualTo 2, "The save is carried by its expired operation and one replacement.")
                    Assert.That(retired.Terminal, Is.True, "The expired operation is retired.")
                    Assert.That(retired.Receipt.Value.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                    Assert.That(replacement.OperationId, Is.Not.EqualTo save.OperationId)
                    Assert.That(replacement.SourceObject, Is.EqualTo save.SourceObject, "The replacement carries the same saved object.")
                    Assert.That(replacement.Accepted.IsSome, Is.True, "The replacement is accepted.")
                    Assert.That(replacement.Terminal, Is.True, "The replacement applied."))
            )

            let! status = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "status")
            Assert.That(status, Does.Contain("\"State\": \"current\""))
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(File.ReadAllBytes(Path.Combine(copyB, "Library", "again.bin")), Is.EqualTo bytes, "The other copy got the bytes.")
            Assert.That(File.ReadAllBytes(Path.Combine(copyA, "Library", "again.bin")), Is.EqualTo bytes, "A kept its bytes.")
        }

    /// #1145, found in review: A's create of a long-named file uploads, and the copy loses the answer to the upload's
    /// finish, so it never records the upload. Before A runs again, another copy renames an ancestor folder, so the
    /// file's path would pass 1,024 bytes. A's next run prepares again after the upload's window passed (the hosted
    /// server's test-only clock offset, AspireTestHost.libraryUploadRejectedAfterExpiryRepositoryId), Prepare answers
    /// 410 Gone with preparedContentExpired, and A submits its frozen request without uploading. Grace rejects it as
    /// pathTooLong, which placement finds before the upload is read. A keeps that real rejection: the save isn't retired
    /// or replaced, the run fails naming pathTooLong, and a restart fails the same way with the same single save and its
    /// bytes on disk. Before, the CLI refused the receipt as not belonging to a save it hadn't recorded as uploaded, so
    /// the rejection was lost.
    [<Test>]
    let ``a save prepared again after its window keeps a different real rejection of its submit`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, _, repositoryId, createdProxy =
                enableCopiesWithRepositoryAsync "expired-then-too-long" AspireTestHost.libraryUploadRejectedAfterExpiryRepositoryId

            use proxy = createdProxy
            let long = String.replicate 200 "p"
            let medium = String.replicate 100 "q"
            let folderRelative = $"Library/{long}/{long}/{long}/{medium}/short"
            let folderA = Path.Combine(copyA, folderRelative.Replace('/', Path.DirectorySeparatorChar))
            // A subfolder, not a file, keeps "short" in use without an upload, so the first upload the server checks in
            // this repository is the save below.
            Directory.CreateDirectory(Path.Combine(folderA, "keep")) |> ignore

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            // 717 + 1 + 104 = 822 bytes now; 1,027 once "short" is renamed to 210 bytes.
            let fileName = String.replicate 100 "f" + ".bin"
            let fileRelative = folderRelative + "/" + fileName
            Assert.That(Text.Encoding.UTF8.GetByteCount fileRelative, Is.EqualTo 822)
            let bytes = Array.init 70000 (fun index -> byte ((index * 13) % 251))
            File.WriteAllBytes(Path.Combine(folderA, fileName), bytes)
            proxy.AfterNextManifestUpload(fun () -> raise (InvalidOperationException "Injected loss of the upload's finish response."))
            let! lost = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(lost.ExitCode, Is.Not.EqualTo(0), "The run that lost its upload's finish fails.")
            Console.WriteLine($"> grace library sync run (A, upload finish lost){Environment.NewLine}{lost.StandardOutput}{lost.StandardError}")

            let save () =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                |> Array.filter (fun operation -> operation.SourcePath = fileRelative)

            let frozen =
                match save () with
                | [| frozen |] -> frozen
                | _ ->
                    let paths =
                        Grace.CLI.LibraryLocalState.readOperations (localDb copyA) repositoryId
                        |> Array.map (fun operation -> $"{operation.SourcePath} terminal={operation.Terminal}")

                    let found = String.Join("; ", paths)
                    Assert.Fail($"Expected one save at {fileRelative}; found {found}")
                    Unchecked.defaultof<_>

            Assert.That(frozen.RequestJson.IsSome, Is.True, "The save's request is frozen.")
            Assert.That(frozen.Uploaded, Is.False, "The copy never recorded the upload.")

            let short =
                Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                |> Array.find (fun item -> item.Namespace.Value.Name = "short")

            let rename = Parameters.Library.SubmitLibraryChangeParameters()
            rename.OwnerId <- ownerId
            rename.OrganizationId <- organizationId
            rename.RepositoryId <- repositoryId.ToString("D")
            rename.OperationId <- Guid.NewGuid()
            rename.ChangeKind <- ChangeKind.Rename
            rename.ItemKind <- short.ItemKind
            rename.ItemId <- Nullable short.ItemId
            rename.NamespacePrecondition <- Some { ItemId = short.ItemId; ExpectedNamespaceVersion = short.Namespace.Value.NamespaceVersion }
            rename.DestinationName <- String.replicate 210 "r"
            rename.CorrelationId <- generateCorrelationId ()
            use! renamed = Client.PostAsync("/libraries/changes/submit", createJsonContent rename)
            let! renameReceipt = requireReturnValueAsync<LibraryOperationReceiptDto> renamed
            Assert.That(renameReceipt.Change.IsSome, Is.True, serialize renameReceipt)

            for attempt in [ "first run"; "restart" ] do
                let! refused = runGraceAsync copyA proxy.BaseAddress (syncCommand "run")
                let output = refused.StandardOutput + refused.StandardError
                let saves = save ()

                let failure = (Grace.CLI.LibraryLocalState.readHealth (localDb copyA) repositoryId).LastFailure

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(refused.ExitCode, Is.Not.EqualTo(0), $"{attempt}: {output}")
                        Assert.That(output, Does.Contain(RejectionReason.PathTooLong), $"{attempt}: {output}")
                        Assert.That(saves.Length, Is.EqualTo 1, $"{attempt}: the save is neither retired nor replaced.")
                        Assert.That(saves[0].OperationId, Is.EqualTo frozen.OperationId, attempt)
                        Assert.That(saves[0].Terminal, Is.False, $"{attempt}: the save stays pending.")
                        Assert.That(Grace.CLI.LibraryOperation.replacementOf saves[0], Is.EqualTo None, attempt)

                        Assert.That(
                            saves[0].Receipt |> Option.bind (fun receipt -> receipt.ReasonCode),
                            Is.EqualTo(Some RejectionReason.PathTooLong),
                            $"{attempt}: the real rejection is kept."
                        )

                        Assert.That(
                            failure
                            |> Option.exists (fun value -> value.Message.Contains RejectionReason.PathTooLong),
                            Is.True,
                            attempt
                        )

                        Assert.That(File.ReadAllBytes(Path.Combine(folderA, fileName)), Is.EqualTo bytes, $"{attempt}: A kept its bytes."))
                )
        }

    /// Issue #1687. Submit deletes with A's namespace versions, then leave B at the original placement.
    let private deleteLocationWithFileAsync copyA copyB repositoryId (proxy: AuthenticatedProxy) nested (seedFile: string option) =
        task {
            let folders = if nested then [| "Outer"; "Inner" |] else [| "Outer" |]
            let mutable path = Path.Combine(copyA, "Library")

            for name in folders do
                path <- Path.Combine(path, name)
                Directory.CreateDirectory(path) |> ignore
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                ()

            for file in Option.toArray seedFile do
                File.WriteAllText(Path.Combine(path, file), "before the edit")
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                ()

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let originals = folders |> Array.map (liveItemNamed copyA repositoryId)

            for file in Option.toArray seedFile do
                do! deleteOverHttpAsync repositoryId (liveItemNamed copyA repositoryId file)

            for folder in Array.rev originals do
                do! deleteOverHttpAsync repositoryId folder

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            Assert.That(Directory.Exists(Path.Combine(copyA, "Library", "Outer")), Is.False)

            for folder in originals do
                let stale = liveItemNamed copyB repositoryId folder.Namespace.Value.Name
                Assert.That(stale.ItemId, Is.EqualTo folder.ItemId)

            let relative = String.concat "/" folders
            Assert.That(Directory.Exists(Path.Combine(copyB, "Library", relative)), Is.True)
            return originals, relative
        }

    /// Leave B with the original empty directory before it sees the deletes.
    let private deleteLocationAsync copyA copyB repositoryId proxy nested = deleteLocationWithFileAsync copyA copyB repositoryId proxy nested None

    /// B starts blocked without a receipt. Lose the first successful reply, then retry from a new CLI process.
    let private recoverBlockedCreateAsync copy repositoryId (proxy: AuthenticatedProxy) =
        task {
            let failed = ConcurrentQueue<string>()
            let replies = ConcurrentQueue<string * LibraryOperationReceiptDto>()

            proxy.ObserveRecovery(fun route request status body ->
                match route, status with
                | "/libraries/changes/submit", HttpStatusCode.InternalServerError ->
                    failed.Enqueue request
                    false
                | "/libraries/changes/submit", HttpStatusCode.OK ->
                    let receipt = (deserialize<GraceReturnValue<LibraryOperationReceiptDto>> body).ReturnValue
                    replies.Enqueue((request, receipt))
                    replies.Count = 1
                | _ -> false)

            proxy.RefuseSubmissions(true)
            let! failure = runGraceAsync copy proxy.BaseAddress (syncCommand "run")
            Assert.That(failure.ExitCode, Is.Not.Zero)
            Assert.That(failed, Is.Not.Empty)
            let! status = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "status")
            Assert.That(status, Does.Contain("\"State\": \"blocked\""))
            let pending = localSaves copy repositoryId |> Array.exactlyOne
            Assert.That(pending.Terminal || pending.Receipt.IsSome, Is.False)
            Assert.That((frozenRequest pending).OperationId, Is.EqualTo pending.OperationId)
            proxy.RefuseSubmissions(false)
            let! lost = runGraceAsync copy proxy.BaseAddress (syncCommand "run")
            Assert.That(lost.ExitCode, Is.Not.Zero)
            let sent, committed = replies.ToArray() |> Array.exactlyOne
            Assert.That(failed.ToArray(), Has.All.EqualTo sent)
            Assert.That(committed.OperationId, Is.EqualTo pending.OperationId)
            Assert.That(committed.Change.IsSome, Is.True, serialize committed)
            let waiting = localSaves copy repositoryId |> Array.exactlyOne
            Assert.That(waiting.RequestJson, Is.EqualTo pending.RequestJson)
            Assert.That(waiting.Terminal || waiting.Receipt.IsSome, Is.False)
            let! _ = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "run")
            let attempts = replies.ToArray()
            Assert.That(attempts.Length, Is.EqualTo 2)
            Assert.That(attempts[1], Is.EqualTo((sent, committed)))
            let finished = localSaves copy repositoryId |> Array.exactlyOne
            Assert.That(finished.Terminal, Is.True)
            Assert.That(finished.Receipt, Is.EqualTo(Some committed))
        }

    /// Issue #1687. The new child survives both orders of submission and delivery of the ancestor deletes.
    [<TestCase(false, false, "stale");
      TestCase(false, true, "stale");
      TestCase(true, false, "stale");
      TestCase(true, true, "stale");
      TestCase(false, false, "pull");
      TestCase(false, true, "pull");
      TestCase(true, false, "pull");
      TestCase(true, true, "pull");
      TestCase(false, false, "reuse");
      TestCase(true, false, "retry")>]
    let DeletedLocationCreation (nested: bool) (emptyDirectory: bool) (scenario: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "deleted-location"
            use proxy = createdProxy
            let! originals, relative = deleteLocationAsync copyA copyB repositoryId proxy nested

            // A replacement directory owns the name, but B still submits against the deleted directory's ID.
            let! destination =
                if scenario = "reuse" then
                    occupyDirectoryAsync repositoryId { Kind = "root"; LibraryPath = Some "Library"; ItemId = None } relative
                else
                    Task.FromResult(Array.last originals)

            let childName = if emptyDirectory then "Empty" else "new.txt"
            let child = $"{relative}/{childName}"
            let path = Path.Combine(copyB, "Library", child)
            let text = "created on B before it saw the delete"

            /// Save on B either before starting the CLI or while its first pull is in flight.
            let save () =
                if emptyDirectory then
                    Directory.CreateDirectory(path) |> ignore
                else
                    File.WriteAllText(path, text)

            let observed = ConcurrentQueue<LibraryItemDto array * string * int * bool>()

            /// Observe B's applied cursor before any pull can deliver A's deletes.
            let cursor () = (Grace.CLI.LibraryLocalState.readRepository (localDb copyB) repositoryId).Value.AppliedCursor
            let staleCursor = cursor ()
            let priorPulls = proxy.RequestedCursors.Length

            if scenario = "pull" then proxy.BeforeNextChangesGet(save) else save ()

            proxy.BeforeNextSubmit(fun () ->
                let items = Grace.CLI.LibraryLocalState.readItems (localDb copyB) repositoryId

                let kept =
                    if emptyDirectory then
                        Directory.Exists(path)
                        && Directory.EnumerateFileSystemEntries(path) |> Seq.isEmpty
                    else
                        File.Exists(path) && File.ReadAllText(path) = text

                observed.Enqueue((items, cursor (), proxy.RequestedCursors.Length - priorPulls, kept))
                Task.CompletedTask)

            if scenario = "retry" then
                do! recoverBlockedCreateAsync copyB repositoryId proxy
            else
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
                ()

            let ids = originals |> Array.map (fun item -> item.ItemId)
            let items, atSubmit, pulls, kept = observed.ToArray() |> Array.exactlyOne
            Assert.That(kept, Is.True)
            Assert.That(items |> Array.map (fun item -> item.ItemId), Is.EquivalentTo ids)

            if scenario = "pull" then
                Assert.That(pulls, Is.Positive)
                Assert.That(items |> Array.forall (fun item -> item.Tombstone.IsSome), Is.True)
                Assert.That(atSubmit, Is.Not.EqualTo staleCursor)
            else
                Assert.That(pulls, Is.Zero, "B must submit before requesting A's deletes.")
                Assert.That(items |> Array.forall (fun item -> item.Tombstone.IsNone), Is.True)
                Assert.That(atSubmit, Is.EqualTo staleCursor)

            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let folders = if nested then [| "Outer"; relative |] else [| relative |]
            let files = if emptyDirectory then [||] else [| child, text |]
            let expected = if emptyDirectory then Array.append folders [| child |] else folders
            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] files expected

            let creation =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun op -> op.Direction = "local")
                |> Array.exactlyOne

            Assert.That(creation.SourcePath, Is.EqualTo $"Library/{child}")
            Assert.That(creation.Terminal, Is.True)
            let parent = (Array.last originals).ItemId
            Assert.That((frozenRequest creation).DestinationParent.Value.ItemId, Is.EqualTo(Some parent))
            let created = creation.Receipt.Value.Change.Value.Item
            Assert.That(created.Namespace.Value.Parent.ItemId, Is.EqualTo(Some destination.ItemId))
            let expectedParents = if scenario = "reuse" then [| destination.ItemId |] else ids

            for copy in [| copyA; copyB |] do
                if scenario = "reuse" then
                    let original =
                        Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                        |> Array.find (fun item -> item.ItemId = parent)

                    Assert.That(original.Tombstone.IsSome, Is.True, copy)

                let live =
                    Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                    |> Array.filter (fun item -> item.Tombstone.IsNone)
                    |> Array.map (fun item -> item.ItemId)

                Assert.That(live, Is.EquivalentTo(Array.append expectedParents [| created.ItemId |]), copy)
                Assert.That((liveItemNamed copy repositoryId childName).ItemId, Is.EqualTo created.ItemId)

            if scenario = "retry" then
                File.WriteAllText(Path.Combine(copyB, "Library", "later.txt"), "after recovery")
                let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] (Array.append files [| "later.txt", "after recovery" |]) expected
        }

    /// A replacement uses the old path, then leaves it before B submits against the original parent.
    /// Restoring that parent must neither move the replacement's files nor block on B's retained child.
    let private replacementLeavesAsync renamed emptyDirectory scenario =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "replacement-leaves"
            use proxy = createdProxy
            let edit = scenario = "edit"
            let populated = scenario = "populated"
            let renameRestart = scenario = "rename-restart"
            let sameName = scenario <> "sibling" && scenario <> "restart"
            let seed = if edit then Some "new.txt" else None
            let! originals, name = deleteLocationWithFileAsync copyA copyB repositoryId proxy false seed
            let edited = seed |> Option.map (liveItemNamed copyB repositoryId)
            let original = Array.exactlyOne originals
            let! replacement = occupyDirectoryAsync repositoryId { Kind = "root"; LibraryPath = Some "Library"; ItemId = None } name
            Assert.That(replacement.ItemId, Is.Not.EqualTo original.ItemId)
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

            let child = if emptyDirectory then "Empty" else "new.txt"

            let other =
                if not sameName then "other.txt"
                elif emptyDirectory then "Empty/other.txt"
                else child

            if renamed then
                if sameName && emptyDirectory then
                    Directory.CreateDirectory(Path.Combine(copyA, "Library", name, child)) |> ignore
                    let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                    ()

                File.WriteAllText(Path.Combine(copyA, "Library", name, other), "belongs to Drafts")
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")

                if renameRestart then
                    do! renameOverHttpAsync repositoryId (liveItemNamed copyA repositoryId child) "Z"

                do! renameOverHttpAsync repositoryId replacement "Drafts"
                let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
                Assert.That((liveItemNamed copyA repositoryId "Drafts").ItemId, Is.EqualTo replacement.ItemId)
            else
                do! deleteOverHttpAsync repositoryId replacement

            let relative = $"{name}/{child}"
            let path = Path.Combine(copyB, "Library", relative)

            if emptyDirectory then
                Directory.CreateDirectory(path) |> ignore
            else
                File.WriteAllText(path, "belongs to Outer")

            if populated then
                File.WriteAllText(Path.Combine(path, "b.txt"), "captured under the live child")

            if renameRestart then
                // Stop after the live replacement's child moved, before its pending paths follow.
                localSql
                    copyB
                    "CREATE TRIGGER interrupt_child_rename BEFORE UPDATE OF operation_json ON library_operations WHEN OLD.direction='local' AND instr(OLD.operation_json,'Library/Outer/Empty')>0 AND instr(NEW.operation_json,'Library/Outer/Z')>0 BEGIN SELECT RAISE(ABORT,'child rename interrupted'); END;"
                |> ignore

                let! stopped = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
                Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput + stopped.StandardError)
                Assert.That(Directory.Exists(path), Is.False)
                Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", name, "Z", "other.txt")), Is.EqualTo "belongs to Drafts")

                let pending =
                    Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                    |> Array.filter (fun op -> op.Direction = "local")
                    |> Array.exactlyOne

                Assert.That(pending.SourcePath, Is.EqualTo $"Library/{relative}")
                Assert.That(pending.Terminal, Is.False)
                localSql copyB "DROP TRIGGER interrupt_child_rename;" |> ignore

            if scenario = "restart" then
                // Stop only on the return from Drafts, after the restored parent has been prepared.
                localSql
                    copyB
                    "CREATE TRIGGER interrupt_return BEFORE UPDATE OF operation_json ON library_operations WHEN OLD.direction='local' AND instr(OLD.operation_json,'Library/Drafts/new.txt')>0 AND instr(NEW.operation_json,'Library/Drafts/new.txt')=0 BEGIN SELECT RAISE(ABORT,'return interrupted'); END;"
                |> ignore

                let! stopped = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
                Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput + stopped.StandardError)
                let pending = localSaves copyB repositoryId |> Array.exactlyOne
                Assert.That(pending.SourcePath, Is.EqualTo "Library/Drafts/new.txt")
                Assert.That(File.ReadAllText(path), Is.EqualTo "belongs to Outer")
                Assert.That(File.Exists(Path.Combine(copyB, "Library", "Drafts", child)), Is.False)
                localSql copyB "DROP TRIGGER interrupt_return;" |> ignore

            // Run a full capture again to detect any duplicate submission.
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let files = if emptyDirectory then [||] else [| relative, "belongs to Outer" |]

            let files =
                if renameRestart then
                    [| "Drafts/Z/other.txt", "belongs to Drafts" |]
                elif renamed then
                    Array.append files [| $"Drafts/{other}", "belongs to Drafts" |]
                else
                    files

            let files =
                if populated then
                    Array.append files [| "Drafts/Empty/b.txt", "captured under the live child" |]
                else
                    files

            let folders =
                if renameRestart then
                    [| name; relative; "Drafts"; "Drafts/Z" |]
                elif sameName && emptyDirectory then
                    [| name; relative; "Drafts"; "Drafts/Empty" |]
                elif renamed then
                    [| name; "Drafts" |]
                elif emptyDirectory then
                    [| name; relative |]
                else
                    [| name |]

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] files folders

            let local =
                Grace.CLI.LibraryLocalState.readOperations (localDb copyB) repositoryId
                |> Array.filter (fun op -> op.Direction = "local")

            Assert.That(local.Length, Is.EqualTo(if populated then 2 else 1))

            let pending =
                local
                |> Array.filter (fun op -> op.SourcePath = $"Library/{relative}")
                |> Array.exactlyOne

            Assert.That(pending.Terminal, Is.True)

            if not edit then
                Assert.That((frozenRequest pending).DestinationParent.Value.ItemId, Is.EqualTo(Some original.ItemId))

            for copy in [| copyA; copyB |] do
                let childOf parent =
                    Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                    |> Array.filter (fun item ->
                        item.Namespace
                        |> Option.exists (fun ns -> ns.Name = child && ns.Parent.ItemId = Some parent))
                    |> Array.exactlyOne

                let saved = childOf original.ItemId
                Assert.That(saved.ItemId, Is.EqualTo pending.Receipt.Value.Change.Value.Item.ItemId)
                Assert.That(saved.Namespace.Value.Parent.ItemId, Is.EqualTo(Some original.ItemId))

                if edit then
                    Assert.That(saved.ItemId, Is.EqualTo edited.Value.ItemId)

                if populated then
                    let nested =
                        local
                        |> Array.filter (fun op -> op.SourcePath = "Library/Drafts/Empty/b.txt")
                        |> Array.exactlyOne

                    Assert.That(nested.Terminal, Is.True)
                    Assert.That((frozenRequest nested).DestinationParent.Value.ItemId, Is.EqualTo(Some (childOf replacement.ItemId).ItemId))

                if renamed then
                    Assert.That((liveItemNamed copy repositoryId "Drafts").ItemId, Is.EqualTo replacement.ItemId)

                    if renameRestart then
                        let moved = liveItemNamed copy repositoryId "Z"
                        Assert.That(moved.Namespace.Value.Parent.ItemId, Is.EqualTo(Some replacement.ItemId))
                        Assert.That(moved.ItemId, Is.EqualTo (liveItemNamed copyA repositoryId "Z").ItemId)
                        Assert.That(moved.ItemId, Is.Not.EqualTo saved.ItemId)
                    elif sameName then
                        Assert.That((childOf replacement.ItemId).ItemId, Is.Not.EqualTo saved.ItemId)
                    else
                        Assert.That((liveItemNamed copy repositoryId "other.txt").Namespace.Value.Parent.ItemId, Is.EqualTo(Some replacement.ItemId))
        }

    /// A replacement can be renamed away with its own file or deleted before the original parent returns.
    [<TestCase(true, false); TestCase(false, false); TestCase(false, true)>]
    let DeletedLocationReplacementLeaves (renamed: bool) (emptyDirectory: bool) = replacementLeavesAsync renamed emptyDirectory "sibling"

    /// Both parents can own distinct children with the same name. Replay also runs capture after a failed path update.
    [<TestCase("file"); TestCase("directory"); TestCase("restart")>]
    let DeletedLocationReplacementRecovery (scenario: string) = replacementLeavesAsync true (scenario = "directory") scenario

    /// Edits follow the original item. Pending children of the live replacement stay under that replacement.
    [<TestCase("edit"); TestCase("populated")>]
    let DeletedLocationReplacementOwnership (scenario: string) = replacementLeavesAsync true (scenario = "populated") scenario

    /// A prepared rename of the live child must replay before the original parent returns.
    [<Test>]
    let DeletedLocationChildRenameRestart () = replacementLeavesAsync true true "rename-restart"

    /// A file took the deleted directory's name. Stop B after the rename on disk but before SQLite records it.
    /// A fresh CLI must find the retained child without creating it again or overwriting A's file.
    [<Test>]
    let InterruptedDeletedLocationCreation () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "retained-child"
            use proxy = createdProxy
            let! originals, name = deleteLocationAsync copyA copyB repositoryId proxy false
            let parent = Array.exactlyOne originals
            let occupant = "A took the name"
            let child = "B kept the child"
            File.WriteAllText(Path.Combine(copyA, "Library", name), occupant)
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let incoming = liveItemNamed copyA repositoryId name
            File.WriteAllText(Path.Combine(copyB, "Library", name, "new.txt"), child)

            // Only the rewrite of the local child's path should fail. Its saved receipt must survive.
            let originalPath = $"Library/{name}/new.txt"

            localSql
                copyB
                $"CREATE TRIGGER interrupt_retained_path BEFORE UPDATE OF operation_json ON library_operations WHEN OLD.direction='local' AND instr(NEW.operation_json,'Library/{name}.conflict-')>0 AND instr(OLD.operation_json,'Library/{name}.conflict-')=0 BEGIN SELECT RAISE(ABORT,'retained path interrupted'); END;"
            |> ignore

            let! stopped = runGraceAsync copyB proxy.BaseAddress (syncCommand "run")
            Assert.That(stopped.ExitCode, Is.Not.Zero, stopped.StandardOutput + stopped.StandardError)
            let pending = localSaves copyB repositoryId |> Array.exactlyOne
            Assert.That(pending.SourcePath, Is.EqualTo originalPath)
            Assert.That(pending.Terminal, Is.False)
            let accepted = pending.Receipt.Value.Change.Value.Item
            let provisional = conflictCopyName name pending.OperationId
            Assert.That(File.ReadAllText(Path.Combine(copyB, "Library", provisional, "new.txt")), Is.EqualTo child)
            localSql copyB "DROP TRIGGER interrupt_retained_path;" |> ignore

            let! _ = requireGraceSuccessAsync copyB proxy.BaseAddress (syncCommand "run")
            let! _ = requireGraceSuccessAsync copyA proxy.BaseAddress (syncCommand "run")
            let finished = localSaves copyB repositoryId |> Array.exactlyOne
            Assert.That(finished.OperationId, Is.EqualTo pending.OperationId)
            Assert.That(finished.Receipt, Is.EqualTo pending.Receipt)
            Assert.That(finished.Terminal, Is.True)

            let restored =
                Grace.CLI.LibraryLocalState.readItems (localDb copyA) repositoryId
                |> Array.find (fun item -> item.ItemId = parent.ItemId)

            let restoredName = restored.Namespace.Value.Name
            Assert.That(restoredName, Is.EqualTo provisional)
            let files = [| name, occupant; $"{restoredName}/new.txt", child |]
            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] files [| restoredName |]

            for copy in [| copyA; copyB |] do
                Assert.That((liveItemNamed copy repositoryId name).ItemId, Is.EqualTo incoming.ItemId)
                Assert.That((liveItemNamed copy repositoryId restoredName).ItemId, Is.EqualTo parent.ItemId)
                let saved = liveItemNamed copy repositoryId "new.txt"
                Assert.That(saved.ItemId, Is.EqualTo accepted.ItemId)
                Assert.That(saved.Namespace.Value.Parent.ItemId, Is.EqualTo(Some parent.ItemId))
        }

    /// Issue #1687. Only API callers send Move. The same refusal must leave the source and deleted parent alone.
    [<Test>]
    let DeletedLocationMove () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! copyA, copyB, repositoryId, createdProxy = enableCopiesAsync "deleted-move"
            use proxy = createdProxy
            File.WriteAllText(Path.Combine(copyA, "Library", "stay.txt"), "unchanged")
            let! folders, _ = deleteLocationAsync copyA copyB repositoryId proxy false
            let source = liveItemNamed copyB repositoryId "stay.txt"
            let move = Parameters.Library.SubmitLibraryChangeParameters()
            move.OwnerId <- ownerId
            move.OrganizationId <- organizationId
            move.RepositoryId <- repositoryId.ToString("D")
            move.OperationId <- Guid.NewGuid()
            move.ItemId <- Nullable source.ItemId
            move.ItemKind <- source.ItemKind
            move.ChangeKind <- ChangeKind.Move
            move.NamespacePrecondition <- Some { ItemId = source.ItemId; ExpectedNamespaceVersion = source.Namespace.Value.NamespaceVersion }
            move.DestinationParent <- Some { Kind = "item"; LibraryPath = None; ItemId = Some folders[0].ItemId }
            move.CorrelationId <- generateCorrelationId ()

            /// Send the identical request again to check the permanent refusal.
            let submit () =
                task {
                    use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent move)
                    return! requireReturnValueAsync<LibraryOperationReceiptDto> response
                }

            let! refused = submit ()
            Assert.That(refused.ReasonCode, Is.EqualTo(Some RejectionReason.ItemTombstoned))
            Assert.That(refused.Change.IsNone, Is.True)
            let! again = submit ()
            Assert.That(again, Is.EqualTo refused)

            for copy in [| copyA; copyB |] do
                let! _ = requireGraceSuccessAsync copy proxy.BaseAddress (syncCommand "run")
                Assert.That(liveItemNamed copy repositoryId "stay.txt", Is.EqualTo source)

                let deleted =
                    Grace.CLI.LibraryLocalState.readItems (localDb copy) repositoryId
                    |> Array.find (fun item -> item.ItemId = folders[0].ItemId)

                Assert.That(deleted.Tombstone.IsSome, Is.True)

            do! requireConvergedAsync proxy.BaseAddress [| copyA; copyB |] [| "stay.txt", "unchanged" |] [||]
        }
