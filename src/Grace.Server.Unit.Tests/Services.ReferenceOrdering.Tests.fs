namespace Grace.Server.Unit.Tests

open Grace.Actors.Services
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Reference
open System.Threading.Tasks
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.RegularExpressions

/// One Cosmos query over Reference documents, as written in Services.Actor.fs.
type ReferenceQuerySource = { FunctionName: string; QueryText: string }

/// Covers how Reference queries order the stored Reference documents they select.
[<Parallelizable(ParallelScope.All)>]
type ServicesReferenceOrderingTests() =

    let repositoryId = Guid.Parse("11111111-1237-4444-8888-111111111111")
    let branchId = Guid.Parse("22222222-1237-4444-8888-222222222222")

    let createdAt =
        Instant
            .FromUtc(2026, 12, 4, 10, 15, 5)
            .PlusNanoseconds(123_456_700L)

    /// Builds one stored Reference event with the metadata Orleans persists beside it.
    let referenceEvent (event: ReferenceEventType) (timestamp: Instant) =
        {
            Event = event
            Metadata =
                {
                    Timestamp = timestamp
                    CorrelationId = "reference-ordering-tests"
                    Principal = "reference-ordering-tests"
                    ClientType = None
                    Properties = Dictionary<string, string>()
                }
        }

    /// Serializes Reference state exactly as the Cosmos grain storage client does, so query paths are checked against the stored shape.
    let storedReferenceDocument () =
        let created =
            ReferenceEventType.Created(
                Guid.Parse("33333333-1237-4444-8888-333333333333"),
                Guid.Parse("44444444-1237-4444-8888-444444444444"),
                Guid.Parse("55555555-1237-4444-8888-555555555555"),
                repositoryId,
                branchId,
                Guid.Parse("66666666-1237-4444-8888-666666666666"),
                Sha256Hash "abcdef0123456789",
                Blake3Hash "0123456789abcdef",
                ReferenceType.Save,
                ReferenceText "stored shape",
                [
                    ReferenceLinkType.BasedOn(Guid.Parse("77777777-1237-4444-8888-777777777777"))
                ],
                System.Text.Json.Serialization.Skippable.Skip
            )

        let linkAdded = ReferenceEventType.LinkAdded(ReferenceLinkType.BasedOn(Guid.Parse("88888888-1237-4444-8888-888888888888")))

        let state = ReferenceEventValue()

        state.State <-
            [|
                referenceEvent created createdAt
                referenceEvent linkAdded (createdAt.Plus(Duration.FromSeconds(30L)))
            |]

        JsonSerializer.SerializeToElement(state, Constants.JsonSerializerOptions)

    /// Resolves a Cosmos SQL property path such as c.State[0].Metadata.Timestamp, matching property names case-sensitively like Cosmos does.
    let tryResolve (document: JsonElement) (path: string) =
        let segments = path.Substring("c.".Length).Split('.')

        let step (current: JsonElement option) (segment: string) =
            current
            |> Option.bind (fun element ->
                let indexed = Regex.Match(segment, @"^(\w+)\[(\d+)\]$")

                let propertyName = if indexed.Success then indexed.Groups[1].Value else segment

                match element.ValueKind with
                | JsonValueKind.Object ->
                    match element.TryGetProperty(propertyName) with
                    | true, child when indexed.Success ->
                        let index = int indexed.Groups[2].Value

                        if child.ValueKind = JsonValueKind.Array
                           && child.GetArrayLength() > index then
                            Some(child[index])
                        else
                            None
                    | true, child -> Some child
                    | _ -> None
                | _ -> None)

        segments |> Array.fold step (Some document)

    /// Reads every Cosmos query in Services.Actor.fs that selects Reference grain documents.
    let referenceQueries () =
        let servicesPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors", "Services.Actor.fs"))
        let source = File.ReadAllText servicesPath

        let starts =
            Regex.Matches(source, @"QueryDefinition\(\s*\$?""""""")
            |> Seq.map (fun m -> m.Index)
            |> Seq.toArray

        starts
        |> Array.mapi (fun i start ->
            let finish = if i + 1 < starts.Length then starts[i + 1] else source.Length
            let block = source.Substring(start, finish - start)

            let textStart =
                block.IndexOf("\"\"\"", StringComparison.Ordinal)
                + 3

            let textEnd = block.IndexOf("\"\"\"", textStart, StringComparison.Ordinal)

            // Only the .WithParameter chain that closes this QueryDefinition says which grain type it reads.
            let parameterChain =
                Regex
                    .Match(
                        block.Substring(textEnd + 3),
                        @"^\s*\)(?:\s*\.WithParameter\([^\r\n]*)+"
                    )
                    .Value

            // Module-level functions in Services are indented four spaces; nested lets such as queryDefinition are deeper.
            let functionName =
                let definitions = Regex.Matches(source.Substring(0, start), @"\n    let\s+(?:internal\s+|private\s+)?(\w+)")
                definitions[definitions.Count - 1].Groups[1].Value

            parameterChain, { FunctionName = functionName; QueryText = block.Substring(textStart, textEnd - textStart) })
        |> Array.filter (fun (parameterChain, _) -> parameterChain.Contains("\"@grainType\", StateName.Reference)", StringComparison.Ordinal))
        |> Array.map snd

    /// Serializes one Instant as it is stored in EventMetadata.Timestamp.
    let storedTimestamp (instant: Instant) =
        let document = JsonSerializer.SerializeToElement(referenceEvent ReferenceEventType.PhysicalDeleted instant, Constants.JsonSerializerOptions)

        document
            .GetProperty("Metadata")
            .GetProperty("Timestamp")
            .GetString()

    /// Verifies every newest-first Reference query sorts by a property the stored Reference document has, holding the Created event's timestamp.
    [<Test>]
    member _.NewestFirstReferenceQueriesOrderByTheStoredCreatedEventTimestamp() =
        let document = storedReferenceDocument ()

        // Whole-set reads return every match unordered, and their callers sort on the parsed creation time (#1197).
        let unorderedReaders =
            set [ "getReferencesCreatedAtOrAfter"
                  "getReferencesByDirectoryVersionId"
                  "getReferencesByRootHashPrefix"
                  "getReferenceHistories" ]

        // The DirectoryVersion visibility walk asks only whether any row is a confirmed path, so it reads rows in any order
        // and stops at the first one confirmed. It must never limit rows, or a path past the limit would read as missing.
        let anyRowReaders = set [ "scanReferencesOnDirectoryVersions" ]

        for query in
            referenceQueries ()
            |> Array.filter (fun query -> anyRowReaders.Contains query.FunctionName) do
            Assert.That(
                Regex.IsMatch(query.QueryText, @"\b(TOP|OFFSET|LIMIT)\b", RegexOptions.IgnoreCase),
                Is.False,
                $"{query.FunctionName} reads every match until a path is confirmed, so its query never limits rows."
            )

        // Boundary-second reads are unordered; they are checked against their top query separately.
        let queries =
            referenceQueries ()
            |> Array.filter (fun query ->
                not (query.QueryText.Contains("STARTSWITH(c.State[0].Metadata.Timestamp", StringComparison.Ordinal))
                && not (unorderedReaders.Contains query.FunctionName)
                && not (anyRowReaders.Contains query.FunctionName))

        let unorderedQueries =
            referenceQueries ()
            |> Array.filter (fun query -> unorderedReaders.Contains query.FunctionName)

        Assert.That(
            unorderedQueries
            |> Array.map (fun query -> query.FunctionName),
            Is.EquivalentTo(unorderedReaders)
        )

        for query in unorderedQueries do
            Assert.That(
                Regex.IsMatch(query.QueryText, @"\b(TOP|OFFSET|LIMIT)\b", RegexOptions.IgnoreCase),
                Is.False,
                $"{query.FunctionName} returns every match, so its query never limits rows."
            )

        // Each whole-set reader hands its query to the one shared reader, which drains every page: its loop runs while
        // the iterator has results and nothing else, and it returns only after the loop.
        let servicesSource = File.ReadAllText(Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors", "Services.Actor.fs")))

        /// The source of one module-level Services function, up to the next module-level definition.
        let functionBody (name: string) =
            let start = Regex.Match(servicesSource, $@"\n    let\s+(?:internal\s+|private\s+)?{name}\b")
            Assert.That(start.Success, Is.True, $"Services defines {name}.")
            let next = Regex.Match(servicesSource.Substring(start.Index + 1), @"\n    (?:let|///)\s")
            servicesSource.Substring(start.Index, (if next.Success then next.Index + 1 else servicesSource.Length - start.Index))

        let sharedReader = functionBody "queryReferences"
        let loops = Regex.Matches(sharedReader, @"while\s+([^\r\n]+?)\s+do\b")

        Assert.That(loops.Count, Is.GreaterThanOrEqualTo(1), "The shared reader pages through its query.")
        Assert.That(loops[0].Groups[1].Value, Is.EqualTo("iterator.HasMoreResults"), "Only the iterator ends the page loop.")
        Assert.That(sharedReader, Does.Not.Contain("MaxItemCount"), "The shared reader sets no row cap of its own.")

        Assert.That(
            Regex.IsMatch(sharedReader, @"\breturn\b(?!\s+references\.ToArray\(\))"),
            Is.False,
            "The shared reader returns only after draining every page."
        )

        Assert.That(functionBody "queryReferenceDtos", Does.Contain("queryReferences repositoryId projectReferenceEvents queryDefinition"))

        for reader in unorderedReaders do
            Assert.That(
                functionBody reader,
                Does.Match(@"\bqueryReference(?:s repositoryId \w+|Dtos repositoryId) queryDefinition\b"),
                $"{reader} reads through the draining reader."
            )

        let createdEvent = document.GetProperty("State")[0]

        let expectedTimestamp =
            createdEvent
                .GetProperty("Metadata")
                .GetProperty("Timestamp")
                .GetString()

        // The Issue #1237 audit covered these readers; a new Reference reader must be audited for its ordering intent too.
        Assert.That(
            queries
            |> Array.map (fun query -> query.FunctionName),
            Is.EquivalentTo(
                [|
                    "getReferencesBySha256Hash"
                    "getReferences"
                    "getReferencesByType"
                    "getLatestReferenceByReferenceTypes"
                    "getLatestReferenceOfEachTypeInOneQuery"
                    "getLatestReferenceByType"
                    // #638 moved getLatestPromotion's query here; getLatestPromotion supplies its authority predicate.
                    "getLatestPromotionByPredicate"
                    "findLatestPromotion"
                    "getRecentBranches"
                |]
            )
        )

        // The paged Promotion reader limits each page and routes by the Repository and Reference prefix in SQL.
        let pagedPromotionReader = functionBody "findLatestPromotion"
        Assert.That(pagedPromotionReader, Does.Contain("c.PartitionKey = @partitionKey"))
        Assert.That(pagedPromotionReader, Does.Contain("MaxItemCount = promotionPageSize"))
        Assert.That(pagedPromotionReader, Does.Not.Match(@"\bTOP\b"), "The paged Promotion reader never caps its rows.")

        Assert.Multiple(
            Action (fun () ->
                for query in queries do
                    let orderBy = Regex.Match(query.QueryText, @"ORDER BY\s+(c\.\S+)\s+(ASC|DESC)")

                    Assert.That(orderBy.Success, Is.True, $"{query.FunctionName} must order the References it limits.")

                    if orderBy.Success then
                        let orderPath = orderBy.Groups[1].Value

                        Assert.That(orderBy.Groups[2].Value, Is.EqualTo("DESC"), $"{query.FunctionName} selects newest References first.")

                        match tryResolve document orderPath with
                        | Some value ->
                            Assert.That(value.ValueKind, Is.EqualTo(JsonValueKind.String), $"{query.FunctionName} orders by {orderPath}.")

                            Assert.That(
                                value.GetString(),
                                Is.EqualTo(expectedTimestamp),
                                $"{query.FunctionName} must order by the Created event's recorded timestamp, not {orderPath}."
                            )
                        | None -> Assert.Fail($"{query.FunctionName} orders by {orderPath}, which the stored Reference document does not have."))
        )

    /// Both activity queries return the same JSON shape. Exercise the Cosmos client's serializer before ranking.
    [<Test>]
    member _.ActivityProjectionReadsIdentityAndExactTimestamp() =
        let json = """{"branchId":"22222222-1237-4444-8888-222222222222","timestamps":["2026-12-04T10:15:05.1234567Z"]}"""
        let row = JsonSerializer.Deserialize<BranchActivityRow>(json, Constants.JsonSerializerOptions)
        Assert.That(row.Activity, Is.EqualTo((branchId, createdAt)))

    /// Missing identity or time must fail the listing rather than silently omitting a candidate.
    [<TestCase("""{"timestamps":["2026-12-04T10:15:05Z"]}""")>]
    [<TestCase("""{"branchId":"22222222-1237-4444-8888-222222222222","timestamps":[]}""")>]
    member _.ActivityProjectionRejectsIncompleteRows(json: string) =
        let row = JsonSerializer.Deserialize<BranchActivityRow>(json, Constants.JsonSerializerOptions)

        Assert.Throws<InvalidOperationException>(fun () -> row.Activity |> ignore)
        |> ignore

    /// Evaluate the listing's required paths against serialized Reference state and cleared storage shapes.
    [<Test>]
    member _.BranchActivitySkipsClearedState() =
        let query =
            referenceQueries ()
            |> Array.find (fun q -> q.FunctionName = "getRecentBranches")

        let required =
            Regex.Matches(query.QueryText, @"IS_DEFINED\((c\.State[^)]+)\)")
            |> Seq.map (fun m -> m.Groups[1].Value)
            |> Seq.toArray

        let selected document =
            required
            |> Array.forall (fun path -> (tryResolve document path).IsSome)

        let live = storedReferenceDocument ()
        let empty = JsonSerializer.SerializeToElement(ReferenceEventValue(), Constants.JsonSerializerOptions)

        let cleared =
            [|
                empty
                JsonDocument.Parse("{}").RootElement
                JsonDocument
                    .Parse(
                        """{"State":null}"""
                    )
                    .RootElement
            |]

        Assert.That(
            Array.append cleared [| live |]
            |> Array.filter selected,
            Is.EqualTo([| live |])
        )

        let id =
            (tryResolve live "c.State[0].Event.created.BranchId")
                .Value.GetGuid()

        Assert.That(id, Is.EqualTo(branchId))

        Assert.That(
            (tryResolve live "c.State[0].Metadata.Timestamp")
                .Value.GetString(),
            Is.EqualTo(storedTimestamp createdAt)
        )

    /// Verifies the partition, grain, and filter paths each Reference query uses still exist in the stored Reference document.
    [<Test>]
    member _.ReferenceQueriesKeepPartitionScopeAndFilterOnStoredProperties() =
        let document = storedReferenceDocument ()
        let queries = referenceQueries ()

        // The DirectoryVersion visibility walk reads References by root across Branches; it confirms every row through its
        // own Branch and Reference before the row counts.
        // Branch activity pages creation times across the Repository and resolves candidates through Branch.Get.
        let crossBranchReaders =
            set [ "scanReferencesOnDirectoryVersions"
                  "getRecentBranches" ]

        Assert.Multiple(
            Action (fun () ->
                for query in queries do
                    Assert.That(query.QueryText, Does.Contain("c.PartitionKey = @partitionKey"), $"{query.FunctionName} must stay in the Repository.")
                    Assert.That(query.QueryText, Does.Contain("c.PartitionKey2 = @grainType"), $"{query.FunctionName} must stay on Reference documents.")

                    if not (crossBranchReaders.Contains query.FunctionName) then
                        Assert.That(
                            query.QueryText,
                            Does.Contain("STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)"),
                            $"{query.FunctionName} must stay on one branch."
                        )

                    for path in
                        Regex.Matches(query.QueryText, @"c\.State\[0\](?:\.\w+|\[\d+\])*")
                        |> Seq.map (fun m -> m.Value)
                        |> Seq.distinct do
                        Assert.That((tryResolve document path).IsSome, Is.True, $"{query.FunctionName} reads {path}, which must exist in the stored document."))
        )

    /// Verifies the visibility facts the DirectoryVersion walk's grant-free filter reads exist where it reads them in a
    /// stored Reference: the inherited facts Branch creation records in the Created event's metadata, and the event
    /// property a reveal is stored under. A wrong path would only widen the filter, so this is what makes it save work.
    [<Test>]
    member _.ReachabilityFilterReadsTheStoredVisibilityFacts() =
        let properties = Dictionary<string, string>()
        properties["InheritedVisibility"] <- $"{Grace.Types.Visibility.ResourceVisibility.Private}"
        properties["InheritedOwnership"] <- $"{Grace.Types.Visibility.ResourceOwnership.ContributorOwned}"
        properties["InheritedCreatorUserId"] <- "creator-user"

        let created =
            ReferenceEventType.Created(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                repositoryId,
                branchId,
                Guid.NewGuid(),
                Sha256Hash "abcdef0123456789",
                Blake3Hash "0123456789abcdef",
                ReferenceType.Save,
                ReferenceText "stored visibility facts",
                [],
                System.Text.Json.Serialization.Skippable.Skip
            )

        let createdEvent =
            let stored = referenceEvent created createdAt
            { stored with Metadata = { stored.Metadata with Properties = properties } }

        let revealed =
            referenceEvent
                (ReferenceEventType.Revealed(
                    "operation",
                    "revealer",
                    "reason",
                    Grace.Types.Visibility.ResourceVisibility.Private,
                    Grace.Types.Visibility.ResourceVisibility.Public
                ))
                createdAt

        let state = ReferenceEventValue()
        state.State <- [| createdEvent; revealed |]
        let document = JsonSerializer.SerializeToElement(state, Constants.JsonSerializerOptions)
        let servicesSource = File.ReadAllText(Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors", "Services.Actor.fs")))

        Assert.Multiple(
            Action (fun () ->
                Assert.That(servicesSource, Does.Contain("let properties = \"c.State[0].Metadata.Properties\""))

                for name, expected in
                    [
                        "InheritedVisibility", "Private"
                        "InheritedOwnership", "ContributorOwned"
                        "InheritedCreatorUserId", "creator-user"
                    ] do
                    Assert.That(servicesSource, Does.Contain($"{{properties}}.{name}"), $"The filter reads {name}.")

                    match tryResolve document $"c.State[0].Metadata.Properties.{name}" with
                    | Some value -> Assert.That(value.GetString(), Is.EqualTo expected, name)
                    | None -> Assert.Fail $"A stored Reference has no c.State[0].Metadata.Properties.{name}."

                Assert.That(servicesSource, Does.Contain("IS_DEFINED(e.Event.revealed)"))

                Assert.That(
                    (tryResolve document "c.State[1].Event.revealed")
                        .IsSome,
                    Is.True,
                    "A stored reveal is the Event property 'revealed'."
                ))
        )

    /// Verifies Reference reads are routed to the repository's partition and otherwise keep the shared query options.
    [<Test>]
    member _.ReferenceQueryOptionsRouteToTheRepositoryPartitionAndKeepTheSharedOptions() =
        let shared =
            Microsoft.Azure.Cosmos.QueryRequestOptions(
                MaxItemCount = 7,
                PopulateIndexMetrics = true,
                MaxConcurrency = 3,
                ConsistencyLevel = Microsoft.Azure.Cosmos.ConsistencyLevel.Session
            )

        let options = routeToRepositoryPartition shared repositoryId

        Assert.Multiple(
            Action (fun () ->
                Assert.That(options.PartitionKey.HasValue, Is.True, "Reference reads name their partition.")

                Assert.That(
                    options.PartitionKey.Value,
                    Is.EqualTo(
                        Microsoft
                            .Azure
                            .Cosmos
                            .PartitionKeyBuilder()
                            .Add(string repositoryId)
                            .Add(Grace.Actors.Constants.StateName.Reference)
                            .Build()
                    )
                )

                Assert.That(options.MaxItemCount, Is.EqualTo(shared.MaxItemCount), "Routing never changes page size.")
                Assert.That(options.PopulateIndexMetrics, Is.EqualTo(shared.PopulateIndexMetrics))
                Assert.That(options.MaxConcurrency, Is.EqualTo(shared.MaxConcurrency))
                Assert.That(options.ConsistencyLevel, Is.EqualTo(shared.ConsistencyLevel))
                Assert.That(Object.ReferenceEquals(options, shared), Is.False, "Each read gets its own options.")
                Assert.That(shared.PartitionKey.HasValue, Is.False, "The shared options stay unrouted."))
        )

    /// Verifies every Reference query iterator in Services is routed to the partition its query already filters on.
    [<Test>]
    member _.EveryReferenceQueryIteratorIsRoutedToItsRepositoryPartition() =
        let servicesSource = File.ReadAllText(Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors", "Services.Actor.fs")))

        // The options each Reference iterator is opened with, whether the call spans one line or several.
        let requestOptionsArguments =
            Regex.Matches(
                servicesSource,
                @"GetItemQueryIterator<ReferenceEventValue>\(\s*\w+,\s*(?:continuationToken\s*=\s*[\w.]+,\s*)?requestOptions\s*=\s*([^\r\n]+?)\s*\)"
            )
            |> Seq.map (fun m -> m.Groups[1].Value)
            |> Seq.toArray

        Assert.That(
            Regex
                .Matches(
                    servicesSource,
                    @"GetItemQueryIterator<ReferenceEventValue>\("
                )
                .Count,
            Is.EqualTo(requestOptionsArguments.Length),
            "Every Reference iterator names its options."
        )

        // findLatestPromotion builds its own partition-routed paged options, checked by the ordering test above.
        // openLatestReferenceQuery opens its small first page with its own options, routed the same way.
        Assert.That(
            requestOptionsArguments,
            Is.EquivalentTo(
                Array.append
                    (Array.replicate (requestOptionsArguments.Length - 2) "routeToRepositoryPartition queryRequestOptions repositoryId")
                    [|
                        "routeToRepositoryPartition latestReferenceFirstPageOptions repositoryId"
                        "requestOptions"
                    |]
            ),
            "Reference iterators never use the unrouted options."
        )

    /// Characterizes the stored EventMetadata.Timestamp text: NodaTime's extended ISO pattern trims trailing fractional zeros.
    [<Test>]
    member _.StoredTimestampTextTrimsTrailingFractionalZeros() =
        let second = Instant.FromUtc(2026, 12, 4, 10, 15, 5)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(storedTimestamp second, Is.EqualTo("2026-12-04T10:15:05Z"))
                Assert.That(storedTimestamp (second.PlusNanoseconds(100_000_000L)), Is.EqualTo("2026-12-04T10:15:05.1Z"))
                Assert.That(storedTimestamp (second.PlusNanoseconds(120_000_000L)), Is.EqualTo("2026-12-04T10:15:05.12Z"))
                Assert.That(storedTimestamp (second.PlusNanoseconds(200_000_000L)), Is.EqualTo("2026-12-04T10:15:05.2Z"))
                Assert.That(storedTimestamp (second.PlusNanoseconds(123_456_700L)), Is.EqualTo("2026-12-04T10:15:05.1234567Z")))
        )

    /// Verifies the boundary-second prefix the bounded readers send to STARTSWITH is exactly the stored text up to the seconds digits.
    [<Test>]
    member _.RecordedSecondPrefixMatchesTheStoredTimestampText() =
        let second = Instant.FromUtc(2026, 12, 4, 10, 15, 5)

        Assert.Multiple(
            Action (fun () ->
                for instant in
                    [
                        second
                        second.PlusNanoseconds(100_000_000L)
                        second.PlusNanoseconds(123_456_700L)
                        second.PlusNanoseconds(999_999_900L)
                    ] do
                    let stored = storedTimestamp instant
                    let prefix = recordedSecondPrefix (instant.ToUnixTimeSeconds())

                    Assert.That(prefix, Is.EqualTo("2026-12-04T10:15:05"))
                    Assert.That(stored.StartsWith(prefix, StringComparison.Ordinal), Is.True, stored)

                Assert.That(
                    (storedTimestamp (second.Plus(Duration.FromSeconds(1L))))
                        .StartsWith(recordedSecondPrefix (second.ToUnixTimeSeconds()), StringComparison.Ordinal),
                    Is.False
                ))
        )

    /// Verifies each bounded reader's boundary-second query repeats its top query's partition and filters, adding only the second.
    [<Test>]
    member _.BoundarySecondQueriesKeepTheTopQueryPartitionAndFilters() =
        let normalize (text: string) = Regex.Replace(text, @"\s+", " ").Trim()
        let boundaryClause = "AND STARTSWITH(c.State[0].Metadata.Timestamp, @boundarySecond, false)"
        let queries = referenceQueries ()

        let boundaryQueries =
            queries
            |> Array.filter (fun query -> query.QueryText.Contains(boundaryClause, StringComparison.Ordinal))

        Assert.That(
            boundaryQueries
            |> Array.map (fun query -> query.FunctionName),
            Is.EquivalentTo(
                [|
                    "getReferencesBySha256Hash"
                    "getReferences"
                    "getReferencesByType"
                |]
            )
        )

        Assert.Multiple(
            Action (fun () ->
                for boundaryQuery in boundaryQueries do
                    let topQuery =
                        queries
                        |> Array.find (fun query ->
                            query.FunctionName = boundaryQuery.FunctionName
                            && query.QueryText.Contains("SELECT TOP @maxCount", StringComparison.Ordinal))

                    let topText = normalize topQuery.QueryText
                    let topWhere = topText.Substring(topText.IndexOf("WHERE ", StringComparison.Ordinal))
                    let topWhere = topWhere.Substring(0, topWhere.IndexOf(" ORDER BY ", StringComparison.Ordinal))

                    Assert.That(normalize boundaryQuery.QueryText, Is.EqualTo($"SELECT c.State FROM c {topWhere} {boundaryClause}"), boundaryQuery.FunctionName))
        )

/// Covers the production selection that turns stored-timestamp-text order into newest-by-recorded-time results.
[<Parallelizable(ParallelScope.All)>]
type ServicesReferenceSelectionTests() =

    let second = Instant.FromUtc(2026, 12, 4, 10, 15, 5)
    let at (nanoseconds: int64) = second.PlusNanoseconds(nanoseconds)
    let previousSecond = second.Plus(Duration.FromSeconds(-1L))
    let nextSecond = second.Plus(Duration.FromSeconds(1L))

    /// Builds one Reference with a stable ReferenceId and recorded creation time.
    let reference (number: int) (createdAt: Instant) =
        { ReferenceDto.Default with ReferenceId = Guid.Parse($"00000000-1237-4444-8888-{number:D12}"); CreatedAt = createdAt }

    /// Serializes an Instant as stored in EventMetadata.Timestamp.
    let storedTimestamp (instant: Instant) =
        let referenceEvent =
            {
                Event = ReferenceEventType.PhysicalDeleted
                Metadata =
                    {
                        Timestamp = instant
                        CorrelationId = "reference-selection-tests"
                        Principal = "reference-selection-tests"
                        ClientType = None
                        Properties = Dictionary<string, string>()
                    }
            }

        JsonSerializer
            .SerializeToElement(referenceEvent, Constants.JsonSerializerOptions)
            .GetProperty("Metadata")
            .GetProperty("Timestamp")
            .GetString()

    /// Simulates Cosmos ORDER BY c.State[0].Metadata.Timestamp DESC, assuming Cosmos compares strings ordinally (unverified here).
    let storedTextNewestFirst (references: ReferenceDto seq) =
        references
        |> Seq.sortWith (fun left right -> String.CompareOrdinal(storedTimestamp right.CreatedAt, storedTimestamp left.CreatedAt))
        |> Seq.toArray

    /// Splits rows into pages; like a Cosmos iterator, an empty result is still one empty page.
    let paged (pageSize: int) (rows: ReferenceDto array) =
        if rows.Length = 0 then
            [ Array.empty<ReferenceDto> ]
        else
            rows |> Array.chunkBySize pageSize |> Array.toList

    /// A page source that records each page it serves.
    let pageSource (reads: List<string>) (name: string) (pages: ReferenceDto array list) : ReferencePageSource =
        let remaining = Queue<ReferenceDto array>(pages)

        {
            HasMoreResults = fun () -> remaining.Count > 0
            ReadNextAsync =
                fun () ->
                    reads.Add(name)
                    Task.FromResult(remaining.Dequeue())
        }

    /// Runs the bounded selection against a simulated store: TOP maxCount by stored text, and a STARTSWITH boundary read.
    let boundedRead (pageSize: int) (store: ReferenceDto array) (maxCount: int) (keep: ReferenceDto -> bool) =
        task {
            let reads = List<string>()

            let top =
                store
                |> storedTextNewestFirst
                |> Array.truncate (max maxCount 0)

            // Boundary rows are served oldest text first, so the helper cannot depend on their order.
            let boundary (prefix: string) =
                store
                |> Array.filter (fun referenceDto ->
                    (storedTimestamp referenceDto.CreatedAt)
                        .StartsWith(prefix, StringComparison.Ordinal))
                |> storedTextNewestFirst
                |> Array.rev

            let! selected =
                selectNewestReferencesAsync maxCount keep (pageSource reads "top" (paged pageSize top)) (fun prefix ->
                    pageSource reads $"boundary {prefix}" (paged pageSize (boundary prefix)))

            return selected, reads.ToArray()
        }

    /// What a bounded reader must return: the newest maxCount by recorded time, filtered by keep, oldest first.
    let expectedBounded (store: ReferenceDto array) (maxCount: int) (keep: ReferenceDto -> bool) =
        store
        |> Array.sortWith (fun left right ->
            match compare right.CreatedAt left.CreatedAt with
            | 0 -> compare right.ReferenceId left.ReferenceId
            | order -> order)
        |> Array.truncate (max maxCount 0)
        |> Array.filter keep
        |> Array.sortWith (fun left right ->
            match compare left.CreatedAt right.CreatedAt with
            | 0 -> compare left.ReferenceId right.ReferenceId
            | order -> order)

    let ids (references: ReferenceDto array) =
        references
        |> Array.map (fun referenceDto -> referenceDto.ReferenceId)

    /// Runs the latest-reader search over a simulated store ordered by stored text DESC.
    let latestRead (pageSize: int) (store: ReferenceDto array) (qualifies: ReferenceDto -> bool) =
        task {
            let reads = List<string>()

            let! newest = findNewestQualifyingReferenceAsync qualifies (pageSource reads "page" (paged pageSize (storedTextNewestFirst store)))

            return newest, reads.Count
        }

    /// The focused failing proof Issue #1237 asks for: bounded reads must return the newest References by recorded time,
    /// including within one second where the stored text misorders a whole second or a trimmed fraction.
    [<Test>]
    member _.BoundedSelectionReturnsTheNewestReferencesByRecordedTime() =
        task {
            let cases =
                [
                    "whole second against later fractions",
                    2,
                    [|
                        reference 1 second
                        reference 2 (at 100_000_000L)
                        reference 3 (at 120_000_000L)
                        reference 4 (at 200_000_000L)
                    |]
                    "trimmed fraction against a longer one",
                    1,
                    [|
                        reference 1 (at 123_456_000L)
                        reference 2 (at 123_456_100L)
                        reference 3 previousSecond
                    |]
                    "whole second and trimmed fraction",
                    3,
                    [|
                        reference 1 second
                        reference 2 (at 123_456_000L)
                        reference 3 (at 123_456_100L)
                        reference 4 (at 200_000_000L)
                        reference 5 previousSecond
                    |]
                    "boundary second below a newer second",
                    2,
                    [|
                        reference 1 nextSecond
                        reference 2 second
                        reference 3 (at 500_000_000L)
                        reference 4 previousSecond
                    |]
                    "no text prefix within one second",
                    2,
                    [|
                        reference 1 (at 150_000_000L)
                        reference 2 (at 200_000_000L)
                        reference 3 (at 120_000_000L)
                    |]
                    "different seconds",
                    2,
                    [|
                        reference 1 previousSecond
                        reference 2 second
                        reference 3 nextSecond
                    |]
                ]

            for name, maxCount, store in cases do
                let! selected, _ = boundedRead 2 store maxCount (fun _ -> true)
                let expected = expectedBounded store maxCount (fun _ -> true)

                Assert.That(
                    selected
                    |> Array.map (fun referenceDto -> storedTimestamp referenceDto.CreatedAt),
                    Is.EqualTo(
                        expected
                        |> Array.map (fun referenceDto -> storedTimestamp referenceDto.CreatedAt)
                    ),
                    $"MaxCount {maxCount}, {name}"
                )
        }

    /// Verifies empty, partial, and non-positive limits return what the top read found without a boundary read.
    [<Test>]
    member _.BoundedSelectionSkipsTheBoundaryReadWhenTheTopReadIsNotFull() =
        task {
            let store =
                [|
                    reference 1 second
                    reference 2 (at 100_000_000L)
                |]

            let! empty, emptyReads = boundedRead 2 Array.empty 2 (fun _ -> true)
            let! partial, partialReads = boundedRead 2 store 3 (fun _ -> true)
            let! zero, zeroReads = boundedRead 2 store 0 (fun _ -> true)
            let! negative, negativeReads = boundedRead 2 store -1 (fun _ -> true)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(empty, Is.Empty)
                    Assert.That(emptyReads, Is.EqualTo([| "top" |]))
                    Assert.That(ids partial, Is.EqualTo(ids (expectedBounded store 3 (fun _ -> true))))
                    Assert.That(partialReads, Is.EqualTo([| "top" |]))
                    Assert.That(zero, Is.Empty)
                    Assert.That(zeroReads, Is.EqualTo([| "top" |]))
                    Assert.That(negative, Is.Empty)
                    Assert.That(negativeReads, Is.EqualTo([| "top" |])))
            )
        }

    /// Verifies a boundary second with more matching References than a page is read across every continuation page.
    [<Test>]
    member _.BoundedSelectionReadsEveryPageOfTheBoundarySecond() =
        task {
            // Seven References in one second, the newest being a longer fraction that the stored text sorts last.
            let store =
                [|
                    reference 1 nextSecond
                    reference 2 second
                    reference 3 (at 100_000_000L)
                    reference 4 (at 200_000_000L)
                    reference 5 (at 300_000_000L)
                    reference 6 (at 400_000_000L)
                    reference 7 (at 900_000_000L)
                    reference 8 (at 900_000_001L)
                    reference 9 previousSecond
                |]

            let! selected, reads = boundedRead 2 store 2 (fun _ -> true)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(ids selected, Is.EqualTo(ids (expectedBounded store 2 (fun _ -> true))))

                    Assert.That(
                        ids selected,
                        Is.EqualTo(
                            ids [| reference 8 (at 900_000_001L)
                                   reference 1 nextSecond |]
                        )
                    )

                    Assert.That(reads |> Array.filter (fun read -> read = "top"), Has.Length.EqualTo(1))

                    Assert.That(
                        reads
                        |> Array.filter (fun read -> read = "boundary 2026-12-04T10:15:05"),
                        Has.Length.EqualTo(4)
                    ))
            )
        }

    /// Verifies a Reference read by both queries appears once, keeping its later-read state, and the keep filter runs after selection.
    [<Test>]
    member _.BoundedSelectionDeduplicatesAndFiltersAfterSelecting() =
        task {
            let reads = List<string>()
            let older = reference 1 second
            let newer = reference 2 (at 100_000_000L)
            let deletedNewer = { newer with DeletedAt = Some(at 500_000_000L) }

            let! selected =
                selectNewestReferencesAsync 2 isNotDeletedReference (pageSource reads "top" [ [| older; newer |] ]) (fun _ ->
                    pageSource reads "boundary" [ [| deletedNewer; older |] ])

            let! keptAll =
                selectNewestReferencesAsync
                    2
                    (fun _ -> true)
                    (pageSource reads "top" [ [| older; newer |] ])
                    (fun _ -> pageSource reads "boundary" [ [| newer; older |] ])

            Assert.Multiple(
                Action (fun () ->
                    // The deleted Reference still occupies one of the two newest slots, as it does in the SHA-256 reader today.
                    Assert.That(ids selected, Is.EqualTo([| older.ReferenceId |]))

                    Assert.That(
                        ids keptAll,
                        Is.EqualTo(
                            [|
                                older.ReferenceId
                                newer.ReferenceId
                            |]
                        )
                    ))
            )
        }

    /// Verifies rows the top read returned are never lost when the boundary read returns different rows, for example after a
    /// physical deletion between the two reads; the limit still fills from what was read, as a single read would have.
    [<Test>]
    member _.BoundedSelectionKeepsTopRowsTheBoundaryReadNoLongerReturns() =
        task {
            let reads = List<string>()
            let newestSave = reference 1 nextSecond
            let boundarySave = reference 2 second
            let createdBetweenReads = reference 3 (at 500_000_000L)
            let logicallyDeleted = { boundarySave with DeletedAt = Some(at 900_000_000L) }

            let select (boundaryRows: ReferenceDto array) =
                selectNewestReferencesAsync
                    2
                    (fun _ -> true)
                    (pageSource reads "top" [ [| newestSave; boundarySave |] ])
                    (fun _ -> pageSource reads "boundary" [ boundaryRows ])

            // The boundary Save was physically deleted after the top read, so the boundary read finds nothing.
            let! physicallyDeleted = select Array.empty
            // The boundary read returns a different, newer Reference from the same second instead.
            let! replaced = select [| createdBetweenReads |]
            // The boundary read returns the same Reference in a later state.
            let! updated = select [| logicallyDeleted |]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        ids physicallyDeleted,
                        Is.EqualTo(
                            [|
                                boundarySave.ReferenceId
                                newestSave.ReferenceId
                            |]
                        )
                    )

                    Assert.That(
                        ids replaced,
                        Is.EqualTo(
                            [|
                                createdBetweenReads.ReferenceId
                                newestSave.ReferenceId
                            |]
                        )
                    )

                    Assert.That(
                        ids updated,
                        Is.EqualTo(
                            [|
                                boundarySave.ReferenceId
                                newestSave.ReferenceId
                            |]
                        )
                    )

                    Assert.That(updated[0].DeletedAt, Is.EqualTo(logicallyDeleted.DeletedAt)))
            )
        }

    /// Verifies exact recorded-time ties break the same way whatever order the pages return them in, and callers get oldest first.
    [<Test>]
    member _.BoundedSelectionBreaksTiesDeterministicallyAndReturnsOldestFirst() =
        task {
            let tiedLow = reference 1 (at 100_000_000L)
            let tiedHigh = reference 2 (at 100_000_000L)
            let newest = reference 3 (at 200_000_000L)
            let reads = List<string>()

            let select (top: ReferenceDto array) (boundary: ReferenceDto array) =
                selectNewestReferencesAsync 2 (fun _ -> true) (pageSource reads "top" [ top ]) (fun _ -> pageSource reads "boundary" [ boundary ])

            let! first =
                select [| newest; tiedLow |] [|
                    tiedLow
                    tiedHigh
                    newest
                |]

            let! swapped =
                select [| newest; tiedHigh |] [|
                    newest
                    tiedHigh
                    tiedLow
                |]

            let! all =
                selectNewestReferencesAsync
                    5
                    (fun _ -> true)
                    (pageSource reads "top" [ [| newest; tiedHigh; tiedLow |] ])
                    (fun _ -> pageSource reads "unused" [])

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        ids first,
                        Is.EqualTo(
                            [|
                                tiedHigh.ReferenceId
                                newest.ReferenceId
                            |]
                        )
                    )

                    Assert.That(ids swapped, Is.EqualTo(ids first))

                    Assert.That(
                        ids all,
                        Is.EqualTo(
                            [|
                                tiedLow.ReferenceId
                                tiedHigh.ReferenceId
                                newest.ReferenceId
                            |]
                        )
                    )

                    Assert.That(reads, Does.Not.Contain("unused")))
            )
        }

    /// Verifies the latest readers return the newest qualifying Reference of the boundary second, not the first one the text order yields.
    [<Test>]
    member _.LatestSelectionReturnsTheNewestQualifyingReferenceInItsSecond() =
        task {
            let deleted (referenceDto: ReferenceDto) = { referenceDto with DeletedAt = Some nextSecond }

            let wholeSecond =
                [|
                    reference 1 second
                    reference 2 (at 100_000_000L)
                    reference 3 (at 120_000_000L)
                    reference 4 previousSecond
                |]

            let trimmed =
                [|
                    reference 1 (at 123_456_000L)
                    reference 2 (at 123_456_100L)
                    reference 3 previousSecond
                |]

            let newestDeleted =
                [|
                    reference 1 second
                    deleted (reference 2 (at 100_000_000L))
                    reference 3 (at 120_000_000L)
                |]

            let onlyOlderQualifies =
                [|
                    deleted (reference 1 second)
                    deleted (reference 2 (at 500_000_000L))
                    reference 3 previousSecond
                |]

            let tied =
                [|
                    reference 1 (at 100_000_000L)
                    reference 2 (at 100_000_000L)
                    reference 3 previousSecond
                |]

            let! fromWholeSecond, _ = latestRead 2 wholeSecond isNotDeletedReference
            let! fromTrimmed, _ = latestRead 2 trimmed isNotDeletedReference
            let! fromNewestDeleted, _ = latestRead 2 newestDeleted isNotDeletedReference
            let! fromOnlyOlder, _ = latestRead 2 onlyOlderQualifies isNotDeletedReference
            let! fromTied, _ = latestRead 1 tied isNotDeletedReference
            let! fromTiedReversed, _ = latestRead 1 (Array.rev tied) isNotDeletedReference
            let! fromEmpty, emptyReads = latestRead 2 Array.empty isNotDeletedReference

            let referenceId (referenceDto: ReferenceDto option) =
                referenceDto
                |> Option.map (fun referenceDto -> referenceDto.ReferenceId)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(referenceId fromWholeSecond, Is.EqualTo(Some (reference 3 second).ReferenceId))
                    Assert.That(referenceId fromTrimmed, Is.EqualTo(Some (reference 2 second).ReferenceId))
                    Assert.That(referenceId fromNewestDeleted, Is.EqualTo(Some (reference 3 second).ReferenceId))
                    Assert.That(referenceId fromOnlyOlder, Is.EqualTo(Some (reference 3 second).ReferenceId))
                    Assert.That(referenceId fromTied, Is.EqualTo(Some (reference 2 second).ReferenceId))
                    Assert.That(referenceId fromTiedReversed, Is.EqualTo(referenceId fromTied))
                    Assert.That(fromEmpty, Is.EqualTo(None))
                    Assert.That(emptyReads, Is.EqualTo(1)))
            )
        }

    /// Verifies the latest readers read a boundary second across every page and stop once an older second appears.
    [<Test>]
    member _.LatestSelectionReadsTheWholeBoundarySecondAndThenStops() =
        task {
            // Text order: 05Z, 05.9Z, 05.4Z, 05.3Z, 05.2Z, 05.1Z, 05.12Z, then the older seconds.
            let store =
                [|
                    reference 1 second
                    reference 2 (at 100_000_000L)
                    reference 3 (at 120_000_000L)
                    reference 4 (at 200_000_000L)
                    reference 5 (at 300_000_000L)
                    reference 6 (at 400_000_000L)
                    reference 7 (at 900_000_000L)
                    reference 8 previousSecond
                    reference 9 (previousSecond.Plus(Duration.FromSeconds(-1L)))
                    reference 10 (previousSecond.Plus(Duration.FromSeconds(-2L)))
                |]

            let! newest, pagesRead = latestRead 2 store isNotDeletedReference

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        newest
                        |> Option.map (fun referenceDto -> referenceDto.ReferenceId),
                        Is.EqualTo(Some (reference 7 second).ReferenceId)
                    )
                    // Seven boundary-second rows span pages 1 to 4; page 4 also holds the first older row, so page 5 is never read.
                    Assert.That(pagesRead, Is.EqualTo(4)))
            )
        }

    /// One mixed-type source finds each type's newest by recorded time, through a misordered boundary second, and stops
    /// reading once every type is settled; a type with no qualifying row reads the source to its end.
    [<Test>]
    member _.OneMixedQueryFindsTheNewestOfEachType() =
        task {
            let typed number referenceType createdAt = { reference number createdAt with ReferenceType = referenceType }

            let newestSave = typed 1 ReferenceType.Save (at 200_000_000L)
            let wholeSecondSave = typed 2 ReferenceType.Save second
            let newestCommit = typed 3 ReferenceType.Commit (at 120_000_000L)
            let olderCommit = typed 4 ReferenceType.Commit (at 100_000_000L)
            let deletedCheckpoint = { typed 5 ReferenceType.Checkpoint nextSecond with DeletedAt = Some nextSecond }
            let liveCheckpoint = typed 6 ReferenceType.Checkpoint previousSecond
            let olderSave = typed 7 ReferenceType.Save (previousSecond.Plus(Duration.FromSeconds(-1L)))
            let oldestSave = typed 8 ReferenceType.Save (previousSecond.Plus(Duration.FromSeconds(-2L)))

            let store =
                [|
                    newestSave
                    wholeSecondSave
                    newestCommit
                    olderCommit
                    deletedCheckpoint
                    liveCheckpoint
                    olderSave
                    oldestSave
                |]

            let read (referenceTypes: ReferenceType array) =
                task {
                    let reads = List<string>()

                    let! newest =
                        findNewestQualifyingReferenceOfEachTypeAsync
                            isNotDeletedReference
                            referenceTypes
                            (pageSource reads "page" (paged 2 (storedTextNewestFirst store)))

                    return
                        newest
                        |> Seq.map (fun pair -> pair.Key, pair.Value.ReferenceId)
                        |> Seq.sortBy fst
                        |> Seq.toArray,
                        reads.Count
                }

            let! all, allPages =
                read [| ReferenceType.Commit
                        ReferenceType.Checkpoint
                        ReferenceType.Save |]

            let! withMissingTag, missingPages =
                read [| ReferenceType.Save
                        ReferenceType.Tag |]

            let! none, nonePages = read Array.empty

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        all,
                        Is.EqualTo(
                            [|
                                ReferenceType.Commit, newestCommit.ReferenceId
                                ReferenceType.Checkpoint, liveCheckpoint.ReferenceId
                                ReferenceType.Save, newestSave.ReferenceId
                            |]
                            |> Array.sortBy fst
                        )
                    )
                    // The Checkpoint settles at the older-second row on page 4, which is the last page read.
                    Assert.That(allPages, Is.EqualTo(4))

                    Assert.That(
                        withMissingTag,
                        Is.EqualTo(
                            [|
                                ReferenceType.Save, newestSave.ReferenceId
                            |]
                        )
                    )

                    Assert.That(missingPages, Is.EqualTo(4))
                    Assert.That(none, Is.Empty)
                    Assert.That(nonePages, Is.EqualTo(0)))
            )
        }
