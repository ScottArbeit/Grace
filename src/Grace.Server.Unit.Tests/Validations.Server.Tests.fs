namespace Grace.Server.Tests

open Grace.Types
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open FsUnit
open Microsoft.FSharp.Core
open NUnit.Framework
open System
open System.Threading.Tasks

/// Covers validations behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type Validations() =

    /// Verifies that valid Guid returns Ok.
    [<Test>]
    member this.``valid Guid returns Ok``() =
        let result = (Guid.isValidAndNotEmptyGuid "6fddb3c1-24c2-4e2e-8f57-98d0838c0c3f" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that empty string for guid returns Ok.
    [<Test>]
    member this.``empty string for guid returns Ok``() =
        let result = (Guid.isValidAndNotEmptyGuid "" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that invalid Guid returns Error.
    [<Test>]
    member this.``invalid Guid returns Error``() =
        let result = (Guid.isValidAndNotEmptyGuid "not a Guid" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that guid Empty returns Error.
    [<Test>]
    member this.``Guid Empty returns Error``() =
        let result = (Guid.isValidAndNotEmptyGuid (Guid.Empty.ToString()) TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that guid is not Guid Empty returns Ok.
    [<Test>]
    member this.``Guid is not Guid Empty returns Ok``() =
        let result = (Guid.isNotEmpty (Guid.NewGuid()) TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that guid is Guid Empty returns Error.
    [<Test>]
    member this.``Guid is Guid Empty returns Error``() =
        let result = (Guid.isNotEmpty Guid.Empty TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that positive number returns Ok.
    [<Test>]
    member this.``positive number returns Ok``() =
        let result = (Number.isPositiveOrZero 5.0 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that zero returns Ok.
    [<Test>]
    member this.``zero returns Ok``() =
        let result = (Number.isPositiveOrZero 0.0 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that negative number returns Error.
    [<Test>]
    member this.``negative number returns Error``() =
        let result = (Number.isPositiveOrZero (-5.0) TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that number within range returns Ok.
    [<Test>]
    member this.``number within range returns Ok``() =
        let result = (Number.isWithinRange 4 0 10 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that number not within range returns Error.
    [<Test>]
    member this.``number not within range returns Error``() =
        let result = (Number.isWithinRange 20 0 10 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that not empty string returns Ok.
    [<Test>]
    member this.``not empty string returns Ok``() =
        let result = (String.isNotEmpty "not empty" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that empty string returns Error.
    [<Test>]
    member this.``empty string returns Error``() =
        let result = (String.isNotEmpty "" TestError.TestFailed).Result
        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that valid SHA-256 hash returns Ok.
    [<Test>]
    member this.``valid SHA-256 hash returns Ok``() =
        let result = (String.isEmptyOrValidSha256Hash "67A1790DCA55B8803AD024EE28F616A284DF5DD7B8BA5F68B4B252A5E925AF79" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that sHA-256 prefix boundary values return Ok.
    [<Test>]
    member this.``SHA-256 prefix boundary values return Ok``() =
        let cases =
            [|
                "2 characters", "67"
                "64 characters", "67a1790dca55b8803ad024ee28f616a284df5dd7b8ba5f68b4b252a5e925af79"
                "uppercase lookup", "67A1790DCA55B8803AD024EE28F616A284DF5DD7B8BA5F68B4B252A5E925AF79"
            |]

        for caseName, hash in cases do
            let result = (String.isValidSha256HashPrefix hash TestError.TestFailed).Result

            Assert.That(result, Is.EqualTo(Common.okResult), caseName)

    /// Verifies that sHA-256 version hash requires lowercase full value.
    [<Test>]
    member this.``SHA-256 version hash requires lowercase full value``() =
        let valid =
            (String.isValidSha256VersionHash "67a1790dca55b8803ad024ee28f616a284df5dd7b8ba5f68b4b252a5e925af79" VersionHashError.InvalidSha256VersionHash)
                .Result

        let uppercase =
            (String.isValidSha256VersionHash "67A1790DCA55B8803AD024EE28F616A284DF5DD7B8BA5F68B4B252A5E925AF79" VersionHashError.InvalidSha256VersionHash)
                .Result

        let short = (String.isValidSha256VersionHash "67" VersionHashError.InvalidSha256VersionHash).Result

        Assert.That(Result.isOk valid, Is.True)
        Assert.That(Result.isError uppercase, Is.True)
        Assert.That(Result.isError short, Is.True)

    /// Verifies that empty string for SHA-256 value returns Ok.
    [<Test>]
    member this.``empty string for SHA-256 value returns Ok``() =
        let result = (String.isEmptyOrValidSha256Hash "" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that invalid SHA-256 hash returns Error.
    [<Test>]
    member this.``invalid SHA-256 hash returns Error``() =
        let result = (String.isValidSha256Hash "not a SHA-256 hash" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that invalid SHA-256 prefix values return Error.
    [<Test>]
    member this.``invalid SHA-256 prefix values return Error``() =
        let cases = [| "empty", ""; "one character", "6"; "non-hex", "not-a-sha-256-hash" |]

        for caseName, hash in cases do
            let result = (String.isValidSha256HashPrefix hash TestError.TestFailed).Result

            Assert.That(result, Is.EqualTo(Common.errorResult), caseName)

    /// Verifies that valid BLAKE3 prefix values return Ok.
    [<Test>]
    member this.``valid BLAKE3 prefix values return Ok``() =
        let cases =
            [|
                "2 characters", "af"
                "64 characters", "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f"
                "uppercase lookup", "AF1349B9F5F9A1A6A0404DEA36DCC9499BCB25C9ADCD1E8C76D9A8885F16A39F"
            |]

        for caseName, hash in cases do
            let result = (String.isValidBlake3HashPrefix hash VersionHashError.InvalidBlake3Hash).Result

            Assert.That(Result.isOk result, Is.True, caseName)

    /// Verifies that invalid BLAKE3 prefix values return Error.
    [<Test>]
    member this.``invalid BLAKE3 prefix values return Error``() =
        let cases = [| "empty", ""; "one character", "a"; "non-hex", "not-a-blake3-hash" |]

        for caseName, hash in cases do
            let result = (String.isValidBlake3HashPrefix hash VersionHashError.InvalidBlake3Hash).Result

            Assert.That(Result.isError result, Is.True, caseName)

    /// Verifies that empty string for optional BLAKE3 prefix returns Ok.
    [<Test>]
    member this.``empty string for optional BLAKE3 prefix returns Ok``() =
        let result = (String.isEmptyOrValidBlake3HashPrefix "" VersionHashError.InvalidBlake3Hash).Result

        Assert.That(Result.isOk result, Is.True)

    /// Verifies that bLAKE3 version hash requires lowercase full value.
    [<Test>]
    member this.``BLAKE3 version hash requires lowercase full value``() =
        let valid =
            (String.isValidBlake3VersionHash "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f" VersionHashError.InvalidBlake3Hash).Result

        let uppercase =
            (String.isValidBlake3VersionHash "AF1349B9F5F9A1A6A0404DEA36DCC9499BCB25C9ADCD1E8C76D9A8885F16A39F" VersionHashError.InvalidBlake3Hash).Result

        let empty = (String.isValidBlake3VersionHash "" VersionHashError.Blake3HashIsRequired).Result

        let short = (String.isValidBlake3VersionHash "af" VersionHashError.InvalidBlake3Hash).Result

        Assert.That(Result.isOk valid, Is.True)
        Assert.That(Result.isError uppercase, Is.True)
        Assert.That(Result.isError empty, Is.True)
        Assert.That(Result.isError short, Is.True)

    /// Verifies that valid names and hashes are rejected once a final newline is added, which .NET's `$` would let through (#1788).
    [<Test>]
    member this.``final newline makes a valid name or hash invalid``() =
        let sha256 = "67a1790dca55b8803ad024ee28f616a284df5dd7b8ba5f68b4b252a5e925af79"
        let blake3 = "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262"

        let cases =
            [
                "name", "acme", String.isValidGraceName
                "64-character name", String('a', 64), String.isValidGraceName
                "SHA-256 prefix", "67", String.isValidSha256HashPrefix
                "optional SHA-256 prefix", "67", String.isEmptyOrValidSha256HashPrefix
                "64-character SHA-256 prefix", sha256, String.isValidSha256HashPrefix
                "full SHA-256", sha256, String.isValidSha256VersionHash
                "BLAKE3 prefix", "af", String.isValidBlake3HashPrefix
                "optional BLAKE3 prefix", "af", String.isEmptyOrValidBlake3HashPrefix
                "64-character BLAKE3 prefix", blake3, String.isValidBlake3HashPrefix
                "full BLAKE3", blake3, String.isValidBlake3VersionHash
            ]

        Assert.Multiple(fun () ->
            for caseName, value, validate in cases do
                Assert.That((validate value TestError.TestFailed).Result, Is.EqualTo(Common.okResult), caseName)

                Assert.That((validate (value + "\n") TestError.TestFailed).Result, Is.EqualTo(Common.errorResult), $"{caseName} and a newline"))

    /// Verifies that string length less than max length returns Ok.
    [<Test>]
    member this.``string length less than max length returns Ok``() =
        let result = (String.maxLength "a string" 10 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that string length equal to max length returns Ok.
    [<Test>]
    member this.``string length equal to max length returns Ok``() =
        let result = (String.maxLength "a string" 8 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that string length greater than max length returns Error.
    [<Test>]
    member this.``string length greater than max length returns Error``() =
        let result = (String.maxLength "a string" 1 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that a null string returns the supplied error instead of throwing (#1762).
    [<Test>]
    member this.``null string for max length returns Error``() =
        let result = (String.maxLength null 10 TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that a null description is reported as missing, although building the array also runs the length check (#1762).
    [<Test>]
    member this.``null description is reported as required``() =
        task {
            let validations =
                [|
                    String.isNotEmpty null RepositoryError.DescriptionIsRequired
                    String.maxLength null 2048 RepositoryError.DescriptionIsTooLong
                |]

            let! firstError = Grace.Shared.Validation.Utilities.getFirstError validations

            Assert.That(firstError, Is.EqualTo(Some RepositoryError.DescriptionIsRequired))
        }

    /// Verifies that string is member of discriminated union returns Ok.
    [<Test>]
    member this.``string is member of discriminated union returns Ok``() =
        let result = (DiscriminatedUnion.isMemberOf<Common.ReferenceType, TestError> "Checkpoint" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that string is not member of discriminated union returns Error.
    [<Test>]
    member this.``string is not member of discriminated union returns Error``() =
        let result = (DiscriminatedUnion.isMemberOf<Common.ReferenceType, TestError> "Not a member" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that either id or name is provided returns Ok.
    [<Test>]
    member this.``either id or name is provided returns Ok``() =
        let result = (Input.eitherIdOrNameMustBeProvided "id" "" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that both id and name are provided returns Ok.
    [<Test>]
    member this.``both id and name are provided returns Ok``() =
        let result = (Input.eitherIdOrNameMustBeProvided "id" "name" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that neither id nor name is provided returns Error.
    [<Test>]
    member this.``neither id nor name is provided returns Error``() =
        let result = (Input.eitherIdOrNameMustBeProvided "" "" TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that non-empty list returns Ok.
    [<Test>]
    member this.``non-empty list returns Ok``() =
        let result = (Input.listIsNonEmpty [ 1; 2; 3 ] TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that empty list returns Error.
    [<Test>]
    member this.``empty list returns Error``() =
        let result = (Input.listIsNonEmpty [] TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that a null list returns the supplied error instead of throwing (#1762).
    [<Test>]
    member this.``null list returns Error``() =
        let result = (Input.listIsNonEmpty<Guid, TestError> null TestError.TestFailed).Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Extensions.MemoryCache
open Orleans.Runtime
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.Threading.Tasks

/// Exercises the real DirectoryVersion handlers' validation rejections without hosting Grace, Orleans, or Aspire.
///
/// Each test uses fresh owner, organization, and repository IDs, and records that repository as existing in the
/// shared memory cache, as the server does after a scope lookup, so validation never needs a Repository grain.
[<NonParallelizable>]
type SaveDirectoryVersionsValidationMessage() =
    let validSha256Hash = Sha256Hash(String.replicate 64 "a")
    let validBlake3Hash = Blake3Hash(String.replicate 64 "b")

    /// Creates fresh request scope IDs for one test.
    let newScope () =
        { GraceIds.Default with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = Guid.NewGuid() }
        |> fun ids ->
            { ids with
                OwnerIdString = $"{ids.OwnerId}"
                OrganizationIdString = $"{ids.OrganizationId}"
                RepositoryIdString = $"{ids.RepositoryId}"
                HasOwner = true
                HasOrganization = true
                HasRepository = true
            }

    /// Builds a directory version that passes every SaveDirectoryVersions validation in this scope.
    let validDirectoryVersion (scope: GraceIds) (relativePath: string) =
        DirectoryVersion.CreateWithHashes
            (Guid.NewGuid())
            scope.OwnerId
            scope.OrganizationId
            scope.RepositoryId
            (RelativePath relativePath)
            validSha256Hash
            validBlake3Hash
            (System.Collections.Generic.List<DirectoryVersionId>())
            (System.Collections.Generic.List<FileVersion>())
            0L

    /// Sends one JSON request to a route path through a real DirectoryVersion handler and returns the status and the
    /// response body. The correlation ID is placed in HttpContext.Items as CorrelationIdMiddleware does for a hosted
    /// request.
    let invokeForBody
        (user: System.Security.Claims.ClaimsPrincipal option)
        (scope: GraceIds)
        (correlationId: string)
        (path: string)
        (handler: Giraffe.Core.HttpHandler)
        (parameters: obj)
        =
        task {
            // ASP.NET Core sets the current activity in a hosted request; the shared result helpers expect one.
            use activity = new System.Diagnostics.Activity("save-directory-versions-validation-test")
            activity.Start() |> ignore

            let cacheKey = $"{Grace.Actors.Extensions.MemoryCache.repositoryIdPrefix}:{scope.OwnerId}:{scope.OrganizationId}:{scope.RepositoryId}"

            memoryCache.CreateRepositoryIdEntry scope.OwnerId scope.OrganizationId scope.RepositoryId Grace.Shared.Constants.MemoryCache.Exists

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            try
                let context = Microsoft.AspNetCore.Http.DefaultHttpContext()

                user |> Option.iter (fun caller -> context.User <- caller)

                context.RequestServices <- services
                context.Items[nameof GraceIds] <- scope
                context.Items[Grace.Shared.Constants.CorrelationId] <- correlationId
                context.Request.Method <- "POST"
                context.Request.Path <- Microsoft.AspNetCore.Http.PathString(path)
                context.Request.ContentType <- "application/json"
                context.Request.Body <- new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(serialize parameters))
                context.Response.Body <- new System.IO.MemoryStream()

                let! _ = handler (fun ctx -> Task.FromResult(Some ctx)) context

                context.Response.Body.Position <- 0L
                use reader = new System.IO.StreamReader(context.Response.Body)
                let! body = reader.ReadToEndAsync()
                return context.Response.StatusCode, body
            finally
                memoryCache.Remove(cacheKey)
        }

    /// Sends one JSON request like `invokeForBody`, and returns the status and the GraceError's text, correlation ID,
    /// and recorded request path.
    let invoke (scope: GraceIds) (correlationId: string) (path: string) (handler: Giraffe.Core.HttpHandler) (parameters: obj) =
        task {
            let! statusCode, body = invokeForBody None scope correlationId path handler parameters
            use document = System.Text.Json.JsonDocument.Parse body

            return
                statusCode,
                document.RootElement.GetProperty("Error").GetString(),
                document.RootElement.GetProperty("CorrelationId").GetString(),
                document.RootElement.GetProperty("Properties").GetProperty("Path").GetString()
        }

    /// Builds a SaveDirectoryVersions request holding the given entries, in order.
    let saveDirectoryVersionsParameters (scope: GraceIds) (correlationId: string) (directoryVersions: DirectoryVersion seq) =
        let parameters = Grace.Shared.Parameters.DirectoryVersion.SaveDirectoryVersionsParameters()
        parameters.OwnerId <- scope.OwnerIdString
        parameters.OrganizationId <- scope.OrganizationIdString
        parameters.RepositoryId <- scope.RepositoryIdString
        parameters.CorrelationId <- correlationId
        parameters.DirectoryVersions.AddRange(directoryVersions)
        parameters

    /// Sends a SaveDirectoryVersions request holding the given entries, in order.
    let saveDirectoryVersions (scope: GraceIds) (correlationId: string) (directoryVersions: DirectoryVersion seq) =
        invoke
            scope
            correlationId
            "/directory/saveDirectoryVersions"
            Grace.Server.DirectoryVersion.SaveDirectoryVersions
            (saveDirectoryVersionsParameters scope correlationId directoryVersions)

    /// Asserts a 400 whose GraceError text is exactly the expected message, carrying the request's correlation ID and path.
    let assertRejected
        (expectedCorrelationId: string)
        (expectedPath: string)
        (expected: string)
        (statusCode: int, error: string, correlationId: string, path: string)
        =
        Assert.That(statusCode, Is.EqualTo(400), error)
        Assert.That(error, Is.EqualTo(expected))
        Assert.That(correlationId, Is.EqualTo(expectedCorrelationId))
        Assert.That(path, Is.EqualTo(expectedPath))

    /// Verifies that a rejected save names the first failing entry, by index and field, when a later entry also fails.
    [<Test>]
    member _.``rejected save names the first failing entry and field``() =
        task {
            let scope = newScope ()
            let valid = validDirectoryVersion scope "src"
            let invalidSha256Hash = validDirectoryVersion scope "."
            invalidSha256Hash.Sha256Hash <- Sha256Hash "not-a-sha-256-hash"
            let laterInvalidId = validDirectoryVersion scope "docs"
            laterInvalidId.DirectoryVersionId <- DirectoryVersionId.Empty

            let correlationId = generateCorrelationId ()

            let! response = saveDirectoryVersions scope correlationId [ valid; invalidSha256Hash; laterInvalidId ]

            assertRejected
                correlationId
                "/directory/saveDirectoryVersions"
                $"DirectoryVersions[1].Sha256Hash (RelativePath \".\", DirectoryVersionId {invalidSha256Hash.DirectoryVersionId}): {DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidSha256Hash}"
                response
        }

    /// Verifies that when one entry has several bad fields, the error names the field the route checks first, and
    /// that quotes and newlines in the caller's path stay escaped on one line.
    [<Test>]
    member _.``rejected save names the first failing field within an entry``() =
        task {
            let scope = newScope ()
            let entry = validDirectoryVersion scope "docs/\"quoted\"\nnext"
            entry.DirectoryVersionId <- DirectoryVersionId.Empty
            entry.Sha256Hash <- Sha256Hash "not-a-sha-256-hash"

            let correlationId = generateCorrelationId ()
            let! response = saveDirectoryVersions scope correlationId [ entry ]

            assertRejected
                correlationId
                "/directory/saveDirectoryVersions"
                $"DirectoryVersions[0].DirectoryVersionId (RelativePath \"docs/\\\"quoted\\\"\\nnext\", DirectoryVersionId {DirectoryVersionId.Empty}): {DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidDirectoryVersionId}"
                response
        }

    /// Verifies that other DirectoryVersion routes keep the plain validation message.
    [<Test>]
    member _.``directory version create keeps the plain validation message``() =
        task {
            let scope = newScope ()
            let directoryVersion = validDirectoryVersion scope "."
            directoryVersion.DirectoryVersionId <- DirectoryVersionId.Empty

            let parameters = Grace.Shared.Parameters.DirectoryVersion.CreateParameters()
            parameters.OwnerId <- scope.OwnerIdString
            parameters.OrganizationId <- scope.OrganizationIdString
            parameters.RepositoryId <- scope.RepositoryIdString
            parameters.DirectoryVersionId <- $"{directoryVersion.DirectoryVersionId}"
            parameters.DirectoryVersion <- directoryVersion
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = invoke scope parameters.CorrelationId "/directory/create" Grace.Server.DirectoryVersion.Create (box parameters)

            assertRejected
                parameters.CorrelationId
                "/directory/create"
                (DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidDirectoryVersionId)
                response
        }

    /// #1158: when a DirectoryVersion's grain call fails, as a reload after a write of unknown outcome can, the save
    /// fails so the caller retries it. It never answers that the entry was uploaded.
    [<Test>]
    [<Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``a DirectoryVersion whose grain call fails fails the save``() =
        task {
            let scope = newScope ()
            let entry = validDirectoryVersion scope "src"
            let correlationId = generateCorrelationId ()
            let existsCalls = ref 0

            let directoryVersion =
                Grace.Server.Tests.ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Exists" ->
                        existsCalls.Value <- existsCalls.Value + 1
                        box (Task.FromException<bool>(TimeoutException "The DirectoryVersion's reload failed."))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let repository =
                Grace.Server.Tests.ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { Grace.Types.Repository.RepositoryDto.Default with RepositoryId = scope.RepositoryId })
                    | name -> failwith $"Unexpected Repository call {name}.")

            let library =
                Grace.Server.Tests.ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryLibraryActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetCatalog" ->
                        box (Task.FromResult(Grace.Types.Library.LibraryCatalogDto.CreateInitial(scope.RepositoryId, getCurrentInstant (), "user:test")))
                    | name -> failwith $"Unexpected RepositoryLibrary call {name}.")

            // Satisfy the staging policy so the handler reaches the failing DirectoryVersion call.
            let branchId = Guid.NewGuid()
            let parameters = saveDirectoryVersionsParameters scope correlationId [ entry ]
            parameters.BranchId <- string branchId

            let identity = System.Security.Claims.ClaimsIdentity([ System.Security.Claims.Claim("grace_user_id", "save-writer") ], "test")

            let caller = System.Security.Claims.ClaimsPrincipal(identity)

            let branch =
                { Grace.Types.Branch.BranchDto.Default with
                    BranchId = branchId
                    OwnerId = scope.OwnerId
                    OrganizationId = scope.OrganizationId
                    RepositoryId = scope.RepositoryId
                }

            let assignment: Grace.Types.Authorization.RoleAssignment =
                {
                    Principal = { PrincipalType = Grace.Types.Authorization.PrincipalType.User; PrincipalId = "save-writer" }
                    Scope = Grace.Types.Authorization.Scope.Repository(scope.OwnerId, scope.OrganizationId, scope.RepositoryId)
                    RoleId = "RepositoryContributor"
                    Source = "test"
                    SourceDetail = None
                    CreatedAt = Grace.Shared.Utilities.getCurrentInstant ()
                }

            let grainFactory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IAccessControlActor> then
                        let actor =
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IAccessControlActor>(fun _ _ -> box (Task.FromResult [ assignment ]))

                        box (
                            ActorTestHarness.turnGated<IGatedAccessControlActor>
                                (SimulatedGrainTurns("access", TimeSpan.FromSeconds 30.0))
                                (GrainId.Create(GrainType.Create("access"), string key))
                                actor
                        )
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryPermissionActor> then
                        let actor =
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryPermissionActor>(fun _ _ ->
                                box (Task.FromResult List.empty<PathPermission>))

                        box (
                            ActorTestHarness.turnGated<IGatedRepositoryPermissionActor>
                                (SimulatedGrainTurns("paths", TimeSpan.FromSeconds 30.0))
                                (GrainId.Create(GrainType.Create("paths"), string key))
                                actor
                        )
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        let actor =
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor>(fun methodInfo _ ->
                                match methodInfo.Name with
                                | "Get" -> box (Task.FromResult branch)
                                | name -> failwith $"Unexpected Branch call {name}.")

                        box (
                            ActorTestHarness.turnGated<IGatedBranchActor>
                                (SimulatedGrainTurns("branch", TimeSpan.FromSeconds 5.0))
                                (GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId)))
                                actor
                        )
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        let directoryVersionId = unbox<Guid> key

                        box (
                            Grace.Server.Tests.ActorTestHarness.turnGated<Grace.Server.Tests.IGatedDirectoryVersionActor>
                                (Grace.Server.Tests.SimulatedGrainTurns($"directoryversion/{directoryVersionId:N}", TimeSpan.FromSeconds 5.0))
                                (Orleans.Runtime.GrainId.Create(
                                    Orleans.Runtime.GrainType.Create("directoryversion"),
                                    Orleans.Runtime.GrainIdKeyExtensions.CreateGuidKey(directoryVersionId)
                                ))
                                directoryVersion
                        )
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor> then
                        box repository
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryLibraryActor> then
                        box library
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let response = ref (0, "")

            do!
                Grace.Server.Tests.ActorTestHarness.withActorContext grainFactory (fun () ->
                    task {
                        let! answered =
                            invokeForBody
                                (Some caller)
                                scope
                                correlationId
                                "/directory/saveDirectoryVersions"
                                Grace.Server.DirectoryVersion.SaveDirectoryVersions
                                parameters

                        response.Value <- answered
                    })

            let statusCode, body = response.Value
            Assert.That(existsCalls.Value, Is.EqualTo 1, $"The save should reach the DirectoryVersion. Received {statusCode}: {body}")
            Assert.That(statusCode, Is.Not.EqualTo 200, $"The save answered {statusCode}: {body}")
            use document = System.Text.Json.JsonDocument.Parse body

            let error = document.RootElement.GetProperty("Error").GetString()

            Assert.That(error, Does.Contain $"DirectoryVersion 'src' ({entry.DirectoryVersionId}) wasn't saved; retry the save.")
        }

/// DirectoryVersion membership validation for POST /diff/populate.
[<Parallelizable(ParallelScope.All)>]
type DiffPopulateRepositoryBinding() =

    /// Builds a DirectoryVersion actor read recorded under the given Repository.
    let directoryVersionDtoIn (repositoryId: Grace.Types.Common.RepositoryId) (directoryVersionId: Grace.Types.Common.DirectoryVersionId) =
        let directoryVersion = Grace.Types.Common.DirectoryVersion()
        directoryVersion.DirectoryVersionId <- directoryVersionId
        directoryVersion.RepositoryId <- repositoryId
        { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directoryVersion }

    /// Verifies that a DirectoryVersion recorded under the authorized Repository is accepted.
    [<Test>]
    member _.``directory version in the authorized repository is accepted``() =
        let repositoryId = Guid.NewGuid()
        let directoryVersionId = Guid.NewGuid()

        let accepted =
            Grace.Server.Validations.DirectoryVersion.isDirectoryVersionInRepository
                repositoryId
                directoryVersionId
                (directoryVersionDtoIn repositoryId directoryVersionId)

        Assert.That(accepted, Is.True)

namespace Grace.Server.Tests

open Giraffe
open Grace.Shared.Utilities
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading.Tasks

/// A Diff grain reference that Orleans can identify, for the stub Diff grain below.
type IIdentifiedDiffActor =
    inherit Grace.Actors.Interfaces.IDiffActor
    inherit IGrainBase

/// #1243: `POST /diff/populate` through the real handler, with stub DirectoryVersion and Diff grains that all belong to
/// the authorized Repository, answers the normal 200 envelope. The handler reaches grains through the process-wide
/// grain factory, so this runs in the grain test process.
[<NonParallelizable>]
type DiffPopulateComposition() =

    let ownerId = Guid.Parse("12430000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("12430000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("12430000-0000-4000-8000-000000000003")
    let directoryVersionId1 = Guid.Parse("12430000-0000-4000-8000-000000000011")
    let directoryVersionId2 = Guid.Parse("12430000-0000-4000-8000-000000000012")
    let correlationId = "diff-populate-composition"

    /// A DirectoryVersion grain stub whose Get reads as recorded under the authorized Repository.
    let directoryVersion (directoryVersionId: DirectoryVersionId) (calls: List<string>) =
        ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor>(fun methodInfo _ ->
            calls.Add $"DirectoryVersion.{methodInfo.Name}"

            match methodInfo.Name with
            | "Get" ->
                let recorded = DirectoryVersion()
                recorded.DirectoryVersionId <- directoryVersionId
                recorded.OwnerId <- ownerId
                recorded.OrganizationId <- organizationId
                recorded.RepositoryId <- repositoryId

                box (Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = recorded })
            | name -> failwith $"Unexpected DirectoryVersion call {name}.")

    /// A Diff grain stub whose Compute answers with the given result for this call's correlation id.
    let diff (compute: CorrelationId -> Result<string, GraceError> option) (calls: List<string>) =
        ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDiffActor>(fun methodInfo arguments ->
            calls.Add $"Diff.{methodInfo.Name}"

            match methodInfo.Name with
            | "Compute" -> box (Task.FromResult(compute (unbox<string> arguments[1])))
            | name -> failwith $"Unexpected Diff call {name}.")

    /// The Diff grain's Compute result when it populated the diff for the authorized Repository.
    let populatedForAuthorizedRepository (_: CorrelationId) : Result<string, GraceError> option = Some(Ok "DiffActor.Compute: populated.")

    /// Give each root a distinct live Reference. An unavailable check on the second root must stop Compute.
    let bindRoots (context: HttpContext) unavailable =
        let reads: Grace.Server.DirectoryVersion.ReachabilityReads =
            {
                CallerUserId = None
                ReadParents = fun _ -> Task.FromResult Array.empty
                ScanReferences =
                    fun ids _ visit ->
                        ids
                        |> Array.map (fun id -> { Grace.Types.Reference.ReferenceDto.Default with ReferenceId = Guid.NewGuid(); DirectoryId = id })
                        |> visit
                ConfirmPath =
                    fun row ->
                        if unavailable && row.DirectoryId = directoryVersionId2 then
                            Grace.Server.Security.AuthorizationMiddleware.failVisibilityCheck
                                context
                                Grace.Types.Authorization.Operation.BranchRead
                                (Grace.Types.Authorization.Resource.Repository(ownerId, organizationId, repositoryId))
                                (TimeoutException "permission store detail")

                        Task.FromResult(row.DirectoryId = directoryVersionId1 || row.DirectoryId = directoryVersionId2)
                HasRepositoryAdministration = fun () -> failwith "Unexpected RepositoryAdmin check."
                BranchScopeCandidates = fun () -> failwith "Unexpected Branch role lookup."
            }

        Grace.Server.DirectoryVersion.bindRequestReachability context repositoryId reads (Grace.Actors.Services.DirectoryVersionReachabilityWork())
        |> ignore

    /// Runs POST /diff/populate through the real handler for two DirectoryVersions of the authorized Repository, with
    /// the Diff grain answering Compute as given. Returns the status code, the response body, and the grain calls made.
    let runPopulate unavailable (compute: CorrelationId -> Result<string, GraceError> option) =
        task {
            let calls = List<string>()
            let turns = SimulatedGrainTurns("diff-populate", TimeSpan.FromSeconds 30.0)

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    let grainKey = $"{key}"

                    if grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        let grainId = GrainId.Create(GrainType.Create("directoryversion"), grainKey)

                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns grainId (directoryVersion (unbox<Guid> key) calls))
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IDiffActor> then
                        let grainId = GrainId.Create(GrainType.Create("diff"), grainKey)
                        box (ActorTestHarness.turnGated<IIdentifiedDiffActor> turns grainId (diff compute calls))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let observed = ref None

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        use activity = new Diagnostics.Activity("diff-populate-composition")
                        activity.Start() |> ignore

                        use services =
                            ServiceCollection()
                                .AddGiraffe()
                                .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                                .BuildServiceProvider()

                        let parameters = Grace.Shared.Parameters.Diff.PopulateParameters()
                        parameters.OwnerId <- $"{ownerId}"
                        parameters.OrganizationId <- $"{organizationId}"
                        parameters.RepositoryId <- $"{repositoryId}"
                        parameters.DirectoryVersionId1 <- directoryVersionId1
                        parameters.DirectoryVersionId2 <- directoryVersionId2
                        parameters.CorrelationId <- correlationId

                        let context = DefaultHttpContext()
                        context.RequestServices <- services
                        context.Request.Method <- "POST"
                        context.Request.Path <- PathString "/diff/populate"
                        context.Request.ContentType <- "application/json"
                        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
                        context.Response.Body <- new MemoryStream()
                        context.Items[Grace.Shared.Constants.CorrelationId] <- correlationId

                        context.Items[nameof GraceIds] <-
                            { GraceIds.Default with
                                OwnerId = ownerId
                                OwnerIdString = $"{ownerId}"
                                OrganizationId = organizationId
                                OrganizationIdString = $"{organizationId}"
                                RepositoryId = repositoryId
                                RepositoryIdString = $"{repositoryId}"
                                CorrelationId = correlationId
                                HasOwner = true
                                HasOrganization = true
                                HasRepository = true
                            }

                        let previous = Grace.Server.ApplicationContext.loggerFactory

                        try
                            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
                            bindRoots context unavailable
                            let! _ = Grace.Server.Diff.Populate (fun ctx -> Task.FromResult(Some ctx)) context
                            ()
                        finally
                            Grace.Server.ApplicationContext.loggerFactory <- previous

                        context.Response.Body.Position <- 0L
                        use reader = new StreamReader(context.Response.Body)
                        let! body = reader.ReadToEndAsync()
                        observed.Value <- Some(context.Response.StatusCode, body)
                    }
                    :> Task)

            let statusCode, body = observed.Value.Value
            return statusCode, body, calls
        }

    /// A populate for two DirectoryVersions of the authorized Repository answers 200 with the envelope the SDK reads:
    /// GraceReturnValue<string> whose ReturnValue is the Diff grain's message (#1243).
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PopulateForTheAuthorizedRepositoryAnswersTheNormalEnvelope() =
        task {
            let! statusCode, body, calls = runPopulate false populatedForAuthorizedRepository
            use document = Text.Json.JsonDocument.Parse body
            let properties = document.RootElement.GetProperty("Properties")

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK), body)

                    // Read the body the way Grace.SDK's Diff.Populate does.
                    let sdkReturnValue = Text.Json.JsonSerializer.Deserialize<GraceReturnValue<string>>(body, Grace.Shared.Constants.JsonSerializerOptions)

                    Assert.That(sdkReturnValue.ReturnValue, Is.EqualTo("DiffActor.Compute: populated."), body)

                    Assert.That(properties.GetProperty("DirectoryVersionId1").GetString(), Is.EqualTo($"{directoryVersionId1}"))

                    Assert.That(properties.GetProperty("DirectoryVersionId2").GetString(), Is.EqualTo($"{directoryVersionId2}"))

                    Assert.That(
                        calls |> Seq.sort |> Seq.toArray,
                        Is.EqualTo(
                            [| "DirectoryVersion.Get"; "DirectoryVersion.Get"; "Diff.Compute" |]
                            |> Array.sort
                        )
                    ))
            )
        }

    /// When the Diff grain's Compute fails for the authorized Repository, populate answers the declared 500 with the
    /// grain's GraceError, not a 200 envelope wrapping the error (#1243).
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PopulateWhoseComputeFailsAnswersServerError() =
        task {
            let failed callCorrelationId = Some(Error(GraceError.Create "Exception while creating diff." callCorrelationId))

            let! statusCode, body, _ = runPopulate false failed

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(statusCode, Is.EqualTo(StatusCodes.Status500InternalServerError), body)

                    let graceError = Text.Json.JsonSerializer.Deserialize<GraceError>(body, Grace.Shared.Constants.JsonSerializerOptions)

                    Assert.That(graceError.Error, Is.EqualTo("Exception while creating diff."), body))
            )
        }

    /// The actor can refuse stale cache state even when both request directories validate.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RefusedDiffAnswersMissingDirectory() =
        task {
            let! statusCode, body, calls = runPopulate false (fun _ -> None)
            Assert.That(calls, Does.Contain "Diff.Compute")
            Assert.That(statusCode, Is.EqualTo(StatusCodes.Status400BadRequest), body)
        }

    /// Permission evaluation failed before Compute. The caller gets the retryable error without storage details.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UnavailableSecondRootAnswersServiceUnavailable() =
        task {
            let! statusCode, body, calls = runPopulate true populatedForAuthorizedRepository
            Assert.That(statusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable), body)
            Assert.That(calls, Does.Not.Contain "Diff.Compute")
            let error = Text.Json.JsonSerializer.Deserialize<GraceError>(body, Grace.Shared.Constants.JsonSerializerOptions)
            Assert.That(error.Error, Is.EqualTo Grace.Server.Security.PermissionEvaluation.UnavailableMessage)
            Assert.That(body, Does.Not.Contain "permission store detail")
        }

/// Exercises the real Diff actor with stored state and directory reads under test control.
[<NonParallelizable>]
type DiffOwnershipTests() =
    let first = Guid.NewGuid()
    let second = Guid.NewGuid()
    let repositoryId = Guid.NewGuid()
    let other = Guid.NewGuid()
    let correlationId = "diff-ownership"
    let ownerId = Guid.NewGuid()
    let organizationId = Guid.NewGuid()

    /// Reuse the stored Diff across activations and let the test control reminder acknowledgement.
    let runScenarioWithCacheDays cacheDays configureRoot cached foreignId incompleteId (create: Grace.Types.Reminder.ReminderDto -> Task) verify =
        let document = StoredGrainDocument<Grace.Types.Diff.DiffDto>(box, unbox, (fun () -> Grace.Types.Diff.DiffDto.Default))

        document.Document <-
            cached
            |> Option.map (fun id -> box { Grace.Types.Diff.DiffDto.Default with RepositoryId = id; DirectoryVersionId1 = first; DirectoryVersionId2 = second })

        let turns = SimulatedGrainTurns("diff-input", TimeSpan.FromSeconds 30.)

        let factory =
            ActorTestHarness.grainFactory (fun grainInterface key ->
                if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor> then
                    ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryActor>(fun _ _ ->
                        let repository =
                            { Grace.Types.Repository.RepositoryDto.Default with
                                OwnerId = ownerId
                                OrganizationId = organizationId
                                RepositoryId = repositoryId
                                DiffCacheDays = cacheDays
                                ObjectStorageProvider = ObjectStorageProvider.Unknown
                            }

                        box (Task.FromResult repository))
                    |> box
                elif grainInterface = typeof<Grace.Actors.Interfaces.IReminderActor> then
                    ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReminderActor>(fun methodInfo arguments ->
                        match methodInfo.Name with
                        | "Create" -> box (create (unbox arguments[0]))
                        | name -> failwith $"Unexpected Reminder call {name}")
                    |> box
                elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                    let id = unbox<Guid> key
                    let root = DirectoryVersion()
                    root.DirectoryVersionId <- id
                    root.RepositoryId <- if id = foreignId then other else repositoryId
                    root.RelativePath <- RelativePath "/"

                    if id = incompleteId then
                        root.Directories.Add(Guid.NewGuid())

                    configureRoot root
                    let dto = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }

                    let target =
                        ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor>(fun methodInfo _ ->
                            match methodInfo.Name with
                            | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Orleans.Concurrency.Immutable [| dto |]))
                            | name -> failwith $"Unexpected directory call {name}")

                    box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns (GrainId.Create("directoryversion", string id)) target)
                else
                    failwith $"Unexpected grain {grainInterface.Name}")

        /// Start a fresh activation from the last committed write.
        let activate onDeactivate =
            task {
                let grain = Grace.Actors.Diff.DiffActor(document.Activate())
                let key = Grace.Actors.Extensions.ActorProxy.Diff.GetPrimaryKey first second
                let grainId = GrainId.Create("diff", key)
                ActorTestHarness.attachGrain grain grainId factory onDeactivate
                do! grain.OnActivateAsync System.Threading.CancellationToken.None
                return grain :> Grace.Actors.Interfaces.IDiffActor
            }

        ActorTestHarness.withActorContext factory (fun () ->
            let work: Task<unit> = verify document activate
            work :> Task)

    /// Use the Repository default unless the scenario checks a specific retention period.
    let runScenario = runScenarioWithCacheDays Grace.Types.Repository.RepositoryDto.Default.DiffCacheDays

    /// Refuse every write in the ownership and input validation cases.
    let runWithRoots configureRoot cached foreignId incompleteId (expectedWrites: int) verify =
        let mutable reminders = 0

        /// Allow a scheduled cleanup to reach the simulated write.
        let create _ =
            reminders <- reminders + 1
            Task.CompletedTask

        runScenario configureRoot cached foreignId incompleteId create (fun document activate ->
            task {
                let mutable attempts = 0

                document.BeforeCommit <-
                    fun _ ->
                        attempts <- attempts + 1
                        failwith "Simulated Diff write failure"

                let! actor = activate ignore
                do! verify actor
                Assert.That(attempts, Is.EqualTo(expectedWrites))
                Assert.That(reminders, Is.EqualTo(expectedWrites))
            })

    /// Use empty roots for ownership, completeness and persistence checks.
    let run cached foreignId incompleteId expectedWrites verify = runWithRoots ignore cached foreignId incompleteId expectedWrites verify

    /// The unknown provider cannot supply a read URI for a changed text file. No storage request leaves the process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FirstFileReadFailureReportsBothDirectoryVersionIds() =
        /// Give each root a different version of the same text file.
        let addFile (root: DirectoryVersion) =
            root.RelativePath <- Grace.Shared.Constants.RootDirectoryPath
            let hash = String((if root.DirectoryVersionId = first then 'a' else 'b'), 64)
            root.Files.Add(FileVersion.CreateWithHashes "changed.txt" hash hash String.Empty false 1L)

        runWithRoots addFile None Guid.Empty Guid.Empty 0 (fun actor ->
            task {
                let id1, id2 = min first second, max first second
                use activity = (new Diagnostics.Activity("Diff.Compute")).Start()
                use output = new StringWriter()
                let previous = Console.Out

                try
                    Console.SetOut(output)
                    let! result = actor.Compute repositoryId correlationId
                    Assert.That(result |> Option.exists Result.isError, Is.True)
                finally
                    Console.SetOut(previous)

                use scope = Assert.EnterMultipleScope()
                Assert.That(activity.Status, Is.EqualTo(Diagnostics.ActivityStatusCode.Error))
                Assert.That(output.ToString(), Does.Contain($"directoryVersionId1: {id1}; directoryVersionId2: {id2}"))
                Assert.That(activity.GetTagItem("directoryVersionId1"), Is.EqualTo(string id1))
                Assert.That(activity.GetTagItem("directoryVersionId2"), Is.EqualTo(string id2))
            })

    /// Either foreign root must stop the comparison before persistence.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RejectForeignRoot(foreignFirst: bool) =
        run None (if foreignFirst then first else second) Guid.Empty 0 (fun actor ->
            task {
                let! result = actor.Compute repositoryId correlationId
                Assert.That(result.IsNone, Is.True)
            })

    /// An omitted child must fail the comparison before it can invent additions or deletions.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RejectIncompleteTree(incompleteFirst: bool) =
        run None Guid.Empty (if incompleteFirst then first else second) 0 (fun actor ->
            task {
                let! result = actor.Compute repositoryId correlationId
                Assert.That(result |> Option.exists Result.isError, Is.True)
            })

    /// Zero days schedules immediate cleanup and fractional days preserve the full delay.
    [<TestCase(0.0f, 0); TestCase(1.5f, 36); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CleanupReminderUsesRepositoryDiffCacheDays(cacheDays: single, expectedHours: int) =
        let reminders = ResizeArray<Grace.Types.Reminder.ReminderDto>()

        /// Capture the scheduled time without delivering the reminder.
        let create reminder =
            reminders.Add reminder
            Task.CompletedTask

        runScenarioWithCacheDays cacheDays ignore None Guid.Empty Guid.Empty create (fun _ activate ->
            task {
                let! actor = activate ignore
                let started = getCurrentInstant ()
                let! result = actor.Compute repositoryId correlationId
                Assert.That(result |> Option.exists Result.isOk, Is.True)
                Assert.That(reminders.Count, Is.EqualTo(1))
                let reminder = reminders[0]
                let delay = NodaTime.Duration.FromHours(float expectedHours)
                Assert.That(reminder.ReminderTime, Is.InRange(started.Plus(delay), reminder.CreatedAt.Plus(delay)))
            })

    /// A refused reminder leaves neither a saved nor a published Diff. The retry can expire normally.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetryAfterReminderFailureSavesAndExpiresTheDiff() =
        let reminders = ResizeArray<Grace.Types.Reminder.ReminderDto>()

        /// Fail once, before the reminder is stored.
        let create reminder =
            reminders.Add reminder

            if reminders.Count = 1 then
                Task.FromException(TimeoutException())
            else
                Task.CompletedTask

        runScenario ignore None Guid.Empty Guid.Empty create (fun document activate ->
            task {
                let! actor = activate ignore
                let! failed = actor.Compute repositoryId correlationId
                Assert.That(failed |> Option.exists Result.isError, Is.True)
                Assert.That(document.Document.IsNone, Is.True)
                let! retry = actor.GetDiff repositoryId correlationId
                Assert.That(retry |> Option.exists Result.isOk, Is.True)
                Assert.That(document.Writes, Is.EqualTo(1))
                Assert.That(reminders.Count, Is.EqualTo(2))
                let reminder = reminders[1]
                Assert.That(reminder.OwnerId, Is.EqualTo(ownerId))
                Assert.That(reminder.OrganizationId, Is.EqualTo(organizationId))
                Assert.That(reminder.RepositoryId, Is.EqualTo(repositoryId))
                let! restarted = activate ignore
                let! hit = restarted.GetDiff repositoryId correlationId
                Assert.That(hit |> Option.exists Result.isOk, Is.True)
                Assert.That(reminders.Count, Is.EqualTo(2))
                Assert.That(document.Writes, Is.EqualTo(1))
                let! cleared = restarted.ReceiveReminderAsync reminder
                Assert.That(cleared |> Result.isOk, Is.True)
                Assert.That(document.Document.IsNone, Is.True)
            })

    /// After an ambiguous save the next activation reuses a committed Diff or computes one if missing.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FailedSaveRetiresTheDiffActor(committed: bool) =
        let reminders = ResizeArray<Grace.Types.Reminder.ReminderDto>()

        /// Record the reminder the service can deliver later.
        let create reminder =
            reminders.Add reminder
            Task.CompletedTask

        runScenario ignore None Guid.Empty Guid.Empty create (fun document activate ->
            task {
                document.EnforceEtag <- true
                let mutable retired = false
                let! actor = activate (fun () -> retired <- true)

                if committed then
                    document.AfterCommit <- fun _ -> raise (TimeoutException())
                else
                    document.BeforeCommit <- fun _ -> raise (TimeoutException())

                let! failed = actor.Compute repositoryId correlationId
                Assert.That(failed |> Option.exists Result.isError, Is.True)
                Assert.That(document.Document.IsSome, Is.EqualTo(committed))
                Assert.That(reminders.Count, Is.EqualTo(1))
                document.AfterCommit <- ignore
                document.BeforeCommit <- ignore

                // Without retirement the old activation retries with a stale ETag after a lost reply.
                let retiredAfterFailure = retired
                let! next = if retiredAfterFailure then activate ignore else Task.FromResult actor
                let! retry = next.GetDiff repositoryId correlationId
                Assert.That(retry |> Option.exists Result.isOk, Is.True)
                Assert.That(retiredAfterFailure, Is.True)
                Assert.That(document.RejectedWrites, Is.Zero)
                Assert.That(document.Writes, Is.EqualTo(1))
                Assert.That(reminders.Count, Is.EqualTo(if committed then 1 else 2))
                let! cleared = next.ReceiveReminderAsync reminders[0]
                Assert.That(cleared |> Result.isOk, Is.True)
                Assert.That(document.Document.IsNone, Is.True)
            })

    /// Even a direct call before retirement must not see a candidate that failed to save.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetryAfterWriteFailureReachesStorageAgain() =
        run None Guid.Empty Guid.Empty 2 (fun actor ->
            task {
                let! result = actor.Compute repositoryId correlationId
                Assert.That(result |> Option.exists Result.isError, Is.True)
                let! retry = actor.GetDiff repositoryId correlationId
                Assert.That(retry |> Option.exists Result.isError, Is.True)
            })

    /// A stored Diff may only be reused by its Repository, whether read or populated.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReuseOnlyMatchingDiff(matches: bool) =
        run (Some(if matches then repositoryId else other)) Guid.Empty Guid.Empty 0 (fun actor ->
            task {
                let! result = actor.Compute repositoryId correlationId
                let! read = actor.GetDiff repositoryId correlationId
                Assert.That(result |> Option.exists Result.isOk, Is.EqualTo(matches))

                Assert.That(
                    read
                    |> Option.exists (Result.exists (fun dto -> dto.DirectoryVersionId1 = first)),
                    Is.EqualTo(matches)
                )
            })

    /// A second ordinary request must reuse the saved Diff without reading either root or scheduling cleanup again.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.NormalRequestsSaveAndScheduleOnceWithoutRereadingRoots() =
        let document = StoredGrainDocument<Grace.Types.Diff.DiffDto>(box, unbox, (fun () -> Grace.Types.Diff.DiffDto.Default))
        let reminders = ResizeArray<Grace.Types.Reminder.ReminderDto>()
        let reads = ResizeArray<DirectoryVersionId>()
        let turns = SimulatedGrainTurns("diff-cache", TimeSpan.FromSeconds 30.)

        let repository =
            { Grace.Types.Repository.RepositoryDto.Default with RepositoryId = repositoryId; ObjectStorageProvider = ObjectStorageProvider.Unknown }

        /// Only the first root contains the file, so a default or empty Diff cannot satisfy the request.
        let directory id =
            let root = DirectoryVersion()
            root.DirectoryVersionId <- id
            root.RepositoryId <- repositoryId
            root.RelativePath <- Grace.Shared.Constants.RootDirectoryPath

            if id = first then
                let hash = String('a', 64)
                root.Files.Add(FileVersion.CreateWithHashes "only.txt" hash hash String.Empty false 1L)

            let dto = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }

            let proxy =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetRecursiveDirectoryVersions" ->
                        reads.Add id
                        box (Task.FromResult(Orleans.Concurrency.Immutable [| dto |]))
                    | name -> failwith $"Unexpected directory call {name}")

            box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns (GrainId.Create("directoryversion", string id)) proxy)

        let factory =
            ActorTestHarness.grainFactory (fun grainInterface key ->
                if grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                    directory (unbox<Guid> key)
                elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor> then
                    ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryActor>(fun _ _ -> box (Task.FromResult repository))
                    |> box
                elif grainInterface = typeof<Grace.Actors.Interfaces.IReminderActor> then
                    ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReminderActor>(fun methodInfo arguments ->
                        match methodInfo.Name with
                        | "Create" ->
                            reminders.Add(unbox arguments[0])
                            box Task.CompletedTask
                        | name -> failwith $"Unexpected Reminder call {name}")
                    |> box
                else
                    failwith $"Unexpected grain {grainInterface.Name}")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let grain = Grace.Actors.Diff.DiffActor(document.Activate())
                let key = Grace.Actors.Extensions.ActorProxy.Diff.GetPrimaryKey first second
                let grainId = GrainId.Create("diffactor", key)
                ActorTestHarness.attachGrain grain grainId factory ignore
                do! grain.OnActivateAsync System.Threading.CancellationToken.None
                let actor = grain :> Grace.Actors.Interfaces.IDiffActor
                let! initial = actor.GetDiff repositoryId correlationId
                Assert.That(document.Writes, Is.EqualTo(1))
                Assert.That(reminders.Count, Is.EqualTo(1))
                Assert.That(reads, Is.EquivalentTo([| first; second |]))

                /// Check the saved and returned values independently of object identity.
                let checkDiff (diff: Grace.Types.Diff.DiffDto) =
                    Assert.That(diff.RepositoryId, Is.EqualTo(repositoryId))
                    Assert.That(diff.DirectoryVersionId1, Is.EqualTo(min first second))
                    Assert.That(diff.DirectoryVersionId2, Is.EqualTo(max first second))
                    Assert.That(diff.Differences |> Seq.map (fun change -> change.RelativePath), Does.Contain("only.txt"))

                checkDiff (unbox document.Document.Value)

                initial
                |> Option.get
                |> Result.defaultWith (fun error -> failwith error.Error)
                |> checkDiff

                Assert.That(reminders[0].ActorName, Is.EqualTo(Grace.Actors.Constants.ActorName.Diff))
                Assert.That(reminders[0].ActorId, Is.EqualTo(string grainId))
                Assert.That(reminders[0].ReminderType, Is.EqualTo(ReminderTypes.DeleteCachedState))

                match reminders[0].State with
                | Grace.Types.Reminder.ReminderState.DiffDeleteCachedState _ -> ()
                | _ -> Assert.Fail("Expected a Diff cleanup reminder.")

                let! repeated = actor.GetDiff repositoryId "diff-cache-hit"

                repeated
                |> Option.get
                |> Result.defaultWith (fun error -> failwith error.Error)
                |> checkDiff

                Assert.That(reads, Is.EquivalentTo([| first; second |]))
                Assert.That(document.Writes, Is.EqualTo(1))
                Assert.That(reminders.Count, Is.EqualTo(1))
            }
            :> Task)
