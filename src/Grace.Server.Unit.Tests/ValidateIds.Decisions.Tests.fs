namespace Grace.Server.Tests

open Grace.Server.Middleware
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open NUnit.Framework
open System
open System.Threading.Tasks

/// Covers body With All Entity Properties behavior in no-Aspire server unit tests.
type BodyWithAllEntityProperties() =
    /// Stores the test owner Id value used by validation scenarios.
    member val OwnerId = "" with get, set
    /// Stores the test owner Name value used by validation scenarios.
    member val OwnerName = "" with get, set
    /// Stores the test organization Id value used by validation scenarios.
    member val OrganizationId = "" with get, set
    /// Stores the test organization Name value used by validation scenarios.
    member val OrganizationName = "" with get, set
    /// Stores the test repository Id value used by validation scenarios.
    member val RepositoryId = "" with get, set
    /// Stores the test repository Name value used by validation scenarios.
    member val RepositoryName = "" with get, set
    /// Stores the test branch Id value used by validation scenarios.
    member val BranchId = "" with get, set
    /// Stores the test branch Name value used by validation scenarios.
    member val BranchName = "" with get, set

/// Covers body With Missing Entity Properties behavior in no-Aspire server unit tests.
type BodyWithMissingEntityProperties() =
    /// Stores the test owner Id value used by validation scenarios.
    member val OwnerId = "" with get, set
    /// Stores the test repository Name value used by validation scenarios.
    member val RepositoryName = "" with get, set

/// Covers validate Ids Decisions behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ValidateIdsDecisionsTests() =

    /// Builds endpoint With Metadata test data for the server unit validate Ids Decisions scenarios in this file.
    let endpointWithMetadata (metadata: obj array) =
        Endpoint(RequestDelegate(fun _ -> Task.CompletedTask), EndpointMetadataCollection(metadata), "test endpoint")

    /// A POST and a GET on the same path are different routes: each resolves its own body type, whichever ValidateIds
    /// saw first, and a route with a token in it resolves its own type for every token.
    [<Test>]
    member _.BodyTypeCacheResolvesEachRoutesOwnBodyType() =
        let post = endpointWithMetadata [| typeof<BodyWithAllEntityProperties> |]
        let get = endpointWithMetadata [||]
        let cache = ValidateIdsDecisions.BodyTypeCache()

        Assert.That(cache.Resolve("/libraries/content/read", post), Is.EqualTo(Some typeof<BodyWithAllEntityProperties>))
        Assert.That(cache.Resolve("/libraries/content/read", get), Is.EqualTo(None), "The GET has no body type of its own.")
        Assert.That(cache.Resolve("/libraries/content/another-token", get), Is.EqualTo(None))
        Assert.That(cache.Resolve("/libraries/content/read", post), Is.EqualTo(Some typeof<BodyWithAllEntityProperties>))

        let getFirst = ValidateIdsDecisions.BodyTypeCache()
        Assert.That(getFirst.Resolve("/libraries/content/read", get), Is.EqualTo(None))
        Assert.That(getFirst.Resolve("/libraries/content/read", post), Is.EqualTo(Some typeof<BodyWithAllEntityProperties>), "The POST has its own body type.")

    /// Verifies that ignored Paths Return No Body Type.
    [<Test>]
    member _.IgnoredPathsReturnNoBodyType() =
        let endpoint = endpointWithMetadata [| typeof<BodyWithAllEntityProperties> |]

        for path in
            [
                "/healthz"
                "/notifications"
                "/approval/request/_seedGenerated"
            ] do
            let result = ValidateIdsDecisions.tryGetBodyType path endpoint

            Assert.That(result, Is.EqualTo(None), $"Expected {path} to be ignored.")

    /// Verifies that ignored Path Matching Is Case Insensitive And Prefix Aware.
    [<Test>]
    member _.IgnoredPathMatchingIsCaseInsensitiveAndPrefixAware() =
        let endpoint = endpointWithMetadata [| typeof<BodyWithAllEntityProperties> |]

        for path in
            [
                "/HeAlThZ/details"
                "/NOTIFICATIONS/stream"
                "/Approval/Request/_SeedGenerated/test"
            ] do
            let result = ValidateIdsDecisions.tryGetBodyType path endpoint

            Assert.That(result, Is.EqualTo(None), $"Expected {path} to be ignored.")

    /// Verifies that endpoint With No Metadata Returns No Body Type.
    [<Test>]
    member _.EndpointWithNoMetadataReturnsNoBodyType() =
        let endpoint = endpointWithMetadata [||]
        let result = ValidateIdsDecisions.tryGetBodyType "/owner/create" endpoint

        Assert.That(result, Is.EqualTo(None))

    /// Verifies that endpoint With Non Type Metadata Returns No Body Type.
    [<Test>]
    member _.EndpointWithNonTypeMetadataReturnsNoBodyType() =
        let endpoint =
            endpointWithMetadata [| "metadata"
                                    42
                                    DateTimeOffset.UnixEpoch |]

        let result = ValidateIdsDecisions.tryGetBodyType "/owner/create" endpoint

        Assert.That(result, Is.EqualTo(None))

    /// Verifies that endpoint With Body Type Metadata Returns That Type.
    [<Test>]
    member _.EndpointWithBodyTypeMetadataReturnsThatType() =
        let endpoint =
            endpointWithMetadata [| "metadata"
                                    typeof<BodyWithAllEntityProperties> |]

        let result = ValidateIdsDecisions.tryGetBodyType "/owner/create" endpoint

        Assert.That(result, Is.EqualTo(Some(typeof<BodyWithAllEntityProperties>)))

    /// Verifies that entity Property Discovery Finds Owner Organization Repository And Branch Properties.
    [<Test>]
    member _.EntityPropertyDiscoveryFindsOwnerOrganizationRepositoryAndBranchProperties() =
        let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>

        Assert.That(properties.OwnerId.Value.Name, Is.EqualTo("OwnerId"))
        Assert.That(properties.OwnerName.Value.Name, Is.EqualTo("OwnerName"))
        Assert.That(properties.OrganizationId.Value.Name, Is.EqualTo("OrganizationId"))
        Assert.That(properties.OrganizationName.Value.Name, Is.EqualTo("OrganizationName"))
        Assert.That(properties.RepositoryId.Value.Name, Is.EqualTo("RepositoryId"))
        Assert.That(properties.RepositoryName.Value.Name, Is.EqualTo("RepositoryName"))
        Assert.That(properties.BranchId.Value.Name, Is.EqualTo("BranchId"))
        Assert.That(properties.BranchName.Value.Name, Is.EqualTo("BranchName"))

    /// Verifies that entity Property Discovery Leaves Missing Name Or Id Properties Absent.
    [<Test>]
    member _.EntityPropertyDiscoveryLeavesMissingNameOrIdPropertiesAbsent() =
        let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithMissingEntityProperties>

        Assert.That(properties.OwnerId.IsSome, Is.True)
        Assert.That(properties.OwnerName.IsNone, Is.True)
        Assert.That(properties.OrganizationId.IsNone, Is.True)
        Assert.That(properties.OrganizationName.IsNone, Is.True)
        Assert.That(properties.RepositoryId.IsNone, Is.True)
        Assert.That(properties.RepositoryName.IsSome, Is.True)
        Assert.That(properties.BranchId.IsNone, Is.True)
        Assert.That(properties.BranchName.IsNone, Is.True)

    /// Verifies that create Paths Choose Create Validation Mode.
    [<TestCase("/owner/create", ValidateIdsDecisions.EntityKind.Owner)>]
    [<TestCase("/organization/create", ValidateIdsDecisions.EntityKind.Organization)>]
    [<TestCase("/repository/create", ValidateIdsDecisions.EntityKind.Repository)>]
    [<TestCase("/branch/create", ValidateIdsDecisions.EntityKind.Branch)>]
    member _.CreatePathsChooseCreateValidationMode(path: string, entityKind: ValidateIdsDecisions.EntityKind) =
        let result = ValidateIdsDecisions.validationModeForPath entityKind path

        Assert.That(result, Is.EqualTo(ValidateIdsDecisions.EntityValidationMode.Create))

    /// Verifies that non Create Paths Choose Existing Validation Mode.
    [<TestCase("/Owner/Create", ValidateIdsDecisions.EntityKind.Owner)>]
    [<TestCase("/organization/list", ValidateIdsDecisions.EntityKind.Organization)>]
    [<TestCase("/repository/create/details", ValidateIdsDecisions.EntityKind.Repository)>]
    [<TestCase("/branch/delete", ValidateIdsDecisions.EntityKind.Branch)>]
    member _.NonCreatePathsChooseExistingValidationMode(path: string, entityKind: ValidateIdsDecisions.EntityKind) =
        let result = ValidateIdsDecisions.validationModeForPath entityKind path

        if path.Equals("/Owner/Create", StringComparison.InvariantCultureIgnoreCase) then
            Assert.That(result, Is.EqualTo(ValidateIdsDecisions.EntityValidationMode.Create))
        else
            Assert.That(result, Is.EqualTo(ValidateIdsDecisions.EntityValidationMode.Existing))

    /// Verifies that entity Validation Stops When Earlier Scope Already Failed.
    [<Test>]
    member _.EntityValidationStopsWhenEarlierScopeAlreadyFailed() =
        let currentError = Some(GraceError.Create "Earlier failure" "correlation-id")
        let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>

        let result = ValidateIdsDecisions.shouldValidateEntity currentError properties.OrganizationId properties.OrganizationName

        Assert.That(result, Is.False)

    /// Verifies that entity Validation Requires Id And Name Properties To Exist.
    [<Test>]
    member _.EntityValidationRequiresIdAndNamePropertiesToExist() =
        let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithMissingEntityProperties>

        let ownerResult = ValidateIdsDecisions.shouldValidateEntity None properties.OwnerId properties.OwnerName
        let repositoryResult = ValidateIdsDecisions.shouldValidateEntity None properties.RepositoryId properties.RepositoryName

        Assert.That(ownerResult, Is.False)
        Assert.That(repositoryResult, Is.False)

    /// Verifies that create Validation Requires Ids.
    [<TestCase(ValidateIdsDecisions.EntityKind.Owner, "OwnerIdIsRequired")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization, "OrganizationIdIsRequired")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository, "RepositoryIdIsRequired")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch, "BranchIdIsRequired")>]
    member _.CreateValidationRequiresIds(entityKind: ValidateIdsDecisions.EntityKind, expectedErrorName: string) =
        task {
            let! error = ValidateIdsDecisions.getEntityValidationErrorMessage entityKind ValidateIdsDecisions.EntityValidationMode.Create "" "valid-name"

            let expected =
                match expectedErrorName with
                | "OwnerIdIsRequired" -> OwnerError.getErrorMessage OwnerError.OwnerIdIsRequired
                | "OrganizationIdIsRequired" -> OrganizationError.getErrorMessage OrganizationError.OrganizationIdIsRequired
                | "RepositoryIdIsRequired" -> RepositoryError.getErrorMessage RepositoryError.RepositoryIdIsRequired
                | "BranchIdIsRequired" -> BranchError.getErrorMessage BranchError.BranchIdIsRequired
                | _ -> failwith "Unexpected test case."

            Assert.That(error, Is.EqualTo(Some expected))
        }

    /// Verifies that create Validation Requires Names.
    [<TestCase(ValidateIdsDecisions.EntityKind.Owner, "OwnerNameIsRequired")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization, "OrganizationNameIsRequired")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository, "RepositoryNameIsRequired")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch, "BranchNameIsRequired")>]
    member _.CreateValidationRequiresNames(entityKind: ValidateIdsDecisions.EntityKind, expectedErrorName: string) =
        task {
            let! error =
                ValidateIdsDecisions.getEntityValidationErrorMessage entityKind ValidateIdsDecisions.EntityValidationMode.Create (Guid.NewGuid().ToString()) ""

            let expected =
                match expectedErrorName with
                | "OwnerNameIsRequired" -> OwnerError.getErrorMessage OwnerError.OwnerNameIsRequired
                | "OrganizationNameIsRequired" -> OrganizationError.getErrorMessage OrganizationError.OrganizationNameIsRequired
                | "RepositoryNameIsRequired" -> RepositoryError.getErrorMessage RepositoryError.RepositoryNameIsRequired
                | "BranchNameIsRequired" -> BranchError.getErrorMessage BranchError.BranchNameIsRequired
                | _ -> failwith "Unexpected test case."

            Assert.That(error, Is.EqualTo(Some expected))
        }

    /// Verifies that existing Validation Allows Only Id.
    [<TestCase(ValidateIdsDecisions.EntityKind.Owner)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch)>]
    member _.ExistingValidationAllowsOnlyId(entityKind: ValidateIdsDecisions.EntityKind) =
        task {
            let! error =
                ValidateIdsDecisions.getEntityValidationErrorMessage
                    entityKind
                    ValidateIdsDecisions.EntityValidationMode.Existing
                    (Guid.NewGuid().ToString())
                    ""

            Assert.That(error, Is.EqualTo(None))
        }

    /// Verifies that existing Validation Allows Only Name.
    [<TestCase(ValidateIdsDecisions.EntityKind.Owner)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch)>]
    member _.ExistingValidationAllowsOnlyName(entityKind: ValidateIdsDecisions.EntityKind) =
        task {
            let! error = ValidateIdsDecisions.getEntityValidationErrorMessage entityKind ValidateIdsDecisions.EntityValidationMode.Existing "" "valid-name"

            Assert.That(error, Is.EqualTo(None))
        }

    /// Verifies that invalid Ids Fail Before Resolution.
    [<TestCase(ValidateIdsDecisions.EntityKind.Owner, "InvalidOwnerId")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization, "InvalidOrganizationId")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository, "InvalidRepositoryId")>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch, "InvalidBranchId")>]
    member _.InvalidIdsFailBeforeResolution(entityKind: ValidateIdsDecisions.EntityKind, expectedErrorName: string) =
        task {
            let! error =
                ValidateIdsDecisions.getEntityValidationErrorMessage entityKind ValidateIdsDecisions.EntityValidationMode.Existing "not-a-guid" "valid-name"

            let expected =
                match expectedErrorName with
                | "InvalidOwnerId" -> OwnerError.getErrorMessage OwnerError.InvalidOwnerId
                | "InvalidOrganizationId" -> OrganizationError.getErrorMessage OrganizationError.InvalidOrganizationId
                | "InvalidRepositoryId" -> RepositoryError.getErrorMessage RepositoryError.InvalidRepositoryId
                | "InvalidBranchId" -> BranchError.getErrorMessage BranchError.InvalidBranchId
                | _ -> failwith "Unexpected test case."

            Assert.That(error, Is.EqualTo(Some expected))
        }

    /// An Owner that doesn't resolve keeps its precise 400: by Id it names the Id, by name the Owner. Owner names are public.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.UnresolvedOwnerKeepsItsPreciseBadRequest(hasId: bool) =
        let id = if hasId then Guid.NewGuid().ToString() else ""
        let correlationId = "corr-unresolved-owner"

        let expected =
            if hasId then
                OwnerError.getErrorMessage OwnerError.OwnerIdDoesNotExist
            else
                OwnerError.getErrorMessage OwnerError.OwnerDoesNotExist

        match ValidateIdsDecisions.unresolvedEntityRefusal ValidateIdsDecisions.EntityKind.Owner id correlationId with
        | ValidateIdsDecisions.ValidateIdsRefusal.BadRequest error ->
            Assert.That(error.Error, Is.EqualTo(expected))
            Assert.That(error.CorrelationId, Is.EqualTo(correlationId))
        | ValidateIdsDecisions.ValidateIdsRefusal.NotFound -> Assert.Fail("An unresolved Owner must keep its 400.")

    /// An Organization, Repository or Branch that doesn't resolve gets the not-found answer a hidden one gets, whether it
    /// was named by Id or by name (#1117).
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization, true)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization, false)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository, true)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository, false)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch, true)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch, false)>]
    member _.UnresolvedOrganizationRepositoryOrBranchIsNotFound(entityKind: ValidateIdsDecisions.EntityKind, hasId: bool) =
        let id = if hasId then Guid.NewGuid().ToString() else ""
        let refusal = ValidateIdsDecisions.unresolvedEntityRefusal entityKind id "corr-unresolved-entity"

        Assert.That(refusal, Is.EqualTo(ValidateIdsDecisions.ValidateIdsRefusal.NotFound))

    /// A body whose Ids and Names are all well formed has no format error.
    [<Test>]
    member _.FirstFormatErrorIsNoneForAWellFormedBody() =
        task {
            let body =
                BodyWithAllEntityProperties(
                    OwnerName = "owner-name",
                    OrganizationName = "organization-name",
                    RepositoryName = "repository-name",
                    BranchName = "branch-name"
                )

            let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>
            let! error = ValidateIdsDecisions.firstFormatError "/branch/get" properties body

            Assert.That(error, Is.EqualTo(None))
        }

    /// A malformed name on a later entity is reported from the body alone, before any entity is resolved, so the answer
    /// can't depend on whether an earlier Repository exists, is hidden, or is missing (#1117).
    [<TestCase("Organization")>]
    [<TestCase("Repository")>]
    [<TestCase("Branch")>]
    member _.FirstFormatErrorReportsALaterMalformedNameFromTheBodyAlone(malformed: string) =
        task {
            let body =
                BodyWithAllEntityProperties(
                    OwnerName = "owner-name",
                    OrganizationName = (if malformed = "Organization" then "not a name!" else "organization-name"),
                    RepositoryName = (if malformed = "Repository" then "not a name!" else "repository-name"),
                    BranchName = (if malformed = "Branch" then "not a name!" else "branch-name")
                )

            let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>
            let! error = ValidateIdsDecisions.firstFormatError "/branch/get" properties body

            let expected =
                match malformed with
                | "Organization" -> OrganizationError.getErrorMessage OrganizationError.InvalidOrganizationName
                | "Repository" -> RepositoryError.getErrorMessage RepositoryError.InvalidRepositoryName
                | "Branch" -> BranchError.getErrorMessage BranchError.InvalidBranchName
                | _ -> failwith "Unexpected test case."

            Assert.That(error, Is.EqualTo(Some expected))
        }

    /// With more than one malformed entity, the first in Owner, Organization, Repository, Branch order is reported.
    [<Test>]
    member _.FirstFormatErrorReportsTheEarliestEntity() =
        task {
            let body =
                BodyWithAllEntityProperties(
                    OwnerName = "owner-name",
                    OrganizationName = "organization-name",
                    RepositoryId = "not-a-guid",
                    BranchName = "not a name!"
                )

            let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>
            let! error = ValidateIdsDecisions.firstFormatError "/branch/get" properties body

            Assert.That(error, Is.EqualTo(Some(RepositoryError.getErrorMessage RepositoryError.InvalidRepositoryId)))
        }

    /// Verifies that resolved Ids Populate Expected Grace Ids Fields.
    [<TestCase(ValidateIdsDecisions.EntityKind.Owner)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch)>]
    member _.ResolvedIdsPopulateExpectedGraceIdsFields(entityKind: ValidateIdsDecisions.EntityKind) =
        let id = Guid.NewGuid().ToString()
        let result = ValidateIdsDecisions.withEntityId entityKind id GraceIds.Default

        match entityKind with
        | ValidateIdsDecisions.EntityKind.Owner ->
            Assert.That(result.OwnerIdString, Is.EqualTo(id))
            Assert.That(result.OwnerId, Is.EqualTo(Guid.Parse(id)))
            Assert.That(result.HasOwner, Is.True)
        | ValidateIdsDecisions.EntityKind.Organization ->
            Assert.That(result.OrganizationIdString, Is.EqualTo(id))
            Assert.That(result.OrganizationId, Is.EqualTo(Guid.Parse(id)))
            Assert.That(result.HasOrganization, Is.True)
        | ValidateIdsDecisions.EntityKind.Repository ->
            Assert.That(result.RepositoryIdString, Is.EqualTo(id))
            Assert.That(result.RepositoryId, Is.EqualTo(Guid.Parse(id)))
            Assert.That(result.HasRepository, Is.True)
        | ValidateIdsDecisions.EntityKind.Branch ->
            Assert.That(result.BranchIdString, Is.EqualTo(id))
            Assert.That(result.BranchId, Is.EqualTo(Guid.Parse(id)))
            Assert.That(result.HasBranch, Is.True)
        | _ -> failwith "Unexpected test case."
