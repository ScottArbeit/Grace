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
        let result =
            (Guid.isValidAndNotEmptyGuid "6fddb3c1-24c2-4e2e-8f57-98d0838c0c3f" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that empty string for guid returns Ok.
    [<Test>]
    member this.``empty string for guid returns Ok``() =
        let result =
            (Guid.isValidAndNotEmptyGuid "" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that invalid Guid returns Error.
    [<Test>]
    member this.``invalid Guid returns Error``() =
        let result =
            (Guid.isValidAndNotEmptyGuid "not a Guid" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that guid Empty returns Error.
    [<Test>]
    member this.``Guid Empty returns Error``() =
        let result =
            (Guid.isValidAndNotEmptyGuid (Guid.Empty.ToString()) TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that guid is not Guid Empty returns Ok.
    [<Test>]
    member this.``Guid is not Guid Empty returns Ok``() =
        let result =
            (Guid.isNotEmpty (Guid.NewGuid()) TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that guid is Guid Empty returns Error.
    [<Test>]
    member this.``Guid is Guid Empty returns Error``() =
        let result =
            (Guid.isNotEmpty Guid.Empty TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that positive number returns Ok.
    [<Test>]
    member this.``positive number returns Ok``() =
        let result =
            (Number.isPositiveOrZero 5.0 TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that zero returns Ok.
    [<Test>]
    member this.``zero returns Ok``() =
        let result =
            (Number.isPositiveOrZero 0.0 TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that negative number returns Error.
    [<Test>]
    member this.``negative number returns Error``() =
        let result =
            (Number.isPositiveOrZero (-5.0) TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that number within range returns Ok.
    [<Test>]
    member this.``number within range returns Ok``() =
        let result =
            (Number.isWithinRange 4 0 10 TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that number not within range returns Error.
    [<Test>]
    member this.``number not within range returns Error``() =
        let result =
            (Number.isWithinRange 20 0 10 TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that not empty string returns Ok.
    [<Test>]
    member this.``not empty string returns Ok``() =
        let result =
            (String.isNotEmpty "not empty" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that empty string returns Error.
    [<Test>]
    member this.``empty string returns Error``() =
        let result = (String.isNotEmpty "" TestError.TestFailed).Result
        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that valid SHA-256 hash returns Ok.
    [<Test>]
    member this.``valid SHA-256 hash returns Ok``() =
        let result =
            (String.isEmptyOrValidSha256Hash "67A1790DCA55B8803AD024EE28F616A284DF5DD7B8BA5F68B4B252A5E925AF79" TestError.TestFailed)
                .Result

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
            let result =
                (String.isValidSha256HashPrefix hash TestError.TestFailed)
                    .Result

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

        let short =
            (String.isValidSha256VersionHash "67" VersionHashError.InvalidSha256VersionHash)
                .Result

        Assert.That(Result.isOk valid, Is.True)
        Assert.That(Result.isError uppercase, Is.True)
        Assert.That(Result.isError short, Is.True)

    /// Verifies that empty string for SHA-256 value returns Ok.
    [<Test>]
    member this.``empty string for SHA-256 value returns Ok``() =
        let result =
            (String.isEmptyOrValidSha256Hash "" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that invalid SHA-256 hash returns Error.
    [<Test>]
    member this.``invalid SHA-256 hash returns Error``() =
        let result =
            (String.isValidSha256Hash "not a SHA-256 hash" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that invalid SHA-256 prefix values return Error.
    [<Test>]
    member this.``invalid SHA-256 prefix values return Error``() =
        let cases =
            [|
                "empty", ""
                "one character", "6"
                "non-hex", "not-a-sha-256-hash"
            |]

        for caseName, hash in cases do
            let result =
                (String.isValidSha256HashPrefix hash TestError.TestFailed)
                    .Result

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
            let result =
                (String.isValidBlake3HashPrefix hash VersionHashError.InvalidBlake3Hash)
                    .Result

            Assert.That(Result.isOk result, Is.True, caseName)

    /// Verifies that invalid BLAKE3 prefix values return Error.
    [<Test>]
    member this.``invalid BLAKE3 prefix values return Error``() =
        let cases =
            [|
                "empty", ""
                "one character", "a"
                "non-hex", "not-a-blake3-hash"
            |]

        for caseName, hash in cases do
            let result =
                (String.isValidBlake3HashPrefix hash VersionHashError.InvalidBlake3Hash)
                    .Result

            Assert.That(Result.isError result, Is.True, caseName)

    /// Verifies that empty string for optional BLAKE3 prefix returns Ok.
    [<Test>]
    member this.``empty string for optional BLAKE3 prefix returns Ok``() =
        let result =
            (String.isEmptyOrValidBlake3HashPrefix "" VersionHashError.InvalidBlake3Hash)
                .Result

        Assert.That(Result.isOk result, Is.True)

    /// Verifies that bLAKE3 version hash requires lowercase full value.
    [<Test>]
    member this.``BLAKE3 version hash requires lowercase full value``() =
        let valid =
            (String.isValidBlake3VersionHash "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f" VersionHashError.InvalidBlake3Hash)
                .Result

        let uppercase =
            (String.isValidBlake3VersionHash "AF1349B9F5F9A1A6A0404DEA36DCC9499BCB25C9ADCD1E8C76D9A8885F16A39F" VersionHashError.InvalidBlake3Hash)
                .Result

        let empty =
            (String.isValidBlake3VersionHash "" VersionHashError.Blake3HashIsRequired)
                .Result

        let short =
            (String.isValidBlake3VersionHash "af" VersionHashError.InvalidBlake3Hash)
                .Result

        Assert.That(Result.isOk valid, Is.True)
        Assert.That(Result.isError uppercase, Is.True)
        Assert.That(Result.isError empty, Is.True)
        Assert.That(Result.isError short, Is.True)

    /// Verifies that version hash errors return localized text.
    [<Test>]
    member this.``version hash errors return localized text``() =
        Assert.That(
            getErrorMessage VersionHashError.InvalidBlake3Hash,
            Is.EqualTo("The provided BLAKE3 hash is not a valid lowercase 64-character BLAKE3 hash value.")
        )

        Assert.That(getErrorMessage VersionHashError.Blake3HashIsRequired, Is.EqualTo("The Blake3Hash value is required."))

    /// Verifies that string length less than max length returns Ok.
    [<Test>]
    member this.``string length less than max length returns Ok``() =
        let result =
            (String.maxLength "a string" 10 TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that string length equal to max length returns Ok.
    [<Test>]
    member this.``string length equal to max length returns Ok``() =
        let result =
            (String.maxLength "a string" 8 TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that string length greater than max length returns Error.
    [<Test>]
    member this.``string length greater than max length returns Error``() =
        let result =
            (String.maxLength "a string" 1 TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that string is member of discriminated union returns Ok.
    [<Test>]
    member this.``string is member of discriminated union returns Ok``() =
        let result =
            (DiscriminatedUnion.isMemberOf<Common.ReferenceType, TestError> "Checkpoint" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that string is not member of discriminated union returns Error.
    [<Test>]
    member this.``string is not member of discriminated union returns Error``() =
        let result =
            (DiscriminatedUnion.isMemberOf<Common.ReferenceType, TestError> "Not a member" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that either id or name is provided returns Ok.
    [<Test>]
    member this.``either id or name is provided returns Ok``() =
        let result =
            (Input.eitherIdOrNameMustBeProvided "id" "" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that both id and name are provided returns Ok.
    [<Test>]
    member this.``both id and name are provided returns Ok``() =
        let result =
            (Input.eitherIdOrNameMustBeProvided "id" "name" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that neither id nor name is provided returns Error.
    [<Test>]
    member this.``neither id nor name is provided returns Error``() =
        let result =
            (Input.eitherIdOrNameMustBeProvided "" "" TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

    /// Verifies that non-empty list returns Ok.
    [<Test>]
    member this.``non-empty list returns Ok``() =
        let result =
            (Input.listIsNonEmpty [ 1; 2; 3 ] TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.okResult))

    /// Verifies that empty list returns Error.
    [<Test>]
    member this.``empty list returns Error``() =
        let result =
            (Input.listIsNonEmpty [] TestError.TestFailed)
                .Result

        Assert.That(result, Is.EqualTo(Common.errorResult))

namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Extensions.MemoryCache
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
    let invokeForBody (scope: GraceIds) (correlationId: string) (path: string) (handler: Giraffe.Core.HttpHandler) (parameters: obj) =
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
                context.RequestServices <- services
                context.Items[ nameof GraceIds ] <- scope
                context.Items[ Grace.Shared.Constants.CorrelationId ] <- correlationId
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
            let! statusCode, body = invokeForBody scope correlationId path handler parameters
            use document = System.Text.Json.JsonDocument.Parse body

            return
                statusCode,
                document
                    .RootElement
                    .GetProperty("Error")
                    .GetString(),
                document
                    .RootElement
                    .GetProperty("CorrelationId")
                    .GetString(),
                document
                    .RootElement
                    .GetProperty("Properties")
                    .GetProperty("Path")
                    .GetString()
        }

    /// Builds a SaveDirectoryVersions request holding the given entries, in order.
    let saveDirectoryVersionsParameters (scope: GraceIds) (correlationId: string) (directoryVersions: DirectoryVersion seq) =
        let parameters = Grace.Shared.Parameters.DirectoryVersion.SaveDirectoryVersionsParameters()
        parameters.OwnerId <- scope.OwnerIdString
        parameters.OrganizationId <- scope.OrganizationIdString
        parameters.RepositoryId <- scope.RepositoryIdString
        parameters.CorrelationId <- correlationId
        parameters.DirectoryVersions.AddRange(directoryVersions)
        box parameters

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

            let! response =
                saveDirectoryVersions
                    scope
                    correlationId
                    [
                        valid
                        invalidSha256Hash
                        laterInvalidId
                    ]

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
                Grace.Server.Tests.ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Exists" ->
                        existsCalls.Value <- existsCalls.Value + 1
                        box (Task.FromException<bool>(TimeoutException "The DirectoryVersion's reload failed."))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let repository =
                Grace.Server.Tests.ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { Grace.Types.Repository.RepositoryDto.Default with RepositoryId = scope.RepositoryId })
                    | name -> failwith $"Unexpected Repository call {name}.")

            let library =
                Grace.Server.Tests.ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryLibraryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetCatalog" ->
                        box (Task.FromResult(Grace.Types.Library.LibraryCatalogDto.CreateInitial(scope.RepositoryId, getCurrentInstant (), "user:test")))
                    | name -> failwith $"Unexpected RepositoryLibrary call {name}.")

            let grainFactory =
                Grace.Server.Tests.ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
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
                                scope
                                correlationId
                                "/directory/saveDirectoryVersions"
                                Grace.Server.DirectoryVersion.SaveDirectoryVersions
                                (saveDirectoryVersionsParameters scope correlationId [ entry ])

                        response.Value <- answered
                    })

            let statusCode, body = response.Value
            Assert.That(existsCalls.Value, Is.EqualTo 1, "The save reached the DirectoryVersion.")
            Assert.That(statusCode, Is.Not.EqualTo 200, $"The save answered {statusCode}: {body}")
            use document = System.Text.Json.JsonDocument.Parse body

            let error =
                document
                    .RootElement
                    .GetProperty("Error")
                    .GetString()

            Assert.That(error, Does.Contain $"DirectoryVersion 'src' ({entry.DirectoryVersionId}) wasn't saved; retry the save.")
        }
