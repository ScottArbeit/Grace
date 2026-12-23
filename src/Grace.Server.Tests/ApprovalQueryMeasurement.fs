namespace Grace.Server.Tests

open Grace.Shared
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Diagnostics
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Measures only the production ID query. The hosted test measures the HTTP route separately.
module internal ApprovalQueryMeasurement =
    /// Require a dedicated, existing test container and a scoped resource token. Never use application credentials.
    let azureClient () =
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

        let options = CosmosClientOptions(ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true, MaxRetryAttemptsOnRateLimitedRequests = 0)
        options.UseSystemTextJsonSerializerWithOptions <- Constants.JsonSerializerOptions
        let client = new CosmosClient(endpoint.AbsoluteUri, token, options)
        client, client.GetContainer(database, container)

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
    let run (container: Container) (repository: string) (branch: Guid) (pending: Guid) (finished: Guid) (pendingJson: string, finishedJson: string) =
        task {
            let partition = Guid.NewGuid()
            let owned = Collections.Generic.Dictionary<Guid, string * PartitionKey * string>()
            let mutable spent = 0.
            let mutable failure: exn option = None
            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 10.)
            TestContext.Progress.WriteLine($"Approval measurement partition={partition} provider={container.Database.Client.Endpoint.Host}")

            /// Bound setup and query work separately from mandatory cleanup.
            let checkBudget () =
                deadline.Token.ThrowIfCancellationRequested()

                if spent >= 30000. then
                    invalidOp "Measurement reached the 30000 RU stop threshold."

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

                    let doc =
                        System
                            .Text
                            .Json
                            .Nodes
                            .JsonNode
                            .Parse(copy)
                            .AsObject()

                    for name in
                        [
                            "_rid"
                            "_self"
                            "_etag"
                            "_attachments"
                            "_ts"
                        ] do
                        doc.Remove(name) |> ignore

                    let itemId = doc[ "id" ].GetValue<string>()
                    let third = doc[ "PartitionKey3" ].GetValue<string>()

                    let pk =
                        PartitionKeyBuilder()
                            .Add(string partition)
                            .Add("ApprovalRequest")
                            .Add(third)
                            .Build()

                    let! response = container.CreateItemAsync(doc, Nullable pk, cancellationToken = deadline.Token)
                    let clock = Stopwatch.StartNew()
                    owned.Add(key, (itemId, pk, response.ETag))
                    spent <- spent + response.RequestCharge
                    return key, clock
                }

            /// A changed item no longer belongs exclusively to this run.
            let remove key =
                task {
                    let itemId, pk, etag = owned[key]
                    let! response = container.DeleteItemAsync<obj>(itemId, pk, ItemRequestOptions(IfMatchEtag = etag))
                    owned.Remove key |> ignore
                    spent <- spent + response.RequestCharge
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
                        use iterator = Grace.Actors.Services.approvalRequestIterator container partition branch

                        while iterator.HasMoreResults do
                            checkBudget ()
                            if pages = 32 then invalidOp "Exceeded 32 pages per observation."
                            let! page = iterator.ReadNextAsync(deadline.Token)
                            let elapsed = clock.ElapsedMilliseconds
                            pages <- pages + 1
                            charge <- charge + page.RequestCharge
                            spent <- spent + page.RequestCharge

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
                    do! remove marker
            with
            | ex -> failure <- Some ex

            for key in owned.Keys |> Seq.toArray do
                try
                    do! remove key
                with
                | ex -> TestContext.Error.WriteLine($"Cleanup failed for {key}: {ex.GetType().Name}")

            Assert.That(owned.Count, Is.Zero)
            use remaining = Grace.Actors.Services.approvalRequestIterator container partition branch

            while remaining.HasMoreResults do
                let! page = remaining.ReadNextAsync()
                Assert.That(page.Count, Is.Zero)

            TestContext.Out.WriteLine($"Removed measurement partition rows. Setup, observation and delete RU={spent}")

            match failure with
            | Some ex -> raise ex
            | None -> ()
        }
