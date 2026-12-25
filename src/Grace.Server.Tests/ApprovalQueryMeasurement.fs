namespace Grace.Server.Tests

open Grace.Shared
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Diagnostics
open System.Text.Json
open System.Threading
open System.Text.Json.Nodes
open System.Net
open System.Threading.Tasks

/// Measures only the production ID query. The hosted test measures the HTTP route separately.
module internal ApprovalQueryMeasurement =
    /// Separate spending limits keep setup from consuming the cleanup allowance.
    type Budget = { Creates: float; Queries: float; Cleanup: float }

    /// A missing point read only settles a create explicitly rejected by Cosmos.
    type private CreateOutcome =
        | Unknown
        | Throttled
        | Created of string

    /// Require a dedicated, existing test container and a scoped resource token. Never use application credentials.
    let azureSettings () =
        /// Read benchmark-specific settings only.
        let setting name =
            let value = Environment.GetEnvironmentVariable("GRACE_APPROVAL_TEST_" + name)

            if String.IsNullOrWhiteSpace value then
                invalidOp $"Missing GRACE_APPROVAL_TEST_{name}."

            value

        let endpoint = Uri(setting "ENDPOINT")
        let database = setting "DATABASE"
        let container = setting "CONTAINER"
        let token = setting "RESOURCE_TOKEN"

        if
            endpoint.Scheme <> "https"
            || not (endpoint.Host.EndsWith(".documents.azure.com", StringComparison.OrdinalIgnoreCase))
            || not (database.Contains("test", StringComparison.OrdinalIgnoreCase))
            || setting "APPROVED_SCOPE"
               <> $"{endpoint.Host}/{database}/{container}"
            || not
                (
                    Uri
                        .UnescapeDataString(token)
                        .StartsWith("type=resource&", StringComparison.OrdinalIgnoreCase)
                )
        then
            invalidOp "Expected an approved Azure test scope and container resource token."

        /// Require explicit approved limits before starting any local seeding.
        let limit name =
            let value = Int32.Parse(setting name)
            if value <= 0 then invalidOp $"Invalid {name}."
            float value

        let budget = { Creates = limit "CREATE_RU"; Queries = limit "QUERY_RU"; Cleanup = limit "CLEANUP_RU" }

        // A container token cannot establish the account settings. Require the approved run metadata.
        let consistency = setting "CONSISTENCY"
        let throughput = setting "THROUGHPUT"
        TestContext.Out.WriteLine($"Approved scope={endpoint.Host}/{database}/{container} consistency={consistency} throughput={throughput}")

        /// Each client has its own session cache.
        let create () =
            let options = CosmosClientOptions(ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true, MaxRetryAttemptsOnRateLimitedRequests = 0)
            options.UseSystemTextJsonSerializerWithOptions <- Constants.JsonSerializerOptions
            new CosmosClient(endpoint.AbsoluteUri, token, options)

        create, database, container, budget

    /// Open both paths before seeding. No session token crosses clients.
    let warm (writer: Container) (reader: Container) =
        task {
            if Object.ReferenceEquals(writer.Database.Client, reader.Database.Client) then
                invalidOp "Separate clients required."

            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
            let! metadata = writer.ReadContainerAsync(cancellationToken = timeout.Token)
            let policy = Newtonsoft.Json.JsonConvert.SerializeObject(metadata.Resource.IndexingPolicy)
            TestContext.Out.WriteLine($"Indexing policy={policy}")
            let mutable ru = metadata.RequestCharge
            use pages = Grace.Actors.Services.approvalRequestIterator reader (Guid.NewGuid()) (Guid.NewGuid())

            while pages.HasMoreResults do
                let! page = pages.ReadNextAsync(timeout.Token)
                ru <- ru + page.RequestCharge
                Assert.That(page.Count, Is.Zero)

            TestContext.Out.WriteLine($"Warmup RU={ru}")
        }

    /// Retry only cleanup throttles, respecting the service delay and the shared cleanup deadline.
    let cleanupRetry (token: CancellationToken) (operation: unit -> Task<'T>) =
        let rec attempt remaining =
            task {
                token.ThrowIfCancellationRequested()

                try
                    return! operation ()
                with
                | :? CosmosException as error when
                    error.StatusCode = HttpStatusCode.TooManyRequests
                    && remaining > 0
                    ->
                    do! Task.Delay(error.RetryAfter.GetValueOrDefault(TimeSpan.FromMilliseconds 250.), token)
                    return! attempt (remaining - 1)
            }

        attempt 3

    /// Ignore only Cosmos-managed properties when reconciling an unacknowledged create.
    let stripMetadata (doc: JsonObject) =
        for name in
            [
                "_rid"
                "_self"
                "_etag"
                "_attachments"
                "_ts"
            ] do
            doc.Remove(name) |> ignore

    /// Require the complete original payload before using a recovered ETag.
    let ownsDocument expected actual =
        stripMetadata actual
        JsonNode.DeepEquals(expected, actual)

    /// Keep the initial failure even when cleanup or verification also fails.
    let raiseErrors (failure: exn option) (cleanup: seq<exn>) =
        let errors =
            Seq.append (Option.toList failure) cleanup
            |> Seq.toArray

        if errors.Length > 0 then raise (AggregateException(errors))

    /// Read only the two locally created requests, retaining the persisted Orleans envelope.
    let templates (source: Container) (repository: string) (pending: Guid) (finished: Guid) =
        task {
            let query =
                QueryDefinition("SELECT * FROM c WHERE c.PartitionKey=@repo AND c.PartitionKey2='ApprovalRequest'")
                    .WithParameter("@repo", repository)

            use iterator = source.GetItemQueryIterator<JsonElement>(query)
            let rows = Collections.Generic.Dictionary<Guid, string>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for row in page do
                    let key = Guid.Parse(row.GetProperty("PartitionKey3").GetString())
                    if key = pending || key = finished then rows.Add(key, row.GetRawText())

            return rows[pending], rows[finished]
        }

    /// Copy the hosted event shapes into a fresh Repository partition. Stop on any failed write or page.
    let run
        (container: Container)
        (reader: Container)
        (budget: Budget)
        (repository: string)
        (branch: Guid)
        (pending: Guid)
        (finished: Guid)
        (pendingJson: string, finishedJson: string)
        =
        task {
            let partition = Guid.NewGuid()
            let owned = Collections.Generic.Dictionary<Guid, string * PartitionKey * JsonObject * CreateOutcome>()
            let mutable creates, queries, deletes, reads = 0., 0., 0., 0.
            let mutable maxCreate, maxDelete, maxPage = 0., 0., 0.
            let mutable calibrated = false
            let mutable failure: exn option = None
            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 10.)
            TestContext.Progress.WriteLine($"Approval measurement partition={partition} provider={container.Database.Client.Endpoint.Host}")

            /// Bound setup and query work separately from mandatory cleanup.
            let checkBudget () =
                deadline.Token.ThrowIfCancellationRequested()

                if creates >= budget.Creates
                   || queries >= budget.Queries then
                    invalidOp "Measurement RU threshold reached."

            /// Reserve a reconciliation read, all outstanding deletes and a final empty query.
            /// Before both samples exist, allow 100 RU per point operation. Thereafter use the
            /// larger observed charge plus 25 percent and recompute before each attempted write.
            let requireAllowance writes queryPages =
                let point charge = if calibrated then charge * 1.25 else max 100. (charge * 1.25)
                let page = max 1. maxPage * 1.25
                let verification = max 100. (32. * page)

                let cleanup =
                    reads
                    + deletes
                    + float (owned.Count + writes) * point maxDelete
                    + 100.
                    + verification

                if creates + float writes * point maxCreate > budget.Creates
                   || queries + float queryPages * page > budget.Queries
                   || cleanup > budget.Cleanup then
                    invalidOp $"Insufficient measurement allowance for {writes} creates and {owned.Count + writes} deletes including verification."

            /// Record the intended document before sending the create, then retain the exact ETag.
            let insert (original: Guid) (json: string) =
                task {
                    checkBudget ()
                    requireAllowance 1 0
                    let key = Guid.NewGuid()

                    let copy =
                        json
                            .Replace(repository, string partition)
                            .Replace(original.ToString("N"), key.ToString("N"))
                            .Replace(string original, string key)

                    let doc = JsonNode.Parse(copy).AsObject()
                    stripMetadata doc

                    let itemId = doc[ "id" ].GetValue<string>()
                    let third = doc[ "PartitionKey3" ].GetValue<string>()

                    let pk =
                        PartitionKeyBuilder()
                            .Add(string partition)
                            .Add("ApprovalRequest")
                            .Add(third)
                            .Build()

                    owned.Add(key, (itemId, pk, doc, Unknown))

                    try
                        let! response = container.CreateItemAsync(doc, Nullable pk, cancellationToken = deadline.Token)
                        let clock = Stopwatch.StartNew()
                        owned[key] <- (itemId, pk, doc, Created response.ETag)
                        creates <- creates + response.RequestCharge
                        maxCreate <- max maxCreate response.RequestCharge
                        return key, clock
                    with
                    | :? CosmosException as ex when ex.StatusCode = HttpStatusCode.TooManyRequests ->
                        owned[key] <- (itemId, pk, doc, Throttled)
                        creates <- creates + ex.RequestCharge
                        return raise ex
                }

            /// Acknowledged writes use their create ETag. For an ambiguous create, first verify the exact document.
            let remove (token: CancellationToken) key =
                task {
                    let itemId, pk, doc, known = owned[key]

                    let! etag =
                        task {
                            match known with
                            | Created value -> return Some value
                            | Unknown
                            | Throttled ->
                                try
                                    let! found = cleanupRetry token (fun () -> container.ReadItemAsync<JsonObject>(itemId, pk, cancellationToken = token))
                                    reads <- reads + found.RequestCharge

                                    if not (ownsDocument doc found.Resource) then
                                        invalidOp $"Ownership mismatch for {itemId}."

                                    return Some found.ETag
                                with
                                | :? CosmosException as error when
                                    known = Throttled
                                    && error.StatusCode = HttpStatusCode.NotFound
                                    ->
                                    reads <- reads + error.RequestCharge
                                    return None
                        }

                    match etag with
                    | None -> ()
                    | Some value ->
                        if String.IsNullOrWhiteSpace value then invalidOp $"Missing ETag for {itemId}."
                        let options = ItemRequestOptions(IfMatchEtag = value)
                        let! response = cleanupRetry token (fun () -> container.DeleteItemAsync<obj>(itemId, pk, options, token))
                        deletes <- deletes + response.RequestCharge
                        maxDelete <- max maxDelete response.RequestCharge

                    owned.Remove key |> ignore
                }

            try
                for count in [ 0; 200; 1400 ] do
                    while owned.Count < count do
                        let! _ = insert finished finishedJson
                        ()

                    let! marker, clock = insert pending pendingJson
                    let mutable visible = false
                    let mutable attempt = 0

                    while not visible && attempt < 5 do
                        if attempt > 0 then do! Task.Delay(250, deadline.Token)
                        attempt <- attempt + 1
                        let ids = ResizeArray<Guid>()
                        let mutable pages = 0
                        let mutable charge = 0.
                        use iterator = Grace.Actors.Services.approvalRequestIterator reader partition branch

                        while iterator.HasMoreResults do
                            checkBudget ()
                            if pages = 32 then invalidOp "Exceeded 32 pages per observation."
                            let! page = iterator.ReadNextAsync(deadline.Token)
                            let elapsed = clock.ElapsedMilliseconds
                            pages <- pages + 1
                            charge <- charge + page.RequestCharge
                            queries <- queries + page.RequestCharge
                            maxPage <- max maxPage page.RequestCharge

                            for row in page do
                                let id = Guid.Parse row.id
                                ids.Add id

                                if id = marker && not visible then
                                    visible <- true
                                    TestContext.Out.WriteLine($"Write acknowledgement to first page containing new ID={elapsed} ms")

                            TestContext.Out.WriteLine($"finished={count} attempt={attempt} page={pages} rows={page.Count} RU={page.RequestCharge}")

                        TestContext.Out.WriteLine($"finished={count} attempt={attempt} pages={pages} rows={ids.Count} queryRU={charge}")
                        if visible then Assert.That(ids, Is.EquivalentTo(owned.Keys))

                    Assert.That(visible, Is.True)
                    do! remove deadline.Token marker

                    if count = 0 then
                        let pendingCreate, pendingDelete = creates, deletes
                        let! sample, _ = insert finished finishedJson
                        do! remove deadline.Token sample

                        TestContext.Out.WriteLine(
                            $"Pending createRU={pendingCreate} deleteRU={pendingDelete}. Finished createRU={creates - pendingCreate} deleteRU={deletes - pendingDelete}"
                        )

                        calibrated <- true
                        // Two remaining markers plus 1,400 finished documents. Each size permits five 32-page observations.
                        requireAllowance 1402 (2 * 5 * 32)
            with
            | ex -> failure <- Some ex

            use cleanup = new CancellationTokenSource(TimeSpan.FromMinutes 10.)
            let errors = ResizeArray<exn>()

            for key in owned.Keys |> Seq.toArray do
                if not cleanup.IsCancellationRequested
                   && reads + deletes < budget.Cleanup then
                    try
                        do! remove cleanup.Token key
                    with
                    | ex -> errors.Add(InvalidOperationException($"Cleanup failed for {key}", ex))

            if owned.Count > 0 then
                for key in owned.Keys do
                    let itemId, _, _, _ = owned[key]
                    TestContext.Error.WriteLine($"Unresolved partition={partition} key={key} id={itemId}")

                errors.Add(InvalidOperationException($"Unresolved writes: {owned.Count}."))

            try
                use remaining = Grace.Actors.Services.approvalRequestIterator container partition branch

                while remaining.HasMoreResults do
                    if reads + deletes >= budget.Cleanup then
                        invalidOp "Cleanup RU threshold reached."

                    let! page = remaining.ReadNextAsync(cleanup.Token)
                    reads <- reads + page.RequestCharge
                    Assert.That(page.Count, Is.Zero)
            with
            | ex -> errors.Add ex

            TestContext.Out.WriteLine(
                $"Reported createRU={creates}/{budget.Creates} queryRU={queries}/{budget.Queries} deleteRU={deletes} cleanupReadRU={reads} cleanupLimit={budget.Cleanup}"
            )

            raiseErrors failure errors
        }
