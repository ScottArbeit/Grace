namespace Grace.Server

open Giraffe
open Grace.Actors.Constants
open Grace.Actors.DirectoryVersion
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.Services
open Grace.Server.Validations
open Grace.Shared
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Resources.Text
open Grace.Types.DirectoryVersion
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Library
open Grace.Shared.Validation.Utilities
open Microsoft.AspNetCore.Http
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Giraffe.ViewEngine.HtmlElements
open System.IO
open Grace.Shared.Parameters.Repository
open Grace.Types.Usage
open NodaTime

/// Contains Grace Server directory version behavior and supporting helpers.
module DirectoryVersion =

    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> DirectoryVersionParameters> = 'T -> ValueTask<Result<unit, DirectoryVersionError>> array
    //type QueryResult<'T, 'U when 'T :> DirectoryParameters> = 'T -> int -> IDirectoryVersionActor ->Task<'U>

    let activitySource = new ActivitySource("Branch")

    /// Implements directory save depth for the server request pipeline.
    let private directorySaveDepth (relativePath: RelativePath) =
        let trimmedPath = $"{relativePath}".Trim().TrimEnd('/', '\\')

        if String.IsNullOrWhiteSpace trimmedPath
           || trimmedPath = "." then
            0
        else
            trimmedPath
                .Split(
                    [| '/'; '\\' |],
                    StringSplitOptions.RemoveEmptyEntries
                )
                .Length

    /// Coordinates command processing for Grace Server, with a route-supplied message for the first failed validation.
    let private processCommandWithValidationMessage<'T when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (getValidationErrorMessage: 'T -> ValueTask<Result<unit, DirectoryVersionError>> array -> Task<string>)
        (command: 'T -> HttpContext -> Task<GraceResult<string>>)
        =
        task {
            try
                use activity = activitySource.StartActivity("processCommand", ActivityKind.Server)
                let! parameters = context |> parse<'T>
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let! cmd = command parameters context

                    match cmd with
                    | Ok graceReturnValue -> return! context |> result200Ok graceReturnValue
                    | Error graceError -> return! context |> result400BadRequest graceError
                else
                    let! errorMessage = getValidationErrorMessage parameters validationResults

                    let graceError = GraceError.Create errorMessage (getCorrelationId context)

                    graceError.Properties.Add("Path", context.Request.Path.Value)
                    return! context |> result400BadRequest graceError
            with
            | ex ->
                let graceError = GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context)

                graceError.Properties.Add("Path", context.Request.Path.Value)
                return! context |> result500ServerError graceError
        }

    /// Coordinates process command processing for Grace Server.
    let processCommand<'T when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> HttpContext -> Task<GraceResult<string>>)
        =
        processCommandWithValidationMessage
            context
            validations
            (fun (_: 'T) validationResults ->
                task {
                    let! error = validationResults |> getFirstError
                    return DirectoryVersionError.getErrorMessage error
                })
            command

    /// Coordinates process query processing for Grace Server.
    let processQuery<'T, 'U when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        maxCount
        (query: QueryResult<IDirectoryVersionActor, 'U>)
        =
        task {
            use activity = activitySource.StartActivity("processQuery", ActivityKind.Server)
            let correlationId = getCorrelationId context
            let repositoryId = Guid.Parse(parameters.RepositoryId)

            try
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let directoryVersionGuid = Guid.Parse(parameters.DirectoryVersionId)
                    let actorProxy = DirectoryVersion.CreateActorProxy directoryVersionGuid repositoryId correlationId

                    let! queryResult = query context maxCount actorProxy

                    let graceReturnValue = GraceReturnValue.Create queryResult correlationId

                    let graceIds = getGraceIds context
                    graceReturnValue.Properties[ nameof OwnerId ] <- graceIds.OwnerId
                    graceReturnValue.Properties[ nameof OrganizationId ] <- graceIds.OrganizationId
                    graceReturnValue.Properties[ nameof RepositoryId ] <- graceIds.RepositoryId
                    graceReturnValue.Properties[ nameof BranchId ] <- graceIds.BranchId

                    return! context |> result200Ok graceReturnValue
                else
                    let! error = validationResults |> getFirstError

                    let graceError = GraceError.Create (DirectoryVersionError.getErrorMessage error) correlationId

                    graceError.Properties.Add("Path", context.Request.Path.Value)
                    return! context |> result400BadRequest graceError
            with
            | ex ->
                return!
                    context
                    |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
        }

    /// Create a new directory version.
    let Create: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateParameters) =
                    [|
                        String.isNotEmpty $"{parameters.DirectoryVersion.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                        Guid.isValidAndNotEmptyGuid $"{parameters.DirectoryVersion.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                        String.isNotEmpty $"{parameters.DirectoryVersion.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        Guid.isValidAndNotEmptyGuid $"{parameters.DirectoryVersion.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        String.isNotEmpty $"{parameters.DirectoryVersion.RelativePath}" DirectoryVersionError.RelativePathMustNotBeEmpty
                        String.isNotEmpty $"{parameters.DirectoryVersion.Sha256Hash}" DirectoryVersionError.Sha256HashIsRequired
                        String.isValidSha256Hash $"{parameters.DirectoryVersion.Sha256Hash}" DirectoryVersionError.InvalidSha256Hash
                        Repository.repositoryIdExists
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.DirectoryVersion.RepositoryId}"
                            parameters.CorrelationId
                            DirectoryVersionError.RepositoryDoesNotExist
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CreateParameters) (context: HttpContext) =
                    task {
                        let repositoryActorProxy = Repository.CreateActorProxy graceIds.RepositoryId (getCorrelationId context)

                        let! repositoryDto = repositoryActorProxy.Get(getCorrelationId context)

                        let actorProxy =
                            DirectoryVersion.CreateActorProxy parameters.DirectoryVersion.DirectoryVersionId graceIds.RepositoryId (getCorrelationId context)

                        return! actorProxy.Handle (DirectoryVersionCommand.Create(parameters.DirectoryVersion, repositoryDto)) (Services.createMetadata context)
                    }

                return! processCommand context validations command
            }

    /// Get a directory version.
    let Get: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Implements validations for the server request pipeline.
                let validations (parameters: GetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        Guid.isValidAndNotEmptyGuid $"{parameters.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                        Repository.repositoryIdExists
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            parameters.CorrelationId
                            DirectoryVersionError.RepositoryDoesNotExist
                        DirectoryVersion.directoryIdExists
                            (Guid.Parse(parameters.DirectoryVersionId))
                            repositoryId
                            parameters.CorrelationId
                            DirectoryVersionError.DirectoryDoesNotExist
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) =
                    task {
                        let! directoryVersionDto = actorProxy.Get(getCorrelationId context)
                        return directoryVersionDto
                    }

                let! parameters = context |> parse<GetParameters>
                return! processQuery context parameters validations 1 query
            }

    /// Get a directory version and all of its children.
    let GetDirectoryVersionsRecursive: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Implements validations for the server request pipeline.
                let validations (parameters: GetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        Guid.isValidAndNotEmptyGuid $"{parameters.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                        Repository.repositoryIdExists
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            parameters.CorrelationId
                            DirectoryVersionError.RepositoryDoesNotExist
                        DirectoryVersion.directoryIdExists
                            (Guid.Parse(parameters.DirectoryVersionId))
                            repositoryId
                            parameters.CorrelationId
                            DirectoryVersionError.DirectoryDoesNotExist
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) =
                    task {
                        let! directoryVersionDtos = actorProxy.GetRecursiveDirectoryVersions false (getCorrelationId context)

                        return directoryVersionDtos :> IEnumerable<DirectoryVersionDto>
                    }

                let! parameters = context |> parse<GetParameters>
                return! processQuery context parameters validations 1 query
            }

    /// Get a list of directory versions by directory ids.
    let GetByDirectoryIds: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Implements validations for the server request pipeline.
                let validations (parameters: GetByDirectoryIdsParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        Repository.repositoryIdExists
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            parameters.CorrelationId
                            DirectoryVersionError.RepositoryDoesNotExist
                        DirectoryVersion.directoryIdsExist
                            parameters.DirectoryIds
                            repositoryId
                            parameters.CorrelationId
                            DirectoryVersionError.DirectoryDoesNotExist
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) =
                    task {
                        let directoryVersionDtos = List<DirectoryVersionDto>()

                        let directoryIds = context.Items[nameof GetByDirectoryIdsParameters] :?> List<DirectoryVersionId>

                        for directoryId in directoryIds do
                            let actorProxy = DirectoryVersion.CreateActorProxy directoryId repositoryId (getCorrelationId context)

                            let! directoryVersionDto = actorProxy.Get(getCorrelationId context)
                            directoryVersionDtos.Add(directoryVersionDto)

                        return directoryVersionDtos :> IEnumerable<DirectoryVersionDto>
                    }

                let! parameters = context |> parse<GetByDirectoryIdsParameters>
                context.Items[ nameof GetByDirectoryIdsParameters ] <- parameters.DirectoryIds
                return! processQuery context parameters validations 1 query
            }

    /// Get a directory version by its SHA256 hash.
    let GetBySha256Hash: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    let! parameters = context |> parse<GetBySha256HashParameters>

                    let validations =
                        [|
                            Guid.isValidAndNotEmptyGuid $"{parameters.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                            Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                            String.isNotEmpty parameters.Sha256Hash DirectoryVersionError.Sha256HashIsRequired
                            String.isValidSha256HashPrefix parameters.Sha256Hash DirectoryVersionError.InvalidSha256Hash
                            Repository.repositoryIdExists
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                $"{parameters.RepositoryId}"
                                parameters.CorrelationId
                                DirectoryVersionError.RepositoryDoesNotExist
                        |]

                    let! validationsPassed = validations |> allPass

                    if validationsPassed then
                        let! resolution =
                            getDirectoryVersionResolutionBySha256Hash (Guid.Parse(parameters.RepositoryId)) (Sha256Hash parameters.Sha256Hash) correlationId

                        match resolution with
                        | NoMatches ->
                            let graceError = GraceError.Create (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist) correlationId
                            graceError.Properties[ nameof OwnerId ] <- graceIds.OwnerId
                            graceError.Properties[ nameof OrganizationId ] <- graceIds.OrganizationId
                            graceError.Properties[ nameof RepositoryId ] <- graceIds.RepositoryId
                            graceError.Properties[ nameof BranchId ] <- graceIds.BranchId
                            return! context |> result400BadRequest graceError
                        | UniqueMatch directoryVersion ->
                            let graceReturnValue = GraceReturnValue.Create directoryVersion correlationId

                            graceReturnValue.Properties[ nameof OwnerId ] <- graceIds.OwnerId
                            graceReturnValue.Properties[ nameof OrganizationId ] <- graceIds.OrganizationId
                            graceReturnValue.Properties[ nameof RepositoryId ] <- graceIds.RepositoryId
                            graceReturnValue.Properties[ nameof BranchId ] <- graceIds.BranchId

                            return! context |> result200Ok graceReturnValue
                        | AmbiguousMatches _ ->
                            let graceError =
                                GraceError.Create $"The supplied SHA-256 hash prefix '{parameters.Sha256Hash}' is ambiguous in repository scope." correlationId

                            graceError.Properties.Add("Path", context.Request.Path.Value)
                            return! context |> result400BadRequest graceError
                    else
                        let! error = validations |> getFirstError
                        let graceError = GraceError.Create (DirectoryVersionError.getErrorMessage error) correlationId

                        graceError.Properties.Add("Path", context.Request.Path.Value)
                        return! context |> result400BadRequest graceError
                with
                | ex ->
                    return!
                        context
                        |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
            }

    /// Coordinates add grace ids processing for Grace Server.
    let private addGraceIds (context: HttpContext) (graceReturnValue: GraceReturnValue<'T>) =
        let graceIds = getGraceIds context
        graceReturnValue.Properties[ nameof OwnerId ] <- graceIds.OwnerId
        graceReturnValue.Properties[ nameof OrganizationId ] <- graceIds.OrganizationId
        graceReturnValue.Properties[ nameof RepositoryId ] <- graceIds.RepositoryId
        graceReturnValue.Properties[ nameof BranchId ] <- graceIds.BranchId
        graceReturnValue

    /// Implements directory version hash error for the server request pipeline.
    let private directoryVersionHashError (context: HttpContext) message =
        let graceError = GraceError.Create message (getCorrelationId context)
        graceError.Properties.Add("Path", context.Request.Path.Value)
        graceError

    /// Get a directory version by its BLAKE3 hash or unique BLAKE3 prefix.
    let GetByBlake3Hash: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    let! parameters = context |> parse<GetByBlake3HashParameters>

                    let validations =
                        [|
                            Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                            String.isNotEmpty parameters.Blake3Hash DirectoryVersionError.Blake3HashIsRequired
                            String.isValidBlake3HashPrefix parameters.Blake3Hash DirectoryVersionError.InvalidBlake3Hash
                            Repository.repositoryIdExists
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                $"{parameters.RepositoryId}"
                                parameters.CorrelationId
                                DirectoryVersionError.RepositoryDoesNotExist
                        |]

                    let! validationsPassed = validations |> allPass

                    if validationsPassed then
                        let! resolution =
                            getDirectoryVersionResolutionByBlake3Hash (Guid.Parse(parameters.RepositoryId)) (Blake3Hash parameters.Blake3Hash) correlationId

                        match resolution with
                        | NoMatches ->
                            return!
                                context
                                |> result400BadRequest (
                                    directoryVersionHashError
                                        context
                                        $"No DirectoryVersion matched the supplied BLAKE3 hash prefix '{parameters.Blake3Hash}' in repository scope."
                                )
                        | UniqueMatch directoryVersion ->
                            let graceReturnValue =
                                GraceReturnValue.Create directoryVersion correlationId
                                |> addGraceIds context

                            return! context |> result200Ok graceReturnValue
                        | AmbiguousMatches _ ->
                            return!
                                context
                                |> result400BadRequest (
                                    directoryVersionHashError
                                        context
                                        $"The supplied BLAKE3 hash prefix '{parameters.Blake3Hash}' is ambiguous in repository scope."
                                )
                    else
                        let! error = validations |> getFirstError

                        return!
                            context
                            |> result400BadRequest (directoryVersionHashError context (DirectoryVersionError.getErrorMessage error))
                with
                | ex ->
                    return!
                        context
                        |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
            }

    /// Get the Uri of the zip file for a directory version.
    let GetZipFile: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Implements validations for the server request pipeline.
                let validations (parameters: GetZipFileParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        Guid.isValidAndNotEmptyGuid $"{parameters.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                        Repository.repositoryIdExists
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            parameters.CorrelationId
                            DirectoryVersionError.RepositoryDoesNotExist
                        DirectoryVersion.directoryIdExists
                            (Guid.Parse(parameters.DirectoryVersionId))
                            repositoryId
                            parameters.CorrelationId
                            DirectoryVersionError.DirectoryDoesNotExist
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) =
                    task {
                        let! zipFile = actorProxy.GetZipFileUri(getCorrelationId context)
                        logToConsole $"In DirectoryVersion.GetZipFile: zipFile: {zipFile}."
                        return zipFile
                    }

                let! parameters = context |> parse<GetZipFileParameters>
                context.Items[ nameof GetZipFileParameters ] <- parameters
                return! processQuery context parameters validations 1 query
            }

    /// Save a list of directory versions.
    let SaveDirectoryVersions: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Pairs each validation of one DirectoryVersions entry with the field it checks, in the order the route runs them.
                let directoryVersionValidations (parameters: SaveDirectoryVersionsParameters) (directoryVersion: DirectoryVersion) =
                    [|
                        nameof directoryVersion.DirectoryVersionId,
                        (fun () -> String.isNotEmpty $"{directoryVersion.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId)
                        nameof directoryVersion.DirectoryVersionId,
                        (fun () -> Guid.isValidAndNotEmptyGuid $"{directoryVersion.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId)
                        nameof directoryVersion.RepositoryId,
                        (fun () -> String.isNotEmpty $"{directoryVersion.RepositoryId}" DirectoryVersionError.InvalidRepositoryId)
                        nameof directoryVersion.RepositoryId,
                        (fun () -> Guid.isValidAndNotEmptyGuid $"{directoryVersion.RepositoryId}" DirectoryVersionError.InvalidRepositoryId)
                        nameof directoryVersion.Sha256Hash,
                        (fun () -> String.isNotEmpty $"{directoryVersion.Sha256Hash}" DirectoryVersionError.Sha256HashIsRequired)
                        nameof directoryVersion.Sha256Hash,
                        (fun () -> String.isValidSha256Hash $"{directoryVersion.Sha256Hash}" DirectoryVersionError.InvalidSha256Hash)
                        nameof directoryVersion.RelativePath,
                        (fun () -> String.isNotEmpty $"{directoryVersion.RelativePath}" DirectoryVersionError.RelativePathMustNotBeEmpty)
                        nameof directoryVersion.RepositoryId,
                        (fun () ->
                            Repository.repositoryIdExists
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                $"{directoryVersion.RepositoryId}"
                                parameters.CorrelationId
                                DirectoryVersionError.RepositoryDoesNotExist)
                    |]

                /// Implements validations for the server request pipeline.
                let validations (parameters: SaveDirectoryVersionsParameters) =
                    parameters.DirectoryVersions
                    |> Seq.collect (fun directoryVersion ->
                        directoryVersionValidations parameters directoryVersion
                        |> Seq.map (fun (_, validate) -> validate ()))
                    |> Seq.toArray

                /// Names the DirectoryVersions entry and field behind the first failed validation, so a rejected save says what was wrong and where.
                let validationErrorMessage
                    (parameters: SaveDirectoryVersionsParameters)
                    (validationResults: ValueTask<Result<unit, DirectoryVersionError>> array)
                    =
                    task {
                        let origins =
                            parameters.DirectoryVersions
                            |> Seq.mapi (fun index directoryVersion ->
                                directoryVersionValidations parameters directoryVersion
                                |> Seq.map (fun (field, _) ->
                                    $"DirectoryVersions[{index}].{field} (RelativePath '{directoryVersion.RelativePath}', DirectoryVersionId '{directoryVersion.DirectoryVersionId}')"))
                            |> Seq.concat
                            |> Seq.toArray

                        let mutable message = None
                        let mutable i = 0

                        while i < validationResults.Length && message.IsNone do
                            let! result = validationResults[i]

                            match result with
                            | Error error -> message <- Some $"{origins[i]}: {DirectoryVersionError.getErrorMessage error}"
                            | Ok () -> ()

                            i <- i + 1

                        return
                            message
                            |> Option.defaultWith (fun () -> DirectoryVersionError.getErrorMessage (None: DirectoryVersionError option))
                    }

                /// Implements command for the server request pipeline.
                let command (parameters: SaveDirectoryVersionsParameters) (context: HttpContext) =
                    task {
                        let correlationId = getCorrelationId context
                        let results = ConcurrentQueue<GraceResult<string>>()

                        let repositoryActorProxy = Repository.CreateActorProxy graceIds.RepositoryId correlationId

                        let! repositoryDto = repositoryActorProxy.Get correlationId

                        let orderedDirectoryVersions =
                            parameters.DirectoryVersions
                            |> Seq.sortByDescending (fun directoryVersion -> directorySaveDepth directoryVersion.RelativePath)
                            |> Seq.toArray

                        let candidatePaths =
                            orderedDirectoryVersions
                            |> Seq.collect (fun directoryVersion ->
                                seq {
                                    yield string directoryVersion.RelativePath

                                    yield!
                                        directoryVersion.Files
                                        |> Seq.map (fun file -> string file.RelativePath)
                                })

                        let! libraryPath = Services.tryFindLibraryPath graceIds.RepositoryId correlationId candidatePaths

                        match libraryPath with
                        | Some path ->
                            results.Enqueue(
                                Error(
                                    GraceError.Create
                                        $"Path '{path}' belongs to the current Library policy and cannot be saved as version-controlled content."
                                        correlationId
                                )
                            )
                        | None -> ()

                        for directoryVersion in orderedDirectoryVersions do
                            if libraryPath.IsNone then
                                try
                                    // Check if the directory version exists. If it doesn't, create it.
                                    let directoryVersionActor = DirectoryVersion.CreateActorProxy directoryVersion.DirectoryVersionId repositoryId correlationId

                                    let! exists = directoryVersionActor.Exists parameters.CorrelationId
                                    //logToConsole $"In SaveDirectoryVersions: {dv.DirectoryId} exists: {exists}"
                                    if not <| exists then
                                        if String.IsNullOrWhiteSpace $"{directoryVersion.Blake3Hash}" then
                                            results.Enqueue(
                                                Error(
                                                    GraceError.Create
                                                        $"DirectoryVersion '{directoryVersion.RelativePath}' must include DirectoryVersion.Blake3Hash before Save."
                                                        correlationId
                                                )
                                            )
                                        else
                                            let! createResult =
                                                directoryVersionActor.Handle
                                                    (DirectoryVersionCommand.Create(directoryVersion, repositoryDto))
                                                    (createMetadata context)

                                            results.Enqueue(createResult)
                                with
                                | ex ->
                                    let exceptionResponse = Utilities.ExceptionResponse.Create ex

                                    logToConsole
                                        $"****Error in SaveDirectoryVersions: directoryVersion.Directories.Count: {directoryVersion.Directories.Count}; directoryVersion.Files.Count: {directoryVersion.Files.Count}."

                                    logToConsole $"{exceptionResponse}"

                        let firstError =
                            results
                            |> Seq.tryFind (fun result ->
                                match result with
                                | Ok _ -> false
                                | Error _ -> true)

                        match firstError with
                        | None -> return Ok(GraceReturnValue.Create "Uploaded new directory versions." correlationId)
                        | Some error ->
                            let sb = stringBuilderPool.Get()

                            try
                                for result in results do
                                    match result with
                                    | Ok _ -> ()
                                    | Error error -> sb.Append($"{error.Error}; ") |> ignore

                                return Error(GraceError.Create (sb.ToString()) correlationId)
                            finally
                                stringBuilderPool.Return(sb)
                    }

                return! processCommandWithValidationMessage context validations validationErrorMessage command
            }

    /// Binds a completed declaration count to the requested repository and its non-atomic read window.
    type DirectoryVersionSizeDiagnostic =
        {
            Scope: UsageScope
            DeclaredLogicalBytes: int64
            DistinctContentCount: int64
            EnumerationStartedAt: Instant
            EnumerationFinishedAt: Instant
        }

    /// Rejects name resolution and incomplete identifiers before reading repository state.
    let internal validateSizeDiagnosticParameters (parameters: GetRepositoryParameters) =
        /// Accepts only explicit, non-empty repository scope identifiers.
        let parseId (value: string) =
            match Guid.TryParse value with
            | true, id when id <> Guid.Empty -> Some id
            | _ -> None

        if isNull (box parameters) then
            Error "A repository scope is required."
        elif
            [
                parameters.OwnerName
                parameters.OrganizationName
                parameters.RepositoryName
            ]
            |> List.exists (String.IsNullOrEmpty >> not)
        then
            Error "Use explicit owner, organization and repository IDs; name selectors are not supported."
        else
            match parseId parameters.OwnerId, parseId parameters.OrganizationId, parseId parameters.RepositoryId with
            | Some owner, Some organization, Some repository -> Ok { OwnerId = owner; OrganizationId = organization; RepositoryId = repository }
            | _ -> Error "OwnerId, OrganizationId and RepositoryId must be non-empty GUIDs."

    /// Requires an existing repository in the supplied scope before returning a completed read-only diagnostic.
    let DiagnoseSize: HttpHandler =
        fun next context ->
            task {
                let correlationId = Grace.Server.Services.getCorrelationId context

                try
                    let! parameters = context.BindJsonAsync<GetRepositoryParameters>()

                    match validateSizeDiagnosticParameters parameters with
                    | Error message -> return! RequestErrors.BAD_REQUEST (GraceError.Create message correlationId) next context
                    | Ok scope ->
                        let repositoryActor = Repository.CreateActorProxy scope.RepositoryId correlationId

                        let! repository =
                            (repositoryActor.Get correlationId)
                                .WaitAsync(context.RequestAborted)

                        if repository.RepositoryId <> scope.RepositoryId
                           || repository.UpdatedAt.IsNone
                           || repository.OwnerId <> scope.OwnerId
                           || repository.OrganizationId <> scope.OrganizationId then
                            return!
                                RequestErrors.BAD_REQUEST
                                    (GraceError.Create "Repository does not exist in the requested owner and organization scope." correlationId)
                                    next
                                    context
                        else
                            let! total, distinctCount, started, finished =
                                readDirectoryVersionSize
                                    Grace.Actors.DirectoryVersion.validateManifestBackedFileForSaveBoundary
                                    scope
                                    correlationId
                                    context.RequestAborted

                            let result =
                                {
                                    Scope = scope
                                    DeclaredLogicalBytes = total
                                    DistinctContentCount = distinctCount
                                    EnumerationStartedAt = started
                                    EnumerationFinishedAt = finished
                                }

                            return! json (GraceReturnValue.Create result correlationId) next context
                with
                | :? System.Text.Json.JsonException ->
                    return! RequestErrors.BAD_REQUEST (GraceError.Create "The request body must be valid repository-scope JSON." correlationId) next context
                | :? InvalidDataException as error -> return! RequestErrors.BAD_REQUEST (GraceError.Create error.Message correlationId) next context
                | :? OperationCanceledException ->
                    return!
                        ServerErrors.SERVICE_UNAVAILABLE
                            (GraceError.Create "DirectoryVersion enumeration was cancelled; no quantity was produced." correlationId)
                            next
                            context
                | _ ->
                    return!
                        ServerErrors.SERVICE_UNAVAILABLE
                            (GraceError.Create "DirectoryVersion enumeration failed; no quantity was produced." correlationId)
                            next
                            context
            }
