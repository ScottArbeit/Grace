namespace Grace.Server

open Giraffe
open Grace.Actors.Constants
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.ApplicationContext
open Grace.Server.Security
open Grace.Server.Services
open Grace.Server.Validations
open Grace.Shared
open Grace.Types.Owner
open Grace.Shared.Extensions
open Grace.Shared.Parameters.Owner
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Logging
open NodaTime
open System
open System.Collections.Generic
open System.Diagnostics
open System.Linq
open System.Threading.Tasks

/// Contains Grace Server owner behavior and supporting helpers.
module Owner =

    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> OwnerParameters> = 'T -> ValueTask<Result<unit, OwnerError>> array

    let log = ApplicationContext.loggerFactory.CreateLogger("Owner.Server")

    let activitySource = new ActivitySource("Owner")

    /// Generic processor for all Owner commands.
    let processCommandWithPostSuccess<'T when 'T :> OwnerParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> ValueTask<OwnerCommand>)
        (postSuccess: unit -> Task<Result<unit, CreatorScopeAdminGrant.CreatorAdminGrantFailure>>)
        =
        task {
            let commandName = context.Items["Command"] :?> string
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let parameterDictionary = Dictionary<string, obj>()

            try
                use activity = activitySource.StartActivity("processCommand", ActivityKind.Server)
                let! parameters = context |> parse<'T>
                parameterDictionary.AddRange(getParametersAsDictionary parameters)

                // We know these Id's from ValidateIds.Middleware, so let's set them so we never have to resolve them again.
                parameters.OwnerId <- graceIds.OwnerIdString

                /// Coordinates handle command processing for Grace Server.
                let handleCommand (ownerId: string) cmd =
                    task {
                        let t = cmd.GetType()

                        let isSupported =
                            not <| (isNull t.Namespace)
                            && t.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)

                        let ownerGuid = Guid.Parse(ownerId)
                        let actorProxy = Owner.CreateActorProxy ownerGuid (getCorrelationId context)
                        let metadata = createMetadata context

                        log.LogInformation(
                            "{CurrentInstant}: Owner.Server sending command {Command} to actor. CorrelationId: {CorrelationId}; OwnerId: {OwnerId}.",
                            getCurrentInstantExtended (),
                            getDiscriminatedUnionCaseName cmd,
                            metadata.CorrelationId,
                            ownerId
                        )

                        match! actorProxy.Handle cmd metadata with
                        | Ok graceReturnValue ->
                            log.LogInformation(
                                "{CurrentInstant}: Owner.Server received command result. CorrelationId: {CorrelationId}; OwnerId: {OwnerId}.",
                                getCurrentInstantExtended (),
                                metadata.CorrelationId,
                                ownerId
                            )

                            graceReturnValue
                                .enhance(parameterDictionary :> IReadOnlyDictionary<string, obj>)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance("Command", commandName)
                                .enhance ("Path", context.Request.Path.Value)
                            |> ignore

                            match! postSuccess () with
                            | Ok () -> return! context |> result200Ok graceReturnValue
                            | Error failure ->
                                let graceError = failure.GraceError

                                graceError
                                    .enhance(parameterDictionary)
                                    .enhance(nameof OwnerId, graceIds.OwnerId)
                                    .enhance("Command", commandName)
                                    .enhance ("Path", context.Request.Path.Value)
                                |> ignore

                                return!
                                    context
                                    |> CreatorScopeAdminGrant.postSuccessFailureResult failure
                        | Error graceError ->
                            graceError
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance("Command", commandName)
                                .enhance ("Path", context.Request.Path.Value)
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
                    "{CurrentInstant}: In Owner.Server.processCommand: validationsPassed: {validationsPassed}.",
                    getCurrentInstantExtended (),
                    validationsPassed
                )

                if validationsPassed then
                    let! cmd = command parameters

                    let! result = handleCommand graceIds.OwnerIdString cmd

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Finished {path}; Status code: {statusCode}; OwnerId: {ownerId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        context.Request.Path,
                        context.Response.StatusCode,
                        graceIds.OwnerIdString
                    )

                    return result
                else
                    let! error = validationResults |> getFirstError
                    let errorMessage = OwnerError.getErrorMessage error
                    log.LogDebug("{CurrentInstant}: error: {error}", getCurrentInstantExtended (), errorMessage)

                    let graceError =
                        (GraceError.Create errorMessage (getCorrelationId context))
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance("Command", commandName)
                            .enhance("Path", context.Request.Path.Value)
                            .enhance ("Error", errorMessage)

                    return! context |> result400BadRequest graceError
            with
            | ex ->
                log.LogError(
                    ex,
                    "{CurrentInstant}: Exception in Owner.Server.processCommand. CorrelationId: {correlationId}.",
                    getCurrentInstantExtended (),
                    (getCorrelationId context)
                )

                let graceError =
                    (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance ("Path", context.Request.Path.Value)

                return! context |> result500ServerError graceError
        }

    /// Coordinates process command processing for Grace Server.
    let processCommand<'T when 'T :> OwnerParameters> (context: HttpContext) (validations: Validations<'T>) (command: 'T -> ValueTask<OwnerCommand>) =
        processCommandWithPostSuccess context validations command (fun () -> Task.FromResult(Ok()))

    /// Runs an Owner query after its validations pass and sends `answer`'s body as the response's only body.
    /// Validation failures answer 400 and exceptions answer 500, each with a GraceError.
    let private processQueryAnswering<'T, 'U when 'T :> OwnerParameters>
        (route: string)
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (maxCount: int)
        (query: QueryResult<IOwnerActor, 'U>)
        (answer: 'U -> HttpContext -> Task<HttpContext option>)
        =
        task {
            use activity = activitySource.StartActivity("processQuery", ActivityKind.Server)
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let parameterDictionary = getParametersAsDictionary parameters

            try
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    // Get the actor proxy for this owner.
                    let actorProxy = Owner.CreateActorProxy graceIds.OwnerId correlationId

                    // Execute the query.
                    let! queryResult = query context maxCount actorProxy
                    return! answer queryResult context
                else
                    let! error = validationResults |> getFirstError

                    let graceError =
                        (GraceError.Create (OwnerError.getErrorMessage error) correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance ("Path", context.Request.Path.Value)

                    return! context |> result400BadRequest graceError
            with
            | ex ->
                let graceError =
                    (GraceError.Create $"{ExceptionResponse.Create ex}" correlationId)
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance ("Path", context.Request.Path.Value)

                do! logRequestFailure context route (ex.GetType().Name)
                return! context |> result500ServerError graceError
        }

    /// Generic processor for Owner queries that answer with the query's result wrapped in a GraceReturnValue.
    let processQuery<'T, 'U when 'T :> OwnerParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (maxCount: int)
        (query: QueryResult<IOwnerActor, 'U>)
        =
        processQueryAnswering "/owner/get" context parameters validations maxCount query (fun queryResult context ->
            let graceIds = getGraceIds context

            let graceReturnValue =
                (GraceReturnValue.Create queryResult (getCorrelationId context))
                    .enhance(getParametersAsDictionary parameters)
                    .enhance(nameof OwnerId, graceIds.OwnerId)
                    .enhance ("Path", context.Request.Path.Value)

            context |> result200Ok graceReturnValue)

    /// Processor for Owner queries whose documented answer is the query's result itself, with no GraceReturnValue
    /// around it.
    let processRawQuery<'T, 'U when 'T :> OwnerParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (maxCount: int)
        (query: QueryResult<IOwnerActor, 'U>)
        =
        processQueryAnswering "/owner/listOrganizations" context parameters validations maxCount query (fun queryResult context ->
            context |> result200Ok queryResult)

    /// Create an owner.
    let Create: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateOwnerParameters) =
                    [|
                        Owner.ownerIdDoesNotExist parameters.OwnerId parameters.CorrelationId OwnerIdAlreadyExists
                        Owner.ownerNameDoesNotExist parameters.OwnerName parameters.CorrelationId OwnerNameAlreadyExists
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CreateOwnerParameters) =
                    let ownerIdGuid = Guid.Parse(parameters.OwnerId)

                    Create(ownerIdGuid, OwnerName parameters.OwnerName)
                    |> returnValueTask

                /// Ensures creator admin before the handler returns success.
                let ensureCreatorAdmin () =
                    task {
                        let graceIds = getGraceIds context

                        match! CreatorScopeAdminGrant.ensureCreatorAdminForCreatedScope context (Grace.Types.Authorization.Scope.Owner graceIds.OwnerId) with
                        | Ok _ -> return Ok()
                        | Error error -> return Error error
                    }

                context.Items.Add("Command", nameof Create)
                return! processCommandWithPostSuccess context validations command ensureCreatorAdmin
            }

    /// Set the name of an owner.
    let SetName: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOwnerNameParameters) =
                    [|
                        String.isNotEmpty parameters.NewName OwnerError.OwnerNameIsRequired
                        String.isValidGraceName parameters.NewName OwnerError.InvalidOwnerName
                        Owner.ownerIsNotDeleted context parameters.CorrelationId OwnerError.OwnerIsDeleted
                        Owner.ownerNameDoesNotExist parameters.NewName parameters.CorrelationId OwnerError.OwnerNameAlreadyExists
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOwnerNameParameters) =
                    SetName(OwnerName parameters.NewName)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetName)
                return! processCommand context validations command
            }

    /// Set the owner type (Public, Private).
    let SetType: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOwnerTypeParameters) =
                    [|
                        String.isNotEmpty parameters.OwnerType OwnerError.OwnerTypeIsRequired
                        DiscriminatedUnion.isMemberOf<OwnerType, OwnerError> parameters.OwnerType OwnerError.InvalidOwnerType
                        Owner.ownerIsNotDeleted context parameters.CorrelationId OwnerError.OwnerIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOwnerTypeParameters) =
                    OwnerCommand.SetType(
                        discriminatedUnionFromString<OwnerType>(
                            parameters.OwnerType
                        )
                            .Value
                    )
                    |> returnValueTask

                context.Items.Add("Command", nameof SetType)
                return! processCommand context validations command
            }

    /// Set the owner search visibility (Visible, NotVisible).
    let SetSearchVisibility: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOwnerSearchVisibilityParameters) =
                    [|
                        String.isNotEmpty parameters.SearchVisibility OwnerError.SearchVisibilityIsRequired
                        DiscriminatedUnion.isMemberOf<SearchVisibility, OwnerError> parameters.SearchVisibility OwnerError.InvalidSearchVisibility
                        Owner.ownerIsNotDeleted context parameters.CorrelationId OwnerIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOwnerSearchVisibilityParameters) =
                    OwnerCommand.SetSearchVisibility(
                        Utilities
                            .discriminatedUnionFromString<SearchVisibility>(
                                parameters.SearchVisibility
                            )
                            .Value
                    )
                    |> returnValueTask

                context.Items.Add("Command", nameof SetSearchVisibility)
                return! processCommand context validations command
            }

    /// Set the owner's description.
    let SetDescription: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetOwnerDescriptionParameters) =
                    [|
                        String.isNotEmpty parameters.Description OwnerError.DescriptionIsRequired
                        String.maxLength parameters.Description 2048 OwnerError.DescriptionIsTooLong
                        Owner.ownerIsNotDeleted context parameters.CorrelationId OwnerError.OwnerIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetOwnerDescriptionParameters) =
                    OwnerCommand.SetDescription(parameters.Description)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetDescription)
                return! processCommand context validations command
            }

    /// List the organizations for an owner.
    let ListOrganizations: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: ListOrganizationsParameters) =
                        [|
                            Guid.isValidAndNotEmptyGuid parameters.OwnerId OwnerError.InvalidOwnerId
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IOwnerActor) = actorProxy.ListOrganizations(getCorrelationId context)

                    let! parameters = context |> parse<ListOrganizationsParameters>
                    // The documented answer is the OrganizationId -> OrganizationName map itself.
                    return! processRawQuery context parameters validations 1 query
                with
                | ex ->
                    do! logRequestFailure context "/owner/listOrganizations" (ex.GetType().Name)

                    return!
                        context
                        |> result500ServerError (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Delete an owner.
    let Delete: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: DeleteOwnerParameters) =
                    [|
                        String.isNotEmpty parameters.DeleteReason OwnerError.DeleteReasonIsRequired
                        Owner.ownerIsNotDeleted context parameters.CorrelationId OwnerError.OwnerIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: DeleteOwnerParameters) =
                    OwnerCommand.DeleteLogical(parameters.Force, parameters.DeleteReason)
                    |> returnValueTask

                context.Items.Add("Command", nameof Delete)
                return! processCommand context validations command
            }

    /// Undelete a previously-deleted owner.
    let Undelete: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: OwnerParameters) =
                    [|
                        Owner.ownerIsDeleted context parameters.CorrelationId OwnerError.OwnerIsNotDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: OwnerParameters) = OwnerCommand.Undelete |> returnValueTask

                context.Items.Add("Command", nameof Undelete)
                return! processCommand context validations command
            }

    /// Get an owner.
    let Get: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetOwnerParameters) =
                        [|
                            Owner.ownerIsNotDeleted context parameters.CorrelationId OwnerError.OwnerIsDeleted
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IOwnerActor) = actorProxy.Get(getCorrelationId context)

                    let! parameters = context |> parse<GetOwnerParameters>

                    let! result = processQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; OwnerId: {ownerId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.OwnerIdString
                    )

                    return result
                with
                | ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; OwnerId: {ownerId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.OwnerIdString
                    )

                    let graceError =
                        (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance ("Path", context.Request.Path.Value)

                    return! context |> result500ServerError graceError
            }
