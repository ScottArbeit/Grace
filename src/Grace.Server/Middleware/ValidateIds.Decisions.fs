namespace Grace.Server.Middleware

open Grace.Server.Security
open Grace.Server.Services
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

    /// Why ValidateIds stops a request before its route runs.
    [<RequireQualifiedAccess>]
    type ValidateIdsRefusal =
        /// A malformed Id or Name, or an Owner that doesn't exist: 400 with the precise message. Owner names are public.
        | BadRequest of GraceError
        /// An Organization, Repository or Branch that doesn't resolve: the not-found answer a hidden one gets (#1117).
        | NotFound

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

    /// The path ValidateIds makes its route decisions on, such as whether a request creates its entity: the selected
    /// endpoint's route pattern, so every request path that routing maps to one endpoint, such as `/repository/get/` and
    /// `/repository/get`, gets that endpoint's decision. Falls back to the request path when no route endpoint was selected.
    let endpointPath (endpoint: Endpoint) (requestPath: string) =
        match endpoint with
        | :? RouteEndpoint as routeEndpoint when not (String.IsNullOrEmpty routeEndpoint.RoutePattern.RawText) ->
            let routePath = routeEndpoint.RoutePattern.RawText

            if routePath.StartsWith('/') then routePath else $"/{routePath}"
        | _ -> requestPath

    /// Gets the parameter type for the endpoint from the endpoint metadata created in Startup.Server.fs.
    let tryGetBodyType (path: string) (endpoint: Endpoint) =
        if isIgnoredPath path || isNull endpoint || endpoint.Metadata.Count = 0 then
            None
        else
            endpoint.Metadata
            |> Seq.tryPick (function
                | :? Type as requestBodyType -> Some requestBodyType
                | _ -> None)

    /// The request body types ValidateIds has read from endpoint metadata, cached by the endpoint each request matched.
    /// A path isn't a route: a POST and a GET can share one, and a route with a token in it matches many. Keying by
    /// endpoint gives every route its own metadata and keeps one entry per route. Ignored paths are checked on each
    /// request, not cached.
    type BodyTypeCache() =
        let bodyTypes = System.Collections.Concurrent.ConcurrentDictionary<Endpoint, Type option>()

        /// The request body type for the endpoint this request matched, or None for an ignored path or no endpoint.
        member _.Resolve(path: string, endpoint: Endpoint) =
            if isIgnoredPath path || isNull endpoint then
                None
            else
                bodyTypes.GetOrAdd(endpoint, (fun endpoint -> tryGetBodyType path endpoint))

    /// Discovers entity properties used by request validation.
    let discoverEntityProperties (requestBodyType: Type) =
        let properties = requestBodyType.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)

        /// Checks if a property with the given name exists on the request body type.
        let findProperty name = properties |> Seq.tryFind (fun property -> property.Name = name)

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

    /// The message for an Owner that doesn't exist, by Id or by name. Owner names are public, so it stays precise.
    let ownerNotFoundErrorMessage id =
        if String.IsNullOrEmpty(id) then
            OwnerError.getErrorMessage OwnerError.OwnerDoesNotExist
        else
            OwnerError.getErrorMessage OwnerError.OwnerIdDoesNotExist

    /// The refusal for an entity that didn't resolve. An Owner keeps its precise 400. An Organization, Repository or Branch
    /// gets the not-found answer that a route guard gives one the caller can't see, so a missing entity and a hidden one
    /// can't be told apart (#1117).
    let unresolvedEntityRefusal entityKind id correlationId =
        match entityKind with
        | EntityKind.Owner -> ValidateIdsRefusal.BadRequest(GraceError.Create (ownerNotFoundErrorMessage id) correlationId)
        | EntityKind.Organization
        | EntityKind.Repository
        | EntityKind.Branch -> ValidateIdsRefusal.NotFound
        | _ -> invalidArg (nameof entityKind) $"Unknown entity kind: {entityKind}."

    /// Policy routes use the supplied RepositoryId as the actor key. Reject name-only requests before resolving any names.
    let approvalPolicyRepositoryError (repositoryId: string) =
        match Guid.TryParse repositoryId with
        | true, id when id <> Guid.Empty -> None
        | _ -> Some "RepositoryId is required and must be a non-empty GUID."

    /// Checks the format of every Owner, Organization, Repository and Branch Id and Name the request body carries, in that
    /// order, before any of them is resolved. A malformed Branch name must fail the same way whether the Repository before
    /// it exists, is hidden, or is missing, so no format check may wait until after a lookup (#1117).
    let firstFormatError path (entityProperties: EntityProperties) (requestBody: obj) =
        task {
            let entities =
                [
                    EntityKind.Owner, entityProperties.OwnerId, entityProperties.OwnerName
                    EntityKind.Organization, entityProperties.OrganizationId, entityProperties.OrganizationName
                    EntityKind.Repository, entityProperties.RepositoryId, entityProperties.RepositoryName
                    EntityKind.Branch, entityProperties.BranchId, entityProperties.BranchName
                ]

            let mutable firstError =
                match requestBody with
                | :? Grace.Shared.Parameters.Approval.ApprovalPolicyParameters as policy -> approvalPolicyRepositoryError policy.RepositoryId
                | _ -> None

            for entityKind, idProperty, nameProperty in entities do
                if shouldValidateEntity firstError idProperty nameProperty then
                    let id = idProperty.Value.GetValue(requestBody) :?> string
                    let name = nameProperty.Value.GetValue(requestBody) :?> string
                    let! error = getEntityValidationErrorMessage entityKind (validationModeForPath entityKind path) id name
                    firstError <- error

            return firstError
        }

    /// Writes a refusal: 400 with its error, or the shared not-found answer.
    let respondToRefusal (refusal: ValidateIdsRefusal) (context: HttpContext) =
        match refusal with
        | ValidateIdsRefusal.BadRequest error -> context |> result400BadRequest error
        | ValidateIdsRefusal.NotFound -> EntityNotFound.respond context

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
