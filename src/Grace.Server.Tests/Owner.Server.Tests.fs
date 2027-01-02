namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Validation.Errors
open Grace.Shared.Utilities
open NUnit.Framework
open System
open System.Net
open Grace.Types.Common
open Grace.Types

/// Captures owner values used by the test suite.
[<Parallelizable(ParallelScope.All)>]
type Owner() =

    /// Builds a deterministic owner for integration setup fixture for the server integration owner assertions.
    let createOwnerAsync () =
        task {
            let createdOwnerId = $"{Guid.NewGuid()}"
            let parameters = Parameters.Owner.CreateOwnerParameters()
            parameters.OwnerId <- createdOwnerId
            parameters.OwnerName <- $"AssertionOwner{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/owner/create", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            return createdOwnerId
        }

    /// Gets owner from the running test server.
    let getOwnerAsync ownerId =
        task {
            let parameters = Parameters.Owner.GetOwnerParameters()
            parameters.OwnerId <- ownerId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/owner/get", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"))

            let returnValue = deserialize<GraceReturnValue<Owner.OwnerDto>> responseText
            return returnValue.ReturnValue
        }

    /// Builds a create request with a fresh ID so a duplicate can only be a name collision.
    let newOrganization owner name =
        let parameters = Parameters.Organization.CreateOrganizationParameters()
        parameters.OwnerId <- owner
        parameters.OrganizationId <- $"{Guid.NewGuid()}"
        parameters.OrganizationName <- name
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Renames by ID so the test does not depend on resolving a former or current name.
    let renameOrganization (organization: Parameters.Organization.CreateOrganizationParameters) name =
        let parameters = Parameters.Organization.SetOrganizationNameParameters()
        parameters.OwnerId <- organization.OwnerId
        parameters.OrganizationId <- organization.OrganizationId
        parameters.NewName <- name
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Checks the exact error for a second Organization taking a name this Owner already uses.
    let expectDuplicateCreateAsync owner name =
        task {
            use! response = Client.PostAsync("/organization/create", createJsonContent (newOrganization owner name))
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(OrganizationError.getErrorMessage OrganizationError.OrganizationNameAlreadyExists), body)
        }

    /// Requires a successful Organization operation and returns its response for any further checks.
    let requireOkAsync (path: string) (parameters: obj) =
        task {
            use! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Create checks the latest name, frees earlier names, and limits the check to this Owner.
    [<Test>]
    member _.CreateChecksTheCurrentOrganizationNameWithinTheOwner() =
        task {
            let! owner = createOwnerAsync ()
            let organization = newOrganization owner "original"
            let! _ = requireOkAsync "/organization/create" organization
            let! _ = requireOkAsync "/organization/setName" (renameOrganization organization "intermediate")
            let! _ = requireOkAsync "/organization/setName" (renameOrganization organization "current")
            do! expectDuplicateCreateAsync owner "CURRENT"
            let! _ = requireOkAsync "/organization/create" (newOrganization owner "original")
            let! _ = requireOkAsync "/organization/create" (newOrganization owner "intermediate")
            let! otherOwner = createOwnerAsync ()
            let! _ = requireOkAsync "/organization/create" (newOrganization otherOwner "current")
            ()
        }

    /// An Organization can keep its name or change its case, and create still treats that name as taken.
    [<Test>]
    member _.OrganizationKeepsItsNameAcrossCaseOnlyChanges() =
        task {
            let! owner = createOwnerAsync ()
            let organization = newOrganization owner "sample"
            let! _ = requireOkAsync "/organization/create" organization
            do! expectDuplicateCreateAsync owner "sample"
            let! _ = requireOkAsync "/organization/setName" (renameOrganization organization "sample")
            let! _ = requireOkAsync "/organization/setName" (renameOrganization organization "Sample")
            do! expectDuplicateCreateAsync owner "SAMPLE"

            let read = Parameters.Organization.GetOrganizationParameters()
            read.OwnerId <- owner
            read.OrganizationId <- organization.OrganizationId
            read.CorrelationId <- generateCorrelationId ()
            let! body = requireOkAsync "/organization/get" read
            let stored = deserialize<GraceReturnValue<Organization.OrganizationDto>> body
            Assert.That(stored.ReturnValue.OrganizationName, Is.EqualTo("Sample"), body)
        }

    /// A logically deleted Organization keeps its current name for undelete.
    [<Test>]
    member _.CreateRejectsTheCurrentNameOfALogicallyDeletedOrganization() =
        task {
            let! owner = createOwnerAsync ()
            let organization = newOrganization owner "first"
            let! _ = requireOkAsync "/organization/create" organization
            let! _ = requireOkAsync "/organization/setName" (renameOrganization organization "reserved")
            let delete = Parameters.Organization.DeleteOrganizationParameters()
            delete.OwnerId <- owner
            delete.OrganizationId <- organization.OrganizationId
            delete.DeleteReason <- "Check name retention until permanent deletion"
            delete.CorrelationId <- generateCorrelationId ()
            let! _ = requireOkAsync "/organization/delete" delete
            do! expectDuplicateCreateAsync owner "RESERVED"
        }

    /// Done when (#1153): `POST /owner/listOrganizations` answers with only the OrganizationId -> OrganizationName map,
    /// and a `POST /owner/get` on the same client right after it succeeds.
    [<Test>]
    member public this.OwnerReadOnTheSameClientAfterListingOrganizationsSucceeds() =
        task {
            let! createdOwnerId = createOwnerAsync ()
            let organizationParameters = Parameters.Organization.CreateOrganizationParameters()
            organizationParameters.OwnerId <- createdOwnerId
            organizationParameters.OrganizationId <- $"{Guid.NewGuid()}"
            organizationParameters.OrganizationName <- $"ListedOrganization{Guid.NewGuid():N}"
            organizationParameters.CorrelationId <- generateCorrelationId ()
            let! created = Client.PostAsync("/organization/create", createJsonContent organizationParameters)
            let! createdText = created.Content.ReadAsStringAsync()
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), createdText)

            let client, openedConnections = createConnectionCountingClient ()
            use client = client

            let listParameters = Parameters.Owner.ListOrganizationsParameters()
            listParameters.OwnerId <- createdOwnerId
            listParameters.CorrelationId <- generateCorrelationId ()
            use! listed = client.PostAsync("/owner/listOrganizations", createJsonContent listParameters)
            let! listedText = listed.Content.ReadAsStringAsync()
            Assert.That(listed.StatusCode, Is.EqualTo(HttpStatusCode.OK), listedText)

            // Parsing the whole body fails if anything follows the map.
            use document = System.Text.Json.JsonDocument.Parse listedText

            let organizations =
                document.RootElement.EnumerateObject()
                |> Seq.map (fun organization -> organization.Name, organization.Value.GetString())
                |> List.ofSeq

            Assert.That(
                organizations,
                Is.EqualTo
                    [
                        organizationParameters.OrganizationId, organizationParameters.OrganizationName
                    ],
                listedText
            )

            let getParameters = Parameters.Owner.GetOwnerParameters()
            getParameters.OwnerId <- createdOwnerId
            getParameters.CorrelationId <- generateCorrelationId ()
            use! read = client.PostAsync("/owner/get", createJsonContent getParameters)
            let! readText = read.Content.ReadAsStringAsync()
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"The read after the listing must succeed. Body: {readText}")
            Assert.That(openedConnections (), Is.EqualTo 1, "The listing must leave its connection open for the read after it.")
        }

    /// Verifies the set description with valid values scenario.
    [<Test>]
    member public this.SetDescriptionWithValidValues() =
        task {
            let! createdOwnerId = createOwnerAsync ()
            let parameters = Parameters.Owner.SetOwnerDescriptionParameters()
            let expectedDescription = $"Description set at {getCurrentInstantExtended ()}."

            parameters.Description <- expectedDescription
            parameters.OwnerId <- createdOwnerId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/owner/setDescription", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            Assert.That(returnValue.CorrelationId, Is.Not.Empty)

            let! stored = getOwnerAsync createdOwnerId
            Assert.That(stored.OwnerId, Is.EqualTo(Guid.Parse(createdOwnerId)))
            Assert.That(stored.Description, Is.EqualTo(expectedDescription))
        }

    /// An Owner can be read again after a delete and an undelete.
    [<Test>]
    member _.DeletedOwnerCanBeRestored() =
        task {
            let! createdOwnerId = createOwnerAsync ()

            let deleteParameters =
                Parameters.Owner.DeleteOwnerParameters(
                    OwnerId = createdOwnerId,
                    Force = true,
                    DeleteReason = "retired",
                    CorrelationId = generateCorrelationId ()
                )

            let! deleted = Client.PostAsync("/owner/delete", createJsonContent deleteParameters)
            let! deletedBody = deleted.Content.ReadAsStringAsync()
            Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK), deletedBody)

            let undeleteParameters = Parameters.Owner.UndeleteOwnerParameters(OwnerId = createdOwnerId, CorrelationId = generateCorrelationId ())
            let! restored = Client.PostAsync("/owner/undelete", createJsonContent undeleteParameters)
            let! restoredBody = restored.Content.ReadAsStringAsync()
            Assert.That(restored.StatusCode, Is.EqualTo(HttpStatusCode.OK), restoredBody)

            let! stored = getOwnerAsync createdOwnerId
            Assert.That(stored.DeletedAt.IsNone, Is.True)
            do! PublishedAnswerCheck.SaveForSdkDecoders("owner-delete.json", deleted)
        }

    /// Verifies the set type to public scenario.
    [<Test>]
    member public this.SetTypeToPublic() =
        task {
            let parameters = Parameters.Owner.SetOwnerTypeParameters()
            parameters.OwnerType <- "Public"
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setType", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            let ownerGuid = Common.requireGuidProperty (nameof OwnerId) returnValue.Properties[nameof OwnerId]
            Assert.That(ownerGuid, Is.EqualTo(Guid.Parse(ownerId)))
        }

    /// Verifies the set type to private scenario.
    [<Test>]
    member public this.SetTypeToPrivate() =
        task {
            let parameters = Parameters.Owner.SetOwnerTypeParameters()
            parameters.OwnerType <- "Private"
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setType", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            let ownerGuid = Common.requireGuidProperty (nameof OwnerId) returnValue.Properties[nameof OwnerId]
            Assert.That(ownerGuid, Is.EqualTo(Guid.Parse(ownerId)))
        }

    /// Verifies the set type to invalid type scenario.
    [<Test>]
    member public this.SetTypeToInvalidType() =
        task {
            let parameters = Parameters.Owner.SetOwnerTypeParameters()
            parameters.OwnerType <- "Not a valid owner type"
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setType", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.InvalidOwnerType))
        }

    /// Verifies the set type to empty type scenario.
    [<Test>]
    member public this.SetTypeToEmptyType() =
        task {
            let parameters = Parameters.Owner.SetOwnerTypeParameters()
            parameters.OwnerType <- String.Empty
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setType", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.OwnerTypeIsRequired))
        }

    /// Verifies the set description with invalid description scenario.
    [<Test>]
    member public this.SetDescriptionWithInvalidDescription() =
        task {
            let! createdOwnerId = createOwnerAsync ()
            let baseline = "Owner description should survive invalid update."

            let validParameters = Parameters.Owner.SetOwnerDescriptionParameters()
            validParameters.Description <- baseline
            validParameters.OwnerId <- createdOwnerId
            validParameters.CorrelationId <- generateCorrelationId ()

            let! validResponse = Client.PostAsync("/owner/setDescription", createJsonContent validParameters)
            validResponse.EnsureSuccessStatusCode() |> ignore

            let parameters = Parameters.Owner.SetOwnerDescriptionParameters()
            parameters.Description <- "a".PadRight(2049, 'a')
            parameters.OwnerId <- createdOwnerId
            parameters.CorrelationId <- generateCorrelationId ()
            let! response = Client.PostAsync("/owner/setDescription", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.DescriptionIsTooLong))
            Assert.That(error.CorrelationId, Is.Not.Empty)

            let! stored = getOwnerAsync createdOwnerId
            Assert.That(stored.Description, Is.EqualTo(baseline))
        }

    /// Verifies the set description with invalid owner ID scenario.
    [<Test>]
    member public this.SetDescriptionWithInvalidOwnerId() =
        task {
            let parameters = Parameters.Owner.SetOwnerDescriptionParameters()

            parameters.Description <- $"Description set at {getCurrentInstantExtended ()}."
            parameters.OwnerId <- "this is not an owner id"

            let! response = Client.PostAsync("/owner/setDescription", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.InvalidOwnerId))
        }

    /// Verifies the set description with empty description scenario.
    [<Test>]
    member public this.SetDescriptionWithEmptyDescription() =
        task {
            let parameters = Parameters.Owner.SetOwnerDescriptionParameters()

            parameters.Description <- ""
            parameters.OwnerId <- ownerId

            let! response = Client.PostAsync("/owner/setDescription", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! responseStream = response.Content.ReadAsStreamAsync()
            let! error = deserializeAsync<GraceError> responseStream
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.DescriptionIsRequired))
        }

    /// Verifies the set description with empty owner ID scenario.
    [<Test>]
    member public this.SetDescriptionWithEmptyOwnerId() =
        task {
            let parameters = Parameters.Owner.SetOwnerDescriptionParameters()
            parameters.Description <- $"Description set at {getCurrentInstantExtended ()}."
            parameters.OwnerId <- ""
            let! response = Client.PostAsync("/owner/setDescription", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! responseStream = response.Content.ReadAsStreamAsync()
            let! error = deserializeAsync<GraceError> responseStream
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.EitherOwnerIdOrOwnerNameRequired))
        }

    /// Verifies the set search visibility to visible scenario.
    [<Test>]
    member public this.SetSearchVisibilityToVisible() =
        task {
            let! createdOwnerId = createOwnerAsync ()
            let parameters = Parameters.Owner.SetOwnerSearchVisibilityParameters()
            parameters.SearchVisibility <- "Visible"
            parameters.OwnerId <- createdOwnerId
            parameters.CorrelationId <- generateCorrelationId ()
            let! response = Client.PostAsync("/owner/setSearchVisibility", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            let ownerGuid = Common.requireGuidProperty (nameof OwnerId) returnValue.Properties[nameof OwnerId]
            Assert.That(ownerGuid, Is.EqualTo(Guid.Parse(createdOwnerId)))

            let! stored = getOwnerAsync createdOwnerId
            Assert.That(stored.SearchVisibility, Is.EqualTo(SearchVisibility.Visible))
        }

    /// Verifies the set search visibility to not visible scenario.
    [<Test>]
    member public this.SetSearchVisibilityToNotVisible() =
        task {
            let parameters = Parameters.Owner.SetOwnerSearchVisibilityParameters()
            parameters.SearchVisibility <- "NotVisible"
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setSearchVisibility", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            let ownerGuid = Common.requireGuidProperty (nameof OwnerId) returnValue.Properties[nameof OwnerId]
            Assert.That(ownerGuid, Is.EqualTo(Guid.Parse(ownerId)))
        }

    /// Verifies the set search visibility to invalid visibility scenario.
    [<Test>]
    member public this.SetSearchVisibilityToInvalidVisibility() =
        task {
            let parameters = Parameters.Owner.SetOwnerSearchVisibilityParameters()
            parameters.SearchVisibility <- "Not a valid search visibility"
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setSearchVisibility", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.InvalidSearchVisibility))
        }

    /// Verifies the set search visibility to empty visibility scenario.
    [<Test>]
    member public this.SetSearchVisibilityToEmptyVisibility() =
        task {
            let parameters = Parameters.Owner.SetOwnerSearchVisibilityParameters()
            parameters.SearchVisibility <- String.Empty
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setSearchVisibility", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.SearchVisibilityIsRequired))
        }

    /// Verifies the set name to valid name scenario.
    [<Test>]
    member public this.SetNameToValidName() =
        task {
            let! createdOwnerId = createOwnerAsync ()
            let parameters = Parameters.Owner.SetOwnerNameParameters()
            parameters.NewName <- $"NewOwnerName{rnd.NextInt64()}"
            parameters.OwnerId <- createdOwnerId
            parameters.CorrelationId <- generateCorrelationId ()
            let! response = Client.PostAsync("/owner/setName", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            let ownerGuid = Common.requireGuidProperty (nameof OwnerId) returnValue.Properties[nameof OwnerId]
            Assert.That(ownerGuid, Is.EqualTo(Guid.Parse(createdOwnerId)))

            let! stored = getOwnerAsync createdOwnerId
            Assert.That(stored.OwnerName, Is.EqualTo(parameters.NewName))
        }

    /// Verifies the set name to invalid name scenario.
    [<Test>]
    member public this.SetNameToInvalidName() =
        task {
            let parameters = Parameters.Owner.SetOwnerNameParameters()
            parameters.NewName <- "doesn't match Regex"
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setName", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.InvalidOwnerName))
        }

    /// Verifies the set name to empty name scenario.
    [<Test>]
    member public this.SetNameToEmptyName() =
        task {
            let parameters = Parameters.Owner.SetOwnerNameParameters()
            parameters.NewName <- ""
            parameters.OwnerId <- ownerId
            let! response = Client.PostAsync("/owner/setName", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage OwnerError.OwnerNameIsRequired))
        }
