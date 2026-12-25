namespace Grace.Server

open Grace.Actors
open Grace.Server.ApplicationContext
open Grace.Server.Services
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.ManifestContributionAccounting
open Grace.Types.RepositoryContentCounter
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Compares each active manifest counter in one Repository with the DirectoryVersion relationships and Library holders
/// that should add up to it. It reads one page of counters at a time and rechecks that page's suspects once, after the
/// rest of the page, because an immediate second read could catch the same unfinished Save. It only reads. It starts
/// from counters, so it can't find a manifest that has relationships but no active counter.
module ManifestHolderComparison =

    /// Limits the reads of one run. Page sizes limit the rows of each read, so together they limit every row read.
    type ComparisonLimits = { CountersPerPage: int; RelationshipsPerPage: ExactRelationshipReadBound; MaximumReads: int }

    /// One page of active counters and the token for the next page.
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

    /// Compares one Repository's active counters page by page with their relationships and Library holders. A failed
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

    /// Reads one page of the Repository's active counters straight from their partition. It doesn't go through the usage
    /// meter, whose read applies pending changes.
    let private readCounterPage (container: Container) (repositoryId: RepositoryId) countersPerPage continuationToken (cancellationToken: CancellationToken) =
        task {
            let query =
                QueryDefinition("SELECT VALUE c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey AND c.State[\"Count\"] > 0")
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
