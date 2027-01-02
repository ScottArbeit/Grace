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
open Microsoft.Extensions.Logging
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Text
open System.Text.Json
open System.Security.Claims
open System.Threading.Tasks
open System.IO
open Grace.Shared.Parameters.Repository
open Grace.Types.Usage
open NodaTime

/// Contains Grace Server directory version behavior and supporting helpers.
module DirectoryVersion =

    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> DirectoryVersionParameters> = 'T -> ValueTask<Result<unit, DirectoryVersionError>> array
    //type QueryResult<'T, 'U when 'T :> DirectoryParameters> = 'T -> int -> IDirectoryVersionActor ->Task<'U>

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

    /// How many DirectoryVersions one parent or Reference query names.
    let internal reachabilityBatchSize = 32

    /// The most Branch-scope candidates a Reference query names in its Branch filter. Above this the query reads every
    /// Reference on the batch and the server keeps the candidates' rows. On Azure, a filter over up to 64 candidates cost
    /// a fraction of the unfiltered query; near 256 it cost about the same, and at 4,096 more.
    let internal maxFilteredBranchScopeCandidates = 64

    /// The reads one request's DirectoryVersion visibility decisions use. Production binds them to Cosmos DB, the
    /// actors and BranchAudience; tests bind them to fakes.
    type ReachabilityReads =
        {
            /// The caller's Grace user id, when the request has one.
            CallerUserId: UserId option
            /// Lists the DirectoryVersions that name any of the given ones as a child.
            ReadParents: DirectoryVersionId array -> Task<DirectoryVersionId array>
            /// Reads the References rooted at the given DirectoryVersions with a filter, a page at a time, until the visitor
            /// returns true, and reports whether it did.
            ScanReferences: DirectoryVersionId array -> ReferenceRootFilter -> (ReferenceDto array -> Task<bool>) -> Task<bool>
            /// Reports whether the caller has RepositoryAdmin over the Repository, checked once per request.
            HasRepositoryAdministration: unit -> Task<bool>
            /// Lists the Branches whose Branch-scope assignments may name the caller, read once per request.
            BranchScopeCandidates: unit -> Task<Set<BranchId>>
            /// Decides from the authoritative Branch, Reference and AccessControl state whether a Reference a query returned
            /// is a live path the caller can observe.
            ConfirmPath: ReferenceDto -> Task<bool>
        }

    /// Decides whether the caller can observe DirectoryVersions in one Repository, for one request. A DirectoryVersion is
    /// observable when a live Reference on a live Branch, both observable to the caller, has it as its root or as a
    /// DirectoryVersion below that root. The walk goes up from the DirectoryVersion through the exact parent edges that
    /// recursive reads follow down, a level at a time, and asks for the References rooted at what it reaches. It stops at
    /// the first confirmed path and reads everything before it answers that none exists. Query rows only propose
    /// candidates; the answer always comes from ConfirmPath. Its cost grows with the DirectoryVersion's ancestry and with
    /// the References on it, not with the rest of the Repository.
    type DirectoryVersionReachability(reads: ReachabilityReads) =
        /// DirectoryVersions this request has shown observable. Anything below one of them is observable too.
        let observable = HashSet<DirectoryVersionId>()
        /// References this request has already decided, so a later query that returns them again costs no reads.
        let decided = HashSet<ReferenceId>()

        /// Confirms rows in order and returns the root of the first confirmed path. `isCandidate` skips rows that can't be
        /// a path without deciding them.
        let confirmFirst (isCandidate: ReferenceDto -> bool) (rows: ReferenceDto array) =
            task {
                let mutable found = None
                let mutable index = 0

                while found.IsNone && index < rows.Length do
                    let row = rows[index]

                    if row.DeletedAt.IsNone && isCandidate row && decided.Add row.ReferenceId then
                        let! confirmed = reads.ConfirmPath row

                        if confirmed then
                            found <- Some row.DirectoryId

                    index <- index + 1

                return found
            }

        /// Reads one filtered query on the batch and returns the root of the first confirmed path.
        let scanFor (batch: DirectoryVersionId array) filter isCandidate =
            task {
                let mutable found = None

                let! _ =
                    reads.ScanReferences batch filter (fun rows ->
                        task {
                            let! witness = confirmFirst isCandidate rows
                            found <- witness
                            return witness.IsSome
                        })

                return found
            }

        /// Finds a confirmed path rooted at one of the batch's DirectoryVersions among the References the caller might
        /// observe without RepositoryAdmin or a Branch-scope role. It reads neither.
        let findGrantFreePathRoot (batch: DirectoryVersionId array) = scanFor batch (ObservableWithoutBranchAuthority reads.CallerUserId) (fun _ -> true)

        /// Finds a confirmed path rooted at one of the batch's DirectoryVersions that needs authority: with RepositoryAdmin
        /// it reads every Reference on the batch; otherwise it reads the Branch-scope candidates and the References on them.
        let findAuthorizedPathRoot (batch: DirectoryVersionId array) =
            task {
                match! reads.HasRepositoryAdministration() with
                | true -> return! scanFor batch AllReferences (fun _ -> true)
                | false ->
                    let! candidates = reads.BranchScopeCandidates()

                    if candidates.IsEmpty then
                        return None
                    elif candidates.Count <= maxFilteredBranchScopeCandidates then
                        return! scanFor batch (OnBranches(Set.toArray candidates)) (fun _ -> true)
                    else
                        return! scanFor batch AllReferences (fun row -> candidates.Contains row.BranchId)
            }

        /// Returns the root of the first path `find` confirms over the DirectoryVersions, a batch at a time.
        let firstPathRoot (find: DirectoryVersionId array -> Task<DirectoryVersionId option>) (directoryVersionIds: DirectoryVersionId array) =
            task {
                let batches = directoryVersionIds |> Array.chunkBySize reachabilityBatchSize

                let mutable found = None
                let mutable index = 0

                while found.IsNone && index < batches.Length do
                    let! batchRoot = find batches[index]
                    found <- batchRoot
                    index <- index + 1

                return found
            }

        /// Counts the DirectoryVersions the walks visited.
        member val Visited = 0 with get, set

        /// Checks whether the caller can observe one DirectoryVersion. The first pass climbs the whole ancestry looking only
        /// for paths that need no authority, so content reachable from public or the caller's own work never checks
        /// RepositoryAdmin or reads Branch-scope candidates. Only when it finds none does the second pass look for paths that
        /// need authority, over every DirectoryVersion the first pass reached.
        member this.CanObserveAsync(directoryVersionId: DirectoryVersionId) =
            task {
                if observable.Contains directoryVersionId then
                    return true
                else
                    let visited = HashSet<DirectoryVersionId>([ directoryVersionId ])
                    let walked = List<DirectoryVersionId>()
                    let mutable frontier = [| directoryVersionId |]
                    let mutable pathRoot = None

                    while pathRoot.IsNone && frontier.Length > 0 do
                        this.Visited <- this.Visited + frontier.Length
                        walked.AddRange frontier

                        match frontier |> Array.tryFind observable.Contains with
                        | Some known -> pathRoot <- Some known
                        | None ->
                            let! found = firstPathRoot findGrantFreePathRoot frontier
                            pathRoot <- found

                            if pathRoot.IsNone then
                                let parents = List<DirectoryVersionId>()

                                for batch in frontier |> Array.chunkBySize reachabilityBatchSize do
                                    let! batchParents = reads.ReadParents batch

                                    for parentId in batchParents do
                                        if visited.Add parentId then
                                            parents.Add parentId

                                frontier <- parents.ToArray()

                    if pathRoot.IsNone then
                        let! found = firstPathRoot findAuthorizedPathRoot (walked.ToArray())
                        pathRoot <- found

                    match pathRoot with
                    | Some root ->
                        observable.Add root |> ignore
                        observable.Add directoryVersionId |> ignore
                        return true
                    | None -> return false
            }

        /// Checks whether the caller can observe every one of the DirectoryVersions, stopping at the first it can't.
        member this.CanObserveAllAsync(directoryVersionIds: DirectoryVersionId seq) =
            task {
                let pending = Queue<DirectoryVersionId>(Seq.distinct directoryVersionIds)
                let mutable allObservable = true

                while allObservable && pending.Count > 0 do
                    let! canObserve = this.CanObserveAsync(pending.Dequeue())
                    allObservable <- canObserve

                return allObservable
            }

        /// Resolves a hash prefix against the DirectoryVersions the caller can observe: `scan` reads every DirectoryVersion
        /// that carries the prefix, and each is checked until two distinct observable ones settle the answer as ambiguous.
        member this.ResolveHashPrefixAsync
            (scan: (DirectoryVersion array -> Task<bool>) -> Task<unit>)
            (hashPrefix: string)
            (getHash: DirectoryVersion -> string)
            =
            task {
                let checkedIds = HashSet<DirectoryVersionId>()
                let observableMatches = List<DirectoryVersion>()

                do!
                    scan (fun page ->
                        task {
                            let mutable index = 0

                            while observableMatches.Count < 2 && index < page.Length do
                                let candidate = page[index]

                                if
                                    hashMatchesPrefix hashPrefix (getHash candidate)
                                    && checkedIds.Add candidate.DirectoryVersionId
                                then
                                    let! canObserve = this.CanObserveAsync(candidate.DirectoryVersionId)

                                    if canObserve then
                                        observableMatches.Add candidate

                                index <- index + 1

                            return observableMatches.Count >= 2
                        })

                return resolveVisibleHashPrefix hashPrefix getHash observableMatches
            }

    /// The actor reads that confirm a candidate path. Production reads the Branch and Reference actors; tests supply them.
    type internal PathConfirmationReads =
        {
            /// Reads a Branch's persisted events.
            ReadBranchEvents: BranchId -> Task<IReadOnlyList<BranchEvent>>
            /// Reads the stock Branch projection, BranchActor.Get, which raises when it can't return the Branch, such as
            /// when its base is missing and nothing replaces it.
            ReadBranchProjection: BranchId -> Task<BranchDto>
            /// Reads a Reference's current state.
            ReadReference: ReferenceId -> Task<ReferenceDto>
        }

    /// Decides from authoritative state whether a Reference a query returned is a live path the caller can observe, for
    /// one request. Cheapest checks run first, and each Branch is read at most once per request:
    ///
    /// 1. The Branch, folded from its persisted events, is live and in this Repository.
    /// 2. The caller can observe the Branch and the row under the Branch-scope rule.
    /// 3. The Reference actor still holds the Reference, live, on the same Branch and root, and the caller can observe it.
    /// 4. The stock Branch projection accepts the Branch, as every Branch read does. It raises when the Branch's base is
    ///    missing and nothing replaces it; that raise fails the request, as it does on the epic's whole-Repository scan.
    ///
    /// The projection is read only when it is all that stands between the path and a grant.
    type internal PathConfirmation
        (
            context: HttpContext,
            ownerId: OwnerId,
            organizationId: OrganizationId,
            repositoryId: RepositoryId,
            reads: PathConfirmationReads,
            work: DirectoryVersionReachabilityWork
        ) =
        let folded = Dictionary<BranchId, BranchDto option>()
        let accepted = Dictionary<BranchId, bool>()

        /// Reports whether a Branch is live and belongs to this Repository.
        let isLiveHere (branchId: BranchId) (branchDto: BranchDto) =
            branchDto.BranchId = branchId
            && branchDto.DeletedAt.IsNone
            && branchDto.OwnerId = ownerId
            && branchDto.OrganizationId = organizationId
            && branchDto.RepositoryId = repositoryId
            && not (String.IsNullOrEmpty branchDto.BranchName)

        /// Returns the Branch folded from its persisted events when it is live here.
        let liveBranch (branchId: BranchId) =
            task {
                match folded.TryGetValue branchId with
                | true, branch -> return branch
                | false, _ ->
                    work.BranchReads <- work.BranchReads + 1
                    let! branchEvents = reads.ReadBranchEvents branchId
                    let branchDto = foldPersistedBranchEvents branchEvents
                    let branch = if isLiveHere branchId branchDto then Some branchDto else None
                    folded[branchId] <- branch
                    return branch
            }

        /// Reports whether the stock Branch projection still returns the Branch, live here. A raise propagates.
        let projectionAccepts (branchId: BranchId) =
            task {
                match accepted.TryGetValue branchId with
                | true, answer -> return answer
                | false, _ ->
                    work.BranchProjectionReads <- work.BranchProjectionReads + 1
                    let! projected = reads.ReadBranchProjection branchId
                    let answer = isLiveHere branchId projected
                    accepted[branchId] <- answer
                    return answer
            }

        /// Decides whether `row` is a live path the caller can observe.
        member _.ConfirmAsync(row: ReferenceDto) =
            task {
                match! liveBranch row.BranchId with
                | None -> return false
                | Some branchDto ->
                    match! BranchAudience.canObserveReferenceInBranch context branchDto row with
                    | false -> return false
                    | true ->
                        work.ReferenceReads <- work.ReferenceReads + 1
                        let! current = reads.ReadReference row.ReferenceId

                        if
                            current.ReferenceId <> row.ReferenceId
                            || current.DeletedAt.IsSome
                            || current.BranchId <> row.BranchId
                            || current.DirectoryId <> row.DirectoryId
                        then
                            return false
                        else
                            match! BranchAudience.canObserveReferenceInBranch context branchDto current with
                            | false -> return false
                            | true -> return! projectionAccepts row.BranchId
            }

    /// One request's reachability decisions for one Repository, with the work they did.
    type internal RequestReachability = { Reachability: DirectoryVersionReachability; Work: DirectoryVersionReachabilityWork }

    /// Keep all reads for one Repository on the same request-local walk.
    let private reachabilityKey (repositoryId: RepositoryId) = $"Grace.Server.DirectoryVersion.Reachability:{repositoryId}"

    /// Bind the request's visibility reads and counters together for subsequent checks of either root.
    let internal bindRequestReachability (context: HttpContext) repositoryId reads work =
        let created = { Reachability = DirectoryVersionReachability(reads); Work = work }
        context.Items[reachabilityKey repositoryId] <- box created
        created

    /// Returns the request's reachability decisions for the Repository, creating them on first use, so every check in one
    /// request shares what it has already read and shown.
    let private getRequestReachability
        (context: HttpContext)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        (correlationId: CorrelationId)
        =
        match context.Items.TryGetValue(reachabilityKey repositoryId) with
        | true, (:? RequestReachability as existing) -> existing
        | _ ->
            let work = DirectoryVersionReachabilityWork()
            let cancellationToken = context.RequestAborted

            let confirmation =
                PathConfirmation(
                    context,
                    ownerId,
                    organizationId,
                    repositoryId,
                    {
                        ReadBranchEvents =
                            fun branchId ->
                                let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
                                branchActorProxy.GetEvents correlationId
                        ReadBranchProjection =
                            fun branchId ->
                                let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
                                branchActorProxy.Get correlationId
                        ReadReference =
                            fun referenceId ->
                                let referenceActorProxy = Reference.CreateActorProxy referenceId repositoryId correlationId
                                referenceActorProxy.Get correlationId
                    },
                    work
                )

            let reads =
                {
                    CallerUserId = PrincipalMapper.tryGetUserId context.User |> Option.map UserId
                    ReadParents = fun childIds -> readParentDirectoryVersionIds repositoryId childIds work correlationId cancellationToken
                    ScanReferences =
                        fun directoryIds filter visit ->
                            scanReferencesOnDirectoryVersions repositoryId directoryIds filter visit work correlationId cancellationToken
                    HasRepositoryAdministration =
                        fun () ->
                            task {
                                let! caller = BranchAudience.getRepositoryCallerAudience context ownerId organizationId repositoryId
                                return caller.HasRepositoryAdministration
                            }
                    BranchScopeCandidates =
                        fun () ->
                            task {
                                try
                                    return! BranchAudience.readBranchScopeCandidates context repositoryId
                                with ex ->
                                    return
                                        AuthorizationMiddleware.failVisibilityCheck
                                            context
                                            Operation.BranchRead
                                            (Resource.Repository(ownerId, organizationId, repositoryId))
                                            ex
                            }
                    ConfirmPath = confirmation.ConfirmAsync
                }

            bindRequestReachability context repositoryId reads work

    /// Records the work one visibility check did, so measurements and operators can see what each read cost.
    let private logReachabilityWork
        (context: HttpContext)
        (repositoryId: RepositoryId)
        (check: string)
        (outcome: string)
        (requestReachability: RequestReachability)
        =
        let work = requestReachability.Work
        let log = ApplicationContext.loggerFactory.CreateLogger("DirectoryVersion.Server")

        log.LogInformation(
            "DirectoryVersion visibility check. CorrelationId: {CorrelationId}; RepositoryId: {RepositoryId}; Check: {Check}; Outcome: {Outcome}; DirectoryVersionsVisited: {Visited}; ParentQueries: {ParentQueries}; ParentPages: {ParentPages}; ParentRows: {ParentRows}; ReferenceQueries: {ReferenceQueries}; ReferencePages: {ReferencePages}; ReferenceRows: {ReferenceRows}; HashQueries: {HashQueries}; HashPages: {HashPages}; HashRows: {HashRows}; BranchReads: {BranchReads}; BranchProjectionReads: {BranchProjectionReads}; ReferenceReads: {ReferenceReads}; RepositoryAdminChecked: {AdminChecked}; BranchScopeCandidatesRead: {CandidatesRead}; RequestCharge: {RequestCharge}",
            getCorrelationId context,
            repositoryId,
            check,
            outcome,
            requestReachability.Reachability.Visited,
            work.ParentQueries,
            work.ParentPages,
            work.ParentRows,
            work.ReferenceQueries,
            work.ReferencePages,
            work.ReferenceRows,
            work.HashQueries,
            work.HashPages,
            work.HashRows,
            work.BranchReads,
            work.BranchProjectionReads,
            work.ReferenceReads,
            context.Items.ContainsKey $"Grace.Server.BranchAudience.Caller:{repositoryId}",
            context.Items.ContainsKey $"Grace.Server.BranchAudience.Candidates:{repositoryId}",
            work.RequestCharge
        )

    /// Decide reachability for a single DirectoryVersion and record the work for this check.
    let internal canObserveDirectoryId context ownerId organizationId repositoryId directoryVersionId correlationId =
        task {
            let requestReachability = getRequestReachability context ownerId organizationId repositoryId correlationId
            let! isObservable = requestReachability.Reachability.CanObserveAsync directoryVersionId
            logReachabilityWork context repositoryId "id" (if isObservable then "observable" else "missing") requestReachability
            return isObservable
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
                    let! isObservable = canObserveDirectoryId context ownerId organizationId repositoryId directoryVersionId correlationId
                    return if isObservable then Ok() else Error DirectoryVersionError.DirectoryDoesNotExist
                | _, (false, _) -> return Error DirectoryVersionError.InvalidDirectoryVersionId
                | (false, _), _ -> return Error DirectoryVersionError.InvalidRepositoryId
            }
        )

    /// Give each ZIP check its own reachability and Branch audience reads. Cache redeems on behalf of the
    /// preparing user, so use only the mapped principals and effective claims supplied by the caller of this check.
    let internal zipVisibilityContext (context: HttpContext) (principals: Principal list) (claims: Set<string>) =
        let identity = ClaimsIdentity()

        for principal in principals do
            match principal.PrincipalType with
            | PrincipalType.User -> identity.AddClaim(Claim(PrincipalMapper.GraceUserIdClaim, principal.PrincipalId))
            | PrincipalType.Group -> identity.AddClaim(Claim(PrincipalMapper.GraceGroupIdClaim, principal.PrincipalId))
            | PrincipalType.Service -> ()

        for claim in claims do
            identity.AddClaim(Claim(PrincipalMapper.GraceClaim, claim))

        let fresh = DefaultHttpContext(RequestServices = context.RequestServices, RequestAborted = context.RequestAborted, User = ClaimsPrincipal(identity))
        fresh.Items[Constants.CorrelationId] <- getCorrelationId context
        fresh

    /// Reuse the DirectoryVersion reader for Direct and Cache without carrying an earlier allow across ZIP creation.
    let internal zipRootIsObservable context principals claims ownerId organizationId repositoryId directoryVersionId =
        task {
            let fresh = zipVisibilityContext context principals claims

            try
                return! canObserveDirectoryId fresh ownerId organizationId repositoryId directoryVersionId (getCorrelationId context)
            with ex ->
                return
                    AuthorizationMiddleware.failVisibilityCheck context Operation.RepositoryRead (Resource.Repository(ownerId, organizationId, repositoryId)) ex
        }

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
                    let requestReachability = getRequestReachability context ownerId organizationId repositoryId correlationId
                    let! allObservable = requestReachability.Reachability.CanObserveAllAsync directoryVersionIds
                    logReachabilityWork context repositoryId "ids" (if allObservable then "observable" else "missing") requestReachability

                    return
                        if allObservable then
                            Ok()
                        else
                            Error DirectoryVersionError.DirectoryDoesNotExist
            }
        )

    /// Resolves a hash prefix only against DirectoryVersions the caller can observe. Every DirectoryVersion carrying the
    /// prefix is a candidate; hidden ones neither answer nor make the prefix ambiguous.
    let private resolveObservableDirectoryVersionByHashPrefix
        (context: HttpContext)
        ownerId
        organizationId
        repositoryId
        (hashFieldName: string)
        (hashPrefix: string)
        (getHash: DirectoryVersion -> string)
        correlationId
        =
        task {
            let requestReachability = getRequestReachability context ownerId organizationId repositoryId correlationId
            let trimmedPrefix = hashPrefix.Trim()

            let scan visit =
                scanDirectoryVersionsByHashPrefix repositoryId hashFieldName trimmedPrefix visit requestReachability.Work correlationId context.RequestAborted

            let! resolution = requestReachability.Reachability.ResolveHashPrefixAsync scan trimmedPrefix getHash

            let outcome =
                match resolution with
                | NoMatches -> "missing"
                | UniqueMatch _ -> "observable"
                | AmbiguousMatches _ -> "ambiguous"

            logReachabilityWork context repositoryId hashFieldName outcome requestReachability
            return resolution
        }

    /// Resolves a SHA-256 prefix only against directory versions the caller can observe.
    let internal resolveObservableDirectoryVersionBySha256Hash
        (context: HttpContext)
        ownerId
        organizationId
        repositoryId
        (sha256Hash: Sha256Hash)
        correlationId
        =
        resolveObservableDirectoryVersionByHashPrefix
            context
            ownerId
            organizationId
            repositoryId
            (nameof DirectoryVersion.Default.Sha256Hash)
            $"{sha256Hash}"
            (fun directoryVersion -> $"{directoryVersion.Sha256Hash}")
            correlationId

    /// Resolves a BLAKE3 prefix only against directory versions the caller can observe.
    let internal resolveObservableDirectoryVersionByBlake3Hash
        (context: HttpContext)
        ownerId
        organizationId
        repositoryId
        (blake3Hash: Blake3Hash)
        correlationId
        =
        resolveObservableDirectoryVersionByHashPrefix
            context
            ownerId
            organizationId
            repositoryId
            (nameof DirectoryVersion.Default.Blake3Hash)
            $"{blake3Hash}"
            (fun directoryVersion -> $"{directoryVersion.Blake3Hash}")
            correlationId

    /// Quotes caller text as a JSON string, escaping only quotes, backslashes, and control characters.
    let private relaxedJsonStringOptions = JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    /// Implements directory save depth for the server request pipeline.
    let private directorySaveDepth (relativePath: RelativePath) =
        let trimmedPath = $"{relativePath}".Trim().TrimEnd('/', '\\')

        if String.IsNullOrWhiteSpace trimmedPath || trimmedPath = "." then
            0
        else
            trimmedPath.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries).Length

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
                            with _ ->
                                return None
                        }

                    match allowed with
                    | None -> return! (setStatusCode 503 >=> text PermissionEvaluation.UnavailableMessage) earlyReturn context
                    | Some false -> return! RequestErrors.FORBIDDEN "Forbidden." earlyReturn context
                    | Some true ->
                        match! command parameters context with
                        | Ok graceReturnValue -> return! context |> result200Ok graceReturnValue
                        | Error graceError -> return! context |> result400BadRequest graceError
                else
                    let mutable errorMessage = None
                    let mutable index = 0

                    while errorMessage.IsNone && index < validationsWithOrigins.Length do
                        let origin, validation = validationsWithOrigins[index]
                        let! result = validation

                        match result with
                        | Error error -> errorMessage <- Some(describeFailure origin error)
                        | Ok() -> ()

                        index <- index + 1

                    let errorMessage =
                        errorMessage
                        |> Option.defaultWith (fun () -> DirectoryVersionError.getErrorMessage (None: DirectoryVersionError option))

                    let graceError = GraceError.Create errorMessage (getCorrelationId context)

                    graceError.Properties.Add("Path", context.Request.Path.Value)
                    return! context |> result400BadRequest graceError
            with ex ->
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
            (fun parameters -> validations parameters |> Array.map (fun validation -> (), validation))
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
        | Some DirectoryVersionError.DirectoryDoesNotExist -> graceError |> MissingDirectoryVersions.addTo queriedDirectoryVersionIds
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
    /// DirectoryDoesNotExist answer can carry them as typed missing DirectoryVersions. `respond` writes a successful
    /// answer, so a route can make a last check before its result leaves the server.
    let private processValidatedQuery<'T, 'U when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (query: 'T -> RepositoryId -> CorrelationId -> Task<'U>)
        (queriedDirectoryVersionIds: 'T -> DirectoryVersionId seq)
        (checkQueryResult: CorrelationId -> DirectoryVersionId seq -> 'U -> Result<'U, GraceError>)
        (respond: HttpContext -> GraceReturnValue<'U> -> Task<HttpContext option>)
        =
        task {
            let correlationId = getCorrelationId context
            let repositoryId = Guid.Parse(parameters.RepositoryId)

            try
                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let! queryResult = query parameters repositoryId correlationId

                    match checkQueryResult correlationId (queriedDirectoryVersionIds parameters) queryResult with
                    | Error graceError ->
                        graceError.Properties["Path"] <- context.Request.Path.Value
                        return! context |> result400BadRequest graceError
                    | Ok queryResult ->
                        let graceReturnValue = GraceReturnValue.Create queryResult correlationId

                        let graceIds = getGraceIds context
                        graceReturnValue.Properties[nameof OwnerId] <- graceIds.OwnerId
                        graceReturnValue.Properties[nameof OrganizationId] <- graceIds.OrganizationId
                        graceReturnValue.Properties[nameof RepositoryId] <- graceIds.RepositoryId
                        graceReturnValue.Properties[nameof BranchId] <- graceIds.BranchId

                        return! respond context graceReturnValue
                else
                    let! error = validationResults |> getFirstError

                    let graceError = directoryVersionQueryValidationError correlationId error (queriedDirectoryVersionIds parameters)

                    graceError.Properties.Add("Path", context.Request.Path.Value)
                    return! context |> result400BadRequest graceError
            with ex ->
                return!
                    context
                    |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                        ex
                        (GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" correlationId)
        }

    /// Run a single-ID query after its validations pass.
    let private processQueryResponding<'T, 'U when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        maxCount
        (query: QueryResult<IDirectoryVersionActor, 'U>)
        (queriedDirectoryVersionIds: 'T -> DirectoryVersionId seq)
        (checkQueryResult: CorrelationId -> DirectoryVersionId seq -> 'U -> Result<'U, GraceError>)
        (respond: HttpContext -> GraceReturnValue<'U> -> Task<HttpContext option>)
        =
        /// Only single-ID queries need an actor for DirectoryVersionId.
        let run (request: 'T) repositoryId correlationId =
            let actorProxy = DirectoryVersion.CreateActorProxy (Guid.Parse(request.DirectoryVersionId)) repositoryId correlationId
            query context maxCount actorProxy

        processValidatedQuery context parameters validations run queriedDirectoryVersionIds checkQueryResult respond

    /// Coordinates query processing for Grace Server, naming the DirectoryVersions the query asked for, and answers a
    /// result with 200.
    let private processQueryNamingDirectoryVersions<'T, 'U when 'T :> DirectoryVersionParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        maxCount
        (query: QueryResult<IDirectoryVersionActor, 'U>)
        (queriedDirectoryVersionIds: 'T -> DirectoryVersionId seq)
        (checkQueryResult: CorrelationId -> DirectoryVersionId seq -> 'U -> Result<'U, GraceError>)
        =
        processQueryResponding context parameters validations maxCount query queriedDirectoryVersionIds checkQueryResult (fun context graceReturnValue ->
            context |> result200Ok graceReturnValue)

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

    /// Use the existing missing-version validation error for a hidden tree, including the queried IDs where applicable.
    let private visible (canRead: seq<DirectoryVersionId> -> Task<bool>) ids =
        ValueTask<Result<unit, DirectoryVersionError>>(
            task {
                let! allowed = canRead ids
                return if allowed then Ok() else Error DirectoryVersionError.DirectoryDoesNotExist
            }
        )

    /// Get a directory version.
    let Get: HttpHandler =
        CompleteTree.guard
        <| fun canRead (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Implements validations for the server request pipeline.
                let validations (parameters: GetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        match RequiredInputs.parseId parameters.DirectoryVersionId DirectoryVersionError.InvalidDirectoryVersionId with
                        | Error error -> Error error |> returnValueTask
                        | Ok directoryVersionId ->
                            Repository.repositoryIdExists
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                $"{parameters.RepositoryId}"
                                parameters.CorrelationId
                                DirectoryVersionError.RepositoryDoesNotExist

                            DirectoryVersion.directoryIdExists
                                directoryVersionId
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

                            visible canRead [ directoryVersionId ]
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
        CompleteTree.guard
        <| fun canRead (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Implements validations for the server request pipeline.
                let validations (parameters: GetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid $"{parameters.RepositoryId}" DirectoryVersionError.InvalidRepositoryId
                        match RequiredInputs.parseId parameters.DirectoryVersionId DirectoryVersionError.InvalidDirectoryVersionId with
                        | Error error -> Error error |> returnValueTask
                        | Ok directoryVersionId ->
                            Repository.repositoryIdExists
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                $"{parameters.RepositoryId}"
                                parameters.CorrelationId
                                DirectoryVersionError.RepositoryDoesNotExist

                            DirectoryVersion.directoryIdExists
                                directoryVersionId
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

                            visible canRead [ directoryVersionId ]
                    |]

                /// Implements query for the server request pipeline.
                let query (context: HttpContext) (maxCount: int) (actorProxy: IDirectoryVersionActor) =
                    task {
                        let! directoryVersionDtos = actorProxy.GetRecursiveDirectoryVersions false (getCorrelationId context)

                        return directoryVersionDtos.Value :> IEnumerable<DirectoryVersionDto>
                    }


                let! parameters = context |> parse<GetParameters>
                return! processQueryNamingDirectoryVersions context parameters validations 1 query queriedDirectoryVersionId (fun _ _ result -> Ok result)
            }

    /// Read validated DirectoryIds sequentially, preserving request order and repeated IDs.
    let internal readBatch (parameters: GetByDirectoryIdsParameters) (read: DirectoryVersionId -> Task<DirectoryVersionDto>) =
        task {
            let results = List<DirectoryVersionDto>()

            for id in parameters.DirectoryIds do
                let! dto = read id
                results.Add(dto)

            return results :> IEnumerable<DirectoryVersionDto>
        }

    /// Get a list of directory versions by directory ids.
    let GetByDirectoryIds: HttpHandler =
        CompleteTree.guard
        <| fun canRead (next: HttpFunc) (context: HttpContext) ->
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
                        visible canRead parameters.DirectoryIds
                    |]

                /// Use the Repository selected by the request context for each validated ID.
                let query parameters _ correlationId =
                    readBatch parameters (fun id ->
                        let actorProxy = DirectoryVersion.CreateActorProxy id repositoryId correlationId
                        actorProxy.Get(correlationId))

                let! parameters = context |> parse<GetByDirectoryIdsParameters>

                return!
                    processValidatedQuery context parameters validations query (fun _ -> Seq.empty) (fun _ _ result -> Ok result) (fun context value ->
                        context |> result200Ok value)
            }

    /// Get a directory version by its SHA256 hash.
    let GetBySha256Hash: HttpHandler =
        CompleteTree.guard
        <| fun canRead (next: HttpFunc) (context: HttpContext) ->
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

                        match! CompleteTree.resolution canRead resolution with
                        | NoMatches ->
                            let graceError = GraceError.Create (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist) correlationId

                            graceError.Properties[nameof OwnerId] <- graceIds.OwnerId
                            graceError.Properties[nameof OrganizationId] <- graceIds.OrganizationId
                            graceError.Properties[nameof RepositoryId] <- graceIds.RepositoryId
                            graceError.Properties[nameof BranchId] <- graceIds.BranchId
                            return! context |> result400BadRequest graceError
                        | UniqueMatch directoryVersion ->
                            let graceReturnValue = GraceReturnValue.Create directoryVersion correlationId

                            graceReturnValue.Properties[nameof OwnerId] <- graceIds.OwnerId
                            graceReturnValue.Properties[nameof OrganizationId] <- graceIds.OrganizationId
                            graceReturnValue.Properties[nameof RepositoryId] <- graceIds.RepositoryId
                            graceReturnValue.Properties[nameof BranchId] <- graceIds.BranchId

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
                | :? QueryUnavailableException as ex ->
                    return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create ex.Message correlationId) context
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
        graceReturnValue.Properties[nameof OwnerId] <- graceIds.OwnerId
        graceReturnValue.Properties[nameof OrganizationId] <- graceIds.OrganizationId
        graceReturnValue.Properties[nameof RepositoryId] <- graceIds.RepositoryId
        graceReturnValue.Properties[nameof BranchId] <- graceIds.BranchId
        graceReturnValue

    /// Implements directory version hash error for the server request pipeline.
    let private directoryVersionHashError (context: HttpContext) message =
        let graceError = GraceError.Create message (getCorrelationId context)
        graceError.Properties.Add("Path", context.Request.Path.Value)
        graceError

    /// Get a directory version by its BLAKE3 hash or unique BLAKE3 prefix.
    let GetByBlake3Hash: HttpHandler =
        CompleteTree.guard
        <| fun canRead (next: HttpFunc) (context: HttpContext) ->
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

                        match! CompleteTree.resolution canRead resolution with
                        | NoMatches ->
                            return!
                                context
                                |> result400BadRequest (
                                    directoryVersionHashError
                                        context
                                        $"No DirectoryVersion matched the supplied BLAKE3 hash prefix '{parameters.Blake3Hash}' in repository scope."
                                )
                        | UniqueMatch directoryVersion ->
                            let graceReturnValue = GraceReturnValue.Create directoryVersion correlationId |> addGraceIds context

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
                | :? QueryUnavailableException as ex ->
                    return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create ex.Message correlationId) context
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
                        match RequiredInputs.parseId parameters.DirectoryVersionId DirectoryVersionError.InvalidDirectoryVersionId with
                        | Error error -> Error error |> returnValueTask
                        | Ok directoryVersionId ->
                            Repository.repositoryIdExists
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                $"{parameters.RepositoryId}"
                                parameters.CorrelationId
                                DirectoryVersionError.RepositoryDoesNotExist

                            DirectoryVersion.zipRootExists directoryVersionId repositoryId parameters.CorrelationId DirectoryVersionError.DirectoryDoesNotExist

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

                /// The Repository the route guard checked.
                let repositoryResource (_: HttpContext) =
                    Task.FromResult(Grace.Types.Authorization.Resource.Repository(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId))

                let! parameters = context |> parse<GetZipFileParameters>

                /// A Save can stop being visible while the ZIP is built. Return the same missing answer as validation.
                let respond (context: HttpContext) (graceReturnValue: GraceReturnValue<Uri>) =
                    task {
                        do! enterRequestTestGate context "X-Grace-Test-Direct-Zip-Gate-Port" "direct-zip-ready"

                        let issue (context: HttpContext) =
                            task {
                                let! visible =
                                    zipRootIsObservable
                                        context
                                        (PrincipalMapper.getPrincipals context.User)
                                        (PrincipalMapper.getEffectiveClaims context.User)
                                        graceIds.OwnerId
                                        graceIds.OrganizationId
                                        repositoryId
                                        (Guid.Parse parameters.DirectoryVersionId)

                                if visible then
                                    return! context |> result200Ok graceReturnValue
                                else
                                    let error =
                                        directoryVersionQueryValidationError
                                            (getCorrelationId context)
                                            (Some DirectoryVersionError.DirectoryDoesNotExist)
                                            Seq.empty

                                    error.Properties.Add("Path", context.Request.Path.Value)
                                    return! context |> result400BadRequest error
                            }

                        return! AuthorizationMiddleware.requiresWholeRootRead repositoryResource issue context
                    }

                context.Items[nameof GetZipFileParameters] <- parameters
                return! processQueryResponding context parameters validations 1 query (fun _ -> Seq.empty) (fun _ _ result -> Ok result) respond
            }

    /// Combines the per-entry create results of one SaveDirectoryVersions request into the route's answer.
    ///
    /// Results arrive child first. Omit a parent's error only when size rejections explain every missing child.
    /// The caller can retry missing IDs outside this request. Keep those IDs even alongside a size rejection.
    let combineSaveDirectoryVersionsResults
        (correlationId: CorrelationId)
        (requestDirectoryVersionIds: DirectoryVersionId seq)
        (results: (DirectoryVersion option * GraceResult<string>) seq)
        : GraceResult<string>
        =
        let results = results |> Seq.toArray

        let hasError =
            results
            |> Array.exists (fun (_, result) ->
                match result with
                | Ok _ -> false
                | Error _ -> true)

        if not hasError then
            Ok(GraceReturnValue.Create "Uploaded new directory versions." correlationId)
        else
            let requestIds = HashSet<DirectoryVersionId>(requestDirectoryVersionIds)
            let blockedBySize = HashSet<DirectoryVersionId>()
            let missingIds = List<DirectoryVersionId>()
            let sb = stringBuilderPool.Get()

            try
                for attempted, result in results do
                    match result with
                    | Ok _ -> ()
                    | Error error ->
                        let missing = MissingDirectoryVersions.get error

                        let dependent =
                            attempted.IsSome
                            && missing.Length > 0
                            && Array.forall blockedBySize.Contains missing

                        // A grandparent may report this parent as its missing child.
                        match attempted with
                        | Some version when dependent || Grace.Actors.DirectoryVersionWrite.isSizeError version error ->
                            blockedBySize.Add(version.DirectoryVersionId) |> ignore
                        | _ -> ()

                        if not dependent then
                            sb.Append($"{error.Error}; ") |> ignore

                            for missingId in missing do
                                if not (requestIds.Contains missingId) then
                                    missingIds.Add missingId

                GraceError.Create (sb.ToString()) correlationId
                |> MissingDirectoryVersions.addTo missingIds
                |> Error
            finally
                stringBuilderPool.Return(sb)

    /// Compare every field persisted by Created except the actor-owned validation flag.
    /// FileVersion equality includes both hashes, the content reference and its manifest.
    let private matchesSavedEntry (item: DirectoryVersion) (current: DirectoryVersionDto) =
        let saved = current.DirectoryVersion
        let requested = normalizeDirectoryVersionForSaveBoundary item

        current.DeletedAt.IsNone
        && saved.Class = requested.Class
        && saved.DirectoryVersionId = requested.DirectoryVersionId
        && saved.OwnerId = requested.OwnerId
        && saved.OrganizationId = requested.OrganizationId
        && saved.RepositoryId = requested.RepositoryId
        && saved.RelativePath = requested.RelativePath
        && saved.Sha256Hash = requested.Sha256Hash
        && saved.Blake3Hash = requested.Blake3Hash
        && saved.Size = requested.Size
        && saved.CreatedAt = requested.CreatedAt
        && System.Linq.Enumerable.SequenceEqual(saved.Directories, requested.Directories)
        && System.Linq.Enumerable.SequenceEqual(saved.Files, requested.Files)

    /// Apply the batch route's existence check, validation and create to one entry.
    let internal saveEntry
        (correlationId: CorrelationId)
        (directoryVersion: DirectoryVersion)
        (exists: unit -> Task<bool>)
        (create: unit -> Task<GraceResult<string>>)
        (read: unit -> Task<DirectoryVersionDto>)
        (results: ConcurrentQueue<DirectoryVersion option * GraceResult<string>>)
        =
        task {
            let! exists = exists ()

            if not exists then
                if String.IsNullOrWhiteSpace $"{directoryVersion.Blake3Hash}" then
                    results.Enqueue(
                        None,
                        Error(
                            GraceError.Create
                                $"DirectoryVersion '{directoryVersion.RelativePath}' must include DirectoryVersion.Blake3Hash before Save."
                                correlationId
                        )
                    )
                else
                    let! createResult = create ()

                    // A competing save may have won between Exists and Create. Treat a confirmed
                    // match like an existing ID. Keep the original refusal for every other outcome.
                    match createResult with
                    | Error error when error.Error = DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryAlreadyExists ->
                        let! winner = read ()

                        if not (matchesSavedEntry directoryVersion winner) then
                            results.Enqueue(Some directoryVersion, createResult)
                    | _ -> results.Enqueue(Some directoryVersion, createResult)
        }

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
                        let results = ConcurrentQueue<DirectoryVersion option * GraceResult<string>>()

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

                                    yield! directoryVersion.Files |> Seq.map (fun file -> string file.RelativePath)
                                })

                        let! libraryPath = Services.tryFindLibraryPath graceIds.RepositoryId correlationId candidatePaths

                        match libraryPath with
                        | Some path ->
                            results.Enqueue(
                                None,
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
                                    let actor = DirectoryVersion.CreateActorProxy directoryVersion.DirectoryVersionId repositoryId correlationId
                                    let exists () = actor.Exists parameters.CorrelationId
                                    let read () = actor.Get parameters.CorrelationId
                                    let create () = actor.Handle (DirectoryVersionCommand.Create(directoryVersion, repositoryDto)) (createMetadata context)
                                    do! saveEntry correlationId directoryVersion exists create read results
                                with ex ->
                                    let exceptionResponse = Utilities.ExceptionResponse.Create ex

                                    logToConsole
                                        $"****Error in SaveDirectoryVersions: directoryVersion.Directories.Count: {directoryVersion.Directories.Count}; directoryVersion.Files.Count: {directoryVersion.Files.Count}."

                                    logToConsole $"{exceptionResponse}"

                                    // The entry wasn't confirmed saved, so the save must fail and the caller retry it.
                                    results.Enqueue(
                                        None,
                                        Error(
                                            GraceError.Create
                                                $"DirectoryVersion '{directoryVersion.RelativePath}' ({directoryVersion.DirectoryVersionId}) wasn't saved; retry the save."
                                                correlationId
                                        )
                                    )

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
        { Scope: UsageScope; DeclaredLogicalBytes: int64; DistinctContentCount: int64; EnumerationStartedAt: Instant; EnumerationFinishedAt: Instant }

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
            [ parameters.OwnerName; parameters.OrganizationName; parameters.RepositoryName ]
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

                        let! repository = (repositoryActor.Get correlationId).WaitAsync(context.RequestAborted)

                        if
                            repository.RepositoryId <> scope.RepositoryId
                            || repository.UpdatedAt.IsNone
                            || repository.OwnerId <> scope.OwnerId
                            || repository.OrganizationId <> scope.OrganizationId
                        then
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
