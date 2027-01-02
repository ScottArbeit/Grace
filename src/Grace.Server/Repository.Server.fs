namespace Grace.Server

open FSharpPlus
open Giraffe
open Grace.Actors
open Grace.Actors.Constants
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.Security
open Grace.Server.Services
open Grace.Server.Validations
open Grace.Shared
open Grace.Shared.Authorization
open Grace.Shared.Extensions
open Grace.Shared.Parameters.Repository
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Repository
open Grace.Types.Common
open Grace.Types.Visibility
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation
open Grace.Shared.Validation.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NodaTime
open System
open System.Collections.Generic
open System.Globalization
open System.Threading.Tasks
open System.Text.Json

/// Contains Grace Server repository behavior and supporting helpers.
module Repository =

    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> RepositoryParameters> = 'T -> ValueTask<Result<unit, RepositoryError>> array

    let log = ApplicationContext.loggerFactory.CreateLogger("Repository.Server")

    /// Applies branch visibility before route-level limits so hidden branches do not create observable list gaps.
    let private filterObservableBranches (context: HttpContext) maxCount (branches: BranchDto seq) =
        task {
            let visibleBranches = List<BranchDto>()
            use enumerator = branches.GetEnumerator()

            let mutable keepScanning = visibleBranches.Count < maxCount && enumerator.MoveNext()

            while keepScanning do
                let! isObservable = BranchAudience.canObserveBranch context enumerator.Current

                if isObservable then
                    visibleBranches.Add enumerator.Current

                keepScanning <- visibleBranches.Count < maxCount && enumerator.MoveNext()

            return visibleBranches.ToArray()
        }

    /// Use the mapped user ID for matching retries, never a shared display name.
    let private creatorId (context: HttpContext) = PrincipalMapper.tryGetUserId context.User |> Option.defaultValue ""

    /// Coordinates process command with post success processing for Grace Server.
    let processCommandWithPostSuccess<'T when 'T :> RepositoryParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> ValueTask<RepositoryCommand>)
        (postSuccess: RepositoryCommand -> GraceReturnValue<string> -> Task<Result<unit, CreatorScopeAdminGrant.CreatorAdminGrantFailure>>)
        =
        task {
            let graceIds = getGraceIds context
            let parameterDictionary = Dictionary<string, obj>()

            try
                let commandName = context.Items["Command"] :?> string
                let correlationId = getCorrelationId context
                let! parameters = context |> parse<'T>
                parameterDictionary.AddRange(getParametersAsDictionary parameters)

                // We know these Id's from ValidateIds.Middleware, so let's set them so we never have to resolve them again.
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Coordinates handle command processing for Grace Server.
                let handleCommand repositoryId cmd =
                    task {
                        let actorProxy = Repository.CreateActorProxy repositoryId correlationId

                        let metadata = createMetadata context

                        let requestMetadata =
                            match cmd with
                            | RepositoryCommand.Create _ -> { metadata with Principal = creatorId context }
                            | _ -> metadata

                        match! actorProxy.Handle cmd requestMetadata with
                        | Ok graceReturnValue ->
                            graceReturnValue
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                .enhance("Command", commandName)
                                .enhance("Path", context.Request.Path.Value)
                            |> ignore

                            match! postSuccess cmd graceReturnValue with
                            | Ok() ->
                                match cmd with
                                | RepositoryCommand.Create(name, id, _, _, _) ->
                                    return!
                                        context
                                        |> result200Ok (CreateRepositoryResult.FromSuccess id name graceReturnValue)
                                | _ -> return! context |> result200Ok graceReturnValue
                            | Error failure ->
                                let graceError = failure.GraceError

                                graceError
                                    .enhance(parameterDictionary)
                                    .enhance(nameof OwnerId, graceIds.OwnerId)
                                    .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                    .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                    .enhance("Command", commandName)
                                    .enhance("Path", context.Request.Path.Value)
                                |> ignore

                                return! context |> CreatorScopeAdminGrant.postSuccessFailureResult failure
                        | Error graceError ->
                            graceError
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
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

                log.LogDebug(
                    "{CurrentInstant}: ****In Repository.Server.processCommand; about to run validations: CorrelationId: {correlationId}; RepositoryId: {repositoryId}.",
                    getCurrentInstantExtended (),
                    correlationId,
                    graceIds.RepositoryIdString
                )

                let validationResults = validations parameters

                let! validationsPassed = validationResults |> allPass

                log.LogDebug(
                    "{CurrentInstant}: ****In Repository.Server.processCommand: CorrelationId: {correlationId}; RepositoryId: {repositoryId}; validationsPassed: {validationsPassed}.",
                    getCurrentInstantExtended (),
                    correlationId,
                    graceIds.RepositoryIdString,
                    validationsPassed
                )

                if validationsPassed then
                    let! cmd = command parameters
                    let! result = handleCommand graceIds.RepositoryId cmd

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Finished {path}; Status code: {statusCode}; OwnerId: {ownerId}; OrganizationId: {organizationId}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        context.Request.Path,
                        context.Response.StatusCode,
                        graceIds.OwnerIdString,
                        graceIds.OrganizationIdString,
                        graceIds.RepositoryIdString
                    )

                    return result
                else
                    let! error = validationResults |> getFirstError
                    let errorMessage = getErrorOptionMessage error
                    log.LogDebug("{CurrentInstant}: error: {error}", getCurrentInstantExtended (), errorMessage)

                    let graceError =
                        (GraceError.Create errorMessage correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance("Command", commandName)
                            .enhance("Path", context.Request.Path.Value)
                            .enhance("Error", errorMessage)

                    return! context |> result400BadRequest graceError
            with
            | :? QueryUnavailableException as ex ->
                return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create ex.Message (getCorrelationId context)) context
            | ex ->
                log.LogError(
                    ex,
                    "{CurrentInstant}: Exception in Repository.Server.processCommand; Path: {path}; CorrelationId: {correlationId}.",
                    getCurrentInstantExtended (),
                    context.Request.Path,
                    (getCorrelationId context)
                )

                let graceError =
                    (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance("Path", context.Request.Path.Value)

                return!
                    context
                    |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex graceError
        }

    /// Coordinates process command processing for Grace Server.
    let processCommand<'T when 'T :> RepositoryParameters> (context: HttpContext) (validations: Validations<'T>) (command: 'T -> ValueTask<RepositoryCommand>) =
        processCommandWithPostSuccess context validations command (fun _ _ -> Task.FromResult(Ok()))

    /// Coordinates process query processing for Grace Server.
    let processQuery<'T, 'U when 'T :> RepositoryParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (maxCount: int)
        (query: QueryResult<IRepositoryActor, 'U>)
        =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let parameterDictionary = getParametersAsDictionary parameters

            try
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    // Get the actor proxy for the repository.
                    let actorProxy = Repository.CreateActorProxy graceIds.RepositoryId correlationId

                    // Execute the query.
                    let! queryResult = query context maxCount actorProxy

                    // Wrap the query result in a GraceReturnValue.
                    let graceReturnValue =
                        (GraceReturnValue.Create queryResult correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance("Path", context.Request.Path.Value)

                    return! context |> result200Ok graceReturnValue
                else
                    let! error = validationResults |> getFirstError

                    let graceError =
                        (GraceError.Create (getErrorOptionMessage error) correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance("Path", context.Request.Path.Value)

                    return! context |> result400BadRequest graceError
            with
            | :? QueryUnavailableException as ex ->
                return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create ex.Message correlationId) context
            | ex ->
                log.LogError(
                    ex,
                    "{CurrentInstant}: Exception in Repository.Server.processQuery; Path: {path}; CorrelationId: {correlationId}.",
                    getCurrentInstantExtended (),
                    context.Request.Path,
                    correlationId
                )

                let graceError =
                    (GraceError.Create $"{ExceptionResponse.Create ex}" correlationId)
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance("Path", context.Request.Path.Value)

                return!
                    context
                    |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex graceError
        }

    /// Create a new repository.
    let Create: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                context.Items.Add("Command", nameof Create)
                let graceIds = getGraceIds context

                /// Compare all immutable facts before excluding this ID from the name check.
                let request (parameters: CreateRepositoryParameters) =
                    RepositoryCommand.Create(
                        parameters.RepositoryName,
                        graceIds.RepositoryId,
                        graceIds.OwnerId,
                        graceIds.OrganizationId,
                        parameters.ObjectStorageProvider
                    )

                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateRepositoryParameters) =
                    [|
                        task {
                            let actor = Repository.CreateActorProxy graceIds.RepositoryId parameters.CorrelationId
                            let! accepted = actor.CanCreate (request parameters) (creatorId context)
                            return if accepted then Ok() else Error RepositoryIdAlreadyExists
                        }
                        |> ValidationResult
                        Repository.repositoryNameIsUniqueForRename
                            parameters.RepositoryId
                            parameters.OwnerId
                            parameters.OrganizationId
                            parameters.RepositoryName
                            parameters.CorrelationId
                            RepositoryNameAlreadyExists
                    |]

                /// Use the same immutable facts for admission and execution.
                let command parameters = ValueTask<RepositoryCommand>(request parameters)

                /// Complete only after the creator's access has been confirmed.
                let ensureCreatorAdmin cmd prepared =
                    let scope = Grace.Types.Authorization.Scope.Repository(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId)
                    let assign () = CreatorScopeAdminGrant.ensureCreatorAdminForCreatedScope context scope

                    let confirm () =
                        let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

                        evaluator.CheckAsync(
                            PrincipalMapper.getPrincipals context.User,
                            PrincipalMapper.getEffectiveClaims context.User,
                            CreatorScopeAdminGrant.adminOperationForScope scope,
                            CreatorScopeAdminGrant.resourceForScope scope
                        )

                    let finish () =
                        let metadata = { createMetadata context with Principal = creatorId context }
                        let actor = Repository.CreateActorProxy graceIds.RepositoryId metadata.CorrelationId
                        actor.CompleteCreation cmd metadata

                    CreatorScopeAdminGrant.finishRepositoryCreation prepared assign confirm finish

                return! processCommandWithPostSuccess context validations command ensureCreatorAdmin
            }

    /// Sets the search visibility of the repository.
    let SetVisibility: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetRepositoryVisibilityParameters) =
                    [|
                        Repository.visibilityIsValid parameters.Visibility InvalidVisibilityValue
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetRepositoryVisibilityParameters) =
                    SetRepositoryType(discriminatedUnionFromString<RepositoryType>(parameters.Visibility).Value)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetRepositoryType)
                return! processCommand context validations command
            }

    /// Sets the number of days to keep an entity that has been logically deleted. After this time expires, the entity will be physically deleted.
    let SetLogicalDeleteDays: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetLogicalDeleteDaysParameters) =
                    [|
                        Repository.daysIsValid parameters.LogicalDeleteDays InvalidLogicalDeleteDaysValue
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetLogicalDeleteDaysParameters) = SetLogicalDeleteDays(parameters.LogicalDeleteDays) |> returnValueTask

                context.Items.Add("Command", nameof SetLogicalDeleteDays)
                return! processCommand context validations command
            }

    /// Sets the number of days to keep saves in the repository.
    let SetSaveDays: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetSaveDaysParameters) =
                    [|
                        Repository.daysIsValid parameters.SaveDays InvalidSaveDaysValue
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetSaveDaysParameters) = SetSaveDays(parameters.SaveDays) |> returnValueTask

                context.Items.Add("Command", nameof SetSaveDays)
                return! processCommand context validations command
            }

    /// Sets the number of days to keep checkpoints in the repository.
    let SetCheckpointDays: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetCheckpointDaysParameters) =
                    [|
                        Repository.daysIsValid parameters.CheckpointDays InvalidCheckpointDaysValue
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetCheckpointDaysParameters) = SetCheckpointDays(parameters.CheckpointDays) |> returnValueTask

                context.Items.Add("Command", nameof SetCheckpointDays)
                return! processCommand context validations command
            }

    /// Sets the number of days to keep diff contents in the database.
    let SetDiffCacheDays: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetDiffCacheDaysParameters) =
                    [|
                        Repository.daysIsValid parameters.DiffCacheDays InvalidDiffCacheDaysValue
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetDiffCacheDaysParameters) = SetDiffCacheDays(parameters.DiffCacheDays) |> returnValueTask

                context.Items.Add("Command", nameof SetDiffCacheDays)
                return! processCommand context validations command
            }

    /// Sets the number of days to keep recursive directory version contents in the database.
    let SetDirectoryVersionCacheDays: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetDirectoryVersionCacheDaysParameters) =
                    [|
                        Repository.daysIsValid parameters.DirectoryVersionCacheDays InvalidDirectoryVersionCacheDaysValue
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetDirectoryVersionCacheDaysParameters) =
                    SetDirectoryVersionCacheDays(parameters.DirectoryVersionCacheDays)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetDirectoryVersionCacheDays)
                return! processCommand context validations command
            }

    /// Sets the status of the repository (Public, Private).
    let SetStatus: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetRepositoryStatusParameters) =
                    [|
                        String.isNotEmpty parameters.Status InvalidRepositoryStatus
                        DiscriminatedUnion.isMemberOf<RepositoryStatus, RepositoryError> parameters.Status InvalidRepositoryStatus
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetRepositoryStatusParameters) =
                    SetRepositoryStatus(discriminatedUnionFromString<RepositoryStatus>(parameters.Status).Value)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetRepositoryStatus)
                return! processCommand context validations command
            }

    /// Sets whether the repository allows large files.
    let SetAllowsLargeFiles: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetAllowsLargeFilesParameters) =
                    [|
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetAllowsLargeFilesParameters) = SetAllowsLargeFiles(parameters.AllowsLargeFiles) |> returnValueTask

                context.Items.Add("Command", nameof SetAllowsLargeFiles)
                return! processCommand context validations command
            }

    /// Sets whether the repository allows anonymous access.
    let SetAnonymousAccess: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetAnonymousAccessParameters) =
                    [|
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetAnonymousAccessParameters) = SetAnonymousAccess(parameters.AnonymousAccess) |> returnValueTask

                context.Items.Add("Command", nameof SetAnonymousAccess)
                return! processCommand context validations command
            }

    /// Sets the default server API version for the repository.
    let SetDefaultServerApiVersion: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetDefaultServerApiVersionParameters) =
                    [|
                        String.isNotEmpty parameters.DefaultServerApiVersion InvalidServerApiVersion
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetDefaultServerApiVersionParameters) =
                    SetDefaultServerApiVersion(parameters.DefaultServerApiVersion)
                    |> returnValueTask

                context.Items.Add("Command", nameof SetDefaultServerApiVersion)
                return! processCommand context validations command
            }

    /// Sets the conflict resolution policy for the repository.
    let SetConflictResolutionPolicy: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetConflictResolutionPolicyParameters) =
                    [|
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                        Repository.toConflictResolutionPolicy parameters.ConflictResolutionPolicy parameters.ConfidenceThreshold
                        |> Result.map ignore
                        |> returnValueTask
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetConflictResolutionPolicyParameters) =
                    // The validations already refused any request that doesn't convert.
                    Repository.toConflictResolutionPolicy parameters.ConflictResolutionPolicy parameters.ConfidenceThreshold
                    |> Result.get
                    |> SetConflictResolutionPolicy
                    |> returnValueTask

                context.Items.Add("Command", nameof SetConflictResolutionPolicy)
                return! processCommand context validations command
            }

    /// Sets whether or not to keep saves in the repository.
    let SetRecordSaves: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: RecordSavesParameters) =
                    [|
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: RecordSavesParameters) = SetRecordSaves(parameters.RecordSaves) |> returnValueTask

                context.Items.Add("Command", nameof SetRecordSaves)
                return! processCommand context validations command
            }

    /// Sets the description of the repository.
    let SetDescription: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetRepositoryDescriptionParameters) =
                    [|
                        String.isNotEmpty parameters.Description DescriptionIsRequired
                        String.maxLength parameters.Description 2048 DescriptionIsTooLong
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetRepositoryDescriptionParameters) = SetDescription(parameters.Description) |> returnValueTask

                context.Items.Add("Command", nameof SetDescription)
                return! processCommand context validations command
            }

    /// Sets the name of the repository.
    let SetName: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetRepositoryNameParameters) =
                    [|
                        String.isNotEmpty parameters.NewName RepositoryNameIsRequired
                        String.isValidGraceName parameters.NewName InvalidRepositoryName
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                        Repository.repositoryNameIsUniqueForRename
                            parameters.RepositoryId
                            parameters.OwnerId
                            parameters.OrganizationId
                            parameters.NewName
                            parameters.CorrelationId
                            RepositoryNameAlreadyExists
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetRepositoryNameParameters) = SetName(parameters.NewName) |> returnValueTask

                context.Items.Add("Command", nameof SetName)
                return! processCommand context validations command
            }

    /// Deletes the repository.
    let Delete: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: DeleteRepositoryParameters) =
                    [|
                        String.isNotEmpty parameters.DeleteReason DeleteReasonIsRequired
                        Repository.repositoryIsNotDeleted context parameters.CorrelationId RepositoryIsDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: DeleteRepositoryParameters) = DeleteLogical(parameters.Force, parameters.DeleteReason) |> returnValueTask

                context.Items.Add("Command", nameof DeleteLogical)
                return! processCommand context validations command
            }

    /// Undeletes a previously-deleted repository.
    let Undelete: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: RepositoryParameters) =
                    [|
                        Repository.repositoryIsDeleted context parameters.CorrelationId RepositoryIsNotDeleted
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: RepositoryParameters) = Undelete |> returnValueTask

                context.Items.Add("Command", nameof Undelete)
                return! processCommand context validations command
            }

    /// Checks if a repository exists with the given parameters.
    let Exists: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = context.Items[nameof GraceIds] :?> GraceIds

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: RepositoryParameters) = [||]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IRepositoryActor) =
                        task { return! actorProxy.Exists(getCorrelationId context) }

                    let! parameters = context |> parse<RepositoryParameters>
                    let! result = processQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Checks if a repository is empty - that is, just created - or not.
    let IsEmpty: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = context.Items[nameof GraceIds] :?> GraceIds

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: RepositoryParameters) = [||]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IRepositoryActor) =
                        task { return! actorProxy.IsEmpty(getCorrelationId context) }

                    let! parameters = context |> parse<RepositoryParameters>
                    let! result = processQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Decides whether a Repository record answers for the repository a request names (#1155). A record that is gone
    /// (never written, or physically deleted) or that Grace recorded under another owner or organization doesn't, even
    /// when a server's cache still lists the repository for the request's owner and organization. A logically deleted
    /// record still answers.
    let recordAnswersRequest (graceIds: GraceIds) (repository: RepositoryDto) =
        repository.UpdatedAt.IsSome
        && repository.OwnerId = graceIds.OwnerId
        && repository.OrganizationId = graceIds.OrganizationId

    /// Reads the Repository record once for `POST /repository/get` and returns it only when it answers for the request;
    /// otherwise `None`, which the route answers with the not-found answer ValidateIds gives a missing repository. The
    /// read is the route's one Repository grain call, so the check costs no extra call on a warm cache.
    let readRepositoryForRequest (graceIds: GraceIds) (readRepository: unit -> Task<RepositoryDto>) =
        task {
            let! repository = readRepository ()

            if recordAnswersRequest graceIds repository then
                return Some repository
            else
                return None
        }

    /// Gets a repository.
    let Get: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: RepositoryParameters) = [||]

                    let correlationId = getCorrelationId context
                    let! parameters = context |> parse<RepositoryParameters>
                    let actorProxy = Repository.CreateActorProxy graceIds.RepositoryId correlationId

                    // A cached name can outlive the repository. Check the resolved record's current and created names.
                    let readRepository () =
                        if String.IsNullOrEmpty(parameters.RepositoryId) then
                            actorProxy.GetIfNamed parameters.RepositoryName correlationId
                        else
                            actorProxy.Get correlationId

                    let! result =
                        task {
                            match! readRepositoryForRequest graceIds readRepository with
                            | Some repository ->
                                /// Answers with the record already read, so the route makes one Repository grain call.
                                let query (_: HttpContext) (_: int) (_: IRepositoryActor) = Task.FromResult repository
                                return! processQuery context parameters validations 1 query
                            | None -> return! EntityNotFound.respond context
                        }

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Gets a repository's branches.
    let GetBranches: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = context.Items[nameof GraceIds] :?> GraceIds

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetBranchesParameters) = [| Number.isWithinRange parameters.MaxCount 1 1000 InvalidMaxCountValue |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IRepositoryActor) =
                        task {
                            let graceIds = context.Items[nameof GraceIds] :?> GraceIds
                            let includeDeleted = context.Items["IncludeDeleted"] :?> bool

                            let! branches =
                                getBranches
                                    graceIds.OwnerId
                                    graceIds.OrganizationId
                                    graceIds.RepositoryId
                                    Int32.MaxValue
                                    includeDeleted
                                    (getCorrelationId context)

                            return! filterObservableBranches context maxCount branches
                        }

                    let! parameters = context |> parse<GetBranchesParameters>
                    context.Items.Add("IncludeDeleted", parameters.IncludeDeleted)
                    let! result = processQuery context parameters validations parameters.MaxCount query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Count repeated IDs before any query deduplicates them. Read one extra entry to distinguish an oversized list from a full one.
    let internal validateLookupIds (ids: Guid seq) (emptyError: RepositoryError) =
        let limit = 1000
        let listed = if isNull ids then [||] else ids |> Seq.truncate (limit + 1) |> Seq.toArray

        if listed.Length = 0 then Error(RepositoryError.getErrorMessage emptyError)
        elif listed.Length > limit then Error $"Provide at most {limit} IDs per lookup."
        else Ok listed

    /// Preserve the request metadata that processQuery adds when validation fails before a lookup.
    let private lookupBadRequest<'T when 'T :> RepositoryParameters> (context: HttpContext) (parameters: 'T) message =
        let graceIds = getGraceIds context

        let graceError =
            (GraceError.Create message (getCorrelationId context))
                .enhance(getParametersAsDictionary parameters)
                .enhance(nameof OwnerId, graceIds.OwnerId)
                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                .enhance("Path", context.Request.Path.Value)

        context |> result400BadRequest graceError

    /// Looks up References in the resolved Repository. Startup requires RepositoryRead once for the batch.
    let GetReferencesByReferenceId: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    let! parameters = context |> parse<GetReferencesByReferenceIdParameters>

                    match validateLookupIds parameters.ReferenceIds ReferenceIdsAreRequired with
                    | Error message -> return! lookupBadRequest context parameters message
                    | Ok referenceIds when Array.contains ReferenceId.Empty referenceIds ->
                        return!
                            context
                            |> result400BadRequest (
                                GraceError.Create (ReferenceError.getErrorMessage ReferenceError.InvalidReferenceId) (getCorrelationId context)
                            )
                    | Ok referenceIds ->
                        /// Query the validated IDs in the order the caller supplied them.
                        let query (context: HttpContext) maxCount (_: IRepositoryActor) =
                            log.LogDebug("In Repository.Server.GetReferencesByReferenceId: ReferenceIds: {referenceIds}", serialize referenceIds)
                            getReferencesByReferenceId graceIds.RepositoryId referenceIds maxCount (getCorrelationId context)

                        let! result = processQuery context parameters (fun _ -> [||]) referenceIds.Length query

                        let duration_ms = getDurationRightAligned_ms startTime

                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; RepositoryId: {repositoryId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            (getCorrelationId context),
                            context.Request.Path,
                            graceIds.RepositoryIdString
                        )

                        return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Gets a list of branches, given a list of branch IDs.
    let GetBranchesByBranchId: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = context.Items[nameof GraceIds] :?> GraceIds

                try
                    let! parameters = context |> parse<GetBranchesByBranchIdParameters>

                    match validateLookupIds parameters.BranchIds BranchIdsAreRequired with
                    | Error message -> return! lookupBadRequest context parameters message
                    | Ok branchIds ->
                        /// Apply the existing Branch visibility check to the matching Branches.
                        let query (context: HttpContext) maxCount (_: IRepositoryActor) =
                            task {
                                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)
                                let! branches = getBranchesByBranchId repositoryId branchIds maxCount parameters.IncludeDeleted (getCorrelationId context)
                                return! filterObservableBranches context maxCount branches
                            }

                        let! result = processQuery context parameters (fun _ -> [||]) branchIds.Length query

                        let duration_ms = getDurationRightAligned_ms startTime

                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; RepositoryId: {repositoryId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            (getCorrelationId context),
                            context.Request.Path,
                            graceIds.RepositoryIdString
                        )

                        return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId context))
            }
