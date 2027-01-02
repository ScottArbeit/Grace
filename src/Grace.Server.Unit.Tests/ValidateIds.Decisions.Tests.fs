namespace Grace.Server.Tests

open Grace.Server.Middleware
open Grace.Shared.Validation.Errors
open Grace.Shared.Parameters.Approval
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

    /// Policy requests must fail before resolving a name. Other Repository routes still allow lookup by name.
    [<Test>]
    member _.PolicyScopeRequiresAnIdBeforeNameResolution() =
        task {
            let owner, organization, repository = string (Guid.NewGuid()), string (Guid.NewGuid()), string (Guid.NewGuid())

            for route, (body: ApprovalPolicyParameters) in
                [
                    "create", CreateApprovalPolicyParameters() :> ApprovalPolicyParameters
                    "list", ListApprovalPoliciesParameters() :> ApprovalPolicyParameters
                    "evaluate", EvaluateApprovalPolicyParameters() :> ApprovalPolicyParameters
                    "show", ShowApprovalPolicyParameters() :> ApprovalPolicyParameters
                    "update", UpdateApprovalPolicyParameters() :> ApprovalPolicyParameters
                    "enable", EnableApprovalPolicyParameters() :> ApprovalPolicyParameters
                    "disable", DisableApprovalPolicyParameters() :> ApprovalPolicyParameters
                    "delete", DeleteApprovalPolicyParameters() :> ApprovalPolicyParameters
                ] do
                body.OwnerId <- owner
                body.OrganizationId <- organization
                let path = "/approval/policy/" + route
                let properties = ValidateIdsDecisions.discoverEntityProperties (body.GetType())

                for name in [ "known-repo"; "missing-repo"; "" ] do
                    body.RepositoryName <- name

                    for id in [ null; ""; " "; string Guid.Empty; "bad"; repository ] do
                        body.RepositoryId <- id
                        let! error = ValidateIdsDecisions.firstFormatError path properties body

                        let expected =
                            if id = repository then
                                None
                            else
                                Some "RepositoryId is required and must be a non-empty GUID."

                        Assert.That(error, Is.EqualTo(expected), route + " " + name)

            let other = ApprovalRequestParameters(OwnerId = owner, OrganizationId = organization, RepositoryName = "known-repo")
            let! error = ValidateIdsDecisions.firstFormatError "/approval/request/list" (ValidateIdsDecisions.discoverEntityProperties (other.GetType())) other
            Assert.That(error, Is.EqualTo(None))
        }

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

        for path in [ "/healthz"; "/notifications" ] do
            let result = ValidateIdsDecisions.tryGetBodyType path endpoint

            Assert.That(result, Is.EqualTo(None), $"Expected {path} to be ignored.")

    /// Verifies that ignored Path Matching Is Case Insensitive And Prefix Aware.
    [<Test>]
    member _.IgnoredPathMatchingIsCaseInsensitiveAndPrefixAware() =
        let endpoint = endpointWithMetadata [| typeof<BodyWithAllEntityProperties> |]

        for path in [ "/HeAlThZ/details"; "/NOTIFICATIONS/stream" ] do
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
        let endpoint = endpointWithMetadata [| "metadata"; 42; DateTimeOffset.UnixEpoch |]

        let result = ValidateIdsDecisions.tryGetBodyType "/owner/create" endpoint

        Assert.That(result, Is.EqualTo(None))

    /// Verifies that endpoint With Body Type Metadata Returns That Type.
    [<Test>]
    member _.EndpointWithBodyTypeMetadataReturnsThatType() =
        let endpoint = endpointWithMetadata [| "metadata"; typeof<BodyWithAllEntityProperties> |]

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

    /// A create or lookup whose name ends with a newline gets that entity's invalid-name error before anything is resolved (#1788).
    [<TestCase("Owner", "/owner/create")>]
    [<TestCase("Owner", "/owner/get")>]
    [<TestCase("Organization", "/organization/create")>]
    [<TestCase("Organization", "/organization/get")>]
    [<TestCase("Repository", "/repository/create")>]
    [<TestCase("Repository", "/repository/get")>]
    [<TestCase("Branch", "/branch/create")>]
    [<TestCase("Branch", "/branch/get")>]
    member _.FirstFormatErrorRejectsANameThatEndsWithANewline(entity: string, path: string) =
        task {
            let nameFor kind = if kind = entity then "acme\n" else "acme"

            let body =
                BodyWithAllEntityProperties(
                    OwnerId = Guid.NewGuid().ToString(),
                    OwnerName = nameFor "Owner",
                    OrganizationId = Guid.NewGuid().ToString(),
                    OrganizationName = nameFor "Organization",
                    RepositoryId = Guid.NewGuid().ToString(),
                    RepositoryName = nameFor "Repository",
                    BranchId = Guid.NewGuid().ToString(),
                    BranchName = nameFor "Branch"
                )

            let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>
            let! error = ValidateIdsDecisions.firstFormatError path properties body

            let expected =
                match entity with
                | "Owner" -> OwnerError.getErrorMessage OwnerError.InvalidOwnerName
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

    /// Verifies that a request naming a deleted repository answers RepositoryIsDeleted on every route but those the
    /// manifest keeps open, which never look up whether the repository is deleted (#1220).
    [<TestCase("POST", "/branch/get", true, true)>]
    [<TestCase("POST", "/repository/delete", true, true)>]
    [<TestCase("POST", "/branch/get", false, false)>]
    [<TestCase("POST", "/repository/get", true, false)>]
    [<TestCase("POST", "/repository/undelete", true, false)>]
    [<TestCase("post", "/Repository/Get", true, false)>]
    member _.DeletedRepositoryGateBlocksEveryRouteButTheOpenOnes(method_: string, path: string, deleted: bool, blocked: bool) =
        task {
            let mutable lookups = 0

            let repositoryIsDeleted () =
                lookups <- lookups + 1
                Task.FromResult deleted

            let! result = ValidateIdsDecisions.deletedRepositoryErrorMessage method_ path repositoryIsDeleted

            let expected =
                if blocked then
                    Some(RepositoryError.getErrorMessage RepositoryError.RepositoryIsDeleted)
                else
                    None

            Assert.That(result, Is.EqualTo expected, $"{method_} {path}")

            let open_ =
                path.Equals("/repository/get", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/repository/undelete", StringComparison.OrdinalIgnoreCase)

            Assert.That(lookups, Is.EqualTo(if open_ then 0 else 1), $"{method_} {path}: deleted-state lookups")
        }

/// Covers the deleted-repository gate's reach (#1220): every route whose body names a repository by RepositoryId is
/// gated by ValidateIds, so adding a route that skips the gate fails here.
[<Parallelizable(ParallelScope.All)>]
type DeletedRepositoryGateCoverageTests() =

    let startupPath = IO.Path.GetFullPath(IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Startup.Server.fs"))

    /// The one route whose body names a repository but registers no body type, so ValidateIds doesn't look the repository
    /// up before the route's SystemAdmin check. Its handler refuses a deleted repository after that check (#1367).
    let routeThatChecksDeletionAfterPermission = "/admin/manifest-contribution/compare"

    /// POST routes that register no body type, because their body has no RepositoryId property.
    let routesWithoutRepositoryBody =
        set
            [
                "/admin/manifest-contribution/repair"
                "/admin/deleteAllFromCosmosDB"
                "/admin/deleteAllRemindersFromCosmosDB"
            ]

    /// Reads each route Startup registers: its method, full path, and the body type named by addMetadata, if any.
    let parseStartupRoutes source =
        // Keep a route and its path together for both discovery and the metadata lookahead.
        let startup = Text.RegularExpressions.Regex.Replace(source, "\\b(routef?)\\s+(?=\")", "$1 ")
        // Fantomas can put the opening bracket on the next line after the method.
        let startup = Text.RegularExpressions.Regex.Replace(startup, @"\b(GET|POST|PUT)\s+(?=\[)", "$1 ")
        let lines = startup.Split('\n')

        let subRoute = Text.RegularExpressions.Regex("subRoute\\s*(\"(?<path>[^\"]+)\")?\\s*$|subRoute\\s+\"(?<inline>[^\"]+)\"")
        let methodRegex = Text.RegularExpressions.Regex("\\b(?<method>GET|POST|PUT)\\s*\\[")
        let routeRegex = Text.RegularExpressions.Regex("\\b(route|routef)\\s+\"(?<path>[^\"]+)\"")
        let metadataRegex = Text.RegularExpressions.Regex("addMetadata\\s+typeof<(?<type>[^>]+)>")
        let mutable prefix = String.Empty
        let mutable method_ = String.Empty
        let routes = Collections.Generic.List<string * string * string option>()

        for index in 0 .. lines.Length - 1 do
            let line = lines[index]
            let subRouteMatch = subRoute.Match line

            if subRouteMatch.Success then
                if subRouteMatch.Groups["inline"].Success then
                    prefix <- subRouteMatch.Groups["inline"].Value
                elif index + 1 < lines.Length then
                    let next = Text.RegularExpressions.Regex.Match(lines[index + 1], "^\\s*\"(?<path>[^\"]+)\"")

                    if next.Success then
                        prefix <- next.Groups["path"].Value

            let methodMatch = methodRegex.Match line

            if methodMatch.Success then
                method_ <- methodMatch.Groups["method"].Value

            let routeMatch = routeRegex.Match line

            if routeMatch.Success then
                // The body type is registered on this line or the next ones, before the next route.
                let mutable bodyType = None
                let mutable lookAhead = index
                let mutable stop = false

                while not stop && lookAhead < lines.Length && lookAhead <= index + 3 do
                    let candidate = lines[lookAhead]

                    if lookAhead > index && routeRegex.IsMatch candidate then
                        stop <- true
                    else
                        let metadataMatch = metadataRegex.Match candidate

                        if metadataMatch.Success then
                            bodyType <- Some metadataMatch.Groups["type"].Value
                            stop <- true

                    lookAhead <- lookAhead + 1

                routes.Add(method_, prefix + routeMatch.Groups["path"].Value, bodyType)

        List.ofSeq routes

    /// Read the routes from the server source for the coverage checks.
    let startupRoutes () = IO.File.ReadAllText startupPath |> parseStartupRoutes

    /// Check the same body registrations for Startup and for deliberately incomplete examples.
    let assertBodyRegistrations (routes: (string * string * string option) list) =
        let unregistered =
            routes
            |> List.filter (fun (method_, path, bodyType) ->
                (method_ = "POST" || method_ = "PUT")
                && bodyType.IsNone
                && not (routesWithoutRepositoryBody.Contains path)
                && path <> routeThatChecksDeletionAfterPermission)
            |> List.map (fun (method_, path, _) -> $"{method_} {path}")

        Assert.That(unregistered, Is.Empty, "Register the body type with addMetadata, so the deleted-repository gate can read it.")

    /// Finds the one type a Startup `typeof<...>` names, among the assemblies that hold request bodies.
    let resolveBodyType (name: string) =
        let types =
            let server = typeof<ValidateIdsDecisions.EntityKind>.Assembly

            server.GetReferencedAssemblies()
            |> Array.filter (fun name -> name.Name.StartsWith("Grace.", StringComparison.Ordinal))
            |> Array.map Reflection.Assembly.Load
            |> Array.append [| server |]
            |> List.ofArray
            |> List.distinct
            |> List.collect (fun assembly ->
                try
                    assembly.GetTypes() |> List.ofArray
                with :? Reflection.ReflectionTypeLoadException as ex ->
                    ex.Types |> Array.filter (isNull >> not) |> List.ofArray)

        match
            types
            |> List.filter (fun candidate ->
                let fullName = candidate.FullName.Replace('+', '.')

                fullName = name || fullName.EndsWith("." + name, StringComparison.Ordinal))
        with
        | [ bodyType ] -> Ok bodyType
        | [] -> Error $"no type named {name}"
        | many -> Error $"""{many.Length} types named {name}: {many |> List.map (fun t -> t.FullName) |> String.concat ", "}"""

    /// Every route that takes a body registers its type, so ValidateIds can read it, unless its body names no repository.
    [<Test>]
    member _.EveryRouteWithABodyRegistersItsBodyType() = startupRoutes () |> assertBodyRegistrations

    /// A line break before the list must preserve each method, path and body type.
    [<Test>]
    member _.StartupRoutesPreserveMethodsAndBodiesAcrossLineBreaks() =
        let source =
            """subRoute "/sample" [
      GET [ route "/read" read ]
      POST [ route "/create" create |> addMetadata typeof<CreateBody> ]
      PUT [ route "/update" update |> addMetadata typeof<UpdateBody> ] ]"""

        let expected =
            [
                "GET", "/sample/read", None
                "POST", "/sample/create", Some "CreateBody"
                "PUT", "/sample/update", Some "UpdateBody"
            ]

        Assert.That(parseStartupRoutes source, Is.EqualTo(box expected))
        Assert.That(parseStartupRoutes (source.Replace(" [ route", "\n          [ route")), Is.EqualTo(box expected))

    /// A split method must not inherit GET and let a missing body registration pass.
    [<TestCase("POST")>]
    [<TestCase("PUT")>]
    member _.SplitMethodStillRequiresBodyMetadata(verb: string) =
        let source = $"GET [ route \"/read\" read ]\n{verb}\n    [ route \"/write\" write ]"
        let error = Assert.Throws<AssertionException>(fun () -> parseStartupRoutes source |> assertBodyRegistrations)
        Assert.That(error.Message, Does.Contain($"{verb} /write"))

    /// ValidateIds must not know the body of the route that checks permission first.
    [<Test>]
    member _.TheRouteThatChecksPermissionFirstRegistersNoBodyType() =
        let registered =
            startupRoutes ()
            |> List.filter (fun (_, path, _) -> path = routeThatChecksDeletionAfterPermission)

        Assert.That(registered, Is.EqualTo [ "POST", routeThatChecksDeletionAfterPermission, (None: string option) ])

    /// Every route whose body names a repository by RepositoryId gets the deleted-repository gate.
    [<Test>]
    member _.EveryRouteWhoseBodyNamesARepositoryIsGated() =
        let routes = startupRoutes ()
        Assert.That(routes.Length, Is.GreaterThan 100, "Startup routes were read.")

        let problems =
            routes
            |> List.choose (fun (method_, path, bodyType) ->
                match bodyType with
                | None -> None
                | Some name ->
                    match resolveBodyType name with
                    | Error error -> Some $"{method_} {path}: {error}"
                    | Ok bodyType ->
                        let properties = ValidateIdsDecisions.discoverEntityProperties bodyType

                        match properties.RepositoryId with
                        | None -> None
                        | Some repositoryId when repositoryId.PropertyType <> typeof<string> ->
                            Some $"{method_} {path}: {bodyType.Name}.RepositoryId isn't a string"
                        | Some _ when
                            ValidateIdsDecisions.validationModeForPath ValidateIdsDecisions.EntityKind.Repository path =
                                ValidateIdsDecisions.EntityValidationMode.Create
                            ->
                            None
                        | Some _ when ValidateIdsDecisions.deletedRepositoryGateApplies path properties -> None
                        | Some _ -> Some $"{method_} {path}: {bodyType.Name} names a repository, but the deleted-repository gate skips it")

        Assert.That(problems, Is.Empty)

    /// A gate-only path resolves nothing, and keeps RepositoryId for the gate.
    [<Test>]
    member _.GateOnlyPathsKeepOnlyRepositoryId() =
        let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>

        for path in ValidateIdsDecisions.gateOnlyPaths do
            let resolvable = ValidateIdsDecisions.resolvablePropertiesForPath path properties
            Assert.That(resolvable.RepositoryId, Is.EqualTo properties.RepositoryId, path)
            Assert.That({ resolvable with RepositoryId = None }, Is.EqualTo EntityProperties.Default, path)
            Assert.That(ValidateIdsDecisions.deletedRepositoryGateApplies path properties, Is.True, path)

        Assert.That(ValidateIdsDecisions.resolvablePropertiesForPath "/branch/get" properties, Is.EqualTo properties)

    /// The gate checks the repository ValidateIds resolved, or else a non-empty RepositoryId GUID from the body.
    [<Test>]
    member _.TheGateChecksTheResolvedOrRequestedRepository() =
        let resolved = Guid.NewGuid()
        let requested = Guid.NewGuid()
        let resolvedIds = ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Repository $"{resolved}" GraceIds.Default

        Assert.That(ValidateIdsDecisions.repositoryIdToGate resolvedIds $"{requested}", Is.EqualTo(Some resolved))
        Assert.That(ValidateIdsDecisions.repositoryIdToGate GraceIds.Default $"{requested}", Is.EqualTo(Some requested))
        Assert.That(ValidateIdsDecisions.repositoryIdToGate GraceIds.Default $"{Guid.Empty}", Is.EqualTo None)
        Assert.That(ValidateIdsDecisions.repositoryIdToGate GraceIds.Default "not-a-guid", Is.EqualTo None)
        Assert.That(ValidateIdsDecisions.repositoryIdToGate GraceIds.Default String.Empty, Is.EqualTo None)

open Giraffe
open Giraffe.EndpointRouting
open Microsoft.AspNetCore.Builder

/// Covers how ValidateIds identifies a route: from the endpoint routing selects, so each request path that routing maps to
/// one endpoint gets that endpoint's create, open, gate-only, and gated decisions (#1220, #1763).
[<Parallelizable(ParallelScope.All)>]
type DeletedRepositoryGateEndpointTests() =

    static let handler: HttpHandler = fun _ context -> Task.FromResult(Some context)

    /// Routes shaped like Startup's, for the routes whose gate or create decision differs.
    static let routes =
        [
            subRoute "/owner" [ POST [ route "/create" handler; route "/get" handler ] ]
            subRoute "/organization" [ POST [ route "/create" handler; route "/get" handler ] ]
            subRoute "/branch" [ POST [ route "/create" handler; route "/get" handler ] ]
            subRoute
                "/repository"
                [
                    POST
                        [
                            route "/create" handler
                            route "/get" handler
                            route "/undelete" handler
                            route "/delete" handler
                        ]
                ]
            subRoute "/approval/request" [ POST [ route "/_seedGenerated" handler ] ]
        ]

    /// Runs routing in memory, without a server, and returns the endpoint it selects for the request.
    static let selectEndpoint (method_: string) (path: string) =
        task {
            use app = WebApplication.CreateSlimBuilder().Build()
            let selected = ref (null: Microsoft.AspNetCore.Http.Endpoint)
            app.UseRouting() |> ignore
            app.MapGiraffeEndpoints(routes)

            app.Use(
                Func<HttpContext, RequestDelegate, Task>(fun context _ ->
                    selected.Value <- context.GetEndpoint()
                    Task.CompletedTask)
            )
            |> ignore

            let pipeline = (app :> IApplicationBuilder).Build()
            let context = DefaultHttpContext(RequestServices = app.Services)
            context.Request.Method <- method_
            context.Request.Path <- PathString(path)
            do! pipeline.Invoke(context)
            return selected.Value
        }

    /// A request path with a trailing slash selects the same endpoint and gets the same gate decision as the route itself.
    [<TestCase("/repository/get", "/repository/get", true, false, true)>]
    [<TestCase("/repository/get/", "/repository/get", true, false, true)>]
    [<TestCase("/repository/undelete/", "/repository/undelete", true, false, true)>]
    [<TestCase("/repository/delete/", "/repository/delete", false, false, true)>]
    [<TestCase("/repository/create/", "/repository/create", false, false, false)>]
    [<TestCase("/approval/request/_seedGenerated/", "/approval/request/_seedGenerated", false, true, true)>]
    member _.TheGateDecidesFromTheSelectedEndpoint(requestPath: string, routePath: string, open_: bool, gateOnly: bool, gated: bool) =
        task {
            let! endpoint = selectEndpoint "POST" requestPath
            Assert.That(endpoint, Is.Not.Null, $"Routing selects an endpoint for {requestPath}.")

            let gatePath = ValidateIdsDecisions.endpointPath endpoint requestPath
            let! error = ValidateIdsDecisions.deletedRepositoryErrorMessage "POST" gatePath (fun () -> Task.FromResult true)
            Assert.That(error.IsNone, Is.EqualTo open_, $"{requestPath}: open on a deleted repository")
            Assert.That(ValidateIdsDecisions.isGateOnlyPath gatePath, Is.EqualTo gateOnly, $"{requestPath}: gate-only")

            let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>
            let resolvable = ValidateIdsDecisions.resolvablePropertiesForPath gatePath properties
            Assert.That(resolvable.RepositoryName.IsSome, Is.EqualTo(not gateOnly), $"{requestPath}: resolves names")
            Assert.That(ValidateIdsDecisions.deletedRepositoryGateApplies gatePath properties, Is.EqualTo gated, $"{requestPath}: gated")
            Assert.That(gatePath, Is.EqualTo routePath, $"{requestPath}: decided as its endpoint's route")
        }

    /// A trailing slash doesn't change whether a route creates its entity (#1763). The body has names and no Ids: a create
    /// route requires the new entity's Id, and any other route accepts the names and goes on to look the entity up.
    [<TestCase("/owner", ValidateIdsDecisions.EntityKind.Owner)>]
    [<TestCase("/organization", ValidateIdsDecisions.EntityKind.Organization)>]
    [<TestCase("/repository", ValidateIdsDecisions.EntityKind.Repository)>]
    [<TestCase("/branch", ValidateIdsDecisions.EntityKind.Branch)>]
    member _.ATrailingSlashKeepsTheRoutesCreateDecision(area: string, entityKind: ValidateIdsDecisions.EntityKind) =
        task {
            let idIsRequired =
                match entityKind with
                | ValidateIdsDecisions.EntityKind.Owner -> OwnerError.getErrorMessage OwnerError.OwnerIdIsRequired
                | ValidateIdsDecisions.EntityKind.Organization -> OrganizationError.getErrorMessage OrganizationError.OrganizationIdIsRequired
                | ValidateIdsDecisions.EntityKind.Repository -> RepositoryError.getErrorMessage RepositoryError.RepositoryIdIsRequired
                | ValidateIdsDecisions.EntityKind.Branch -> BranchError.getErrorMessage BranchError.BranchIdIsRequired
                | _ -> failwith "Unexpected test case."

            let body =
                BodyWithAllEntityProperties(
                    OwnerName = "owner-name",
                    OrganizationName = "organization-name",
                    RepositoryName = "repository-name",
                    BranchName = "branch-name"
                )

            let properties = ValidateIdsDecisions.discoverEntityProperties typeof<BodyWithAllEntityProperties>

            for requestPath, expectedMode, expectedError in
                [
                    $"{area}/create", ValidateIdsDecisions.EntityValidationMode.Create, Some idIsRequired
                    $"{area}/create/", ValidateIdsDecisions.EntityValidationMode.Create, Some idIsRequired
                    $"{area}/get", ValidateIdsDecisions.EntityValidationMode.Existing, None
                    $"{area}/get/", ValidateIdsDecisions.EntityValidationMode.Existing, None
                ] do
                let! endpoint = selectEndpoint "POST" requestPath
                Assert.That(endpoint, Is.Not.Null, $"Routing selects an endpoint for {requestPath}.")

                let gatePath = ValidateIdsDecisions.endpointPath endpoint requestPath
                Assert.That(ValidateIdsDecisions.validationModeForPath entityKind gatePath, Is.EqualTo expectedMode, $"{requestPath}: mode")

                let! error = ValidateIdsDecisions.firstFormatError gatePath properties body
                Assert.That(error, Is.EqualTo expectedError, $"{requestPath}: format error")
        }

    /// Without a selected route endpoint, the decision falls back to the request path.
    [<Test>]
    member _.WithoutARouteEndpointTheGateUsesTheRequestPath() =
        Assert.That(ValidateIdsDecisions.endpointPath null "/repository/get", Is.EqualTo "/repository/get")

        let plainEndpoint = Microsoft.AspNetCore.Http.Endpoint(null, EndpointMetadataCollection.Empty, "plain")
        Assert.That(ValidateIdsDecisions.endpointPath plainEndpoint "/repository/get/", Is.EqualTo "/repository/get/")
