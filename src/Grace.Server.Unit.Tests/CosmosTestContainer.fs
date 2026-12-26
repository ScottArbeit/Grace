namespace Grace.Server.Unit.Tests

open Microsoft.Azure.Cosmos
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Threading
open System.Threading.Tasks

/// One fixed page of query results, as the Cosmos SDK hands it to a reader. A page with more after it carries a
/// continuation token.
type RecordingCosmosFeedResponse<'T>(rows: 'T array, continuationToken: string) =
    inherit FeedResponse<'T>()
    override _.ContinuationToken = continuationToken
    override _.Count = rows.Length
    override _.IndexMetrics = String.Empty
    override _.GetEnumerator() = (rows :> seq<'T>).GetEnumerator()
    override _.Headers = Headers()
    override _.Resource = rows :> seq<'T>
    override _.StatusCode = HttpStatusCode.OK
    override _.Diagnostics = null

/// Serves predetermined pages in order; it evaluates no query. A page that is an exception fails that read.
type RecordingCosmosFeedIterator<'T>(pages: Result<'T array, exn> list) =
    inherit FeedIterator<'T>()
    let remaining = Queue<Result<'T array, exn>>(pages)

    /// The pages read so far, including a read that failed.
    member val Reads = 0 with get, set

    override _.HasMoreResults = remaining.Count > 0

    override this.ReadNextAsync(_cancellationToken: CancellationToken) =
        this.Reads <- this.Reads + 1

        match remaining.Dequeue() with
        | Ok rows ->
            let continuationToken = if remaining.Count > 0 then "more" else null
            Task.FromResult(new RecordingCosmosFeedResponse<'T>(rows, continuationToken) :> FeedResponse<'T>)
        | Error ex -> Task.FromException<FeedResponse<'T>>(ex)

/// A Cosmos container stand-in that records every QueryDefinition it receives and answers with predetermined pages, or
/// a failed read. Every member the tests don't use throws.
type RecordingCosmosContainer(answer: QueryDefinition -> Result<obj array, exn> list) =
    inherit Container()
    let received = List<QueryDefinition>()
    let iterators = List<obj>()
    let pageRequests = List<string * Nullable<int>>()
    let notUsed () : 'a = raise (NotSupportedException("Not used by these tests."))

    /// The query definitions received, in order: one per query iterator opened.
    member _.Received = received

    /// The continuation token and page size each query iterator was opened with, in order.
    member _.PageRequests = pageRequests

    /// The pages read across every query iterator opened.
    member _.PagesRead =
        iterators
        |> Seq.sumBy (fun iterator ->
            iterator
                .GetType()
                .GetProperty("Reads")
                .GetValue(iterator)
            :?> int)

    override _.GetItemQueryIterator<'T>(queryDefinition: QueryDefinition, continuationToken: string, requestOptions: QueryRequestOptions) : FeedIterator<'T> =
        received.Add(queryDefinition)

        pageRequests.Add((continuationToken, (if isNull requestOptions then Nullable() else requestOptions.MaxItemCount)))

        let pages =
            answer queryDefinition
            |> List.map (Result.map (Array.map (fun row -> row :?> 'T)))

        let iterator = new RecordingCosmosFeedIterator<'T>(pages)
        iterators.Add(box iterator)
        iterator :> FeedIterator<'T>

    override _.GetItemQueryIterator<'T>(_queryText: string, _continuationToken: string, _requestOptions: QueryRequestOptions) : FeedIterator<'T> = notUsed ()

    override _.GetItemQueryIterator<'T>
        (
            _feedRange: FeedRange,
            _queryDefinition: QueryDefinition,
            _continuationToken: string,
            _requestOptions: QueryRequestOptions
        ) : FeedIterator<'T> =
        notUsed ()

    override _.Id = notUsed ()
    override _.Database = notUsed ()
    override _.Conflicts = notUsed ()
    override _.Scripts = notUsed ()
    override _.ReadContainerAsync(_requestOptions: ContainerRequestOptions, _cancellationToken: CancellationToken) = notUsed ()
    override _.ReadContainerStreamAsync(_requestOptions: ContainerRequestOptions, _cancellationToken: CancellationToken) = notUsed ()

    override _.ReplaceContainerAsync(_properties: ContainerProperties, _requestOptions: ContainerRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.ReplaceContainerStreamAsync(_properties: ContainerProperties, _requestOptions: ContainerRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.DeleteContainerAsync(_requestOptions: ContainerRequestOptions, _cancellationToken: CancellationToken) = notUsed ()
    override _.DeleteContainerStreamAsync(_requestOptions: ContainerRequestOptions, _cancellationToken: CancellationToken) = notUsed ()
    override _.ReadThroughputAsync(_cancellationToken: CancellationToken) : Task<Nullable<int>> = notUsed ()
    override _.ReadThroughputAsync(_requestOptions: RequestOptions, _cancellationToken: CancellationToken) : Task<ThroughputResponse> = notUsed ()

    override _.ReplaceThroughputAsync(_throughput: int, _requestOptions: RequestOptions, _cancellationToken: CancellationToken) : Task<ThroughputResponse> =
        notUsed ()

    override _.ReplaceThroughputAsync
        (
            _throughput: ThroughputProperties,
            _requestOptions: RequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<ThroughputResponse> =
        notUsed ()

    override _.CreateItemStreamAsync(_stream: Stream, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.CreateItemAsync<'T>
        (
            _item: 'T,
            _partitionKey: Nullable<PartitionKey>,
            _requestOptions: ItemRequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<ItemResponse<'T>> =
        notUsed ()

    override _.ReadItemStreamAsync(_id: string, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.ReadItemAsync<'T>
        (
            _id: string,
            _partitionKey: PartitionKey,
            _requestOptions: ItemRequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<ItemResponse<'T>> =
        notUsed ()

    override _.UpsertItemStreamAsync(_stream: Stream, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.UpsertItemAsync<'T>
        (
            _item: 'T,
            _partitionKey: Nullable<PartitionKey>,
            _requestOptions: ItemRequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<ItemResponse<'T>> =
        notUsed ()

    override _.ReplaceItemStreamAsync
        (
            _stream: Stream,
            _id: string,
            _partitionKey: PartitionKey,
            _requestOptions: ItemRequestOptions,
            _cancellationToken: CancellationToken
        ) =
        notUsed ()

    override _.ReplaceItemAsync<'T>
        (
            _item: 'T,
            _id: string,
            _partitionKey: Nullable<PartitionKey>,
            _requestOptions: ItemRequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<ItemResponse<'T>> =
        notUsed ()

    override _.ReadManyItemsStreamAsync
        (
            _items: IReadOnlyList<struct (string * PartitionKey)>,
            _requestOptions: ReadManyRequestOptions,
            _cancellationToken: CancellationToken
        ) =
        notUsed ()

    override _.ReadManyItemsAsync<'T>
        (
            _items: IReadOnlyList<struct (string * PartitionKey)>,
            _requestOptions: ReadManyRequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<FeedResponse<'T>> =
        notUsed ()

    override _.PatchItemAsync<'T>
        (
            _id: string,
            _partitionKey: PartitionKey,
            _patchOperations: IReadOnlyList<PatchOperation>,
            _requestOptions: PatchItemRequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<ItemResponse<'T>> =
        notUsed ()

    override _.PatchItemStreamAsync
        (
            _id: string,
            _partitionKey: PartitionKey,
            _patchOperations: IReadOnlyList<PatchOperation>,
            _requestOptions: PatchItemRequestOptions,
            _cancellationToken: CancellationToken
        ) =
        notUsed ()

    override _.DeleteItemStreamAsync(_id: string, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.DeleteItemAsync<'T>
        (
            _id: string,
            _partitionKey: PartitionKey,
            _requestOptions: ItemRequestOptions,
            _cancellationToken: CancellationToken
        ) : Task<ItemResponse<'T>> =
        notUsed ()

    override _.GetItemQueryStreamIterator(_queryDefinition: QueryDefinition, _continuationToken: string, _requestOptions: QueryRequestOptions) : FeedIterator =
        notUsed ()

    override _.GetItemQueryStreamIterator(_queryText: string, _continuationToken: string, _requestOptions: QueryRequestOptions) : FeedIterator = notUsed ()

    override _.GetItemQueryStreamIterator
        (
            _feedRange: FeedRange,
            _queryDefinition: QueryDefinition,
            _continuationToken: string,
            _requestOptions: QueryRequestOptions
        ) : FeedIterator =
        notUsed ()

    override _.GetItemLinqQueryable<'T>
        (
            _allowSynchronousQueryExecution: bool,
            _continuationToken: string,
            _requestOptions: QueryRequestOptions,
            _linqSerializerOptions: CosmosLinqSerializerOptions
        ) : Linq.IOrderedQueryable<'T> =
        notUsed ()

    override _.GetChangeFeedProcessorBuilder<'T>(_processorName: string, _onChanges: Container.ChangesHandler<'T>) : ChangeFeedProcessorBuilder = notUsed ()

    override _.GetChangeFeedEstimatorBuilder
        (
            _processorName: string,
            _estimationDelegate: Container.ChangesEstimationHandler,
            _estimationPeriod: Nullable<TimeSpan>
        ) : ChangeFeedProcessorBuilder =
        notUsed ()

    override _.GetChangeFeedEstimator(_processorName: string, _leaseContainer: Container) : ChangeFeedEstimator = notUsed ()
    override _.CreateTransactionalBatch(_partitionKey: PartitionKey) : TransactionalBatch = notUsed ()
    override _.GetFeedRangesAsync(_cancellationToken: CancellationToken) : Task<IReadOnlyList<FeedRange>> = notUsed ()

    override _.GetChangeFeedStreamIterator(_startFrom: ChangeFeedStartFrom, _mode: ChangeFeedMode, _requestOptions: ChangeFeedRequestOptions) : FeedIterator =
        notUsed ()

    override _.GetChangeFeedIterator<'T>(_startFrom: ChangeFeedStartFrom, _mode: ChangeFeedMode, _requestOptions: ChangeFeedRequestOptions) : FeedIterator<'T> =
        notUsed ()

    override _.GetChangeFeedProcessorBuilder<'T>(_processorName: string, _onChanges: Container.ChangeFeedHandler<'T>) : ChangeFeedProcessorBuilder = notUsed ()

    override _.GetChangeFeedProcessorBuilderWithManualCheckpoint<'T>
        (
            _processorName: string,
            _onChanges: Container.ChangeFeedHandlerWithManualCheckpoint<'T>
        ) : ChangeFeedProcessorBuilder =
        notUsed ()

    override _.GetChangeFeedProcessorBuilder(_processorName: string, _onChanges: Container.ChangeFeedStreamHandler) : ChangeFeedProcessorBuilder = notUsed ()

    override _.GetChangeFeedProcessorBuilderWithManualCheckpoint
        (
            _processorName: string,
            _onChanges: Container.ChangeFeedStreamHandlerWithManualCheckpoint
        ) : ChangeFeedProcessorBuilder =
        notUsed ()

/// One stored grain record as a Cosmos query sees it: its two partition keys, and its State as JSON.
type StoredCosmosRecord = { PartitionKey: string; GrainType: string; State: string }

/// A Cosmos container stand-in that returns every stored record in the partition and of the grain type a query names, one
/// record per page. Rows are read by the Cosmos serializer Grace configures, so they hold what Cosmos would return.
type StoredRecordCosmosContainer(records: unit -> StoredCosmosRecord list) =
    inherit RecordingCosmosContainer(fun _ -> [])

    /// When set, how many pages a query on stored records returns before a read fails.
    member val FailAfterPages: int option = None with get, set

    override this.GetItemQueryIterator<'T>
        (
            queryDefinition: QueryDefinition,
            _continuationToken: string,
            _requestOptions: QueryRequestOptions
        ) : FeedIterator<'T> =
        this.Received.Add queryDefinition

        let parameters =
            queryDefinition.GetQueryParameters()
            |> Seq.map (fun struct (name, value) -> name, string value)
            |> Map.ofSeq

        let read (record: StoredCosmosRecord) =
            use stream = new MemoryStream(Text.Encoding.UTF8.GetBytes $"[{{\"State\":{record.State}}}]")
            Grace.Server.Tests.ActorTestHarness.cosmosSerializer.FromStream<'T array> stream

        // A Branch's own Reference queries aren't what these tests are about, so they find nothing.
        let pages =
            if parameters.Values
               |> Seq.contains Grace.Actors.Constants.StateName.Reference then
                []
            elif parameters.Count <> 2 then
                raise (NotSupportedException $"This stand-in can't evaluate: {queryDefinition.QueryText}")
            else
                let rows =
                    records ()
                    |> List.filter (fun record ->
                        record.PartitionKey = parameters["@partitionKey"]
                        && record.GrainType = parameters["@grainType"])
                    |> List.map (read >> Ok)

                match this.FailAfterPages with
                | Some pageCount ->
                    (rows |> List.truncate pageCount)
                    @ [
                        Error(CosmosException("The page could not be read.", HttpStatusCode.ServiceUnavailable, 0, String.Empty, 0.0) :> exn)
                    ]
                | None -> rows

        new RecordingCosmosFeedIterator<'T>(pages) :> FeedIterator<'T>
