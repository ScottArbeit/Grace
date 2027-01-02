namespace Grace.Server.Middleware

open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Services
open Grace.Server
open Grace.Server.Security
open Grace.Server.Services
open Grace.Server.Validations
open Grace.Shared
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Logging
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Linq
open System.Net
open System.Threading.Tasks
open System.Text
open System.Text.Json
open Grace.Actors.Constants.ActorName

/// Examines the body of the incoming request to validate the Ids and Names in the request, and ensure that we know the right Ids. Having the Ids already figured out saves work for the rest of the pipeline.
///
/// If the Ids are invalid, it returns 400 Bad Request.
///
/// If the Ids and/or Names aren't found, it returns 404 Not Found.
type ValidateIdsMiddleware(next: RequestDelegate) =

    let log = ApplicationContext.loggerFactory.CreateLogger($"{nameof ValidateIdsMiddleware}.Server")

    /// Holds the request body type for each endpoint.
    let bodyTypes = ValidateIdsDecisions.BodyTypeCache()

    /// Holds the property info for each request body type.
    let propertyLookup = ConcurrentDictionary<Type, EntityProperties>()

    /// Reports whether a repository is deleted, from this server's cached answer when it has one; otherwise asks the
    /// Repository actor, which caches the answer for two minutes.
    let isRepositoryDeleted (repositoryId: RepositoryId) correlationId =
        task {
            match memoryCache.GetDeletedRepositoryIdEntry repositoryId with
            | Some value when value = Grace.Shared.Constants.MemoryCache.DoesNotExist -> return true
            | Some value when value = Grace.Shared.Constants.MemoryCache.Exists -> return false
            | _ ->
                let! deleted = repositoryIsDeleted $"{repositoryId}" correlationId
                return deleted.IsSome
        }

    /// Validates route identifiers before protected endpoint handlers read actor state.
    member this.Invoke(context: HttpContext) =
        task {

            // -----------------------------------------------------------------------------------------------------
            // On the way in...
            let startTime = getCurrentInstant ()

#if DEBUG
            let middlewareTraceHeader = context.Request.Headers["X-MiddlewareTraceIn"]

            context.Request.Headers["X-MiddlewareTraceIn"] <- $"{middlewareTraceHeader}{nameof ValidateIdsMiddleware} --> "
#endif

            try
                /// The path of the current request.
                let path = context.Request.Path.ToString()

                let correlationId = getCorrelationId context
                let mutable requestBodyType: Type = null
                let mutable graceIds = GraceIds.Default
                let mutable (refusal: ValidateIdsDecisions.ValidateIdsRefusal option) = None

                // Get the parameter type for the endpoint this request matched, from the cache.
                match bodyTypes.Resolve(path, context.GetEndpoint()) with
                | Some bodyType -> requestBodyType <- bodyType
                | None -> ()

                // If we have a request body type for the endpoint, parse the body of the request to get the Ids and Names.
                // If the request body type is null, it's an endpoint (like /healthz) where we don't take these parameters.
                if not <| isNull (requestBodyType) then
                    // This allows us to read the request body multiple times.
                    context.Request.EnableBuffering()

                    // Deserialize the request body to the type for this endpoint.
                    match! deserializeToType requestBodyType context with
                    | None when
                        requestBodyType = typeof<Grace.Shared.Parameters.Validation.CreateValidationSetParameters>
                        || requestBodyType = typeof<Grace.Shared.Parameters.Validation.UpdateValidationSetParameters>
                        ->
                        // The F# converter reports unknown union cases at the JSON root. Read just the submitted
                        // mode names on binding failure so unrelated errors retain their usual handling.
                        context.Request.Body.Position <- 0L

                        match! deserializeToType typeof<{| Validations: {| ExecutionMode: string |} list |}> context with
                        | Some body ->
                            let request = unbox<{| Validations: {| ExecutionMode: string |} list |}> body

                            if
                                not (isNull (box request.Validations))
                                && request.Validations
                                   |> List.exists (fun v ->
                                       not (isNull (box v))
                                       && String.Equals(v.ExecutionMode, "Synchronous", StringComparison.OrdinalIgnoreCase))
                            then
                                let error = GraceError.Create "Invalid ExecutionMode. The accepted mode is AsyncCallback." correlationId
                                refusal <- Some(ValidateIdsDecisions.ValidateIdsRefusal.BadRequest error)
                        | None -> ()
                    | None -> ()
                    | Some requestBody ->
                        let mutable entityProperties = EntityProperties.Default

                        // Get the available entity properties for this endpoint from the cache.
                        //   If we don't already have them, figure out which properties are available for this type, and cache that.
                        if not <| propertyLookup.TryGetValue(requestBodyType, &entityProperties) then
                            entityProperties <- ValidateIdsDecisions.discoverEntityProperties requestBodyType

                            // Cache the property list for this request body type.
                            propertyLookup.TryAdd(requestBodyType, entityProperties) |> ignore

                        // Every route decision below uses the selected endpoint, not the raw request path, so a trailing slash can't change it (#1220, #1763).
                        let gatePath = ValidateIdsDecisions.endpointPath (context.GetEndpoint()) path

                        // A gate-only path resolves nothing; the deleted-repository gate below still reads its RepositoryId.
                        let gatedProperties = entityProperties
                        let entityProperties = ValidateIdsDecisions.resolvablePropertiesForPath gatePath entityProperties

                        // Check every Id and Name's format before resolving any of them, so a format error can't depend on
                        // whether an earlier entity exists.
                        match! ValidateIdsDecisions.firstFormatError gatePath entityProperties requestBody with
                        | Some error -> refusal <- Some(ValidateIdsDecisions.ValidateIdsRefusal.BadRequest(GraceError.Create error correlationId))
                        | None -> ()

                        // Get Owner information.
                        if ValidateIdsDecisions.shouldValidateEntity refusal entityProperties.OwnerId entityProperties.OwnerName then
                            // Get the values from the request body.
                            let ownerIdString = entityProperties.OwnerId.Value.GetValue(requestBody) :?> string
                            let ownerName = entityProperties.OwnerName.Value.GetValue(requestBody) :?> string

                            let validationMode = ValidateIdsDecisions.validationModeForPath ValidateIdsDecisions.EntityKind.Owner gatePath

                            if validationMode = ValidateIdsDecisions.EntityValidationMode.Create then
                                // If we're creating a new Owner, we don't need to resolve the Id.
                                graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Owner ownerIdString graceIds
                            else
                                // Resolve the OwnerId based on the provided Id and Name.
                                match! resolveOwnerId ownerIdString ownerName correlationId with
                                | Some resolvedOwnerId ->
                                    graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Owner resolvedOwnerId graceIds
                                | None ->
                                    refusal <-
                                        Some(ValidateIdsDecisions.unresolvedEntityRefusal ValidateIdsDecisions.EntityKind.Owner ownerIdString correlationId)

                        // Get Organization information.
                        if ValidateIdsDecisions.shouldValidateEntity refusal entityProperties.OrganizationId entityProperties.OrganizationName then
                            // Get the values from the request body.
                            let organizationIdString = entityProperties.OrganizationId.Value.GetValue(requestBody) :?> string
                            let organizationName = entityProperties.OrganizationName.Value.GetValue(requestBody) :?> string

                            let validationMode = ValidateIdsDecisions.validationModeForPath ValidateIdsDecisions.EntityKind.Organization gatePath

                            if validationMode = ValidateIdsDecisions.EntityValidationMode.Create then
                                // If we're creating a new Organization, we don't need to resolve the Id.
                                graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Organization organizationIdString graceIds
                            else
                                // Resolve the OrganizationId based on the provided Id and Name.
                                match! resolveOrganizationId graceIds.OwnerId organizationIdString organizationName correlationId with
                                | Some resolvedOrganizationId ->
                                    graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Organization resolvedOrganizationId graceIds
                                | None ->
                                    refusal <-
                                        Some(
                                            ValidateIdsDecisions.unresolvedEntityRefusal
                                                ValidateIdsDecisions.EntityKind.Organization
                                                organizationIdString
                                                correlationId
                                        )

                        // Get repository information.
                        if ValidateIdsDecisions.shouldValidateEntity refusal entityProperties.RepositoryId entityProperties.RepositoryName then
                            // Get the values from the request body.
                            let repositoryIdString = entityProperties.RepositoryId.Value.GetValue(requestBody) :?> string
                            let repositoryName = entityProperties.RepositoryName.Value.GetValue(requestBody) :?> string

                            let validationMode = ValidateIdsDecisions.validationModeForPath ValidateIdsDecisions.EntityKind.Repository gatePath

                            if validationMode = ValidateIdsDecisions.EntityValidationMode.Create then
                                // If we're creating a new Repository, we don't need to resolve the Id.
                                graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Repository repositoryIdString graceIds
                            else
                                // Resolve the RepositoryId based on the provided Id and Name.
                                match! resolveRepositoryId graceIds.OwnerId graceIds.OrganizationId repositoryIdString repositoryName correlationId with
                                | Some resolvedRepositoryId ->
                                    graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Repository $"{resolvedRepositoryId}" graceIds
                                | None ->
                                    refusal <-
                                        Some(
                                            ValidateIdsDecisions.unresolvedEntityRefusal
                                                ValidateIdsDecisions.EntityKind.Repository
                                                repositoryIdString
                                                correlationId
                                        )

                        // Block a request that names a deleted repository, before anything under it is resolved (#1220).
                        if
                            refusal.IsNone
                            && ValidateIdsDecisions.deletedRepositoryGateApplies gatePath gatedProperties
                        then
                            let requestedRepositoryId =
                                match gatedProperties.RepositoryId.Value.GetValue(requestBody) with
                                | :? string as repositoryId -> repositoryId
                                | _ -> String.Empty

                            match ValidateIdsDecisions.repositoryIdToGate graceIds requestedRepositoryId with
                            | Some repositoryId ->
                                match!
                                    ValidateIdsDecisions.deletedRepositoryErrorMessage context.Request.Method gatePath (fun () ->
                                        isRepositoryDeleted repositoryId correlationId)
                                with
                                | Some error -> refusal <- Some(ValidateIdsDecisions.ValidateIdsRefusal.BadRequest(GraceError.Create error correlationId))
                                | None -> ()
                            | None -> ()

                        // Get branch information.
                        if ValidateIdsDecisions.shouldValidateEntity refusal entityProperties.BranchId entityProperties.BranchName then
                            // Get the values from the request body.
                            let branchIdString = entityProperties.BranchId.Value.GetValue(requestBody) :?> string
                            let branchName = entityProperties.BranchName.Value.GetValue(requestBody) :?> string

                            let validationMode = ValidateIdsDecisions.validationModeForPath ValidateIdsDecisions.EntityKind.Branch gatePath

                            // If we're creating a new Branch, we don't need to resolve the Id.
                            if validationMode = ValidateIdsDecisions.EntityValidationMode.Create then
                                graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Branch branchIdString graceIds
                            else
                                // Resolve the BranchId based on the provided Id and Name.
                                match!
                                    resolveBranchId graceIds.OwnerId graceIds.OrganizationId graceIds.RepositoryId branchIdString branchName correlationId
                                with
                                | Some resolvedBranchId ->
                                    graceIds <- ValidateIdsDecisions.withEntityId ValidateIdsDecisions.EntityKind.Branch $"{resolvedBranchId}" graceIds
                                | None ->
                                    refusal <-
                                        Some(ValidateIdsDecisions.unresolvedEntityRefusal ValidateIdsDecisions.EntityKind.Branch branchIdString correlationId)

                    // Add the parsed Id's and Names to the HttpContext.
                    context.Items.Add(nameof GraceIds, graceIds)

                    // Reset Request.Body to position 0 so it can be read again by endpoints.
                    context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                let duration_ms = getDurationRightAligned_ms startTime

                if Option.isSome refusal then
                    let message =
                        match refusal.Value with
                        | ValidateIdsDecisions.ValidateIdsRefusal.BadRequest error ->
                            let contract = ValidateIdsDecisions.badRequestResponse error
                            context.Items.Add("BadRequest", contract.Error.Error)
                            contract.Error.Error
                        | ValidateIdsDecisions.ValidateIdsRefusal.NotFound -> EntityNotFound.Message

                    log.LogWarning(
                        "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; {currentFunction}: Path: {path}; {message}; Duration: {duration_ms}ms.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        nameof ValidateIdsMiddleware,
                        path,
                        message,
                        duration_ms
                    )

                    let! _ = ValidateIdsDecisions.respondToRefusal refusal.Value context
                    ()
                else
                    if graceIds.HasBranch then
                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; ValidateIds.Middleware: Path: {path}; OwnerId: {OwnerId}; OrganizationId: {OrganizationId}; RepositoryId: {RepositoryId}; BranchId: {BranchId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            correlationId,
                            path,
                            graceIds.OwnerIdString,
                            graceIds.OrganizationIdString,
                            graceIds.RepositoryIdString,
                            graceIds.BranchIdString
                        )
                    elif graceIds.HasRepository then
                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; ValidateIds.Middleware: Path: {path}; OwnerId: {OwnerId}; OrganizationId: {OrganizationId}; RepositoryId: {RepositoryId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            correlationId,
                            path,
                            graceIds.OwnerIdString,
                            graceIds.OrganizationIdString,
                            graceIds.RepositoryIdString
                        )
                    elif graceIds.HasOrganization then
                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; ValidateIds.Middleware: Path: {path}; OwnerId: {OwnerId}; OrganizationId: {OrganizationId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            correlationId,
                            path,
                            graceIds.OwnerIdString,
                            graceIds.OrganizationIdString
                        )
                    elif graceIds.HasOwner then
                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; ValidateIds.Middleware: Path: {path}; OwnerId: {OwnerId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            correlationId,
                            path,
                            graceIds.OwnerIdString
                        )

                    // -----------------------------------------------------------------------------------------------------

                    // Pass control to next middleware instance...
                    //logToConsole
                    //    $"********About to call next.Invoke(context) in ValidateIds.Middleware.fs. CorrelationId: {correlationId}. Path: {context.Request.Path}; RepositoryId: {graceIds.RepositoryId}."

                    do! next.Invoke(context)

                    //logToConsole
                    //    $"********After call to next.Invoke(context) in ValidateIds.Middleware.fs. CorrelationId: {correlationId}. Path: {context.Request.Path}; RepositoryId: {graceIds.RepositoryId}."

                    // -----------------------------------------------------------------------------------------------------
                    // On the way out...

#if DEBUG
                    let middlewareTraceOutHeader = context.Request.Headers["X-MiddlewareTraceOut"]

                    context.Request.Headers["X-MiddlewareTraceOut"] <- $"{middlewareTraceOutHeader}{nameof ValidateIdsMiddleware} --> "

                    if not <| ValidateIdsDecisions.isIgnoredPath path then
                        log.LogDebug(
                            "{CurrentInstant}: Path: {path}; Elapsed: {elapsed}ms; Status code: {statusCode}; graceIds: {graceIds}",
                            getCurrentInstantExtended (),
                            context.Request.Path,
                            getDurationRightAligned_ms startTime,
                            context.Response.StatusCode,
                            serialize graceIds
                        )
#endif
            with ex ->
                // Use only the registered route template. An unmatched request can contain arbitrary path text.
                let route = ValidateIdsDecisions.endpointPath (context.GetEndpoint()) String.Empty

                if String.IsNullOrEmpty route then
                    log.LogError(ex, "{CurrentInstant}: An unhandled exception occurred while handling the request.", getCurrentInstantExtended ())
                else
                    log.LogError(
                        ex,
                        "{CurrentInstant}: An unhandled exception occurred while handling the request. Route: {Route}. CorrelationId: {CorrelationId}",
                        getCurrentInstantExtended (),
                        route,
                        correlationForLog (getCorrelationId context)
                    )

                // Let the server interrupt a partial response without masking the handler's exception.
                if context.Response.HasStarted then
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()
                else
                    context.Response.StatusCode <- 500
                    do! context.Response.WriteAsync($"{getCurrentInstantExtended ()}: An unhandled exception occurred while handling the request.")

        }
        :> Task
