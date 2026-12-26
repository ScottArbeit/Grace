namespace Grace.Server

open Giraffe
open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Server.ApplicationContext
open Grace.Server.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.ManifestContributionAccounting
open Grace.Types.RepositoryContentCounter
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Compares each manifest counter in one Repository, including one whose count is zero, with the DirectoryVersion
/// relationships and Library holders that should add up to it. It reads one page of counters at a time and rechecks that
/// page's suspects once, after the rest of the page, because an immediate second read could catch the same unfinished
/// Save. It only reads. It starts from counters, so it can't find a manifest that has relationships but no counter.
module ManifestHolderComparison =

    /// Limits the reads of one run. Page sizes limit the rows of each read, so together they limit every row read.
    type ComparisonLimits = { CountersPerPage: int; RelationshipsPerPage: ExactRelationshipReadBound; MaximumReads: int }

    /// One page of counters and the token for the next page.
    type CounterPage = { Counters: RepositoryContentCounterDto array; ContinuationToken: string option }

    /// The reads one Repository's comparison needs. It has no way to write.
    type ComparisonDependencies =
        {
            ReadCounterPage: int -> string option -> CancellationToken -> Task<CounterPage>
            RereadCounter: RepositoryContentCounterDto -> CancellationToken -> Task<RepositoryContentCounterDto>
            ReadRelationshipPage: RepositoryContentCounterDto -> ExactRelationshipReadBound -> string option -> CancellationToken -> Task<ExactRelationshipPage>
            ReadLibraryControl: CancellationToken -> Task<LibraryControlDocument>
        }

    /// Counts logical reads by kind, including a read that failed. It doesn't measure request units or time.
    type ReadCounts =
        {
            CounterPages: int
            CounterRereads: int
            RelationshipPages: int
            LibraryControls: int
        }

        /// Every logical read of the run.
        member this.Total =
            this.CounterPages
            + this.CounterRereads
            + this.RelationshipPages
            + this.LibraryControls

    /// What the evidence for one manifest supports.
    type ComparisonOutcome =
        | Matches
        /// Two complete reads found the same difference. A Save that stayed unfinished through both looks the same.
        | RepeatableMismatch
        /// Something changed between the two reads.
        | Uncertain of reason: string
        /// A saved marker shows that a change is still running.
        | Pending of reason: string
        /// A needed value is unknown or a needed read didn't finish.
        | Incomplete of reason: string

    /// One manifest's outcome with the latest evidence read for it. `Relationships` is empty unless every relationship
    /// page was read for that counter Revision.
    type ManifestComparison = { Counter: RepositoryContentCounterDto; Relationships: int option; Outcome: ComparisonOutcome }

    /// The results of each page, and why the run ended early if it did. Results found before that point are kept.
    type ComparisonReport = { Pages: ManifestComparison array list; Stopped: string option; Reads: ReadCounts }

    /// Runs every read of one comparison, counts it, and allows no further read after a failure, a cancellation, or the
    /// read limit. Later reads then get the same reason, so an unread record is never taken for an absent one.
    type private BoundedReader(maximumReads: int, cancellationToken: CancellationToken) =
        let mutable stopped: string option = None
        let mutable counts = { CounterPages = 0; CounterRereads = 0; RelationshipPages = 0; LibraryControls = 0 }

        member _.Stopped = stopped
        member _.Counts = counts

        /// Performs one read, or returns the reason it couldn't. The reason names the exception type only, because an
        /// exception message can carry private values.
        member _.Read<'T>(name: string, count: ReadCounts -> ReadCounts, read: unit -> Task<'T>) : Task<Result<'T, string>> =
            task {
                if stopped.IsNone then
                    if cancellationToken.IsCancellationRequested then
                        stopped <- Some "The comparison was canceled."
                    elif counts.Total >= maximumReads then
                        stopped <- Some $"The comparison reached its limit of {maximumReads} reads."

                match stopped with
                | Some reason -> return Error reason
                | None ->
                    counts <- count counts

                    try
                        let! value = read ()
                        return Ok value
                    with
                    | ex ->
                        let reason = $"Reading the {name} failed: {ex.GetType().Name}."
                        stopped <- Some reason
                        return Error reason
            }

    /// Reports whether the counter carries a marker for a holder change that hasn't finished.
    let private hasPendingHolderChange (counter: RepositoryContentCounterDto) =
        counter.PendingTrackedAdd.IsSome
        || not counter.PendingRemovals.IsEmpty

    /// Removes the storage meter's markers, which say only that the SQL meter is behind and never affect holders.
    let private withoutMeterChanges counter = RepositoryContentCounterDto.WithPendingMeterChanges [] counter

    /// Compares one Repository's counters page by page with their relationships and Library holders. A failed
    /// read ends the run and keeps every result found before it. The reads aren't one snapshot, so a repeated mismatch
    /// calls for a closer look and isn't permission to repair anything.
    let internal compareWith (dependencies: ComparisonDependencies) (limits: ComparisonLimits) (cancellationToken: CancellationToken) =
        if limits.CountersPerPage <= 0
           || limits.MaximumReads <= 0 then
            invalidArg (nameof limits) "Comparison limits must be greater than zero."

        let reader = BoundedReader(limits.MaximumReads, cancellationToken)

        /// Reads every relationship page of one manifest, or returns why the set is incomplete.
        let readRelationships counter =
            task {
                let relationships = HashSet<ExactRelationship>()
                let mutable continuationToken = None
                let mutable result = None

                while result.IsNone do
                    match!
                        reader.Read
                            (
                                "relationships",
                                (fun counts -> { counts with RelationshipPages = counts.RelationshipPages + 1 }),
                                fun () -> dependencies.ReadRelationshipPage counter limits.RelationshipsPerPage continuationToken cancellationToken
                            )
                        with
                    | Error reason -> result <- Some(Error reason)
                    | Ok page ->
                        relationships.UnionWith page.Relationships
                        continuationToken <- page.ContinuationToken
                        if continuationToken.IsNone then result <- Some(Ok relationships)

                return result.Value
            }

        /// Reads one manifest's relationships and returns its result, plus the first evidence when it needs a recheck.
        let firstRead (counter: RepositoryContentCounterDto) =
            task {
                match counter.LibraryHolderCount with
                | None ->
                    let reason = "The counter doesn't know how many of its holders are Library content."
                    return { Counter = counter; Relationships = None; Outcome = ComparisonOutcome.Incomplete reason }, None
                | Some libraryHolders ->
                    match! readRelationships counter with
                    | Error reason -> return { Counter = counter; Relationships = None; Outcome = ComparisonOutcome.Incomplete reason }, None
                    | Ok relationships ->
                        let result = { Counter = counter; Relationships = Some relationships.Count; Outcome = ComparisonOutcome.Matches }

                        if
                            counter.Count = int64 relationships.Count + libraryHolders
                            && not (hasPendingHolderChange counter)
                        then
                            return result, None
                        else
                            return result, Some relationships
            }

        /// Rechecks one suspect. The counter comes first, because a changed Revision makes the relationship reread
        /// pointless. An unchanged Revision doesn't mean an unchanged counter: finishing a tracked add or a removal
        /// clears its marker without a new Revision, so the whole counter is compared.
        let recheck (readControl: unit -> Task<Result<LibraryControlDocument, string>>) (first: RepositoryContentCounterDto) firstRelationships =
            task {
                match!
                    reader.Read
                        (
                            "counter again",
                            (fun counts -> { counts with CounterRereads = counts.CounterRereads + 1 }),
                            fun () -> dependencies.RereadCounter first cancellationToken
                        )
                    with
                | Error reason -> return { Counter = first; Relationships = None; Outcome = ComparisonOutcome.Incomplete reason }
                | Ok counter when counter.Revision <> first.Revision ->
                    let reason = $"The counter's Revision changed from {first.Revision} to {counter.Revision} during the comparison."
                    return { Counter = counter; Relationships = None; Outcome = ComparisonOutcome.Uncertain reason }
                | Ok counter ->
                    match! readRelationships counter with
                    | Error reason -> return { Counter = counter; Relationships = None; Outcome = ComparisonOutcome.Incomplete reason }
                    | Ok relationships ->
                        let! control = readControl ()

                        let outcome =
                            match control, counter.LibraryHolderCount with
                            | Error reason, _ -> ComparisonOutcome.Incomplete reason
                            | Ok _, None -> ComparisonOutcome.Incomplete "The counter doesn't know how many of its holders are Library content."
                            | Ok _, Some _ when hasPendingHolderChange counter ->
                                ComparisonOutcome.Pending "The counter has a tracked add or a removal that hasn't finished."
                            | Ok control, Some _ when control.Pending.IsSome ->
                                ComparisonOutcome.Pending "The Repository has a Library change that hasn't finished."
                            | Ok _, Some libraryHolders when counter.Count = int64 relationships.Count + libraryHolders -> ComparisonOutcome.Matches
                            | Ok _, Some _ when
                                withoutMeterChanges counter = withoutMeterChanges first
                                && relationships.SetEquals firstRelationships
                                ->
                                ComparisonOutcome.RepeatableMismatch
                            | Ok _, Some _ -> ComparisonOutcome.Uncertain "The counter's markers or its relationships changed during the comparison."

                        return { Counter = counter; Relationships = Some relationships.Count; Outcome = outcome }
            }

        /// Compares every manifest on one page, then rechecks that page's suspects.
        let comparePage (counters: RepositoryContentCounterDto array) =
            task {
                let results = Array.zeroCreate counters.Length
                let suspects = List<int * HashSet<ExactRelationship>>()

                for index in 0 .. counters.Length - 1 do
                    let! result, suspect = firstRead counters[index]
                    results[index] <- result

                    suspect
                    |> Option.iter (fun relationships -> suspects.Add(index, relationships))

                let mutable pageControl = None

                /// Reads the Repository's Library control at most once for this page's suspects.
                let readControl () =
                    task {
                        match pageControl with
                        | Some control -> return control
                        | None ->
                            let! control =
                                reader.Read(
                                    "Library control",
                                    (fun counts -> { counts with LibraryControls = counts.LibraryControls + 1 }),
                                    fun () -> dependencies.ReadLibraryControl cancellationToken
                                )

                            pageControl <- Some control
                            return control
                    }

                for index, relationships in suspects do
                    let! result = recheck readControl counters[index] relationships
                    results[index] <- result

                return results
            }

        task {
            let pages = List<ManifestComparison array>()
            let mutable continuationToken = None
            let mutable finished = false

            while not finished do
                match!
                    reader.Read
                        (
                            "counter page",
                            (fun counts -> { counts with CounterPages = counts.CounterPages + 1 }),
                            fun () -> dependencies.ReadCounterPage limits.CountersPerPage continuationToken cancellationToken
                        )
                    with
                | Error _ -> finished <- true
                | Ok page ->
                    let! results = comparePage page.Counters
                    pages.Add results
                    continuationToken <- page.ContinuationToken

                    finished <- continuationToken.IsNone || reader.Stopped.IsSome

            return { Pages = List.ofSeq pages; Stopped = reader.Stopped; Reads = reader.Counts }
        }

    /// Reads one page of the Repository's counters straight from their partition. It keeps counters whose count is zero,
    /// because a manifest whose count is wrongly zero can still have holders. It doesn't go through the usage meter, whose
    /// read applies pending changes.
    let private readCounterPage (container: Container) (repositoryId: RepositoryId) countersPerPage continuationToken (cancellationToken: CancellationToken) =
        task {
            let query =
                QueryDefinition("SELECT VALUE c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey")
                    .WithParameter("@grainType", Constants.StateName.RepositoryContentCounter)
                    .WithParameter("@partitionKey", RepositoryStorageMeter.primaryKey repositoryId)

            use iterator =
                container.GetItemQueryIterator<RepositoryContentCounterState>(
                    query,
                    continuationToken |> Option.toObj,
                    QueryRequestOptions(MaxItemCount = Nullable countersPerPage)
                )

            if not iterator.HasMoreResults then
                return { Counters = Array.empty; ContinuationToken = None }
            else
                let! page = iterator.ReadNextAsync cancellationToken

                return
                    {
                        Counters =
                            page
                            |> Seq.map (fun state -> state.Counter)
                            |> Seq.toArray
                        ContinuationToken =
                            if String.IsNullOrWhiteSpace page.ContinuationToken then
                                None
                            else
                                Some page.ContinuationToken
                    }
        }

    /// Reads the saved records behind one Repository's comparison. `getCounter` supplies the current counter for a
    /// recheck, which is the counter actor's `Get` in production.
    let internal cosmosDependencies
        (container: Container)
        (services: IServiceProvider)
        (getCounter: StoragePoolId -> ManifestAddress -> Task<RepositoryContentCounterDto>)
        (repositoryId: RepositoryId)
        =
        let store = ManifestContributionAccounting.CosmosExactRelationshipStore(container) :> IExactRelationshipStore

        {
            ReadCounterPage = readCounterPage container repositoryId
            RereadCounter =
                fun counter cancellationToken ->
                    (getCounter counter.StoragePoolId counter.ManifestAddress)
                        .WaitAsync(cancellationToken)
            ReadRelationshipPage =
                fun counter bound continuationToken cancellationToken ->
                    store.EnumerateAsync(
                        ExactRelationshipPartition.Manifest(repositoryId, counter.StoragePoolId, counter.ManifestAddress),
                        bound,
                        continuationToken,
                        cancellationToken
                    )
            ReadLibraryControl = LibraryQueries.readDiagnosticControl services repositoryId
        }

    /// The production reads for one Repository. A recheck asks the counter grain through the diagnosis route's own `Get`,
    /// under this Repository's key, so it sees the grain's current state and can't reach another Repository's counter.
    let internal productionDependencies (context: HttpContext) (repositoryId: RepositoryId) =
        let diagnosis = ManifestContributionDiagnosis.productionDependencies context
        let correlationId = getCorrelationId context

        cosmosDependencies
            cosmosContainer
            context.RequestServices
            (fun storagePoolId manifestAddress ->
                diagnosis.GetCounter { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress } correlationId)
            repositoryId

    /// Compares one Repository for the current request and stops when the caller cancels it. This doesn't check the
    /// caller's permission. The report names manifests and holder counts, so call it only behind the SystemAdmin guard
    /// that protects the diagnosis route.
    let internal compareRepository (context: HttpContext) (limits: ComparisonLimits) (repositoryId: RepositoryId) =
        compareWith (productionDependencies context repositoryId) limits context.RequestAborted

    /// Carries the internal operator request without adding a public Grace contract. Every limit is the operator's choice.
    /// `MaximumReads` limits the reads that `ReadCounts` counts. It excludes the permission check and the deleted-Repository
    /// check, which asks the Repository actor once when this server has no cached answer.
    [<AllowNullLiteral>]
    type CompareManifestContributionParameters() =
        member val RepositoryId = String.Empty with get, set
        member val CountersPerPage = 0 with get, set
        member val RelationshipsPerPage = 0 with get, set
        member val MaximumReads = 0 with get, set

    /// What a whole run tells the operator. The PowerShell command turns it into an exit code.
    type ComparisonRunOutcome =
        /// Every counter was compared and matches. It says nothing about relationships without a counter.
        /// A run that found no counters also gives this, and the command calls that run inconclusive.
        | AllMatch
        /// The run finished, and at least one manifest doesn't match or couldn't be settled.
        | NeedsFollowUp
        /// The run ended before it compared every counter. `Stopped` says why.
        | StoppedEarly

    /// The kind of one manifest's `ComparisonOutcome`. The report carries its reason separately.
    [<RequireQualifiedAccess>]
    type ManifestOutcome =
        | Matches
        | RepeatableMismatch
        | Uncertain
        | Pending
        | Incomplete

    /// One manifest's result. `StoragePoolId` and `ManifestAddress` select it for the diagnosis command. A null
    /// `LibraryHolders` or `Relationships` is unknown, not zero.
    type ManifestResult =
        {
            StoragePoolId: string
            ManifestAddress: string
            LogicalSize: int64
            Revision: int64
            StoredCount: int64
            LibraryHolders: int64 option
            Relationships: int option
            Outcome: ManifestOutcome
            Reason: string option
        }

    /// The report the PowerShell command saves. The command checks every field against the others before it replaces an
    /// earlier report, so change its checks with this type or `compareWith`. The reads happen between the two times and aren't one snapshot.
    type ManifestHolderComparisonReport =
        {
            SchemaVersion: string
            RepositoryId: string
            StartedAt: string
            FinishedAt: string
            CountersPerPage: int
            RelationshipsPerPage: int
            MaximumReads: int
            Outcome: ComparisonRunOutcome
            Stopped: string option
            Reads: ReadCounts
            Manifests: ManifestResult array
        }

    /// Checks the Repository and every limit before anything is read.
    let private validateParameters (parameters: CompareManifestContributionParameters) =
        if isNull parameters then
            Error "A comparison request body is required."
        else
            match Guid.TryParse parameters.RepositoryId, ExactRelationshipReadBound.create parameters.RelationshipsPerPage with
            | (false, _), _ -> Error "RepositoryId must be a non-empty GUID."
            | (true, repositoryId), _ when repositoryId = Guid.Empty -> Error "RepositoryId must be a non-empty GUID."
            | _ when
                parameters.CountersPerPage < 1
                || parameters.CountersPerPage > ExactRelationshipReadBound.Maximum
                ->
                Error $"CountersPerPage must be from 1 to {ExactRelationshipReadBound.Maximum}."
            | _, Error _ -> Error $"RelationshipsPerPage must be from 1 to {ExactRelationshipReadBound.Maximum}."
            | _ when parameters.MaximumReads < 1 -> Error "MaximumReads must be greater than zero."
            | (_, repositoryId), Ok bound ->
                Ok(
                    (repositoryId: RepositoryId),
                    { CountersPerPage = parameters.CountersPerPage; RelationshipsPerPage = bound; MaximumReads = parameters.MaximumReads }
                )

    /// Turns one manifest's comparison into the operator's result.
    let private manifestResult (comparison: ManifestComparison) =
        let outcome, reason =
            match comparison.Outcome with
            | ComparisonOutcome.Matches -> ManifestOutcome.Matches, None
            | ComparisonOutcome.RepeatableMismatch -> ManifestOutcome.RepeatableMismatch, None
            | ComparisonOutcome.Uncertain reason -> ManifestOutcome.Uncertain, Some reason
            | ComparisonOutcome.Pending reason -> ManifestOutcome.Pending, Some reason
            | ComparisonOutcome.Incomplete reason -> ManifestOutcome.Incomplete, Some reason

        {
            StoragePoolId = comparison.Counter.StoragePoolId
            ManifestAddress = comparison.Counter.ManifestAddress
            LogicalSize = comparison.Counter.LogicalSize
            Revision = comparison.Counter.Revision
            StoredCount = comparison.Counter.Count
            LibraryHolders = comparison.Counter.LibraryHolderCount
            Relationships = comparison.Relationships
            Outcome = outcome
            Reason = reason
        }

    /// Validates one request, refuses a deleted Repository, runs `compare`, and answers with its results. A run that ended
    /// early keeps the results it finished. A Repository that doesn't exist isn't reported as deleted and has no counters,
    /// so it answers the same as one without counters. Tests pass in-memory reads and fixed times.
    let internal handleWith
        (now: unit -> NodaTime.Instant)
        (repositoryIsDeleted: HttpContext -> RepositoryId -> Task<bool>)
        (compare: HttpContext -> ComparisonLimits -> RepositoryId -> Task<ComparisonReport>)
        : HttpHandler
        =
        fun next context ->
            task {
                try
                    let! parameters = context.BindJsonAsync<CompareManifestContributionParameters>()

                    match validateParameters parameters with
                    | Error error -> return! RequestErrors.BAD_REQUEST error next context
                    | Ok (repositoryId, limits) ->
                        match! repositoryIsDeleted context repositoryId with
                        | true ->
                            return!
                                context
                                |> result400BadRequest (
                                    GraceError.Create (RepositoryError.getErrorMessage RepositoryError.RepositoryIsDeleted) (getCorrelationId context)
                                )
                        | false ->

                            let startedAt = now ()
                            let! comparison = compare context limits repositoryId

                            let manifests =
                                comparison.Pages
                                |> Array.concat
                                |> Array.map manifestResult

                            return!
                                context.WriteJsonAsync
                                    {
                                        SchemaVersion = "grace.manifest-holder-comparison.v1"
                                        RepositoryId = $"{repositoryId:D}"
                                        StartedAt = NodaTime.Text.InstantPattern.ExtendedIso.Format startedAt
                                        FinishedAt = NodaTime.Text.InstantPattern.ExtendedIso.Format(now ())
                                        CountersPerPage = parameters.CountersPerPage
                                        RelationshipsPerPage = parameters.RelationshipsPerPage
                                        MaximumReads = parameters.MaximumReads
                                        Outcome =
                                            if comparison.Stopped.IsSome then
                                                ComparisonRunOutcome.StoppedEarly
                                            elif manifests
                                                 |> Array.forall (fun manifest -> manifest.Outcome = ManifestOutcome.Matches) then
                                                ComparisonRunOutcome.AllMatch
                                            else
                                                ComparisonRunOutcome.NeedsFollowUp
                                        Stopped = comparison.Stopped
                                        Reads = comparison.Reads
                                        Manifests = manifests
                                    }
                with
                | :? JsonException -> return! RequestErrors.BAD_REQUEST "The comparison request body must be valid JSON." next context
            }

    /// Reports whether the Repository is deleted exactly as ValidateIds does: from this server's cached answer when it has
    /// one, otherwise from the Repository actor. The check moved here from ValidateIds and adds no read.
    let private isRepositoryDeleted (context: HttpContext) (repositoryId: RepositoryId) =
        task {
            match memoryCache.GetDeletedRepositoryIdEntry repositoryId with
            | Some value when value = Constants.MemoryCache.DoesNotExist -> return true
            | Some value when value = Constants.MemoryCache.Exists -> return false
            | _ ->
                let! deleted = Services.repositoryIsDeleted $"{repositoryId}" (getCorrelationId context)
                return deleted.IsSome
        }

    /// Handles the internal comparison route, which compares one Repository without writing Grace state. Register it only
    /// behind the SystemAdmin guard, because it doesn't check the caller's permission. Register no body type for it:
    /// ValidateIds would then look up the Repository before the guard runs. This makes that deleted-Repository check
    /// (#1220) itself.
    let Compare: HttpHandler = handleWith getCurrentInstant isRepositoryDeleted compareRepository
