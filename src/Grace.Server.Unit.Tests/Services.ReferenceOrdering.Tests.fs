namespace Grace.Server.Unit.Tests

open Grace.Actors.Services
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Reference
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
                ]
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
        let queries = referenceQueries ()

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
                    "getLatestReference"
                    "getLatestReferenceByReferenceTypes"
                    "getLatestReferenceByType"
                    "getLatestPromotion"
                |]
            )
        )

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

    /// Verifies the partition, grain, and filter paths each Reference query uses still exist in the stored Reference document.
    [<Test>]
    member _.ReferenceQueriesKeepPartitionScopeAndFilterOnStoredProperties() =
        let document = storedReferenceDocument ()
        let queries = referenceQueries ()

        Assert.Multiple(
            Action (fun () ->
                for query in queries do
                    Assert.That(query.QueryText, Does.Contain("c.PartitionKey = @partitionKey"), $"{query.FunctionName} must stay in one partition.")
                    Assert.That(query.QueryText, Does.Contain("c.GrainType = @grainType"), $"{query.FunctionName} must stay on Reference documents.")

                    Assert.That(
                        query.QueryText,
                        Does.Contain("STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)"),
                        $"{query.FunctionName} must stay on one branch."
                    )

                    for path in
                        Regex.Matches(query.QueryText, @"c\.State\[0\][\w\.\[\]]*")
                        |> Seq.map (fun m -> m.Value)
                        |> Seq.distinct do
                        Assert.That((tryResolve document path).IsSome, Is.True, $"{query.FunctionName} reads {path}, which must exist in the stored document."))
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

    /// Characterizes the edge Issue #1237 asks about: ordinal order of the stored text, which Cosmos ORDER BY uses for strings,
    /// is chronological only when neither value's text is a prefix of the other's. A whole second, or a fraction whose trailing
    /// zeros were trimmed, sorts after every later value that extends its text.
    [<Test>]
    member _.StoredTimestampTextOrdersChronologicallyOnlyWhenNeitherValueIsATextPrefix() =
        let second = Instant.FromUtc(2026, 12, 4, 10, 15, 5)
        let at (nanoseconds: int64) = second.PlusNanoseconds(nanoseconds)

        /// Compares the stored text of an earlier and a later instant the way Cosmos compares strings.
        let storedOrder (earlier: Instant) (later: Instant) = Math.Sign(String.CompareOrdinal(storedTimestamp earlier, storedTimestamp later))

        /// Selects the newest values the way a TOP n ORDER BY ... DESC query does over the stored text.
        let topByStoredText count (instants: Instant list) =
            instants
            |> List.sortByDescending storedTimestamp
            |> List.truncate count

        let sameSecond =
            [
                second
                at 100_000_000L
                at 120_000_000L
                at 200_000_000L
            ]

        Assert.Multiple(
            Action (fun () ->
                // No text prefix: ordinal order matches time order.
                Assert.That(storedOrder (at 120_000_000L) (at 200_000_000L), Is.EqualTo(-1))
                Assert.That(storedOrder (at 150_000_000L) (at 200_000_000L), Is.EqualTo(-1))
                Assert.That(storedOrder second (second.Plus(Duration.FromSeconds(1L))), Is.EqualTo(-1))

                // Text prefix: the earlier value sorts after the later one.
                Assert.That(storedOrder second (at 100_000_000L), Is.EqualTo(1))
                Assert.That(storedOrder (at 100_000_000L) (at 120_000_000L), Is.EqualTo(1))
                Assert.That(storedOrder (at 123_456_000L) (at 123_456_100L), Is.EqualTo(1))

                // A bounded newest-first query over the stored text keeps the oldest value and drops a newer one.
                Assert.That(topByStoredText 2 sameSecond, Is.EqualTo([ second; at 200_000_000L ])))
        )
