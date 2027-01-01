namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open NUnit.Framework
open System
open System.Net
open System.Text.Json.Nodes

/// Checks field errors with the authenticated client and the Repository created by the test run.
[<NonParallelizable>]
type RequiredInputRoutes() =
    /// Use explicit JSON properties to distinguish an omitted field from an empty string or null.
    let request () =
        let body = JsonObject()
        body["OwnerId"] <- JsonValue.Create(ownerId)
        body["OrganizationId"] <- JsonValue.Create(organizationId)
        body["RepositoryId"] <- JsonValue.Create(repositoryIds[0])
        body["CorrelationId"] <- JsonValue.Create(generateCorrelationId ())
        body

    /// Require the normal Grace error for the specific field, not just any refusal.
    let assertFieldError (route: string) (body: JsonObject) (expected: string) =
        task {
            use content = createJsonContent body
            use! response = Client.PostAsync(route, content)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), route)
            Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"), route)
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(expected), route)
            Assert.That(error.CorrelationId, Is.Not.Empty, route)
        }

    /// Each required field gets its own case for omission and for an explicitly blank value.
    static member RequiredIds =
        let cases =
            [
                "/validation-set/get", "ValidationSetId", getErrorMessage ValidationSetError.InvalidValidationSetId
                "/promotion-set/get", "PromotionSetId", getErrorMessage QueueError.InvalidPromotionSetId
                "/promotion-set/get-events", "PromotionSetId", getErrorMessage QueueError.InvalidPromotionSetId
                "/queue/status", "TargetBranchId", getErrorMessage QueueError.InvalidTargetBranchId
                "/directory/get", "DirectoryVersionId", getErrorMessage DirectoryVersionError.InvalidDirectoryVersionId
                "/branch/getReference", "ReferenceId", getErrorMessage BranchError.InvalidReferenceId
            ]

        seq {
            for route, field, expected in cases do
                for mode in [ "Omitted"; "Blank" ] do
                    let name = route.TrimStart('/').Replace('/', '_').Replace('-', '_')
                    yield TestCaseData(route, field, expected, mode).SetName($"{name}_{field}_{mode}")
        }

    /// Select an existing Branch for the Reference lookup.
    [<TestCaseSource("RequiredIds")>]
    member _.RequiredId(route: string, field: string, expected: string, mode: string) =
        let body = request ()
        let branchId = repositoryDefaultBranchIds[0]

        if route = "/branch/getReference" then
            body["BranchId"] <- JsonValue.Create(branchId)

        if mode = "Blank" then
            body[field] <- JsonValue.Create(String.Empty)

        assertFieldError route body expected

    /// Explicit JSON nulls must produce the required-list error before enumeration.
    [<TestCase("/repository/getReferencesByReferenceId", "ReferenceIds")>]
    [<TestCase("/repository/getBranchesByBranchId", "BranchIds")>]
    member _.NullRepositoryField(route: string, field: string) =
        let body = request ()
        body[field] <- null

        let expected =
            match field with
            | "ReferenceIds" -> RepositoryError.ReferenceIdsAreRequired
            | "BranchIds" -> RepositoryError.BranchIdsAreRequired
            | _ -> invalidArg (nameof field) field

        assertFieldError route body (getErrorMessage expected)

    /// With no ReferenceId or hash, all three reads should select the latest Save on this Branch.
    [<Test>]
    member _.BranchReadsUseLatestSaveWithoutReferenceId() =
        task {
            let repositoryId = repositoryIds[0]
            let! parent = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parent $"OptionalReference{Guid.NewGuid():N}"
            let rootId = Guid.NewGuid()
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "/" []
            root.Size <- 0L
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ root ]

            /// Construct a new body for each read, with only the Branch as selector.
            let read (route: string) =
                task {
                    let body = request ()
                    body["BranchId"] <- JsonValue.Create(branch.BranchId)
                    use content = createJsonContent body
                    let! response = Client.PostAsync(route, content)
                    do! DirectoryVersionServerTestHelpers.assertOk response
                    return response
                }

            use! contentsResponse = read "/branch/listContents"
            let! contents = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> contentsResponse

            let ids =
                contents.ReturnValue
                |> Array.map (fun dto -> dto.DirectoryVersion.DirectoryVersionId)

            Assert.That(ids, Is.EqualTo([| rootId |]))

            use! versionResponse = read "/branch/getVersion"
            let! version = deserializeContent<GraceReturnValue<Guid array>> versionResponse
            Assert.That(version.ReturnValue, Is.EqualTo([| rootId |]))

            use! sizeResponse = read "/branch/getRecursiveSize"
            let! size = deserializeContent<GraceReturnValue<int64>> sizeResponse
            Assert.That(size.ReturnValue, Is.EqualTo(0L))
        }
