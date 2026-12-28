namespace Grace.Server.Unit.Tests

open Giraffe
open Giraffe.EndpointRouting
open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.ManifestHolderComparison
open Grace.Server.Middleware
open Grace.Server.Security
open Grace.Server.Tests
open Grace.Shared
open Grace.Shared.Validation.Errors
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.ManifestContributionAccounting
open Grace.Types.RepositoryContentCounter
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NodaTime
open NUnit.Framework
open Orleans.Storage
open System
open System.Collections.Generic
open System.IO
open System.Reflection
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
//
// The operator route and `scripts/compare-manifest-contribution.ps1` add these, listed before they were written.
//
// 17. The route parses the body, or reads evidence, before it knows the caller is a SystemAdmin.
// 18. The route starts reading with a missing Repository or an unusable limit.
// 19. The route runs something other than the comparison, changes a limit, or compares another Repository.
// 20. The report shows an unknown Library subtotal or an unread relationship count as zero, or hides a real zero.
// 21. A run that ended early looks like a complete one, or its finished results never reach the operator.
// 22. The operator can't tell "everything matches" from "some manifests need a diagnosis" by the exit code.
// 23. A failed command replaces an earlier report, leaves a partial file, or prints nothing useful.
// 24. A disconnected caller's run keeps reading.
//
// An independent review added these.
//
// 25. ValidateIds, which runs before every route's permission guard, looks up the Repository for a caller who isn't a
//     SystemAdmin, or answers that caller differently for a deleted Repository.
// 26. A SystemAdmin's comparison of a deleted Repository reads evidence.
// 27. The fix for 25 changes what ValidateIds does for another route.
// 28. A response that is missing a field the command needs, or contradicts itself, replaces an earlier report.
// 29. The command's checks reject a report that the route really sends, so the operator loses the results.
// 30. `MaximumReads` counts the deleted-Repository lookup, so a run ends one read sooner than the operator asked.
//
// Decision 1367F1 added this.
//
// 31. A run that found no counters looks like a full match, so a mistyped Repository ID passes unnoticed.
//
// Decision 1367R1A added this.
//
// 32. A manifest whose stored count is zero is left out, so holders that it still has go unreported.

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

    /// One counter at Revision 7 with the given stored total and known Library subtotal.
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
    let outcomes (report: ComparisonReport) =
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

    /// An operator runs `scripts/compare-manifest-contribution.ps1` as its own process against a loopback server that
    /// answers with the route's own handler over in-memory reads. The operator must get the server's report unchanged and
    /// an exit code that separates a full match (0), manifests to diagnose or nothing to compare (2), a run that ended early
    /// (3) and a refused request (4). A run with nothing to compare must ask the operator to check the Repository ID. A
    /// refused request must leave the earlier report alone.
    [<TestCase("matching", 0)>]
    [<TestCase("no counters", 2)>]
    [<TestCase("mismatched", 2)>]
    [<TestCase("unknown subtotal", 2)>]
    [<TestCase("read limit", 3)>]
    [<TestCase("failed read", 3)>]
    [<TestCase("refused", 4)>]
    member _.OperatorScriptSavesTheServersReportAndExitsByItsOutcome(scenario: string, expectedExit: int) =
        task {
            let token = "comparison-operator-token"
            let earlierReport = "earlier report"
            let requests = List<string>()
            let compared = List<ComparisonLimits * RepositoryId>()
            let mutable sent = Array.empty<byte>
            let maximumReads = if scenario = "read limit" then 3 else 100

            let records =
                match scenario with
                | "mismatched" -> records [| [| "A", 2L, 0L, 0; "B", 2L, 1L, 1 |] |]
                | "no counters" -> records [| [||] |]
                | _ ->
                    records [| [| "A", 2L, 0L, 2 |]
                               [| "B", 2L, 1L, 1 |] |]

            match scenario with
            | "unknown subtotal" -> records.Counters[ "B" ] <- { records.Counters["B"] with LibraryHolderCount = None }
            | "failed read" -> records.OnRead <- fun read -> if read = "relationships B" then raise (TimeoutException "private detail")
            | _ -> ()

            let handler =
                handleWith
                    Utilities.getCurrentInstant
                    (fun _ _ -> Task.FromResult false)
                    (fun context limits requestedRepositoryId ->
                        compared.Add((limits, requestedRepositoryId))
                        compareWith records.Dependencies limits context.RequestAborted)

            let respond (context: HttpContext) : Task =
                task {
                    requests.Add $"{context.Request.Method} {context.Request.Path} {context.Request.Headers.Authorization}"

                    if scenario = "refused" then
                        context.Response.StatusCode <- 403
                    else
                        // Keep the exact bytes that the handler sends.
                        let network = context.Response.Body
                        use buffer = new MemoryStream()
                        context.Response.Body <- buffer
                        let! _ = handler (Some >> Task.FromResult) context
                        context.Response.Body <- network
                        sent <- buffer.ToArray()
                        do! network.WriteAsync(ReadOnlyMemory sent)
                }

            let builder = WebApplication.CreateSlimBuilder()
            builder.Logging.ClearProviders() |> ignore

            builder
                .Services
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
            |> ignore

            use app = builder.Build()
            app.Urls.Add "http://127.0.0.1:0"
            app.Run(RequestDelegate respond)
            do! app.StartAsync()

            let root = Path.Combine(Path.GetTempPath(), $"grace-comparison-script-{Guid.NewGuid():N}")
            Directory.CreateDirectory root |> ignore

            try
                let outputPath = Path.Combine(root, "report.json")
                File.WriteAllText(outputPath, earlierReport)
                let script = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "scripts", "compare-manifest-contribution.ps1"))

                let start =
                    Diagnostics.ProcessStartInfo(
                        "pwsh",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                start.Environment[ "GRACE_SERVER_URI" ] <- Seq.head app.Urls
                start.Environment[ "GRACE_TOKEN" ] <- token

                [
                    "-NoProfile"
                    "-NonInteractive"
                    "-File"
                    script
                    "-RepositoryId"
                    $"{repositoryId:D}"
                    "-CountersPerPage"
                    "7"
                    "-RelationshipsPerPage"
                    "50"
                    "-MaximumReads"
                    $"{maximumReads}"
                    "-OutputPath"
                    outputPath
                ]
                |> List.iter start.ArgumentList.Add

                use operator = Diagnostics.Process.Start start
                let output = operator.StandardOutput.ReadToEndAsync()
                let error = operator.StandardError.ReadToEndAsync()

                try
                    do!
                        operator
                            .WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds 60.0)
                finally
                    if not operator.HasExited then operator.Kill true

                let! output = output
                let! error = error
                Assert.That(operator.ExitCode, Is.EqualTo expectedExit, $"{output}{error}")
                Assert.That(requests, Is.EqualTo [ $"POST /admin/manifest-contribution/compare Bearer {token}" ])
                Assert.That(Directory.GetFiles root, Is.EqualTo [| outputPath |], "Only the report may remain.")

                if scenario = "refused" then
                    Assert.That(File.ReadAllText outputPath, Is.EqualTo earlierReport)
                    Assert.That(error, Does.Contain "403")
                    Assert.That(compared, Is.Empty)
                else
                    Assert.That(File.ReadAllBytes outputPath, Is.EqualTo sent)

                    Assert.That(
                        compared,
                        Is.EqualTo [ { CountersPerPage = 7; RelationshipsPerPage = readBound 50; MaximumReads = maximumReads }, repositoryId ]
                    )

                    use saved = JsonDocument.Parse(File.ReadAllText outputPath)
                    let report = saved.RootElement

                    /// Reads one manifest's field as JSON text, or "unknown" when the report has no value for it.
                    let field (name: string) (manifest: JsonElement) =
                        match manifest.TryGetProperty name with
                        | true, value when value.ValueKind <> JsonValueKind.Null -> value.ToString()
                        | _ -> "unknown"

                    let manifests =
                        report.GetProperty("Manifests").EnumerateArray()
                        |> Seq.map (fun manifest ->
                            [
                                "ManifestAddress"
                                "StoredCount"
                                "LibraryHolders"
                                "Relationships"
                                "Outcome"
                            ]
                            |> List.map (fun name -> field name manifest)
                            |> String.concat " ")
                        |> Seq.toList

                    let expected =
                        match scenario with
                        | "matching" -> [ "A 2 0 2 matches"; "B 2 1 1 matches" ]
                        | "no counters" -> []
                        | "mismatched" ->
                            [
                                "A 2 0 0 repeatableMismatch"
                                "B 2 1 1 matches"
                            ]
                        | "unknown subtotal" ->
                            [
                                "A 2 0 2 matches"
                                "B 2 unknown unknown incomplete"
                            ]
                        | _ ->
                            [
                                "A 2 0 2 matches"
                                "B 2 1 unknown incomplete"
                            ]

                    Assert.That(manifests, Is.EqualTo<string list> expected)

                    match scenario with
                    | "read limit" -> Assert.That(error, Does.Contain "limit of 3 reads")
                    | "failed read" ->
                        Assert.That(error, Does.Contain "TimeoutException")
                        Assert.That($"{output}{error}{File.ReadAllText outputPath}", Does.Not.Contain "private detail")
                    | "mismatched"
                    | "unknown subtotal" -> Assert.That(output, Does.Contain "diagnose-manifest-contribution.ps1")
                    | "no counters" ->
                        Assert.That(report.GetProperty("Outcome").GetString(), Is.EqualTo "allMatch")
                        Assert.That(output, Does.Contain "inconclusive. Check the Repository ID")
                        Assert.That(output, Does.Not.Contain "diagnose-manifest-contribution.ps1")
                    | _ -> Assert.That(error, Is.Empty)
            finally
                Directory.Delete(root, true)

            do! app.StopAsync()
        }

    /// The command's checks must accept every report the route can send. The route's handler compares manifests with every
    /// kind of outcome, then does it again with each smaller read limit, with each read failing, and with the caller
    /// canceling at each read. One PowerShell process runs the command on every response.
    [<Test>]
    member _.OperatorScriptAcceptsEveryReportTheRouteCanSend() =
        task {
            /// Two pages whose manifests reach every outcome, some only because of a change before the counter reread.
            let everyOutcome () =
                let records =
                    records [| [|
                                   "Match", 5L, 2L, 3
                                   "Mismatch", 9L, 1L, 5
                                   "UnknownSubtotal", 2L, 0L, 2
                                   "PendingAdd", 3L, 0L, 3
                                   "NewRevision", 3L, 0L, 2
                               |]
                               [|
                                   "Replaced", 3L, 0L, 2
                                   "Emptied", 3L, 0L, 0
                                   "Landed", 3L, 0L, 2
                                   "SubtotalLost", 3L, 0L, 2
                               |]
                               [||] |]

                let edit address change = records.Counters[ address ] <- change records.Counters[address]
                edit "UnknownSubtotal" (fun counter -> { counter with LibraryHolderCount = None })
                edit "PendingAdd" (fun counter -> { counter with PendingTrackedAdd = Some(change RepositoryContentCounterChangeOperation.Added) })

                records, edit

            let services =
                ServiceCollection()
                    .AddLogging()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            /// Answers one request over fresh records. `now` gives the start and finish times, and `onRead` gets the number
            /// of each read before it is answered.
            let respondAt now maximumReads (onRead: int -> unit) (cancellationToken: CancellationToken) =
                task {
                    let records, edit = everyOutcome ()

                    records.OnRead <-
                        fun read ->
                            match read with
                            | "reread NewRevision" -> edit "NewRevision" (fun counter -> { counter with Count = 4L; Revision = 8L })
                            | "reread Emptied" -> edit "Emptied" (fun counter -> { counter with Count = 0L; Revision = 8L })
                            | "reread SubtotalLost" -> edit "SubtotalLost" (fun counter -> { counter with LibraryHolderCount = None })
                            | "reread Replaced" -> records.Relationships[ "Replaced" ] <- [ Guid.NewGuid(); Guid.NewGuid() ]
                            | "reread Landed" -> records.Relationships[ "Landed" ] <- Guid.NewGuid() :: records.Relationships["Landed"]
                            | _ -> ()

                            onRead records.Reads.Count

                    let context = DefaultHttpContext()
                    context.RequestServices <- services
                    context.RequestAborted <- cancellationToken
                    context.Request.ContentType <- "application/json"

                    context.Request.Body <-
                        new MemoryStream(
                            Text.Encoding.UTF8.GetBytes
                                $"""{{"RepositoryId":"{repositoryId}","CountersPerPage":5,"RelationshipsPerPage":2,"MaximumReads":{maximumReads}}}"""
                        )

                    use body = new MemoryStream()
                    context.Response.Body <- body

                    let handler =
                        handleWith
                            now
                            (fun _ _ -> Task.FromResult false)
                            (fun context limits _ -> compareWith records.Dependencies limits context.RequestAborted)

                    let! _ = handler (Some >> Task.FromResult) context
                    return records.Reads.Count, body.ToArray()
                }

            let respond = respondAt Utilities.getCurrentInstant
            let! reads, complete = respond 1000 ignore CancellationToken.None
            let report = JsonSerializer.Deserialize<ManifestHolderComparisonReport>(ReadOnlySpan complete, Constants.JsonSerializerOptions)
            Assert.That(report.Stopped, Is.EqualTo None)

            Assert.That(
                report.Manifests
                |> Array.map (fun manifest -> manifest.Outcome)
                |> Array.distinct
                |> Array.length,
                Is.EqualTo 5,
                "The manifests must reach every outcome."
            )

            // Each response has the exit code the command must give it and the read limit it was requested with.
            let responses = List<int * int * byte array>()
            responses.Add((2, 1000, complete))

            for read in 1..reads do
                let! _, exact = respond read ignore CancellationToken.None
                responses.Add(((if read = reads then 2 else 3), read, exact))
                let! _, failed = respond 1000 (fun number -> if number = read then raise (TimeoutException "private detail")) CancellationToken.None
                responses.Add((3, 1000, failed))
                use caller = new CancellationTokenSource()
                let! _, canceled = respond 1000 (fun number -> if number = read then caller.Cancel()) caller.Token
                // Canceling during the last read leaves nothing more to read, so that run still finishes.
                responses.Add(((if read = reads then 2 else 3), 1000, canceled))

            let! _, neverStarted = respond 1000 ignore (CancellationToken true)
            responses.Add((3, 1000, neverStarted))

            // A time on a whole second has no fraction, and it must still be a valid UTC time in either place.
            let wholeSecond = Instant.FromUtc(2026, 12, 25, 6, 9, 30), "2026-12-25T06:09:30Z"
            let earlierFraction = (fst wholeSecond).PlusTicks -4L, "2026-12-25T06:09:29.9999996Z"
            let laterFraction = (fst wholeSecond).PlusTicks 1234567L, "2026-12-25T06:09:30.1234567Z"

            for (started, startedText), (finished, finishedText) in
                [
                    earlierFraction, wholeSecond
                    wholeSecond, laterFraction
                    wholeSecond, wholeSecond
                    earlierFraction, laterFraction
                ] do
                let times = Queue [ started; finished ]
                let! _, timed = respondAt times.Dequeue 1000 ignore CancellationToken.None
                let report = JsonSerializer.Deserialize<ManifestHolderComparisonReport>(ReadOnlySpan timed, Constants.JsonSerializerOptions)
                Assert.That((report.StartedAt, report.FinishedAt), Is.EqualTo((startedText, finishedText)))
                responses.Add((2, 1000, timed))

            let root = Path.Combine(Path.GetTempPath(), $"grace-comparison-reports-{Guid.NewGuid():N}")
            Directory.CreateDirectory root |> ignore

            try
                for index in 0 .. responses.Count - 1 do
                    let expectedExit, maximumReads, body = responses[index]
                    File.WriteAllBytes(Path.Combine(root, $"{index}-{maximumReads}-{expectedExit}.response"), body)

                let runner = Path.Combine(root, "run.ps1")

                File.WriteAllText(
                    runner,
                    """param([string] $ScriptPath, [string] $RepositoryId)
$ErrorActionPreference = 'Stop'
$env:GRACE_SERVER_URI = 'https://comparison.invalid'
$env:GRACE_TOKEN = 'token'
function global:Invoke-WebRequest { return [pscustomobject] @{ StatusCode = 200; Content = [IO.File]::ReadAllText($global:response) } }
$checked = 0
foreach ($file in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.response') {
    $index, $maximumReads, $expectedExit = $file.BaseName.Split('-')
    $global:response = $file.FullName
    $saved = "$($file.FullName).saved"
    & $ScriptPath -RepositoryId $RepositoryId -CountersPerPage 5 -RelationshipsPerPage 2 -MaximumReads $maximumReads -OutputPath $saved 6> $null
    if ($LASTEXITCODE -ne $expectedExit) { "WRONG $($file.Name) exited $LASTEXITCODE" }
    elseif ([IO.File]::ReadAllText($saved) -cne [IO.File]::ReadAllText($file.FullName)) { "WRONG $($file.Name) was saved differently" }
    $checked++
}
"CHECKED $checked"
"""
                )

                let start =
                    Diagnostics.ProcessStartInfo(
                        "pwsh",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                [
                    "-NoProfile"
                    "-NonInteractive"
                    "-File"
                    runner
                    Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "scripts", "compare-manifest-contribution.ps1"))
                    $"{repositoryId}"
                ]
                |> List.iter start.ArgumentList.Add

                use operator = Diagnostics.Process.Start start
                let output = operator.StandardOutput.ReadToEndAsync()
                let error = operator.StandardError.ReadToEndAsync()

                try
                    do!
                        operator
                            .WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds 60.0)
                finally
                    if not operator.HasExited then operator.Kill true

                let! output = output
                let! error = error
                Assert.That(output.Trim(), Is.EqualTo $"CHECKED {responses.Count}", error)
                Assert.That(error, Does.Not.Contain "private detail")
                TestContext.Out.WriteLine $"The command accepted {responses.Count} reports from {reads} reads."
            finally
                Directory.Delete(root, true)
        }

/// Runs one request to an internal admin route in a grain test, over the test's own grains and Cosmos container.
module AdminRouteRequest =

    /// Runs `body` with a signed-in request. `grant` is the caller's role and its scope, and without one the caller isn't
    /// signed in. The role `unavailable` makes the permission check fail. Call it only from a grain test, because it
    /// replaces the server's process-wide grains and container.
    let run
        (grant: (string * Scope) option)
        (requestAborted: CancellationToken)
        (addServices: IServiceCollection -> unit)
        (factory: Orleans.IGrainFactory)
        (container: Container)
        (body: HttpContext -> Task)
        =
        task {
            let principal = { PrincipalType = PrincipalType.User; PrincipalId = "operator" }

            let assignmentsAt scope =
                match grant with
                | Some ("unavailable", _) -> raise (TimeoutException "private detail")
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

            let registrations =
                ServiceCollection()
                    .AddLogging()
                    .AddRouting()
                    .AddSingleton<Diagnostics.DiagnosticListener>(new Diagnostics.DiagnosticListener "admin-route")
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(
                        GracePermissionEvaluator((fun (scope, _) -> Task.FromResult(assignmentsAt scope)), (fun _ -> Task.FromResult []))
                    )


            addServices registrations
            use services = registrations.BuildServiceProvider()
            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.RequestAborted <- requestAborted
            context.Response.Body <- new MemoryStream()
            context.Items[ Constants.CorrelationId ] <- "admin-route"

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

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let previousFactory = ApplicationContext.grainFactory
                        let previousContainer = ApplicationContext.cosmosContainer
                        let previousLoggerFactory = ApplicationContext.loggerFactory
                        ApplicationContext.grainFactory <- factory
                        ApplicationContext.cosmosContainer <- container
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

    /// Sends one JSON body through routing, the real ValidateIds middleware and the endpoints that Startup registers, in
    /// Startup's order. Returns the status and the response text. Startup's constructor reads the pub-sub provider from
    /// the environment, which the grain test process doesn't set, so it is named here only while the constructor runs.
    let send (path: string) (body: string) (context: HttpContext) =
        task {
            let endpoints =
                let pubSubSystem = Constants.EnvironmentVariables.GracePubSubSystem
                let previousPubSubSystem = Environment.GetEnvironmentVariable pubSubSystem
                let previousConfiguration = ApplicationContext.Configuration()

                try
                    Environment.SetEnvironmentVariable(pubSubSystem, "none")
                    let startup = Application.Startup(ConfigurationBuilder().Build())

                    typeof<Application.Startup>
                        .GetField("endpoints", BindingFlags.Instance ||| BindingFlags.NonPublic)
                        .GetValue(startup)
                    :?> Routers.Endpoint list
                finally
                    Environment.SetEnvironmentVariable(pubSubSystem, previousPubSubSystem)
                    ApplicationContext.setConfiguration previousConfiguration

            let pipeline =
                ApplicationBuilder(context.RequestServices)
                    .UseRouting()
                    .UseMiddleware<ValidateIdsMiddleware>()
                    .UseEndpoints(fun builder -> builder.MapGiraffeEndpoints endpoints)
                    .Build()

            context.Request.Method <- "POST"
            context.Request.Path <- PathString path
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Text.Encoding.UTF8.GetBytes body)

            // The web host starts an activity for each request, and Grace's 400 answers add tags to it.
            use activity = new Diagnostics.Activity "request"
            activity.Start() |> ignore
            do! pipeline.Invoke context
            let sent = context.Response.Body :?> MemoryStream
            return context.Response.StatusCode, Text.Encoding.UTF8.GetString(sent.ToArray())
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

    /// Returns the counter that a decision leaves, or fails the test.
    let decided (decision: Result<RepositoryContentCounterDecision, GraceError>) =
        match decision with
        | Ok decision -> decision.Counter
        | Error error -> failwith error.Error

    /// Stores one counter as Cosmos would hold it.
    let storeDocument owner address (counter: RepositoryContentCounterDto) =
        let document = ActorTestHarness.counterDocument ()

        document.Document <-
            RepositoryContentCounterState counter
            |> ActorTestHarness.toCosmosGrainDocument
            |> box
            |> Some

        counters[key owner address] <- document

    /// Applies the counter page query's condition on the stored count, so a query that skips counters skips them here too.
    let matchesCountCondition (queryText: string) (counter: RepositoryContentCounterDto) =
        if queryText.EndsWith("AND c.PartitionKey = @partitionKey", StringComparison.Ordinal) then
            true
        elif queryText.EndsWith("AND c.State[\"Count\"] > 0", StringComparison.Ordinal) then
            counter.Count > 0L
        else
            failwith $"These records can't answer the counter query '{queryText}'."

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

    /// Every call to a Repository grain, in order.
    member val RepositoryCalls = List<string>()
    /// Whether the Repository grain says that the Repository is deleted.
    member val Deleted = false with get, set

    /// Answers a counter `Get`, given the manifest and the real grain's answer.
    member val OnGet: ManifestAddress -> (unit -> Task<RepositoryContentCounterDto>) -> Task<RepositoryContentCounterDto> =
        (fun _ answer -> answer ()) with get, set

    /// Stores a counter that `saves` Saves left behind, with its storage meter change still pending.
    member _.StoreCounter(owner: RepositoryId, address: ManifestAddress, saves: int) =
        let save (counter: RepositoryContentCounterDto) number =
            let command = RepositoryContentCounterCommand.AddReference(RepositoryContentCounterOperationId $"save-{number}", owner, pool, address, 100L)

            RepositoryContentCounter.decideCommand [] counter command (EventMetadata.New "setup" "unit-test")
            |> decided

        List.fold save RepositoryContentCounterDto.Default [ 1..saves ]
        |> storeDocument owner address

    /// Lowers a stored counter by one, as the physical deletion of a DirectoryVersion does. The removal stays pending
    /// unless it is confirmed.
    member this.StoreRemoval(address: ManifestAddress, confirmed: bool) =
        let removal = RepositoryContentCounterOperationId "removal"
        let metadata = EventMetadata.New "setup" "unit-test"
        let command = RepositoryContentCounterCommand.RemoveReference(removal, repositoryId, pool, address)

        let removed =
            RepositoryContentCounter.decideCommand [] (this.StoredCounter address) command metadata
            |> decided

        let stored =
            if confirmed then
                RepositoryContentCounter.decideCompleteRelationshipChangeForKey None removed removal metadata
                |> decided
            else
                removed

        storeDocument repositoryId address stored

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

    /// Resolves only this Repository's counter grains and exposes only their `Get`, and answers only `IsDeleted` for a
    /// Repository grain.
    member private this.GrainFactory =
        ActorTestHarness.grainFactory (fun grainInterface grainKey ->
            if grainInterface = typeof<IRepositoryActor> then
                ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                    this.RepositoryCalls.Add $"{methodInfo.Name} {grainKey}"

                    if methodInfo.Name <> "IsDeleted" then
                        failwith $"The request called {methodInfo.Name} on the Repository."

                    box (Task.FromResult this.Deleted))
                |> box
            else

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
                            |> List.map this.StoredCounter
                            |> List.filter (matchesCountCondition query.QueryText)
                            |> List.map (fun counter -> box (RepositoryContentCounterState counter))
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
        AdminRouteRequest.run
            grant
            requestAborted
            (fun services ->
                services
                    .AddSingleton<IRepositoryCounterRecentResult>(recentResults)
                    .AddKeyedSingleton<IGrainStorage>(LibraryRecords.ControlStorageName, libraryStorage)
                |> ignore)
            this.GrainFactory
            this.Container
            body

/// Runs the comparison as a request would, through the production Cosmos queries, Library control read, diagnosis
/// counter proxy and real counter grain.
type ManifestHolderComparisonProductionTests() =

    let repositoryId = Guid.Parse("13670000-0000-4000-8000-000000000002")
    let otherRepositoryId = Guid.Parse("13670000-0000-4000-8000-000000000003")

    let limits =
        match ExactRelationshipReadBound.create 2 with
        | Ok bound -> { CountersPerPage = 10; RelationshipsPerPage = bound; MaximumReads = 1000 }
        | Error error -> invalidOp error

    /// Stores pages of (address, saves, relationships). The deleted-Repository answer is cached for two minutes, so it is
    /// cleared here to keep an earlier test's answer from hiding a lookup.
    let store pages =
        Utilities.memoryCache.RemoveDeletedRepositoryIdEntry repositoryId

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
    let outcomes (report: ComparisonReport) =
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
    let assertCounted (records: ProductionComparisonRecords) (report: ComparisonReport) =
        Assert.That(report.Reads.Total, Is.EqualTo(records.Reads.Count + records.LibraryControlReads))

    /// Sends one request through `AdminRouteRequest.send` over these records. Returns the status and the response text.
    let sendTo (path: string) (records: ProductionComparisonRecords) grant requestAborted (body: string) =
        task {
            let mutable response = 0, String.Empty

            do!
                records.WithRequest grant requestAborted (fun context ->
                    task {
                        let! answer = AdminRouteRequest.send path body context
                        response <- answer
                    })

            return response
        }

    /// Sends one request to the comparison route.
    let send = sendTo "/admin/manifest-contribution/compare"

    /// A usable request for this Repository.
    let requestBody = $"""{{"RepositoryId":"{repositoryId}","CountersPerPage":10,"RelationshipsPerPage":2,"MaximumReads":1000}}"""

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

    /// The last holder of A is removed, which leaves its stored count at zero. The route must still compare A with the
    /// DirectoryVersions that hold it. A removal that hasn't been confirmed is unfinished work, not a mismatch.
    [<TestCase(true, 0, ExpectedResult = "A 0 0 0 Matches,B 2 0 2 Matches")>]
    [<TestCase(true, 1, ExpectedResult = "A 0 0 1 RepeatableMismatch,B 2 0 2 Matches")>]
    [<TestCase(false, 1, ExpectedResult = "A 0 0 1 Pending,B 2 0 2 Matches")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AManifestWhoseStoredCountIsZeroIsCompared(confirmed: bool, relationships: int) =
        task {
            let records = store [ [ "A", 1, relationships; "B", 2, 2 ] ]
            records.StoreRemoval("A", confirmed)
            let stored = records.StoredCounter "A"
            Assert.That(stored.Count, Is.Zero)

            let! status, body = send records (Some("SystemAdmin", Scope.System)) CancellationToken.None requestBody
            Assert.That(status, Is.EqualTo 200, body)
            let report = JsonSerializer.Deserialize<ManifestHolderComparisonReport>(body, Constants.JsonSerializerOptions)
            let settled = confirmed && relationships = 0

            let expectedReads =
                [
                    "counters 1"
                    "relationships A"
                    "relationships B"
                ]
                @ (if settled then [] else [ "Get A"; "relationships A" ])

            Assert.That(records.Reads, Is.EqualTo<string list> expectedReads)

            Assert.That(
                report.Outcome,
                Is.EqualTo(
                    if settled then
                        ComparisonRunOutcome.AllMatch
                    else
                        ComparisonRunOutcome.NeedsFollowUp
                )
            )

            Assert.That(records.Writes, Is.Zero)
            Assert.That(records.StoredCounter "A", Is.EqualTo stored)

            return
                report.Manifests
                |> Array.map (fun manifest ->
                    $"{manifest.ManifestAddress} {manifest.StoredCount} {manifest.LibraryHolders.Value} {manifest.Relationships.Value} {manifest.Outcome}")
                |> String.concat ","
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

    /// The route answers with the comparison only for a SystemAdmin. Anyone else is refused before the body is parsed, so a
    /// malformed body, a deleted Repository and a live one all get the same refusal. Nothing asks the Repository about
    /// itself and no evidence is read. A permission check that can't run also stops there.
    [<TestCase("SystemAdmin", "live", 200)>]
    [<TestCase("SystemAdmin", "deleted", 400)>]
    [<TestCase("SystemAdmin", "malformed", 400)>]
    [<TestCase("SystemOperator", "live", 403)>]
    [<TestCase("SystemOperator", "deleted", 403)>]
    [<TestCase("SystemOperator", "malformed", 403)>]
    [<TestCase("RepositoryAdmin", "live", 403)>]
    [<TestCase("RepositoryAdmin", "deleted", 403)>]
    [<TestCase("unavailable", "deleted", 503)>]
    [<TestCase("", "live", 401)>]
    [<TestCase("", "deleted", 401)>]
    [<TestCase("", "malformed", 401)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.TheRouteComparesOnlyForASystemAdmin(role: string, request: string, expectedStatus: int) =
        task {
            let records = store [ [ "A", 3, 2; "B", 2, 2 ] ]
            records.Deleted <- (request = "deleted")

            let grant =
                match role with
                | "" -> None
                | "RepositoryAdmin" -> Some(role, Scope.Repository(Guid.NewGuid(), Guid.NewGuid(), repositoryId))
                | _ -> Some(role, Scope.System)

            let! status, body = send records grant CancellationToken.None (if request = "malformed" then "{" else requestBody)
            Assert.That(status, Is.EqualTo expectedStatus, body)
            Assert.That(body, Does.Not.Contain "private detail")

            if role = "SystemAdmin" && request <> "malformed" then
                Assert.That(records.RepositoryCalls, Is.EqualTo<string list>([ $"IsDeleted {repositoryId}" ]))
            else
                Assert.That(records.RepositoryCalls, Is.Empty)

            if role <> "SystemAdmin" then
                Assert.That(body, Does.Not.Contain "deleted")
                Assert.That(body, Does.Not.Contain $"{repositoryId}")
            elif request = "deleted" then
                Assert.That(body, Does.Contain(RepositoryError.getErrorMessage RepositoryError.RepositoryIsDeleted))

            if expectedStatus = 200 then
                let report = JsonSerializer.Deserialize<ManifestHolderComparisonReport>(body, Constants.JsonSerializerOptions)

                Assert.That(
                    report.Manifests
                    |> Array.map (fun manifest -> manifest.ManifestAddress, manifest.Outcome),
                    Is.EqualTo [| "A", ManifestOutcome.RepeatableMismatch
                                  "B", ManifestOutcome.Matches |]
                )

                Assert.That(report.Outcome, Is.EqualTo ComparisonRunOutcome.NeedsFollowUp)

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

                Assert.That(report.Reads.Total, Is.EqualTo(records.Reads.Count + records.LibraryControlReads))
            else
                Assert.That(records.Reads, Is.Empty)
                Assert.That(records.LibraryControlReads, Is.Zero)

            Assert.That(records.Writes, Is.Zero)
        }

    /// Every spelling that routing accepts for the route gets the same order of checks.
    [<TestCase("/admin/manifest-contribution/compare/")>]
    [<TestCase("/ADMIN/Manifest-Contribution/Compare")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnotherSpellingOfTheRouteAlsoChecksPermissionFirst(path: string) =
        task {
            let records = store [ [ "A", 3, 2 ] ]
            records.Deleted <- true
            let! status, _ = sendTo path records (Some("SystemOperator", Scope.System)) CancellationToken.None requestBody
            Assert.That(status, Is.EqualTo 403)
            Assert.That(records.RepositoryCalls, Is.Empty)
            Assert.That(records.Reads, Is.Empty)
        }

    /// The deleted-Repository check asks the Repository once and then uses this server's cached answer, as ValidateIds does.
    [<TestCase(false, 200)>]
    [<TestCase(true, 400)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARepeatedComparisonUsesTheCachedDeletedAnswer(deleted: bool, expectedStatus: int) =
        task {
            let records = store [ [ "A", 2, 2 ] ]
            records.Deleted <- deleted

            for _ in 1..2 do
                let! status, _ = send records (Some("SystemAdmin", Scope.System)) CancellationToken.None requestBody
                Assert.That(status, Is.EqualTo expectedStatus)

            Assert.That(records.RepositoryCalls, Is.EqualTo<string list>([ $"IsDeleted {repositoryId}" ]))
        }

    /// `MaximumReads` limits only the comparison's reads. An uncached deleted-Repository lookup isn't counted, so a run that
    /// needs exactly two reads finishes with a limit of two.
    [<TestCase(1, 1)>]
    [<TestCase(2, 2)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.MaximumReadsExcludesTheDeletedRepositoryLookup(maximumReads: int, expectedReads: int) =
        task {
            let records = store [ [ "A", 2, 2 ] ]
            let body = requestBody.Replace("1000", $"{maximumReads}")
            let! status, response = send records (Some("SystemAdmin", Scope.System)) CancellationToken.None body
            Assert.That(status, Is.EqualTo 200)
            Assert.That(records.RepositoryCalls, Is.EqualTo<string list>([ $"IsDeleted {repositoryId}" ]))
            let report = JsonSerializer.Deserialize<ManifestHolderComparisonReport>(response, Constants.JsonSerializerOptions)
            Assert.That(report.Reads.Total, Is.EqualTo expectedReads)
            Assert.That(records.Reads.Count, Is.EqualTo expectedReads)

            Assert.That(
                report.Outcome,
                Is.EqualTo(
                    if maximumReads = 1 then
                        ComparisonRunOutcome.StoppedEarly
                    else
                        ComparisonRunOutcome.AllMatch
                )
            )
        }

    /// ValidateIds still refuses a deleted Repository for the other admin routes that name one. This also shows that the
    /// middleware runs in these tests. The diagnosis handler makes no Repository call of its own.
    [<TestCase("/admin/manifest-contribution/diagnose")>]
    [<TestCase("/admin/library-content-size/diagnose")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OtherAdminRoutesKeepTheMiddlewaresDeletedRepositoryCheck(path: string) =
        task {
            let records = store [ [ "A", 3, 2 ] ]
            records.Deleted <- true
            let! status, body = sendTo path records (Some("SystemAdmin", Scope.System)) CancellationToken.None requestBody
            Assert.That(status, Is.EqualTo 400)
            Assert.That(body, Does.Contain(RepositoryError.getErrorMessage RepositoryError.RepositoryIsDeleted))
            Assert.That(records.RepositoryCalls, Is.EqualTo<string list>([ $"IsDeleted {repositoryId}" ]))
            Assert.That(records.Reads, Is.Empty)
        }

    /// A Repository that never existed looks the same as one without counters. Both answers have no manifests.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARepositoryWithoutCountersMatchesWithNoManifests() =
        task {
            let records = store [ [] ]
            let! status, body = send records (Some("SystemAdmin", Scope.System)) CancellationToken.None requestBody
            Assert.That(status, Is.EqualTo 200)
            let report = JsonSerializer.Deserialize<ManifestHolderComparisonReport>(body, Constants.JsonSerializerOptions)
            Assert.That(report.Outcome, Is.EqualTo ComparisonRunOutcome.AllMatch)
            Assert.That(report.Manifests, Is.Empty)
            Assert.That(records.Reads, Is.EqualTo<string list>([ "counters 1" ]))
            Assert.That(records.RepositoryCalls, Is.EqualTo<string list>([ $"IsDeleted {repositoryId}" ]))
        }

    /// A SystemAdmin's unusable request is refused with a reason and reads nothing.
    [<TestCase("null", "request body")>]
    [<TestCase("""{"CountersPerPage":10,"RelationshipsPerPage":2,"MaximumReads":9}""", "RepositoryId")>]
    [<TestCase("""{"RepositoryId":"00000000-0000-0000-0000-000000000000","CountersPerPage":10,"RelationshipsPerPage":2,"MaximumReads":9}""", "RepositoryId")>]
    [<TestCase("""{"RepositoryId":"13670000-0000-4000-8000-000000000002","RelationshipsPerPage":2,"MaximumReads":9}""", "CountersPerPage")>]
    [<TestCase("""{"RepositoryId":"13670000-0000-4000-8000-000000000002","CountersPerPage":5001,"RelationshipsPerPage":2,"MaximumReads":9}""", "CountersPerPage")>]
    [<TestCase("""{"RepositoryId":"13670000-0000-4000-8000-000000000002","CountersPerPage":10,"RelationshipsPerPage":5001,"MaximumReads":9}""",
               "RelationshipsPerPage")>]
    [<TestCase("""{"RepositoryId":"13670000-0000-4000-8000-000000000002","CountersPerPage":10,"RelationshipsPerPage":2}""", "MaximumReads")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUnusableRequestIsRefusedWithoutReads(body: string, named: string) =
        task {
            let records = store [ [ "A", 3, 2 ] ]
            let! status, response = send records (Some("SystemAdmin", Scope.System)) CancellationToken.None body
            Assert.That(status, Is.EqualTo 400, response)
            Assert.That(response, Does.Contain named)
            Assert.That(records.Reads, Is.Empty)
            Assert.That(records.RepositoryCalls, Is.Empty)
            Assert.That(records.LibraryControlReads, Is.Zero)
        }

    /// A caller that disconnects ends the run at the read in progress.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADisconnectedCallerEndsTheRoutesRun() =
        task {
            let records =
                store [ [ "A", 3, 2; "B", 2, 2 ]
                        [ "C", 1, 1 ] ]

            use caller = new CancellationTokenSource()
            records.OnRelationships <- fun _ -> caller.Cancel()
            let! _, body = send records (Some("SystemAdmin", Scope.System)) caller.Token requestBody
            Assert.That(records.Reads, Is.EqualTo<string list>([ "counters 1"; "relationships A" ]))
            let report = JsonSerializer.Deserialize<ManifestHolderComparisonReport>(body, Constants.JsonSerializerOptions)
            Assert.That(report.Outcome, Is.EqualTo ComparisonRunOutcome.StoppedEarly)
        }
