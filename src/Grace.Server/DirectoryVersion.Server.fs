namespace Grace.Server

open Giraffe
open Grace.Actors.Constants
open Grace.Actors.DirectoryVersion
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.Security
open Grace.Server.Services
open Grace.Server.Security
open Grace.Server.Validations
open Grace.Shared
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Resources.Text
open Grace.Types
open Grace.Types.DirectoryVersion
open Grace.Types.Common
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Reference
open Grace.Types.Visibility
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Library
open Grace.Shared.Validation.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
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

    /// Checks whether a version hash matches a caller-supplied prefix.
    let private hashMatchesPrefix (hashPrefix: string) (candidateHash: string) =
        not (String.IsNullOrWhiteSpace candidateHash)
        && candidateHash.StartsWith(hashPrefix.Trim(), StringComparison.OrdinalIgnoreCase)

    /// Resolves a hash prefix over an already-authorized candidate set.
    let private resolveVisibleHashPrefix<'T> (hashPrefix: string) (getHash: 'T -> string) (matches: seq<'T>) : VersionHashPrefixResolution<'T> =
        let boundedMatches =
            matches
            |> Seq.filter (fun candidate -> hashMatchesPrefix hashPrefix (getHash candidate))
            |> Seq.truncate 2
            |> Seq.toArray

        match boundedMatches.Length with
        | 0 -> NoMatches
        | 1 -> UniqueMatch boundedMatches[0]
        | _ -> AmbiguousMatches boundedMatches

    /// Checks whether RBAC grants the requested operation over an authoritative Grace resource.
    let private canPerformOperation (context: HttpContext) operation resource =
        task {
            let principals = PrincipalMapper.getPrincipals context.User
            let claims = PrincipalMapper.getEffectiveClaims context.User
            let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

            match! evaluator.CheckAsync(principals, claims, operation, resource) with
            | Decided (Allowed _) -> return true
            | Decided (Denied _) -> return false
            | CouldNotEvaluate ex -> return AuthorizationMiddleware.failVisibilityCheck context operation resource ex
        }

    /// Checks whether RBAC already grants the caller elevated authority over the branch.
    let private canAdministerBranch (context: HttpContext) (branchDto: BranchDto) =
        let resource = Resource.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)
        canPerformOperation context Operation.BranchAdmin resource

    /// Converts the authenticated HTTP principal into the reusable visibility audience facts.
    let private getVisibilityCallerAudience (context: HttpContext) (branchDto: BranchDto) =
        task {
            let callerUserId =
                PrincipalMapper.tryGetUserId context.User
                |> Option.map UserId

            let resource = Resource.Repository(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId)
            let! hasRepositoryAdministration = canPerformOperation context Operation.RepositoryAdmin resource

            return { VisibilityCallerAudience.Anonymous with UserId = callerUserId; HasRepositoryAdministration = hasRepositoryAdministration }
        }

    /// Projects branch durable visibility facts into the shared visibility helper resource shape.
    let private branchVisibilityResource (branchDto: BranchDto) =
        let creatorUserId = if branchDto.UserId = UserId String.Empty then None else Some branchDto.UserId

        { AuthorityKey = branchDto.BranchId; Visibility = branchDto.Visibility; Ownership = branchDto.Ownership; CreatorUserId = creatorUserId }

    /// Builds branch-scoped authority only after checking the exact branch resource being considered.
    let private getBranchResourceAudience (context: HttpContext) (branchDto: BranchDto) =
        task {
            let! hasBranchAdministration = canAdministerBranch context branchDto

            return { VisibilityResourceAudience.None with HasBranchAdministration = hasBranchAdministration }
        }

    /// Projects reference durable visibility facts into the shared visibility helper resource shape.
    let private referenceVisibilityResource (referenceDto: ReferenceDto) =
        {
            AuthorityKey = referenceDto.ReferenceId
            Visibility = referenceDto.Visibility
            Ownership = referenceDto.Ownership
            CreatorUserId = referenceDto.CreatorUserId
        }

    /// Checks branch and reference visibility before a reference can reach directory read, hash, recursive, or zip surfaces.
    let internal canObserveReferenceInBranch (context: HttpContext) (branchDto: BranchDto) (referenceDto: ReferenceDto) =
        task {
            let! caller = getVisibilityCallerAudience context branchDto
            let! branchAudience = getBranchResourceAudience context branchDto
            let branchResource = branchVisibilityResource branchDto

            let branchObservable = VisibilityAuthorization.canObserveBranch caller (fun _ -> branchAudience) branchResource

            if not branchObservable then
                return false
            else
                let resource = referenceVisibilityResource referenceDto
                return VisibilityAuthorization.canObserveBranchReference caller (fun _ -> branchAudience) resource
        }

    /// Returns the live references of one branch that the caller can observe, deciding each exactly as
    /// canObserveReferenceInBranch does. The caller's repository authority and branch authority depend only on the
    /// branch, so they are checked once for the branch, and only when it has a live reference, instead of once per
    /// reference.
    let internal getObservableLiveReferencesInBranch (context: HttpContext) (branchDto: BranchDto) (branchReferences: ReferenceDto seq) =
        task {
            let liveReferences =
                branchReferences
                |> Seq.filter (fun referenceDto -> referenceDto.DeletedAt.IsNone)
                |> Seq.toArray

            if liveReferences.Length = 0 then
                return Array.empty<ReferenceDto>
            else
                let! caller = getVisibilityCallerAudience context branchDto
                let! branchAudience = getBranchResourceAudience context branchDto
                let branchResource = branchVisibilityResource branchDto

                if not (VisibilityAuthorization.canObserveBranch caller (fun _ -> branchAudience) branchResource) then
                    return Array.empty<ReferenceDto>
                else
                    return
                        liveReferences
                        |> Array.filter (fun referenceDto ->
                            VisibilityAuthorization.canObserveBranchReference caller (fun _ -> branchAudience) (referenceVisibilityResource referenceDto))
        }

    /// Finds the Reference a BranchActor.Get rebuild would take as the Branch's Rebase target: the BasedOn link of the
    /// newest live Rebase among the Branch's References, newest by creation time and then ReferenceId, as the
    /// latest-by-type read orders them. The rebuild reads Rebase References only while AutoRebase is enabled.
    let internal selectedRebaseTargetId (branchDto: BranchDto) (branchReferences: ReferenceDto seq) =
        if not branchDto.AutoRebaseEnabled then
            None
        else
            branchReferences
            |> Seq.filter (fun referenceDto ->
                referenceDto.ReferenceType = ReferenceType.Rebase
                && referenceDto.DeletedAt.IsNone)
            |> Seq.sortByDescending (fun referenceDto -> referenceDto.CreatedAt, referenceDto.ReferenceId)
            |> Seq.tryHead
            |> Option.bind (fun rebase ->
                rebase.Links
                |> Seq.tryPick (fun link ->
                    match link with
                    | ReferenceLinkType.BasedOn referenceId -> Some referenceId
                    | _ -> None))

    /// Keeps the rejections the folded Branch events can't decide alone. A BranchActor.Get rebuild raises when the base
    /// it takes isn't a real Reference and no Promotion replaces it as BasedOn. That base is the selected Rebase target
    /// when there is one; otherwise it is the durable base folded from the Branch's events, which `branchDto` holds
    /// exactly, such as the empty BasedOn Repository initialization records before its first Promotion. Every other
    /// projection input is either a creation fact the fold already holds or can't make Get raise. So only the selected
    /// target is read, and only when the base isn't real does the Branch go to the stock read, which then decides
    /// exactly as it always has: it raises, or returns a Branch whose creation facts equal the fold's.
    let internal requireStockProjectionWhenBaseMissing
        (readReference: ReferenceId -> Task<ReferenceDto>)
        (readBranchProjection: BranchId -> Task<unit>)
        (branchDto: BranchDto)
        (branchReferences: ReferenceDto seq)
        =
        task {
            match selectedRebaseTargetId branchDto branchReferences with
            | None ->
                if not (BranchDto.IsRealPublicReference branchDto.BasedOn) then
                    do! readBranchProjection branchDto.BranchId
            | Some targetId ->
                let! target = readReference targetId

                if not (BranchDto.IsRealPublicReference target) then
                    do! readBranchProjection branchDto.BranchId
        }

    /// Gets references in the repository that the caller can observe at response time. The scan reads only the
    /// Branch creation facts the visibility check uses, so it folds persisted Branch events instead of asking for the
    /// latest-Reference projection; References come from getReferences and permissions from this request. The projection
    /// rejections the fold can't decide alone, a missing base, are kept by requireStockProjectionWhenBaseMissing.
    let private getObservableReferences
        (context: HttpContext)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        (correlationId: CorrelationId)
        =
        task {
            let! branches = getBranchesFromPersistedEvents ownerId organizationId repositoryId Int32.MaxValue false correlationId
            let visibleReferences = List<ReferenceDto>()
            // Branches rebased onto the same Reference share one authoritative read of it per request.
            let rebaseTargets = Dictionary<ReferenceId, ReferenceDto>()

            let readRebaseTarget (referenceId: ReferenceId) =
                task {
                    match rebaseTargets.TryGetValue referenceId with
                    | true, referenceDto -> return referenceDto
                    | false, _ ->
                        let referenceActorProxy = Reference.CreateActorProxy referenceId repositoryId correlationId
                        let! referenceDto = referenceActorProxy.Get correlationId
                        rebaseTargets[referenceId] <- referenceDto
                        return referenceDto
                }

            let readBranchProjection (branchId: BranchId) =
                task {
                    let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
                    let! _ = branchActorProxy.Get correlationId
                    return ()
                }

            for branchDto in branches do
                let! branchReferences = getReferences repositoryId branchDto.BranchId Int32.MaxValue correlationId
                do! requireStockProjectionWhenBaseMissing readRebaseTarget readBranchProjection branchDto branchReferences
                let! observableReferences = getObservableLiveReferencesInBranch context branchDto branchReferences
                visibleReferences.AddRange(observableReferences)

            return visibleReferences :> seq<ReferenceDto>
        }

    /// Collects the directory versions reachable from the given reference roots. References often share a root
    /// directory version, so each distinct root is loaded once, in first-seen order; the result is the same set the
    /// per-reference loads would give.
    let internal collectReachableDirectoryVersions
        (loadRecursiveDirectoryVersions: DirectoryVersionId -> Task<DirectoryVersionDto seq>)
        (references: ReferenceDto seq)
        =
        task {
            let directoryVersions = Dictionary<DirectoryVersionId, DirectoryVersion>()

            for rootDirectoryId in
                references
                |> Seq.map (fun referenceDto -> referenceDto.DirectoryId)
                |> Seq.distinct do
                let! recursiveDirectories = loadRecursiveDirectoryVersions rootDirectoryId

                for directoryVersionDto in recursiveDirectories do
                    let directoryVersion = directoryVersionDto.DirectoryVersion
                    directoryVersions[directoryVersion.DirectoryVersionId] <- directoryVersion

            return directoryVersions.Values :> seq<DirectoryVersion>
        }

    /// Loads the unique directory versions reachable from the caller-observable reference roots.
    let private getObservableDirectoryVersions
        (context: HttpContext)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        (correlationId: CorrelationId)
        =
        task {
            let! references = getObservableReferences context ownerId organizationId repositoryId correlationId

            let loadRecursiveDirectoryVersions rootDirectoryId =
                task {
                    let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy rootDirectoryId repositoryId correlationId
                    let! recursiveDirectories = directoryVersionActorProxy.GetRecursiveDirectoryVersions false correlationId
                    return recursiveDirectories :> seq<DirectoryVersionDto>
                }

            return! collectReachableDirectoryVersions loadRecursiveDirectoryVersions references
        }

    /// Checks whether a directory version id is reachable from at least one caller-observable reference root.
    let private canObserveDirectoryVersion
        (context: HttpContext)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        (directoryVersionId: DirectoryVersionId)
        (correlationId: CorrelationId)
        =
        task {
            let! directoryVersions = getObservableDirectoryVersions context ownerId organizationId repositoryId correlationId

            return
                directoryVersions
                |> Seq.exists (fun directoryVersion -> directoryVersion.DirectoryVersionId = directoryVersionId)
        }

    /// Implements directory-version reachability as an absent-candidate validation result.
    let private directoryIdIsObservable
        (context: HttpContext)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryIdText: string)
        (directoryVersionIdText: string)
        (correlationId: CorrelationId)
        =
        ValueTask<Result<unit, DirectoryVersionError>>(
            task {
                match Guid.TryParse repositoryIdText, Guid.TryParse directoryVersionIdText with
                | (true, repositoryId), (true, directoryVersionId) ->
                    let! isObservable = canObserveDirectoryVersion context ownerId organizationId repositoryId directoryVersionId correlationId

                    return if isObservable then Ok() else Error DirectoryVersionError.DirectoryDoesNotExist
                | _, (false, _) -> return Error DirectoryVersionError.InvalidDirectoryVersionId
                | (false, _), _ -> return Error DirectoryVersionError.InvalidRepositoryId
            }
        )

    /// Implements batch directory-version reachability as an absent-candidate validation result.
    let private directoryIdsAreObservable
        (context: HttpContext)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryIdText: string)
        (directoryVersionIds: IEnumerable<DirectoryVersionId>)
        (correlationId: CorrelationId)
        =
        ValueTask<Result<unit, DirectoryVersionError>>(
            task {
                match Guid.TryParse repositoryIdText with
                | false, _ -> return Error DirectoryVersionError.InvalidRepositoryId
                | true, repositoryId ->
                    let! directoryVersions = getObservableDirectoryVersions context ownerId organizationId repositoryId correlationId

                    let observableDirectoryIds =
                        directoryVersions
                        |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
                        |> Set.ofSeq

                    let allObservable =
                        directoryVersionIds
                        |> Seq.forall observableDirectoryIds.Contains

                    return
                        if allObservable then
                            Ok()
                        else
                            Error DirectoryVersionError.DirectoryDoesNotExist
            }
        )

    /// Resolves a SHA-256 prefix only against directory versions reachable from caller-observable reference roots.
    let private resolveObservableDirectoryVersionBySha256Hash
        (context: HttpContext)
        ownerId
        organizationId
        repositoryId
        (sha256Hash: Sha256Hash)
        correlationId
        =
        task {
            let! directoryVersions = getObservableDirectoryVersions context ownerId organizationId repositoryId correlationId

            return
                directoryVersions
                |> resolveVisibleHashPrefix $"{sha256Hash}" (fun directoryVersion -> $"{directoryVersion.Sha256Hash}")
        }

    /// Resolves a BLAKE3 prefix only against directory versions reachable from caller-observable reference roots.
    let private resolveObservableDirectoryVersionByBlake3Hash
        (context: HttpContext)
        ownerId
        organizationId
        repositoryId
        (blake3Hash: Blake3Hash)
        correlationId
        =
        task {
            let! directoryVersions = getObservableDirectoryVersions context ownerId organizationId repositoryId correlationId

            return
                directoryVersions
                |> resolveVisibleHashPrefix $"{blake3Hash}" (fun directoryVersion -> $"{directoryVersion.Blake3Hash}")
        }

    /// Quotes caller text as a JSON string, escaping only quotes, backslashes, and control characters.
    let private relaxedJsonStringOptions = JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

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

    /// Check all candidates before allowing the first write. The Branch is never stored on the content.
    let private canStage (context: HttpContext) (parameters: DirectoryVersionParameters) =
        task {
            let ids = getGraceIds context
            let correlationId = getCorrelationId context

            let target, candidates =
                match parameters with
                | :? CreateParameters as single -> single.BranchId, Seq.singleton single.DirectoryVersion
                | :? SaveDirectoryVersionsParameters as batch -> batch.BranchId, seq batch.DirectoryVersions
                | _ -> String.Empty, Seq.empty

            match Guid.TryParse target with
            | true, branchId when branchId <> Guid.Empty ->
                let! policy = PermissionEvaluatorDefaults.directoryWritePolicy ids branchId context.User correlationId

                match policy with
                | Some paths when
                    candidates
                    |> Seq.forall (fun node ->
                        node.RepositoryId = ids.RepositoryId
                        && Authorization.canStageDirectory paths node.RelativePath)
                    ->
                    let actor = Branch.CreateActorProxy branchId ids.RepositoryId correlationId
                    let! branch = actor.Get correlationId

                    return
                        branch.BranchId = branchId
                        && branch.RepositoryId = ids.RepositoryId
                        && branch.OwnerId = ids.OwnerId
                        && branch.OrganizationId = ids.OrganizationId
                        && branch.DeletedAt.IsNone
                | _ -> return false
            | _ -> return false
        }

    /// Coordinates command processing for Grace Server. Each validation carries where its input came from, and only the
    /// first failed validation, in order, is described in the error.
    let private processCommandWithValidationOrigins<'T, 'Origin when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (validations: 'T -> ('Origin * ValueTask<Result<unit, DirectoryVersionError>>) array)
        (describeFailure: 'Origin -> DirectoryVersionError -> string)
        (command: 'T -> HttpContext -> Task<GraceResult<string>>)
        =
        task {
            try
                use activity = activitySource.StartActivity("processCommand", ActivityKind.Server)
                let! parameters = context |> parse<'T>
                let validationsWithOrigins = validations parameters
                let validationResults = validationsWithOrigins |> Array.map snd
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let! allowed =
                        task {
                            try
                                let! decision = canStage context parameters
                                return Some decision
                            with
                            | _ -> return None
                        }

                    match allowed with
                    | None ->
                        return!
                            (setStatusCode 503
                             >=> text PermissionEvaluation.UnavailableMessage)
                                earlyReturn
                                context
                    | Some false -> return! RequestErrors.FORBIDDEN "Forbidden." earlyReturn context
                    | Some true ->
                        match! command parameters context with
                        | Ok graceReturnValue -> return! context |> result200Ok graceReturnValue
                        | Error graceError -> return! context |> result400BadRequest graceError
                else
                    let mutable errorMessage = None
                    let mutable index = 0

                    while errorMessage.IsNone
                          && index < validationsWithOrigins.Length do
                        let origin, validation = validationsWithOrigins[index]
                        let! result = validation

                        match result with
                        | Error error -> errorMessage <- Some(describeFailure origin error)
                        | Ok () -> ()

                        index <- index + 1

                    let errorMessage =
                        errorMessage
                        |> Option.defaultWith (fun () -> DirectoryVersionError.getErrorMessage (None: DirectoryVersionError option))

                    let graceError = GraceError.Create errorMessage (getCorrelationId context)

                    graceError.Properties.Add("Path", context.Request.Path.Value)
                    return! context |> result400BadRequest graceError
            with
            | ex ->
                let graceError = GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (getCorrelationId context)

                graceError.Properties.Add("Path", context.Request.Path.Value)

                return!
                    context
                    |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex graceError
        }

    /// Coordinates process command processing for Grace Server.
    let processCommand<'T when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> HttpContext -> Task<GraceResult<string>>)
        =
        processCommandWithValidationOrigins
            context
            (fun parameters ->
                validations parameters
                |> Array.map (fun validation -> (), validation))
            (fun () error -> DirectoryVersionError.getErrorMessage error)
            command

    /// Builds the GraceError for a failed DirectoryVersion query validation. When the query names one DirectoryVersion
    /// and that DirectoryVersion does not exist, the error carries it as a typed missing DirectoryVersion.
    let directoryVersionQueryValidationError
        (correlationId: CorrelationId)
        (error: DirectoryVersionError option)
        (queriedDirectoryVersionIds: DirectoryVersionId seq)
        =
        let graceError = GraceError.Create (DirectoryVersionError.getErrorMessage error) correlationId

        match error with
        | Some DirectoryVersionError.DirectoryDoesNotExist ->
            graceError
            |> MissingDirectoryVersions.addTo queriedDirectoryVersionIds
        | _ -> graceError

    /// Checks a single DirectoryVersion read. When validation passed on a stale existence cache but the actor holds no
    /// state, the read returns the default DTO; that is the same reclaimed DirectoryVersion, so it gets the typed missing
    /// answer naming the queried ids instead of a 200 with an empty record.
    let directoryVersionGetResult
        (correlationId: CorrelationId)
        (queriedDirectoryVersionIds: DirectoryVersionId seq)
        (directoryVersionDto: DirectoryVersionDto)
        : Result<DirectoryVersionDto, GraceError>
        =
        if directoryVersionDto.DirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
            Error(directoryVersionQueryValidationError correlationId (Some DirectoryVersionError.DirectoryDoesNotExist) queriedDirectoryVersionIds)
        else
            Ok directoryVersionDto

    /// Coordinates query processing for Grace Server, naming the DirectoryVersions the query asked for so a
    /// DirectoryDoesNotExist answer can carry them as typed missing DirectoryVersions.
    let private processQueryNamingDirectoryVersions<'T, 'U when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        maxCount
        (query: QueryResult<IDirectoryVersionActor, 'U>)
        (queriedDirectoryVersionIds: 'T -> DirectoryVersionId seq)
        (checkQueryResult: CorrelationId -> DirectoryVersionId seq -> 'U -> Result<'U, GraceError>)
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

                    match checkQueryResult correlationId (queriedDirectoryVersionIds parameters) queryResult with
                    | Error graceError ->
                        graceError.Properties[ "Path" ] <- context.Request.Path.Value
                        return! context |> result400BadRequest graceError
                    | Ok queryResult ->
                        let graceReturnValue = GraceReturnValue.Create queryResult correlationId

                        let graceIds = getGraceIds context
                        graceReturnValue.Properties[ nameof OwnerId ] <- graceIds.OwnerId
                        graceReturnValue.Properties[ nameof OrganizationId ] <- graceIds.OrganizationId
                        graceReturnValue.Properties[ nameof RepositoryId ] <- graceIds.RepositoryId
                        graceReturnValue.Properties[ nameof BranchId ] <- graceIds.BranchId

                        return! context |> result200Ok graceReturnValue
                else
                    let! error = validationResults |> getFirstError

                    let graceError = directoryVersionQueryValidationError correlationId error (queriedDirectoryVersionIds parameters)

                    graceError.Properties.Add("Path", context.Request.Path.Value)
                    return! context |> result400BadRequest graceError
            with
            | ex ->
                return!
                    context
                    |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                        ex
                        (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
        }

    /// Coordinates process query processing for Grace Server.
    let processQuery<'T, 'U when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        maxCount
        (query: QueryResult<IDirectoryVersionActor, 'U>)
        =
        processQueryNamingDirectoryVersions context parameters validations maxCount query (fun _ -> Seq.empty) (fun _ _ result -> Ok result)

    /// Names the DirectoryVersion a single-id query reads, so a client that reads a reclaimed DirectoryVersion learns
    /// it is missing.
    let private queriedDirectoryVersionId (parameters: GetParameters) =
        match Guid.TryParse(parameters.DirectoryVersionId) with
        | true, directoryVersionId -> Seq.singleton directoryVersionId
        | false, _ -> Seq.empty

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
                        directoryIdIsObservable
                            context
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            $"{parameters.DirectoryVersionId}"
                            parameters.CorrelationId
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) =
                    task {
                        let! directoryVersionDto = actorProxy.Get(getCorrelationId context)
                        return directoryVersionDto
                    }

                let! parameters = context |> parse<GetParameters>
                return! processQueryNamingDirectoryVersions context parameters validations 1 query queriedDirectoryVersionId directoryVersionGetResult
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
                        directoryIdIsObservable
                            context
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            $"{parameters.DirectoryVersionId}"
                            parameters.CorrelationId
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) =
                    task {
                        let! directoryVersionDtos = actorProxy.GetRecursiveDirectoryVersions false (getCorrelationId context)

                        return directoryVersionDtos :> IEnumerable<DirectoryVersionDto>
                    }


                let! parameters = context |> parse<GetParameters>
                return! processQueryNamingDirectoryVersions context parameters validations 1 query queriedDirectoryVersionId (fun _ _ result -> Ok result)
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
                        directoryIdsAreObservable
                            context
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            parameters.DirectoryIds
                            parameters.CorrelationId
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
                            resolveObservableDirectoryVersionBySha256Hash
                                context
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                (Guid.Parse(parameters.RepositoryId))
                                (Sha256Hash parameters.Sha256Hash)
                                correlationId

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
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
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
                            resolveObservableDirectoryVersionByBlake3Hash
                                context
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                (Guid.Parse(parameters.RepositoryId))
                                (Blake3Hash parameters.Blake3Hash)
                                correlationId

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
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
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
                        DirectoryVersion.zipRootExists
                            (Guid.Parse(parameters.DirectoryVersionId))
                            repositoryId
                            parameters.CorrelationId
                            DirectoryVersionError.DirectoryDoesNotExist
                        directoryIdIsObservable
                            context
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            $"{parameters.RepositoryId}"
                            $"{parameters.DirectoryVersionId}"
                            parameters.CorrelationId
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) = actorProxy.GetZipFileUri(getCorrelationId context)

                let! parameters = context |> parse<GetZipFileParameters>
                context.Items[ nameof GetZipFileParameters ] <- parameters
                return! processQuery context parameters validations 1 query
            }

    /// Combines the per-entry create results of one SaveDirectoryVersions request into the route's answer.
    ///
    /// The answer lists every missing DirectoryVersion the entries reported, except ids in the request itself: an entry
    /// that failed for its own reason is not missing on the server, and resending it would not help.
    let combineSaveDirectoryVersionsResults
        (correlationId: CorrelationId)
        (requestDirectoryVersionIds: DirectoryVersionId seq)
        (results: GraceResult<string> seq)
        : GraceResult<string>
        =
        let results = results |> Seq.toArray

        let hasError =
            results
            |> Array.exists (fun result ->
                match result with
                | Ok _ -> false
                | Error _ -> true)

        if not hasError then
            Ok(GraceReturnValue.Create "Uploaded new directory versions." correlationId)
        else
            let requestIds = HashSet<DirectoryVersionId>(requestDirectoryVersionIds)
            let missingIds = List<DirectoryVersionId>()
            let sb = stringBuilderPool.Get()

            try
                for result in results do
                    match result with
                    | Ok _ -> ()
                    | Error error ->
                        sb.Append($"{error.Error}; ") |> ignore

                        for missingId in MissingDirectoryVersions.get error do
                            if not (requestIds.Contains missingId) then missingIds.Add missingId

                GraceError.Create (sb.ToString()) correlationId
                |> MissingDirectoryVersions.addTo missingIds
                |> Error
            finally
                stringBuilderPool.Return(sb)

    /// Save a list of directory versions.
    let SaveDirectoryVersions: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Runs each DirectoryVersions entry's validations in the route's order, paired with the entry index, the
                /// field checked, and the entry itself.
                let validations (parameters: SaveDirectoryVersionsParameters) =
                    parameters.DirectoryVersions
                    |> Seq.mapi (fun index directoryVersion ->
                        let origin field = struct (index, field, directoryVersion)

                        [|
                            origin (nameof directoryVersion.DirectoryVersionId),
                            String.isNotEmpty $"{directoryVersion.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                            origin (nameof directoryVersion.DirectoryVersionId),
                            Guid.isValidAndNotEmptyGuid $"{directoryVersion.DirectoryVersionId}" DirectoryVersionError.InvalidDirectoryVersionId
                            origin (nameof directoryVersion.RepositoryId),
                            String.isNotEmpty $"{directoryVersion.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                            origin (nameof directoryVersion.RepositoryId),
                            Guid.isValidAndNotEmptyGuid $"{directoryVersion.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                            origin (nameof directoryVersion.Sha256Hash),
                            String.isNotEmpty $"{directoryVersion.Sha256Hash}" DirectoryVersionError.Sha256HashIsRequired
                            origin (nameof directoryVersion.Sha256Hash),
                            String.isValidSha256Hash $"{directoryVersion.Sha256Hash}" DirectoryVersionError.InvalidSha256Hash
                            origin (nameof directoryVersion.RelativePath),
                            String.isNotEmpty $"{directoryVersion.RelativePath}" DirectoryVersionError.RelativePathMustNotBeEmpty
                            origin (nameof directoryVersion.RepositoryId),
                            Repository.repositoryIdExists
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                $"{directoryVersion.RepositoryId}"
                                parameters.CorrelationId
                                DirectoryVersionError.RepositoryDoesNotExist
                        |])
                    |> Seq.concat
                    |> Seq.toArray

                /// Names the entry index and field that failed first, then the entry's caller-supplied path (JSON-quoted,
                /// so quotes or newlines in it stay readable) and DirectoryVersionId.
                let describeFailure (struct (index: int, field: string, directoryVersion: DirectoryVersion)) (error: DirectoryVersionError) =
                    let relativePath = JsonSerializer.Serialize($"{directoryVersion.RelativePath}", relaxedJsonStringOptions)
                    $"DirectoryVersions[{index}].{field} (RelativePath {relativePath}, DirectoryVersionId {directoryVersion.DirectoryVersionId}): {DirectoryVersionError.getErrorMessage error}"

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

                        return
                            combineSaveDirectoryVersionsResults
                                correlationId
                                (parameters.DirectoryVersions
                                 |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId))
                                results
                    }

                return! processCommandWithValidationOrigins context validations describeFailure command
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
