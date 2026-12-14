namespace Grace.Server.Middleware

open Grace.Types.Common
open Grace.Shared.Validation
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Routing
open System
open System.Reflection

/// Holds the PropertyInfo for each Entity Id and Name property.
type EntityProperties =
    {
        OwnerId: PropertyInfo option
        OwnerName: PropertyInfo option
        OrganizationId: PropertyInfo option
        OrganizationName: PropertyInfo option
        RepositoryId: PropertyInfo option
        RepositoryName: PropertyInfo option
        BranchId: PropertyInfo option
        BranchName: PropertyInfo option
    }

    static member Default =
        {
            OwnerId = None
            OwnerName = None
            OrganizationId = None
            OrganizationName = None
            RepositoryId = None
            RepositoryName = None
            BranchId = None
            BranchName = None
        }

/// Contains Grace Server validate ids decisions behavior and supporting helpers.
module ValidateIdsDecisions =

    /// Represents entity kind used by Grace Server APIs and background services.
    type EntityKind =
        | Owner = 0
        | Organization = 1
        | Repository = 2
        | Branch = 3

    /// Represents entity validation mode used by Grace Server APIs and background services.
    type EntityValidationMode =
        | Create = 0
        | Existing = 1

    /// Represents bad request response contract used by Grace Server APIs and background services.
    type BadRequestResponseContract = { StatusCode: int; Error: GraceError }

    /// Implements bad request response for the server request pipeline.
    let badRequestResponse error = { StatusCode = StatusCodes.Status400BadRequest; Error = error }

    /// Paths that we want to ignore, because they won't have Ids and Names in the body.
    let ignoredPaths = [ "/healthz"; "/notifications" ]

    /// Paths whose handlers read their own IDs from the body, with their own selectors and errors, so ValidateIds doesn't
    /// resolve them. It still blocks a request whose body names a deleted repository by RepositoryId (#1220).
    let gateOnlyPaths =
        [
            "/approval/request/_seedGenerated"
            "/admin/directory-version-size/diagnose"
            "/admin/text-content-size/diagnose"
            "/admin/artifact-size/diagnose"
            "/admin/library-content-size/diagnose"
            "/admin/manifest-contribution/diagnose"
        ]

    /// Determines whether ValidateIds only gates the path, without resolving its IDs.
    let isGateOnlyPath (path: string) =
        gateOnlyPaths
        |> List.exists (fun gateOnlyPath -> path.Equals(gateOnlyPath, StringComparison.InvariantCultureIgnoreCase))

    /// Determines whether ignored path.
    let isIgnoredPath (path: string) =
        ignoredPaths
        |> Seq.exists (fun ignoredPath -> path.StartsWith(ignoredPath, StringComparison.InvariantCultureIgnoreCase))

    /// The path the deleted-repository gate decides on: the selected endpoint's route pattern, so every request path that
    /// routing maps to one endpoint, such as `/repository/get/` and `/repository/get`, gets that endpoint's decision. Falls
    /// back to the request path when no route endpoint was selected.
    let endpointPath (endpoint: Endpoint) (requestPath: string) =
        match endpoint with
        | :? RouteEndpoint as routeEndpoint when not (String.IsNullOrEmpty routeEndpoint.RoutePattern.RawText) ->
            let routePath = routeEndpoint.RoutePattern.RawText

            if routePath.StartsWith('/') then routePath else $"/{routePath}"
        | _ -> requestPath

    /// Gets the parameter type for the endpoint from the endpoint metadata created in Startup.Server.fs.
    let tryGetBodyType (path: string) (endpoint: Endpoint) =
        if isIgnoredPath path
           || isNull endpoint
           || endpoint.Metadata.Count = 0 then
            None
        else
            endpoint.Metadata
            |> Seq.tryPick (function
                | :? Type as requestBodyType -> Some requestBodyType
                | _ -> None)

    /// Discovers entity properties used by request validation.
    let discoverEntityProperties (requestBodyType: Type) =
        let properties = requestBodyType.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)

        /// Checks if a property with the given name exists on the request body type.
        let findProperty name =
            properties
            |> Seq.tryFind (fun property -> property.Name = name)

        {
            OwnerId = findProperty (nameof OwnerId)
            OwnerName = findProperty (nameof OwnerName)
            OrganizationId = findProperty (nameof OrganizationId)
            OrganizationName = findProperty (nameof OrganizationName)
            RepositoryId = findProperty (nameof RepositoryId)
            RepositoryName = findProperty (nameof RepositoryName)
            BranchId = findProperty (nameof BranchId)
            BranchName = findProperty (nameof BranchName)
        }

    /// Implements path equals for the server request pipeline.
    let private pathEquals expectedPath (path: string) = path.Equals(expectedPath, StringComparison.InvariantCultureIgnoreCase)

    /// The properties ValidateIds resolves for a path. A gate-only path keeps only RepositoryId, which the deleted-repository
    /// gate reads; with no name properties, nothing is resolved.
    let resolvablePropertiesForPath (path: string) (entityProperties: EntityProperties) =
        if isGateOnlyPath path then
            { EntityProperties.Default with RepositoryId = entityProperties.RepositoryId }
        else
            entityProperties

    /// Implements validation mode for path for the server request pipeline.
    let validationModeForPath entityKind path =
        match entityKind with
        | EntityKind.Owner when pathEquals "/owner/create" path -> EntityValidationMode.Create
        | EntityKind.Organization when pathEquals "/organization/create" path -> EntityValidationMode.Create
        | EntityKind.Repository when pathEquals "/repository/create" path -> EntityValidationMode.Create
        | EntityKind.Branch when pathEquals "/branch/create" path -> EntityValidationMode.Create
        | _ -> EntityValidationMode.Existing

    /// Determines whether validate entity.
    let shouldValidateEntity currentError idProperty nameProperty =
        currentError |> Option.isNone
        && idProperty |> Option.isSome
        && nameProperty |> Option.isSome

    /// Selects the validation error message that matches the entity identifier currently being checked.
    let getEntityValidationErrorMessage entityKind validationMode id name =
        task {
            match entityKind, validationMode with
            | EntityKind.Owner, EntityValidationMode.Create ->
                let validations =
                    [|
                        Common.String.isNotEmpty id OwnerError.OwnerIdIsRequired
                        Common.Guid.isValidAndNotEmptyGuid id OwnerError.InvalidOwnerId
                        Common.String.isNotEmpty name OwnerError.OwnerNameIsRequired
                        Common.String.isValidGraceName name OwnerError.InvalidOwnerName
                        Common.Input.eitherIdOrNameMustBeProvided id name OwnerError.EitherOwnerIdOrOwnerNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(OwnerError.getErrorMessage error)
                | None -> return None
            | EntityKind.Owner, EntityValidationMode.Existing ->
                let validations =
                    [|
                        Common.Guid.isValidAndNotEmptyGuid id OwnerError.InvalidOwnerId
                        Common.String.isValidGraceName name OwnerError.InvalidOwnerName
                        Common.Input.eitherIdOrNameMustBeProvided id name OwnerError.EitherOwnerIdOrOwnerNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(OwnerError.getErrorMessage error)
                | None -> return None
            | EntityKind.Organization, EntityValidationMode.Create ->
                let validations =
                    [|
                        Common.String.isNotEmpty id OrganizationError.OrganizationIdIsRequired
                        Common.Guid.isValidAndNotEmptyGuid id OrganizationError.InvalidOrganizationId
                        Common.String.isNotEmpty name OrganizationError.OrganizationNameIsRequired
                        Common.String.isValidGraceName name OrganizationError.InvalidOrganizationName
                        Common.Input.eitherIdOrNameMustBeProvided id name OrganizationError.EitherOrganizationIdOrOrganizationNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(OrganizationError.getErrorMessage error)
                | None -> return None
            | EntityKind.Organization, EntityValidationMode.Existing ->
                let validations =
                    [|
                        Common.Guid.isValidAndNotEmptyGuid id OrganizationError.InvalidOrganizationId
                        Common.String.isValidGraceName name OrganizationError.InvalidOrganizationName
                        Common.Input.eitherIdOrNameMustBeProvided id name OrganizationError.EitherOrganizationIdOrOrganizationNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(OrganizationError.getErrorMessage error)
                | None -> return None
            | EntityKind.Repository, EntityValidationMode.Create ->
                let validations =
                    [|
                        Common.String.isNotEmpty id RepositoryError.RepositoryIdIsRequired
                        Common.Guid.isValidAndNotEmptyGuid id RepositoryError.InvalidRepositoryId
                        Common.String.isNotEmpty name RepositoryError.RepositoryNameIsRequired
                        Common.String.isValidGraceName name RepositoryError.InvalidRepositoryName
                        Common.Input.eitherIdOrNameMustBeProvided id name RepositoryError.EitherRepositoryIdOrRepositoryNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(RepositoryError.getErrorMessage error)
                | None -> return None
            | EntityKind.Repository, EntityValidationMode.Existing ->
                let validations =
                    [|
                        Common.Guid.isValidAndNotEmptyGuid id RepositoryError.InvalidRepositoryId
                        Common.String.isValidGraceName name RepositoryError.InvalidRepositoryName
                        Common.Input.eitherIdOrNameMustBeProvided id name RepositoryError.EitherRepositoryIdOrRepositoryNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(RepositoryError.getErrorMessage error)
                | None -> return None
            | EntityKind.Branch, EntityValidationMode.Create ->
                let validations =
                    [|
                        Common.String.isNotEmpty id BranchError.BranchIdIsRequired
                        Common.Guid.isValidAndNotEmptyGuid id BranchError.InvalidBranchId
                        Common.String.isNotEmpty name BranchError.BranchNameIsRequired
                        Common.String.isValidGraceName name BranchError.InvalidBranchName
                        Common.Input.eitherIdOrNameMustBeProvided id name BranchError.EitherBranchIdOrBranchNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(BranchError.getErrorMessage error)
                | None -> return None
            | EntityKind.Branch, EntityValidationMode.Existing ->
                let validations =
                    [|
                        Common.Guid.isValidAndNotEmptyGuid id BranchError.InvalidBranchId
                        Common.String.isValidGraceName name BranchError.InvalidBranchName
                        Common.Input.eitherIdOrNameMustBeProvided id name BranchError.EitherBranchIdOrBranchNameRequired
                    |]

                match! getFirstError validations with
                | Some error -> return Some(BranchError.getErrorMessage error)
                | None -> return None
            | _ -> return invalidArg (nameof entityKind) $"Unknown entity validation decision: {entityKind}/{validationMode}."
        }

    /// Implements not found error message for the server request pipeline.
    let notFoundErrorMessage entityKind id =
        let byId = not <| String.IsNullOrEmpty(id)

        match entityKind, byId with
        | EntityKind.Owner, true -> OwnerError.getErrorMessage OwnerError.OwnerIdDoesNotExist
        | EntityKind.Owner, false -> OwnerError.getErrorMessage OwnerError.OwnerDoesNotExist
        | EntityKind.Organization, true -> OrganizationError.getErrorMessage OrganizationError.OrganizationIdDoesNotExist
        | EntityKind.Organization, false -> OrganizationError.getErrorMessage OrganizationError.OrganizationDoesNotExist
        | EntityKind.Repository, true -> RepositoryError.getErrorMessage RepositoryError.RepositoryIdDoesNotExist
        | EntityKind.Repository, false -> RepositoryError.getErrorMessage RepositoryError.RepositoryDoesNotExist
        | EntityKind.Branch, true -> BranchError.getErrorMessage BranchError.BranchIdDoesNotExist
        | EntityKind.Branch, false -> BranchError.getErrorMessage BranchError.BranchDoesNotExist
        | _ -> invalidArg (nameof entityKind) $"Unknown entity kind: {entityKind}."

    /// Determines whether the deleted-repository gate applies to a request: its body has a RepositoryId and the request
    /// doesn't create the repository. ValidateIds and the route coverage test both use this decision.
    let deletedRepositoryGateApplies (path: string) (entityProperties: EntityProperties) =
        entityProperties.RepositoryId |> Option.isSome
        && not (isIgnoredPath path)
        && validationModeForPath EntityKind.Repository path = EntityValidationMode.Existing

    /// The repository the gate checks: the one ValidateIds resolved, or else the body's RepositoryId when it is a non-empty
    /// GUID. None when the body names no repository by ID.
    let repositoryIdToGate (graceIds: GraceIds) (requestedRepositoryId: string) =
        if graceIds.HasRepository then
            Some graceIds.RepositoryId
        else
            match Guid.TryParse requestedRepositoryId with
            | true, repositoryId when repositoryId <> Guid.Empty -> Some repositoryId
            | _ -> None

    /// The deleted-repository gate (#1220): a request that names a deleted repository answers 400 RepositoryIsDeleted,
    /// unless its endpoint's manifest entry keeps it open. Returns the error message, or None when the request goes on.
    /// `repositoryIsDeleted` is called only for an endpoint that isn't open.
    let deletedRepositoryErrorMessage (method_: string) (path: string) (repositoryIsDeleted: unit -> Threading.Tasks.Task<bool>) =
        task {
            if Grace.Server.Security.EndpointAuthorizationManifest.isOpenWhenRepositoryDeleted method_ path then
                return None
            else
                match! repositoryIsDeleted () with
                | true -> return Some(RepositoryError.getErrorMessage RepositoryError.RepositoryIsDeleted)
                | false -> return None
        }

    /// Adds entity id to the server request model.
    let withEntityId entityKind (id: string) graceIds =
        let parsedId = Guid.Parse(id)

        match entityKind with
        | EntityKind.Owner -> { graceIds with OwnerId = parsedId; OwnerIdString = id; HasOwner = true }
        | EntityKind.Organization -> { graceIds with OrganizationId = parsedId; OrganizationIdString = id; HasOrganization = true }
        | EntityKind.Repository -> { graceIds with RepositoryId = parsedId; RepositoryIdString = id; HasRepository = true }
        | EntityKind.Branch -> { graceIds with BranchId = parsedId; BranchIdString = id; HasBranch = true }
        | _ -> invalidArg (nameof entityKind) $"Unknown entity kind: {entityKind}."
