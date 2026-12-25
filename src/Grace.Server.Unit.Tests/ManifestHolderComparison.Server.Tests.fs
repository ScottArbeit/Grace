namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.ManifestHolderComparison
open Grace.Server.Security
open Grace.Server.Tests
open Grace.Shared
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.ManifestContributionAccounting
open Grace.Types.RepositoryContentCounter
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open Orleans.Storage
open System
open System.Collections.Generic
open System.IO
open System.Security.Claims
open System.Text.Json
open System.Threading
open System.Threading.Tasks

// Issue #1367: the ways this comparison could mislead an operator, listed before the code was written.
//
//  1. It reports a mismatch for a Save, Library add or removal that is still running.
//  2. It reports a mismatch after the counter's Revision changed, or spends relationship reads on it.
//  3. It rechecks a suspect right away, more than once, or after the whole run instead of at the end of its page.
//  4. It rechecks manifests whose first read already agreed.
//  5. It counts only the first page of a manifest's relationships.
//  6. It treats an unchanged Revision as an unchanged counter. Completing a tracked add or a removal clears its marker
//     without changing the Revision.
//  7. It treats an unknown Library subtotal as zero.
//  8. It treats a failed, canceled or skipped read as "no relationships" or as agreement.
//  9. It loses the results of earlier pages, or of the same page, when a later read fails.
// 10. It reads without a limit, or keeps reading after a failure.
// 11. It writes, or reads through a path that writes.
//
// The production reads add these, listed before they were connected.
//
// 12. A caller the diagnosis route would refuse causes a read.
// 13. A recheck reads another Repository's counter for the same manifest.
// 14. A recheck repeats the saved page's counter instead of asking the counter grain, or changes the grain.
// 15. A canceled request keeps waiting for a slow counter grain, or loses the pages it finished.
// 16. A failed or canceled counter read is retried, isn't counted, or becomes a mismatch.

/// Holds one Repository's records in memory. `OnRead` runs before every read, so a test can change a record or fail
/// the read at an exact point.
type ComparisonRecords(repositoryId: RepositoryId, counterPages: RepositoryContentCounterDto array array) =
    let counters = Dictionary<ManifestAddress, RepositoryContentCounterDto>()
    let relationships = Dictionary<ManifestAddress, DirectoryVersionId list>()

    do
        for counter in Array.concat counterPages do
            counters[counter.ManifestAddress] <- counter

    /// Every read in order.
    member val Reads = ResizeArray<string>()
    member val OnRead: string -> unit = ignore with get, set
    member val LibraryPending = false with get, set
    member _.Counters = counters
    member _.Relationships = relationships

    /// Records one read before it is answered.
    member this.Record read =
        this.Reads.Add read
        this.OnRead read

    /// Answers the comparison's reads from the current records.
    member this.Dependencies =
        {
            ReadCounterPage =
                fun _ continuationToken _ ->
                    task {
                        let page =
                            continuationToken
                            |> Option.map int
                            |> Option.defaultValue 0

                        this.Record $"counters {page + 1}"

                        return
                            {
                                Counters =
                                    counterPages[page]
                                    |> Array.map (fun counter -> counters[counter.ManifestAddress])
                                ContinuationToken = if page + 1 < counterPages.Length then Some $"{page + 1}" else None
                            }
                    }
            RereadCounter =
                fun counter _ ->
                    task {
                        this.Record $"reread {counter.ManifestAddress}"
                        return counters[counter.ManifestAddress]
                    }
            ReadRelationshipPage =
                fun counter bound continuationToken _ ->
                    task {
                        let start =
                            continuationToken
                            |> Option.map int
                            |> Option.defaultValue 0

                        this.Record $"relationships {counter.ManifestAddress}"
                        let holders = relationships[counter.ManifestAddress]
                        let next = start + ExactRelationshipReadBound.value bound

                        return
                            {
                                Relationships =
                                    holders
                                    |> List.skip start
                                    |> List.truncate (next - start)
                                    |> List.map (fun directoryVersionId ->
                                        ExactRelationship.DirectoryVersionManifest
                                            {
                                                RepositoryId = repositoryId
                                                StoragePoolId = counter.StoragePoolId
                                                ManifestAddress = counter.ManifestAddress
                                                DirectoryVersionId = directoryVersionId
                                            })
                                    |> List.toArray
                                ContinuationToken = if next < holders.Length then Some $"{next}" else None
                            }
                    }
            ReadLibraryControl =
                fun _ ->
                    task {
                        this.Record "control"

                        return
                            {
                                SchemaVersion = 1
                                Catalog = LibraryCatalogDto.CreateInitial(repositoryId, Instant.FromUnixTimeSeconds 1L, "test")
                                CommittedCursor = 0L
                                Pending =
                                    if this.LibraryPending then
                                        Some(
                                            CatalogChange(Guid.NewGuid(), "", Guid.NewGuid(), Guid.NewGuid(), true, "", Instant.FromUnixTimeSeconds 1L, "test")
                                        )
                                    else
                                        None
                                ItemRecordCount = 0
                                SlotRecordCount = 0
                            }
                    }
        }

/// Checks the page-by-page comparison of stored holder counts with DirectoryVersion relationships and Library holders.
[<Parallelizable(ParallelScope.All)>]
type ManifestHolderComparisonServerTests() =

    let repositoryId = Guid.Parse("13670000-0000-4000-8000-000000000001")

    /// Builds the read bound or fails the test.
    let readBound maximum =
        match ExactRelationshipReadBound.create maximum with
        | Ok bound -> bound
        | Error error -> invalidOp error

    let limits = { CountersPerPage = 10; RelationshipsPerPage = readBound 100; MaximumReads = 1000 }

    /// One completed counter change for a pending marker.
    let change operation = { OperationId = "change"; Operation = operation; PreviousCount = 1L; CurrentCount = 2L; Revision = 7L }

    /// One active counter at Revision 7 with the given stored total and known Library subtotal.
    let counter address count libraryHolders =
        { RepositoryContentCounterDto.Default with
            RepositoryId = repositoryId
            StoragePoolId = "pool"
            ManifestAddress = address
            Count = count
            Revision = 7L
            LogicalSize = 100L
            LibraryHolderCount = Some libraryHolders
        }

    /// Creates records from pages of (address, stored count, Library holders, relationship count).
    let records pages =
        let records =
            ComparisonRecords(
                repositoryId,
                pages
                |> Array.map (Array.map (fun (address, count, libraryHolders, _) -> counter address count libraryHolders))
            )

        for (address, _, _, relationshipCount) in Array.concat pages do
            records.Relationships[ address ] <- List.init relationshipCount (fun _ -> Guid.NewGuid())

        records

    let run (records: ComparisonRecords) = compareWith records.Dependencies limits CancellationToken.None

    /// Names each result by address and outcome case, page by page.
    let outcomes report =
        report.Pages
        |> List.map (
            Array.map (fun result ->
                let name =
                    match result.Outcome with
                    | ComparisonOutcome.Matches -> "matches"
                    | ComparisonOutcome.RepeatableMismatch -> "mismatch"
                    | ComparisonOutcome.Uncertain _ -> "uncertain"
                    | ComparisonOutcome.Pending _ -> "pending"
                    | ComparisonOutcome.Incomplete _ -> "incomplete"

                $"{result.Counter.ManifestAddress} {name}")
            >> Array.toList
        )

    /// Two pages holding matching manifests, repeatable mismatches in both directions, and Library holders.
    let twoPages () =
        records [| [|
                       "A", 3L, 0L, 2
                       "B", 2L, 1L, 1
                       "C", 1L, 0L, 2
                   |]
                   [| "D", 4L, 4L, 0; "E", 5L, 2L, 2 |] |]

    [<Test>]
    member _.EachPageRechecksItsSuspectsOnceAfterReadingTheWholePage() =
        task {
            let records = twoPages ()
            let! report = run records

            Assert.That(
                outcomes report,
                Is.EqualTo<string list list>(
                    [
                        [
                            "A mismatch"
                            "B matches"
                            "C mismatch"
                        ]
                        [ "D matches"; "E mismatch" ]
                    ]
                )
            )

            Assert.That(
                records.Reads,
                Is.EqualTo<string list>(
                    [
                        "counters 1"
                        "relationships A"
                        "relationships B"
                        "relationships C"
                        "reread A"
                        "relationships A"
                        "control"
                        "reread C"
                        "relationships C"
                        "counters 2"
                        "relationships D"
                        "relationships E"
                        "reread E"
                        "relationships E"
                        "control"
                    ]
                )
            )

            Assert.That(report.Stopped, Is.EqualTo(None))
            Assert.That(report.Reads, Is.EqualTo({ CounterPages = 2; CounterRereads = 3; RelationshipPages = 8; LibraryControls = 2 }))
        }

    [<Test>]
    member _.AChangedRevisionIsUncertainAndSkipsTheRelationshipReread() =
        task {
            let records = records [| [| "A", 3L, 0L, 2 |] |]

            records.OnRead <-
                fun read ->
                    if read = "reread A" then
                        records.Counters[ "A" ] <- { records.Counters["A"] with Count = 4L; Revision = 8L }

            let! report = run records
            Assert.That(outcomes report, Is.EqualTo<string list list>([ [ "A uncertain" ] ]))
            Assert.That(report.Pages.Head[0].Counter.Revision, Is.EqualTo 8L)
            Assert.That(report.Pages.Head[0].Relationships, Is.EqualTo(None), "The first read's relationships don't belong to the newer Revision.")

            Assert.That(
                records.Reads,
                Is.EqualTo<string list>(
                    [
                        "counters 1"
                        "relationships A"
                        "reread A"
                    ]
                )
            )
        }

    /// A Save raises the counter before it writes its relationship. The relationship can land between the two reads
    /// without another Revision change.
    [<TestCase(1, ExpectedResult = "A matches")>]
    [<TestCase(2, ExpectedResult = "A uncertain")>]
    member _.ARelationshipThatLandsBeforeTheRecheckIsNotAMismatch(landed: int) =
        task {
            let records = records [| [| "A", 3L, 0L, 2 |] |]

            records.OnRead <-
                fun read ->
                    if read = "reread A" then
                        records.Relationships[ "A" ] <-
                            records.Relationships["A"]
                            @ List.init landed (fun _ -> Guid.NewGuid())

            let! report = run records
            return outcomes report |> List.head |> List.head
        }

    /// The same number of relationships with different members is a change, not a repeated result.
    [<Test>]
    member _.AReplacedRelationshipIsUncertain() =
        task {
            let records = records [| [| "A", 3L, 0L, 2 |] |]

            records.OnRead <-
                fun read ->
                    if read = "reread A" then
                        records.Relationships[ "A" ] <- [ Guid.NewGuid(); Guid.NewGuid() ]

            let! report = run records
            Assert.That(outcomes report, Is.EqualTo<string list list>([ [ "A uncertain" ] ]))
        }

    /// A pending marker makes a manifest a suspect even when its numbers agree, and stays pending when the recheck
    /// still finds it. A marker cleared under the same Revision is a change when the numbers still disagree.
    [<TestCase("tracked add", 2, false, ExpectedResult = "A pending")>]
    [<TestCase("tracked add", 3, false, ExpectedResult = "A pending")>]
    [<TestCase("tracked add", 2, true, ExpectedResult = "A uncertain")>]
    [<TestCase("tracked add", 3, true, ExpectedResult = "A matches")>]
    [<TestCase("removal", 4, false, ExpectedResult = "A pending")>]
    [<TestCase("removal", 4, true, ExpectedResult = "A uncertain")>]
    [<TestCase("Library control", 2, false, ExpectedResult = "A pending")>]
    member _.PendingWorkIsNotAMismatch(marker: string, relationshipCount: int, clearedBeforeRecheck: bool) =
        task {
            let records = records [| [| "A", 3L, 0L, relationshipCount |] |]
            let settled = records.Counters["A"]

            match marker with
            | "tracked add" -> records.Counters[ "A" ] <- { settled with PendingTrackedAdd = Some(change RepositoryContentCounterChangeOperation.Added) }
            | "removal" ->
                records.Counters[ "A" ] <-
                    { settled with
                        PendingRemovals =
                            [
                                change RepositoryContentCounterChangeOperation.Removed
                            ]
                    }
            | _ -> records.LibraryPending <- true

            records.OnRead <-
                fun read ->
                    if clearedBeforeRecheck && read = "reread A" then
                        records.Counters[ "A" ] <- settled

            let! report = run records
            return outcomes report |> List.head |> List.head
        }

    /// Pending storage meter changes only mean the SQL meter is behind. The meter releases them without changing any
    /// holder.
    [<Test>]
    member _.AStorageMeterReleaseBetweenReadsDoesNotHideAMismatch() =
        task {
            let records = records [| [| "A", 3L, 0L, 2 |] |]
            let settled = records.Counters["A"]

            records.Counters[ "A" ] <-
                RepositoryContentCounterDto.WithPendingMeterChanges
                    [
                        { Revision = 1L; LogicalBytesDelta = 100L; RecordedAt = Instant.FromUnixTimeSeconds 1L }
                    ]
                    settled

            records.OnRead <- fun read -> if read = "reread A" then records.Counters[ "A" ] <- settled
            let! report = run records
            Assert.That(outcomes report, Is.EqualTo<string list list>([ [ "A mismatch" ] ]))
        }

    /// Nothing backfills an unknown Library subtotal, so neither relationship reads nor a recheck can settle it.
    [<Test>]
    member _.AnUnknownLibrarySubtotalIsIncompleteWithoutFurtherReads() =
        task {
            let records = records [| [| "A", 3L, 0L, 3; "B", 1L, 0L, 1 |] |]

            records.Counters[ "A" ] <- { records.Counters["A"] with LibraryHolderCount = None }
            let! report = run records
            Assert.That(outcomes report, Is.EqualTo<string list list>([ [ "A incomplete"; "B matches" ] ]))
            Assert.That(records.Reads, Is.EqualTo<string list>([ "counters 1"; "relationships B" ]))
        }

    [<Test>]
    member _.EveryRelationshipPageCountsInBothReads() =
        task {
            let records = records [| [| "A", 5L, 0L, 5; "B", 6L, 0L, 5 |] |]

            let! report = compareWith records.Dependencies { limits with RelationshipsPerPage = readBound 2 } CancellationToken.None
            Assert.That(outcomes report, Is.EqualTo<string list list>([ [ "A matches"; "B mismatch" ] ]))
            Assert.That(report.Pages.Head[1].Relationships, Is.EqualTo(Some 5))
            Assert.That(report.Reads.RelationshipPages, Is.EqualTo 9)
        }

    /// Fails the read at one position. Everything decided before it stays, nothing is decided from it, and no read
    /// follows it.
    [<TestCase(10, "counters 2", "A mismatch,B matches,C mismatch")>]
    [<TestCase(11, "relationships D", "A mismatch,B matches,C mismatch|D incomplete,E incomplete")>]
    [<TestCase(12, "relationships E", "A mismatch,B matches,C mismatch|D matches,E incomplete")>]
    [<TestCase(13, "reread E", "A mismatch,B matches,C mismatch|D matches,E incomplete")>]
    [<TestCase(14, "relationships E", "A mismatch,B matches,C mismatch|D matches,E incomplete")>]
    [<TestCase(15, "control", "A mismatch,B matches,C mismatch|D matches,E incomplete")>]
    [<TestCase(5, "reread A", "A incomplete,B matches,C incomplete")>]
    [<TestCase(1, "counters 1", "")>]
    member _.AFailedReadKeepsEarlierOutputAndEndsTheRun(position: int, expectedRead: string, expected: string) =
        task {
            for failure in
                [
                    TimeoutException "private detail" :> exn
                    OperationCanceledException()
                ] do
                let records = twoPages ()
                records.OnRead <- fun _ -> if records.Reads.Count = position then raise failure
                let! report = run records

                let actual =
                    outcomes report
                    |> List.map (String.concat ",")
                    |> String.concat "|"

                Assert.That(actual, Is.EqualTo expected)
                Assert.That(records.Reads.Count, Is.EqualTo position)
                Assert.That(records.Reads[position - 1], Is.EqualTo expectedRead)
                Assert.That(report.Stopped.Value, Does.Contain(failure.GetType().Name))
                Assert.That(report.Stopped.Value, Does.Not.Contain "private detail")
        }

    /// Tries every read limit below the full cost. Each manifest gets either its full-run outcome or "incomplete".
    [<Test>]
    member _.EveryReadLimitStopsOnTimeWithoutAWrongOutcome() =
        task {
            let! full = run (twoPages ())
            let complete = outcomes full |> List.concat |> set
            let fullCost = full.Reads.Total
            Assert.That(fullCost, Is.EqualTo 15)

            for maximumReads in 1 .. fullCost - 1 do
                let records = twoPages ()
                let! report = compareWith records.Dependencies { limits with MaximumReads = maximumReads } CancellationToken.None

                let wrong =
                    outcomes report
                    |> List.concat
                    |> List.filter (fun outcome ->
                        not (outcome.EndsWith "incomplete")
                        && not (complete.Contains outcome))

                Assert.That(wrong, Is.Empty, $"limit {maximumReads}")
                Assert.That(records.Reads.Count, Is.EqualTo maximumReads)
                Assert.That(report.Reads.Total, Is.EqualTo maximumReads)
                Assert.That(report.Stopped.IsSome, $"limit {maximumReads}")

            let! exact = compareWith (twoPages ()).Dependencies { limits with MaximumReads = fullCost } CancellationToken.None
            Assert.That(exact.Stopped, Is.EqualTo(None))
        }

    [<Test>]
    member _.CancellationBetweenReadsKeepsTheFirstPage() =
        task {
            use source = new CancellationTokenSource()
            let records = twoPages ()
            records.OnRead <- fun read -> if read = "counters 2" then source.Cancel()
            let! report = compareWith records.Dependencies limits source.Token

            Assert.That(
                outcomes report |> List.head,
                Is.EqualTo<string list>(
                    [
                        "A mismatch"
                        "B matches"
                        "C mismatch"
                    ]
                )
            )

            Assert.That(outcomes report |> List.last, Is.EqualTo<string list>([ "D incomplete"; "E incomplete" ]))
            Assert.That(records.Reads.Count, Is.EqualTo 10)
        }

    /// Cosmos reads a page size of -1 as "no limit", so a limit that isn't positive is refused before any read.
    [<TestCase(-1, 10)>]
    [<TestCase(0, 10)>]
    [<TestCase(10, 0)>]
    member _.LimitsMustBePositive(countersPerPage: int, maximumReads: int) =
        let records = twoPages ()
        let invalid = { limits with CountersPerPage = countersPerPage; MaximumReads = maximumReads }

        Assert.ThrowsAsync<ArgumentException>(Func<Task>(fun () -> compareWith records.Dependencies invalid CancellationToken.None))
        |> ignore

        Assert.That(records.Reads, Is.Empty)

    /// Runs the Cosmos queries and the Library control read through stand-ins that throw on any write, and counts the
    /// reads the stand-ins received.
    [<Test>]
    member _.CosmosReadsAreBoundedReadOnlyAndCounted() =
        task {
            /// Passes a counter through its stored JSON, optionally without the newer Library field.
            let stored known (counter: RepositoryContentCounterDto) =
                let document = JsonSerializer.SerializeToNode(RepositoryContentCounterState counter, Constants.JsonSerializerOptions)

                if not known then
                    document.AsObject().Remove("LibraryHolderCount")
                    |> ignore

                box (document.Deserialize<RepositoryContentCounterState>(Constants.JsonSerializerOptions))

            /// Builds one stored relationship row.
            let row address =
                match
                    ExactRelationshipKey.create
                        (
                            ExactRelationship.DirectoryVersionManifest
                                { RepositoryId = repositoryId; StoragePoolId = "pool"; ManifestAddress = address; DirectoryVersionId = Guid.NewGuid() }
                        )
                    with
                | Ok key ->
                    let document = Grace.Server.ManifestContributionAccounting.ExactRelationshipDocument()
                    document.id <- key.ItemId
                    document.PartitionKey <- key.PartitionKey
                    box document
                | Error error -> invalidOp error

            /// Reads the partition key a query was limited to.
            let partition (query: QueryDefinition) =
                query.GetQueryParameters()
                |> Seq.find (fun struct (name, _) -> name = "@partitionKey" || name = "@scope")
                |> fun struct (_, value) -> string value

            let relationshipRows = [| row "A"; row "A" |]

            let relationshipPartition =
                (relationshipRows[0] :?> Grace.Server.ManifestContributionAccounting.ExactRelationshipDocument)
                    .PartitionKey

            let mutable counterQueries = 0
            let mutable relationshipQueries = 0

            let container =
                RecordingCosmosContainer (fun query ->
                    if query.QueryText.Contains "c.State" then
                        counterQueries <- counterQueries + 1

                        if counterQueries = 1 then
                            [
                                Ok [| stored true (counter "A" 3L 0L) |]
                                Ok [||]
                            ]
                        else
                            [
                                Ok [| stored false (counter "B" 1L 0L) |]
                            ]
                    else
                        relationshipQueries <- relationshipQueries + 1

                        // Each pass over A reads two pages: the first has more after it, the second does not.
                        if relationshipQueries % 2 = 1 then
                            [
                                Ok [| relationshipRows[0] |]
                                Ok [||]
                            ]
                        else
                            [ Ok [| relationshipRows[1] |] ])

            let storage = LibraryMemoryTestStorage()

            storage.Store(
                LibraryRecords.controlType,
                LibraryRecords.controlKey repositoryId,
                {
                    SchemaVersion = 1
                    Catalog = LibraryCatalogDto.CreateInitial(repositoryId, Instant.FromUnixTimeSeconds 1L, "test")
                    CommittedCursor = 0L
                    Pending = None
                    ItemRecordCount = 0
                    SlotRecordCount = 0
                }
            )

            use services =
                ServiceCollection()
                    .AddKeyedSingleton<IGrainStorage>(LibraryRecords.ControlStorageName, storage)
                    .BuildServiceProvider()

            let mutable rereads = 0

            let getCounter storagePoolId manifestAddress =
                rereads <- rereads + 1
                Assert.That((storagePoolId, manifestAddress), Is.EqualTo(("pool", "A")))
                Task.FromResult(counter "A" 3L 0L)

            let dependencies = cosmosDependencies container services getCounter repositoryId
            let! report = compareWith dependencies { limits with CountersPerPage = 7; RelationshipsPerPage = readBound 9 } CancellationToken.None

            Assert.That(outcomes report, Is.EqualTo<string list list>([ [ "A mismatch" ]; [ "B incomplete" ] ]))

            Assert.That(report.Reads, Is.EqualTo({ CounterPages = 2; CounterRereads = 1; RelationshipPages = 4; LibraryControls = 1 }))
            Assert.That(container.PagesRead, Is.EqualTo 6)
            Assert.That(rereads, Is.EqualTo 1)
            Assert.That(storage.ReadCount LibraryRecords.controlType, Is.EqualTo 1)
            Assert.That(storage.WriteCount, Is.EqualTo 0)

            Assert.That(
                container.PageRequests |> Seq.toList,
                Is.EqualTo<(string * Nullable<int>) list>(
                    [
                        null, Nullable 7
                        null, Nullable 9
                        "more", Nullable 9
                        null, Nullable 9
                        "more", Nullable 9
                        "more", Nullable 7
                    ]
                )
            )

            Assert.That(
                container.Received
                |> Seq.map partition
                |> Seq.distinct,
                Is.EqualTo<string list>(
                    [
                        repositoryId.ToString("N")
                        relationshipPartition
                    ]
                )
            )
        }

/// One Repository's stored counters, relationships and Library control, served to the production reads. Counters load
/// through the real counter grain. A Cosmos write, an unexpected grain and any counter call except `Get` throw.
type ProductionComparisonRecords(repositoryId: RepositoryId, counterPages: ManifestAddress list list) =
    let pool = StoragePoolId "pool"
    let counters = Dictionary<string, StoredGrainDocument<RepositoryContentCounterState>>(StringComparer.Ordinal)
    let grains = Dictionary<string, IRepositoryContentCounterActor>(StringComparer.Ordinal)
    let holders = Dictionary<string, DirectoryVersionId list>(StringComparer.Ordinal)
    let libraryStorage = LibraryMemoryTestStorage()
    let recentResultWrites = ref 0
    let key repositoryId address = RepositoryContentCounter.primaryKey repositoryId pool address

    /// Names one manifest's relationship partition.
    let partition address =
        match ExactRelationshipKey.createPartitionKey (ExactRelationshipPartition.Manifest(repositoryId, pool, address)) with
        | Ok partition -> partition
        | Error error -> invalidOp error

    let recentResults =
        { new IRepositoryCounterRecentResult with
            member _.TryGetAsync(_, _, _, _, _) = Task.FromResult None

            member _.TrySetAsync(_, _, _, _, _) =
                recentResultWrites.Value <- recentResultWrites.Value + 1
                Task.FromResult false
        }

    /// Lets the simulated Saves tell the storage meter about a change. The comparison can't reach this factory.
    let changeFactory =
        ActorTestHarness.grainFactory (fun grainInterface _ ->
            if grainInterface = typeof<IRepositoryStorageMeterActor> then
                box (ActorTestHarness.acceptingStorageMeter ())
            else
                failwith $"A counter change requested {grainInterface.Name}.")

    do
        libraryStorage.Store(
            LibraryRecords.controlType,
            LibraryRecords.controlKey repositoryId,
            {
                SchemaVersion = 1
                Catalog = LibraryCatalogDto.CreateInitial(repositoryId, Instant.FromUnixTimeSeconds 1L, "test")
                CommittedCursor = 0L
                Pending = None
                ItemRecordCount = 0
                SlotRecordCount = 0
            }
        )

    /// Every Cosmos page and counter call, in order.
    member val Reads = List<string>()
    /// Runs before each relationship page is answered.
    member val OnRelationships: ManifestAddress -> unit = ignore with get, set

    /// Answers a counter `Get`, given the manifest and the real grain's answer.
    member val OnGet: ManifestAddress -> (unit -> Task<RepositoryContentCounterDto>) -> Task<RepositoryContentCounterDto> =
        (fun _ answer -> answer ()) with get, set

    /// Stores a counter that `saves` Saves left behind, with its storage meter change still pending.
    member _.StoreCounter(owner: RepositoryId, address: ManifestAddress, saves: int) =
        let save (counter: RepositoryContentCounterDto) number =
            let command = RepositoryContentCounterCommand.AddReference(RepositoryContentCounterOperationId $"save-{number}", owner, pool, address, 100L)

            match RepositoryContentCounter.decideCommand [] counter command (EventMetadata.New "setup" "unit-test") with
            | Ok decision -> decision.Counter
            | Error error -> failwith error.Error

        let document = ActorTestHarness.counterDocument ()

        document.Document <-
            List.fold save RepositoryContentCounterDto.Default [ 1..saves ]
            |> RepositoryContentCounterState
            |> ActorTestHarness.toCosmosGrainDocument
            |> box
            |> Some

        counters[key owner address] <- document

    /// Replaces the DirectoryVersions that hold one manifest.
    member _.StoreHolders(address, count) = holders[partition address] <- List.init count (fun _ -> Guid.NewGuid())

    /// The counter as it is stored now.
    member _.StoredCounter(address: ManifestAddress) =
        ActorTestHarness
            .fromCosmosGrainDocument<RepositoryContentCounterState>(
                unbox<string> counters[key repositoryId address].Document.Value
            )
            .Counter

    /// The one activation of this Repository's counter grain for a manifest, which a Save or the Library changes.
    member _.Grain(address: ManifestAddress) =
        let key = key repositoryId address

        match grains.TryGetValue key with
        | true, grain -> grain
        | _ ->
            let grain = ActorTestHarness.activateCounter counters[key] recentResults key changeFactory
            grains[key] <- grain
            grain

    /// Every write that reached a counter document, the Library or the recent results.
    member _.Writes =
        (counters.Values
         |> Seq.sumBy (fun document -> document.Writes))
        + libraryStorage.WriteCount
        + recentResultWrites.Value

    /// How many times the Library control was read.
    member _.LibraryControlReads = libraryStorage.ReadCount LibraryRecords.controlType

    /// Resolves only this Repository's counter grains and exposes only their `Get`.
    member private this.GrainFactory =
        ActorTestHarness.grainFactory (fun grainInterface grainKey ->
            if grainInterface
               <> typeof<IRepositoryContentCounterActor> then
                failwith $"The comparison requested {grainInterface.Name}."

            let address =
                Seq.concat counterPages
                |> Seq.tryFind (fun address -> key repositoryId address = string grainKey)
                |> Option.defaultWith (fun () -> failwith $"The comparison requested the counter {grainKey}.")

            ActorTestHarness.dispatchProxy<IRepositoryContentCounterActor> (fun methodInfo arguments ->
                this.Reads.Add $"{methodInfo.Name} {address}"

                if methodInfo.Name <> "Get" then
                    failwith $"The comparison called {methodInfo.Name}."

                box (this.OnGet address (fun () -> this.Grain(address).Get(string arguments[0]))))
            |> box)

    /// Serves counter pages from the stored documents and relationship pages from the current holders. The continuation
    /// token is the position of the next page. A canceled read answers as the Cosmos SDK does.
    member private this.Container =
        { new RecordingCosmosContainer(fun _ -> []) with
            override _.GetItemQueryIterator<'T>(query: QueryDefinition, continuationToken: string, options: QueryRequestOptions) : FeedIterator<'T> =
                let parameter name =
                    query.GetQueryParameters()
                    |> Seq.pick (fun struct (parameterName, value) -> if parameterName = name then Some(string value) else None)

                let start = if isNull continuationToken then 0 else int continuationToken

                let read () : obj array * string =
                    if query.QueryText.Contains "c.State" then
                        this.Reads.Add $"counters {start + 1}"

                        if
                            parameter "@partitionKey"
                            <> repositoryId.ToString("N")
                        then
                            failwith "The comparison read another Repository's counters."

                        let rows =
                            counterPages[start]
                            |> List.map (
                                this.StoredCounter
                                >> RepositoryContentCounterState
                                >> box
                            )
                            |> List.toArray

                        rows, (if start + 1 < counterPages.Length then string (start + 1) else null)
                    else
                        let scope = parameter "@scope"

                        let address =
                            Seq.concat counterPages
                            |> Seq.find (fun address -> partition address = scope)

                        this.Reads.Add $"relationships {address}"
                        this.OnRelationships address
                        let next = start + options.MaxItemCount.Value

                        let rows =
                            holders[scope]
                            |> List.skip start
                            |> List.truncate options.MaxItemCount.Value
                            |> List.map (fun holder ->
                                let relationship =
                                    ExactRelationship.DirectoryVersionManifest
                                        { RepositoryId = repositoryId; StoragePoolId = pool; ManifestAddress = address; DirectoryVersionId = holder }

                                match ExactRelationshipKey.create relationship with
                                | Ok key ->
                                    let document = Grace.Server.ManifestContributionAccounting.ExactRelationshipDocument()
                                    document.id <- key.ItemId
                                    document.PartitionKey <- key.PartitionKey
                                    box document
                                | Error error -> invalidOp error)
                            |> List.toArray

                        rows, (if next < holders[scope].Length then string next else null)

                { new FeedIterator<'T>() with
                    override _.HasMoreResults = true

                    override _.ReadNextAsync(cancellationToken: CancellationToken) =
                        let rows, next = read ()

                        if cancellationToken.IsCancellationRequested then
                            Task.FromCanceled<FeedResponse<'T>> cancellationToken
                        else
                            Task.FromResult(new RecordingCosmosFeedResponse<'T>(rows |> Array.map unbox<'T>, next) :> FeedResponse<'T>)
                }
        }

    /// Runs `body` with a request over these records. `grant` is the caller's role and its scope; without one the caller
    /// isn't signed in. Call it only from a grain test, because it replaces the server's process-wide grains and container.
    member this.WithRequest (grant: (string * Scope) option) (requestAborted: CancellationToken) (body: HttpContext -> Task) =
        task {
            let principal = { PrincipalType = PrincipalType.User; PrincipalId = "operator" }

            let assignmentsAt scope =
                match grant with
                | Some (roleId, grantedScope) when grantedScope = scope ->
                    [
                        {
                            Principal = principal
                            Scope = scope
                            RoleId = roleId
                            Source = "test"
                            SourceDetail = None
                            CreatedAt = Instant.FromUnixTimeSeconds 1L
                        }
                    ]
                | _ -> []

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IRepositoryCounterRecentResult>(recentResults)
                    .AddSingleton<IGracePermissionEvaluator>(
                        GracePermissionEvaluator((fun (scope, _) -> Task.FromResult(assignmentsAt scope)), (fun _ -> Task.FromResult []))
                    )
                    .AddKeyedSingleton<IGrainStorage>(LibraryRecords.ControlStorageName, libraryStorage)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.RequestAborted <- requestAborted
            context.Response.Body <- new MemoryStream()
            context.Items[ Constants.CorrelationId ] <- "manifest-holder-comparison"

            if grant.IsSome then
                context.User <-
                    ClaimsPrincipal(
                        ClaimsIdentity(
                            [
                                Claim(PrincipalMapper.GraceUserIdClaim, principal.PrincipalId)
                            ],
                            "test"
                        )
                    )

            let factory = this.GrainFactory

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let previousFactory = ApplicationContext.grainFactory
                        let previousContainer = ApplicationContext.cosmosContainer
                        let previousLoggerFactory = ApplicationContext.loggerFactory
                        ApplicationContext.grainFactory <- factory
                        ApplicationContext.cosmosContainer <- this.Container
                        ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                        try
                            do! body context
                        finally
                            ApplicationContext.grainFactory <- previousFactory
                            ApplicationContext.cosmosContainer <- previousContainer
                            ApplicationContext.loggerFactory <- previousLoggerFactory
                    }
                    :> Task)
        }

/// Runs the comparison as a request would, through the production Cosmos queries, Library control read, diagnosis
/// counter proxy and real counter grain.
type ManifestHolderComparisonProductionTests() =

    let repositoryId = Guid.Parse("13670000-0000-4000-8000-000000000002")
    let otherRepositoryId = Guid.Parse("13670000-0000-4000-8000-000000000003")

    let limits =
        match ExactRelationshipReadBound.create 2 with
        | Ok bound -> { CountersPerPage = 10; RelationshipsPerPage = bound; MaximumReads = 1000 }
        | Error error -> invalidOp error

    /// Stores pages of (address, saves, relationships).
    let store pages =
        let records =
            ProductionComparisonRecords(
                repositoryId,
                pages
                |> List.map (List.map (fun (address, _, _) -> address))
            )

        for address, saves, relationships in List.concat pages do
            records.StoreCounter(repositoryId, address, saves)
            records.StoreHolders(address, relationships)

        records

    /// Compares the Repository for one request and returns the report.
    let compare (records: ProductionComparisonRecords) requestAborted =
        task {
            let mutable report = None

            do!
                records.WithRequest None requestAborted (fun context ->
                    task {
                        let! result = compareRepository context limits repositoryId
                        report <- Some result
                    })

            return report.Value
        }

    /// Names each result by address and outcome case, page by page.
    let outcomes report =
        report.Pages
        |> List.map (fun page ->
            page
            |> Array.map (fun result ->
                let name =
                    match result.Outcome with
                    | ComparisonOutcome.Matches -> "matches"
                    | ComparisonOutcome.RepeatableMismatch -> "mismatch"
                    | ComparisonOutcome.Uncertain _ -> "uncertain"
                    | ComparisonOutcome.Pending _ -> "pending"
                    | ComparisonOutcome.Incomplete _ -> "incomplete"

                $"{result.Counter.ManifestAddress} {name}")
            |> String.concat ",")
        |> String.concat "|"

    /// Requires that the report counted exactly the reads that reached storage and the counter grain.
    let assertCounted (records: ProductionComparisonRecords) report =
        Assert.That(report.Reads.Total, Is.EqualTo(records.Reads.Count + records.LibraryControlReads))

    /// Puts the comparison behind the permission check the diagnosis route uses. Only a SystemAdmin may cause a read. A
    /// second Repository holds the same manifest with other numbers, and only the requested one may be read. The
    /// counters still have the storage meter change that a usage read would apply.
    [<TestCase("SystemAdmin", 200)>]
    [<TestCase("SystemOperator", 403)>]
    [<TestCase("RepositoryAdmin", 403)>]
    [<TestCase("", 401)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OnlyASystemAdminCausesReadsAndTheyStayInTheRepository(role: string, expectedStatus: int) =
        task {
            let records = store [ [ "A", 3, 2; "B", 2, 2 ] ]
            records.StoreCounter(otherRepositoryId, "A", 2)
            let stored = records.StoredCounter "A"
            Assert.That(stored.PendingMeterChanges, Is.Not.Empty)

            let grant =
                match role with
                | "" -> None
                | "RepositoryAdmin" -> Some(role, Scope.Repository(Guid.NewGuid(), Guid.NewGuid(), repositoryId))
                | _ -> Some(role, Scope.System)

            let mutable report = None
            let mutable status = 0

            do!
                records.WithRequest grant CancellationToken.None (fun context ->
                    task {
                        let guard = AuthorizationMiddleware.requiresPermission Operation.SystemAdmin (fun _ -> Task.FromResult Resource.System)

                        let! _ =
                            guard
                                (fun context ->
                                    task {
                                        let! result = compareRepository context limits repositoryId
                                        report <- Some result
                                        return Some context
                                    })
                                context

                        status <- context.Response.StatusCode
                    })

            Assert.That(status, Is.EqualTo expectedStatus)

            if expectedStatus = 200 then
                Assert.That(outcomes report.Value, Is.EqualTo "A mismatch,B matches")
                Assert.That(report.Value.Pages.Head[0].Counter, Is.EqualTo stored)

                Assert.That(
                    records.Reads,
                    Is.EqualTo<string list>(
                        [
                            "counters 1"
                            "relationships A"
                            "relationships B"
                            "Get A"
                            "relationships A"
                        ]
                    )
                )

                assertCounted records report.Value
            else
                Assert.That(report, Is.EqualTo None)
                Assert.That(records.Reads, Is.Empty)
                Assert.That(records.LibraryControlReads, Is.Zero)

            Assert.That(records.Writes, Is.Zero)
            Assert.That(records.StoredCounter "A", Is.EqualTo stored, "The pending meter change must still be stored.")
        }

    /// Something changes after the first read and before the counter grain answers. Every case except another Save keeps
    /// the Revision. The result must carry the grain's current counter.
    [<TestCase("nothing", 2, ExpectedResult = "A mismatch")>]
    [<TestCase("a holder replaced", 2, ExpectedResult = "A uncertain")>]
    [<TestCase("a holder landed", 2, ExpectedResult = "A matches")>]
    [<TestCase("a meter release", 2, ExpectedResult = "A mismatch")>]
    [<TestCase("a tracked add completed", 2, ExpectedResult = "A uncertain")>]
    [<TestCase("a tracked add completed", 3, ExpectedResult = "A matches")>]
    [<TestCase("a tracked add running", 3, ExpectedResult = "A pending")>]
    [<TestCase("another Save", 2, ExpectedResult = "A uncertain")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARecheckUsesTheCounterGrainsCurrentState(change: string, relationships: int) =
        task {
            let records = store [ [ "A", 3, relationships ] ]
            let metadata = EventMetadata.New "change" "unit-test"
            let libraryAdd = RepositoryContentCounterOperationId "library-add"

            /// Requires that the grain accepted a change.
            let accepted (result: GraceResult<RepositoryContentCounterDecision>) =
                match result with
                | Ok _ -> ()
                | Error error -> failwith error.Error

            if change.StartsWith "a tracked add" then
                do!
                    records.WithRequest None CancellationToken.None (fun _ ->
                        task {
                            let! result = records.Grain("A").AddTrackedReference libraryAdd repositoryId "pool" "A" 100L metadata

                            accepted result
                        })

            let first = records.StoredCounter "A"
            let mutable writesAfterChange = records.Writes

            records.OnGet <-
                fun address answer ->
                    task {
                        let grain = records.Grain address

                        match change with
                        | "a holder replaced" -> records.StoreHolders("A", 2)
                        | "a holder landed" -> records.StoreHolders("A", 3)
                        | "a meter release" ->
                            do!
                                grain.ReleaseMeterChanges
                                    (first.PendingMeterChanges
                                     |> List.map (fun change -> change.Revision))
                                    "change"
                        | "a tracked add completed" ->
                            let! result = grain.CompleteTrackedReference libraryAdd metadata
                            accepted result
                        | "another Save" ->
                            let command =
                                RepositoryContentCounterCommand.AddReference(
                                    RepositoryContentCounterOperationId "another-save",
                                    repositoryId,
                                    "pool",
                                    "A",
                                    100L
                                )

                            match! grain.Handle command metadata with
                            | Ok _ -> ()
                            | Error error -> failwith error.Error
                        | _ -> ()

                        writesAfterChange <- records.Writes
                        return! answer ()
                    }

            let! report = compare records CancellationToken.None
            let result = report.Pages.Head[0]
            let current = records.StoredCounter "A"
            Assert.That(result.Counter, Is.EqualTo current)
            Assert.That(report.Stopped, Is.EqualTo None)
            Assert.That(report.Reads.CounterRereads, Is.EqualTo 1)
            assertCounted records report

            if change = "another Save" then
                Assert.That(current.Revision, Is.EqualTo(first.Revision + 1L))
                Assert.That(Seq.last records.Reads, Is.EqualTo "Get A", "A newer Revision needs no relationship reread.")
                Assert.That(result.Relationships, Is.EqualTo None)
            else
                Assert.That(current.Revision, Is.EqualTo first.Revision)
                Assert.That(Seq.last records.Reads, Is.EqualTo "relationships A")

            // The recent result of another Save is written in the background, so only the other cases have a fixed count.
            if change <> "another Save" then
                Assert.That(records.Writes, Is.EqualTo writesAfterChange, "The comparison must not write.")

            return outcomes report
        }

    /// The second page's first recheck is interrupted. The first page and the second page's agreement stay, both open
    /// suspects are incomplete, the interrupted read counts once, and nothing is read after it. A counter grain that
    /// never answers can't hold a canceled request. A fresh request then settles everything.
    [<TestCase("the counter read fails")>]
    [<TestCase("the counter never answers and the caller cancels")>]
    [<TestCase("the caller cancels during the relationship reread")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnInterruptedRecheckKeepsFinishedResultsAndEndsTheRun(interruption: string) =
        task {
            let records =
                store [ [ "A", 3, 2; "B", 1, 1 ]
                        [ "C", 3, 2; "D", 3, 2; "E", 1, 1 ] ]

            use caller = new CancellationTokenSource()
            let neverAnswers = TaskCompletionSource<RepositoryContentCounterDto>()

            records.OnGet <-
                fun address answer ->
                    match address, interruption with
                    | "C", "the counter read fails" -> Task.FromException<_>(TimeoutException "private detail")
                    | "C", "the counter never answers and the caller cancels" ->
                        caller.CancelAfter(TimeSpan.FromMilliseconds 50.0)
                        neverAnswers.Task
                    | _ -> answer ()

            records.OnRelationships <-
                fun address ->
                    if address = "C"
                       && interruption = "the caller cancels during the relationship reread"
                       && records.Reads.Contains "Get C" then
                        caller.Cancel()

            let comparing = compare records caller.Token

            // Releasing the counter read afterward keeps a comparison that ignored the cancellation from holding the grain tests.
            let! finished = Task.WhenAny(comparing, Task.Delay(TimeSpan.FromSeconds 10.0))
            neverAnswers.TrySetCanceled() |> ignore
            Assert.That(finished, Is.SameAs comparing, "A canceled comparison must not wait for the counter grain.")
            let! report = comparing

            Assert.That(outcomes report, Is.EqualTo "A mismatch,B matches|C incomplete,D incomplete,E matches")

            let expectedReads =
                [
                    "counters 1"
                    "relationships A"
                    "relationships B"
                    "Get A"
                    "relationships A"
                    "counters 2"
                    "relationships C"
                    "relationships D"
                    "relationships E"
                    "Get C"
                ]
                @ (if interruption.Contains "relationship" then [ "relationships C" ] else [])

            Assert.That(records.Reads, Is.EqualTo<string list> expectedReads)
            assertCounted records report
            Assert.That(report.Reads.CounterRereads, Is.EqualTo 2)
            let interrupted = report.Pages |> List.last |> Array.head
            Assert.That(interrupted.Relationships, Is.EqualTo None)

            Assert.That(
                report.Stopped.Value,
                Does.Contain(
                    if interruption.Contains "fails" then
                        "TimeoutException"
                    else
                        "TaskCanceledException"
                )
            )

            Assert.That(report.Stopped.Value, Does.Not.Contain "private detail")
            Assert.That(records.Writes, Is.Zero)

            records.OnGet <- fun _ answer -> answer ()
            records.OnRelationships <- ignore
            let! fresh = compare records CancellationToken.None
            Assert.That(outcomes fresh, Is.EqualTo "A mismatch,B matches|C mismatch,D mismatch,E matches")
            Assert.That(fresh.Stopped, Is.EqualTo None)
        }

    /// A request that is already canceled reads nothing.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ACanceledRequestReadsNothing() =
        task {
            let records = store [ [ "A", 3, 2 ] ]
            let! report = compare records (CancellationToken true)
            Assert.That(report.Pages, Is.Empty)
            Assert.That(report.Stopped, Is.EqualTo(Some "The comparison was canceled."))
            Assert.That(records.Reads, Is.Empty)
            Assert.That(report.Reads.Total, Is.Zero)
        }
