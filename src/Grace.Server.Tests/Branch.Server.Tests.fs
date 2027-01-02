namespace Grace.Server.Tests

open Azure.Storage.Blobs.Models
open Azure.Storage.Blobs.Specialized
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Client.Configuration
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Shared.Validation
open Grace.Shared.Validation.Errors
open Grace.Types
open Grace.Types.Annotation
open Grace.Types.Common
open Grace.Types.PersonalAccessToken
open Grace.Types.Reference
open Grace.Types.Visibility
open NodaTime
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks

/// Groups shared helpers for branch server test helpers.
module BranchServerTestHelpers =
    /// Redirect both console APIs to the caller's writer for one CLI invocation.
    let internal runGraceCommandWithWriter (writer: StringWriter) args =
        // The CLI creates its progress display once and keeps the console it finds then. Create it before the console is
        // replaced, or every later command in this process would write its progress to this method's closed writer.
        GC.KeepAlive Grace.CLI.Common.progress

        let originalOut = Console.Out
        let originalConsole = AnsiConsole.Console

        try
            Console.SetOut(writer)
            let settings = AnsiConsoleSettings()
            settings.Out <- AnsiConsoleOutput(writer)
            AnsiConsole.Console <- AnsiConsole.Create(settings)
            let exitCode = Grace.CLI.Tests.TestUserDirectory.runMain args
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalConsole

    /// Runs one public Grace CLI command while capturing its standard output.
    let runGraceCommandWithCapturedStdout args =
        use writer = new StringWriter()
        runGraceCommandWithWriter writer args

    /// Asserts ok for integration responses.
    let assertOk (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
        }

    /// Asserts bad request grace error for integration responses.
    let assertBadRequestGraceError (expectedError: string) (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(expectedError))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Asserts the not-found answer a missing or hidden Organization, Repository or Branch gets (#1117).
    let private assertEntityNotFound (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), body)
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(Grace.Server.Security.EntityNotFound.Message))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Builds an authenticated test client for a specific Grace user id.
    let createClientWithUserId (userId: string) =
        let client = new HttpClient(BaseAddress = Client.BaseAddress, Timeout = Client.Timeout)
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Grants a repository-scoped role to a test user.
    let grantRepositoryRoleAsync repositoryId principalId roleId =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- "repo"
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/grant-role", createJsonContent parameters)
            do! assertOk response
        }

    /// Grants a branch-scoped role to a test user.
    let grantBranchRoleAsync repositoryId branchId principalId roleId =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- "branch"
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/grant-role", createJsonContent parameters)
            do! assertOk response
        }

    /// Creates an isolated repository for branch visibility route tests.
    let createRepositoryAsync repositoryNamePrefix =
        task {
            let repositoryId = $"{Guid.NewGuid()}"
            let parameters = Parameters.Repository.CreateRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.RepositoryName <- $"{repositoryNamePrefix}{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/create", createJsonContent parameters)
            do! assertOk response
            return repositoryId
        }

    /// Sets repository visibility through the public route.
    let setRepositoryVisibilityAsync repositoryId visibility =
        task {
            let parameters = Parameters.Repository.SetRepositoryVisibilityParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.Visibility <- visibility
            parameters.CorrelationId <- generateCorrelationId ()

            do! grantRepositoryRoleAsync repositoryId testUserId "RepositoryAdmin"

            let! response = Client.PostAsync("/repository/setVisibility", createJsonContent parameters)
            do! assertOk response
        }

    /// Builds get branch parameters for route calls.
    let getBranchParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Branch.GetBranchParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Gets branch from the running test server.
    let getBranchAsync (repositoryId: string) (branchId: string) =
        task {
            let! response = Client.PostAsync("/branch/get", createJsonContent (getBranchParameters repositoryId branchId))
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> response
            return returnValue.ReturnValue
        }

    /// Waits for for branch to become observable in the test host.
    let waitForBranchAsync (repositoryId: string) (branchId: string) =
        task {
            let timeoutAt = DateTime.UtcNow.AddSeconds(15.0)
            let mutable branch = None
            let mutable lastBody = String.Empty
            let mutable lastStatus = HttpStatusCode.OK

            while branch.IsNone && DateTime.UtcNow < timeoutAt do
                let! response = Client.PostAsync("/branch/get", createJsonContent (getBranchParameters repositoryId branchId))
                let! body = response.Content.ReadAsStringAsync()
                lastBody <- body
                lastStatus <- response.StatusCode

                if response.StatusCode = HttpStatusCode.OK then
                    let returnValue = deserialize<GraceReturnValue<Branch.BranchDto>> body
                    branch <- Some returnValue.ReturnValue
                else
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            match branch with
            | Some branch -> return branch
            | None ->
                Assert.Fail($"Timed out waiting for branch {branchId} in repository {repositoryId}. Last status: {lastStatus}; body: {lastBody}")
                return Unchecked.defaultof<Branch.BranchDto>
        }

    /// Builds a deterministic branch for integration setup fixture for the server integration branch assertions.
    let createBranchAsync (repositoryId: string) (parentBranch: Branch.BranchDto) (branchName: string) =
        task {
            let branchId = $"{Guid.NewGuid()}"
            let parameters = Parameters.Branch.CreateBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.BranchName <- branchName
            parameters.ParentBranchId <- $"{parentBranch.BranchId}"
            parameters.ParentBranchName <- $"{parentBranch.BranchName}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/create", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<string>> response

            Assert.That(returnValue.Properties.ContainsKey(nameof BranchId), Is.True)

            let returnedBranchProperty = returnValue.Properties[nameof BranchId]

            let returnedBranchId = Grace.Server.Tests.Common.requireGuidProperty (nameof BranchId) returnedBranchProperty

            Assert.That(returnedBranchId, Is.EqualTo(Guid.Parse(branchId)))

            return! waitForBranchAsync repositoryId branchId
        }

    /// Creates a branch with optional visibility and ownership route inputs.
    let createBranchWithVisibilityAsync (client: HttpClient) (repositoryId: string) (parentBranch: Branch.BranchDto) (branchName: string) visibility ownership =
        task {
            let branchId = $"{Guid.NewGuid()}"
            let parameters = Parameters.Branch.CreateBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.BranchName <- branchName
            parameters.ParentBranchId <- $"{parentBranch.BranchId}"
            parameters.ParentBranchName <- $"{parentBranch.BranchName}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.Visibility <- visibility
            parameters.Ownership <- ownership
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/branch/create", createJsonContent parameters)
            do! assertOk response

            return branchId
        }

    /// Gets branch response through the supplied test client.
    let getBranchResponseAsync (client: HttpClient) repositoryId branchId =
        client.PostAsync("/branch/get", createJsonContent (getBranchParameters repositoryId branchId))

    /// Gets branch response by branch name through the supplied test client.
    let getBranchByNameResponseAsync (client: HttpClient) repositoryId branchName =
        let parameters = Parameters.Branch.GetBranchParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchName <- branchName
        parameters.CorrelationId <- generateCorrelationId ()

        client.PostAsync("/branch/get", createJsonContent parameters)

    /// Posts a branch id scoped query route through the supplied test client.
    let postBranchIdRouteAsync (client: HttpClient) (route: string) repositoryId branchId =
        let parameters = Parameters.Branch.GetBranchParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()

        client.PostAsync(route, createJsonContent parameters)

    /// Posts a branch reference-list query route through the supplied test client.
    let postBranchReferencesRouteAsync (client: HttpClient) (route: string) repositoryId branchId =
        let parameters = Parameters.Branch.GetReferencesParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- branchId
        parameters.MaxCount <- 10
        parameters.CorrelationId <- generateCorrelationId ()

        client.PostAsync(route, createJsonContent parameters)

    /// Posts a branch reference-list query route with an explicit max count through the supplied test client.
    let postBranchReferencesRouteWithMaxCountAsync (client: HttpClient) (route: string) repositoryId branchId maxCount =
        let parameters = Parameters.Branch.GetReferencesParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- branchId
        parameters.MaxCount <- maxCount
        parameters.CorrelationId <- generateCorrelationId ()

        client.PostAsync(route, createJsonContent parameters)

    /// Posts a direct branch reference lookup through the supplied test client.
    let postBranchReferenceLookupAsync (client: HttpClient) repositoryId branchId referenceId =
        let parameters = Parameters.Branch.GetReferenceParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- branchId
        parameters.ReferenceId <- referenceId
        parameters.CorrelationId <- generateCorrelationId ()

        client.PostAsync("/branch/getReference", createJsonContent parameters)

    /// Posts a branch version route through the supplied test client.
    let postBranchVersionRouteAsync (client: HttpClient) repositoryId branchId =
        let parameters = Parameters.Branch.GetBranchVersionParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()

        client.PostAsync("/branch/getVersion", createJsonContent parameters)

    /// Gets repository branches through the supplied test client.
    let getRepositoryBranchesWithClientAsync (client: HttpClient) repositoryId =
        task {
            let parameters = Parameters.Repository.GetBranchesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.MaxCount <- 100
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/repository/getBranches", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto array>> response
            return returnValue.ReturnValue
        }

    /// Gets a limited repository branch list through the supplied test client.
    let getRepositoryBranchesWithLimitAsync (client: HttpClient) repositoryId maxCount =
        task {
            let parameters = Parameters.Repository.GetBranchesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.MaxCount <- maxCount
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/repository/getBranches", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto array>> response
            return returnValue.ReturnValue
        }

    /// Gets repository branches by branch id through the supplied test client.
    let getRepositoryBranchesByBranchIdWithClientAsync (client: HttpClient) repositoryId branchIds =
        task {
            let parameters = Parameters.Repository.GetBranchesByBranchIdParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchIds <- branchIds
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/repository/getBranchesByBranchId", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto array>> response
            return returnValue.ReturnValue
        }

    /// Gets repository branches from the running test server.
    let getRepositoryBranchesAsync (repositoryId: string) =
        task {
            let parameters = Parameters.Repository.GetBranchesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.MaxCount <- 100
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/getBranches", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto array>> response
            return returnValue.ReturnValue
        }

    /// Gets selected repository branches through the persisted-identity query route.
    let getRepositoryBranchesByIdAsync (repositoryId: string) (branchIds: BranchId array) =
        task {
            let parameters = Parameters.Repository.GetBranchesByBranchIdParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchIds <- branchIds
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/getBranchesByBranchId", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto array>> response
            return returnValue.ReturnValue
        }

    /// Saves branch through the branch test routes.
    let saveBranchAsync (repositoryId: string) (branch: Branch.BranchDto) =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
            parameters.Sha256Hash <- $"{branch.BasedOn.Sha256Hash}"
            parameters.Message <- "Hosted branch lifecycle route proof save"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/save", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<string>> response

            Assert.That(returnValue.Properties.ContainsKey(nameof BranchId), Is.True)
            Assert.That(returnValue.Properties.ContainsKey(nameof RepositoryId), Is.True)

            return returnValue
        }

    /// Saves branch through the supplied authenticated client.
    let saveBranchWithClientAsync (client: HttpClient) (repositoryId: string) (branch: Branch.BranchDto) =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
            parameters.Sha256Hash <- $"{branch.BasedOn.Sha256Hash}"
            parameters.Message <- "Hosted private branch visibility proof save"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/branch/save", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<string>> response

            Assert.That(returnValue.Properties.ContainsKey(nameof BranchId), Is.True)
            Assert.That(returnValue.Properties.ContainsKey(nameof RepositoryId), Is.True)

            return returnValue
        }

    /// Gets branch references from the running test server.
    let getBranchReferencesAsync (repositoryId: string) (branchId: string) =
        task {
            let parameters = Parameters.Branch.GetReferencesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.MaxCount <- 10
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/getReferences", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Reference.ReferenceDto array>> response
            return returnValue.ReturnValue
        }

    /// Gets branch version from the running test server.
    let getBranchVersionAsync (repositoryId: string) (branchId: string) =
        task {
            let parameters = Parameters.Branch.GetBranchVersionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/getVersion", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Guid array>> response
            return returnValue.ReturnValue
        }

    /// Defines sHA256 hex behavior for the surrounding tests used by the server integration branch scenario.
    let sha256Hex (bytes: byte array) = SHA256.HashData(bytes) |> fun hash -> byteArrayToString (hash.AsSpan())

    /// Defines bLAKE3 hex behavior for the surrounding tests used by the server integration branch scenario.
    let blake3Hex (bytes: byte array) = ContentAddress.computeBlake3Hex bytes

    /// Builds a deterministic root directory version for integration setup fixture for the server integration branch assertions.
    let createRootDirectoryVersion (repositoryId: string) (fileVersion: FileVersion) =
        let entries =
            [|
                DirectoryVersionPreimageEntry.File fileVersion.RelativePath fileVersion.Size fileVersion.Blake3Hash fileVersion.Sha256Hash
            |]

        let sha256Hash = computeSha256ForDirectoryEntries (RelativePath "/") entries
        let blake3Hash = computeBlake3ForDirectory (RelativePath "/") entries

        Grace.Types.Common.DirectoryVersion.CreateWithHashes
            (Guid.NewGuid())
            (Guid.Parse ownerId)
            (Guid.Parse organizationId)
            (Guid.Parse repositoryId)
            "/"
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>())
            (List<FileVersion>([ fileVersion ]))
            fileVersion.Size

    /// Builds a deterministic directory version with file for integration setup fixture for the server integration branch assertions.
    let createDirectoryVersionWithFile (repositoryId: string) (relativePath: RelativePath) (fileVersion: FileVersion) =
        let entries =
            [|
                DirectoryVersionPreimageEntry.File fileVersion.RelativePath fileVersion.Size fileVersion.Blake3Hash fileVersion.Sha256Hash
            |]

        let sha256Hash = computeSha256ForDirectoryEntries relativePath entries
        let blake3Hash = computeBlake3ForDirectory relativePath entries

        Grace.Types.Common.DirectoryVersion.CreateWithHashes
            (Guid.NewGuid())
            (Guid.Parse ownerId)
            (Guid.Parse organizationId)
            (Guid.Parse repositoryId)
            relativePath
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>())
            (List<FileVersion>([ fileVersion ]))
            fileVersion.Size

    /// Normalizes d directory size for hash for stable assertions.
    let private normalizedDirectorySizeForHash (directoryVersion: Grace.Types.Common.DirectoryVersion) =
        if directoryVersion.Size = Constants.InitialDirectorySize then
            0L
        else
            directoryVersion.Size

    let createDirectoryVersion
        (directoryVersionId: DirectoryVersionId)
        (repositoryId: string)
        (relativePath: RelativePath)
        (childDirectoryVersions: Grace.Types.Common.DirectoryVersion seq)
        =
        let childDirectoryVersions = childDirectoryVersions |> Seq.toArray

        let childDirectoryIds =
            childDirectoryVersions
            |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)

        let entries =
            childDirectoryVersions
            |> Seq.map (fun directoryVersion ->
                DirectoryVersionPreimageEntry.Directory
                    directoryVersion.RelativePath
                    (normalizedDirectorySizeForHash directoryVersion)
                    directoryVersion.Blake3Hash
                    directoryVersion.Sha256Hash)
            |> Seq.toArray

        let sha256Hash = computeSha256ForDirectoryEntries relativePath entries
        let blake3Hash = computeBlake3ForDirectory relativePath entries

        Grace.Types.Common.DirectoryVersion.CreateWithHashes
            directoryVersionId
            (Guid.Parse ownerId)
            (Guid.Parse organizationId)
            (Guid.Parse repositoryId)
            relativePath
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>(childDirectoryIds))
            (List<FileVersion>())
            Constants.InitialDirectorySize

    /// Defines gzip bytes behavior for the surrounding tests used by the server integration branch scenario.
    let gzipBytes (bytes: byte array) =
        use compressed = new MemoryStream()
        use gzipStream = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen = true)
        gzipStream.Write(bytes, 0, bytes.Length)
        gzipStream.Dispose()
        compressed.ToArray()

    /// Gets the hosted object-storage client for one repository-scoped file version.
    let getFileObjectBlockBlobClientAsync repositoryId (fileVersion: FileVersion) =
        task {
            let parameters = Parameters.Storage.GetUploadMetadataForFilesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.FileVersions <- [| fileVersion |]
            parameters.CorrelationId <- generateCorrelationId ()

            let! uploadResponse = Client.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent parameters)
            do! assertOk uploadResponse
            let! uploadMetadata = deserializeContent<GraceReturnValue<List<Parameters.Storage.UploadMetadata>>> uploadResponse
            let metadata = uploadMetadata.ReturnValue |> Seq.exactlyOne
            return BlockBlobClient(metadata.BlobUriWithSasToken)
        }

    /// Gets an Azurite account-key client so hosted tests can observe object existence independently of upload-only SAS permissions.
    let getFileObjectAzuriteBlockBlobClientAsync repositoryId (fileVersion: FileVersion) =
        task {
            let! uploadClient = getFileObjectBlockBlobClientAsync repositoryId fileVersion
            let uploadUri = uploadClient.Uri

            let pathSegments = uploadUri.AbsolutePath.Trim('/').Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)

            let isPathStyleAzurite =
                uploadUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || IPAddress.TryParse(uploadUri.Host) |> fst

            if not isPathStyleAzurite || pathSegments.Length < 3 then
                invalidOp "Hosted file-object observation requires an Azurite path-style upload URI."

            let accountName = pathSegments[0]
            let containerName = pathSegments[1]
            let objectKey = String.Join('/', pathSegments[2..])
            let blobEndpoint = $"{uploadUri.Scheme}://{uploadUri.Authority}/{accountName}"

            let connectionString =
                $"DefaultEndpointsProtocol={uploadUri.Scheme};AccountName={accountName};AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint={blobEndpoint};"

            let containerClient = Azure.Storage.Blobs.BlobContainerClient(connectionString, containerName)
            return containerClient.GetBlockBlobClient(objectKey)
        }

    /// Uploads file to object storage through storage test infrastructure.
    let uploadFileToObjectStorageAsync repositoryId (payload: byte array) (fileVersion: FileVersion) =
        task {
            let! blockBlobClient = getFileObjectBlockBlobClientAsync repositoryId fileVersion

            use payloadStream = new MemoryStream(gzipBytes payload, writable = false)

            let uploadOptions = BlobUploadOptions()
            uploadOptions.HttpHeaders <- BlobHttpHeaders(ContentEncoding = "gzip")

            let! response = blockBlobClient.UploadAsync(payloadStream, uploadOptions)
            Assert.That(response.GetRawResponse().Status, Is.EqualTo(int HttpStatusCode.Created))
        }

    /// Test setup stages reusable content on the Repository's initial Branch.
    let stagingBranchId repositoryId =
        task {
            match Array.tryFindIndex ((=) repositoryId) repositoryIds with
            | Some index -> return repositoryDefaultBranchIds[index]
            | None ->
                let parameters = getBranchParameters repositoryId String.Empty
                parameters.BranchName <- Constants.InitialBranchName
                use! response = Client.PostAsync("/branch/get", createJsonContent parameters)
                do! assertOk response
                let! result = deserializeContent<GraceReturnValue<Branch.BranchDto>> response
                return string result.ReturnValue.BranchId
        }

    /// Saves directory version through the branch test routes.
    let private saveDirectoryVersionAsync repositoryId (directoryVersion: Grace.Types.Common.DirectoryVersion) =
        task {
            let! branchId = stagingBranchId repositoryId
            let parameters = Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(BranchId = branchId)
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()
            parameters.DirectoryVersions.Add(directoryVersion)

            let! response = Client.PostAsync("/directory/saveDirectoryVersions", createJsonContent parameters)
            do! assertOk response
        }

    /// Saves directory versions through the branch test routes.
    let saveDirectoryVersionsAsync repositoryId (directoryVersions: Grace.Types.Common.DirectoryVersion seq) =
        task {
            let! branchId = stagingBranchId repositoryId
            let parameters = Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(BranchId = branchId)
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            for directoryVersion in directoryVersions do
                parameters.DirectoryVersions.Add(directoryVersion)

            let! response = Client.PostAsync("/directory/saveDirectoryVersions", createJsonContent parameters)
            do! assertOk response
        }

    /// Saves reference response through the branch test routes.
    let saveReferenceResponseAsync repositoryId (branch: Branch.BranchDto) directoryVersionId sha256Hash =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- directoryVersionId
            parameters.Sha256Hash <- sha256Hash
            parameters.Message <- "Root hash hydration route proof save"
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/save", createJsonContent parameters)
        }

    /// Saves reference response through the supplied authenticated client.
    let saveReferenceWithClientResponseAsync (client: HttpClient) repositoryId (branch: Branch.BranchDto) directoryVersionId sha256Hash =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- directoryVersionId
            parameters.Sha256Hash <- sha256Hash
            parameters.Message <- "Private hash ownership proof save"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/branch/save", createJsonContent parameters)
        }

    /// Defines assign reference response behavior for the surrounding tests used by the server integration branch scenario.
    let assignReferenceResponseAsync repositoryId (branch: Branch.BranchDto) directoryVersionId sha256Hash =
        task {
            let parameters = Parameters.Branch.AssignParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- directoryVersionId
            parameters.Sha256Hash <- sha256Hash
            parameters.Message <- "Root hash hydration route proof assign"
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/assign", createJsonContent parameters)
        }

    /// Saves reference by BLAKE3 response through the branch test routes.
    let saveReferenceByBlake3ResponseAsync repositoryId (branch: Branch.BranchDto) directoryVersionId blake3Hash =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- directoryVersionId
            parameters.Blake3Hash <- blake3Hash
            parameters.Message <- "BLAKE3 root locator route proof save"
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/save", createJsonContent parameters)
        }

    /// Saves reference by SHA and BLAKE3 response through the branch test routes.
    let saveReferenceByShaAndBlake3ResponseAsync repositoryId (branch: Branch.BranchDto) sha256Hash blake3Hash =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.Sha256Hash <- sha256Hash
            parameters.Blake3Hash <- blake3Hash
            parameters.Message <- "Mixed hash locator route proof save"
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/save", createJsonContent parameters)
        }

    /// Builds a deterministic reference by BLAKE3 response for integration setup fixture for the server integration branch assertions.
    let createReferenceByBlake3ResponseAsync (endpoint: string) repositoryId (branch: Branch.BranchDto) blake3Hash =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.Blake3Hash <- blake3Hash
            parameters.Message <- "Ambiguous BLAKE3 root locator route proof"
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync(endpoint, createJsonContent parameters)
        }

    /// Builds a Commit request with a caller-owned reference identity for ambiguous BLAKE3 root validation.
    let commitReferenceByBlake3ResponseAsync repositoryId (branch: Branch.BranchDto) blake3Hash =
        task {
            let parameters = Parameters.Branch.CommitReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.Blake3Hash <- blake3Hash
            parameters.Message <- "Ambiguous BLAKE3 root locator route proof"
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/commit", createJsonContent parameters)
        }

    /// Defines assign reference by BLAKE3 response behavior for the surrounding tests used by the server integration branch scenario.
    let assignReferenceByBlake3ResponseAsync repositoryId (branch: Branch.BranchDto) directoryVersionId blake3Hash =
        task {
            let parameters = Parameters.Branch.AssignParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- directoryVersionId
            parameters.Blake3Hash <- blake3Hash
            parameters.Message <- "BLAKE3 root locator route proof assign"
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/assign", createJsonContent parameters)
        }

    /// Lists contents by SHA and BLAKE3 hash response from the running test server.
    let listContentsByShaAndBlake3HashResponseAsync repositoryId (branch: Branch.BranchDto) sha256Hash blake3Hash =
        task {
            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Sha256Hash <- sha256Hash
            parameters.Blake3Hash <- blake3Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/listContents", createJsonContent parameters)
        }

    /// Lists contents by SHA hash through the supplied authenticated client.
    let listContentsByShaHashWithClientResponseAsync (client: HttpClient) repositoryId (branch: Branch.BranchDto) sha256Hash =
        task {
            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Sha256Hash <- sha256Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/branch/listContents", createJsonContent parameters)
        }

    /// Lists contents by BLAKE3 hash through the supplied authenticated client.
    let listContentsByBlake3HashWithClientResponseAsync (client: HttpClient) repositoryId (branch: Branch.BranchDto) blake3Hash =
        task {
            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Blake3Hash <- blake3Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/branch/listContents", createJsonContent parameters)
        }

    /// Gets version by SHA and BLAKE3 hash response from the running test server.
    let getVersionByShaAndBlake3HashResponseAsync repositoryId (branch: Branch.BranchDto) sha256Hash blake3Hash =
        task {
            let parameters = Parameters.Branch.GetBranchVersionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Sha256Hash <- sha256Hash
            parameters.Blake3Hash <- blake3Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/getVersion", createJsonContent parameters)
        }

    /// Gets version by SHA hash through the supplied authenticated client.
    let getVersionByShaHashWithClientResponseAsync (client: HttpClient) repositoryId (branch: Branch.BranchDto) sha256Hash =
        task {
            let parameters = Parameters.Branch.GetBranchVersionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Sha256Hash <- sha256Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/branch/getVersion", createJsonContent parameters)
        }

    /// Gets version by ReferenceId through the supplied authenticated client.
    let getVersionByReferenceIdWithClientResponseAsync (client: HttpClient) repositoryId (branch: Branch.BranchDto) referenceId =
        task {
            let parameters = Parameters.Branch.GetBranchVersionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- $"{referenceId}"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/branch/getVersion", createJsonContent parameters)
        }

    /// Gets recursive size by SHA256 hash response from the running test server.
    let getRecursiveSizeBySha256HashResponseAsync repositoryId (branch: Branch.BranchDto) sha256Hash =
        task {
            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Sha256Hash <- sha256Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/getRecursiveSize", createJsonContent parameters)
        }

    /// Gets recursive size by SHA hash through the supplied authenticated client.
    let getRecursiveSizeByShaHashWithClientResponseAsync (client: HttpClient) repositoryId (branch: Branch.BranchDto) sha256Hash =
        task {
            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Sha256Hash <- sha256Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/branch/getRecursiveSize", createJsonContent parameters)
        }

    /// Gets recursive size by BLAKE3 hash response from the running test server.
    let getRecursiveSizeByBlake3HashResponseAsync repositoryId (branch: Branch.BranchDto) blake3Hash =
        task {
            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Blake3Hash <- blake3Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/getRecursiveSize", createJsonContent parameters)
        }

    /// Gets recursive size by SHA and BLAKE3 hash response from the running test server.
    let getRecursiveSizeByShaAndBlake3HashResponseAsync repositoryId (branch: Branch.BranchDto) sha256Hash blake3Hash =
        task {
            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Sha256Hash <- sha256Hash
            parameters.Blake3Hash <- blake3Hash
            parameters.CorrelationId <- generateCorrelationId ()

            return! Client.PostAsync("/branch/getRecursiveSize", createJsonContent parameters)
        }

    /// Enables assign for branch route tests.
    let enableAssignAsync repositoryId (branch: Branch.BranchDto) =
        task {
            let parameters = Parameters.Branch.EnableFeatureParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Enabled <- true
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/enableAssign", createJsonContent parameters)
            do! assertOk response
        }

    /// Enables commit for branch route tests.
    let enableCommitAsync repositoryId (branch: Branch.BranchDto) =
        task {
            let parameters = Parameters.Branch.EnableFeatureParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Enabled <- true
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/enableCommit", createJsonContent parameters)
            do! assertOk response
        }

    /// Enables promotion for branch route tests.
    let enablePromotionAsync repositoryId (branch: Branch.BranchDto) =
        task {
            let parameters = Parameters.Branch.EnableFeatureParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Enabled <- true
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/enablePromotion", createJsonContent parameters)
            do! assertOk response
        }

    /// Uploads one synthetic text file and returns its FileVersion.
    let uploadTextFileAsync (repositoryId: string) (relativePath: string) (content: string) =
        task {
            let contentBytes = Encoding.UTF8.GetBytes(content)

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath relativePath)
                    (sha256Hex contentBytes)
                    (blake3Hex contentBytes)
                    String.Empty
                    false
                    (int64 contentBytes.Length)

            do! uploadFileToObjectStorageAsync repositoryId contentBytes fileVersion
            return fileVersion
        }

    /// Saves a root DirectoryVersion holding exactly `files` and returns it.
    let saveRootWithFilesAsync (repositoryId: string) (files: FileVersion list) =
        task {
            let entries =
                files
                |> List.map (fun file -> DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)
                |> List.toArray

            let root =
                Grace.Types.Common.DirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    (Guid.Parse ownerId)
                    (Guid.Parse organizationId)
                    (Guid.Parse repositoryId)
                    Constants.RootDirectoryPath
                    (computeSha256ForDirectoryEntries Constants.RootDirectoryPath entries)
                    (computeBlake3ForDirectory Constants.RootDirectoryPath entries)
                    (List<DirectoryVersionId>())
                    (List<FileVersion>(files))
                    (files |> List.sumBy (fun file -> file.Size))

            do! saveDirectoryVersionsAsync repositoryId [ root ]
            return root
        }

    /// Posts one Reference-creating request for `root` on `branch` to `route` (`/branch/assign` or `/branch/commit`)
    /// and returns the new ReferenceId.
    let createRootReferenceAsync (repositoryId: string) (route: string) (branch: Branch.BranchDto) (root: Grace.Types.Common.DirectoryVersion) =
        task {
            let referenceId = Guid.NewGuid()

            let parameters: Parameters.Branch.BranchParameters =
                if route = "/branch/assign" then
                    Parameters.Branch.AssignParameters(
                        ReferenceId = referenceId,
                        DirectoryVersionId = root.DirectoryVersionId,
                        Sha256Hash = root.Sha256Hash,
                        Message = "Promotion base route proof"
                    )
                else
                    Parameters.Branch.CommitReferenceParameters(
                        ReferenceId = referenceId,
                        DirectoryVersionId = root.DirectoryVersionId,
                        Sha256Hash = root.Sha256Hash,
                        Message = "Promotion base route proof"
                    )

            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.CorrelationId <- generateCorrelationId ()

            // The concrete type is serialized, so every derived property reaches the server.
            let content =
                match parameters with
                | :? Parameters.Branch.AssignParameters as assign -> createJsonContent assign
                | other -> createJsonContent (other :?> Parameters.Branch.CommitReferenceParameters)

            let! response = Client.PostAsync(route, content)
            do! assertOk response
            return referenceId
        }

    /// Builds a /branch/promote request that promotes `root` from `source` into `receiving`, naming `basedOn` as the
    /// receiving Branch's Promotion the source's work started from.
    let promoteParameters
        (repositoryId: string)
        (receiving: Branch.BranchDto)
        (source: Branch.BranchDto)
        (basedOn: ReferenceId)
        (referenceId: ReferenceId)
        (root: Grace.Types.Common.DirectoryVersion)
        =
        Parameters.Branch.PromoteParameters(
            OwnerId = ownerId,
            OrganizationId = organizationId,
            RepositoryId = repositoryId,
            BranchId = $"{receiving.BranchId}",
            ReferenceId = referenceId,
            DirectoryVersionId = root.DirectoryVersionId,
            Sha256Hash = root.Sha256Hash,
            Message = "Promotion base route proof",
            SourceBranchId = source.BranchId,
            BasedOn = basedOn,
            CorrelationId = generateCorrelationId ()
        )

    /// Posts one /branch/promote request and returns its status and body.
    let promoteAsync (parameters: Parameters.Branch.PromoteParameters) =
        task {
            let! response = Client.PostAsync("/branch/promote", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Reads one Reference on `branchId` through /branch/getReference.
    let getReferenceAsync (repositoryId: string) (branchId: BranchId) (referenceId: ReferenceId) =
        task {
            let parameters = Parameters.Branch.GetReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.ReferenceId <- $"{referenceId}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/getReference", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Reference.ReferenceDto>> response
            return returnValue.ReturnValue
        }

    /// A Promotion made the supported way, with the Branches and roots around it.
    type BasedPromotion =
        {
            /// The run-owned Branch that received the Promotion.
            Receiving: Branch.BranchDto
            /// The run-owned child of Receiving whose committed work was promoted.
            Source: Branch.BranchDto
            /// Receiving's Promotion that Source's work started from.
            BaseReferenceId: ReferenceId
            /// The root of BaseReferenceId.
            BaseRoot: Grace.Types.Common.DirectoryVersion
            /// The Promotion that the promote created.
            PromotionReferenceId: ReferenceId
            /// The root Source committed and promoted.
            PromotedRoot: Grace.Types.Common.DirectoryVersion
        }

    /// Builds a run-owned receiving Branch (a child of `main`) whose base Promotion holds `baseFiles`, creates a source
    /// child based on it, commits `baseFiles @ addedFiles` there, and promotes that commit into the receiving Branch
    /// with the source and base named. Assign gives the receiving Branch its base Promotion.
    let createBasedPromotionAsync (repositoryId: string) (label: string) (baseFiles: FileVersion list) (addedFiles: FileVersion list) =
        task {
            let! mainId = stagingBranchId repositoryId
            let! main = getBranchAsync repositoryId mainId
            let! receivingBranch = createBranchAsync repositoryId main $"{label}Receiving{Guid.NewGuid():N}"
            do! enablePromotionAsync repositoryId receivingBranch
            do! enableAssignAsync repositoryId receivingBranch

            let! baseRoot = saveRootWithFilesAsync repositoryId baseFiles
            let! baseReferenceId = createRootReferenceAsync repositoryId "/branch/assign" receivingBranch baseRoot
            let! receivingWithBase = getBranchAsync repositoryId $"{receivingBranch.BranchId}"

            let! source = createBranchAsync repositoryId receivingWithBase $"{label}Source{Guid.NewGuid():N}"
            Assert.That(source.BasedOn.ReferenceId, Is.EqualTo(baseReferenceId), "the source starts from the receiving Branch's base Promotion")

            let! promotedRoot = saveRootWithFilesAsync repositoryId (baseFiles @ addedFiles)
            let! _ = createRootReferenceAsync repositoryId "/branch/commit" source promotedRoot

            let promotionReferenceId = Guid.NewGuid()

            let! status, body = promoteAsync (promoteParameters repositoryId receivingWithBase source baseReferenceId promotionReferenceId promotedRoot)

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
            let! receiving = getBranchAsync repositoryId $"{receivingBranch.BranchId}"

            return
                {
                    Receiving = receiving
                    Source = source
                    BaseReferenceId = baseReferenceId
                    BaseRoot = baseRoot
                    PromotionReferenceId = promotionReferenceId
                    PromotedRoot = promotedRoot
                }
        }

    /// Add conflict.txt independently on both Branches so NoConflicts blocks this Promotion.
    let conflictingPromotionAsync (repository: string) (ct: Threading.CancellationToken) =
        task {
            let policy =
                Parameters.Repository.SetConflictResolutionPolicyParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repository,
                    ConflictResolutionPolicy = nameof ConflictResolutionPolicy.NoConflicts,
                    CorrelationId = generateCorrelationId ()
                )

            use! response = Client.PostAsync("/repository/setConflictResolutionPolicy", createJsonContent policy, ct)
            let! body = response.Content.ReadAsStringAsync ct
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
            let upload path content = uploadTextFileAsync repository path content
            let! theirs = upload "conflict.txt" $"theirs {repository}\n"
            let! receivingFile = upload "receiving.txt" $"receiving {repository}\n"
            let! promotion = createBasedPromotionAsync repository "Peer" [ receivingFile ] [ theirs ]
            let! mainId = stagingBranchId repository
            let! main = getBranchAsync repository mainId
            let! target = createBranchAsync repository main $"PeerTarget{Guid.NewGuid():N}"
            do! enablePromotionAsync repository target
            do! enableAssignAsync repository target
            let! ours = upload "conflict.txt" $"ours {repository}\n"
            let! targetRoot = saveRootWithFilesAsync repository [ ours ]
            let! assignedId = createRootReferenceAsync repository "/branch/assign" target targetRoot

            let pointer: PromotionSet.PromotionPointer =
                {
                    BranchId = promotion.Receiving.BranchId
                    ReferenceId = promotion.PromotionReferenceId
                    DirectoryVersionId = promotion.PromotedRoot.DirectoryVersionId
                }

            return target, pointer, assignedId, targetRoot.DirectoryVersionId
        }

    /// Saves branch reference through the branch test routes.
    let private saveBranchReferenceAsync repositoryId (branch: Branch.BranchDto) (directoryVersion: Grace.Types.Common.DirectoryVersion) =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- directoryVersion.DirectoryVersionId
            parameters.Sha256Hash <- $"{directoryVersion.Sha256Hash}"
            parameters.Message <- "Annotate route test save"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/save", createJsonContent parameters)
            do! assertOk response
        }

    /// Builds a deterministic annotatable reference for integration setup fixture for the server integration branch assertions.
    let createAnnotatableReferenceAsync repositoryId (parentBranch: Branch.BranchDto) =
        task {
            let! branch = createBranchAsync repositoryId parentBranch $"Annotate{Guid.NewGuid():N}"
            let relativePath = $"annotate/{Guid.NewGuid():N}/sample.fs"
            let content = $"let value = 42{Environment.NewLine}let other = value + 1{Environment.NewLine}"
            let contentBytes = Encoding.UTF8.GetBytes(content)

            let fileVersion =
                FileVersion.CreateWithHashes relativePath (sha256Hex contentBytes) (blake3Hex contentBytes) String.Empty false (int64 contentBytes.Length)

            do! uploadFileToObjectStorageAsync repositoryId contentBytes fileVersion

            let directoryVersion = createRootDirectoryVersion repositoryId fileVersion

            do! saveDirectoryVersionAsync repositoryId directoryVersion
            do! saveBranchReferenceAsync repositoryId branch directoryVersion

            let! savedBranch = getBranchAsync repositoryId $"{branch.BranchId}"
            return savedBranch, fileVersion, savedBranch.LatestSave.ReferenceId
        }

    /// Builds a deterministic dot root with child directory versions for integration setup fixture for the server integration branch assertions.
    let createDotRootWithChildDirectoryVersions repositoryId childRelativePath =
        let child = createDirectoryVersion (Guid.NewGuid()) repositoryId childRelativePath []
        let root = createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ child ]
        child, root

    /// Builds a deterministic slash root directory version for integration setup fixture for the server integration branch assertions.
    let createSlashRootDirectoryVersion repositoryId = createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath "/") []

    /// Builds a dot root and a newer child whose hashes share the root's 3-character prefix, from a fixed child path known to
    /// collide. Directory hashes depend only on paths and children, so the collision never depends on a random search.
    let private createDotRootWithChildPrefixCollision
        repositoryId
        childRelativePath
        algorithmName
        (hashOf: Grace.Types.Common.DirectoryVersion -> string)
        (excludedRootHashes: string seq)
        =
        let prefixLength = 3
        let child, root = createDotRootWithChildDirectoryVersions repositoryId childRelativePath
        let rootPrefix = (hashOf root).Substring(0, prefixLength)

        let childMatchesRootPrefix = (hashOf child).StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)

        if not childMatchesRootPrefix then
            Assert.Fail(
                $"Child path {childRelativePath} no longer gives a root/child {algorithmName} prefix collision; the DirectoryVersion preimage changed, so choose a new fixed path."
            )

        if
            excludedRootHashes
            |> Seq.exists (fun excludedHash -> excludedHash.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        then
            Assert.Fail($"The fixed {algorithmName} root prefix {rootPrefix} also matches an existing root, so the assign lookup would be ambiguous.")

        child.CreatedAt <- getCurrentInstant ()
        child, root, rootPrefix

    /// Builds a dot root with a newer child that shares the root's 3-character SHA-256 prefix, for the assign regression test.
    let createDotRootWithChildShaPrefixCollision repositoryId (excludedRootHashes: Sha256Hash seq) =
        createDotRootWithChildPrefixCollision
            repositoryId
            "assign-prefix/root-child-collision/224"
            "SHA-256"
            (fun directoryVersion -> string directoryVersion.Sha256Hash)
            (excludedRootHashes |> Seq.map string)

    /// Builds a dot root with a newer child that shares the root's 3-character BLAKE3 prefix, for the assign regression test.
    let createDotRootWithChildBlake3PrefixCollision repositoryId (excludedRootHashes: Blake3Hash seq) =
        createDotRootWithChildPrefixCollision
            repositoryId
            "assign-blake3-prefix/root-child-collision/1640"
            "BLAKE3"
            (fun directoryVersion -> string directoryVersion.Blake3Hash)
            (excludedRootHashes |> Seq.map string)

    /// Builds a deterministic same BLAKE3 prefix root pair for integration setup fixture for the server integration branch assertions.
    /// Every new repository already stores the empty root its initial Promotion names, so a prefix that empty root also
    /// matches would make the lookup ambiguous by chance; such prefixes are skipped.
    let createSameBlake3PrefixRootPair repositoryId pathPrefix =
        let emptyRootBlake3Hash = string (computeBlake3ForDirectory (RelativePath Constants.RootDirectoryPath) Array.empty<DirectoryVersionPreimageEntry>)

        let candidates =
            [|
                for index in 0..512 ->
                    /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
                    let child, root = createDotRootWithChildDirectoryVersions repositoryId $"{pathPrefix}/{index}"
                    child, root
            |]

        candidates
        |> Array.groupBy (fun (_, root) -> (string root.Blake3Hash).Substring(0, 2))
        |> Array.tryPick (fun (sharedPrefix, matches) ->
            if
                matches.Length >= 2
                && not (emptyRootBlake3Hash.StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase))
            then
                /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
                let firstChild, firstRoot = matches[0]
                /// Defines second child behavior for the surrounding tests used by the server integration branch scenario.
                let secondChild, secondRoot = matches[1]
                Some(firstChild, firstRoot, secondChild, secondRoot, sharedPrefix)
            else
                None)
        |> function
            | Some pair -> pair
            | None ->
                Assert.Fail("Could not generate same-prefix BLAKE3 root DirectoryVersions for branch route tests.")

                Unchecked.defaultof<
                    Grace.Types.Common.DirectoryVersion *
                    Grace.Types.Common.DirectoryVersion *
                    Grace.Types.Common.DirectoryVersion *
                    Grace.Types.Common.DirectoryVersion *
                    string
                 >

    /// Defines shortest unique prefix behavior for the surrounding tests used by the server integration branch scenario.
    let shortestUniquePrefix (selected: Sha256Hash) (others: Sha256Hash seq) =
        let selectedHash = string selected
        let otherHashes = others |> Seq.map string |> Seq.toArray
        let mutable prefixLength = 2

        while prefixLength < selectedHash.Length
              && (otherHashes
                  |> Array.exists (fun otherHash -> otherHash.StartsWith(selectedHash.Substring(0, prefixLength), StringComparison.OrdinalIgnoreCase))) do
            prefixLength <- prefixLength + 1

        selectedHash.Substring(0, prefixLength)

    /// Defines shortest unique BLAKE3 prefix behavior for the surrounding tests used by the server integration branch scenario.
    let shortestUniqueBlake3Prefix (selected: Blake3Hash) (others: Blake3Hash seq) =
        let selectedHash = string selected
        let otherHashes = others |> Seq.map string |> Seq.toArray
        let mutable prefixLength = 2

        while prefixLength < selectedHash.Length
              && (otherHashes
                  |> Array.exists (fun otherHash -> otherHash.StartsWith(selectedHash.Substring(0, prefixLength), StringComparison.OrdinalIgnoreCase))) do
            prefixLength <- prefixLength + 1

        selectedHash.Substring(0, prefixLength)

    /// Builds a deterministic annotatable reference with content for integration setup fixture for the server integration branch assertions.
    let createAnnotatableReferenceWithContentAsync repositoryId (branch: Branch.BranchDto) relativePath (content: string) =
        task {
            let contentBytes = Encoding.UTF8.GetBytes(content)

            let fileVersion =
                FileVersion.CreateWithHashes relativePath (sha256Hex contentBytes) (blake3Hex contentBytes) String.Empty false (int64 contentBytes.Length)

            do! uploadFileToObjectStorageAsync repositoryId contentBytes fileVersion

            let directoryVersion = createRootDirectoryVersion repositoryId fileVersion

            do! saveDirectoryVersionAsync repositoryId directoryVersion
            do! saveBranchReferenceAsync repositoryId branch directoryVersion

            let! savedBranch = getBranchAsync repositoryId $"{branch.BranchId}"
            return savedBranch, fileVersion, savedBranch.LatestSave.ReferenceId
        }

    /// Builds a deterministic annotatable reference through a supplied authenticated client.
    let createAnnotatableReferenceWithContentForClientAsync (client: HttpClient) repositoryId (branch: Branch.BranchDto) relativePath (content: string) =
        task {
            let contentBytes = Encoding.UTF8.GetBytes(content)

            let fileVersion =
                FileVersion.CreateWithHashes relativePath (sha256Hex contentBytes) (blake3Hex contentBytes) String.Empty false (int64 contentBytes.Length)

            do! uploadFileToObjectStorageAsync repositoryId contentBytes fileVersion

            let directoryVersion = createRootDirectoryVersion repositoryId fileVersion

            do! saveDirectoryVersionAsync repositoryId directoryVersion

            let! saveResponse = saveReferenceWithClientResponseAsync client repositoryId branch directoryVersion.DirectoryVersionId directoryVersion.Sha256Hash

            do! assertOk saveResponse

            let! savedBranchResponse = getBranchResponseAsync client repositoryId $"{branch.BranchId}"
            do! assertOk savedBranchResponse
            let! savedBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> savedBranchResponse
            return savedBranchReturnValue.ReturnValue, fileVersion, savedBranchReturnValue.ReturnValue.LatestSave.ReferenceId
        }

    /// Gives `branch` a Promotion of its latest Save's root through Assign, the route for a Promotion with no source
    /// Branch, and returns the Branch after it.
    let assignLatestSaveAsync repositoryId (branch: Branch.BranchDto) =
        task {
            do! enablePromotionAsync repositoryId branch
            do! enableAssignAsync repositoryId branch

            let parameters = Parameters.Branch.AssignParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- branch.LatestSave.DirectoryId
            parameters.Sha256Hash <- $"{branch.LatestSave.Sha256Hash}"
            parameters.Message <- "Annotate route test promotion"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/assign", createJsonContent parameters)
            do! assertOk response
            return! getBranchAsync repositoryId $"{branch.BranchId}"
        }

    /// Defines rebase branch behavior for the surrounding tests used by the server integration branch scenario.
    let rebaseBranchAsync repositoryId (branch: Branch.BranchDto) basedOnReferenceId =
        task {
            let parameters = Parameters.Branch.RebaseParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.BasedOn <- basedOnReferenceId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/rebase", createJsonContent parameters)
            do! assertOk response
            return! getBranchAsync repositoryId $"{branch.BranchId}"
        }

    /// Gets a Branch, deleted or not, from the running test server.
    let getBranchIncludingDeletedAsync (repositoryId: string) (branchId: BranchId) =
        task {
            let parameters = getBranchParameters repositoryId $"{branchId}"
            parameters.IncludeDeleted <- true
            let! response = Client.PostAsync("/branch/get", createJsonContent parameters)
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> response
            return returnValue.ReturnValue
        }

    /// Reads a Branch's durable event list, as serialized events, through the public route.
    let getBranchEventsAsync (repositoryId: string) (branchId: BranchId) =
        task {
            let! response = Client.PostAsync("/branch/getEvents", createJsonContent (getBranchParameters repositoryId $"{branchId}"))
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<string array>> response
            return returnValue.ReturnValue
        }

    /// Posts to a route with the CorrelationId header set, which the server uses as the request's CorrelationId.
    let private postWithCorrelationIdAsync (route: string) (parameters: obj) (correlationId: string) =
        task {
            use request = new HttpRequestMessage(HttpMethod.Post, route)
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            return! Client.SendAsync(request)
        }

    /// Turns on one Branch feature through its route, under the caller's CorrelationId, adding one event to the Branch.
    let enableBranchFeatureAsync (repositoryId: string) (branch: Branch.BranchDto) (route: string) (correlationId: string) =
        task {
            let parameters = Parameters.Branch.EnableFeatureParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.Enabled <- true
            parameters.CorrelationId <- correlationId
            let! response = postWithCorrelationIdAsync route parameters correlationId
            do! assertOk response
        }

    /// Reads one Reference once a second, for up to two minutes, until it reads as deleted, and returns it. A Branch's
    /// References are deleted after its LogicalDeleted event is published (#1405), so they follow the Branch shortly.
    let waitForReferenceDeletedAsync (repositoryId: string) (branchId: BranchId) (referenceId: ReferenceId) =
        task {
            let deadline = DateTime.UtcNow.AddMinutes(2.0)
            let! first = getReferenceAsync repositoryId branchId referenceId
            let mutable reference = first

            while reference.DeletedAt.IsNone && DateTime.UtcNow < deadline do
                do! Task.Delay(TimeSpan.FromSeconds(1.0))
                let! next = getReferenceAsync repositoryId branchId referenceId
                reference <- next

            return reference
        }

    /// Deletes a Branch with child reassignment requested and returns the HTTP status and body.
    let deleteReassigningChildrenAsync (repositoryId: string) (branch: Branch.BranchDto) newParentBranchId newParentBranchName (correlationId: string) =
        task {
            let parameters = Parameters.Branch.DeleteBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.DeleteReason <- "Child reassignment test"
            parameters.ReassignChildBranches <- true
            parameters.NewParentBranchId <- newParentBranchId
            parameters.NewParentBranchName <- newParentBranchName
            parameters.CorrelationId <- correlationId
            let! response = postWithCorrelationIdAsync "/branch/delete" parameters correlationId
            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Builds a deterministic personal access token for integration setup fixture for the server integration branch assertions.
    let private createPersonalAccessTokenAsync () =
        task {
            let parameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            parameters.TokenName <- $"branch-sdk-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authenticate/token/create", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<PersonalAccessTokenCreated>> response
            return returnValue.ReturnValue.Token
        }

    /// Runs an SDK assertion against a real temporary repository configuration and restores process-global configuration state.
    let withExplicitSdkConfigurationForServerAsync (testBody: unit -> Task<'T>) =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-branch-sdk-{Guid.NewGuid():N}")
            let configurationDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
            let configurationPath = Path.Combine(configurationDirectory, Constants.GraceConfigFileName)
            let previousDirectory = Environment.CurrentDirectory
            let previousGraceToken = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken)

            try
                Directory.CreateDirectory(configurationDirectory) |> ignore

                let configuration = GraceConfiguration()
                configuration.ServerUri <- graceServerBaseAddress
                saveConfigFile configurationPath configuration
                Environment.CurrentDirectory <- root
                resetConfiguration ()

                let loadedConfiguration = Current()
                Assert.That(loadedConfiguration.ServerUri, Is.EqualTo(graceServerBaseAddress))

                return! testBody ()
            finally
                Grace.SDK.Auth.clearTokenProvider ()
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, previousGraceToken)
                Environment.CurrentDirectory <- previousDirectory
                resetConfiguration ()

                if Directory.Exists(root) then
                    try
                        Directory.Delete(root, true)
                    with _ ->
                        ()
        }

    /// Defines configure SDK for server behavior for the surrounding tests used by the server integration branch scenario.
    let configureSdkForServerAsync () =
        task {
            let configuration = Current()
            configuration.ServerUri <- graceServerBaseAddress

            let! token = createPersonalAccessTokenAsync ()

            Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some token })
        }

    /// Creates a real PAT for hosted public CLI command tests that configure authentication from the process environment.
    let createPublicCliTokenAsync () = createPersonalAccessTokenAsync ()

    /// Builds annotate parameters for route calls.
    let annotateParameters (repositoryId: string) (branch: Branch.BranchDto) (fileVersion: FileVersion) =
        let parameters = Parameters.Branch.AnnotateParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- $"{branch.BranchId}"
        parameters.TargetReferenceId <- branch.BasedOn.ReferenceId
        parameters.Path <- fileVersion.RelativePath
        parameters.StartLine <- 1
        parameters.EndLine <- 1

        parameters.ReferenceTypes <- [| ReferenceType.Commit; ReferenceType.Save; ReferenceType.Promotion |]

        parameters.MaxReferences <- 10
        parameters.IncludeLineText <- true
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Asserts branch matches for integration responses.
    let assertBranchMatches (expectedRepositoryId: string) (expectedBranchId: string) (expectedBranchName: string) (branch: Branch.BranchDto) =
        Assert.That(branch.RepositoryId, Is.EqualTo(Guid.Parse(expectedRepositoryId)))
        Assert.That(branch.BranchId, Is.EqualTo(Guid.Parse(expectedBranchId)))
        Assert.That($"{branch.BranchName}", Is.EqualTo(expectedBranchName))
        Assert.That(branch.OwnerId, Is.EqualTo(Guid.Parse(ownerId)))
        Assert.That(branch.OrganizationId, Is.EqualTo(Guid.Parse(organizationId)))
        Assert.That(branch.BasedOn.ReferenceId, Is.Not.EqualTo(Guid.Empty))

    /// Asserts branch reference shape for integration responses.
    let assertBranchReferenceShape (expectedRepositoryId: string) (expectedBranchId: string) (reference: Reference.ReferenceDto) =
        Assert.That(reference.RepositoryId, Is.EqualTo(Guid.Parse(expectedRepositoryId)))
        Assert.That(reference.BranchId, Is.EqualTo(Guid.Parse(expectedBranchId)))
        Assert.That(reference.ReferenceId, Is.Not.EqualTo(Guid.Empty))
        Assert.That(reference.DirectoryId, Is.Not.EqualTo(Guid.Empty))
        Assert.That($"{reference.Sha256Hash}", Is.Not.Empty)

    /// Asserts missing repository for integration responses.
    let assertMissingRepositoryAsync () =
        task {
            let parameters = getBranchParameters $"{Guid.NewGuid()}" repositoryDefaultBranchIds[0]
            let! response = Client.PostAsync("/branch/get", createJsonContent parameters)
            do! assertEntityNotFound response
        }

    /// Asserts missing branch for integration responses.
    let assertMissingBranchAsync (repositoryId: string) =
        task {
            let parameters = getBranchParameters repositoryId $"{Guid.NewGuid()}"
            let! response = Client.PostAsync("/branch/get", createJsonContent parameters)
            do! assertEntityNotFound response
        }

    /// Whether a manifest entry guards a command with BranchWrite or BranchAdmin on the Branch the request names.
    let rec namesBranchCommand security =
        match security with
        | Grace.Server.Security.EndpointAuthorizationManifest.Authorized(operation, Grace.Server.Security.EndpointAuthorizationManifest.ResourceKind.Branch) ->
            operation = Grace.Types.Authorization.Operation.BranchWrite
            || operation = Grace.Types.Authorization.Operation.BranchAdmin
        | Grace.Server.Security.EndpointAuthorizationManifest.AnyOf securities
        | Grace.Server.Security.EndpointAuthorizationManifest.AllOf securities -> securities |> List.exists namesBranchCommand
        | _ -> false

/// Covers branch server scenarios.
[<Parallelizable(ParallelScope.All)>]
type BranchServer() =

    /// Verifies branch-by-id resolves initial main through the strict normalized public projection.
    [<Test>]
    member _.GetBranchesByBranchIdReturnsNormalizedInitialMain() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = Guid.Parse(repositoryDefaultBranchIds[0])
            let! branches = BranchServerTestHelpers.getRepositoryBranchesByIdAsync repositoryId [| branchId |]

            Assert.That(branches, Has.Length.EqualTo(1))
            Assert.That(branches[0].BranchId, Is.EqualTo(branchId))

            [| branches[0].BasedOn; branches[0].LatestReference |]
            |> Array.iter (fun reference ->
                Assert.That(reference.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))
                Assert.That(string reference.Sha256Hash, Is.Not.Empty)
                Assert.That(string reference.Blake3Hash, Is.Not.Empty))

            Assert.That(Branch.BranchDto.IsValidPublicProjection(branches[0]), Is.True, serialize branches[0])
        }

    /// Verifies the root branch parent route returns Grace's controlled no-parent error without querying a default parent actor.
    [<Test>]
    member _.GetParentBranchReturnsControlledErrorForRootBranch() =
        task {
            let repositoryId = repositoryIds[0]
            let parameters = BranchServerTestHelpers.getBranchParameters repositoryId repositoryDefaultBranchIds[0]

            let! response = Client.PostAsync("/branch/getParentBranch", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)

            let error = deserialize<GraceError> body
            let expected = BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist
            Assert.That(error.Error, Is.EqualTo(expected))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Verifies branch Reference lookup rejects the default ReferenceId through the normal validation envelope.
    [<Test>]
    member _.GetReferenceRejectsEmptyReferenceId() =
        task {
            let repositoryId = repositoryIds[0]
            let parameters = Parameters.Branch.GetReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- repositoryDefaultBranchIds[0]
            parameters.ReferenceId <- $"{ReferenceId.Empty}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/getReference", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)

            let error = deserialize<GraceError> body
            let expected = BranchError.getErrorMessage BranchError.InvalidReferenceId
            Assert.That(error.Error, Is.EqualTo(expected))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Verifies the create get list reference and version routes round trip branch identity scenario.
    [<Test>]
    member _.CreateGetListReferenceAndVersionRoutesRoundTripBranchIdentity() =
        task {
            let repositoryId = repositoryIds[0]
            let parentBranchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId parentBranchId

            [| parentBranch.BasedOn; parentBranch.LatestReference |]
            |> Array.iter (fun reference ->
                Assert.That(reference.ReferenceId, Is.Not.EqualTo(Guid.Empty))
                Assert.That(string reference.Sha256Hash, Is.Not.Empty)
                Assert.That(string reference.Blake3Hash, Is.Not.Empty))

            let branchName = $"Branch{Guid.NewGuid():N}"

            let! createdBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch branchName
            BranchServerTestHelpers.assertBranchMatches repositoryId $"{createdBranch.BranchId}" branchName createdBranch
            Assert.That(createdBranch.ParentBranchId, Is.EqualTo(parentBranch.BranchId))
            Assert.That(createdBranch.BasedOn.ReferenceId, Is.EqualTo(parentBranch.BasedOn.ReferenceId))

            [| createdBranch.BasedOn; createdBranch.LatestReference |]
            |> Array.iter (fun reference ->
                Assert.That(reference.ReferenceId, Is.Not.EqualTo(Guid.Empty))
                Assert.That(string reference.Sha256Hash, Is.Not.Empty)
                Assert.That(string reference.Blake3Hash, Is.Not.Empty))

            [|
                createdBranch.LatestPromotion
                createdBranch.LatestCommit
                createdBranch.LatestCheckpoint
                createdBranch.LatestSave
            |]
            |> Array.iter (fun reference -> Assert.That(reference, Is.EqualTo(Reference.ReferenceDto.Default)))

            let! fetchedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{createdBranch.BranchId}"
            BranchServerTestHelpers.assertBranchMatches repositoryId $"{createdBranch.BranchId}" branchName fetchedBranch

            let! listedBranches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId

            Assert.That(
                listedBranches
                |> Array.exists (fun branch -> branch.BranchId = createdBranch.BranchId),
                Is.True
            )

            let! _saveResult = BranchServerTestHelpers.saveBranchAsync repositoryId createdBranch
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{createdBranch.BranchId}"
            Assert.That(savedBranch.LatestSave.ReferenceId, Is.Not.EqualTo(Guid.Empty))
            Assert.That(savedBranch.LatestSave.BranchId, Is.EqualTo(createdBranch.BranchId))

            let! references = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{createdBranch.BranchId}"
            Assert.That(references, Is.Not.Empty)

            references
            |> Array.iter (BranchServerTestHelpers.assertBranchReferenceShape repositoryId $"{createdBranch.BranchId}")

            let! versionDirectoryIds = BranchServerTestHelpers.getBranchVersionAsync repositoryId $"{createdBranch.BranchId}"
            Assert.That(versionDirectoryIds, Is.Not.Empty)

            versionDirectoryIds
            |> Array.iter (fun directoryId -> Assert.That(directoryId, Is.Not.EqualTo(Guid.Empty)))

            do! BranchServerTestHelpers.assertMissingRepositoryAsync ()
            do! BranchServerTestHelpers.assertMissingBranchAsync repositoryId
        }

    /// Verifies that private contributor-owned branches are durable for the creator and hidden from repository readers.
    [<Test>]
    member _.PrivateContributorOwnedBranchInPublicRepositoryIsHiddenFromObserver() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let adminUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityPublic"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId adminUserId "RepositoryAdmin"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId
            use adminClient = BranchServerTestHelpers.createClientWithUserId adminUserId

            let! observerBefore = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBefore |> Array.exactlyOne
            let branchName = $"PrivateContributor{Guid.NewGuid():N}"

            let! branchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId parentBranch branchName "Private" "ContributorOwned"

            let! creatorResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId branchId
            do! BranchServerTestHelpers.assertOk creatorResponse
            let! creatorReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> creatorResponse
            let creatorBranch = creatorReturnValue.ReturnValue

            Assert.That(creatorBranch.Visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(creatorBranch.Ownership, Is.EqualTo(ResourceOwnership.ContributorOwned))
            Assert.That(creatorBranch.UserId, Is.EqualTo(UserId creatorUserId))

            let! observerGet = BranchServerTestHelpers.getBranchResponseAsync observerClient repositoryId branchId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerGet

            let! observerGetByName = BranchServerTestHelpers.getBranchByNameResponseAsync observerClient repositoryId branchName
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerGetByName
            let! observerGetByNameBody = observerGetByName.Content.ReadAsStringAsync()
            let observerGetByNameError = deserialize<GraceError> observerGetByNameBody

            Assert.That(observerGetByNameError.Properties.ContainsKey(nameof BranchId), Is.False)

            let! observerEvents = BranchServerTestHelpers.postBranchIdRouteAsync observerClient "/branch/getEvents" repositoryId branchId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerEvents

            let! observerReferences = BranchServerTestHelpers.postBranchReferencesRouteAsync observerClient "/branch/getReferences" repositoryId branchId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerReferences

            let! observerPromotions = BranchServerTestHelpers.postBranchReferencesRouteAsync observerClient "/branch/getPromotions" repositoryId branchId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerPromotions

            let! observerVersion = BranchServerTestHelpers.postBranchVersionRouteAsync observerClient repositoryId branchId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerVersion

            let! observerAfter = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId

            Assert.That(observerAfter.Length, Is.EqualTo(observerBefore.Length))

            Assert.That(
                observerAfter
                |> Array.exists (fun branch -> branch.BranchId = creatorBranch.BranchId),
                Is.False
            )

            let! observerByBranchId =
                BranchServerTestHelpers.getRepositoryBranchesByBranchIdWithClientAsync observerClient repositoryId [| creatorBranch.BranchId |]

            Assert.That(observerByBranchId, Is.Empty)

            let visibleBranchName = $"VisibleRepositoryOwned{Guid.NewGuid():N}"

            let! visibleBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId parentBranch visibleBranchName "Public" "RepositoryOwned"

            let! visibleBranch = BranchServerTestHelpers.waitForBranchAsync repositoryId visibleBranchId
            let! observerLimited = BranchServerTestHelpers.getRepositoryBranchesWithLimitAsync observerClient repositoryId 2
            Assert.That(observerLimited.Length, Is.EqualTo(2))

            Assert.That(
                observerLimited
                |> Array.exists (fun branch -> branch.BranchId = visibleBranch.BranchId),
                Is.True
            )

            let! adminGet = BranchServerTestHelpers.getBranchResponseAsync adminClient repositoryId branchId
            do! BranchServerTestHelpers.assertOk adminGet

            let! adminBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync adminClient repositoryId

            Assert.That(
                adminBranches
                |> Array.exists (fun branch -> branch.BranchId = creatorBranch.BranchId),
                Is.True
            )
        }

    /// A writer receives the missing Reference response for a private BasedOn, with no change to the receiving Branch.
    [<Test>]
    member _.RebaseWithHiddenBasedOnAnswersAsMissingAndPreservesBranch() =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "RebaseVisibility"
            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            let creatorId = $"{Guid.NewGuid()}"
            let writerId = $"{Guid.NewGuid()}"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId writerId "RepositoryContributor"
            use creator = BranchServerTestHelpers.createClientWithUserId creatorId
            use writer = BranchServerTestHelpers.createClientWithUserId writerId
            let! branches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync writer repositoryId
            let parent = Array.exactlyOne branches

            let! privateId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync creator repositoryId parent $"Private{Guid.NewGuid():N}" "Private" "ContributorOwned"

            /// Read the private Save through its creator so the test starts with an existing Reference.
            let readPrivateBranchAsync () =
                task {
                    use! response = BranchServerTestHelpers.getBranchResponseAsync creator repositoryId privateId
                    do! BranchServerTestHelpers.assertOk response
                    let! result = deserializeContent<GraceReturnValue<Branch.BranchDto>> response
                    return result.ReturnValue
                }

            let! source = readPrivateBranchAsync ()
            let! _ = BranchServerTestHelpers.saveBranchWithClientAsync creator repositoryId source
            let! saved = readPrivateBranchAsync ()
            Assert.That(saved.LatestSave.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))

            let! child = BranchServerTestHelpers.createBranchAsync repositoryId parent $"Child{Guid.NewGuid():N}"
            let childId = string child.BranchId
            Assert.That(child.BasedOn.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))
            let! before = BranchServerTestHelpers.getBranchEventsAsync repositoryId child.BranchId

            /// Check the requested Rebase identity directly, independent of the latest Reference window.
            let refusedRebaseAsync basedOn =
                task {
                    let parameters =
                        Parameters.Branch.RebaseParameters(
                            OwnerId = ownerId,
                            OrganizationId = organizationId,
                            RepositoryId = repositoryId,
                            BranchId = childId,
                            ReferenceId = Guid.NewGuid(),
                            BasedOn = basedOn,
                            CorrelationId = generateCorrelationId ()
                        )

                    use! response = writer.PostAsync("/branch/rebase", createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
                    let error = deserialize<GraceError> body
                    Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.ReferenceIdDoesNotExist))
                    let! reference = BranchServerTestHelpers.getReferenceAsync repositoryId child.BranchId parameters.ReferenceId
                    Assert.That(reference.ReferenceId, Is.EqualTo(ReferenceId.Empty))
                    return error
                }

            let! missing = refusedRebaseAsync (Guid.NewGuid())
            let! hidden = refusedRebaseAsync saved.LatestSave.ReferenceId
            Assert.That(hidden.Properties.Keys, Is.EquivalentTo(missing.Properties.Keys))
            let! current = BranchServerTestHelpers.getBranchAsync repositoryId childId
            Assert.That(current.BasedOn.ReferenceId, Is.EqualTo(child.BasedOn.ReferenceId))
            let! after = BranchServerTestHelpers.getBranchEventsAsync repositoryId child.BranchId
            Assert.That(after.Length, Is.EqualTo(before.Length))
        }

    /// Verifies private branch reference read surfaces hide leaked reference ids while branch admins retain observability.
    [<Test>]
    member _.PrivateContributorBranchReferencesAreHiddenFromObserverAndVisibleToBranchAdmin() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let branchAdminUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityReferences"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId
            use branchAdminClient = BranchServerTestHelpers.createClientWithUserId branchAdminUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne
            let branchName = $"PrivateReference{Guid.NewGuid():N}"

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId parentBranch branchName "Private" "ContributorOwned"

            let! creatorBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk creatorBranchResponse
            let! creatorBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> creatorBranchResponse
            let creatorBranch = creatorBranchReturnValue.ReturnValue

            let! _saveReturnValue = BranchServerTestHelpers.saveBranchWithClientAsync creatorClient repositoryId creatorBranch
            let! savedCreatorBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk savedCreatorBranchResponse
            let! savedCreatorBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> savedCreatorBranchResponse
            let savedCreatorBranch = savedCreatorBranchReturnValue.ReturnValue
            let privateReferenceId = savedCreatorBranch.LatestSave.ReferenceId

            Assert.That(privateReferenceId, Is.Not.EqualTo(ReferenceId.Empty))

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId privateBranchId branchAdminUserId "BranchAdmin"

            let! observerEvents = BranchServerTestHelpers.postBranchIdRouteAsync observerClient "/branch/getEvents" repositoryId privateBranchId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerEvents

            let! observerReferences = BranchServerTestHelpers.postBranchReferencesRouteAsync observerClient "/branch/getReferences" repositoryId privateBranchId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) observerReferences

            let! observerDirectHidden =
                BranchServerTestHelpers.postBranchReferenceLookupAsync observerClient repositoryId $"{parentBranch.BranchId}" $"{privateReferenceId}"

            let! observerDirectHiddenBody = observerDirectHidden.Content.ReadAsStringAsync()
            Assert.That(observerDirectHidden.StatusCode, Is.EqualTo(HttpStatusCode.OK), observerDirectHiddenBody)

            let observerHiddenReference = (deserialize<GraceReturnValue<Reference.ReferenceDto>> observerDirectHiddenBody).ReturnValue

            Assert.That(observerHiddenReference.ReferenceId, Is.EqualTo(ReferenceId.Empty))

            let! observerDirectMissing =
                BranchServerTestHelpers.postBranchReferenceLookupAsync observerClient repositoryId $"{parentBranch.BranchId}" $"{ReferenceId.NewGuid()}"

            let! observerDirectMissingBody = observerDirectMissing.Content.ReadAsStringAsync()
            Assert.That(observerDirectMissing.StatusCode, Is.EqualTo(HttpStatusCode.OK), observerDirectMissingBody)

            let observerMissingReference = (deserialize<GraceReturnValue<Reference.ReferenceDto>> observerDirectMissingBody).ReturnValue

            Assert.That(observerMissingReference.ReferenceId, Is.EqualTo(observerHiddenReference.ReferenceId))
            Assert.That(observerMissingReference.DirectoryId, Is.EqualTo(observerHiddenReference.DirectoryId))

            let! branchAdminReferences =
                BranchServerTestHelpers.postBranchReferencesRouteWithMaxCountAsync branchAdminClient "/branch/getReferences" repositoryId privateBranchId 1

            let! branchAdminReferencesBody = branchAdminReferences.Content.ReadAsStringAsync()
            Assert.That(branchAdminReferences.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchAdminReferencesBody)

            let branchAdminReferenceWindow = (deserialize<GraceReturnValue<Reference.ReferenceDto array>> branchAdminReferencesBody).ReturnValue

            Assert.That(branchAdminReferenceWindow, Has.Length.EqualTo(1))
            Assert.That(branchAdminReferenceWindow[0].ReferenceId, Is.EqualTo(privateReferenceId))

            let! branchAdminDirect =
                BranchServerTestHelpers.postBranchReferenceLookupAsync branchAdminClient repositoryId privateBranchId $"{privateReferenceId}"

            let! branchAdminDirectBody = branchAdminDirect.Content.ReadAsStringAsync()
            Assert.That(branchAdminDirect.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchAdminDirectBody)

            let branchAdminReference = (deserialize<GraceReturnValue<Reference.ReferenceDto>> branchAdminDirectBody).ReturnValue

            Assert.That(branchAdminReference.ReferenceId, Is.EqualTo(privateReferenceId))

            let! branchAdminSaveBucket =
                BranchServerTestHelpers.postBranchReferencesRouteWithMaxCountAsync branchAdminClient "/branch/getSaves" repositoryId privateBranchId 1

            let! branchAdminSaveBucketBody = branchAdminSaveBucket.Content.ReadAsStringAsync()
            Assert.That(branchAdminSaveBucket.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchAdminSaveBucketBody)
            Assert.That(branchAdminSaveBucketBody, Does.Contain($"{privateReferenceId}"))
        }

    /// Issue #1251. Both callers have path write independently of their access to the private Branches.
    /// BranchAdmin alone lacks path write, as the Save check for Issue #1260 demonstrates.
    [<TestCase("creator")>]
    [<TestCase("repository admin")>]
    member _.PrivateBranchReferenceCommandsStoreRequestedReferences(caller: string) =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "PrivateReferences"
            let creatorId = $"{Guid.NewGuid()}"
            let adminId = $"{Guid.NewGuid()}"
            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId adminId "RepositoryAdmin"
            use creator = BranchServerTestHelpers.createClientWithUserId creatorId
            use admin = BranchServerTestHelpers.createClientWithUserId adminId
            let client = if caller = "creator" then creator else admin

            /// Creates a private Branch as the contributor and enables the commands used on it.
            let createPrivateBranchAsync parent label features =
                task {
                    let! id =
                        BranchServerTestHelpers.createBranchWithVisibilityAsync
                            creator
                            repositoryId
                            parent
                            $"{label}{Guid.NewGuid():N}"
                            "Private"
                            "ContributorOwned"

                    for feature in features do
                        let parameters =
                            Parameters.Branch.EnableFeatureParameters(
                                OwnerId = ownerId,
                                OrganizationId = organizationId,
                                RepositoryId = repositoryId,
                                BranchId = id,
                                Enabled = true,
                                CorrelationId = generateCorrelationId ()
                            )

                        let! response = creator.PostAsync($"/branch/enable{feature}", createJsonContent parameters)
                        do! BranchServerTestHelpers.assertOk response

                    return id
                }

            /// Checks the stored Reference by its requested ID. These commands do not append a Branch event.
            let postAndReadAsync (route: string) branchId (referenceId: ReferenceId) (kind: ReferenceType) (rootId: DirectoryVersionId) (content: HttpContent) =
                task {
                    let! response = client.PostAsync(route, content)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{caller} {route}: {body}")
                    let! lookup = BranchServerTestHelpers.postBranchReferenceLookupAsync admin repositoryId branchId $"{referenceId}"
                    do! BranchServerTestHelpers.assertOk lookup
                    let! result = deserializeContent<GraceReturnValue<Reference.ReferenceDto>> lookup
                    let stored = result.ReturnValue
                    Assert.That(stored.ReferenceId, Is.EqualTo(referenceId), route)
                    Assert.That(stored.BranchId, Is.EqualTo(Guid.Parse branchId), route)
                    Assert.That(stored.ReferenceType, Is.EqualTo(kind), route)
                    Assert.That(stored.DirectoryId, Is.EqualTo(rootId), route)
                    return stored
                }

            let! branches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync creator repositoryId
            let main = Array.exactlyOne branches
            let! receivingId = createPrivateBranchAsync main "Receiving" [ "Promotion"; "Assign" ]
            let! baseFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "base.txt" "base"
            let! baseRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ baseFile ]

            /// Stores a Promotion and reads the exact Reference before using it as a base.
            let assignPromotionAsync (promotionRoot: DirectoryVersion) message =
                let assign =
                    Parameters.Branch.AssignParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = receivingId,
                        ReferenceId = Guid.NewGuid(),
                        DirectoryVersionId = promotionRoot.DirectoryVersionId,
                        Sha256Hash = promotionRoot.Sha256Hash,
                        Message = message,
                        CorrelationId = generateCorrelationId ()
                    )

                postAndReadAsync
                    "/branch/assign"
                    receivingId
                    assign.ReferenceId
                    ReferenceType.Promotion
                    promotionRoot.DirectoryVersionId
                    (createJsonContent assign)

            let! _ = assignPromotionAsync baseRoot "Initial Promotion"

            let! receivingResponse = BranchServerTestHelpers.getBranchResponseAsync creator repositoryId receivingId
            do! BranchServerTestHelpers.assertOk receivingResponse
            let! receiving = deserializeContent<GraceReturnValue<Branch.BranchDto>> receivingResponse

            let! sourceId = createPrivateBranchAsync receiving.ReturnValue "Source" [ "Commit"; "Checkpoint"; "External"; "Tag" ]

            let! updatedBaseFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "updated-base.txt" "updated base"
            let! updatedBaseRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ baseFile; updatedBaseFile ]
            let! promotion = assignPromotionAsync updatedBaseRoot "New Rebase Promotion"

            let rebase =
                Parameters.Branch.RebaseParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = sourceId,
                    ReferenceId = Guid.NewGuid(),
                    BasedOn = promotion.ReferenceId,
                    CorrelationId = generateCorrelationId ()
                )

            let! rebased =
                postAndReadAsync "/branch/rebase" sourceId rebase.ReferenceId ReferenceType.Rebase updatedBaseRoot.DirectoryVersionId (createJsonContent rebase)

            Assert.That(rebased.Links, Does.Contain(ReferenceLinkType.BasedOn promotion.ReferenceId))

            let! addedFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "added.txt" "added"
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ baseFile; updatedBaseFile; addedFile ]

            for route, kind in
                [
                    "/branch/checkpoint", ReferenceType.Checkpoint
                    "/branch/createExternal", ReferenceType.External
                    "/branch/tag", ReferenceType.Tag
                    "/branch/commit", ReferenceType.Commit
                ] do
                let parameters =
                    Parameters.Branch.CreateReferenceParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = sourceId,
                        ReferenceId = Guid.NewGuid(),
                        DirectoryVersionId = root.DirectoryVersionId,
                        Sha256Hash = root.Sha256Hash,
                        Blake3Hash = root.Blake3Hash,
                        Message = $"{caller} {kind}",
                        CorrelationId = generateCorrelationId ()
                    )

                let! stored = postAndReadAsync route sourceId parameters.ReferenceId kind root.DirectoryVersionId (createJsonContent parameters)
                Assert.That(stored.ReferenceText, Is.EqualTo(parameters.Message), route)

            let! sourceResponse = BranchServerTestHelpers.getBranchResponseAsync creator repositoryId sourceId
            do! BranchServerTestHelpers.assertOk sourceResponse
            let! source = deserializeContent<GraceReturnValue<Branch.BranchDto>> sourceResponse

            let promote =
                BranchServerTestHelpers.promoteParameters repositoryId receiving.ReturnValue source.ReturnValue promotion.ReferenceId (Guid.NewGuid()) root

            let! promoted =
                postAndReadAsync "/branch/promote" receivingId promote.ReferenceId ReferenceType.Promotion root.DirectoryVersionId (createJsonContent promote)

            Assert.That(promoted.Links, Does.Contain(ReferenceLinkType.BasedOn promotion.ReferenceId))
        }

    /// Verifies Issue #1251: every Branch command route in the authorization manifest answers a Repository contributor
    /// outside a private Branch's audience exactly as it answers a BranchId that doesn't exist, and stores no event, while
    /// the creator, a Branch admin and a Repository admin still reach each command.
    [<Test>]
    member _.HiddenBranchCommandsAnswerAsMissingAndWriteNothing() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let writerUserId = $"{Guid.NewGuid()}"
            let branchAdminUserId = $"{Guid.NewGuid()}"
            let repositoryAdminUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "HiddenBranchCommands"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId writerUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId repositoryAdminUserId "RepositoryAdmin"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use writerClient = BranchServerTestHelpers.createClientWithUserId writerUserId
            use branchAdminClient = BranchServerTestHelpers.createClientWithUserId branchAdminUserId
            use repositoryAdminClient = BranchServerTestHelpers.createClientWithUserId repositoryAdminUserId

            let! branches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync writerClient repositoryId
            let parentBranch = branches |> Array.exactlyOne

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"HiddenCommands{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId privateBranchId branchAdminUserId "BranchAdmin"

            let commandRoutes =
                Grace.Server.Security.EndpointAuthorizationManifest.definitions
                |> List.filter (fun definition ->
                    definition.Method = "POST"
                    && definition.Path.StartsWith("/branch/", StringComparison.Ordinal)
                    && BranchServerTestHelpers.namesBranchCommand definition.Security)
                |> List.map (fun definition -> definition.Path)

            Assert.That(commandRoutes, Does.Contain("/branch/enableSave"))
            Assert.That(commandRoutes, Does.Contain("/branch/revealReference"))

            /// Posts a command whose body names only the Branch; the answer under test comes before any command input is read.
            let postCommandAsync (client: HttpClient) (route: string) (branchId: string) =
                let parameters = Parameters.Branch.EnableFeatureParameters()
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- branchId
                parameters.Enabled <- true
                parameters.CorrelationId <- generateCorrelationId ()
                client.PostAsync(route, createJsonContent parameters)

            /// Reads the Branch's stored event count as the Repository admin.
            let storedEventCountAsync () =
                task {
                    let! response = BranchServerTestHelpers.postBranchIdRouteAsync repositoryAdminClient "/branch/getEvents" repositoryId privateBranchId
                    do! BranchServerTestHelpers.assertOk response
                    let! returnValue = deserializeContent<GraceReturnValue<string array>> response
                    return returnValue.ReturnValue.Length
                }

            let! eventsBefore = storedEventCountAsync ()

            for route in commandRoutes do
                let! hidden = postCommandAsync writerClient route privateBranchId
                let! missing = postCommandAsync writerClient route $"{Guid.NewGuid()}"
                let! hiddenBody = hidden.Content.ReadAsStringAsync()
                let! missingBody = missing.Content.ReadAsStringAsync()

                Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"{route}: {missingBody}")
                Assert.That(hidden.StatusCode, Is.EqualTo(missing.StatusCode), $"{route}: {hiddenBody}")

                let hiddenError = deserialize<GraceError> hiddenBody
                let missingError = deserialize<GraceError> missingBody

                Assert.That(hiddenError.Error, Is.EqualTo(Grace.Server.Security.EntityNotFound.Message), route)
                Assert.That(hiddenError.Error, Is.EqualTo(missingError.Error), route)
                Assert.That(hiddenError.Properties.Keys, Is.EquivalentTo(missingError.Properties.Keys), route)
                Assert.That(hiddenBody, Does.Not.Contain(privateBranchId), route)

            let! eventsAfterRefusals = storedEventCountAsync ()
            Assert.That(eventsAfterRefusals, Is.EqualTo(eventsBefore))

            // Each actor the Branch-scope rule admits succeeds at a settings command. Save also needs path write, which the
            // creator and the Repository admin hold and a Branch-scope BranchAdmin does not (Issue #1260), so the Branch admin
            // gets the permission answer, which says nothing the admin cannot already see.
            let! creatorBranch = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk creatorBranch
            let! creatorBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> creatorBranch
            let branchDto = creatorBranchReturnValue.ReturnValue

            let authorizedClients =
                [
                    "creator", creatorClient
                    "branch admin", branchAdminClient
                    "repository admin", repositoryAdminClient
                ]

            for name, client in authorizedClients do
                let! enableSave = postCommandAsync client "/branch/enableSave" privateBranchId
                let! enableSaveBody = enableSave.Content.ReadAsStringAsync()
                Assert.That(enableSave.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{name}: {enableSaveBody}")

                if name = "branch admin" then
                    let parameters = Parameters.Branch.CreateReferenceParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.BranchId <- privateBranchId
                    parameters.ReferenceId <- Guid.NewGuid()
                    parameters.DirectoryVersionId <- branchDto.BasedOn.DirectoryId
                    parameters.Sha256Hash <- $"{branchDto.BasedOn.Sha256Hash}"
                    parameters.CorrelationId <- generateCorrelationId ()
                    let! save = client.PostAsync("/branch/save", createJsonContent parameters)
                    let! saveBody = save.Content.ReadAsStringAsync()
                    Assert.That(save.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{name}: {saveBody}")
                else
                    let! _save = BranchServerTestHelpers.saveBranchWithClientAsync client repositoryId branchDto
                    ()

            // Each of them also gets past the visibility check on every other command route and gets that route's own answer to
            // a body that names only the Branch; Delete is left for last. A settings command succeeds and stores one event,
            // and any other command, SetPromotionMode without a mode included, fails its first input validation and stores
            // nothing.
            let commandSucceeded = Some "Branch command succeeded."

            let expectedAnswers =
                Map.ofList
                    [
                        "/branch/assign", Error(BranchError.getErrorMessage BranchError.EitherDirectoryVersionIdOrSha256HashRequired)
                        "/branch/checkpoint", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/commit", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/createExternal", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/enableAssign", Ok commandSucceeded
                        "/branch/enableAutoRebase", Ok commandSucceeded
                        "/branch/enableCheckpoint", Ok commandSucceeded
                        "/branch/enableCommit", Ok commandSucceeded
                        "/branch/enableExternal", Ok commandSucceeded
                        "/branch/enablePromotion", Ok commandSucceeded
                        "/branch/enableSave", Ok commandSucceeded
                        "/branch/enableTag", Ok commandSucceeded
                        "/branch/promote", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/rebase", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/revealReference", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/save", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/setPromotionMode", Error(BranchError.getErrorMessage BranchError.InvalidPromotionMode)
                        "/branch/tag", Error(BranchError.getErrorMessage BranchError.InvalidReferenceId)
                        "/branch/updateParentBranch", Error(BranchError.getErrorMessage BranchError.EitherBranchIdOrBranchNameRequired)
                    ]

            let controlRoutes = commandRoutes |> List.filter (fun route -> route <> "/branch/delete")

            Assert.That(controlRoutes, Is.EquivalentTo(expectedAnswers.Keys), "Every Branch command route needs an expected answer.")

            for name, client in authorizedClients do
                for route in controlRoutes do
                    let! eventsBeforeCommand = storedEventCountAsync ()
                    let! response = postCommandAsync client route privateBranchId
                    let! body = response.Content.ReadAsStringAsync()
                    let! eventsAfterCommand = storedEventCountAsync ()

                    match expectedAnswers[route] with
                    | Ok expectedReturnValue ->
                        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{name} {route}: {body}")
                        let returnValue = deserialize<GraceReturnValue<string>> body
                        Assert.That(Some returnValue.ReturnValue, Is.EqualTo(expectedReturnValue), $"{name} {route}: {body}")
                        Assert.That(eventsAfterCommand, Is.EqualTo(eventsBeforeCommand + 1), $"{name} {route}")
                    | Error expectedError ->
                        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{name} {route}: {body}")
                        let error = deserialize<GraceError> body
                        Assert.That(error.Error, Is.EqualTo(expectedError), $"{name} {route}: {body}")
                        Assert.That(error.CorrelationId, Is.Not.Empty, $"{name} {route}")
                        Assert.That(eventsAfterCommand, Is.EqualTo(eventsBeforeCommand), $"{name} {route}")

            let! eventsAfterControls = storedEventCountAsync ()
            Assert.That(eventsAfterControls, Is.GreaterThan(eventsBefore))

            let! delete = postCommandAsync creatorClient "/branch/delete" privateBranchId
            let! deleteBody = delete.Content.ReadAsStringAsync()
            Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), deleteBody)
        }

    /// Promote must hide a private child's existence and base until the writer can see that child (Issue #1251).
    [<Test>]
    member _.PromoteFromHiddenSourceAnswersAsMissingAndStoresNothing() =
        task {
            let creatorId, writerId = string (Guid.NewGuid()), string (Guid.NewGuid())
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "HiddenSource"
            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId writerId "RepositoryContributor"
            use creator = BranchServerTestHelpers.createClientWithUserId creatorId
            use writer = BranchServerTestHelpers.createClientWithUserId writerId
            let! branches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync writer repositoryId
            let receiving = Array.exactlyOne branches
            let receivingId = string receiving.BranchId
            let initial = receiving.LatestReference

            let! sourceId = BranchServerTestHelpers.createBranchWithVisibilityAsync creator repositoryId receiving "PrivateSource" "Private" "ContributorOwned"

            // Commit the public initial root so the only hidden input is SourceBranchId.
            let commit =
                Parameters.Branch.CommitReferenceParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = sourceId,
                    ReferenceId = Guid.NewGuid(),
                    DirectoryVersionId = initial.DirectoryId,
                    Sha256Hash = initial.Sha256Hash,
                    Message = "Commit the public root",
                    CorrelationId = generateCorrelationId ()
                )

            use! committed = creator.PostAsync("/branch/commit", createJsonContent commit)
            do! BranchServerTestHelpers.assertOk committed

            /// Read both Branches as the creator, who can see the private source.
            let eventCountAsync branchId =
                task {
                    use! response = BranchServerTestHelpers.postBranchIdRouteAsync creator "/branch/getEvents" repositoryId branchId
                    do! BranchServerTestHelpers.assertOk response
                    let! events = deserializeContent<GraceReturnValue<string array>> response
                    return events.ReturnValue.Length
                }

            let! receivingBefore = eventCountAsync receivingId
            let! sourceBefore = eventCountAsync sourceId
            let promotionId = Guid.NewGuid()

            /// Keep the proposed Promotion identical across the missing, hidden and visible requests.
            let promoteAsync source basedOn =
                let parameters =
                    Parameters.Branch.PromoteParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = receivingId,
                        ReferenceId = promotionId,
                        DirectoryVersionId = initial.DirectoryId,
                        Sha256Hash = initial.Sha256Hash,
                        Message = "Promote the public root",
                        SourceBranchId = source,
                        BasedOn = basedOn,
                        CorrelationId = generateCorrelationId ()
                    )

                writer.PostAsync("/branch/promote", createJsonContent parameters)

            let source = Guid.Parse sourceId

            for basedOn in [ Guid.NewGuid(); initial.ReferenceId ] do
                use! missing = promoteAsync (Guid.NewGuid()) basedOn
                use! hidden = promoteAsync source basedOn
                do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.PromoteSourceIsNotAChild) missing
                Assert.That(hidden.StatusCode, Is.EqualTo(missing.StatusCode))
                let! expected = deserializeContent<GraceError> missing
                let! actual = deserializeContent<GraceError> hidden
                Assert.That(actual.Error, Is.EqualTo(expected.Error))
                Assert.That(actual.Properties.Keys, Is.EquivalentTo(expected.Properties.Keys))
                Assert.That(string actual.Properties["Path"], Is.EqualTo(string expected.Properties["Path"]))
                let! receivingAfter = eventCountAsync receivingId
                let! sourceAfter = eventCountAsync sourceId
                Assert.That(receivingAfter, Is.EqualTo(receivingBefore))
                Assert.That(sourceAfter, Is.EqualTo(sourceBefore))

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId sourceId writerId "BranchAdmin"
            use! visible = promoteAsync source initial.ReferenceId
            do! BranchServerTestHelpers.assertOk visible
            let! stored = BranchServerTestHelpers.getReferenceAsync repositoryId receiving.BranchId promotionId
            Assert.That(stored.ReferenceId, Is.EqualTo(promotionId))
            Assert.That(stored.ReferenceType, Is.EqualTo(ReferenceType.Promotion))
        }

    /// Verifies Issue #1251 for Branch create: a Repository contributor outside a private parent's audience gets the answer
    /// a missing parent gets, by ParentBranchId and by ParentBranchName, and no Branch is stored, while the creator, a
    /// Branch admin and a Repository admin create from that parent.
    [<Test>]
    member _.CreateFromHiddenParentAnswersAsMissingParentAndStoresNothing() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let writerUserId = $"{Guid.NewGuid()}"
            let branchAdminUserId = $"{Guid.NewGuid()}"
            let repositoryAdminUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "HiddenParentCreate"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId writerUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId branchAdminUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId repositoryAdminUserId "RepositoryAdmin"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use writerClient = BranchServerTestHelpers.createClientWithUserId writerUserId
            use branchAdminClient = BranchServerTestHelpers.createClientWithUserId branchAdminUserId
            use repositoryAdminClient = BranchServerTestHelpers.createClientWithUserId repositoryAdminUserId

            let! branches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync writerClient repositoryId
            let rootBranch = branches |> Array.exactlyOne
            let parentName = $"HiddenParent{Guid.NewGuid():N}"

            let! parentBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId rootBranch parentName "Private" "ContributorOwned"

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId parentBranchId branchAdminUserId "BranchAdmin"

            // Create needs a parent that allows promotions; enabling it leaves visibility as the only check a hidden parent fails.
            let enablePromotion = Parameters.Branch.EnableFeatureParameters()
            enablePromotion.OwnerId <- ownerId
            enablePromotion.OrganizationId <- organizationId
            enablePromotion.RepositoryId <- repositoryId
            enablePromotion.BranchId <- parentBranchId
            enablePromotion.Enabled <- true
            enablePromotion.CorrelationId <- generateCorrelationId ()
            let! enablePromotionResponse = creatorClient.PostAsync("/branch/enablePromotion", createJsonContent enablePromotion)
            do! BranchServerTestHelpers.assertOk enablePromotionResponse

            /// Posts a Branch create naming the parent by ID, by name, or both; returns the new BranchId with the response.
            let postCreateAsync (client: HttpClient) (parentId: string) (parentBranchName: string) =
                task {
                    let branchId = $"{Guid.NewGuid()}"
                    let parameters = Parameters.Branch.CreateBranchParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.BranchId <- branchId
                    parameters.BranchName <- $"Child{Guid.NewGuid():N}"
                    parameters.ParentBranchId <- parentId
                    parameters.ParentBranchName <- parentBranchName
                    parameters.ReferenceId <- Guid.NewGuid()
                    parameters.Visibility <- "Private"
                    parameters.Ownership <- "ContributorOwned"
                    parameters.CorrelationId <- generateCorrelationId ()

                    let! response = client.PostAsync("/branch/create", createJsonContent parameters)
                    return branchId, response
                }

            /// Reads the parent's stored event count as the Repository admin.
            let parentEventCountAsync () =
                task {
                    let! response = BranchServerTestHelpers.postBranchIdRouteAsync repositoryAdminClient "/branch/getEvents" repositoryId parentBranchId
                    do! BranchServerTestHelpers.assertOk response
                    let! returnValue = deserializeContent<GraceReturnValue<string array>> response
                    return returnValue.ReturnValue.Length
                }

            let! branchCountBefore = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync repositoryAdminClient repositoryId
            let! parentEventsBefore = parentEventCountAsync ()

            let cases =
                [
                    "by ParentBranchId", (parentBranchId, String.Empty), ($"{Guid.NewGuid()}", String.Empty)
                    "by ParentBranchName", (String.Empty, parentName), (String.Empty, $"MissingParent{Guid.NewGuid():N}")
                ]

            for name, (hiddenId, hiddenName), (missingId, missingName) in cases do
                let! hiddenChildId, hidden = postCreateAsync writerClient hiddenId hiddenName
                let! _missingChildId, missing = postCreateAsync writerClient missingId missingName
                let! hiddenBody = hidden.Content.ReadAsStringAsync()
                let! missingBody = missing.Content.ReadAsStringAsync()

                Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{name}: {missingBody}")
                Assert.That(hidden.StatusCode, Is.EqualTo(missing.StatusCode), $"{name}: {hiddenBody}")

                let hiddenError = deserialize<GraceError> hiddenBody
                let missingError = deserialize<GraceError> missingBody

                Assert.That(missingError.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist), name)
                Assert.That(hiddenError.Error, Is.EqualTo(missingError.Error), name)
                Assert.That(hiddenError.Properties.Keys, Is.EquivalentTo(missingError.Properties.Keys), name)

                let! hiddenChild = BranchServerTestHelpers.getBranchResponseAsync repositoryAdminClient repositoryId hiddenChildId
                let! hiddenChildBody = hiddenChild.Content.ReadAsStringAsync()
                Assert.That(hiddenChild.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"{name}: {hiddenChildBody}")

            let! branchCountAfterRefusals = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync repositoryAdminClient repositoryId
            let! parentEventsAfterRefusals = parentEventCountAsync ()
            Assert.That(branchCountAfterRefusals.Length, Is.EqualTo(branchCountBefore.Length))
            Assert.That(parentEventsAfterRefusals, Is.EqualTo(parentEventsBefore))

            for name, client in
                [
                    "creator", creatorClient
                    "branch admin", branchAdminClient
                    "repository admin", repositoryAdminClient
                ] do
                let! childId, created = postCreateAsync client parentBranchId parentName
                let! createdBody = created.Content.ReadAsStringAsync()
                Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{name}: {createdBody}")

                let! child = BranchServerTestHelpers.getBranchResponseAsync client repositoryId childId
                do! BranchServerTestHelpers.assertOk child
                let! childReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> child
                Assert.That(childReturnValue.ReturnValue.ParentBranchId, Is.EqualTo(Guid.Parse(parentBranchId)), name)
        }

    /// Verifies Issue #1251 for a named new parent: a Repository contributor outside a private Branch's audience who moves
    /// their own Branch under it, or deletes their own Branch reassigning its child to it, gets the answer a missing new
    /// parent gets, by NewParentBranchId and by NewParentBranchName, and nothing moves or is deleted, while the creator, a
    /// Branch admin and a Repository admin move and reassign to that Branch.
    [<Test>]
    member _.HiddenNewParentAnswersAsMissingParentForMoveAndDelete() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let writerUserId = $"{Guid.NewGuid()}"
            let branchAdminUserId = $"{Guid.NewGuid()}"
            let repositoryAdminUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "HiddenNewParent"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId writerUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId branchAdminUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId repositoryAdminUserId "RepositoryAdmin"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use writerClient = BranchServerTestHelpers.createClientWithUserId writerUserId
            use branchAdminClient = BranchServerTestHelpers.createClientWithUserId branchAdminUserId
            use repositoryAdminClient = BranchServerTestHelpers.createClientWithUserId repositoryAdminUserId

            let! branches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync writerClient repositoryId
            let rootBranch = branches |> Array.exactlyOne

            /// Enables promotions on a Branch, so it can be a parent at create and on a move.
            let enablePromotionAsync (client: HttpClient) (branchId: string) =
                task {
                    let parameters = Parameters.Branch.EnableFeatureParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.BranchId <- branchId
                    parameters.Enabled <- true
                    parameters.CorrelationId <- generateCorrelationId ()
                    let! response = client.PostAsync("/branch/enablePromotion", createJsonContent parameters)
                    do! BranchServerTestHelpers.assertOk response
                }

            /// Reads a Branch, deleted or not, as the Repository admin.
            let getBranchAsync (branchId: string) =
                task {
                    let parameters = BranchServerTestHelpers.getBranchParameters repositoryId branchId
                    parameters.IncludeDeleted <- true
                    let! response = repositoryAdminClient.PostAsync("/branch/get", createJsonContent parameters)
                    do! BranchServerTestHelpers.assertOk response
                    let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> response
                    return returnValue.ReturnValue
                }

            let targetName = $"HiddenTarget{Guid.NewGuid():N}"

            let! targetBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId rootBranch targetName "Private" "ContributorOwned"

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId targetBranchId branchAdminUserId "BranchAdmin"
            // A move needs a new parent that allows promotions; enabling it leaves visibility as the only check a hidden
            // new parent fails.
            do! enablePromotionAsync creatorClient targetBranchId

            /// Creates, as the client, a Branch to move and a Branch with one child to delete; returns their BranchIds.
            let createOwnBranchesAsync (client: HttpClient) =
                task {
                    let! moverId =
                        BranchServerTestHelpers.createBranchWithVisibilityAsync
                            client
                            repositoryId
                            rootBranch
                            $"Mover{Guid.NewGuid():N}"
                            "Private"
                            "ContributorOwned"

                    let! doomedId =
                        BranchServerTestHelpers.createBranchWithVisibilityAsync
                            client
                            repositoryId
                            rootBranch
                            $"Doomed{Guid.NewGuid():N}"
                            "Private"
                            "ContributorOwned"

                    do! enablePromotionAsync client doomedId
                    let! doomed = getBranchAsync doomedId

                    let! childId =
                        BranchServerTestHelpers.createBranchWithVisibilityAsync
                            client
                            repositoryId
                            doomed
                            $"DoomedChild{Guid.NewGuid():N}"
                            "Private"
                            "ContributorOwned"

                    return moverId, doomedId, childId
                }

            /// Posts a move of the Branch under a new parent named by ID, by name, or both.
            let postMoveAsync (client: HttpClient) (branchId: string) newParentBranchId newParentBranchName =
                let parameters = Parameters.Branch.UpdateParentBranchParameters()
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- branchId
                parameters.NewParentBranchId <- newParentBranchId
                parameters.NewParentBranchName <- newParentBranchName
                parameters.CorrelationId <- generateCorrelationId ()
                client.PostAsync("/branch/updateParentBranch", createJsonContent parameters)

            /// Posts a delete of the Branch that reassigns its children to a new parent named by ID, by name, or both.
            let postDeleteAsync (client: HttpClient) (branchId: string) newParentBranchId newParentBranchName =
                let parameters = Parameters.Branch.DeleteBranchParameters()
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- branchId
                parameters.DeleteReason <- "Hidden new parent test"
                parameters.ReassignChildBranches <- true
                parameters.NewParentBranchId <- newParentBranchId
                parameters.NewParentBranchName <- newParentBranchName
                parameters.CorrelationId <- generateCorrelationId ()
                client.PostAsync("/branch/delete", createJsonContent parameters)

            let! writerMoverId, writerDoomedId, writerChildId = createOwnBranchesAsync writerClient

            let cases =
                [
                    "by NewParentBranchId", (targetBranchId, String.Empty), ($"{Guid.NewGuid()}", String.Empty)
                    "by NewParentBranchName", (String.Empty, targetName), (String.Empty, $"MissingParent{Guid.NewGuid():N}")
                ]

            let routes =
                [
                    "/branch/updateParentBranch", postMoveAsync writerClient writerMoverId
                    "/branch/delete", postDeleteAsync writerClient writerDoomedId
                ]

            for route, post in routes do
                for name, (hiddenId, hiddenName), (missingId, missingName) in cases do
                    let! hidden = post hiddenId hiddenName
                    let! missing = post missingId missingName
                    let! hiddenBody = hidden.Content.ReadAsStringAsync()
                    let! missingBody = missing.Content.ReadAsStringAsync()

                    Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{route} {name}: {missingBody}")
                    Assert.That(hidden.StatusCode, Is.EqualTo(missing.StatusCode), $"{route} {name}: {hiddenBody}")

                    let hiddenError = deserialize<GraceError> hiddenBody
                    let missingError = deserialize<GraceError> missingBody

                    Assert.That(missingError.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist), $"{route} {name}")
                    Assert.That(hiddenError.Error, Is.EqualTo(missingError.Error), $"{route} {name}")
                    Assert.That(hiddenError.Properties.Keys, Is.EquivalentTo(missingError.Properties.Keys), $"{route} {name}")

            let! writerMover = getBranchAsync writerMoverId
            let! writerDoomed = getBranchAsync writerDoomedId
            let! writerChild = getBranchAsync writerChildId
            Assert.That(writerMover.ParentBranchId, Is.EqualTo(rootBranch.BranchId), "The writer's Branch did not move.")
            Assert.That(writerDoomed.DeletedAt, Is.EqualTo(None), "The writer's Branch stays live.")
            Assert.That(writerChild.ParentBranchId, Is.EqualTo(Guid.Parse(writerDoomedId)), "The writer's child did not move.")

            for name, client, (newParentBranchId, newParentBranchName) in
                [
                    "creator", creatorClient, (targetBranchId, String.Empty)
                    "branch admin", branchAdminClient, (String.Empty, targetName)
                    "repository admin", repositoryAdminClient, (targetBranchId, targetName)
                ] do
                let! moverId, doomedId, childId = createOwnBranchesAsync client

                let! moved = postMoveAsync client moverId newParentBranchId newParentBranchName
                let! movedBody = moved.Content.ReadAsStringAsync()
                Assert.That(moved.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{name}: {movedBody}")

                let! deleted = postDeleteAsync client doomedId newParentBranchId newParentBranchName
                let! deletedBody = deleted.Content.ReadAsStringAsync()
                Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{name}: {deletedBody}")

                let! mover = getBranchAsync moverId
                let! doomed = getBranchAsync doomedId
                let! child = getBranchAsync childId
                Assert.That(mover.ParentBranchId, Is.EqualTo(Guid.Parse(targetBranchId)), name)
                Assert.That(doomed.DeletedAt.IsSome, Is.True, name)
                Assert.That(child.ParentBranchId, Is.EqualTo(Guid.Parse(targetBranchId)), name)
        }

    /// Verifies hash-based content reads require an observable reference owner and do not treat known hashes as capabilities.
    [<Test>]
    member _.HashOwnedPrivateBranchContentIsHiddenFromRepositoryReaderAndVisibleToBranchAdmin() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let branchAdminUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityHashReads"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId
            use branchAdminClient = BranchServerTestHelpers.createClientWithUserId branchAdminUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne
            let branchName = $"PrivateHashRead{Guid.NewGuid():N}"

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId parentBranch branchName "Private" "ContributorOwned"

            let! creatorBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk creatorBranchResponse
            let! creatorBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> creatorBranchResponse
            let creatorBranch = creatorBranchReturnValue.ReturnValue

            let payload = Encoding.UTF8.GetBytes($"private-hash-owned-content-{Guid.NewGuid():N}")

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath $"private/hash/{Guid.NewGuid():N}.txt")
                    (BranchServerTestHelpers.sha256Hex payload)
                    (BranchServerTestHelpers.blake3Hex payload)
                    String.Empty
                    false
                    (int64 payload.Length)

            let privateRoot = BranchServerTestHelpers.createRootDirectoryVersion repositoryId fileVersion

            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload fileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ privateRoot ]

            let! privateSaveResponse =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    creatorBranch
                    privateRoot.DirectoryVersionId
                    privateRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk privateSaveResponse

            let! observerListContents =
                BranchServerTestHelpers.listContentsByShaHashWithClientResponseAsync observerClient repositoryId parentBranch privateRoot.Sha256Hash

            let! observerListContentsBody = observerListContents.Content.ReadAsStringAsync()
            Assert.That(observerListContents.StatusCode, Is.EqualTo(HttpStatusCode.OK), observerListContentsBody)

            let observerContents = (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> observerListContentsBody).ReturnValue

            Assert.That(observerContents, Is.Empty)

            let! observerRecursiveSize =
                BranchServerTestHelpers.getRecursiveSizeByShaHashWithClientResponseAsync observerClient repositoryId parentBranch privateRoot.Sha256Hash

            let! observerRecursiveSizeBody = observerRecursiveSize.Content.ReadAsStringAsync()
            Assert.That(observerRecursiveSize.StatusCode, Is.EqualTo(HttpStatusCode.OK), observerRecursiveSizeBody)

            let observerSize = (deserialize<GraceReturnValue<int64>> observerRecursiveSizeBody).ReturnValue

            Assert.That(observerSize, Is.EqualTo(Constants.InitialDirectorySize))

            let! observerVersion =
                BranchServerTestHelpers.getVersionByShaHashWithClientResponseAsync observerClient repositoryId parentBranch privateRoot.Sha256Hash

            let! observerVersionBody = observerVersion.Content.ReadAsStringAsync()
            Assert.That(observerVersion.StatusCode, Is.EqualTo(HttpStatusCode.OK), observerVersionBody)

            let observerDirectoryIds = (deserialize<GraceReturnValue<Guid array>> observerVersionBody).ReturnValue

            Assert.That(observerDirectoryIds, Is.Empty)

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId privateBranchId branchAdminUserId "BranchAdmin"

            let! branchAdminListContents =
                BranchServerTestHelpers.listContentsByShaHashWithClientResponseAsync branchAdminClient repositoryId creatorBranch privateRoot.Sha256Hash

            let! branchAdminListContentsBody = branchAdminListContents.Content.ReadAsStringAsync()
            Assert.That(branchAdminListContents.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchAdminListContentsBody)

            let branchAdminContents = (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> branchAdminListContentsBody).ReturnValue

            Assert.That(
                branchAdminContents
                |> Array.exists (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.DirectoryVersionId = privateRoot.DirectoryVersionId),
                Is.True
            )

            let! branchAdminRecursiveSize =
                BranchServerTestHelpers.getRecursiveSizeByShaHashWithClientResponseAsync branchAdminClient repositoryId creatorBranch privateRoot.Sha256Hash

            let! branchAdminRecursiveSizeBody = branchAdminRecursiveSize.Content.ReadAsStringAsync()
            Assert.That(branchAdminRecursiveSize.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchAdminRecursiveSizeBody)

            let branchAdminSize = (deserialize<GraceReturnValue<int64>> branchAdminRecursiveSizeBody).ReturnValue

            Assert.That(branchAdminSize, Is.EqualTo(fileVersion.Size))

            let! branchAdminVersion =
                BranchServerTestHelpers.getVersionByShaHashWithClientResponseAsync branchAdminClient repositoryId creatorBranch privateRoot.Sha256Hash

            let! branchAdminVersionBody = branchAdminVersion.Content.ReadAsStringAsync()
            Assert.That(branchAdminVersion.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchAdminVersionBody)

            let branchAdminDirectoryIds = (deserialize<GraceReturnValue<Guid array>> branchAdminVersionBody).ReturnValue

            Assert.That(branchAdminDirectoryIds, Does.Contain(privateRoot.DirectoryVersionId))
        }

    /// Verifies hidden ReferenceId version traversal does not rewrite the public response around the private branch.
    [<Test>]
    member _.GetVersionWithHiddenReferenceIdDoesNotExposePrivateBranchIdentity() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityHiddenReferenceVersion"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"HiddenVersionRef{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            let! creatorBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk creatorBranchResponse
            let! creatorBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> creatorBranchResponse
            let creatorBranch = creatorBranchReturnValue.ReturnValue

            let! privateSaveResponse = BranchServerTestHelpers.saveBranchWithClientAsync creatorClient repositoryId creatorBranch
            Assert.That(privateSaveResponse.ReturnValue, Is.Not.Empty)

            let! savedPrivateBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk savedPrivateBranchResponse
            let! savedPrivateBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> savedPrivateBranchResponse
            let privateReferenceId = savedPrivateBranchReturnValue.ReturnValue.LatestSave.ReferenceId

            Assert.That(privateReferenceId, Is.Not.EqualTo(ReferenceId.Empty))

            let! observerVersion =
                BranchServerTestHelpers.getVersionByReferenceIdWithClientResponseAsync observerClient repositoryId parentBranch privateReferenceId

            let! observerVersionBody = observerVersion.Content.ReadAsStringAsync()
            Assert.That(observerVersion.StatusCode, Is.EqualTo(HttpStatusCode.OK), observerVersionBody)

            let observerDirectoryIds = (deserialize<GraceReturnValue<Guid array>> observerVersionBody).ReturnValue

            Assert.That(observerDirectoryIds, Is.Empty)
            Assert.That(observerVersionBody, Does.Not.Contain(privateBranchId))
            Assert.That(observerVersionBody, Does.Contain($"{parentBranch.BranchId}"))
        }

    /// Every route that reads a Branch needs BranchRead on it (#1926). A caller without it gets the answer a missing Branch
    /// gets. Naming a readable Branch doesn't open another one: its parent, or a Reference that belongs to another Branch,
    /// needs BranchRead there too.
    [<Test>]
    member _.BranchReadsRequireBranchReadOnTheBranchTheDataComesFrom() =
        /// Fills in the Branch a request names.
        let onBranch repositoryId (branchId: BranchId) (parameters: #Parameters.Branch.BranchParameters) =
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.CorrelationId <- generateCorrelationId ()
            box parameters

        /// The four routes that can name a Reference, for one Branch and Reference.
        let referenceRoutes repositoryId (branchId: BranchId) (referenceId: ReferenceId) =
            [
                "/branch/getReference", onBranch repositoryId branchId (Parameters.Branch.GetReferenceParameters(ReferenceId = $"{referenceId}"))
                "/branch/getVersion", onBranch repositoryId branchId (Parameters.Branch.GetBranchVersionParameters(ReferenceId = $"{referenceId}"))
                "/branch/listContents", onBranch repositoryId branchId (Parameters.Branch.ListContentsParameters(ReferenceId = $"{referenceId}"))
                "/branch/getRecursiveSize", onBranch repositoryId branchId (Parameters.Branch.ListContentsParameters(ReferenceId = $"{referenceId}"))
            ]

        let getParentBranch repositoryId (branchId: BranchId) =
            "/branch/getParentBranch", onBranch repositoryId branchId (Parameters.Branch.GetBranchParameters())

        /// The routes that return only the named Branch's own data.
        let ownRoutes repositoryId (branchId: BranchId) =
            [
                "/branch/getEvents", onBranch repositoryId branchId (Parameters.Branch.GetBranchParameters())

                "/branch/getDiffsForReferenceType",
                onBranch repositoryId branchId (Parameters.Branch.GetDiffsForReferenceTypeParameters(ReferenceType = nameof ReferenceType.Save))

                for name in
                    [
                        "getReferences"
                        "getCheckpoints"
                        "getCommits"
                        "getExternals"
                        "getPromotions"
                        "getSaves"
                        "getTags"
                    ] do
                    $"/branch/{name}", onBranch repositoryId branchId (Parameters.Branch.GetReferencesParameters(MaxCount = 5))
            ]

        let allRoutes repositoryId branchId referenceId =
            getParentBranch repositoryId branchId
            :: referenceRoutes repositoryId branchId referenceId
            @ ownRoutes repositoryId branchId

        /// Sends one request, and returns its status and body.
        let postAsync (client: HttpClient) (route: string, parameters: obj) =
            task {
                use! response = client.PostAsync(route, createJsonContent parameters)
                let! body = response.Content.ReadAsStringAsync()
                return response.StatusCode, body
            }

        /// The ReturnValue of a successful answer, as text.
        let returnValueAsync (client: HttpClient) (route: string, parameters: obj) =
            task {
                let! status, body = postAsync client (route, parameters)
                Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{route}: {body}")
                use json = System.Text.Json.JsonDocument.Parse body
                return json.RootElement.GetProperty("ReturnValue").GetRawText()
            }

        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "BranchReadGrant"
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let main = branches |> Array.exactlyOne

            /// Creates a child of main with one Save that has its own file.
            let createSavedBranchAsync (name: string) =
                task {
                    let! branch = BranchServerTestHelpers.createBranchAsync repositoryId main $"{name}{Guid.NewGuid():N}"

                    let! saved, _, referenceId =
                        BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync repositoryId branch $"{name}.txt" $"{name} {Guid.NewGuid()}"

                    return saved, referenceId
                }

            let! granted, grantedReferenceId = createSavedBranchAsync "Granted"
            let! _, otherReferenceId = createSavedBranchAsync "Other"

            let repositoryReaderId = $"{Guid.NewGuid()}"
            let branchReaderId = $"{Guid.NewGuid()}"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId repositoryReaderId "RepositoryReader"
            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId $"{granted.BranchId}" branchReaderId "BranchReader"
            use noRole = BranchServerTestHelpers.createClientWithUserId $"{Guid.NewGuid()}"
            use repositoryReader = BranchServerTestHelpers.createClientWithUserId repositoryReaderId
            use branchReader = BranchServerTestHelpers.createClientWithUserId branchReaderId

            let routes = allRoutes repositoryId granted.BranchId grantedReferenceId
            Assert.That(List.length routes, Is.EqualTo 14)

            for request, missingRequest in List.zip routes (allRoutes repositoryId (Guid.NewGuid()) grantedReferenceId) do
                let! status, body = postAsync noRole request
                let! missingStatus, missingBody = postAsync noRole missingRequest
                Assert.That(status, Is.EqualTo HttpStatusCode.NotFound, $"{fst request} with no role: {body}")
                Assert.That(missingStatus, Is.EqualTo HttpStatusCode.NotFound, $"{fst request} for a missing Branch: {missingBody}")
                Assert.That((deserialize<GraceError> body).Error, Is.EqualTo((deserialize<GraceError> missingBody).Error), fst request)

            let! parentForReader = returnValueAsync repositoryReader (getParentBranch repositoryId granted.BranchId)
            Assert.That(parentForReader, Does.Contain $"{main.BranchId}")

            // Both readers get the same data, and it is the Save's own.
            for request in
                referenceRoutes repositoryId granted.BranchId grantedReferenceId
                @ ownRoutes repositoryId granted.BranchId do
                let! forReader = returnValueAsync repositoryReader request
                let! forBranchReader = returnValueAsync branchReader request
                Assert.That(forBranchReader, Is.EqualTo forReader, fst request)

                match fst request with
                | "/branch/getReference"
                | "/branch/getReferences"
                | "/branch/getSaves" -> Assert.That(forBranchReader, Does.Contain $"{grantedReferenceId}", fst request)
                | "/branch/getEvents" -> Assert.That(forBranchReader, Does.Contain $"{granted.BranchId}", fst request)
                | _ -> ()

            for request, missingRequest in
                List.zip (referenceRoutes repositoryId granted.BranchId grantedReferenceId) (referenceRoutes repositoryId granted.BranchId (Guid.NewGuid())) do
                let! found = returnValueAsync branchReader request
                let! missing = returnValueAsync branchReader missingRequest
                Assert.That(found, Is.Not.EqualTo missing, $"{fst request}: the Branch's own Reference is found.")

            // A Reference on a Branch the caller can't read answers as one that doesn't exist.
            for request, missingRequest in
                List.zip (referenceRoutes repositoryId granted.BranchId otherReferenceId) (referenceRoutes repositoryId granted.BranchId (Guid.NewGuid())) do
                let! forReader = returnValueAsync repositoryReader request
                let! forBranchReader = returnValueAsync branchReader request
                let! missing = returnValueAsync branchReader missingRequest
                Assert.That(forReader, Is.Not.EqualTo missing, $"{fst request}: a Repository reader can read the other Branch.")
                Assert.That(forBranchReader, Is.EqualTo missing, $"{fst request}: a reader of one Branch can't read another's Reference.")

            // The caller already knows the parent's ID from their own Branch, so the refusal says what is missing.
            let! parentStatus, parentBody = postAsync branchReader (getParentBranch repositoryId granted.BranchId)
            Assert.That(parentStatus, Is.EqualTo HttpStatusCode.Forbidden, parentBody)
            Assert.That(parentBody, Is.EqualTo "You don't have permission to read this Branch's parent Branch.")

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId $"{main.BranchId}" branchReaderId "BranchReader"
            let! parent = returnValueAsync branchReader (getParentBranch repositoryId granted.BranchId)
            Assert.That(parent, Does.Contain $"{main.BranchId}")
        }

    /// Verifies the same-prefix root pair never shares a prefix with the empty root every new repository stores. The fixed
    /// path prefix is one whose first same-prefix group is the empty root's, so the helper must skip it.
    [<Test>]
    member _.SameBlake3PrefixRootPairSkipsTheEmptyRootPrefix() =
        let repositoryId = $"{Guid.NewGuid()}"
        let pathPrefix = "empty-root-prefix/644"

        let emptyRootBlake3Hash = string (computeBlake3ForDirectory (RelativePath Constants.RootDirectoryPath) Array.empty<DirectoryVersionPreimageEntry>)

        let firstSharedPrefix =
            [|
                for index in 0..512 ->
                    let _, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"{pathPrefix}/{index}"
                    (string root.Blake3Hash).Substring(0, 2)
            |]
            |> Array.countBy id
            |> Array.find (fun (_, count) -> count >= 2)
            |> fst

        Assert.That(emptyRootBlake3Hash, Does.StartWith(firstSharedPrefix), "The fixed path prefix still reaches the empty root's prefix first.")

        let _, firstRoot, _, secondRoot, sharedPrefix = BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId pathPrefix

        Assert.That(sharedPrefix.Length, Is.EqualTo(2))
        Assert.That(string firstRoot.Blake3Hash, Does.StartWith(sharedPrefix))
        Assert.That(string secondRoot.Blake3Hash, Does.StartWith(sharedPrefix))
        Assert.That(emptyRootBlake3Hash, Does.Not.StartWith(sharedPrefix))

    /// Verifies public hash reads resolve after visibility filtering when a hidden root shares the requested prefix.
    [<Test>]
    member _.PublicBranchHashLookupIgnoresHiddenSamePrefixRoot() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityHashPrefix"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne

            let! visibleBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"VisibleHashPrefix{Guid.NewGuid():N}"
                    "Public"
                    "RepositoryOwned"

            let! hiddenBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"HiddenHashPrefix{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            let! visibleBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId visibleBranchId
            do! BranchServerTestHelpers.assertOk visibleBranchResponse
            let! visibleBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> visibleBranchResponse
            let visibleBranch = visibleBranchReturnValue.ReturnValue

            let! hiddenBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId hiddenBranchId
            do! BranchServerTestHelpers.assertOk hiddenBranchResponse
            let! hiddenBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> hiddenBranchResponse
            let hiddenBranch = hiddenBranchReturnValue.ReturnValue

            let visibleChild, visibleRoot, hiddenChild, hiddenRoot, sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"visibility-filtered-prefix/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ visibleChild; visibleRoot; hiddenChild; hiddenRoot ]

            let! visibleSaveResponse =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    visibleBranch
                    visibleRoot.DirectoryVersionId
                    visibleRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk visibleSaveResponse

            let! hiddenSaveResponse =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    hiddenBranch
                    hiddenRoot.DirectoryVersionId
                    hiddenRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk hiddenSaveResponse

            let! listContentsResponse =
                BranchServerTestHelpers.listContentsByBlake3HashWithClientResponseAsync observerClient repositoryId visibleBranch (Blake3Hash sharedPrefix)

            let! listContentsBody = listContentsResponse.Content.ReadAsStringAsync()
            Assert.That(listContentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listContentsBody)

            let listContents = (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> listContentsBody).ReturnValue

            Assert.That(
                listContents
                |> Array.exists (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.DirectoryVersionId = visibleRoot.DirectoryVersionId),
                Is.True
            )

            Assert.That(
                listContents
                |> Array.exists (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.DirectoryVersionId = hiddenRoot.DirectoryVersionId),
                Is.False
            )
        }

    /// Verifies branch reference windows discard deleted newest rows before applying visible latest/list limits.
    [<Test>]
    member _.BranchReferenceWindowOrdersActiveRowsPastDeletedNewestRows() =
        let baseInstant = getCurrentInstant ()

        let olderVisibleReference = { Reference.ReferenceDto.Default with ReferenceId = ReferenceId.NewGuid(); CreatedAt = baseInstant }

        let deletedNewestReferences =
            [|
                for index in 1..35 ->
                    { Reference.ReferenceDto.Default with
                        ReferenceId = ReferenceId.NewGuid()
                        CreatedAt = baseInstant.Plus(Duration.FromSeconds(float index))
                        DeletedAt = Some(baseInstant.Plus(Duration.FromSeconds(float (index + 100))))
                    }
            |]

        let activeReferences =
            Array.append [| olderVisibleReference |] deletedNewestReferences
            |> Grace.Server.Branch.activeReferencesLatestFirst

        Assert.That(activeReferences, Has.Length.EqualTo(1))
        Assert.That(activeReferences[0].ReferenceId, Is.EqualTo(olderVisibleReference.ReferenceId))

    /// Verifies public reference-window scan math does not cap legitimate MaxCount values below the caller request.
    [<Test>]
    member _.BranchReferenceScanLimitsHonorMaxCountAboveRefillCap() =
        let requestedMaxCount = 1500

        Assert.That(Grace.Server.Branch.visibleReferenceScanLimitCap requestedMaxCount, Is.EqualTo(requestedMaxCount))
        Assert.That(Grace.Server.Branch.initialVisibleReferenceScanLimit requestedMaxCount, Is.EqualTo(requestedMaxCount))
        Assert.That(Grace.Server.Branch.nextVisibleReferenceScanLimit requestedMaxCount 1024, Is.EqualTo(requestedMaxCount))

    /// Verifies the branch reference-list helper accepts branch authority once instead of owning a per-row branch load seam.
    [<Test>]
    member _.BranchReferenceFilteringUsesSingleBranchAuthorityShape() =
        let filter: Microsoft.AspNetCore.Http.HttpContext -> Branch.BranchDto -> int -> Reference.ReferenceDto seq -> Task<Reference.ReferenceDto array> =
            Grace.Server.Branch.filterVisibleReferenceWindowForBranch

        Assert.That(box filter, Is.Not.Null)

    /// Verifies that regular branches in public repositories default to public repository-owned visibility.
    [<Test>]
    member _.RegularPublicRepositoryBranchDefaultsPublicRepositoryOwned() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityDefaultPublic"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBefore = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBefore |> Array.exactlyOne
            let branchName = $"PublicDefault{Guid.NewGuid():N}"

            let! branchId = BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId parentBranch branchName String.Empty String.Empty

            let! observerResponse = BranchServerTestHelpers.getBranchResponseAsync observerClient repositoryId branchId
            do! BranchServerTestHelpers.assertOk observerResponse
            let! observerReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> observerResponse
            let branch = observerReturnValue.ReturnValue

            Assert.That(branch.Visibility, Is.EqualTo(ResourceVisibility.Public))
            Assert.That(branch.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))

            let! observerAfter = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            Assert.That(observerAfter.Length, Is.EqualTo(observerBefore.Length + 1))

            Assert.That(
                observerAfter
                |> Array.exists (fun candidate -> candidate.BranchId = branch.BranchId),
                Is.True
            )
        }

    /// Verifies that regular branches in private repositories default to private repository-owned visibility.
    [<Test>]
    member _.RegularPrivateRepositoryBranchDefaultsPrivateRepositoryOwned() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityDefaultPrivate"

            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBefore = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBefore |> Array.exactlyOne
            let branchName = $"PrivateDefault{Guid.NewGuid():N}"

            let! branchId = BranchServerTestHelpers.createBranchWithVisibilityAsync creatorClient repositoryId parentBranch branchName String.Empty String.Empty

            let! observerResponse = BranchServerTestHelpers.getBranchResponseAsync observerClient repositoryId branchId
            do! BranchServerTestHelpers.assertOk observerResponse
            let! observerReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> observerResponse
            let branch = observerReturnValue.ReturnValue

            Assert.That(branch.Visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(branch.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))

            let! observerAfter = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            Assert.That(observerAfter.Length, Is.EqualTo(observerBefore.Length + 1))
        }

    /// Verifies the save with directory version ID and SHA prefix hydrates full root hashes scenario.
    [<Test>]
    member _.SaveWithDirectoryVersionIdAndShaPrefixHydratesFullRootHashes() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"RootPrefix{Guid.NewGuid():N}"
            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"prefix/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let rootShaPrefix = (string root.Sha256Hash).Substring(0, 8)
            let! response = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId (Sha256Hash rootShaPrefix)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody)

            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(savedBranch.LatestSave.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(savedBranch.LatestSave.Sha256Hash, Is.EqualTo(root.Sha256Hash))
            Assert.That(savedBranch.LatestSave.Blake3Hash, Is.EqualTo(root.Blake3Hash))
        }

    /// Verifies the save with SHA only slash root hydrates full root hashes scenario.
    [<Test>]
    member _.SaveWithShaOnlySlashRootHydratesFullRootHashes() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"SlashRoot{Guid.NewGuid():N}"

            let root = BranchServerTestHelpers.createSlashRootDirectoryVersion repositoryId

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]

            let! response = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch DirectoryVersionId.Empty root.Sha256Hash
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody)

            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(savedBranch.LatestSave.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(savedBranch.LatestSave.Sha256Hash, Is.EqualTo(root.Sha256Hash))
            Assert.That(savedBranch.LatestSave.Blake3Hash, Is.EqualTo(root.Blake3Hash))
        }

    /// Verifies the save with BLAKE3 full and unique prefix hydrates full root hashes scenario.
    [<Test>]
    member _.SaveWithBlake3FullAndUniquePrefixHydratesFullRootHashes() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! fullHashBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"Blake3Full{Guid.NewGuid():N}"
            let! prefixBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"Blake3Prefix{Guid.NewGuid():N}"
            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"blake3-prefix/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let! fullHashResponse =
                BranchServerTestHelpers.saveReferenceByBlake3ResponseAsync repositoryId fullHashBranch DirectoryVersionId.Empty root.Blake3Hash

            let! fullHashBody = fullHashResponse.Content.ReadAsStringAsync()
            Assert.That(fullHashResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), fullHashBody)

            let rootBlake3Prefix = BranchServerTestHelpers.shortestUniqueBlake3Prefix root.Blake3Hash [ child.Blake3Hash; parentBranch.BasedOn.Blake3Hash ]

            let stableRootBlake3Prefix =
                if rootBlake3Prefix.Length < 16 then
                    (string root.Blake3Hash).Substring(0, 16)
                else
                    rootBlake3Prefix

            let! prefixResponse =
                BranchServerTestHelpers.saveReferenceByBlake3ResponseAsync
                    repositoryId
                    prefixBranch
                    DirectoryVersionId.Empty
                    (Blake3Hash stableRootBlake3Prefix)

            let! prefixBody = prefixResponse.Content.ReadAsStringAsync()
            Assert.That(prefixResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), prefixBody)

            let! fullHashSavedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{fullHashBranch.BranchId}"
            Assert.That(fullHashSavedBranch.LatestSave.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(fullHashSavedBranch.LatestSave.Sha256Hash, Is.EqualTo(root.Sha256Hash))
            Assert.That(fullHashSavedBranch.LatestSave.Blake3Hash, Is.EqualTo(root.Blake3Hash))

            let! prefixSavedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{prefixBranch.BranchId}"
            Assert.That(prefixSavedBranch.LatestSave.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(prefixSavedBranch.LatestSave.Sha256Hash, Is.EqualTo(root.Sha256Hash))
            Assert.That(prefixSavedBranch.LatestSave.Blake3Hash, Is.EqualTo(root.Blake3Hash))
        }

    /// Verifies the save with mismatched SHA and BLAKE3 hash only locators fails before mutation scenario.
    [<Test>]
    member _.SaveWithMismatchedShaAndBlake3HashOnlyLocatorsFailsBeforeMutation() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"MixedHashMismatch{Guid.NewGuid():N}"

            /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
            let firstChild, firstRoot, secondChild, secondRoot, _sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"mixed-hash-mismatch/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ firstChild; firstRoot; secondChild; secondRoot ]

            let! response = BranchServerTestHelpers.saveReferenceByShaAndBlake3ResponseAsync repositoryId branch firstRoot.Sha256Hash secondRoot.Blake3Hash

            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That(responseBody, Does.Contain("Reference root DirectoryVersion does not exist."))

            let! afterBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(afterBranch.LatestSave.ReferenceId, Is.EqualTo(branch.LatestSave.ReferenceId))
            Assert.That(afterBranch.LatestSave.DirectoryId, Is.EqualTo(branch.LatestSave.DirectoryId))
        }

    /// Verifies a save naming a root DirectoryVersion the server does not have answers with the typed missing id.
    [<Test>]
    member _.SaveWithAbsentRootAnswersWithTypedMissingDirectoryVersionId() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AbsentRoot{Guid.NewGuid():N}"
            let _, neverSavedRoot = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"absent-root/{Guid.NewGuid():N}"

            let! response = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch neverSavedRoot.DirectoryVersionId neverSavedRoot.Sha256Hash

            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That(responseBody, Does.Contain("Reference root DirectoryVersion does not exist."))

            Assert.That(
                Grace.Types.DirectoryVersion.MissingDirectoryVersions.get (deserialize<GraceError> responseBody),
                Is.EqualTo([| neverSavedRoot.DirectoryVersionId |])
            )
        }

    /// Verifies SaveDirectoryVersions names a child the server does not have, and leaves out ids in the same request.
    [<Test>]
    member _.SaveDirectoryVersionsWithAbsentChildAnswersWithTypedMissingDirectoryVersionId() =
        task {
            let repositoryId = repositoryIds[0]
            let neverSavedChild, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"absent-child/{Guid.NewGuid():N}"

            let parameters = Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(BranchId = repositoryDefaultBranchIds[0])
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()
            parameters.DirectoryVersions.Add(root)

            let! response = Client.PostAsync("/directory/saveDirectoryVersions", createJsonContent parameters)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)

            Assert.That(
                Grace.Types.DirectoryVersion.MissingDirectoryVersions.get (deserialize<GraceError> responseBody),
                Is.EqualTo([| neverSavedChild.DirectoryVersionId |])
            )
        }

    /// Verifies the assign with SHA only root prefix ignores newer child directory match scenario.
    [<Test>]
    member _.AssignWithShaOnlyRootPrefixIgnoresNewerChildDirectoryMatch() =
        task {
            // A fixture-owned Repository keeps other tests' roots from sharing the fixed 3-character prefix.
            let repositoryId = repositoryIds[assignPrefixRepositoryIndex]
            let branchId = repositoryDefaultBranchIds[assignPrefixRepositoryIndex]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AssignRootPrefix{Guid.NewGuid():N}"

            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root, sharedPrefix = BranchServerTestHelpers.createDotRootWithChildShaPrefixCollision repositoryId [ parentBranch.BasedOn.Sha256Hash ]

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root; child ]
            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch

            let! response = BranchServerTestHelpers.assignReferenceResponseAsync repositoryId branch DirectoryVersionId.Empty (Sha256Hash sharedPrefix)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody)

            let! assignedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(assignedBranch.LatestPromotion.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(assignedBranch.LatestPromotion.Sha256Hash, Is.EqualTo(root.Sha256Hash))
            Assert.That(assignedBranch.LatestPromotion.Blake3Hash, Is.EqualTo(root.Blake3Hash))
        }

    /// Verifies the assign with BLAKE3 only root prefix ignores newer child directory match scenario.
    [<Test>]
    member _.AssignWithBlake3OnlyRootPrefixIgnoresNewerChildDirectoryMatch() =
        task {
            // A fixture-owned Repository keeps other tests' roots from sharing the fixed 3-character prefix.
            let repositoryId = repositoryIds[assignPrefixRepositoryIndex]
            let branchId = repositoryDefaultBranchIds[assignPrefixRepositoryIndex]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AssignBlake3Prefix{Guid.NewGuid():N}"

            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root, sharedPrefix = BranchServerTestHelpers.createDotRootWithChildBlake3PrefixCollision repositoryId [ parentBranch.BasedOn.Blake3Hash ]

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root; child ]
            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch

            let! response = BranchServerTestHelpers.assignReferenceByBlake3ResponseAsync repositoryId branch DirectoryVersionId.Empty (Blake3Hash sharedPrefix)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody)

            let! assignedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(assignedBranch.LatestPromotion.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(assignedBranch.LatestPromotion.Sha256Hash, Is.EqualTo(root.Sha256Hash))
            Assert.That(assignedBranch.LatestPromotion.Blake3Hash, Is.EqualTo(root.Blake3Hash))
        }

    /// Verifies the assign with directory version ID and mismatched BLAKE3 fails before mutation scenario.
    [<Test>]
    member _.AssignWithDirectoryVersionIdAndMismatchedBlake3FailsBeforeMutation() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AssignMismatchedBlake3{Guid.NewGuid():N}"
            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"assign-mismatch/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]
            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch

            let beforeBranch = branch

            let mismatchedBlake3 =
                if (string root.Blake3Hash).StartsWith("0", StringComparison.Ordinal) then
                    Blake3Hash "1fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
                else
                    Blake3Hash "0fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"

            let! response = BranchServerTestHelpers.assignReferenceByBlake3ResponseAsync repositoryId branch root.DirectoryVersionId mismatchedBlake3

            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)

            let! afterBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(afterBranch.LatestPromotion.ReferenceId, Is.EqualTo(beforeBranch.LatestPromotion.ReferenceId))
            Assert.That(afterBranch.LatestPromotion.DirectoryId, Is.EqualTo(beforeBranch.LatestPromotion.DirectoryId))
        }

    /// Verifies the assign with malformed BLAKE3 locator returns validation error before mutation scenario.
    [<Test>]
    member _.AssignWithMalformedBlake3LocatorReturnsValidationErrorBeforeMutation() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AssignMalformedBlake3{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch

            let! response =
                BranchServerTestHelpers.assignReferenceByBlake3ResponseAsync repositoryId branch DirectoryVersionId.Empty (Blake3Hash "not-a-blake3")

            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That((deserialize<GraceError> responseBody).Error, Is.EqualTo(BranchError.getErrorMessage BranchError.InvalidBlake3Hash))

            let! afterBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(afterBranch.LatestPromotion.ReferenceId, Is.EqualTo(branch.LatestPromotion.ReferenceId))
            Assert.That(afterBranch.LatestPromotion.DirectoryId, Is.EqualTo(branch.LatestPromotion.DirectoryId))
        }

    /// Verifies the assign with malformed SHA locator returns validation error before lookup and mutation scenario.
    [<Test>]
    member _.AssignWithMalformedShaLocatorReturnsValidationErrorBeforeLookupAndMutation() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AssignMalformedSha{Guid.NewGuid():N}"
            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"assign-malformed-sha/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]
            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch

            let! response = BranchServerTestHelpers.assignReferenceResponseAsync repositoryId branch root.DirectoryVersionId (Sha256Hash "not-a-sha")

            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That((deserialize<GraceError> responseBody).Error, Is.EqualTo(BranchError.getErrorMessage BranchError.InvalidSha256Hash))

            let! afterBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(afterBranch.LatestPromotion.ReferenceId, Is.EqualTo(branch.LatestPromotion.ReferenceId))
            Assert.That(afterBranch.LatestPromotion.DirectoryId, Is.EqualTo(branch.LatestPromotion.DirectoryId))
        }

    /// Verifies the save with malformed zero and ambiguous BLAKE3 locators fails before mutation scenario.
    [<Test>]
    member _.SaveWithMalformedZeroAndAmbiguousBlake3LocatorsFailsBeforeMutation() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! malformedBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"MalformedBlake3{Guid.NewGuid():N}"
            let! zeroBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"ZeroBlake3{Guid.NewGuid():N}"
            let! ambiguousBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AmbiguousBlake3{Guid.NewGuid():N}"

            /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
            let firstChild, firstRoot, secondChild, secondRoot, sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"ambiguous-branch-blake3/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ firstChild; firstRoot; secondChild; secondRoot ]

            /// Asserts latest save unchanged for integration responses.
            let assertLatestSaveUnchanged repositoryId (beforeBranch: Branch.BranchDto) =
                task {
                    let! afterBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{beforeBranch.BranchId}"
                    Assert.That(afterBranch.LatestSave.ReferenceId, Is.EqualTo(beforeBranch.LatestSave.ReferenceId))
                    Assert.That(afterBranch.LatestSave.DirectoryId, Is.EqualTo(beforeBranch.LatestSave.DirectoryId))
                }

            let! malformedResponse =
                BranchServerTestHelpers.saveReferenceByBlake3ResponseAsync repositoryId malformedBranch DirectoryVersionId.Empty (Blake3Hash "not-a-blake3")

            let! malformedBody = malformedResponse.Content.ReadAsStringAsync()
            Assert.That(malformedResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), malformedBody)
            Assert.That((deserialize<GraceError> malformedBody).Error, Is.EqualTo(BranchError.getErrorMessage BranchError.InvalidBlake3Hash))
            do! assertLatestSaveUnchanged repositoryId malformedBranch

            let! zeroResponse =
                BranchServerTestHelpers.saveReferenceByBlake3ResponseAsync
                    repositoryId
                    zeroBranch
                    DirectoryVersionId.Empty
                    (Blake3Hash "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")

            let! zeroBody = zeroResponse.Content.ReadAsStringAsync()
            Assert.That(zeroResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), zeroBody)
            do! assertLatestSaveUnchanged repositoryId zeroBranch

            let! ambiguousResponse =
                BranchServerTestHelpers.saveReferenceByBlake3ResponseAsync repositoryId ambiguousBranch DirectoryVersionId.Empty (Blake3Hash sharedPrefix)

            let! ambiguousBody = ambiguousResponse.Content.ReadAsStringAsync()
            Assert.That(ambiguousResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), ambiguousBody)
            Assert.That((deserialize<GraceError> ambiguousBody).Error, Does.Contain("ambiguous"))
            do! assertLatestSaveUnchanged repositoryId ambiguousBranch
        }

    /// Verifies the reference creation routes reject ambiguous BLAKE3 root prefix before mutation scenario.
    [<Test>]
    member _.ReferenceCreationRoutesRejectAmbiguousBlake3RootPrefixBeforeMutation() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! saveBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AmbiguousSave{Guid.NewGuid():N}"
            let! commitBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AmbiguousCommit{Guid.NewGuid():N}"
            let! promoteBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AmbiguousPromote{Guid.NewGuid():N}"
            let! assignBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AmbiguousAssign{Guid.NewGuid():N}"

            /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
            let firstChild, firstRoot, secondChild, secondRoot, sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"ambiguous-reference-create/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ firstChild; firstRoot; secondChild; secondRoot ]

            do! BranchServerTestHelpers.enableCommitAsync repositoryId commitBranch
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId promoteBranch
            do! BranchServerTestHelpers.enableAssignAsync repositoryId assignBranch

            /// Asserts ambiguous response for integration responses.
            let assertAmbiguousResponse (response: HttpResponseMessage) =
                task {
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
                    Assert.That((deserialize<GraceError> body).Error, Does.Contain("ambiguous"))
                }

            let! saveResponse = BranchServerTestHelpers.createReferenceByBlake3ResponseAsync "/branch/save" repositoryId saveBranch (Blake3Hash sharedPrefix)

            do! assertAmbiguousResponse saveResponse

            let! commitResponse = BranchServerTestHelpers.commitReferenceByBlake3ResponseAsync repositoryId commitBranch (Blake3Hash sharedPrefix)

            do! assertAmbiguousResponse commitResponse

            let! promoteResponse =
                task {
                    // The root is resolved before the source and base are checked, so placeholders show the ambiguity.
                    let parameters =
                        BranchServerTestHelpers.promoteParameters
                            repositoryId
                            promoteBranch
                            promoteBranch
                            (Guid.NewGuid())
                            (Guid.NewGuid())
                            Grace.Types.Common.DirectoryVersion.Default

                    parameters.SourceBranchId <- Guid.NewGuid()
                    parameters.Sha256Hash <- String.Empty
                    parameters.Blake3Hash <- Blake3Hash sharedPrefix
                    return! Client.PostAsync("/branch/promote", createJsonContent parameters)
                }

            do! assertAmbiguousResponse promoteResponse

            let! assignResponse =
                BranchServerTestHelpers.assignReferenceByBlake3ResponseAsync repositoryId assignBranch DirectoryVersionId.Empty (Blake3Hash sharedPrefix)

            do! assertAmbiguousResponse assignResponse

            let! afterSaveBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{saveBranch.BranchId}"
            Assert.That(afterSaveBranch.LatestSave.ReferenceId, Is.EqualTo(saveBranch.LatestSave.ReferenceId))
            Assert.That(afterSaveBranch.LatestSave.DirectoryId, Is.EqualTo(saveBranch.LatestSave.DirectoryId))

            let! afterCommitBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{commitBranch.BranchId}"
            Assert.That(afterCommitBranch.LatestCommit.ReferenceId, Is.EqualTo(commitBranch.LatestCommit.ReferenceId))
            Assert.That(afterCommitBranch.LatestCommit.DirectoryId, Is.EqualTo(commitBranch.LatestCommit.DirectoryId))

            let! afterPromoteBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{promoteBranch.BranchId}"
            Assert.That(afterPromoteBranch.LatestPromotion.ReferenceId, Is.EqualTo(promoteBranch.LatestPromotion.ReferenceId))
            Assert.That(afterPromoteBranch.LatestPromotion.DirectoryId, Is.EqualTo(promoteBranch.LatestPromotion.DirectoryId))

            let! afterAssignBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{assignBranch.BranchId}"
            Assert.That(afterAssignBranch.LatestPromotion.ReferenceId, Is.EqualTo(assignBranch.LatestPromotion.ReferenceId))
            Assert.That(afterAssignBranch.LatestPromotion.DirectoryId, Is.EqualTo(assignBranch.LatestPromotion.DirectoryId))
        }

    /// Verifies the save with ambiguous BLAKE3 prefix and matching SHA creates reference for paired root scenario.
    [<Test>]
    member _.SaveWithAmbiguousBlake3PrefixAndMatchingShaCreatesReferenceForPairedRoot() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"PairedHashSave{Guid.NewGuid():N}"

            /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
            let firstChild, firstRoot, secondChild, secondRoot, sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"paired-hash-save/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ firstChild; firstRoot; secondChild; secondRoot ]

            let! response = BranchServerTestHelpers.saveReferenceByShaAndBlake3ResponseAsync repositoryId branch firstRoot.Sha256Hash (Blake3Hash sharedPrefix)

            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let! afterBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(afterBranch.LatestSave.DirectoryId, Is.EqualTo(firstRoot.DirectoryVersionId))
            Assert.That(afterBranch.LatestSave.Sha256Hash, Is.EqualTo(firstRoot.Sha256Hash))
            Assert.That(afterBranch.LatestSave.Blake3Hash, Is.EqualTo(firstRoot.Blake3Hash))
        }

    /// Verifies the branch hash queries reject ambiguous BLAKE3 prefix instead of returning empty success scenario.
    [<Test>]
    member _.BranchHashQueriesRejectAmbiguousBlake3PrefixInsteadOfReturningEmptySuccess() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AmbiguousBranchHashQuery{Guid.NewGuid():N}"

            /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
            let firstChild, firstRoot, secondChild, secondRoot, sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"ambiguous-branch-query/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ firstChild; firstRoot; secondChild; secondRoot ]

            let! firstSaveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch firstRoot.DirectoryVersionId firstRoot.Sha256Hash
            do! BranchServerTestHelpers.assertOk firstSaveResponse

            let! secondSaveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch secondRoot.DirectoryVersionId secondRoot.Sha256Hash
            do! BranchServerTestHelpers.assertOk secondSaveResponse

            /// Asserts ambiguous for integration responses.
            let assertAmbiguous (response: HttpResponseMessage) =
                task {
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
                    Assert.That((deserialize<GraceError> body).Error, Does.Contain("ambiguous"))
                }

            let! getVersionResponse =
                BranchServerTestHelpers.getVersionByShaAndBlake3HashResponseAsync repositoryId branch (Sha256Hash String.Empty) (Blake3Hash sharedPrefix)

            do! assertAmbiguous getVersionResponse

            let! listContentsResponse =
                BranchServerTestHelpers.listContentsByShaAndBlake3HashResponseAsync repositoryId branch (Sha256Hash String.Empty) (Blake3Hash sharedPrefix)

            do! assertAmbiguous listContentsResponse

            let! recursiveSizeResponse = BranchServerTestHelpers.getRecursiveSizeByBlake3HashResponseAsync repositoryId branch (Blake3Hash sharedPrefix)

            do! assertAmbiguous recursiveSizeResponse
        }

    /// Verifies the save with SHA only child directory prefix does not create root reference scenario.
    [<Test>]
    member _.SaveWithShaOnlyChildDirectoryPrefixDoesNotCreateRootReference() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"ChildPrefix{Guid.NewGuid():N}"
            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"child-prefix/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let childOnlyPrefix =
                let shortestPrefix = BranchServerTestHelpers.shortestUniquePrefix child.Sha256Hash [ root.Sha256Hash; parentBranch.BasedOn.Sha256Hash ]

                (string child.Sha256Hash).Substring(0, Math.Max(16, shortestPrefix.Length))

            let! response = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch DirectoryVersionId.Empty (Sha256Hash childOnlyPrefix)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That(responseBody, Does.Contain("Reference root DirectoryVersion does not exist."))
        }

    /// Verifies the save with BLAKE3 child directory prefix does not create root reference scenario.
    [<Test>]
    member _.SaveWithBlake3ChildDirectoryPrefixDoesNotCreateRootReference() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"Blake3ChildPrefix{Guid.NewGuid():N}"
            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"blake3-child-prefix/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let childOnlyPrefix = BranchServerTestHelpers.shortestUniqueBlake3Prefix child.Blake3Hash [ root.Blake3Hash; parentBranch.BasedOn.Blake3Hash ]

            let stableChildOnlyPrefix =
                if childOnlyPrefix.Length < 16 then
                    (string child.Blake3Hash).Substring(0, 16)
                else
                    childOnlyPrefix

            let! response =
                BranchServerTestHelpers.saveReferenceByBlake3ResponseAsync repositoryId branch DirectoryVersionId.Empty (Blake3Hash stableChildOnlyPrefix)

            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That(responseBody, Does.Contain("Reference root DirectoryVersion does not exist."))
        }

    /// Verifies the get recursive size with child directory BLAKE3 matches SHA lookup scenario.
    [<Test>]
    member _.GetRecursiveSizeWithChildDirectoryBlake3MatchesShaLookup() =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "RecursiveSizeHash"
            let! repositoryBranches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let parentBranch = repositoryBranches |> Array.exactlyOne
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"RecursiveSizeHash{Guid.NewGuid():N}"
            let payload = Encoding.UTF8.GetBytes($"recursive-size-child-{Guid.NewGuid():N}")
            let childPath = RelativePath $"recursive-size/{Guid.NewGuid():N}"
            let filePath = RelativePath $"{childPath}/sample.txt"

            let fileVersion =
                FileVersion.CreateWithHashes
                    filePath
                    (BranchServerTestHelpers.sha256Hex payload)
                    (BranchServerTestHelpers.blake3Hex payload)
                    String.Empty
                    false
                    (int64 payload.Length)

            let child = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId childPath fileVersion
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ child ]

            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload fileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]
            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            do! BranchServerTestHelpers.assertOk saveResponse

            let! shaResponse = BranchServerTestHelpers.getRecursiveSizeBySha256HashResponseAsync repositoryId branch child.Sha256Hash
            let! shaBody = shaResponse.Content.ReadAsStringAsync()
            Assert.That(shaResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), shaBody)

            let shaSize = (deserialize<GraceReturnValue<int64>> shaBody).ReturnValue

            let! blake3Response = BranchServerTestHelpers.getRecursiveSizeByBlake3HashResponseAsync repositoryId branch child.Blake3Hash
            let! blake3Body = blake3Response.Content.ReadAsStringAsync()
            Assert.That(blake3Response.StatusCode, Is.EqualTo(HttpStatusCode.OK), blake3Body)

            let blake3Size = (deserialize<GraceReturnValue<int64>> blake3Body).ReturnValue

            Assert.That(shaSize, Is.EqualTo(fileVersion.Size))
            Assert.That(blake3Size, Is.EqualTo(shaSize))
            Assert.That(blake3Size, Is.Not.EqualTo(Constants.InitialDirectorySize))
        }

    /// Verifies that the checked-in contract publishes the three branch hash lookup operations with paired locators, then
    /// resolves one known root through the real F# SDK with a SHA-256 prefix only, a BLAKE3 prefix only, and both.
    [<Test; NonParallelizable>]
    member _.PublishedBranchHashLookupOperationsResolveKnownRootThroughSdk() =
        task {
            let openApiRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI"))

            let published =
                [
                    "/branch/getVersion", "GetBranchVersion", "GetBranchVersionParameters"
                    "/branch/listContents", "ListBranchContents", "ListContentsParameters"
                    "/branch/getRecursiveSize", "GetBranchRecursiveSize", "GetBranchRecursiveSizeParameters"
                ]

            /// Returns the lines nested under the line equal to `header`. YAML indentation is absolute, so a header found at
            /// its indentation inside an already bounded block is that block's direct child.
            let blockUnder (lines: string array) (header: string) =
                let indent = header.Length - header.TrimStart().Length

                match lines |> Array.tryFindIndex (fun line -> line = header) with
                | None -> Array.empty
                | Some index ->
                    lines
                    |> Array.skip (index + 1)
                    |> Array.takeWhile (fun line -> String.IsNullOrWhiteSpace line || line.Length - line.TrimStart().Length > indent)

            /// Follows exact header lines from the document root down to one structural position.
            let blockAt (lines: string array) (headers: string list) = headers |> List.fold blockUnder lines

            /// Checks whether a block holds a line exactly equal to the expected text, indentation included.
            let hasLine (block: string array) (text: string) = block |> Array.contains text

            for exportName in [ "Grace.OpenAPI.yaml"; "Grace.OpenAPI.3.1.2.yaml" ] do
                let lines = File.ReadAllLines(Path.Combine(openApiRoot, exportName))
                let schemas = blockAt lines [ "components:"; "  schemas:" ]

                for path, operationId, requestSchema in published do
                    let post = blockAt lines [ "paths:"; $"  {path}:"; "    post:" ]
                    Assert.That(hasLine post $"      operationId: {operationId}", Is.True, $"{exportName} must publish POST {path} as {operationId}.")

                    let requestBodySchema =
                        blockAt
                            post
                            [
                                "      requestBody:"
                                "        content:"
                                "          application/json:"
                                "            schema:"
                            ]

                    Assert.That(
                        hasLine requestBodySchema $"              $ref: '#/components/schemas/{requestSchema}'",
                        Is.True,
                        $"{exportName} POST {path} request body must be {requestSchema}."
                    )

                    let requestAllOf = blockAt schemas [ $"    {requestSchema}:"; "      allOf:" ]

                    Assert.That(
                        hasLine requestAllOf "        - $ref: '#/components/schemas/BranchHashQueryParameters'",
                        Is.True,
                        $"{exportName} {requestSchema} allOf must include the paired hash locators."
                    )

                let hashAllOf = blockAt schemas [ "    BranchHashQueryParameters:"; "      allOf:" ]

                Assert.That(
                    hasLine hashAllOf "        - $ref: '#/components/schemas/BranchQueryParameters'",
                    Is.True,
                    $"{exportName} BranchHashQueryParameters allOf must include BranchQueryParameters."
                )

                Assert.That(
                    hasLine (blockUnder hashAllOf "          properties:") "            Blake3Hash:",
                    Is.True,
                    $"{exportName} BranchHashQueryParameters must declare Blake3Hash."
                )

                let hashProperties = blockUnder hashAllOf "          properties:"
                Assert.That(hasLine hashProperties "            Sha256Hash:", Is.True, $"{exportName} must support SHA-256 lookup.")

                let queryAllOf = blockAt schemas [ "    BranchQueryParameters:"; "      allOf:" ]
                let queryProperties = blockUnder queryAllOf "          properties:"
                Assert.That(hasLine queryProperties "            ReferenceId:", Is.True, $"{exportName} must keep ReferenceId.")
                Assert.That(hasLine queryProperties "            Sha256Hash:", Is.False, $"{exportName} must omit SHA-256 on ID-only requests.")

            use routeClassification = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(openApiRoot, "RouteClassification.json")))

            let classifiedRoutes =
                routeClassification.RootElement.GetProperty("classifications").EnumerateArray()
                |> Seq.collect (fun entry ->
                    entry.GetProperty("routes").EnumerateArray()
                    |> Seq.map (fun route ->
                        route.GetProperty("method").GetString(), route.GetProperty("path").GetString(), entry.GetProperty("classification").GetString()))
                |> Seq.toArray

            for path, _, _ in published do
                let classifications =
                    classifiedRoutes
                    |> Array.filter (fun (method, routePath, _) -> method = "POST" && routePath = path)

                Assert.That(classifications, Is.Empty, $"{path} is a public contract route, so RouteClassification.json must not classify it.")

            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let payload = Encoding.UTF8.GetBytes($"sdk-hash-lookup-{Guid.NewGuid():N}")

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath $"sdk-hash-lookup-{Guid.NewGuid():N}.txt")
                    (BranchServerTestHelpers.sha256Hex payload)
                    (BranchServerTestHelpers.blake3Hex payload)
                    String.Empty
                    false
                    (int64 payload.Length)

            let root = BranchServerTestHelpers.createRootDirectoryVersion repositoryId fileVersion
            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload fileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]

            // The epic resolves hash lookups only through a visible Reference on the selected branch, so retain the root there.
            let! lookupBranch = BranchServerTestHelpers.createBranchAsync repositoryId branch $"SdkHashLookup{Guid.NewGuid():N}"

            let! lookupSaveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId lookupBranch root.DirectoryVersionId root.Sha256Hash

            let! lookupSaveBody = lookupSaveResponse.Content.ReadAsStringAsync()
            Assert.That(lookupSaveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), lookupSaveBody)

            let shaPrefix = root.Sha256Hash.Substring(0, 16)
            let blake3Prefix = root.Blake3Hash.Substring(0, 16)

            /// Fills the scope and locator fields that every branch hash lookup request carries. It takes the base type because a
            /// Debug build can't statically compile a task that defines a constrained generic helper (FS3511).
            let fill (parameters: Parameters.Branch.BranchHashQueryParameters) (branchIdValue: string) (sha256Hash: string) (blake3Hash: string) =
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- branchIdValue
                parameters.Sha256Hash <- sha256Hash
                parameters.Blake3Hash <- blake3Hash
                parameters.CorrelationId <- generateCorrelationId ()

            /// Writes one progress receipt for a fixture case; callers write it only after that case's assertions pass. Like
            /// AspireTestHost's logProgress, it also writes to standard error, which default dotnet test console output shows
            /// for a passing test.
            let writeReceipt (message: string) =
                let receipt = $"Grace.Server.Tests progress: #395 SDK fixture {message}"
                TestContext.Progress.WriteLine(receipt)
                TestContext.Progress.Flush()
                Console.Error.WriteLine(receipt)
                Console.Error.Flush()

            /// Calls all three SDK lookups with one locator shape and checks the known root, its file, and its size.
            let assertLocatorAsync (name: string) (sha256Hash: string) (blake3Hash: string) =
                task {
                    // The receipt names the selector mode from the locators actually sent.
                    let mode =
                        match String.IsNullOrEmpty sha256Hash, String.IsNullOrEmpty blake3Hash with
                        | false, false -> "paired"
                        | false, true -> "sha256"
                        | _ -> "blake3"

                    let versionParameters = Parameters.Branch.GetBranchVersionParameters()
                    fill versionParameters $"{lookupBranch.BranchId}" sha256Hash blake3Hash

                    match! Grace.SDK.Branch.GetVersion versionParameters with
                    | Ok returnValue ->
                        Assert.That(returnValue.ReturnValue, Does.Contain(root.DirectoryVersionId), $"GetVersion {name}")
                        writeReceipt $"GetVersion {mode} passed: SDK Ok; known root DirectoryVersionId returned."
                    | Error error -> Assert.Fail($"GetVersion {name} failed: {error.Error}")

                    let contentsParameters = Parameters.Branch.ListContentsParameters()
                    fill contentsParameters $"{lookupBranch.BranchId}" sha256Hash blake3Hash

                    match! Grace.SDK.Branch.ListContents contentsParameters with
                    | Ok returnValue ->
                        let directoryVersions = returnValue.ReturnValue |> Seq.toArray
                        Assert.That(directoryVersions, Is.Not.Empty, $"ListContents {name}")

                        let rootDirectoryVersion =
                            directoryVersions
                            |> Array.tryFind (fun dto -> dto.DirectoryVersion.DirectoryVersionId = root.DirectoryVersionId)

                        Assert.That(rootDirectoryVersion.IsSome, Is.True, $"ListContents {name} must include the known root.")

                        Assert.That(
                            rootDirectoryVersion.Value.DirectoryVersion.Files
                            |> Seq.exists (fun file -> file.RelativePath = fileVersion.RelativePath),
                            Is.True,
                            $"ListContents {name} must include the known file."
                        )

                        writeReceipt
                            $"ListContents {mode} passed: SDK Ok; {directoryVersions.Length} DirectoryVersionDto(s), known root and known file path present."
                    | Error error -> Assert.Fail($"ListContents {name} failed: {error.Error}")

                    let sizeParameters = Parameters.Branch.ListContentsParameters()
                    fill sizeParameters $"{lookupBranch.BranchId}" sha256Hash blake3Hash

                    match! Grace.SDK.Branch.GetRecursiveSize sizeParameters with
                    | Ok returnValue ->
                        Assert.That(returnValue.ReturnValue, Is.EqualTo(fileVersion.Size), $"GetRecursiveSize {name}")
                        writeReceipt $"GetRecursiveSize {mode} passed: SDK Ok; byte count {returnValue.ReturnValue} equals the known file size."
                    | Error error -> Assert.Fail($"GetRecursiveSize {name} failed: {error.Error}")
                }

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()
                        do! assertLocatorAsync "SHA-256 only" shaPrefix String.Empty
                        do! assertLocatorAsync "BLAKE3 only" String.Empty blake3Prefix
                        do! assertLocatorAsync "both" shaPrefix blake3Prefix

                        let rejectedParameters = Parameters.Branch.GetBranchVersionParameters()
                        fill rejectedParameters String.Empty shaPrefix blake3Prefix

                        match! Grace.SDK.Branch.GetVersion rejectedParameters with
                        | Ok _ -> Assert.Fail("GetVersion without BranchId or BranchName must be rejected.")
                        | Error error ->
                            // A ValidateIds 400 carries the server's GraceError as the response body. The SDK returns that error
                            // and records the status.
                            let statusCode =
                                match error.Properties.TryGetValue "StatusCode" with
                                | true, value -> $"{value}"
                                | _ -> String.Empty

                            Assert.That(statusCode, Is.EqualTo($"{HttpStatusCode.BadRequest}"), error.Error)
                            Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.EitherBranchIdOrBranchNameRequired))

                            writeReceipt
                                $"GetVersion branch-required rejection passed: SDK Error with recorded status {statusCode}; its message equals EitherBranchIdOrBranchNameRequired."

                        writeReceipt
                            "fixture matrix completed: GetVersion, ListContents, and GetRecursiveSize passed for sha256, blake3, and paired, and the branch-required rejection passed."
                    })
        }

    /// Verifies the hash read queries reject inconsistent SHA and BLAKE3 root evidence scenario.
    [<Test>]
    member _.HashReadQueriesRejectInconsistentShaAndBlake3RootEvidence() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId

            /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
            let firstChild, firstRoot, secondChild, secondRoot, _sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"read-mixed-hash-mismatch/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ firstChild; firstRoot; secondChild; secondRoot ]

            let! listContentsResponse =
                BranchServerTestHelpers.listContentsByShaAndBlake3HashResponseAsync repositoryId parentBranch firstRoot.Sha256Hash secondRoot.Blake3Hash

            let! listContentsBody = listContentsResponse.Content.ReadAsStringAsync()
            Assert.That(listContentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listContentsBody)

            let listContents = (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> listContentsBody).ReturnValue

            Assert.That(listContents, Is.Empty)

            let! recursiveSizeResponse =
                BranchServerTestHelpers.getRecursiveSizeByShaAndBlake3HashResponseAsync repositoryId parentBranch firstRoot.Sha256Hash secondRoot.Blake3Hash

            let! recursiveSizeBody = recursiveSizeResponse.Content.ReadAsStringAsync()
            Assert.That(recursiveSizeResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), recursiveSizeBody)

            let recursiveSize = (deserialize<GraceReturnValue<int64>> recursiveSizeBody).ReturnValue

            Assert.That(recursiveSize, Is.EqualTo(Constants.InitialDirectorySize))

            let! getVersionResponse =
                BranchServerTestHelpers.getVersionByShaAndBlake3HashResponseAsync repositoryId parentBranch firstRoot.Sha256Hash secondRoot.Blake3Hash

            let! getVersionBody = getVersionResponse.Content.ReadAsStringAsync()
            Assert.That(getVersionResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), getVersionBody)

            let directoryIds = (deserialize<GraceReturnValue<Guid array>> getVersionBody).ReturnValue

            Assert.That(directoryIds, Is.Empty)
        }

    /// Verifies the hash read queries use SHA to disambiguate shared BLAKE3 root prefix scenario.
    [<Test>]
    member _.HashReadQueriesUseShaToDisambiguateSharedBlake3RootPrefix() =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "ReadPairedHash"
            let! repositoryBranches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let parentBranch = repositoryBranches |> Array.exactlyOne
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"ReadPairedHash{Guid.NewGuid():N}"

            /// Defines first child behavior for the surrounding tests used by the server integration branch scenario.
            let firstChild, firstRoot, secondChild, secondRoot, sharedPrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId $"read-paired-hash/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ firstChild; firstRoot; secondChild; secondRoot ]

            Assert.That(firstRoot.Sha256Hash, Is.Not.EqualTo(secondRoot.Sha256Hash))

            // Both roots are saved on the same branch, so both are visible and both match the shared BLAKE3 prefix.
            let! firstSaveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch firstRoot.DirectoryVersionId firstRoot.Sha256Hash
            do! BranchServerTestHelpers.assertOk firstSaveResponse

            let! secondSaveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch secondRoot.DirectoryVersionId secondRoot.Sha256Hash
            do! BranchServerTestHelpers.assertOk secondSaveResponse

            /// Asserts that the SHA-256 selector, with the shared BLAKE3 prefix, reads the selected root and not the other one.
            let assertShaSelects (selected: Grace.Types.Common.DirectoryVersion) (other: Grace.Types.Common.DirectoryVersion) =
                task {
                    let! listContentsResponse =
                        BranchServerTestHelpers.listContentsByShaAndBlake3HashResponseAsync repositoryId branch selected.Sha256Hash (Blake3Hash sharedPrefix)

                    let! listContentsBody = listContentsResponse.Content.ReadAsStringAsync()
                    Assert.That(listContentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listContentsBody)

                    let listedIds =
                        (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> listContentsBody).ReturnValue
                        |> Array.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.DirectoryVersionId)

                    Assert.That(listedIds, Does.Contain(selected.DirectoryVersionId), listContentsBody)
                    Assert.That(listedIds, Does.Not.Contain(other.DirectoryVersionId), listContentsBody)

                    let! getVersionResponse =
                        BranchServerTestHelpers.getVersionByShaAndBlake3HashResponseAsync repositoryId branch selected.Sha256Hash (Blake3Hash sharedPrefix)

                    let! getVersionBody = getVersionResponse.Content.ReadAsStringAsync()
                    Assert.That(getVersionResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), getVersionBody)

                    let directoryIds = (deserialize<GraceReturnValue<Guid array>> getVersionBody).ReturnValue

                    Assert.That(directoryIds, Does.Contain(selected.DirectoryVersionId), getVersionBody)
                    Assert.That(directoryIds, Does.Not.Contain(other.DirectoryVersionId), getVersionBody)
                }

            do! assertShaSelects firstRoot secondRoot
            do! assertShaSelects secondRoot firstRoot
        }

    /// Verifies the save with child directory version ID and SHA prefix does not create root reference scenario.
    [<Test>]
    member _.SaveWithChildDirectoryVersionIdAndShaPrefixDoesNotCreateRootReference() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"ChildIdPrefix{Guid.NewGuid():N}"
            /// Defines child behavior for the surrounding tests used by the server integration branch scenario.
            let child, root = BranchServerTestHelpers.createDotRootWithChildDirectoryVersions repositoryId $"child-id-prefix/{Guid.NewGuid():N}"

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let childShaPrefix = (string child.Sha256Hash).Substring(0, 8)
            let! response = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch child.DirectoryVersionId (Sha256Hash childShaPrefix)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That(responseBody, Does.Contain("Reference root DirectoryVersion must use the repository root path."))
        }

    /// Verifies the annotate route and SDK return envelope for server known reference scenario.
    [<Test; NonParallelizable>]
    member _.AnnotateRouteAndSdkReturnEnvelopeForServerKnownReference() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch, fileVersion, targetReferenceId = BranchServerTestHelpers.createAnnotatableReferenceAsync repositoryId parentBranch
            let parameters = BranchServerTestHelpers.annotateParameters repositoryId branch fileVersion
            parameters.TargetReferenceId <- targetReferenceId

            let! response = Client.PostAsync("/branch/annotate", createJsonContent parameters)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody)

            let returnValue = deserialize<GraceReturnValue<BranchAnnotationDto>> responseBody
            Assert.That(returnValue.ReturnValue.TargetReferenceId, Is.EqualTo(parameters.TargetReferenceId))
            Assert.That(returnValue.ReturnValue.Path, Is.EqualTo(fileVersion.RelativePath))
            Assert.That(returnValue.ReturnValue.IncludeLineText, Is.True)
            Assert.That(returnValue.ReturnValue.Lines, Is.Not.Empty)
            Assert.That(returnValue.Properties["Path"].ToString(), Is.EqualTo("/branch/annotate"))

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()
                        parameters.CorrelationId <- generateCorrelationId ()
                        let! sdkResult = Grace.SDK.Branch.Annotate parameters

                        match sdkResult with
                        | Ok sdkReturnValue ->
                            Assert.That(sdkReturnValue.ReturnValue.TargetReferenceId, Is.EqualTo(parameters.TargetReferenceId))
                            Assert.That(sdkReturnValue.ReturnValue.Path, Is.EqualTo(fileVersion.RelativePath))
                        | Error error -> Assert.Fail($"Expected SDK Branch.Annotate success, got {error.Error}.")
                    })
        }

    /// Verifies the authenticated missing-cursor route matches exact roots, baselines unknown roots, and projects generic failures.
    [<Test; NonParallelizable>]
    member _.ResolveReferenceEventBoundaryRoutePreservesLocalRootWithoutMaterialization() =
        task {
            let repositoryId = repositoryIds[0]
            let parentBranchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId parentBranchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"ResolveBoundary{Guid.NewGuid():N}"
            let eligibleRoot = BranchServerTestHelpers.createSlashRootDirectoryVersion repositoryId
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ eligibleRoot ]
            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch eligibleRoot.DirectoryVersionId eligibleRoot.Sha256Hash
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            // The Save is the branch's newest Reference, so every boundary below carries its creation cursor.
            let saveCursor = Grace.Server.Branch.referenceEventCursor savedBranch.LatestSave.CreatedAt

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()

                        let parameters = Parameters.Branch.ResolveReferenceEventBoundaryParameters()
                        parameters.OwnerId <- ownerId
                        parameters.OrganizationId <- organizationId
                        parameters.RepositoryId <- repositoryId
                        parameters.BranchId <- $"{branch.BranchId}"
                        parameters.DirectoryVersionId <- eligibleRoot.DirectoryVersionId
                        parameters.Sha256Hash <- eligibleRoot.Sha256Hash
                        parameters.Blake3Hash <- eligibleRoot.Blake3Hash
                        parameters.CorrelationId <- generateCorrelationId ()

                        let! exactResult = Grace.SDK.Branch.ResolveReferenceEventBoundary parameters

                        let exactBoundary =
                            match exactResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected exact missing-cursor boundary success, got {error.Error}.")
                                Unchecked.defaultof<Reference.ReferenceMaterializationBoundaryDto>

                        Assert.That(exactBoundary.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
                        Assert.That(exactBoundary.BranchId, Is.EqualTo(branch.BranchId))
                        Assert.That(exactBoundary.DirectoryId, Is.EqualTo(eligibleRoot.DirectoryVersionId))
                        Assert.That(exactBoundary.Sha256Hash, Is.EqualTo(eligibleRoot.Sha256Hash))
                        Assert.That(exactBoundary.Blake3Hash, Is.EqualTo(eligibleRoot.Blake3Hash))
                        Assert.That(exactBoundary.EventCursor, Is.EqualTo(saveCursor))

                        parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
                        parameters.Sha256Hash <- branch.BasedOn.Sha256Hash
                        parameters.Blake3Hash <- branch.BasedOn.Blake3Hash
                        parameters.CorrelationId <- generateCorrelationId ()

                        let! parentBaseResult = Grace.SDK.Branch.ResolveReferenceEventBoundary parameters

                        let parentBaseBoundary =
                            match parentBaseResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected parent-base conservative boundary success, got {error.Error}.")
                                Unchecked.defaultof<Reference.ReferenceMaterializationBoundaryDto>

                        Assert.That(parentBaseBoundary.EventCursor, Is.EqualTo(saveCursor))

                        let replayParameters = Parameters.Branch.ReplayReferenceEventsParameters()
                        replayParameters.OwnerId <- ownerId
                        replayParameters.OrganizationId <- organizationId
                        replayParameters.RepositoryId <- repositoryId
                        replayParameters.BranchId <- $"{branch.BranchId}"
                        replayParameters.CursorRepositoryId <- repositoryId
                        replayParameters.CursorBranchId <- $"{branch.BranchId}"
                        replayParameters.EventCursor <- parentBaseBoundary.EventCursor
                        replayParameters.CorrelationId <- generateCorrelationId ()

                        let! parentBaseReplayResult = Grace.SDK.Branch.ReplayReferenceEvents replayParameters

                        match parentBaseReplayResult with
                        | Ok returnValue ->
                            Assert.That(returnValue.ReturnValue.Events, Is.Empty)
                            Assert.That(returnValue.ReturnValue.ScannedThroughCursor, Is.EqualTo(saveCursor))
                        | Error error -> Assert.Fail($"Expected parent-base replay closure success, got {error.Error}.")

                        parameters.DirectoryVersionId <- Guid.NewGuid()
                        parameters.Sha256Hash <- Sha256Hash "unmatched-local-sha"
                        parameters.Blake3Hash <- Blake3Hash "unmatched-local-blake3"
                        parameters.CorrelationId <- generateCorrelationId ()

                        let! baselineResult = Grace.SDK.Branch.ResolveReferenceEventBoundary parameters

                        let unmatchedBoundary =
                            match baselineResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected conservative missing-cursor baseline success, got {error.Error}.")
                                Unchecked.defaultof<Reference.ReferenceMaterializationBoundaryDto>

                        Assert.That(unmatchedBoundary.DirectoryId, Is.EqualTo(parameters.DirectoryVersionId))
                        Assert.That(unmatchedBoundary.Sha256Hash, Is.EqualTo(parameters.Sha256Hash))
                        Assert.That(unmatchedBoundary.Blake3Hash, Is.EqualTo(parameters.Blake3Hash))
                        Assert.That(unmatchedBoundary.EventCursor, Is.EqualTo(saveCursor))

                        let futureRoot = BranchServerTestHelpers.createSlashRootDirectoryVersion repositoryId
                        do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ futureRoot ]

                        let! futureSave =
                            BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch futureRoot.DirectoryVersionId futureRoot.Sha256Hash

                        let! futureSaveBody = futureSave.Content.ReadAsStringAsync()
                        Assert.That(futureSave.StatusCode, Is.EqualTo(HttpStatusCode.OK), futureSaveBody)

                        replayParameters.EventCursor <- unmatchedBoundary.EventCursor
                        replayParameters.CorrelationId <- generateCorrelationId ()
                        let! unmatchedReplayResult = Grace.SDK.Branch.ReplayReferenceEvents replayParameters

                        match unmatchedReplayResult with
                        | Ok returnValue ->
                            Assert.That(returnValue.ReturnValue.Events, Has.Length.EqualTo(1))

                            Assert.That(returnValue.ReturnValue.Events[0].Reference.DirectoryId, Is.EqualTo(futureRoot.DirectoryVersionId))

                            Assert.That(returnValue.ReturnValue.Events[0].EventCursor, Is.Not.EqualTo(saveCursor))
                            Assert.That(returnValue.ReturnValue.ScannedThroughCursor, Is.EqualTo(returnValue.ReturnValue.Events[0].EventCursor))
                        | Error error -> Assert.Fail($"Expected unmatched-boundary future replay success, got {error.Error}.")

                        parameters.DirectoryVersionId <- DirectoryVersionId.Empty
                        parameters.CorrelationId <- generateCorrelationId ()
                        let! invalidResponse = Client.PostAsync("/branch/resolveReferenceEventBoundary", createJsonContent parameters)
                        let! invalidBody = invalidResponse.Content.ReadAsStringAsync()
                        Assert.That(invalidResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), invalidBody)
                        Assert.That(invalidBody, Does.Contain("cannot establish a Watch event boundary for this branch"))
                        Assert.That(invalidBody, Does.Not.Contain("System."))
                    })
        }

    /// Start on the hosted Repository's main Branch, then create siblings from a Branch that cannot accept Promotions.
    [<Test; NonParallelizable>]
    member _.BranchCreateChoosesAndReportsTheStoredParent() =
        BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
            task {
                let repositoryId = repositoryIds[0]
                let! main = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
                Assert.That(main.PromotionEnabled, Is.True)

                let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)
                let configuration = Current()
                configuration.OwnerId <- main.OwnerId
                configuration.OrganizationId <- main.OrganizationId
                configuration.RepositoryId <- main.RepositoryId
                configuration.BranchId <- main.BranchId
                configuration.BranchName <- main.BranchName
                saveConfigFile (Path.Combine(configuration.ConfigurationDirectory, Constants.GraceConfigFileName)) configuration

                /// Read back the exact new Branch by ID so a successful exit and a message alone cannot pass.
                let create options label =
                    task {
                        let id = Guid.NewGuid()
                        let name = "Topic" + id.ToString("N").Substring(0, 12)

                        let args =
                            [|
                                "branch"
                                "create"
                                "-b"
                                name
                                "--branch-id"
                                string id
                                "--output"
                                "Normal"
                            |]

                        let code, output = BranchServerTestHelpers.runGraceCommandWithCapturedStdout (Array.append args options)
                        Assert.That(code, Is.Zero, output)
                        Assert.That(output, Does.Contain(label: string), output)
                        let! created = BranchServerTestHelpers.waitForBranchAsync repositoryId (string id)
                        Assert.That(created.BranchName, Is.EqualTo name)
                        Assert.That(created.ParentBranchId, Is.EqualTo main.BranchId)
                        resetConfiguration ()
                        return created
                    }

                let! topic = create [||] main.BranchName
                Assert.That(topic.PromotionEnabled, Is.False)
                Assert.That(Current().BranchId, Is.EqualTo topic.BranchId)

                for options, label in
                    [
                        [||], main.BranchName
                        [| "--parent-branch-name"; main.BranchName |], main.BranchName
                        [| "--parent-branch-id"; string main.BranchId |], string main.BranchId
                    ] do
                    let! _ = create (Array.append [| "--do-not-switch" |] options) label
                    Assert.That(Current().BranchId, Is.EqualTo topic.BranchId)
            })

    /// Only the automatic Rebase is exempt. A Save or explicit Rebase counts even on the same empty root.
    [<TestCase(false, TestName = "RepositoryIsEmptyUntilChildBranchSave")>]
    [<TestCase(true, TestName = "ExplicitRebaseBlocksInitEvenAfterLogicalDeletion")>]
    member _.RepositoryIsEmptyUntilAnotherReference(explicitRebase: bool) =
        task {
            let! repo = BranchServerTestHelpers.createRepositoryAsync "Init"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repo testUserId "RepositoryAdmin"

            /// Read through the same route that guards repository init.
            let assertEmpty (expected: bool) =
                task {
                    let request = Parameters.Repository.IsEmptyParameters()
                    request.OwnerId <- ownerId
                    request.OrganizationId <- organizationId
                    request.RepositoryId <- repo
                    request.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync("/repository/isEmpty", createJsonContent request)
                    do! BranchServerTestHelpers.assertOk response
                    let! result = deserializeContent<GraceReturnValue<bool>> response
                    Assert.That(result.ReturnValue, Is.EqualTo(expected))
                }

            do! assertEmpty true
            let! branches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync Client repo
            let parent = Array.exactlyOne branches
            let! child = BranchServerTestHelpers.createBranchAsync repo parent $"Init{Guid.NewGuid():N}"
            do! assertEmpty true

            if explicitRebase then
                let rebase = Parameters.Branch.RebaseParameters()
                rebase.OwnerId <- ownerId
                rebase.OrganizationId <- organizationId
                rebase.RepositoryId <- repo
                rebase.BranchId <- string child.BranchId
                rebase.ReferenceId <- Guid.NewGuid()
                rebase.BasedOn <- parent.LatestPromotion.ReferenceId
                rebase.CorrelationId <- generateCorrelationId ()
                use! rebased = Client.PostAsync("/branch/rebase", createJsonContent rebase)
                do! BranchServerTestHelpers.assertOk rebased
                do! assertEmpty false

                let delete = Parameters.Branch.DeleteBranchParameters()
                delete.OwnerId <- ownerId
                delete.OrganizationId <- organizationId
                delete.RepositoryId <- repo
                delete.BranchId <- rebase.BranchId
                delete.DeleteReason <- "Check init while the Rebase is still stored"
                delete.CorrelationId <- generateCorrelationId ()
                use! deleted = Client.PostAsync("/branch/delete", createJsonContent delete)
                do! BranchServerTestHelpers.assertOk deleted
                let! stored = BranchServerTestHelpers.waitForReferenceDeletedAsync repo child.BranchId rebase.ReferenceId
                Assert.That(stored.ReferenceId, Is.EqualTo(rebase.ReferenceId))
                Assert.That(stored.DeletedAt.IsSome, Is.True)
            else
                use! saved = BranchServerTestHelpers.saveReferenceResponseAsync repo child parent.LatestPromotion.DirectoryId parent.LatestPromotion.Sha256Hash
                do! BranchServerTestHelpers.assertOk saved

            do! assertEmpty false
        }

    /// Init with or without the configured Repository name saves the working file and records status only after publication.
    [<Test; NonParallelizable>]
    member _.ProductionRepositoryInitializationCommitsExactStateOnlyAfterPublication() =
        task {
            let runInitialization outputMode shouldFailBeforeSave useRepositoryName =
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()
                        let! publicCliToken = BranchServerTestHelpers.createPublicCliTokenAsync ()
                        let previousGraceToken = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken)
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, publicCliToken)

                        try
                            let initialConfiguration = Current()
                            initialConfiguration.OwnerId <- Guid.Parse(ownerId)
                            initialConfiguration.OrganizationId <- Guid.Parse(organizationId)
                            initialConfiguration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                            let configPath = Path.Combine(initialConfiguration.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

                            saveConfigFile configPath initialConfiguration
                            let nestedParentPath = RelativePath $"create-{Guid.NewGuid():N}"
                            let nestedDirectoryPath = RelativePath $"{nestedParentPath}/deeper"
                            let nestedFilePath = Path.Combine(initialConfiguration.RootDirectory, string nestedDirectoryPath, "existing.txt")

                            Directory.CreateDirectory(Path.GetDirectoryName(nestedFilePath)) |> ignore

                            let payload = Encoding.UTF8.GetBytes($"nested repository initialization {Guid.NewGuid():N}")
                            File.WriteAllBytes(nestedFilePath, payload)
                            let newRepositoryId = Guid.NewGuid()
                            let newRepositoryName = $"ExistingCode{Guid.NewGuid():N}"

                            let createExitCode =
                                Grace.CLI.Tests.TestUserDirectory.runMain
                                    [|
                                        "repository"
                                        "create"
                                        "--repository-name"
                                        newRepositoryName
                                        "--repository-id"
                                        string newRepositoryId
                                        "--owner-id"
                                        ownerId
                                        "--organization-id"
                                        organizationId
                                        "--output"
                                        "Json"
                                    |]

                            Assert.That(createExitCode, Is.EqualTo(0))
                            resetConfiguration ()
                            let repositoryConfiguration = Current()
                            Assert.That(repositoryConfiguration.RepositoryId, Is.EqualTo(newRepositoryId))
                            Assert.That(File.Exists(repositoryConfiguration.GraceStatusFile), Is.False)

                            let! referencesBeforeInitialization =
                                BranchServerTestHelpers.getBranchReferencesAsync (string newRepositoryId) (string repositoryConfiguration.BranchId)

                            if shouldFailBeforeSave then
                                Grace.CLI.Command.Repository.setBeforeRepositoryInitializationSaveForTests (fun () ->
                                    invalidOp "forced repository initialization publication failure")

                            let initArgs =
                                if useRepositoryName then
                                    [|
                                        "repository"
                                        "init"
                                        "--repository-name"
                                        newRepositoryName
                                        "--output"
                                        outputMode
                                    |]
                                else
                                    [| "repository"; "init"; "--output"; outputMode |]

                            /// Repeat the same command after a failed or successful Save.
                            let runInit () = BranchServerTestHelpers.runGraceCommandWithCapturedStdout initArgs

                            let initExitCode, initOutput = runInit ()
                            Grace.CLI.Command.Repository.resetBeforeRepositoryInitializationSaveForTests ()

                            if outputMode = "Json" then
                                use initJson = System.Text.Json.JsonDocument.Parse(initOutput)

                                Assert.That(initJson.RootElement.GetProperty("CorrelationId").GetString(), Is.Not.Empty, initOutput)

                                if shouldFailBeforeSave then
                                    Assert.That(
                                        initJson.RootElement.GetProperty("Error").GetString(),
                                        Does.Contain("forced repository initialization publication failure")
                                    )
                                else
                                    let initReturnValue = initJson.RootElement.GetProperty("ReturnValue")
                                    Assert.That(initReturnValue.GetProperty("Message").GetString(), Is.EqualTo("Initialized repository."))

                                    Assert.That(initReturnValue.GetProperty("DirectoryCount").GetInt32(), Is.EqualTo(3))
                            elif outputMode <> "Normal" then
                                Assert.That(initOutput, Is.Empty, $"{outputMode} output must not leak human progress or result text.")

                            if shouldFailBeforeSave then
                                Assert.That(initExitCode, Is.EqualTo(-1))

                                let! statusAfterFailure = Grace.CLI.LocalStateDb.readStatusMeta repositoryConfiguration.GraceStatusFile
                                Assert.That(statusAfterFailure.RootDirectoryId, Is.EqualTo(DirectoryVersionId.Empty))

                                let! boundaryAfterFailure =
                                    Grace.CLI.LocalStateDb.readRemoteReferenceBoundary
                                        repositoryConfiguration.GraceStatusFile
                                        repositoryConfiguration.RepositoryId
                                        repositoryConfiguration.BranchId

                                Assert.That(boundaryAfterFailure, Is.EqualTo(None))

                                let! referencesAfterFailure =
                                    BranchServerTestHelpers.getBranchReferencesAsync (string newRepositoryId) (string repositoryConfiguration.BranchId)

                                Assert.That(referencesAfterFailure.Length, Is.EqualTo(referencesBeforeInitialization.Length))

                                let retryExitCode, retryOutput = runInit ()
                                Assert.That(retryExitCode, Is.EqualTo(0), retryOutput)

                                let! afterRetry =
                                    BranchServerTestHelpers.getBranchReferencesAsync (string newRepositoryId) (string repositoryConfiguration.BranchId)

                                Assert.That(afterRetry.Length, Is.EqualTo(referencesBeforeInitialization.Length + 1))

                                let repeatExitCode, repeatOutput = runInit ()
                                Assert.That(repeatExitCode, Is.EqualTo(-1), repeatOutput)
                                use refusal = System.Text.Json.JsonDocument.Parse(repeatOutput)
                                let expected = RepositoryError.getErrorMessage RepositoryError.RepositoryIsAlreadyInitialized

                                Assert.That(refusal.RootElement.GetProperty("Error").GetString(), Does.Contain(expected))

                                let! afterRefusal =
                                    BranchServerTestHelpers.getBranchReferencesAsync (string newRepositoryId) (string repositoryConfiguration.BranchId)

                                Assert.That(afterRefusal.Length, Is.EqualTo(afterRetry.Length))
                            else
                                Assert.That(initExitCode, Is.EqualTo(0))
                                let! initializedStatus = Grace.CLI.Services.readGraceStatusFile ()
                                Assert.That(initializedStatus.RootDirectoryId, Is.Not.EqualTo(DirectoryVersionId.Empty))
                                Assert.That(initializedStatus.Index.Count, Is.EqualTo(3))

                                let initializedPaths =
                                    initializedStatus.Index.Values
                                    |> Seq.map (fun directory -> directory.RelativePath)
                                    |> Set.ofSeq

                                Assert.That(initializedPaths, Does.Contain(Constants.RootDirectoryPath))
                                Assert.That(initializedPaths, Does.Contain(nestedParentPath))
                                Assert.That(initializedPaths, Does.Contain(nestedDirectoryPath))

                                let! initializedBoundary =
                                    Grace.CLI.LocalStateDb.readRemoteReferenceBoundary
                                        repositoryConfiguration.GraceStatusFile
                                        repositoryConfiguration.RepositoryId
                                        repositoryConfiguration.BranchId

                                Assert.That(initializedBoundary.IsSome, Is.True)
                                Assert.That(initializedBoundary.Value.DirectoryId, Is.EqualTo(initializedStatus.RootDirectoryId))
                                Assert.That(initializedBoundary.Value.Sha256Hash, Is.EqualTo(initializedStatus.RootDirectorySha256Hash))
                                Assert.That(initializedBoundary.Value.Blake3Hash, Is.EqualTo(initializedStatus.RootDirectoryBlake3Hash))
                                Assert.That(initializedBoundary.Value.EventCursor, Is.Not.Empty)
                                let! branch = BranchServerTestHelpers.getBranchAsync (string newRepositoryId) (string repositoryConfiguration.BranchId)
                                Assert.That(branch.LatestSave.ReferenceType, Is.EqualTo(ReferenceType.Save))
                                Assert.That(branch.LatestSave.DirectoryId, Is.EqualTo(initializedStatus.RootDirectoryId))

                                let! closureResponse =
                                    BranchServerTestHelpers.listContentsByShaAndBlake3HashResponseAsync
                                        (string newRepositoryId)
                                        branch
                                        initializedStatus.RootDirectorySha256Hash
                                        initializedStatus.RootDirectoryBlake3Hash

                                let! closureBody = closureResponse.Content.ReadAsStringAsync()
                                Assert.That(closureResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), closureBody)

                                let closure = (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> closureBody).ReturnValue

                                let localIds = initializedStatus.Index.Keys |> Seq.map string |> Set.ofSeq

                                let serverIds =
                                    closure
                                    |> Seq.map (fun directory -> string directory.DirectoryVersion.DirectoryVersionId)
                                    |> Set.ofSeq

                                Assert.That((serverIds = localIds), Is.True)

                                let expectedPath = RelativePath $"{nestedDirectoryPath}/existing.txt"
                                let expectedHash = BranchServerTestHelpers.sha256Hex payload

                                let localFile =
                                    initializedStatus.Index.Values
                                    |> Seq.collect (fun d -> d.Files)
                                    |> Seq.exactlyOne

                                let savedFile = closure |> Seq.collect (fun d -> d.DirectoryVersion.Files) |> Seq.exactlyOne

                                Assert.That(localFile.RelativePath, Is.EqualTo(expectedPath))
                                Assert.That(localFile.Sha256Hash, Is.EqualTo(expectedHash))
                                Assert.That(savedFile.RelativePath, Is.EqualTo(expectedPath))
                                Assert.That(savedFile.Sha256Hash, Is.EqualTo(expectedHash))

                                // Issue 394: init and maintenance root summaries report the root BLAKE3 hash by default and both full hashes in JSON.
                                let rootBlake3Hash = string initializedStatus.RootDirectoryBlake3Hash
                                let rootSha256Hash = string initializedStatus.RootDirectorySha256Hash
                                Assert.That(rootBlake3Hash.Length, Is.EqualTo(64))
                                Assert.That(rootSha256Hash.Length, Is.EqualTo(64))

                                let rootHashLine (output: string) =
                                    System.Text.RegularExpressions.Regex.Replace(output, @"\x1b\[[0-9;?]*[A-Za-z]", String.Empty).Split('\n')
                                    |> Array.map (fun line -> line.Trim())
                                    |> Array.filter (fun line -> line.Contains("Root BLAKE3 version hash:", StringComparison.Ordinal))

                                if outputMode = "Json" then
                                    use initJson = System.Text.Json.JsonDocument.Parse(initOutput)
                                    let initReturnValue = initJson.RootElement.GetProperty("ReturnValue")

                                    Assert.That(initReturnValue.GetProperty("RootBlake3Hash").GetString(), Is.EqualTo(rootBlake3Hash), initOutput)

                                    Assert.That(initReturnValue.GetProperty("RootSha256Hash").GetString(), Is.EqualTo(rootSha256Hash), initOutput)
                                elif outputMode = "Normal" then
                                    Assert.That(
                                        rootHashLine initOutput,
                                        Is.EqualTo([| $"Root BLAKE3 version hash: {rootBlake3Hash.Substring(0, 8)}" |]),
                                        initOutput
                                    )

                                    Assert.That(initOutput, Does.Not.Contain("SHA-256"), initOutput)

                                    let updateIndexExitCode, updateIndexOutput =
                                        BranchServerTestHelpers.runGraceCommandWithCapturedStdout [| "maintenance"; "update-index" |]

                                    Assert.That(updateIndexExitCode, Is.EqualTo(0), updateIndexOutput)

                                    Assert.That(
                                        rootHashLine updateIndexOutput,
                                        Is.EqualTo([| $"Root BLAKE3 version hash: {rootBlake3Hash.Substring(0, 8)}" |]),
                                        updateIndexOutput
                                    )

                                    Assert.That(updateIndexOutput, Does.Not.Contain("SHA-256"), updateIndexOutput)
                        finally
                            Grace.CLI.Command.Repository.resetBeforeRepositoryInitializationSaveForTests ()
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, previousGraceToken)
                    })

            do! runInitialization "Json" false false
            do! runInitialization "Json" true false
            do! runInitialization "Minimal" false false
            do! runInitialization "Silent" false false
            do! runInitialization "Normal" false false
            do! runInitialization "Normal" false true
        }

    /// Issue 1142: in a new repository with no saves and no local status, `grace branch save` is the first save and its files are visible in the branch.
    [<Test; NonParallelizable>]
    member _.ProductionFirstBranchSaveInNewRepositorySucceedsWithoutRepositoryInit() =
        task {
            let runFirstSave outputMode =
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()
                        let! publicCliToken = BranchServerTestHelpers.createPublicCliTokenAsync ()
                        let previousGraceToken = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken)
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, publicCliToken)

                        try
                            let initialConfiguration = Current()
                            initialConfiguration.OwnerId <- Guid.Parse(ownerId)
                            initialConfiguration.OrganizationId <- Guid.Parse(organizationId)
                            initialConfiguration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                            let configPath = Path.Combine(initialConfiguration.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

                            saveConfigFile configPath initialConfiguration
                            let newRepositoryId = Guid.NewGuid()

                            let createExitCode =
                                Grace.CLI.Tests.TestUserDirectory.runMain
                                    [|
                                        "repository"
                                        "create"
                                        "--repository-name"
                                        $"FirstSave{Guid.NewGuid():N}"
                                        "--repository-id"
                                        string newRepositoryId
                                        "--owner-id"
                                        ownerId
                                        "--organization-id"
                                        organizationId
                                        "--output"
                                        "Json"
                                    |]

                            Assert.That(createExitCode, Is.EqualTo(0))
                            resetConfiguration ()
                            let repositoryConfiguration = Current()
                            Assert.That(repositoryConfiguration.RepositoryId, Is.EqualTo(newRepositoryId))
                            Assert.That(File.Exists(repositoryConfiguration.GraceStatusFile), Is.False, "A new repository has no local status yet.")

                            let enableSaveExitCode, enableSaveOutput =
                                BranchServerTestHelpers.runGraceCommandWithCapturedStdout
                                    [| "branch"; "enable-save"; "--enabled"; "true"; "--output"; "Json" |]

                            Assert.That(enableSaveExitCode, Is.EqualTo(0), enableSaveOutput)

                            let rootFilePath = Path.Combine(repositoryConfiguration.RootDirectory, "first.txt")
                            let nestedRelativePath = RelativePath "docs/nested/second.txt"
                            let nestedFilePath = Path.Combine(repositoryConfiguration.RootDirectory, "docs", "nested", "second.txt")

                            Directory.CreateDirectory(Path.GetDirectoryName(nestedFilePath)) |> ignore

                            File.WriteAllText(rootFilePath, "first save")
                            File.WriteAllText(nestedFilePath, "nested first save")

                            let saveExitCode, saveOutput =
                                BranchServerTestHelpers.runGraceCommandWithCapturedStdout
                                    [| "branch"; "save"; "--message"; "first save"; "--output"; outputMode |]

                            Assert.That(saveExitCode, Is.EqualTo(0), saveOutput)
                            Assert.That(saveOutput, Does.Not.Contain(DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidRepositoryId))

                            let! savedStatus = Grace.CLI.Services.readGraceStatusFile ()
                            Assert.That(savedStatus.RootDirectoryId, Is.Not.EqualTo(DirectoryVersionId.Empty))

                            let! branch = BranchServerTestHelpers.getBranchAsync (string newRepositoryId) (string repositoryConfiguration.BranchId)
                            Assert.That(branch.SaveEnabled, Is.True)
                            Assert.That(branch.LatestSave.ReferenceType, Is.EqualTo(ReferenceType.Save))
                            Assert.That(branch.LatestSave.DirectoryId, Is.EqualTo(savedStatus.RootDirectoryId))

                            let! contentsResponse =
                                BranchServerTestHelpers.listContentsByShaAndBlake3HashResponseAsync
                                    (string newRepositoryId)
                                    branch
                                    savedStatus.RootDirectorySha256Hash
                                    savedStatus.RootDirectoryBlake3Hash

                            let! contentsBody = contentsResponse.Content.ReadAsStringAsync()
                            Assert.That(contentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), contentsBody)

                            let contents = (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> contentsBody).ReturnValue

                            for directoryVersionDto in contents do
                                let directoryVersion = directoryVersionDto.DirectoryVersion
                                Assert.That(directoryVersion.OwnerId, Is.EqualTo(Guid.Parse(ownerId)), $"OwnerId of '{directoryVersion.RelativePath}'")

                                Assert.That(
                                    directoryVersion.OrganizationId,
                                    Is.EqualTo(Guid.Parse(organizationId)),
                                    $"OrganizationId of '{directoryVersion.RelativePath}'"
                                )

                                Assert.That(directoryVersion.RepositoryId, Is.EqualTo(newRepositoryId), $"RepositoryId of '{directoryVersion.RelativePath}'")

                            let savedFiles =
                                contents
                                |> Seq.collect (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.Files)
                                |> Seq.map (fun fileVersion -> string fileVersion.RelativePath)
                                |> Set.ofSeq

                            Assert.That(savedFiles, Does.Contain("first.txt"))
                            Assert.That(savedFiles, Does.Contain(string nestedRelativePath))
                        finally
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, previousGraceToken)
                    })

            // Normal output is the issue's reproduction.
            do! runFirstSave "Normal"
        }

    /// Doctor restores exact nested identities. After a local Save, Watch downloads a file absent from this cache and applies the remote Save once.
    [<Test; NonParallelizable>]
    member _.ProductionDoctorRepairRestoresExactStateThenSaveAndReplaySucceed() =
        task {
            let repositoryId = repositoryIds[0]
            let parentBranchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId parentBranchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"DoctorRepair{Guid.NewGuid():N}"

            // #1559: the root lookup and route reads below cover a Repository with at least this many Branches. Other tests share this
            // Repository, and how many Branches they leave depends on which tests run in the same part, so this test adds the rest.
            let minimumBranchCount = 125
            let! existingBranches = BranchServerTestHelpers.getRepositoryBranchesWithLimitAsync Client repositoryId 1000

            for _ in existingBranches.Length .. minimumBranchCount - 1 do
                let! _ = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"DoctorScale{Guid.NewGuid():N}"
                ()

            let nestedParentPath = RelativePath $"nested-{Guid.NewGuid():N}"
            let nestedDirectoryPath = RelativePath $"{nestedParentPath}/deeper"
            let nestedRelativePath = RelativePath $"{nestedDirectoryPath}/baseline.txt"
            let nestedPayload = Encoding.UTF8.GetBytes("doctor exact nested baseline")

            let nestedFileVersion =
                FileVersion.CreateWithHashes
                    nestedRelativePath
                    (BranchServerTestHelpers.sha256Hex nestedPayload)
                    (BranchServerTestHelpers.blake3Hex nestedPayload)
                    String.Empty
                    false
                    (int64 nestedPayload.Length)

            let nestedDirectory = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId nestedDirectoryPath nestedFileVersion
            let nestedParent = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId nestedParentPath [ nestedDirectory ]
            let exactRoot = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ nestedParent ]

            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId nestedPayload nestedFileVersion

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ nestedDirectory; nestedParent; exactRoot ]

            let! firstExactSave = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch exactRoot.DirectoryVersionId exactRoot.Sha256Hash
            let! firstExactSaveBody = firstExactSave.Content.ReadAsStringAsync()
            Assert.That(firstExactSave.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstExactSaveBody)

            let! secondExactSave = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch exactRoot.DirectoryVersionId exactRoot.Sha256Hash
            let! secondExactSaveBody = secondExactSave.Content.ReadAsStringAsync()
            Assert.That(secondExactSave.StatusCode, Is.EqualTo(HttpStatusCode.OK), secondExactSaveBody)
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            // Repair takes the newest Reference to the exact root: the second Save, carried by its creation cursor.
            let secondSaveCursor = Grace.Server.Branch.referenceEventCursor savedBranch.LatestSave.CreatedAt

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()
                        let! publicCliToken = BranchServerTestHelpers.createPublicCliTokenAsync ()
                        let previousGraceToken = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken)
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, publicCliToken)
                        let configuration = Current()
                        configuration.OwnerId <- Guid.Parse(ownerId)
                        configuration.OwnerName <- String.Empty
                        configuration.OrganizationId <- Guid.Parse(organizationId)
                        configuration.OrganizationName <- String.Empty
                        configuration.RepositoryId <- Guid.Parse(repositoryId)
                        configuration.RepositoryName <- String.Empty
                        configuration.BranchId <- branch.BranchId
                        configuration.BranchName <- String.Empty
                        configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                        let configPath = Path.Combine(configuration.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)
                        saveConfigFile configPath configuration
                        let nestedPath = Path.Combine(configuration.RootDirectory, string nestedRelativePath)

                        Directory.CreateDirectory(Path.GetDirectoryName(nestedPath)) |> ignore

                        File.WriteAllBytes(nestedPath, nestedPayload)
                        let originalBytes = File.ReadAllBytes(nestedPath)
                        let! retainedStatus = Grace.CLI.Services.createNewGraceStatusFile GraceStatus.Default Grace.CLI.Services.parseResult

                        Assert.That(
                            string retainedStatus.RootDirectorySha256Hash,
                            Is.EqualTo(string exactRoot.Sha256Hash),
                            $"retained BLAKE3={retainedStatus.RootDirectoryBlake3Hash}; server BLAKE3={exactRoot.Blake3Hash}"
                        )

                        Assert.That(retainedStatus.RootDirectoryBlake3Hash, Is.EqualTo(exactRoot.Blake3Hash))

                        let lookup =
                            Parameters.DirectoryVersion.GetBySha256HashParameters(
                                OwnerId = ownerId,
                                OrganizationId = organizationId,
                                RepositoryId = repositoryId,
                                Sha256Hash = retainedStatus.RootDirectorySha256Hash,
                                CorrelationId = generateCorrelationId ()
                            )

                        let! lookupResult = Grace.SDK.DirectoryVersion.GetBySha256Hash lookup

                        // #1246: reads this Repository's Branches, then the References of each one returned. Any failure fails the test.
                        let! repositoryBranches = BranchServerTestHelpers.getRepositoryBranchesWithLimitAsync Client repositoryId 1000

                        let distinctBranchCount =
                            repositoryBranches
                            |> Array.distinctBy (fun repositoryBranch -> repositoryBranch.BranchId)
                            |> Array.length

                        Assert.That(distinctBranchCount, Is.GreaterThanOrEqualTo(minimumBranchCount), "The route reads must cover this many Branches.")

                        for repositoryBranch in repositoryBranches do
                            let referencesParameters = Parameters.Branch.GetReferencesParameters()
                            referencesParameters.OwnerId <- ownerId
                            referencesParameters.OrganizationId <- organizationId
                            referencesParameters.RepositoryId <- repositoryId
                            referencesParameters.BranchId <- $"{repositoryBranch.BranchId}"
                            referencesParameters.MaxCount <- 100000
                            referencesParameters.CorrelationId <- generateCorrelationId ()

                            let! referencesResponse = Client.PostAsync("/branch/getReferences", createJsonContent referencesParameters)
                            do! BranchServerTestHelpers.assertOk referencesResponse
                            let! _ = deserializeContent<GraceReturnValue<Reference.ReferenceDto array>> referencesResponse
                            ()

                        logToTestConsole
                            $"Grace.Server.Tests progress: #1246 route reads passed: Branches before={existingBranches.Length}; Branches read={distinctBranchCount}"

                        match lookupResult with
                        | Ok value ->
                            Assert.That(value.ReturnValue.DirectoryVersionId, Is.EqualTo(exactRoot.DirectoryVersionId))
                            Assert.That(value.ReturnValue.RelativePath, Is.EqualTo(Constants.RootDirectoryPath))
                            Assert.That(value.ReturnValue.Blake3Hash, Is.EqualTo(exactRoot.Blake3Hash))
                        | Error error -> Assert.Fail($"Expected exact hosted root lookup, got {error.Error}.")

                        Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)
                        let! referencesBeforeRepair = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{branch.BranchId}"
                        let! nestedBlob = BranchServerTestHelpers.getFileObjectAzuriteBlockBlobClientAsync repositoryId nestedFileVersion
                        let! nestedBlobBeforeRepair = nestedBlob.ExistsAsync()
                        Assert.That(nestedBlobBeforeRepair.Value, Is.True)

                        let nestedBlobNamespace =
                            let separator = nestedBlob.Name.LastIndexOf('/')
                            if separator < 0 then nestedBlob.Name else nestedBlob.Name[..separator]

                        let blobNamesBeforeRepair =
                            nestedBlob.GetParentBlobContainerClient().GetBlobs()
                            |> Seq.filter (fun blob -> blob.Name.StartsWith(nestedBlobNamespace, StringComparison.Ordinal))
                            |> Seq.map (fun blob -> blob.Name)
                            |> Set.ofSeq

                        Grace.CLI.Command.Doctor.setBeforeRepairFinalValidationForTests (fun () -> File.AppendAllText(nestedPath, "stale"))

                        let changedBytesExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                        Grace.CLI.Command.Doctor.resetBeforeRepairFinalValidationForTests ()
                        Assert.That(changedBytesExitCode, Is.EqualTo(-1))
                        Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)
                        File.WriteAllBytes(nestedPath, originalBytes)

                        let originalConfig = File.ReadAllText(configPath)
                        let changedBranchId = Guid.NewGuid().ToString()

                        Grace.CLI.Command.Doctor.setBeforeRepairFinalValidationForTests (fun () ->
                            File.WriteAllText(configPath, originalConfig.Replace(branch.BranchId.ToString(), changedBranchId)))

                        let changedConfigExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                        Grace.CLI.Command.Doctor.resetBeforeRepairFinalValidationForTests ()
                        Assert.That(changedConfigExitCode, Is.EqualTo(-1))
                        Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)
                        File.WriteAllText(configPath, originalConfig)
                        resetConfiguration ()

                        let changedServerUri = "http://127.0.0.1:59999"

                        Grace.CLI.Command.Doctor.setBeforeRepairFinalValidationForTests (fun () ->
                            File.WriteAllText(configPath, originalConfig.Replace(configuration.ServerUri, changedServerUri)))

                        let changedServerExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                        Grace.CLI.Command.Doctor.resetBeforeRepairFinalValidationForTests ()
                        Assert.That(changedServerExitCode, Is.EqualTo(-1))
                        Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)
                        File.WriteAllText(configPath, originalConfig)
                        resetConfiguration ()

                        let originalWorkingDirectory = Environment.CurrentDirectory
                        let alternateRoot = Path.Combine(Path.GetTempPath(), $"grace-doctor-config-race-{Guid.NewGuid():N}")
                        let alternateGraceDirectory = Path.Combine(alternateRoot, Constants.GraceConfigDirectory)

                        Directory.CreateDirectory(alternateGraceDirectory) |> ignore

                        File.WriteAllText(Path.Combine(alternateGraceDirectory, Constants.GraceConfigFileName), originalConfig)

                        try
                            Grace.CLI.Command.Doctor.setBeforeRepairFinalValidationForTests (fun () -> Environment.CurrentDirectory <- alternateRoot)

                            let changedRootAndStatusPathExitCode =
                                Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                            Grace.CLI.Command.Doctor.resetBeforeRepairFinalValidationForTests ()
                            Assert.That(changedRootAndStatusPathExitCode, Is.EqualTo(-1))
                            Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)
                            Assert.That(File.Exists(Path.Combine(alternateGraceDirectory, Constants.GraceLocalStateDbFileName)), Is.False)
                        finally
                            Environment.CurrentDirectory <- originalWorkingDirectory
                            Grace.CLI.Command.Doctor.resetBeforeRepairFinalValidationForTests ()
                            resetConfiguration ()
                            Directory.Delete(alternateRoot, true)

                        do! Grace.CLI.LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                        do
                            use connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={configuration.GraceStatusFile}")
                            connection.Open()
                            use command = connection.CreateCommand()

                            command.CommandText <-
                                "CREATE TRIGGER reject_doctor_boundary BEFORE INSERT ON remote_reference_boundaries BEGIN SELECT RAISE(ABORT, 'forced doctor boundary failure'); END;"

                            command.ExecuteNonQuery() |> ignore

                        let sqliteFailureExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                        Assert.That(sqliteFailureExitCode, Is.EqualTo(-1))
                        let! statusAfterSqliteFailure = Grace.CLI.LocalStateDb.readStatusMeta configuration.GraceStatusFile
                        Assert.That(statusAfterSqliteFailure.RootDirectoryId, Is.EqualTo(DirectoryVersionId.Empty))

                        let! boundaryAfterSqliteFailure =
                            Grace.CLI.LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                        Assert.That(boundaryAfterSqliteFailure, Is.EqualTo(None))

                        do
                            use activeWriter = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={configuration.GraceStatusFile};Pooling=False")
                            activeWriter.Open()
                            use beginWriter = activeWriter.CreateCommand()
                            beginWriter.CommandText <- "BEGIN IMMEDIATE;"
                            beginWriter.ExecuteNonQuery() |> ignore

                            let activeWriterExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                            Assert.That(activeWriterExitCode, Is.EqualTo(-1))
                            use rollbackWriter = activeWriter.CreateCommand()
                            rollbackWriter.CommandText <- "ROLLBACK;"
                            rollbackWriter.ExecuteNonQuery() |> ignore

                        let! statusAfterActiveWriter = Grace.CLI.LocalStateDb.readStatusMeta configuration.GraceStatusFile
                        Assert.That(statusAfterActiveWriter.RootDirectoryId, Is.EqualTo(DirectoryVersionId.Empty))

                        let! boundaryAfterActiveWriter =
                            Grace.CLI.LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                        Assert.That(boundaryAfterActiveWriter, Is.EqualTo(None))
                        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()

                        [|
                            configuration.GraceStatusFile
                            configuration.GraceStatusFile + "-wal"
                            configuration.GraceStatusFile + "-shm"
                            configuration.GraceStatusFile + "-journal"
                        |]
                        |> Array.iter (fun path ->
                            if File.Exists(path) then
                                File.Delete(path))

                        Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, "not-a-valid-pat")

                        let serverFailureExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, publicCliToken)
                        Assert.That(serverFailureExitCode, Is.EqualTo(-1))
                        Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)

                        let repairExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                        Assert.That(repairExitCode, Is.EqualTo(0))
                        resetConfiguration ()
                        let configuration = Current()
                        Assert.That(configuration.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
                        Assert.That(File.Exists(configuration.GraceStatusFile), Is.True)
                        Assert.That(Convert.ToHexString(File.ReadAllBytes(nestedPath)), Is.EqualTo(Convert.ToHexString(originalBytes)))

                        let! repairedStatus = Grace.CLI.Services.readGraceStatusFile ()
                        Assert.That(repairedStatus.RootDirectoryId, Is.EqualTo(exactRoot.DirectoryVersionId))
                        Assert.That(repairedStatus.Index.Keys, Does.Contain(exactRoot.DirectoryVersionId))
                        Assert.That(repairedStatus.Index.Keys, Does.Contain(nestedParent.DirectoryVersionId))
                        Assert.That(repairedStatus.Index.Keys, Does.Contain(nestedDirectory.DirectoryVersionId))

                        for directoryVersion in repairedStatus.Index.Values do
                            Assert.That(
                                directoryVersion.RepositoryId,
                                Is.EqualTo(Guid.Parse(repositoryId)),
                                $"Repaired directory {directoryVersion.RelativePath} must retain repository scope."
                            )

                        let repairedNestedDirectory = repairedStatus.Index[nestedDirectory.DirectoryVersionId]
                        Assert.That(repairedNestedDirectory.Files, Has.Count.EqualTo(1))
                        Assert.That(repairedNestedDirectory.Files[0].Sha256Hash, Is.EqualTo(nestedFileVersion.Sha256Hash))
                        Assert.That(repairedNestedDirectory.Files[0].Blake3Hash, Is.EqualTo(nestedFileVersion.Blake3Hash))

                        let! repairedBoundary =
                            Grace.CLI.LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                        Assert.That(repairedBoundary.IsSome, Is.True)
                        Assert.That(repairedBoundary.Value.DirectoryId, Is.EqualTo(exactRoot.DirectoryVersionId))
                        Assert.That(repairedBoundary.Value.EventCursor, Is.EqualTo(secondSaveCursor))

                        let! referencesAfterRepair = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{branch.BranchId}"

                        let referenceIds (references: Reference.ReferenceDto array) =
                            references
                            |> Array.map (fun reference -> string reference.ReferenceId)
                            |> Array.sort
                            |> String.concat ","

                        Assert.That(referenceIds referencesAfterRepair, Is.EqualTo(referenceIds referencesBeforeRepair))

                        let! nestedBlobAfterRepair = nestedBlob.ExistsAsync()
                        Assert.That(nestedBlobAfterRepair.Value, Is.True)

                        let blobNamesAfterRepair =
                            nestedBlob.GetParentBlobContainerClient().GetBlobs()
                            |> Seq.filter (fun blob -> blob.Name.StartsWith(nestedBlobNamespace, StringComparison.Ordinal))
                            |> Seq.map (fun blob -> blob.Name)
                            |> Set.ofSeq

                        Assert.That((blobNamesAfterRepair = blobNamesBeforeRepair), Is.True)

                        let! closureAfterRepairResponse =
                            BranchServerTestHelpers.listContentsByShaAndBlake3HashResponseAsync repositoryId branch exactRoot.Sha256Hash exactRoot.Blake3Hash

                        let! closureAfterRepairBody = closureAfterRepairResponse.Content.ReadAsStringAsync()
                        Assert.That(closureAfterRepairResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), closureAfterRepairBody)

                        let closureAfterRepair = (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> closureAfterRepairBody).ReturnValue

                        let closureIdsAfterRepair =
                            closureAfterRepair
                            |> Seq.map (fun directory -> directory.DirectoryVersion.DirectoryVersionId)
                            |> Set.ofSeq

                        let expectedClosureIds =
                            [
                                exactRoot.DirectoryVersionId
                                nestedParent.DirectoryVersionId
                                nestedDirectory.DirectoryVersionId
                            ]
                            |> Set.ofList

                        Assert.That((closureIdsAfterRepair = expectedClosureIds), Is.True)

                        Grace.CLI.Command.Watch.clearPendingWatchWorkForTests ()
                        Grace.CLI.Command.Watch.resetWatchIgnoreSnapshotForWatchTests ()
                        Grace.CLI.Command.Watch.setGraceWatchRuntimeModeForWatchTests Grace.CLI.Services.GraceWatchRuntimeMode.StartingUp

                        try
                            match Grace.CLI.Command.Watch.tryActivateWatchIgnoreSnapshotForWatchTests () with
                            | Ok() -> ()
                            | Error error -> Assert.Fail($"Expected production Watch ignore snapshot activation, got {error}.")

                            let localEditPath = Path.Combine(configuration.RootDirectory, string nestedDirectoryPath, "local-edit.txt")
                            File.WriteAllText(localEditPath, "ordinary local edit after Doctor repair")
                            let! localDifferences = Grace.CLI.Command.Watch.tryScanForDifferencesWithWatchIgnoreSnapshotForWatchTests repairedStatus

                            let localDifferences =
                                match localDifferences with
                                | Ok differences -> differences
                                | Error error ->
                                    Assert.Fail($"Expected post-repair production scan success, got {error}.")
                                    List<FileSystemDifference>()

                            Assert.That(localDifferences, Is.Not.Empty)

                            let! _, projectedDirectoryVersions = Grace.CLI.Services.getNewGraceStatusAndDirectoryVersions repairedStatus localDifferences

                            for directoryVersion in projectedDirectoryVersions do
                                Assert.That(
                                    directoryVersion.RepositoryId,
                                    Is.EqualTo(Guid.Parse(repositoryId)),
                                    $"Projected directory {directoryVersion.RelativePath} must retain repository scope."
                                )

                            for difference in localDifferences do
                                Grace.CLI.Command.Watch.queueStartupDifferenceForWatch difference

                            do! Grace.CLI.Command.Watch.processChangedFiles ()

                            let! referencesAfterLocalSave = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{branch.BranchId}"
                            Assert.That(referencesAfterLocalSave, Has.Length.EqualTo(referencesAfterRepair.Length + 1))
                            let! statusAfterLocalSave = Grace.CLI.Services.readGraceStatusFile ()
                            Assert.That(statusAfterLocalSave.RootDirectoryId, Is.Not.EqualTo(exactRoot.DirectoryVersionId))
                            Grace.CLI.Command.Watch.clearPendingWatchWorkForTests ()
                            Grace.CLI.Command.Watch.setGraceStatusForWatchTests statusAfterLocalSave
                            Grace.CLI.Command.Watch.updateGraceStatusDirectoryIds statusAfterLocalSave

                            // This test acts as Watch from here. Watch applies a remote Reference only while it holds the lock for its
                            // working directory, which is this test's own temporary directory.
                            let! watchClaim = Grace.CLI.Services.claimGraceWatchInterprocessFile ()
                            Assert.That(watchClaim.Claimed, Is.True)

                            do!
                                Grace.CLI.Services.updateGraceWatchInterprocessFile
                                    statusAfterLocalSave
                                    (Some(HashSet<DirectoryVersionId>(statusAfterLocalSave.Index.Keys)))

                            let remoteRelativePath = RelativePath $"remote-{Guid.NewGuid():N}.txt"
                            let remotePayload = Encoding.UTF8.GetBytes("one later remote reference")

                            let remoteFileVersion =
                                FileVersion.CreateWithHashes
                                    remoteRelativePath
                                    (BranchServerTestHelpers.sha256Hex remotePayload)
                                    (BranchServerTestHelpers.blake3Hex remotePayload)
                                    String.Empty
                                    false
                                    (int64 remotePayload.Length)

                            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId remotePayload remoteFileVersion
                            let remoteObjectCachePath = Grace.CLI.Services.getLocalObjectCachePathForFileVersion remoteFileVersion
                            let remotePath = Path.Combine(configuration.RootDirectory, string remoteRelativePath)
                            let remoteRoot = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId Constants.RootDirectoryPath remoteFileVersion
                            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ remoteRoot ]

                            let! remoteSave =
                                BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch remoteRoot.DirectoryVersionId remoteRoot.Sha256Hash

                            let! remoteSaveBody = remoteSave.Content.ReadAsStringAsync()
                            Assert.That(remoteSave.StatusCode, Is.EqualTo(HttpStatusCode.OK), remoteSaveBody)

                            // Only the remote writer has supplied these bytes. Replay must fetch them before applying the Save.
                            Assert.That(File.Exists(remoteObjectCachePath), Is.False)
                            Assert.That(File.Exists(remotePath), Is.False)
                            do! Grace.CLI.Command.Watch.replayCurrentBranchReferenceEventsForHostedTests System.Threading.CancellationToken.None
                            Assert.That(Convert.ToHexString(File.ReadAllBytes(remoteObjectCachePath)), Is.EqualTo(Convert.ToHexString(remotePayload)))
                            Assert.That(Convert.ToHexString(File.ReadAllBytes(remotePath)), Is.EqualTo(Convert.ToHexString(remotePayload)))

                            let! replayedBoundary =
                                Grace.CLI.LocalStateDb.readRemoteReferenceBoundary
                                    configuration.GraceStatusFile
                                    configuration.RepositoryId
                                    configuration.BranchId

                            Assert.That(replayedBoundary.IsSome, Is.True)
                            Assert.That(replayedBoundary.Value.DirectoryId, Is.EqualTo(remoteRoot.DirectoryVersionId))

                            let replayedCursor = replayedBoundary.Value.EventCursor
                            do! Grace.CLI.Command.Watch.replayCurrentBranchReferenceEventsForHostedTests System.Threading.CancellationToken.None

                            let! replayedAgainBoundary =
                                Grace.CLI.LocalStateDb.readRemoteReferenceBoundary
                                    configuration.GraceStatusFile
                                    configuration.RepositoryId
                                    configuration.BranchId

                            Assert.That(replayedAgainBoundary.Value.EventCursor, Is.EqualTo(replayedCursor))
                            Assert.That(Convert.ToHexString(File.ReadAllBytes(remotePath)), Is.EqualTo(Convert.ToHexString(remotePayload)))

                            let ipcFilePath = Grace.CLI.Services.IpcFileName()

                            if File.Exists(ipcFilePath) then
                                File.Delete(ipcFilePath)

                            // Watch stops here. It deletes its status before it releases the lock.
                            Grace.CLI.Services.releaseGraceWatchLock ()

                            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()

                            [|
                                configuration.GraceStatusFile
                                configuration.GraceStatusFile + "-wal"
                                configuration.GraceStatusFile + "-shm"
                                configuration.GraceStatusFile + "-journal"
                            |]
                            |> Array.iter (fun path ->
                                if File.Exists(path) then
                                    File.Delete(path))

                            let stateDirectory = Path.GetDirectoryName(configuration.GraceStatusFile)

                            let corruptBackupsBefore = Directory.GetFiles(stateDirectory, "grace-local.corrupt.*.db").Length

                            File.WriteAllBytes(configuration.GraceStatusFile, Encoding.UTF8.GetBytes("corrupt local state"))
                            let! referencesBeforeCorruptRepair = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{branch.BranchId}"
                            // The remote Save is the only new Reference across both replay passes.
                            Assert.That(referencesBeforeCorruptRepair, Has.Length.EqualTo(referencesAfterLocalSave.Length + 1))

                            let corruptRepairExitCode = Grace.CLI.Tests.TestUserDirectory.runMain [| "doctor"; "--repair-local-state"; "--output"; "Json" |]

                            Assert.That(corruptRepairExitCode, Is.EqualTo(0))

                            let corruptBackupsAfter = Directory.GetFiles(stateDirectory, "grace-local.corrupt.*.db").Length

                            Assert.That(corruptBackupsAfter, Is.EqualTo(corruptBackupsBefore + 1))
                            let! repairedAfterCorruption = Grace.CLI.Services.readGraceStatusFile ()
                            Assert.That(repairedAfterCorruption.RootDirectoryId, Is.EqualTo(remoteRoot.DirectoryVersionId))

                            let! boundaryAfterCorruption =
                                Grace.CLI.LocalStateDb.readRemoteReferenceBoundary
                                    configuration.GraceStatusFile
                                    configuration.RepositoryId
                                    configuration.BranchId

                            Assert.That(boundaryAfterCorruption.Value.DirectoryId, Is.EqualTo(remoteRoot.DirectoryVersionId))
                            let! referencesAfterCorruptRepair = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{branch.BranchId}"
                            Assert.That(referenceIds referencesAfterCorruptRepair, Is.EqualTo(referenceIds referencesBeforeCorruptRepair))
                        finally
                            Grace.CLI.Services.releaseGraceWatchLock ()
                            Grace.CLI.Command.Watch.clearPendingWatchWorkForTests ()
                            Grace.CLI.Command.Watch.resetWatchIgnoreSnapshotForWatchTests ()
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, previousGraceToken)
                    })

            // #1246 receipt: written only after every assertion above has passed, to NUnit progress and standard error.
            let receipt = "Grace.Server.Tests progress: #1246 case ProductionDoctorRepairRestoresExactStateThenSaveAndReplaySucceed passed"
            TestContext.Progress.WriteLine(receipt)
            TestContext.Progress.Flush()
            Console.Error.WriteLine(receipt)
            Console.Error.Flush()
        }

    /// A Save, a Commit and a Checkpoint each write only their Reference, and Watch replay still returns all three in
    /// creation order from the cursor a client held before them.
    [<Test; NonParallelizable>]
    member _.SaveCommitAndCheckpointWriteOnlyTheirReferencesAndReplayInCreationOrder() =
        task {
            let repositoryId = repositoryIds[0]
            let parentBranchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId parentBranchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"ReferenceOnly{Guid.NewGuid():N}"

            /// Reads the Branch's own durable event list through the public route.
            let getBranchEventsAsync () =
                task {
                    let! response =
                        Client.PostAsync("/branch/getEvents", createJsonContent (BranchServerTestHelpers.getBranchParameters repositoryId $"{branch.BranchId}"))

                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

                    return (deserialize<GraceReturnValue<string array>> body).ReturnValue
                }

            /// Creates one Reference of the given kind through its public route and returns its ReferenceId.
            let createReferenceAsync (route: string) (message: string) =
                task {
                    let parameters = Parameters.Branch.CreateReferenceParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.BranchId <- $"{branch.BranchId}"
                    parameters.ReferenceId <- Guid.NewGuid()
                    parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
                    parameters.Sha256Hash <- branch.BasedOn.Sha256Hash
                    parameters.Blake3Hash <- branch.BasedOn.Blake3Hash
                    parameters.Message <- message
                    parameters.CorrelationId <- generateCorrelationId ()
                    let! response = Client.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
                    return parameters.ReferenceId
                }

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()

                        // The cursor a freshly connected client holds: the branch's default materialization boundary.
                        let boundaryParameters = Parameters.Branch.GetReferenceMaterializationBoundaryParameters()
                        boundaryParameters.OwnerId <- ownerId
                        boundaryParameters.OrganizationId <- organizationId
                        boundaryParameters.RepositoryId <- repositoryId
                        boundaryParameters.BranchId <- $"{branch.BranchId}"
                        boundaryParameters.CorrelationId <- generateCorrelationId ()
                        let! boundaryResult = Grace.SDK.Branch.GetReferenceMaterializationBoundary boundaryParameters

                        let heldCursor =
                            match boundaryResult with
                            | Ok returnValue -> returnValue.ReturnValue.EventCursor
                            | Error error ->
                                Assert.Fail($"Expected the new branch's default boundary, got {error.Error}.")
                                String.Empty

                        let! eventsBefore = getBranchEventsAsync ()

                        let! saveReferenceId = createReferenceAsync "/branch/save" "Reference-only save"
                        let! commitReferenceId = createReferenceAsync "/branch/commit" "Reference-only commit"
                        let! checkpointReferenceId = createReferenceAsync "/branch/checkpoint" "Reference-only checkpoint"

                        let! eventsAfter = getBranchEventsAsync ()

                        Assert.That(eventsAfter, Is.EqualTo(eventsBefore), "A Save, a Commit and a Checkpoint must not append to the Branch's own event list.")

                        let replayParameters = Parameters.Branch.ReplayReferenceEventsParameters()
                        replayParameters.OwnerId <- ownerId
                        replayParameters.OrganizationId <- organizationId
                        replayParameters.RepositoryId <- repositoryId
                        replayParameters.BranchId <- $"{branch.BranchId}"
                        replayParameters.CursorRepositoryId <- repositoryId
                        replayParameters.CursorBranchId <- $"{branch.BranchId}"
                        replayParameters.EventCursor <- heldCursor
                        replayParameters.CorrelationId <- generateCorrelationId ()
                        let! replayResult = Grace.SDK.Branch.ReplayReferenceEvents replayParameters

                        match replayResult with
                        | Ok returnValue ->
                            let replay = returnValue.ReturnValue

                            Assert.That(
                                replay.Events
                                |> Array.map (fun replayEvent -> replayEvent.Reference.ReferenceId),
                                Is.EqualTo([| saveReferenceId; commitReferenceId; checkpointReferenceId |])
                            )

                            Assert.That(replay.ScannedThroughCursor, Is.EqualTo(replay.Events[2].EventCursor))
                        | Error error -> Assert.Fail($"Expected replay from the held cursor, got {error.Error}.")

                        // A cursor from the old Branch-event-list format is rejected, not translated.
                        replayParameters.EventCursor <- "branch-event-v1:0"
                        replayParameters.CorrelationId <- generateCorrelationId ()
                        let! oldCursorResponse = Client.PostAsync("/branch/replayReferenceEvents", createJsonContent replayParameters)
                        let! oldCursorBody = oldCursorResponse.Content.ReadAsStringAsync()
                        Assert.That(oldCursorResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), oldCursorBody)

                        Assert.That(
                            (deserialize<GraceError> oldCursorBody).Error,
                            Is.EqualTo("The supplied Watch replay cursor does not identify a valid interval for this branch.")
                        )
                    })
        }

    /// A new repository's main branch has a default materialization boundary straight away: its initial Promotion.
    [<Test; NonParallelizable>]
    member _.NewRepositoryMainDefaultBoundaryIsTheInitialPromotion() =
        task {
            let repositoryId = $"{Guid.NewGuid()}"
            let createParameters = Parameters.Repository.CreateRepositoryParameters()
            createParameters.OwnerId <- ownerId
            createParameters.OrganizationId <- organizationId
            createParameters.RepositoryId <- repositoryId
            createParameters.RepositoryName <- $"FreshConnect{Guid.NewGuid():N}"
            createParameters.CorrelationId <- generateCorrelationId ()
            let! createResponse = Client.PostAsync("/repository/create", createJsonContent createParameters)
            let! createBody = createResponse.Content.ReadAsStringAsync()
            Assert.That(createResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), createBody)
            let createReturnValue = deserialize<GraceReturnValue<string>> createBody
            let mainBranchId = Grace.Server.Tests.Common.requireGuidProperty (nameof BranchId) createReturnValue.Properties[nameof BranchId]
            let! mainBranch = BranchServerTestHelpers.waitForBranchAsync repositoryId $"{mainBranchId}"
            Assert.That(mainBranch.LatestPromotion.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty), "Repository creation promotes an empty root.")

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()

                        // No selector: the same request `grace connect` makes for the default boundary.
                        let parameters = Parameters.Branch.GetReferenceMaterializationBoundaryParameters()
                        parameters.OwnerId <- ownerId
                        parameters.OrganizationId <- organizationId
                        parameters.RepositoryId <- repositoryId
                        parameters.BranchId <- $"{mainBranchId}"
                        parameters.CorrelationId <- generateCorrelationId ()
                        let! result = Grace.SDK.Branch.GetReferenceMaterializationBoundary parameters

                        match result with
                        | Ok returnValue ->
                            let boundary = returnValue.ReturnValue
                            Assert.That(boundary.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
                            Assert.That(boundary.BranchId, Is.EqualTo(mainBranchId))
                            Assert.That(boundary.DirectoryId, Is.EqualTo(mainBranch.LatestPromotion.DirectoryId))
                            Assert.That(boundary.Sha256Hash, Is.EqualTo(mainBranch.LatestPromotion.Sha256Hash))
                            Assert.That(boundary.Blake3Hash, Is.EqualTo(mainBranch.LatestPromotion.Blake3Hash))
                            Assert.That(boundary.EventCursor, Is.Not.Empty)
                        | Error error -> Assert.Fail($"Expected the initial Promotion as the default boundary, got {error.Error}.")
                    })
        }

    /// Verifies authenticated SDK replay preserves branch scope, event order, cursor closure, and generic cursor failures through the hosted route.
    [<Test; NonParallelizable>]
    member _.ReplayReferenceEventsRouteAndSdkPreserveOrderedBranchScopedCursorContract() =
        task {
            let repositoryId = repositoryIds[0]
            let parentBranchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId parentBranchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"ReplayRoute{Guid.NewGuid():N}"

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()

                        // The cursor a freshly connected client holds: the branch's default materialization boundary.
                        let boundaryParameters = Parameters.Branch.GetReferenceMaterializationBoundaryParameters()
                        boundaryParameters.OwnerId <- ownerId
                        boundaryParameters.OrganizationId <- organizationId
                        boundaryParameters.RepositoryId <- repositoryId
                        boundaryParameters.BranchId <- $"{branch.BranchId}"
                        boundaryParameters.CorrelationId <- generateCorrelationId ()
                        let! boundaryResult = Grace.SDK.Branch.GetReferenceMaterializationBoundary boundaryParameters

                        let connectedCursor =
                            match boundaryResult with
                            | Ok returnValue -> returnValue.ReturnValue.EventCursor
                            | Error error ->
                                Assert.Fail($"Expected the new branch's default boundary, got {error.Error}.")
                                String.Empty

                        let replayParameters = Parameters.Branch.ReplayReferenceEventsParameters()
                        replayParameters.OwnerId <- ownerId
                        replayParameters.OrganizationId <- organizationId
                        replayParameters.RepositoryId <- repositoryId
                        replayParameters.BranchId <- $"{branch.BranchId}"
                        replayParameters.CursorRepositoryId <- repositoryId
                        replayParameters.CursorBranchId <- $"{branch.BranchId}"
                        replayParameters.EventCursor <- connectedCursor
                        replayParameters.CorrelationId <- generateCorrelationId ()

                        let! baselineResult = Grace.SDK.Branch.ReplayReferenceEvents replayParameters

                        let baseline =
                            match baselineResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected authenticated SDK replay baseline success, got {error.Error}.")
                                Unchecked.defaultof<Reference.ReferenceReplayDto>

                        Assert.That(baseline.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
                        Assert.That(baseline.BranchId, Is.EqualTo(branch.BranchId))
                        Assert.That(baseline.Events, Is.Empty)
                        Assert.That(baseline.ScannedThroughCursor, Is.EqualTo(connectedCursor))

                        let saveReferenceId = Guid.NewGuid()
                        let saveParameters = Parameters.Branch.CreateReferenceParameters()
                        saveParameters.OwnerId <- ownerId
                        saveParameters.OrganizationId <- organizationId
                        saveParameters.RepositoryId <- repositoryId
                        saveParameters.BranchId <- $"{branch.BranchId}"
                        saveParameters.ReferenceId <- saveReferenceId
                        saveParameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
                        saveParameters.Sha256Hash <- branch.BasedOn.Sha256Hash
                        saveParameters.Blake3Hash <- branch.BasedOn.Blake3Hash
                        saveParameters.Message <- "Hosted replay route ordered save"
                        saveParameters.CorrelationId <- generateCorrelationId ()

                        let! saveResponse = Client.PostAsync("/branch/save", createJsonContent saveParameters)
                        let! saveBody = saveResponse.Content.ReadAsStringAsync()
                        Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)

                        let! saveRetryResponse = Client.PostAsync("/branch/save", createJsonContent saveParameters)
                        let! saveRetryBody = saveRetryResponse.Content.ReadAsStringAsync()
                        Assert.That(saveRetryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveRetryBody)

                        let commitReferenceId = Guid.NewGuid()
                        let commitParameters = Parameters.Branch.CreateReferenceParameters()
                        commitParameters.OwnerId <- ownerId
                        commitParameters.OrganizationId <- organizationId
                        commitParameters.RepositoryId <- repositoryId
                        commitParameters.BranchId <- $"{branch.BranchId}"
                        commitParameters.ReferenceId <- commitReferenceId
                        commitParameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
                        commitParameters.Sha256Hash <- branch.BasedOn.Sha256Hash
                        commitParameters.Blake3Hash <- branch.BasedOn.Blake3Hash
                        commitParameters.Message <- "Hosted replay route ordered commit"
                        commitParameters.CorrelationId <- generateCorrelationId ()

                        let! commitResponse = Client.PostAsync("/branch/commit", createJsonContent commitParameters)
                        let! commitBody = commitResponse.Content.ReadAsStringAsync()
                        Assert.That(commitResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), commitBody)

                        let checkpointReferenceId = Guid.NewGuid()
                        let checkpointParameters = Parameters.Branch.CreateReferenceParameters()
                        checkpointParameters.OwnerId <- ownerId
                        checkpointParameters.OrganizationId <- organizationId
                        checkpointParameters.RepositoryId <- repositoryId
                        checkpointParameters.BranchId <- $"{branch.BranchId}"
                        checkpointParameters.ReferenceId <- checkpointReferenceId
                        checkpointParameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
                        checkpointParameters.Sha256Hash <- branch.BasedOn.Sha256Hash
                        checkpointParameters.Blake3Hash <- branch.BasedOn.Blake3Hash
                        checkpointParameters.Message <- "Hosted replay route ordered checkpoint"
                        checkpointParameters.CorrelationId <- generateCorrelationId ()

                        let! checkpointResponse = Client.PostAsync("/branch/checkpoint", createJsonContent checkpointParameters)
                        let! checkpointBody = checkpointResponse.Content.ReadAsStringAsync()
                        Assert.That(checkpointResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), checkpointBody)

                        replayParameters.EventCursor <- baseline.ScannedThroughCursor
                        replayParameters.CorrelationId <- generateCorrelationId ()
                        let! replayResult = Grace.SDK.Branch.ReplayReferenceEvents replayParameters

                        let replay =
                            match replayResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected authenticated SDK replay success, got {error.Error}.")
                                Unchecked.defaultof<Reference.ReferenceReplayDto>

                        Assert.That(replay.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
                        Assert.That(replay.BranchId, Is.EqualTo(branch.BranchId))
                        Assert.That(replay.Events, Has.Length.EqualTo(3))
                        Assert.That(replay.Events[0].Reference.ReferenceId, Is.EqualTo(saveReferenceId))
                        Assert.That(replay.Events[0].Reference.ReferenceType, Is.EqualTo(ReferenceType.Save))
                        Assert.That(replay.Events[1].Reference.ReferenceId, Is.EqualTo(commitReferenceId))
                        Assert.That(replay.Events[1].Reference.ReferenceType, Is.EqualTo(ReferenceType.Commit))
                        Assert.That(replay.Events[2].Reference.ReferenceId, Is.EqualTo(checkpointReferenceId))
                        Assert.That(replay.Events[2].Reference.ReferenceType, Is.EqualTo(ReferenceType.Checkpoint))
                        Assert.That(replay.Events[0].EventCursor, Is.Not.EqualTo(replay.Events[1].EventCursor))
                        Assert.That(replay.Events[1].EventCursor, Is.Not.EqualTo(replay.Events[2].EventCursor))
                        Assert.That(replay.ScannedThroughCursor, Is.EqualTo(replay.Events[2].EventCursor))

                        replayParameters.EventCursor <- "not-a-cursor"
                        replayParameters.CorrelationId <- generateCorrelationId ()
                        let! malformedResult = Grace.SDK.Branch.ReplayReferenceEvents replayParameters

                        match malformedResult with
                        | Ok _ -> Assert.Fail("Expected malformed replay cursor rejection through the SDK.")
                        | Error error ->
                            Assert.That(error.Error, Is.EqualTo("The supplied Watch replay cursor does not identify a valid interval for this branch."))

                        replayParameters.EventCursor <- baseline.ScannedThroughCursor
                        replayParameters.CursorRepositoryId <- $"{Guid.NewGuid()}"
                        replayParameters.CorrelationId <- generateCorrelationId ()
                        let! crossScopeResult = Grace.SDK.Branch.ReplayReferenceEvents replayParameters

                        match crossScopeResult with
                        | Ok _ -> Assert.Fail("Expected cross-repository replay cursor rejection through the SDK.")
                        | Error error ->
                            Assert.That(error.Error, Is.EqualTo("The supplied Watch replay cursor does not identify a valid interval for this branch."))
                    })
        }

    /// Verifies annotate treats hidden-branch target references as missing before materializing private source content.
    [<Test>]
    member _.AnnotateWithHiddenTargetReferenceDoesNotExposePrivateHistory() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "VisibilityAnnotateTarget"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"HiddenAnnotateTarget{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            let! creatorBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk creatorBranchResponse
            let! creatorBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> creatorBranchResponse
            let creatorBranch = creatorBranchReturnValue.ReturnValue
            let hiddenMarker = $"hidden-{Guid.NewGuid():N}"
            let hiddenContent = $"let privateValue = \"{hiddenMarker}\"{Environment.NewLine}"

            let! _, hiddenFileVersion, hiddenReferenceId =
                BranchServerTestHelpers.createAnnotatableReferenceWithContentForClientAsync
                    creatorClient
                    repositoryId
                    creatorBranch
                    $"annotate/{Guid.NewGuid():N}/hidden.fs"
                    hiddenContent

            let parameters = BranchServerTestHelpers.annotateParameters repositoryId parentBranch hiddenFileVersion
            parameters.TargetReferenceId <- hiddenReferenceId

            let! response = observerClient.PostAsync("/branch/annotate", createJsonContent parameters)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)

            let error = deserialize<GraceError> responseBody
            Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.ReferenceIdDoesNotExist))
            Assert.That(responseBody, Does.Not.Contain(privateBranchId))
            Assert.That(responseBody, Does.Not.Contain(hiddenMarker))

            let revealParameters = Parameters.Branch.RevealReferenceParameters()
            revealParameters.OwnerId <- ownerId
            revealParameters.OrganizationId <- organizationId
            revealParameters.RepositoryId <- repositoryId
            revealParameters.BranchId <- privateBranchId
            revealParameters.ReferenceId <- hiddenReferenceId
            revealParameters.OperationId <- $"reveal-{Guid.NewGuid():N}"
            revealParameters.Reason <- "Reveal reference for annotate hidden-branch oracle regression."
            revealParameters.CorrelationId <- generateCorrelationId ()

            // A Branch the public can't see is not a Reveal target (#638, decision 7). The refusal stores nothing.
            let! revealResponse = creatorClient.PostAsync("/branch/revealReference", createJsonContent revealParameters)
            let! revealResponseBody = revealResponse.Content.ReadAsStringAsync()
            Assert.That(revealResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), revealResponseBody)

            let revealError = deserialize<GraceError> revealResponseBody
            Assert.That(revealError.Error, Is.EqualTo("Reference reveal requires a Branch the public can already see."))

            use! creatorReferenceResponse =
                BranchServerTestHelpers.postBranchReferenceLookupAsync creatorClient repositoryId privateBranchId $"{hiddenReferenceId}"

            do! BranchServerTestHelpers.assertOk creatorReferenceResponse
            let! creatorReference = deserializeContent<GraceReturnValue<Reference.ReferenceDto>> creatorReferenceResponse
            Assert.That(creatorReference.ReturnValue.Visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(creatorReference.ReturnValue.LastRevealOperationId.IsNone, Is.True)

            parameters.CorrelationId <- generateCorrelationId ()

            let! revealedResponse = observerClient.PostAsync("/branch/annotate", createJsonContent parameters)
            let! revealedResponseBody = revealedResponse.Content.ReadAsStringAsync()
            Assert.That(revealedResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), revealedResponseBody)

            let revealedError = deserialize<GraceError> revealedResponseBody
            Assert.That(revealedError.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.ReferenceIdDoesNotExist))
            Assert.That(revealedResponseBody, Does.Not.Contain("Annotation target Reference must belong to the requested repository and branch."))
            Assert.That(revealedResponseBody, Does.Not.Contain(privateBranchId))
            Assert.That(revealedResponseBody, Does.Not.Contain(hiddenMarker))
        }

    /// Verifies the annotate route returns grace error for bad parameters scenario.
    [<Test>]
    member _.AnnotateRouteReturnsGraceErrorForBadParameters() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let fileVersion = FileVersion.CreateWithHashes "annotate/bad-parameters.fs" String.Empty (String.replicate 64 "a") String.Empty false 1L
            let parameters = BranchServerTestHelpers.annotateParameters repositoryId branch fileVersion
            parameters.MaxReferences <- MaximumMaxReferences + 1

            let! response = Client.PostAsync("/branch/annotate", createJsonContent parameters)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)

            let error = deserialize<GraceError> responseBody
            Assert.That(error.Error, Does.Contain("MaxReferences"))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Verifies the annotate route returns grace error for null path scenario.
    [<Test>]
    member _.AnnotateRouteReturnsGraceErrorForNullPath() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let fileVersion = FileVersion.CreateWithHashes "annotate/null-path.fs" String.Empty (String.replicate 64 "a") String.Empty false 1L
            let parameters = BranchServerTestHelpers.annotateParameters repositoryId branch fileVersion
            parameters.Path <- null

            let! response = Client.PostAsync("/branch/annotate", createJsonContent parameters)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)

            let error = deserialize<GraceError> responseBody
            Assert.That(error.Error, Is.EqualTo("Annotation Path must be a relative file path."))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Verifies the annotate route returns grace error for null body scenario.
    [<Test>]
    member _.AnnotateRouteReturnsGraceErrorForNullBody() =
        task {
            use content = new StringContent("null", Encoding.UTF8, "application/json")

            let! response = Client.PostAsync("/branch/annotate", content)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)

            let error = deserialize<GraceError> responseBody
            Assert.That(error.Error, Is.EqualTo("Annotate parameters must not be null."))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Verifies the annotate route returns grace error for null reference types scenario.
    [<Test>]
    member _.AnnotateRouteReturnsGraceErrorForNullReferenceTypes() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let fileVersion = FileVersion.CreateWithHashes "annotate/null-reference-types.fs" String.Empty (String.replicate 64 "a") String.Empty false 1L
            let parameters = BranchServerTestHelpers.annotateParameters repositoryId branch fileVersion

            let json =
                $"""
{{
  "OwnerId": "{parameters.OwnerId}",
  "OrganizationId": "{parameters.OrganizationId}",
  "RepositoryId": "{parameters.RepositoryId}",
  "BranchId": "{parameters.BranchId}",
  "TargetReferenceId": "{parameters.TargetReferenceId}",
  "Path": "{parameters.Path}",
  "StartLine": {parameters.StartLine},
  "EndLine": {parameters.EndLine},
  "ReferenceTypes": null,
  "MaxReferences": {parameters.MaxReferences},
  "IncludeLineText": {parameters.IncludeLineText.ToString().ToLowerInvariant()},
  "CorrelationId": "{parameters.CorrelationId}"
}}
"""

            use content = new StringContent(json, Encoding.UTF8, "application/json")
            let! response = Client.PostAsync("/branch/annotate", content)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)

            let error = deserialize<GraceError> responseBody
            Assert.That(error.Error, Is.EqualTo("ReferenceTypes must not be null."))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Verifies the annotate older target reference includes local ancestors before newest references scenario.
    [<Test>]
    member _.AnnotateOlderTargetReferenceIncludesLocalAncestorsBeforeNewestReferences() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AnnotateWindow{Guid.NewGuid():N}"
            let relativePath = $"annotate/{Guid.NewGuid():N}/window.fs"
            let originalContent = $"let value = 1{Environment.NewLine}"

            let! branch, firstFileVersion, firstReferenceId =
                BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync repositoryId branch relativePath originalContent

            let! branch, secondFileVersion, secondReferenceId =
                BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync repositoryId branch relativePath originalContent

            let! _branch, _thirdFileVersion, _thirdReferenceId =
                BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync repositoryId branch relativePath $"let value = 2{Environment.NewLine}"

            let parameters = BranchServerTestHelpers.annotateParameters repositoryId branch secondFileVersion
            parameters.TargetReferenceId <- secondReferenceId
            parameters.MaxReferences <- 2

            let! response = Client.PostAsync("/branch/annotate", createJsonContent parameters)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody)

            let returnValue = deserialize<GraceReturnValue<BranchAnnotationDto>> responseBody
            let annotation = returnValue.ReturnValue

            Assert.That(
                annotation.SourceReferences
                |> Array.exists (fun sourceReference -> sourceReference.ReferenceId = firstReferenceId),
                Is.True
            )

            let firstReferenceSourceId = $"{firstReferenceId}"

            Assert.That(
                annotation.SourceRows
                |> Array.exists (fun sourceRow -> sourceRow.SourceReferenceId = firstReferenceSourceId),
                Is.True
            )
        }

    /// Verifies the annotate child rebase fetches parent history before based on promotion scenario.
    [<Test>]
    member _.AnnotateChildRebaseFetchesParentHistoryBeforeBasedOnPromotion() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let! parentWorkBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AnnotateParent{Guid.NewGuid():N}"
            let relativePath = $"annotate/{Guid.NewGuid():N}/parent-history.fs"
            let content = $"let inherited = 319{Environment.NewLine}"

            let! parentWithSave, fileVersion, parentSaveReferenceId =
                BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync repositoryId parentWorkBranch relativePath content

            let! parentWithPromotion = BranchServerTestHelpers.assignLatestSaveAsync repositoryId parentWithSave
            let! childBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentWithPromotion $"AnnotateParentHistory{Guid.NewGuid():N}"
            let! childBranch = BranchServerTestHelpers.rebaseBranchAsync repositoryId childBranch parentWithPromotion.LatestPromotion.ReferenceId
            let! childReferences = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{childBranch.BranchId}"

            let childRebaseReference =
                childReferences
                |> Array.filter (fun referenceDto -> referenceDto.ReferenceType = ReferenceType.Rebase)
                |> Array.maxBy (fun referenceDto -> referenceDto.CreatedAt)

            let parameters = BranchServerTestHelpers.annotateParameters repositoryId childBranch fileVersion
            parameters.TargetReferenceId <- childRebaseReference.ReferenceId

            parameters.ReferenceTypes <- [| ReferenceType.Save; ReferenceType.Promotion; ReferenceType.Rebase |]

            parameters.MaxReferences <- 10

            let! response = Client.PostAsync("/branch/annotate", createJsonContent parameters)
            let! responseBody = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody)

            let returnValue = deserialize<GraceReturnValue<BranchAnnotationDto>> responseBody
            let annotation = returnValue.ReturnValue
            let parentSaveSourceId = $"{parentSaveReferenceId}"

            Assert.That(
                annotation.SourceReferences
                |> Array.exists (fun sourceReference -> sourceReference.ReferenceId = parentSaveReferenceId),
                Is.True
            )

            Assert.That(
                annotation.SourceRows
                |> Array.exists (fun sourceRow -> sourceRow.SourceReferenceId = parentSaveSourceId),
                Is.True
            )
        }

    /// Verifies that each Branch setting command changes the setting that /branch/get then returns.
    [<Test>]
    member _.BranchSettingCommandsChangeTheSettingsBranchGetReturns() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"BranchSettings{Guid.NewGuid():N}"
            let branchId = $"{branch.BranchId}"

            let postOkAsync (route: string) (parameters: obj) =
                task {
                    let! response = Client.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{route}: {body}")
                }

            let featureRoutes: (string * (Branch.BranchDto -> bool)) list =
                [
                    "/branch/enableAutoRebase", (fun dto -> dto.AutoRebaseEnabled)
                    "/branch/enableCheckpoint", (fun dto -> dto.CheckpointEnabled)
                    "/branch/enableExternal", (fun dto -> dto.ExternalEnabled)
                    "/branch/enableTag", (fun dto -> dto.TagEnabled)
                ]

            for route, readSetting in featureRoutes do
                let! before = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                let target = not (readSetting before)
                let parameters = Parameters.Branch.EnableFeatureParameters()
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- branchId
                parameters.Enabled <- target
                parameters.CorrelationId <- generateCorrelationId ()

                do! postOkAsync route parameters
                let! after = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(readSetting after, Is.EqualTo(target), $"{route} sets the setting to {target}.")

            // The route takes the case name, as the CLI sends it; BranchPromotionMode.ToString() returns its full name.
            for promotionModeName, promotionMode in
                [
                    nameof BranchPromotionMode.GroupOnly, BranchPromotionMode.GroupOnly
                    nameof BranchPromotionMode.Hybrid, BranchPromotionMode.Hybrid
                ] do
                let parameters = Parameters.Branch.SetPromotionModeParameters()
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- branchId
                parameters.PromotionMode <- promotionModeName
                parameters.CorrelationId <- generateCorrelationId ()

                do! postOkAsync "/branch/setPromotionMode" parameters
                let! after = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(after.PromotionMode, Is.EqualTo(promotionMode))
        }

    /// Verifies that an invalid, empty or null promotion mode leaves a GroupOnly Branch unchanged and stores no event (Issue #1705).
    [<Test>]
    member _.RefusedPromotionModesLeaveAGroupOnlyBranchUnchanged() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"RefusedPromotionMode{Guid.NewGuid():N}"
            let branchId = $"{branch.BranchId}"

            /// Posts one promotion mode. A dictionary keeps a null value in the JSON, which a parameters object would leave out.
            let postPromotionModeAsync (promotionMode: string) =
                task {
                    let body = Dictionary<string, string>()
                    body["OwnerId"] <- ownerId
                    body["OrganizationId"] <- organizationId
                    body["RepositoryId"] <- repositoryId
                    body["BranchId"] <- branchId
                    body["PromotionMode"] <- promotionMode
                    body["CorrelationId"] <- generateCorrelationId ()

                    use! response = Client.PostAsync("/branch/setPromotionMode", createJsonContent body)
                    let! responseBody = response.Content.ReadAsStringAsync()
                    return response.StatusCode, responseBody
                }

            let! setStatus, setBody = postPromotionModeAsync (nameof BranchPromotionMode.GroupOnly)
            Assert.That(setStatus, Is.EqualTo(HttpStatusCode.OK), setBody)

            let! before = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            Assert.That(before.PromotionMode, Is.EqualTo(BranchPromotionMode.GroupOnly))
            let! eventsBefore = BranchServerTestHelpers.getBranchEventsAsync repositoryId branch.BranchId

            for description, promotionMode in
                [
                    "invalid", "Group"
                    "empty", String.Empty
                    "null", null
                ] do
                let! status, responseBody = postPromotionModeAsync promotionMode
                Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), $"{description}: {responseBody}")
                let error = deserialize<GraceError> responseBody
                Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.InvalidPromotionMode), description)

                let! after = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(after.PromotionMode, Is.EqualTo(BranchPromotionMode.GroupOnly), description)
                let! eventsAfter = BranchServerTestHelpers.getBranchEventsAsync repositoryId branch.BranchId
                Assert.That(eventsAfter.Length, Is.EqualTo(eventsBefore.Length), description)
        }

    /// Verifies that a Branch moved to a new parent records that parent and can rebase on the new parent's promotion.
    [<Test>]
    member _.UpdateParentBranchRecordsTheNewParentAndRebaseUsesItsPromotion() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"ParentChangeChild{Guid.NewGuid():N}"
            let! newParent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"ParentChangeParent{Guid.NewGuid():N}"

            // The new parent is fully set up, with promotions enabled and a promotion to rebase on, before any command
            // asks whether it allows promotions.
            let! newParentWithSave, _, _ =
                BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync
                    repositoryId
                    newParent
                    $"parent-change/{Guid.NewGuid():N}/file.txt"
                    "parent change"

            let! newParent = BranchServerTestHelpers.assignLatestSaveAsync repositoryId newParentWithSave
            Assert.That(newParent.PromotionEnabled, Is.True)
            Assert.That(newParent.LatestPromotion.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))
            Assert.That(branch.ParentBranchId, Is.EqualTo(mainBranch.BranchId))

            let parameters = Parameters.Branch.UpdateParentBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.NewParentBranchId <- $"{newParent.BranchId}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/updateParentBranch", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let! moved = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(moved.ParentBranchId, Is.EqualTo(newParent.BranchId))

            let! rebased = BranchServerTestHelpers.rebaseBranchAsync repositoryId moved newParent.LatestPromotion.ReferenceId
            Assert.That(rebased.ParentBranchId, Is.EqualTo(newParent.BranchId))
            Assert.That(rebased.BasedOn.ReferenceId, Is.EqualTo(newParent.LatestPromotion.ReferenceId))
        }

    /// Verifies that deleting a Branch records the deletion that /branch/get returns when deleted Branches are included.
    [<Test>]
    member _.DeleteMarksTheBranchDeleted() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"DeleteBranch{Guid.NewGuid():N}"
            Assert.That(branch.DeletedAt, Is.EqualTo(None))

            let parameters = Parameters.Branch.DeleteBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.DeleteReason <- "Branch delete route test"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/delete", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let getParameters = BranchServerTestHelpers.getBranchParameters repositoryId $"{branch.BranchId}"
            getParameters.IncludeDeleted <- true
            let! getResponse = Client.PostAsync("/branch/get", createJsonContent getParameters)
            let! getBody = getResponse.Content.ReadAsStringAsync()
            Assert.That(getResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), getBody)

            let deleted = (deserialize<GraceReturnValue<Branch.BranchDto>> getBody).ReturnValue

            Assert.That(deleted.BranchId, Is.EqualTo(branch.BranchId))
            Assert.That(deleted.DeletedAt.IsSome, Is.True)
            Assert.That(deleted.DeleteReason, Is.EqualTo("Branch delete route test"))
        }

    /// Verifies that a delete naming a new parent that does not exist fails validation and moves and deletes nothing (#1434).
    [<Test>]
    member _.DeleteWithAnUnknownNewParentFailsAndLeavesTheBranchAndItsChild() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"UnknownNewParentParent{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId parent
            let! child = BranchServerTestHelpers.createBranchAsync repositoryId parent $"UnknownNewParentChild{Guid.NewGuid():N}"
            let expectedError = BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist

            for newParentBranchId, newParentBranchName in
                [
                    String.Empty, $"MissingParent{Guid.NewGuid():N}"
                    $"{Guid.NewGuid()}", String.Empty
                ] do
                let! status, body =
                    BranchServerTestHelpers.deleteReassigningChildrenAsync repositoryId parent newParentBranchId newParentBranchName (generateCorrelationId ())

                Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), body)
                Assert.That(body, Does.Contain(expectedError), body)

                let! parentAfter = BranchServerTestHelpers.getBranchIncludingDeletedAsync repositoryId parent.BranchId
                Assert.That(parentAfter.DeletedAt, Is.EqualTo(None), "The Branch stays live.")

                let! childAfter = BranchServerTestHelpers.getBranchAsync repositoryId $"{child.BranchId}"
                Assert.That(childAfter.ParentBranchId, Is.EqualTo(parent.BranchId), "The child stays under the Branch.")
        }

    /// Verifies that a delete moves a child with more than three events to the named new parent and then deletes the
    /// Branch, leaving the child's References in place (#1434).
    [<Test>]
    member _.DeleteMovesAChildWithMoreThanThreeEventsToTheNamedNewParent() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"ReassignParent{Guid.NewGuid():N}"
            let! newParent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"ReassignNewParent{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId parent
            let! child = BranchServerTestHelpers.createBranchAsync repositoryId parent $"ReassignChild{Guid.NewGuid():N}"

            for route in
                [
                    "/branch/enableAutoRebase"
                    "/branch/enableCheckpoint"
                    "/branch/enableExternal"
                    "/branch/enableTag"
                ] do
                do! BranchServerTestHelpers.enableBranchFeatureAsync repositoryId child route (generateCorrelationId ())

            let! childEvents = BranchServerTestHelpers.getBranchEventsAsync repositoryId child.BranchId
            Assert.That(childEvents.Length, Is.GreaterThan(3), "The child has more than three events.")
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId child
            let! childReferencesBefore = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{child.BranchId}"
            Assert.That(childReferencesBefore, Is.Not.Empty)

            let! status, body =
                BranchServerTestHelpers.deleteReassigningChildrenAsync repositoryId parent String.Empty newParent.BranchName (generateCorrelationId ())

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)

            let! parentAfter = BranchServerTestHelpers.getBranchIncludingDeletedAsync repositoryId parent.BranchId
            Assert.That(parentAfter.DeletedAt.IsSome, Is.True, "The Branch is deleted.")

            let! childAfter = BranchServerTestHelpers.getBranchAsync repositoryId $"{child.BranchId}"
            Assert.That(childAfter.ParentBranchId, Is.EqualTo(newParent.BranchId), "The child is under the named new parent.")

            let! childReferencesAfter = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{child.BranchId}"

            Assert.That(
                childReferencesAfter |> Array.map (fun reference -> reference.ReferenceId),
                Is.EquivalentTo(childReferencesBefore |> Array.map (fun reference -> reference.ReferenceId)),
                "The child keeps its References."
            )
        }

    /// Verifies that when a requested child move fails, the delete fails and the Branch stays live with its References
    /// and child; a retry under a new CorrelationId, with no new parent named, moves the child to the Branch's own parent
    /// and deletes the Branch once (#1434).
    [<Test>]
    member _.DeleteKeepsTheBranchLiveWhenARequestedChildMoveFails() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"FailedMoveParent{Guid.NewGuid():N}"
            let! newParent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"FailedMoveNewParent{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId parent
            let! child = BranchServerTestHelpers.createBranchAsync repositoryId parent $"FailedMoveChild{Guid.NewGuid():N}"
            let reusedCorrelationId = generateCorrelationId ()

            // The child refuses a command whose CorrelationId one of its events already carries once it has more than
            // three events, so a delete under that CorrelationId cannot move it.
            for route, correlationId in
                [
                    "/branch/enableAutoRebase", generateCorrelationId ()
                    "/branch/enableCheckpoint", generateCorrelationId ()
                    "/branch/enableExternal", generateCorrelationId ()
                    "/branch/enableTag", reusedCorrelationId
                ] do
                do! BranchServerTestHelpers.enableBranchFeatureAsync repositoryId child route correlationId

            let! childEvents = BranchServerTestHelpers.getBranchEventsAsync repositoryId child.BranchId
            Assert.That(childEvents.Length, Is.GreaterThan(3), "The child has more than three events.")
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId parent
            let! parentReferencesBefore = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{parent.BranchId}"
            Assert.That(parentReferencesBefore, Is.Not.Empty)
            let! parentEventsBefore = BranchServerTestHelpers.getBranchEventsAsync repositoryId parent.BranchId

            let! status, body =
                BranchServerTestHelpers.deleteReassigningChildrenAsync repositoryId parent $"{newParent.BranchId}" String.Empty reusedCorrelationId

            Assert.That(status, Is.Not.EqualTo(HttpStatusCode.OK), body)
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.DuplicateCorrelationId))
            Assert.That(body, Does.Not.Contain($"{child.BranchId}"), "The failure must not disclose the child that did not move.")

            let! parentAfterFailure = BranchServerTestHelpers.getBranchIncludingDeletedAsync repositoryId parent.BranchId
            Assert.That(parentAfterFailure.DeletedAt, Is.EqualTo(None), "The Branch stays live.")
            let! parentEventsAfterFailure = BranchServerTestHelpers.getBranchEventsAsync repositoryId parent.BranchId
            Assert.That(parentEventsAfterFailure, Is.EqualTo(parentEventsBefore), "The failed delete records nothing on the Branch.")

            let! parentReferencesAfterFailure = BranchServerTestHelpers.getBranchReferencesAsync repositoryId $"{parent.BranchId}"

            Assert.That(
                parentReferencesAfterFailure
                |> Array.map (fun reference -> reference.ReferenceId),
                Is.EquivalentTo(parentReferencesBefore |> Array.map (fun reference -> reference.ReferenceId)),
                "The Branch keeps its References."
            )

            let! childAfterFailure = BranchServerTestHelpers.getBranchAsync repositoryId $"{child.BranchId}"
            Assert.That(childAfterFailure.ParentBranchId, Is.EqualTo(parent.BranchId), "The child stays under the Branch.")

            let! retryStatus, retryBody =
                BranchServerTestHelpers.deleteReassigningChildrenAsync repositoryId parent String.Empty String.Empty (generateCorrelationId ())

            Assert.That(retryStatus, Is.EqualTo(HttpStatusCode.OK), retryBody)

            let! parentAfterRetry = BranchServerTestHelpers.getBranchIncludingDeletedAsync repositoryId parent.BranchId
            Assert.That(parentAfterRetry.DeletedAt.IsSome, Is.True, "The retry deletes the Branch.")

            let! childAfterRetry = BranchServerTestHelpers.getBranchAsync repositoryId $"{child.BranchId}"
            Assert.That(childAfterRetry.ParentBranchId, Is.EqualTo(mainBranch.BranchId), "With no new parent named, the child moves to the Branch's parent.")

            let! parentEventsAfterRetry = BranchServerTestHelpers.getBranchEventsAsync repositoryId parent.BranchId

            // /branch/getEvents returns each event as JSON, so the count reads the union case, not the text.
            Assert.That(
                parentEventsAfterRetry
                |> Array.map deserialize<Branch.BranchEvent>
                |> Array.filter (fun branchEvent ->
                    match branchEvent.Event with
                    | Branch.BranchEventType.LogicalDeleted _ -> true
                    | _ -> false)
                |> Array.length,
                Is.EqualTo(1),
                "The Branch records one deletion."
            )

            // The deleted Branch's References follow it through the existing cascade (#1405).
            for reference in parentReferencesBefore do
                let! referenceAfterRetry = BranchServerTestHelpers.waitForReferenceDeletedAsync repositoryId parent.BranchId reference.ReferenceId

                Assert.That(
                    referenceAfterRetry.DeletedAt.IsSome,
                    Is.True,
                    $"The Branch's Reference {reference.ReferenceId} is deleted after the retry deletes the Branch."
                )
        }

    /// Verifies that when one of two requested child moves fails, the child that moved stays with the named new parent,
    /// and a retry with no new parent named moves only the child still under the Branch (#1434).
    [<Test>]
    member _.DeleteRetryLeavesAChildThatAlreadyMovedWithItsNewParent() =
        task {
            let repositoryId = repositoryIds[0]
            let! mainBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"PartialMoveParent{Guid.NewGuid():N}"
            let! newParent = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"PartialMoveNewParent{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId parent
            let! movedChild = BranchServerTestHelpers.createBranchAsync repositoryId parent $"PartialMoveMoved{Guid.NewGuid():N}"
            let! stuckChild = BranchServerTestHelpers.createBranchAsync repositoryId parent $"PartialMoveStuck{Guid.NewGuid():N}"
            let reusedCorrelationId = generateCorrelationId ()

            // Only the stuck child carries the delete's CorrelationId in an event, with more than three events, so only
            // its move under that CorrelationId fails.
            for route, correlationId in
                [
                    "/branch/enableAutoRebase", generateCorrelationId ()
                    "/branch/enableCheckpoint", generateCorrelationId ()
                    "/branch/enableExternal", generateCorrelationId ()
                    "/branch/enableTag", reusedCorrelationId
                ] do
                do! BranchServerTestHelpers.enableBranchFeatureAsync repositoryId stuckChild route correlationId

            let! stuckChildEvents = BranchServerTestHelpers.getBranchEventsAsync repositoryId stuckChild.BranchId
            Assert.That(stuckChildEvents.Length, Is.GreaterThan(3), "The stuck child has more than three events.")

            let! status, body =
                BranchServerTestHelpers.deleteReassigningChildrenAsync repositoryId parent $"{newParent.BranchId}" String.Empty reusedCorrelationId

            Assert.That(status, Is.Not.EqualTo(HttpStatusCode.OK), body)
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.DuplicateCorrelationId))
            Assert.That(body, Does.Not.Contain($"{stuckChild.BranchId}"), "The failure must not disclose the child that did not move.")
            Assert.That(body, Does.Not.Contain($"{movedChild.BranchId}"), "The failure does not name the child that moved.")

            let! parentAfterFailure = BranchServerTestHelpers.getBranchIncludingDeletedAsync repositoryId parent.BranchId
            Assert.That(parentAfterFailure.DeletedAt, Is.EqualTo(None), "The Branch stays live.")

            let! movedAfterFailure = BranchServerTestHelpers.getBranchAsync repositoryId $"{movedChild.BranchId}"
            Assert.That(movedAfterFailure.ParentBranchId, Is.EqualTo(newParent.BranchId), "The child that moved is under the named new parent.")

            let! stuckAfterFailure = BranchServerTestHelpers.getBranchAsync repositoryId $"{stuckChild.BranchId}"
            Assert.That(stuckAfterFailure.ParentBranchId, Is.EqualTo(parent.BranchId), "The child that did not move stays under the Branch.")

            let! retryStatus, retryBody =
                BranchServerTestHelpers.deleteReassigningChildrenAsync repositoryId parent String.Empty String.Empty (generateCorrelationId ())

            Assert.That(retryStatus, Is.EqualTo(HttpStatusCode.OK), retryBody)

            let! parentAfterRetry = BranchServerTestHelpers.getBranchIncludingDeletedAsync repositoryId parent.BranchId
            Assert.That(parentAfterRetry.DeletedAt.IsSome, Is.True, "The retry deletes the Branch.")

            let! movedAfterRetry = BranchServerTestHelpers.getBranchAsync repositoryId $"{movedChild.BranchId}"

            Assert.That(
                movedAfterRetry.ParentBranchId,
                Is.EqualTo(newParent.BranchId),
                "The child the first attempt moved stays with the new parent it was moved to."
            )

            let! stuckAfterRetry = BranchServerTestHelpers.getBranchAsync repositoryId $"{stuckChild.BranchId}"

            Assert.That(
                stuckAfterRetry.ParentBranchId,
                Is.EqualTo(mainBranch.BranchId),
                "With no new parent named, the remaining child moves to the Branch's parent."
            )
        }
