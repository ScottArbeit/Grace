namespace Grace.Server

open Giraffe
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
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

    /// Reports whether a Diff actor's Compute result came from state recorded for a different Repository. A diff that
    /// another Repository's request populated must not be answered to this one (#1243). An error passes through only
    /// when it was recorded for the authorized Repository, or when every Diff field it records (OwnerId,
    /// OrganizationId, RepositoryId, HasDifferences) is still at its DiffDto default; any other recorded metadata
    /// belongs to a Repository this request can't verify.
    let isComputedForAnotherRepository (repositoryId: RepositoryId) (computeResult: GraceResult<string>) =
        let recordedValue (properties: Collections.Generic.Dictionary<string, obj>) (name: string) =
            match properties.TryGetValue(name) with
            | true, recorded -> Some $"{recorded}"
            | _ -> None

        match computeResult with
        | Ok returnValue ->
            match recordedValue returnValue.Properties (nameof RepositoryId) with
            | Some recorded -> recorded <> $"{repositoryId}"
            | None -> false
        | Error graceError ->
            let recorded = recordedValue graceError.Properties
            let defaults = Grace.Types.Diff.DiffDto.Default

            /// A field the error doesn't record, or records at its default, says nothing about any Repository.
            let isDefault name (defaultValue: string) =
                match recorded name with
                | Some value -> value = defaultValue
                | None -> true

            let recordedForAuthorizedRepository = recorded (nameof RepositoryId) = Some $"{repositoryId}"

            let recordsOnlyDefaults =
                isDefault (nameof OwnerId) $"{defaults.OwnerId}"
                && isDefault (nameof OrganizationId) $"{defaults.OrganizationId}"
                && isDefault (nameof RepositoryId) $"{defaults.RepositoryId}"
                && isDefault "HasDifferences" $"{defaults.HasDifferences}"

            not (
                recordedForAuthorizedRepository
                || recordsOnlyDefaults
            )

    /// Coordinates process query processing for Grace Server.
    let processQuery<'T, 'U when 'T :> DiffParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (query: QueryResult<IDiffActor, 'U>)
        =
        task {
            let correlationId = getCorrelationId context
            let graceIds = getGraceIds context

            try
                use activity = activitySource.StartActivity("processQuery", ActivityKind.Server)
                //let! parameters = context |> parse<'T>
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let actorProxy =
                        Diff.CreateActorProxy
                            parameters.DirectoryVersionId1
                            parameters.DirectoryVersionId2
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            correlationId

                    //// Need to figure this whole part out next.
                    //// Then add SDK implementation of GetDiff.
                    //// Then add CLI command to get diff.
                    //// Then test diffs end-to-end.
                    //// Then format the CLI output properly.
                    //| Some diff ->
                    //| None ->

                    let! queryResult = query context 1 actorProxy
                    let returnValue = GraceReturnValue.Create queryResult (getCorrelationId context)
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
                    |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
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

                        let actorProxy =
                            Diff.CreateActorProxy
                                parameters.DirectoryVersionId1
                                parameters.DirectoryVersionId2
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                graceIds.RepositoryId
                                correlationId

                        let! populated = actorProxy.Compute correlationId

                        // Cached Diff state is keyed by the two DirectoryVersionIds alone, so answer it only when it was
                        // recorded for this Repository; otherwise answer as a missing DirectoryVersion.
                        if isComputedForAnotherRepository repositoryId populated then
                            return! diffBadRequest context parameters (getErrorMessage DiffError.DirectoryDoesNotExist)
                        else
                            match populated with
                            | Ok computed ->
                                // The declared envelope is GraceReturnValue<string>: answer the Diff actor's message.
                                let returnValue = GraceReturnValue.Create computed.ReturnValue correlationId
                                returnValue.Properties.Add($"DirectoryVersionId1", $"{parameters.DirectoryVersionId1}")
                                returnValue.Properties.Add($"DirectoryVersionId2", $"{parameters.DirectoryVersionId2}")
                                return! context |> result200Ok returnValue
                            | Error graceError -> return! context |> result500ServerError graceError
                    else
                        let! error = validationResults |> getFirstError
                        return! diffBadRequest context parameters (getErrorOptionMessage error)
                with
                | ex ->
                    return!
                        context
                        |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context))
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

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) _ (actorProxy: IDiffActor) =
                        task {
                            logToConsole $"About to call DiffActor.GetDiff()."
                            let! diff = actorProxy.GetDiff(getCorrelationId context)
                            logToConsole $"After calling DiffActor.GetDiff()."
                            return diff
                        }

                    let! parameters = context |> parse<GetDiffParameters>

                    return! processQuery context parameters validations query
                with
                | ex ->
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

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) _ (actorProxy: IDiffActor) =
                        task {
                            let! diff = actorProxy.GetDiff(getCorrelationId context)
                            return diff
                        }

                    let! parameters = context |> parse<GetDiffBySha256HashParameters>
                    let validationResults = validations parameters
                    let! validationsPassed = validationResults |> allPass

                    if validationsPassed then
                        let graceIds = getGraceIds context
                        let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                        let! directoryVersionResolution1 = getDirectoryVersionResolutionBySha256Hash repositoryId parameters.Sha256Hash1 correlationId

                        let! directoryVersionResolution2 = getDirectoryVersionResolutionBySha256Hash repositoryId parameters.Sha256Hash2 correlationId

                        match directoryVersionResolution1, directoryVersionResolution2 with
                        | UniqueMatch directoryVersion1, UniqueMatch directoryVersion2 ->
                            parameters.DirectoryVersionId1 <- directoryVersion1.DirectoryVersionId
                            parameters.DirectoryVersionId2 <- directoryVersion2.DirectoryVersionId
                            return! processQuery context parameters validations query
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
                        |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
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

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) _ (actorProxy: IDiffActor) =
                        task {
                            let! diff = actorProxy.GetDiff(getCorrelationId context)
                            return diff
                        }

                    let! parameters = context |> parse<GetDiffByBlake3HashParameters>
                    let validationResults = validations parameters
                    let! validationsPassed = validationResults |> allPass

                    if validationsPassed then
                        let graceIds = getGraceIds context
                        let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                        let! directoryVersionResolution1 = getDirectoryVersionResolutionByBlake3Hash repositoryId parameters.Blake3Hash1 correlationId

                        let! directoryVersionResolution2 = getDirectoryVersionResolutionByBlake3Hash repositoryId parameters.Blake3Hash2 correlationId

                        match directoryVersionResolution1, directoryVersionResolution2 with
                        | UniqueMatch directoryVersion1, UniqueMatch directoryVersion2 ->
                            parameters.DirectoryVersionId1 <- directoryVersion1.DirectoryVersionId
                            parameters.DirectoryVersionId2 <- directoryVersion2.DirectoryVersionId
                            return! processQuery context parameters validations query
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
                        |> result500ServerError (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
            }
