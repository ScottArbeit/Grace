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
            let owned = Collections.Generic.Dictionary<Guid, string * PartitionKey * JsonObject * string option>()
            let mutable creates, queries, deletes, reads = 0., 0., 0., 0.
            let mutable failure: exn option = None
            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 10.)
            TestContext.Progress.WriteLine($"Approval measurement partition={partition} provider={container.Database.Client.Endpoint.Host}")

            /// Bound setup and query work separately from mandatory cleanup.
            let checkBudget () =
                deadline.Token.ThrowIfCancellationRequested()

                if creates >= budget.Creates
                   || queries >= budget.Queries then
                    invalidOp "Measurement RU threshold reached."

            /// Create only, recording the exact ETag before any later check can fail.
            let insert (original: Guid) (json: string) =
                task {
                    checkBudget ()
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

                    owned.Add(key, (itemId, pk, doc, None))
                    let! response = container.CreateItemAsync(doc, Nullable pk, cancellationToken = deadline.Token)
                    let clock = Stopwatch.StartNew()
                    owned[key] <- (itemId, pk, doc, Some response.ETag)
                    creates <- creates + response.RequestCharge
                    return key, clock
                }

            /// Acknowledged writes use their create ETag. For an ambiguous create, first verify the exact document.
            let remove (token: CancellationToken) key =
                task {
                    let itemId, pk, doc, known = owned[key]

                    let! etag =
                        task {
                            match known with
                            | Some value -> return value
                            | None ->
                                let! found = cleanupRetry token (fun () -> container.ReadItemAsync<JsonObject>(itemId, pk, cancellationToken = token))
                                reads <- reads + found.RequestCharge

                                if not (ownsDocument doc found.Resource) then
                                    invalidOp $"Ownership mismatch for {itemId}."

                                return found.ETag
                        }

                    if String.IsNullOrWhiteSpace etag then invalidOp $"Missing ETag for {itemId}."
                    let options = ItemRequestOptions(IfMatchEtag = etag)
                    let! response = cleanupRetry token (fun () -> container.DeleteItemAsync<obj>(itemId, pk, options, token))
                    owned.Remove key |> ignore
                    deletes <- deletes + response.RequestCharge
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
                        TestContext.Out.WriteLine($"Calibration createRU={creates} deleteRU={deletes}")

                        if creates * 1403. > budget.Creates
                           || deletes * 1403. > budget.Cleanup then
                            invalidOp "Calibration exceeds approved create or cleanup allowance."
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
