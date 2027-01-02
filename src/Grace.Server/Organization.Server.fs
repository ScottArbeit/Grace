namespace Grace.Server

open Giraffe
open Grace.Actors.Constants
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.Security
open Grace.Server.Services
open Grace.Server.Validations
open Grace.Shared
open Grace.Shared.Extensions
open Grace.Shared.Parameters.Organization
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Utilities
open Grace.Types.Organization
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Contains Grace Server organization behavior and supporting helpers.
module Organization =

    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> OrganizationParameters> = 'T -> ValueTask<Result<unit, OrganizationError>> array

    let log = ApplicationContext.loggerFactory.CreateLogger("Organization.Server")

    /// Coordinates process command processing for Grace Server. When `bindToRequestOwner` is set, the command carries the
    /// owner the request was authorized under, and the Organization actor refuses it unless it still records that owner.
    let private processOrganizationCommand<'T when 'T :> OrganizationParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> ValueTask<OrganizationCommand>)
        (postSuccess: unit -> Task<Result<unit, CreatorScopeAdminGrant.CreatorAdminGrantFailure>>)
        (bindToRequestOwner: bool)
        =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let parameterDictionary = Dictionary<string, obj>()

            try
                let commandName = context.Items["Command"] :?> string
                let! parameters = context |> parse<'T>
                parameterDictionary.AddRange(getParametersAsDictionary parameters)

                // We know these Id's from ValidateIds.Middleware, so let's set them so we never have to resolve them again.
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString

                /// Coordinates handle command processing for Grace Server.
                let handleCommand (organizationId: string) cmd =
                    task {
                        let organizationGuid = Guid.Parse(organizationId)
                        let actorProxy = Organization.CreateActorProxy organizationGuid correlationId

                        let metadata = createMetadata context

                        if bindToRequestOwner then
                            metadata.Properties[nameof OwnerId] <- graceIds.OwnerIdString

                        match! actorProxy.Handle cmd metadata with
                        | Ok graceReturnValue ->
                            graceReturnValue
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance("Command", commandName)
                                .enhance("Path", context.Request.Path.Value)
                            |> ignore

                            match! postSuccess () with
                            | Ok() -> return! context |> result200Ok graceReturnValue
                            | Error failure ->
                                let graceError = failure.GraceError

                                graceError
                                    .enhance(parameterDictionary)
                                    .enhance(nameof OwnerId, graceIds.OwnerId)
                                    .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                    .enhance("Command", commandName)
                                    .enhance("Path", context.Request.Path.Value)
                                |> ignore

                                return! context |> CreatorScopeAdminGrant.postSuccessFailureResult failure
                        | Error graceError when graceError.Error = QueryUnavailableMessage ->
                            return! returnResult StatusCodes.Status503ServiceUnavailable graceError context
                        | Error graceError ->
                            graceError
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance("Command", commandName)
                                .enhance("Path", context.Request.Path.Value)
                            |> ignore

                            log.LogDebug(
                                "{CurrentInstant}: In Branch.Server.handleCommand: error from actorProxy.Handle: {error}",
                                getCurrentInstantExtended (),
                                (graceError.ToString())
                            )

                            return! context |> result400BadRequest graceError
                    }

                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                log.LogDebug(
                    "{CurrentInstant}: In Organization.Server.processCommand: validationsPassed: {validationsPassed}.",
                    getCurrentInstantExtended (),
                    validationsPassed
                )

                if validationsPassed then
                    let! cmd = command parameters
                    let! result = handleCommand graceIds.OrganizationIdString cmd

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Finished {path}; Status code: {statusCode}; OwnerId: {ownerId}; OrganizationId: {organizationId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        context.Request.Path,
                        context.Response.StatusCode,
                        graceIds.OwnerIdString,
                        graceIds.OrganizationIdString
                    )

                    return result
                else
                    let! error = validationResults |> getFirstError
                    let errorMessage = OrganizationError.getErrorMessage error
                    log.LogDebug("{CurrentInstant}: error: {error}", getCurrentInstantExtended (), errorMessage)

                    let graceError =
                        (GraceError.Create errorMessage (getCorrelationId context))
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance("Command", commandName)
                            .enhance("Path", context.Request.Path.Value)
                            .enhance("Error", errorMessage)

                    return! context |> result400BadRequest graceError
            with
            | :? QueryUnavailableException as ex ->
                return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create ex.Message correlationId) context
            | ex ->
                log.LogError(
                    ex,
                    "{CurrentInstant}: Exception in Organization.Server.processCommand. CorrelationId: {correlationId}.",
                    getCurrentInstantExtended (),
                    (getCorrelationId context)
                )

                let graceError =
                    (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance("Path", context.Request.Path.Value)

                return! context |> result500ServerError graceError
        }

    /// Coordinates process command with post success processing for Grace Server.
    let processCommandWithPostSuccess<'T when 'T :> OrganizationParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> ValueTask<OrganizationCommand>)
        (postSuccess: unit -> Task<Result<unit, CreatorScopeAdminGrant.CreatorAdminGrantFailure>>)
        =
        processOrganizationCommand context validations command postSuccess false

    /// Processes a command that requires OrganizationAdmin. The Organization actor refuses it unless the organization is
    /// still recorded under the owner the request was authorized against (#1254).
    let processCommandBoundToRequestOwner<'T when 'T :> OrganizationParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> ValueTask<OrganizationCommand>)
        =
        processOrganizationCommand context validations command (fun () -> Task.FromResult(Ok())) true

    /// Runs an Organization query after its validations pass and sends `answer`'s body as the response's only body.
    /// Validation failures answer 400 and exceptions answer 500, each with a GraceError.
    let private processQueryAnswering<'T, 'U when 'T :> OrganizationParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (maxCount: int)
        (query: QueryResult<IOrganizationActor, 'U>)
        (answer: 'U -> HttpContext -> Task<HttpContext option>)
        =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let parameterDictionary = getParametersAsDictionary parameters

            try
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    // Get the actor proxy for this organization.
                    let organizationGuid = Guid.Parse(graceIds.OrganizationIdString)
                    let actorProxy = Organization.CreateActorProxy organizationGuid correlationId

                    // Execute the query.
                    let! queryResult = query context maxCount actorProxy
                    return! answer queryResult context
                else
                    let! error = validationResults |> getFirstError

                    let graceError =
                        (GraceError.Create (OrganizationError.getErrorMessage error) correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance("Path", context.Request.Path.Value)

                    return! context |> result400BadRequest graceError
            with
            | :? System.InvalidOperationException as ex when ex.Message = QueryUnavailableMessage ->
                return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create QueryUnavailableMessage correlationId) context
            | ex ->
                let graceError =
                    (GraceError.Create $"{ExceptionResponse.Create ex}" correlationId)
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance("Path", context.Request.Path.Value)

                let! response = context |> result500ServerError graceError
                let route = Middleware.ValidateIdsDecisions.endpointPath (context.GetEndpoint()) "/organization"
                do! logRequestFailure context route (ex.GetType().Name)
                return response
        }

    /// Generic processor for Organization queries that answer with the query's result wrapped in a GraceReturnValue.
    let processQuery<'T, 'U when 'T :> OrganizationParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (maxCount: int)
        (query: QueryResult<IOrganizationActor, 'U>)
        =
        processQueryAnswering context parameters validations maxCount query (fun queryResult context ->
            let graceIds = getGraceIds context

            let graceReturnValue =
                (GraceReturnValue.Create queryResult (getCorrelationId context))
                    .enhance(getParametersAsDictionary parameters)
                    .enhance(nameof OwnerId, graceIds.OwnerId)
                    .enhance(nameof OrganizationId, graceIds.OrganizationId)
                    .enhance("Path", context.Request.Path.Value)

            context |> result200Ok graceReturnValue)

    /// Processor for Organization queries whose documented answer is the query's result itself, with no
    /// GraceReturnValue around it.
    let processRawQuery<'T, 'U when 'T :> OrganizationParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (maxCount: int)
        (query: QueryResult<IOrganizationActor, 'U>)
        =
        processQueryAnswering context parameters validations maxCount query (fun queryResult context -> context |> result200Ok queryResult)

    /// Create an organization.
    let Create: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateOrganizationParameters) =
                    [|
                        Organization.organizationDoesNotExist
                            parameters.OwnerId
                            parameters.OwnerName
                            parameters.OrganizationId
                            parameters.OrganizationName
                            parameters.CorrelationId
                            OrganizationIdAlreadyExists
                        Organization.organizationNameIsUniqueWithinOwner
                            None
                            parameters.OrganizationName
                            context
                            parameters.CorrelationId
                            OrganizationNameAlreadyExists
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CreateOrganizationParameters) =
                    task {
                        let ownerIdGuid = Guid.Parse(parameters.OwnerId)
                        let organizationIdGuid = Guid.Parse(parameters.OrganizationId)
                        return Create(organizationIdGuid, OrganizationName parameters.OrganizationName, ownerIdGuid)
                    }
                    |> ValueTask<OrganizationCommand>

                /// Ensures creator admin before the handler returns success.
                let ensureCreatorAdmin () =
                    task {
                        let graceIds = getGraceIds context

                        match!
                            CreatorScopeAdminGrant.ensureCreatorAdminForCreatedScope
                                context
                                (Grace.Types.Authorization.Scope.Organization(graceIds.OwnerId, graceIds.OrganizationId))
                        with
                        | Ok _ -> return Ok()
                        | Error error -> return Error error
                    }

                log.LogDebug("{CurrentInstant}: In Grace.Server.Create.", getCurrentInstantExtended ())
                context.Items.Add("Command", nameof Create)
                return! processCommandWithPostSuccess context validations command ensureCreatorAdmin
            }

    /// Set the name of an organization.
    let SetName: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOrganizationNameParameters) =
                    [|
                        String.isNotEmpty parameters.NewName OrganizationError.OrganizationNameIsRequired
                        String.isValidGraceName parameters.NewName OrganizationError.InvalidOrganizationName
                        Organization.organizationIsNotDeleted context parameters.CorrelationId OrganizationError.OrganizationIsDeleted
                        Organization.organizationNameIsUniqueWithinOwner
                            (Some (getGraceIds context).OrganizationId)
                            parameters.NewName
                            context
                            parameters.CorrelationId
                            OrganizationError.OrganizationNameAlreadyExists
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOrganizationNameParameters) = SetName(OrganizationName parameters.NewName) |> returnValueTask

                context.Items.Add("Command", nameof SetName)
                return! processCommandBoundToRequestOwner context validations command
            }

    /// Set the type of an organization (Public, Private).
    let SetType: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOrganizationTypeParameters) =
                    [|
                        DiscriminatedUnion.isMemberOf<OrganizationType, OrganizationError> parameters.OrganizationType OrganizationError.InvalidOrganizationType
                        Organization.organizationIsNotDeleted context parameters.CorrelationId OrganizationError.OrganizationIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOrganizationTypeParameters) =
                    SetType(discriminatedUnionFromString<OrganizationType>(parameters.OrganizationType).Value)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetType)
                return! processCommandBoundToRequestOwner context validations command
            }

    /// Set the search visibility of an organization (Visible, Hidden).
    let SetSearchVisibility: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOrganizationSearchVisibilityParameters) =
                    [|
                        String.isNotEmpty parameters.SearchVisibility SearchVisibilityIsRequired
                        DiscriminatedUnion.isMemberOf<SearchVisibility, OrganizationError> parameters.SearchVisibility OrganizationError.InvalidSearchVisibility
                        Organization.organizationIsNotDeleted context parameters.CorrelationId OrganizationError.OrganizationIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOrganizationSearchVisibilityParameters) =
                    SetSearchVisibility(discriminatedUnionFromString<SearchVisibility>(parameters.SearchVisibility).Value)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetSearchVisibility)
                return! processCommandBoundToRequestOwner context validations command
            }

    /// Set the description of an organization.
    let SetDescription: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOrganizationDescriptionParameters) =
                    [|
                        String.isNotEmpty parameters.Description OrganizationError.DescriptionIsRequired
                        String.maxLength parameters.Description 2048 OrganizationError.DescriptionIsTooLong
                        Organization.organizationIsNotDeleted context parameters.CorrelationId OrganizationError.OrganizationIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOrganizationDescriptionParameters) = SetDescription(parameters.Description) |> returnValueTask

                context.Items.Add("Command", nameof SetDescription)
                return! processCommandBoundToRequestOwner context validations command
            }

    /// List the repositories of an organization.
    let ListRepositories: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: ListRepositoriesParameters) =
                        [|
                            Organization.organizationIsNotDeleted context parameters.CorrelationId OrganizationIsDeleted
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IOrganizationActor) = actorProxy.ListRepositories(getCorrelationId context)

                    let! parameters = context |> parse<ListRepositoriesParameters>
                    // The documented answer is the RepositoryId -> RepositoryName map itself.
                    return! processRawQuery context parameters validations 1 query
                with ex ->
                    let! response =
                        context
                        |> result500ServerError (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))

                    do! logRequestFailure context "/organization/listRepositories" (ex.GetType().Name)
                    return response
            }

    /// Delete an organization.
    let Delete: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: DeleteOrganizationParameters) =
                    [|
                        String.isNotEmpty parameters.DeleteReason OrganizationError.DeleteReasonIsRequired
                        Organization.organizationIsNotDeleted context parameters.CorrelationId OrganizationError.OrganizationIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: DeleteOrganizationParameters) = DeleteLogical(parameters.Force, parameters.DeleteReason) |> returnValueTask

                context.Items.Add("Command", nameof DeleteLogical)
                return! processCommandBoundToRequestOwner context validations command
            }

    /// Undelete a previous-deleted organization.
    let Undelete: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: OrganizationParameters) =
                    [|
                        Organization.organizationIsDeleted context parameters.CorrelationId OrganizationIsNotDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: OrganizationParameters) = Undelete |> returnValueTask

                context.Items.Add("Command", nameof Undelete)
                return! processCommandBoundToRequestOwner context validations command
            }

    /// Get an organization.
    let Get: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetOrganizationParameters) =
                        [|
                            Organization.organizationIsNotDeleted context parameters.CorrelationId OrganizationIsDeleted
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IOrganizationActor) =
                        task { return! actorProxy.Get(getCorrelationId context) }

                    let! parameters = context |> parse<GetOrganizationParameters>
                    let! result = processQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; OwnerId: {ownerId}; OrganizationId: {organizationId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.OwnerIdString,
                        graceIds.OrganizationIdString
                    )

                    return result
                with ex ->
                    let graceError =
                        (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance("Path", context.Request.Path.Value)

                    let! response = context |> result500ServerError graceError
                    do! logRequestFailure context "/organization/get" (ex.GetType().Name)
                    return response
            }
