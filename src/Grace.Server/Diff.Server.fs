namespace Grace.Server

open Giraffe
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.Security
open Grace.Server.Services
open Grace.Server.Validations
open Grace.Shared
open Grace.Shared.Parameters.Diff
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Repository
open Grace.Shared.Validation.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.Extensions.Logging
open NodaTime
open System
open OpenTelemetry.Trace
open System.Globalization
open System.Diagnostics
open System.Threading.Tasks
open System.Text.Json

/// Contains Grace Server diff behavior and supporting helpers.
module Diff =
    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> DiffParameters> = 'T -> ValueTask<Result<unit, DiffError>> array

    let activitySource = new ActivitySource("Diff")

    //    task {
    //        try
    //            use activity = activitySource.StartActivity("processCommand", ActivityKind.Server)
    //            let! parameters = context |> parse<'T>
    //            let validationResults = validations parameters context
    //            let! validationsPassed = validationResults |> areValid
    //            if validationsPassed then
    //                let! repositoryId = resolveRepositoryId parameters.OwnerId parameters.OwnerName parameters.OrganizationId parameters.OrganizationName parameters.RepositoryId parameters.RepositoryName
    //                match repositoryId with
    //                | Some repositoryId ->
    //                    if String.IsNullOrEmpty(parameters.RepositoryId) then parameters.RepositoryId <- repositoryId
    //                    let actorProxy = getActorProxy repositoryId context
    //                    let! cmd = command parameters
    //                    let! result = actorProxy.Handle cmd (Services.createMetadata context)
    //                    match result with
    //                        | Ok graceReturn ->
    //                            match cmd with
    //                            | Create _ ->
    //                                let branchId = (BranchId (Guid.NewGuid()))
    //                                let branchActorId = Branch.GetActorId branchId
    //                                let branchActor = context.GetService<IActorProxyFactory>().CreateActorProxy<IBranchActor>(branchActorId, ActorName.Branch)
    //                                let! result = branchActor.Handle (Branch.BranchCommand.Create (branchId, (BranchName Constants.InitialBranchName), (BranchId.Root), (Guid.Parse(parameters.RepositoryId)))) (Services.createMetadata context)
    //                                match result with
    //                                | Ok branchGraceReturn ->
    //                                    do graceReturn.Properties.Add(nameof(BranchId), $"{branchId}")
    //                                    do graceReturn.Properties.Add(nameof(BranchName), Constants.InitialBranchName)
    //                                    return! context |> result200Ok graceReturn
    //                                | Error graceError -> return! context |> result400BadRequest graceError
    //                            | _ ->
    //                                return! context |> result200Ok graceReturn
    //                        | Error graceError -> return! context |> result400BadRequest graceError
    //                | None -> return! context |> result400BadRequest (GraceError.Create (RepositoryError.getErrorMessage RepositoryError.RepositoryDoesNotExist) (getCorrelationId context))
    //            else
    //                let! error = validationResults |> getFirstError
    //                let graceError = GraceError.Create (RepositoryError.getErrorMessage error) (getCorrelationId context)
    //                graceError.Properties.Add("Path", context.Request.Path.Value)
    //                return! context |> result400BadRequest graceError
    //        with ex ->
    //            return! context |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
    //    }

    /// Answers a diff request that failed validation: 400 with the error message and the two DirectoryVersionIds.
    let private diffBadRequest<'T when 'T :> DiffParameters> (context: HttpContext) (parameters: 'T) (message: string) =
        let graceError = GraceError.Create message (getCorrelationId context)

        graceError.Properties.Add("Path", context.Request.Path.Value)
        graceError.Properties.Add($"DirectoryVersionId1", $"{parameters.DirectoryVersionId1}")
        graceError.Properties.Add($"DirectoryVersionId2", $"{parameters.DirectoryVersionId2}")
        context |> result400BadRequest graceError

    /// Check both resolved inputs before computing or returning even a cached Diff.
    let private canObserveInputs (context: HttpContext) (parameters: DiffParameters) =
        task {
            let ids = getGraceIds context

            /// Share the DirectoryVersion reader's request-local ancestry and audience checks.
            let observe id =
                Grace.Server.DirectoryVersion.canObserveDirectoryId context ids.OwnerId ids.OrganizationId ids.RepositoryId id (getCorrelationId context)

            let! first = observe parameters.DirectoryVersionId1
            if first then return! observe parameters.DirectoryVersionId2 else return false
        }

    /// Read a Diff only when both inputs are visible in the authorized Repository.
    let processQuery<'T when 'T :> DiffParameters> (context: HttpContext) (parameters: 'T) (validations: Validations<'T>) =
        task {
            let correlationId = getCorrelationId context
            let graceIds = getGraceIds context

            try
                use activity = activitySource.StartActivity("processQuery", ActivityKind.Server)
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let! observable = canObserveInputs context parameters

                    if not observable then
                        return! diffBadRequest context parameters (getErrorMessage DiffError.DirectoryDoesNotExist)
                    else
                        let actorProxy = Diff.CreateActorProxy parameters.DirectoryVersionId1 parameters.DirectoryVersionId2 correlationId

                        match! actorProxy.GetDiff graceIds.RepositoryId correlationId with
                        | None -> return! diffBadRequest context parameters (getErrorMessage DiffError.DirectoryDoesNotExist)
                        | Some (Error error) -> return! context |> result500ServerError error
                        | Some (Ok diff) ->
                            let returnValue = GraceReturnValue.Create diff correlationId
                            returnValue.Properties.Add($"DirectoryVersionId1", $"{parameters.DirectoryVersionId1}")
                            returnValue.Properties.Add($"DirectoryVersionId2", $"{parameters.DirectoryVersionId2}")
                            return! context |> result200Ok returnValue
                else
                    let! error = validationResults |> getFirstError
                    return! diffBadRequest context parameters (getErrorOptionMessage error)
            with
            | ex ->
                return!
                    context
                    |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                        ex
                        (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
        }

    /// Populates the diff actor, without returning the diff. This is meant to be used when generating the diff through reacting to an event.
    let Populate: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                try
                    let graceIds = getGraceIds context
                    let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                    // Both DirectoryVersions must belong to the Repository the request was authorized for (#1243).
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: PopulateParameters) =
                        [|
                            Guid.isNotEmpty parameters.DirectoryVersionId1 DiffError.InvalidDirectoryVersionId
                            Guid.isNotEmpty parameters.DirectoryVersionId2 DiffError.InvalidDirectoryVersionId
                            DirectoryVersion.directoryIdExistsInRepository
                                parameters.DirectoryVersionId1
                                repositoryId
                                parameters.CorrelationId
                                DiffError.DirectoryDoesNotExist
                            DirectoryVersion.directoryIdExistsInRepository
                                parameters.DirectoryVersionId2
                                repositoryId
                                parameters.CorrelationId
                                DiffError.DirectoryDoesNotExist
                        |]

                    let! parameters = context |> parse<PopulateParameters>
                    let validationResults = validations parameters
                    let! validationsPassed = validationResults |> allPass

                    if validationsPassed then
                        let correlationId = getCorrelationId context

                        let! observable = canObserveInputs context parameters

                        if not observable then
                            return! diffBadRequest context parameters (getErrorMessage DiffError.DirectoryDoesNotExist)
                        else
                            let actorProxy = Diff.CreateActorProxy parameters.DirectoryVersionId1 parameters.DirectoryVersionId2 correlationId

                            match! actorProxy.Compute repositoryId correlationId with
                            | None -> return! diffBadRequest context parameters (getErrorMessage DiffError.DirectoryDoesNotExist)
                            | Some (Error error) -> return! context |> result500ServerError error
                            | Some (Ok message) ->
                                let returnValue = GraceReturnValue.Create message correlationId
                                returnValue.Properties.Add($"DirectoryVersionId1", $"{parameters.DirectoryVersionId1}")
                                returnValue.Properties.Add($"DirectoryVersionId2", $"{parameters.DirectoryVersionId2}")
                                return! context |> result200Ok returnValue
                    else
                        let! error = validationResults |> getFirstError
                        return! diffBadRequest context parameters (getErrorOptionMessage error)
                with
                | ex ->
                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Retrieves the contents of the diff.
    let GetDiff: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                try
                    let graceIds = getGraceIds context
                    let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetDiffParameters) =
                        [|
                            Guid.isNotEmpty parameters.DirectoryVersionId1 DiffError.InvalidDirectoryVersionId
                            Guid.isNotEmpty parameters.DirectoryVersionId2 DiffError.InvalidDirectoryVersionId
                            DirectoryVersion.directoryIdExists
                                parameters.DirectoryVersionId1
                                repositoryId
                                parameters.CorrelationId
                                DiffError.DirectoryDoesNotExist
                            DirectoryVersion.directoryIdExists
                                parameters.DirectoryVersionId2
                                repositoryId
                                parameters.CorrelationId
                                DiffError.DirectoryDoesNotExist
                        |]

                    let! parameters = context |> parse<GetDiffParameters>

                    return! processQuery context parameters validations
                with
                | ex ->
                    do! logRequestFailure context "/diff/getDiff" (ex.GetType().Name)

                    return!
                        context
                        |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
            }

    /// Implements diff hash error for the server request pipeline.
    let private diffHashError (context: HttpContext) message =
        let graceError = GraceError.Create message (getCorrelationId context)
        graceError.Properties.Add("Path", context.Request.Path.Value)
        graceError

    /// Retrieves a diff taken by comparing two DirectoryVersions by Sha256Hash or unique Sha256Hash prefix.
    let GetDiffBySha256Hash: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let correlationId = getCorrelationId context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetDiffBySha256HashParameters) =
                        [|
                            String.isNotEmpty parameters.Sha256Hash1 DiffError.Sha256HashIsRequired
                            String.isNotEmpty parameters.Sha256Hash2 DiffError.Sha256HashIsRequired
                            String.isValidSha256HashPrefix parameters.Sha256Hash1 DiffError.InvalidSha256Hash
                            String.isValidSha256HashPrefix parameters.Sha256Hash2 DiffError.InvalidSha256Hash
                        |]

                    let! parameters = context |> parse<GetDiffBySha256HashParameters>
                    let validationResults = validations parameters
                    let! validationsPassed = validationResults |> allPass

                    if validationsPassed then
                        let graceIds = getGraceIds context
                        let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                        let! directoryVersionResolution1 =
                            Grace.Server.DirectoryVersion.resolveObservableDirectoryVersionBySha256Hash
                                context
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                repositoryId
                                parameters.Sha256Hash1
                                correlationId

                        let! directoryVersionResolution2 =
                            Grace.Server.DirectoryVersion.resolveObservableDirectoryVersionBySha256Hash
                                context
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                repositoryId
                                parameters.Sha256Hash2
                                correlationId

                        match directoryVersionResolution1, directoryVersionResolution2 with
                        | UniqueMatch directoryVersion1, UniqueMatch directoryVersion2 ->
                            parameters.DirectoryVersionId1 <- directoryVersion1.DirectoryVersionId
                            parameters.DirectoryVersionId2 <- directoryVersion2.DirectoryVersionId
                            return! processQuery context parameters validations
                        | NoMatches, _ ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"No DirectoryVersion matched Sha256Hash1 prefix '{parameters.Sha256Hash1}' in repository scope."
                                )
                        | _, NoMatches ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"No DirectoryVersion matched Sha256Hash2 prefix '{parameters.Sha256Hash2}' in repository scope."
                                )
                        | AmbiguousMatches _, _ ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"Sha256Hash1 prefix '{parameters.Sha256Hash1}' is ambiguous in repository scope."
                                )
                        | _, AmbiguousMatches _ ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"Sha256Hash2 prefix '{parameters.Sha256Hash2}' is ambiguous in repository scope."
                                )
                    else
                        let! error = validationResults |> getFirstError

                        return!
                            context
                            |> result400BadRequest (diffHashError context (DiffError.getErrorMessage error))
                with
                | ex ->
                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
            }

    /// Retrieves a diff taken by comparing two DirectoryVersions by BLAKE3 hash or unique BLAKE3 prefix.
    let GetDiffByBlake3Hash: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let correlationId = getCorrelationId context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetDiffByBlake3HashParameters) =
                        [|
                            String.isNotEmpty parameters.Blake3Hash1 DiffError.Blake3HashIsRequired
                            String.isNotEmpty parameters.Blake3Hash2 DiffError.Blake3HashIsRequired
                            String.isValidBlake3HashPrefix parameters.Blake3Hash1 DiffError.InvalidBlake3Hash
                            String.isValidBlake3HashPrefix parameters.Blake3Hash2 DiffError.InvalidBlake3Hash
                        |]

                    let! parameters = context |> parse<GetDiffByBlake3HashParameters>
                    let validationResults = validations parameters
                    let! validationsPassed = validationResults |> allPass

                    if validationsPassed then
                        let graceIds = getGraceIds context
                        let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                        let! directoryVersionResolution1 =
                            Grace.Server.DirectoryVersion.resolveObservableDirectoryVersionByBlake3Hash
                                context
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                repositoryId
                                parameters.Blake3Hash1
                                correlationId

                        let! directoryVersionResolution2 =
                            Grace.Server.DirectoryVersion.resolveObservableDirectoryVersionByBlake3Hash
                                context
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                repositoryId
                                parameters.Blake3Hash2
                                correlationId

                        match directoryVersionResolution1, directoryVersionResolution2 with
                        | UniqueMatch directoryVersion1, UniqueMatch directoryVersion2 ->
                            parameters.DirectoryVersionId1 <- directoryVersion1.DirectoryVersionId
                            parameters.DirectoryVersionId2 <- directoryVersion2.DirectoryVersionId
                            return! processQuery context parameters validations
                        | NoMatches, _ ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"No DirectoryVersion matched Blake3Hash1 prefix '{parameters.Blake3Hash1}' in repository scope."
                                )
                        | _, NoMatches ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"No DirectoryVersion matched Blake3Hash2 prefix '{parameters.Blake3Hash2}' in repository scope."
                                )
                        | AmbiguousMatches _, _ ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"Blake3Hash1 prefix '{parameters.Blake3Hash1}' is ambiguous in repository scope."
                                )
                        | _, AmbiguousMatches _ ->
                            return!
                                context
                                |> result400BadRequest (
                                    diffHashError context $"Blake3Hash2 prefix '{parameters.Blake3Hash2}' is ambiguous in repository scope."
                                )
                    else
                        let! error = validationResults |> getFirstError

                        return!
                            context
                            |> result400BadRequest (diffHashError context (DiffError.getErrorMessage error))
                with
                | ex ->
                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
            }
