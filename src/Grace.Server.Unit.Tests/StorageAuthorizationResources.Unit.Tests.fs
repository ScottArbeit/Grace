namespace Grace.Server.Tests

open Grace.Server.Security
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open System.Security.Claims
open System.Threading.Tasks
open Grace.Shared
open Grace.Shared.Parameters
open Grace.Types.Authorization
open Grace.Types.Common
open NUnit.Framework
open System

/// Covers storage Authorization Resources behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type StorageAuthorizationResourcesTests() =
    let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")

    /// Builds file Version test data for the server unit storage Authorization Resources scenarios in this file.
    let fileVersion (relativePath: RelativePath) =
        let value = FileVersion()
        value.RelativePath <- relativePath
        value

    /// Asserts the path Resource condition so failures identify the violated server unit storage Authorization Resources invariant.
    let assertPathResource (expectedPath: RelativePath) resource =
        match resource with
        | Resource.Path(actualOwnerId, actualOrganizationId, actualRepositoryId, actualPath) ->
            Assert.That(actualOwnerId, Is.EqualTo(ownerId))
            Assert.That(actualOrganizationId, Is.EqualTo(organizationId))
            Assert.That(actualRepositoryId, Is.EqualTo(repositoryId))
            Assert.That(actualPath, Is.EqualTo(expectedPath))
        | other -> Assert.Fail($"Expected Resource.Path but received {other}.")

    /// Asserts the missing Download Scope condition so failures identify the violated server unit storage Authorization Resources invariant.
    let assertMissingDownloadScope (authorizedScope: RelativePath) =
        let parameters = Storage.GetContentBlockDownloadUriParameters()
        parameters.ContentBlockAddress <- "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
        parameters.AuthorizedScope <- authorizedScope

        let result = StorageAuthorizationResources.tryContentBlockDownloadResource "unit-test-correlation" ownerId organizationId repositoryId parameters

        match result with
        | Error error -> Assert.That(error.Error, Is.EqualTo("AuthorizedScope is required for ContentBlock manifest download authorization."))
        | Ok resource -> Assert.Fail($"Expected missing AuthorizedScope to be rejected but received {resource}.")

    /// Verifies that upload Metadata File Versions Map To Path Resources.
    [<Test>]
    member _.UploadMetadataFileVersionsMapToPathResources() =
        let parameters = Storage.GetUploadMetadataForFilesParameters()

        parameters.FileVersions <- [| fileVersion "src/app.fs"; fileVersion "docs/readme.md" |]

        let resources = StorageAuthorizationResources.uploadMetadataResources ownerId organizationId repositoryId parameters

        Assert.That(resources.Length, Is.EqualTo(2))
        assertPathResource "src/app.fs" resources[0]
        assertPathResource "docs/readme.md" resources[1]

    /// Verifies that upload Uri File Versions Map To Path Resources.
    [<Test>]
    member _.UploadUriFileVersionsMapToPathResources() =
        let parameters = Storage.GetUploadUriParameters()

        parameters.FileVersions <- [| fileVersion "src/upload.fs"; fileVersion "assets/icon.png" |]

        let resources = StorageAuthorizationResources.uploadUriResources ownerId organizationId repositoryId parameters

        Assert.That(resources.Length, Is.EqualTo(2))
        assertPathResource "src/upload.fs" resources[0]
        assertPathResource "assets/icon.png" resources[1]

    /// Verifies that download Uri Relative Path Maps To Single Path Resource.
    [<Test>]
    member _.DownloadUriRelativePathMapsToSinglePathResource() =
        let parameters = Storage.GetDownloadUriParameters()
        parameters.RelativePath <- "src/download.fs"

        let resource = StorageAuthorizationResources.downloadUriResource ownerId organizationId repositoryId parameters

        assertPathResource "src/download.fs" resource

    /// Verifies that content Block Upload Honors Explicit Authorized Scope.
    [<Test>]
    member _.ContentBlockUploadHonorsExplicitAuthorizedScope() =
        let parameters = Storage.GetContentBlockUploadUriParameters()
        parameters.ContentBlockAddress <- "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        parameters.AuthorizedScope <- "manifest/file.bin"

        let resource = StorageAuthorizationResources.contentBlockUploadResource ownerId organizationId repositoryId parameters

        assertPathResource "manifest/file.bin" resource

    /// Verifies that content Block Upload Falls Back To Content Block Object Key When Scope Is Blank.
    [<Test>]
    member _.ContentBlockUploadFallsBackToContentBlockObjectKeyWhenScopeIsBlank() =
        let parameters = Storage.GetContentBlockUploadUriParameters()
        parameters.ContentBlockAddress <- "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        parameters.AuthorizedScope <- "   "

        let resource = StorageAuthorizationResources.contentBlockUploadResource ownerId organizationId repositoryId parameters

        assertPathResource (StorageKeys.contentBlockObjectKey "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb") resource

    /// Verifies that content Block Download Uses Explicit Authorized Scope.
    [<Test>]
    member _.ContentBlockDownloadUsesExplicitAuthorizedScope() =
        let parameters = Storage.GetContentBlockDownloadUriParameters()
        parameters.ContentBlockAddress <- "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
        parameters.AuthorizedScope <- "manifest/download.bin"

        let result = StorageAuthorizationResources.tryContentBlockDownloadResource "unit-test-correlation" ownerId organizationId repositoryId parameters

        match result with
        | Ok resource -> assertPathResource "manifest/download.bin" resource
        | Error error -> Assert.Fail($"Expected explicit AuthorizedScope to create a path resource but received {error.Error}.")

    /// Verifies that content Block Download Rejects Missing Authorized Scope Before Path Resource Creation.
    [<Test>]
    member _.ContentBlockDownloadRejectsMissingAuthorizedScopeBeforePathResourceCreation() =
        assertMissingDownloadScope null
        assertMissingDownloadScope String.Empty
        assertMissingDownloadScope "   "

    /// Verifies that upload Session Storage Uses Authorized Scope.
    [<Test>]
    member _.UploadSessionStorageUsesAuthorizedScope() =
        let parameters = Storage.UploadSessionStorageParameters()
        parameters.AuthorizedScope <- "sessions/session-file.bin"

        let resource = StorageAuthorizationResources.uploadSessionResource ownerId organizationId repositoryId parameters

        assertPathResource "sessions/session-file.bin" resource

    /// Verifies that empty Upload File List Returns Empty Resource List.
    [<Test>]
    member _.EmptyUploadFileListReturnsEmptyResourceList() =
        let metadataParameters = Storage.GetUploadMetadataForFilesParameters()
        let uploadUriParameters = Storage.GetUploadUriParameters()

        let metadataResources = StorageAuthorizationResources.uploadMetadataResources ownerId organizationId repositoryId metadataParameters

        let uploadUriResources = StorageAuthorizationResources.uploadUriResources ownerId organizationId repositoryId uploadUriParameters

        Assert.That(metadataResources, Is.Empty)
        Assert.That(uploadUriResources, Is.Empty)

    /// Exercise the upload middleware with real role and path evaluation before the URL issuer runs.
    [<TestCase("assigned", false, "src/a", 200)>]
    [<TestCase("sibling", false, "src/a", 403)>]
    [<TestCase("missing", false, "src/a", 503)>]
    [<TestCase("unavailable", false, "src/a", 503)>]
    [<TestCase("deleted", false, "src/a", 403)>]
    [<TestCase("wrongOwner", false, "src/a", 403)>]
    [<TestCase("wrongOrganization", false, "src/a", 403)>]
    [<TestCase("wrongRepository", false, "src/a", 403)>]
    [<TestCase("wrongBranch", false, "src/a", 403)>]
    [<TestCase("invalid", true, "src/a", 403)>]
    [<TestCase("emptyGuid", true, "src/a", 403)>]
    [<TestCase("", false, "src/a", 403)>]
    [<TestCase("", true, "other/a", 200)>]
    [<TestCase("assigned", false, "src/private/a", 403)>]
    [<TestCase("", true, "src/private/a", 403)>]
    [<TestCase("assigned", false, "other/a", 403)>]
    [<NonParallelizable; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UploadScope(selection: string, contributor: bool, path: string, expected: int) =
        task {
            let assigned = Guid.NewGuid()

            let branch =
                match selection with
                | "sibling" -> string (Guid.NewGuid())
                | "invalid" -> "not-a-guid"
                | "emptyGuid" -> string Guid.Empty
                | "" -> ""
                | _ -> string assigned

            let grant scope role =
                {
                    Principal = { PrincipalType = PrincipalType.User; PrincipalId = "agent" }
                    Scope = scope
                    RoleId = role
                    Source = "test"
                    SourceDetail = None
                    CreatedAt = Utilities.getCurrentInstant ()
                }

            let grants =
                [
                    grant (Scope.Repository(ownerId, organizationId, repositoryId)) (if contributor then "RepositoryContributor" else "RepositoryReader")
                    grant (Scope.Branch(ownerId, organizationId, repositoryId, assigned)) "BranchWriter"
                ]

            let rule name permission : PathPermission = { Path = name; Permissions = ResizeArray([ { Claim = "team"; DirectoryPermission = permission } ]) }

            let evaluator =
                GracePermissionEvaluator(
                    (fun (scope, _) -> Task.FromResult(grants |> List.filter (fun g -> g.Scope = scope))),
                    (fun _ ->
                        Task.FromResult
                            [
                                rule "src" DirectoryPermission.Modify
                                rule "src/private" DirectoryPermission.NoAccess
                            ])
                )

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            let ctx = DefaultHttpContext()
            ctx.RequestServices <- services

            ctx.User <-
                ClaimsPrincipal(
                    ClaimsIdentity(
                        [
                            Claim(PrincipalMapper.GraceUserIdClaim, "agent")
                            Claim(PrincipalMapper.GraceClaim, "team")
                        ],
                        "test"
                    )
                )

            ctx.Items[Constants.CorrelationId] <- "upload"
            ctx.Items[nameof GraceIds] <- { GraceIds.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }
            ctx.Response.Body <- new IO.MemoryStream()
            ctx.Request.ContentType <- "application/json"
            ctx.Request.Body <- new IO.MemoryStream(Text.Json.JsonSerializer.SerializeToUtf8Bytes({| BranchId = branch |}))

            let paths =
                AuthorizationMiddleware.requiresPermissions Operation.PathWrite (fun _ ->
                    Task.FromResult
                        [
                            Resource.Path(ownerId, organizationId, repositoryId, "src/a")
                            Resource.Path(ownerId, organizationId, repositoryId, path)
                        ])

            // The caller has BranchWrite on the requested ID even when the recorded scope disagrees.
            // Leave References unset so a successful scope check cannot depend on a valid public projection.
            let checkScope _ branchId =
                let live =
                    { Grace.Types.Branch.BranchDto.Default with
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        BranchId = branchId
                        UpdatedAt = Some(Utilities.getCurrentInstant ())
                    }

                let recorded =
                    match selection with
                    | "missing" -> Grace.Types.Branch.BranchDto.Default
                    | "unavailable" -> invalidOp "Branch state unavailable"
                    | "deleted" -> { live with DeletedAt = live.UpdatedAt }
                    | "wrongOwner" -> { live with OwnerId = Guid.NewGuid() }
                    | "wrongOrganization" -> { live with OrganizationId = Guid.NewGuid() }
                    | "wrongRepository" -> { live with RepositoryId = Guid.NewGuid() }
                    | "wrongBranch" -> { live with BranchId = Guid.NewGuid() }
                    | _ -> live

                Grace.Actors.Branch.isLiveInScope recorded ownerId organizationId repositoryId branchId
                |> Task.FromResult

            let handler = StorageAuthorizationResources.requireUploadScope checkScope paths
            let mutable issued = false
            let previous = Grace.Server.ApplicationContext.loggerFactory

            try
                Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                let! _ =
                    handler
                        (fun c ->
                            issued <- true
                            Task.FromResult(Some c))
                        ctx

                ()
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previous

            Assert.That(ctx.Response.StatusCode, Is.EqualTo expected)
            Assert.That(issued, Is.EqualTo((expected = 200)))

            if issued && branch <> "" then
                let metadata = Grace.Server.Storage.createEventMetadata ctx "upload"
                Assert.That(metadata.Properties["BranchId"], Is.EqualTo branch)
        }
