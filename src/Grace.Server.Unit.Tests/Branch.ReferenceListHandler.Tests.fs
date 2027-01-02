namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Services
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Types
open Grace.Types.Common
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Reflection
open System.Security.Claims
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// One fixed page of query results, as the Cosmos SDK hands it to a reader. A page with more after it carries a
/// continuation token.
type FixedFeedResponse<'T>(rows: 'T array, continuationToken: string) =
    inherit FeedResponse<'T>()
    override _.ContinuationToken = continuationToken
    override _.Count = rows.Length
    override _.IndexMetrics = String.Empty
    override _.GetEnumerator() = (rows :> seq<'T>).GetEnumerator()
    override _.Headers = Headers()
    override _.Resource = rows :> seq<'T>
    override _.StatusCode = HttpStatusCode.OK
    override _.Diagnostics = null

/// Serves predetermined pages in order and reports each page it serves; it evaluates no query. A continuation token is
/// the number of rows served before it, and `skipped` is how many the token this iterator was opened with stands for.
type FixedFeedIterator<'T>(pages: 'T array list, skipped: int, onRead: unit -> unit) =
    inherit FeedIterator<'T>()
    let remaining = Queue<'T array>(pages)
    let mutable served = skipped
    override _.HasMoreResults = remaining.Count > 0

    override _.ReadNextAsync(_cancellationToken: CancellationToken) =
        onRead ()
        let rows = remaining.Dequeue()
        served <- served + rows.Length
        Task.FromResult(new FixedFeedResponse<'T>(rows, (if remaining.Count > 0 then $"{served}" else null)) :> FeedResponse<'T>)

/// A Cosmos container stand-in that records every QueryDefinition it receives, with its request options and how many
/// pages were read from it, and answers with predetermined pages. Every member the Reference paths don't use throws.
type RecordingReferenceContainer(answer: QueryDefinition -> QueryRequestOptions -> obj array list) =
    inherit Container()
    let gate = obj ()
    let received = List<QueryDefinition>()
    let receivedOptions = List<QueryRequestOptions>()
    let pagesRead = List<int>()
    let notUsed () : 'a = raise (NotSupportedException("Not used by the reference-list witness."))

    /// The query definitions received, in order.
    member _.Received = lock gate (fun () -> received.ToArray())

    /// The request options each query was opened with, in the order the queries were received.
    member _.ReceivedOptions = lock gate (fun () -> receivedOptions.ToArray())

    /// How many pages were read from each query, in the order the queries were received.
    member _.PagesRead = lock gate (fun () -> pagesRead.ToArray())

    override _.GetItemQueryIterator<'T>(queryDefinition: QueryDefinition, continuationToken: string, requestOptions: QueryRequestOptions) : FeedIterator<'T> =
        let index =
            lock gate (fun () ->
                received.Add(queryDefinition)
                receivedOptions.Add(requestOptions)
                pagesRead.Add(0)
                received.Count - 1)

        let pages =
            answer queryDefinition requestOptions
            |> List.map (Array.map (fun row -> row :?> 'T))

        // A continued query answers with the rows after its token, in pages of the size it was reopened with.
        let skipped = if isNull continuationToken then 0 else int continuationToken

        let pages =
            if skipped = 0 then
                pages
            else
                let rows = pages |> Array.concat |> Array.skip skipped

                rows |> Array.chunkBySize (max 1 pages.Head.Length) |> Array.toList

        new FixedFeedIterator<'T>(pages, skipped, (fun () -> lock gate (fun () -> pagesRead[index] <- pagesRead[index] + 1))) :> FeedIterator<'T>

    override _.GetItemQueryIterator<'T>(_queryText: string, _continuationToken: string, _requestOptions: QueryRequestOptions) : FeedIterator<'T> = notUsed ()

    override _.GetItemQueryIterator<'T>
        (_feedRange: FeedRange, _queryDefinition: QueryDefinition, _continuationToken: string, _requestOptions: QueryRequestOptions)
        : FeedIterator<'T> =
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
        (_throughput: ThroughputProperties, _requestOptions: RequestOptions, _cancellationToken: CancellationToken)
        : Task<ThroughputResponse> =
        notUsed ()

    override _.CreateItemStreamAsync(_stream: Stream, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.CreateItemAsync<'T>
        (_item: 'T, _partitionKey: Nullable<PartitionKey>, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken)
        : Task<ItemResponse<'T>> =
        notUsed ()

    override _.ReadItemStreamAsync(_id: string, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.ReadItemAsync<'T>
        (_id: string, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken)
        : Task<ItemResponse<'T>> =
        notUsed ()

    override _.UpsertItemStreamAsync(_stream: Stream, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken) =
        notUsed ()

    override _.UpsertItemAsync<'T>
        (_item: 'T, _partitionKey: Nullable<PartitionKey>, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken)
        : Task<ItemResponse<'T>> =
        notUsed ()

    override _.ReplaceItemStreamAsync
        (_stream: Stream, _id: string, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken)
        =
        notUsed ()

    override _.ReplaceItemAsync<'T>
        (_item: 'T, _id: string, _partitionKey: Nullable<PartitionKey>, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken)
        : Task<ItemResponse<'T>> =
        notUsed ()

    override _.ReadManyItemsStreamAsync
        (_items: IReadOnlyList<struct (string * PartitionKey)>, _requestOptions: ReadManyRequestOptions, _cancellationToken: CancellationToken)
        =
        notUsed ()

    override _.ReadManyItemsAsync<'T>
        (_items: IReadOnlyList<struct (string * PartitionKey)>, _requestOptions: ReadManyRequestOptions, _cancellationToken: CancellationToken)
        : Task<FeedResponse<'T>> =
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
        (_id: string, _partitionKey: PartitionKey, _requestOptions: ItemRequestOptions, _cancellationToken: CancellationToken)
        : Task<ItemResponse<'T>> =
        notUsed ()

    override _.GetItemQueryStreamIterator(_queryDefinition: QueryDefinition, _continuationToken: string, _requestOptions: QueryRequestOptions) : FeedIterator =
        notUsed ()

    override _.GetItemQueryStreamIterator(_queryText: string, _continuationToken: string, _requestOptions: QueryRequestOptions) : FeedIterator = notUsed ()

    override _.GetItemQueryStreamIterator
        (_feedRange: FeedRange, _queryDefinition: QueryDefinition, _continuationToken: string, _requestOptions: QueryRequestOptions)
        : FeedIterator =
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
        (_processorName: string, _estimationDelegate: Container.ChangesEstimationHandler, _estimationPeriod: Nullable<TimeSpan>)
        : ChangeFeedProcessorBuilder =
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
        (_processorName: string, _onChanges: Container.ChangeFeedHandlerWithManualCheckpoint<'T>)
        : ChangeFeedProcessorBuilder =
        notUsed ()

    override _.GetChangeFeedProcessorBuilder(_processorName: string, _onChanges: Container.ChangeFeedStreamHandler) : ChangeFeedProcessorBuilder = notUsed ()

    override _.GetChangeFeedProcessorBuilderWithManualCheckpoint
        (_processorName: string, _onChanges: Container.ChangeFeedStreamHandlerWithManualCheckpoint)
        : ChangeFeedProcessorBuilder =
        notUsed ()

/// A Branch grain stand-in: only Get, which the reference-list handlers call, returns a value; every other member throws.
type FixedBranchActor(branchDto: Branch.BranchDto, grainContext: IGrainContext) =
    let notUsed () : 'a = raise (NotSupportedException("Not used by the reference-list witness."))

    interface IGrainBase with
        member _.GrainContext = grainContext

    interface IBranchActor with
        member _.Get _ = Task.FromResult branchDto
        member _.IsLiveInScope _ _ _ _ = notUsed ()
        member _.IsPublicDefault _ _ _ _ = notUsed ()
        member _.Exists _ = notUsed ()
        member _.GetEvents _ = notUsed ()
        member _.GetLatestCommit _ = notUsed ()
        member _.GetLatestPromotion _ = notUsed ()
        member _.PublishPromotionSet(_, _, _, _, _, _) = notUsed ()
        member _.RevealPromotion(_, _, _, _) = notUsed ()
        member _.GetParentBranch _ = notUsed ()
        member _.Handle _ _ = notUsed ()
        member _.HandleWithDirectoryPermissions _ _ _ = notUsed ()
        member _.IsDeleted _ = notUsed ()
        member _.MarkForRecompute _ = notUsed ()
        member _.ReceiveReminderAsync _ = notUsed ()
        member _.ScheduleReminderAsync _ _ _ _ = notUsed ()

/// Both roots are readable, but one root's recursive listing is unavailable.
type BranchHashReadProxy() =
    inherit DispatchProxy()

    member val Root = DirectoryVersion.DirectoryVersionDto.Default with get, set
    member val EmptyListing = false with get, set
    /// A DirectoryVersion below the root that the recursive listing also returns.
    member val Nested: DirectoryVersion.DirectoryVersionDto option = None with get, set

    override this.Invoke(methodInfo, _) =
        match methodInfo.Name with
        | "GetPathPermissions" -> box (Task.FromResult<PathPermission list> [])
        | "Get" -> box (Task.FromResult this.Root)
        | "GetRecursiveSize" -> box (Task.FromResult 4096L)
        | "GetDiff" ->
            let result: Result<Grace.Types.Diff.DiffDto, GraceError> = Ok { Grace.Types.Diff.DiffDto.Default with HasDifferences = true }
            box (Task.FromResult(Some result))
        | "GetRecursiveDirectoryVersions" ->
            let listing =
                if this.EmptyListing then
                    [||]
                else
                    Array.append [| this.Root |] (Option.toArray this.Nested)

            box (Task.FromResult(Orleans.Concurrency.Immutable listing))
        | other -> failwith $"Unexpected hash lookup call {other}."

/// Supplies the fixed Branch and any roots configured for hash lookup.
type FixedBranchGrainFactory() =
    inherit DispatchProxy()

    member val Actor: obj = null with get, set
    member val Roots = Dictionary<Guid, IDirectoryVersionActor>()
    member val RequestedKeys = List<Guid>() with get, set

    override this.Invoke(methodInfo, arguments) =
        if
            methodInfo.Name = "GetGrain"
            && methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IBranchActor>
            && arguments.Length > 0
            && (arguments[0] :? Guid)
        then
            this.RequestedKeys.Add(arguments[0] :?> Guid)
            this.Actor
        elif
            methodInfo.Name = "GetGrain"
            && methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IDirectoryVersionActor>
        then
            box this.Roots[arguments[0] :?> Guid]
        elif
            methodInfo.Name = "GetGrain"
            && methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IDiffActor>
        then
            box (DispatchProxy.Create<IDiffActor, BranchHashReadProxy>())
        elif
            methodInfo.Name = "GetGrain"
            && methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IRepositoryPermissionActor>
        then
            box (DispatchProxy.Create<IRepositoryPermissionActor, BranchHashReadProxy>())
        else
            raise (NotSupportedException($"IGrainFactory.{methodInfo.Name} is not used by the reference-list witness."))

/// Runs the real Branch reference-list and hash lookup handlers over fixed Cosmos pages, inside a child process of this test assembly
/// (see Program.fs). Pointing Grace.Actors' process-wide context at stand-ins loads Grace.Shared's Azure settings once per
/// process, so it must not happen in the process that runs the other tests.
module BranchReferenceListHandlerChild =

    /// The first argument that sends Program.main here.
    [<Literal>]
    let Command = "branch-reference-list-handler"

    let ownerId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000001237")
    let organizationId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000002237")
    let repositoryId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000003237")
    let branchId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000004237")

    /// The boundary second, and the stored-text prefix the bounded reader must send for it.
    let boundarySecond = Instant.FromUtc(2026, 12, 4, 10, 15, 5)
    let boundaryPrefix = "2026-12-04T10:15:05"

    // N is in a newer second. W, F, and G share the boundary second; W is on the whole second, so its stored text
    // ("…05Z") sorts above F ("…05.1Z") and G ("…05.5Z") even though it is older than both.
    let newer = Guid.Parse("00000000-0000-4000-8000-00000000000a")
    let whole = Guid.Parse("00000000-0000-4000-8000-00000000000b")
    let tenth = Guid.Parse("00000000-0000-4000-8000-00000000000c")
    let half = Guid.Parse("00000000-0000-4000-8000-00000000000d")

    /// The caller the handler runs as.
    let callerUserId = "branch-reference-list-caller"

    /// #638's visible Reference window reads TOP max(32, MaxCount) newest References and filters them, rather than TOP
    /// MaxCount. The literal is the window's first read, stated here rather than read from Branch.Server.
    let visibleWindowScanLimit (maxCount: int) = max 32 maxCount

    /// References in the boundary second that the caller can't see: contributor-owned and private to another user. Their
    /// times are .61s to .91s, so their stored text ("…05.61Z" and so on) sorts above W's fractional neighbours but below
    /// W ("…05Z"). With them, the TOP read is full at the visible window's limit, and still stops before G (…05.5Z).
    let hiddenRows (count: int) =
        [|
            for index in 0 .. count - 1 ->
                Guid.Parse($"00000000-0000-4000-8000-0000000001{index:x2}"), boundarySecond.PlusNanoseconds((610L + int64 index * 10L) * 1_000_000L)
        |]

    /// One Reference document's c.State projection, serialized and read back with Grace's JsonSerializerOptions, the
    /// options the Cosmos client uses.
    let storedReferenceRow referenceType text directoryId (rootHash: string) (properties: Dictionary<string, string>) (referenceId: Guid) (timestamp: Instant) =
        let created: Reference.ReferenceEvent =
            {
                Event =
                    Reference.ReferenceEventType.Created(
                        referenceId,
                        ownerId,
                        organizationId,
                        repositoryId,
                        branchId,
                        directoryId,
                        rootHash,
                        rootHash,
                        referenceType,
                        text,
                        Seq.empty,
                        System.Text.Json.Serialization.Skippable.Skip
                    )
                Metadata =
                    {
                        Timestamp = timestamp
                        CorrelationId = "branch-reference-list-handler"
                        Principal = "branch-reference-list-handler"
                        ClientType = None
                        Properties = properties
                    }
            }

        let json = JsonSerializer.Serialize({| State = [| created |] |}, Constants.JsonSerializerOptions)
        JsonSerializer.Deserialize<ReferenceEventValue>(json, Constants.JsonSerializerOptions)

    /// Hash lookups include several Saves of the same root.
    let storedRootRow = storedReferenceRow ReferenceType.Save "Issue 1237 handler witness"

    /// Reference-list cases share one root.
    let storedRowWith referenceType text =
        storedReferenceRow
            referenceType
            text
            (Guid.Parse("00000000-0000-4000-8000-0000000000ff"))
            "0000000000000000000000000000000000000000000000000000000000001237"

    /// The stored facts of a Reference the caller can't see: private and contributor-owned, created by another user.
    let hiddenProperties () =
        let properties = Dictionary<string, string>()
        properties["InheritedVisibility"] <- "Private"
        properties["InheritedOwnership"] <- "ContributorOwned"
        properties["InheritedCreatorUserId"] <- "another-contributor"
        properties

    /// A hash prefix that two visible roots share.
    [<Literal>]
    let AmbiguousPrefix = "aaaaaaaaaaaa"

    /// A hash prefix that only a hidden Reference's root has.
    [<Literal>]
    let HiddenPrefix = "bbbbbbbbbbbb"

    /// A hash prefix that one visible root and one hidden Reference's root share.
    [<Literal>]
    let VisibleAndHiddenPrefix = "cccccccccccc"

    /// A hash prefix that no root has.
    [<Literal>]
    let MissingPrefix = "dddddddddddd"

    /// The visible root under VisibleAndHiddenPrefix, and the hidden root beside it.
    let visibleSharedRoot = Guid.Parse("00000000-0000-4000-8000-00000000001c")
    let hiddenSharedRoot = Guid.Parse("00000000-0000-4000-8000-00000000002c")

    /// A hash prefix that only a DirectoryVersion below two visible roots has.
    [<Literal>]
    let NestedPrefix = "eeeeeeeeeeee"

    /// The Rebase Reference and the merged Save name the same content.
    let rebasedHash = String.replicate 64 "f"
    let previousHash = String.replicate 64 "9"
    let previousId = Guid.Parse("00000000-0000-4000-8000-000000000099")

    /// The nested DirectoryVersion, and the older and newer roots that contain it.
    let nestedDirectoryVersionId = Guid.Parse("00000000-0000-4000-8000-00000000003c")
    let olderOwningRoot = Guid.Parse("00000000-0000-4000-8000-00000000004c")
    let newerOwningRoot = Guid.Parse("00000000-0000-4000-8000-00000000005c")

    /// The visible References the TOP page holds at one MaxCount: N, then W at MaxCount 2; W alone at MaxCount 1.
    let visibleTopRows (maxCount: int) = if maxCount = 1 then 1 else 2

    /// Fixed pages: the TOP page holds what an ordinal ORDER BY on the stored text would return for TOP max(32, MaxCount),
    /// and the boundary page holds every row in W's second. At MaxCount 2 the TOP page is N, then W, then hidden rows; at
    /// MaxCount 1 there is no N, so the newest second is the boundary second itself and the TOP page is W, then hidden
    /// rows. The hidden rows fill the TOP page to the visible window's limit, so it is full and G is still beyond it.
    /// Nothing here evaluates TOP, ORDER BY, or STARTSWITH.
    let answer referenceType (maxCount: int) (queryDefinition: QueryDefinition) : obj array list =
        let storedRow = storedRowWith referenceType "Issue 1237 handler witness"
        let row referenceId (timestamp: Instant) = box (storedRow (Dictionary()) referenceId timestamp)

        let hidden =
            hiddenRows (visibleWindowScanLimit maxCount - visibleTopRows maxCount)
            |> Array.map (fun (referenceId, timestamp) -> box (storedRow (hiddenProperties ()) referenceId timestamp))

        // Stored text sorts the hidden rows newest first, as their times are.
        let hiddenByStoredTextDescending = Array.rev hidden

        if queryDefinition.QueryText.Contains("STARTSWITH", StringComparison.Ordinal) then
            [
                Array.append
                    hiddenByStoredTextDescending
                    [|
                        row half (boundarySecond.PlusNanoseconds(500_000_000L))
                        row tenth (boundarySecond.PlusNanoseconds(100_000_000L))
                        row whole boundarySecond
                    |]
            ]
        elif maxCount = 1 then
            [ Array.append [| row whole boundarySecond |] hiddenByStoredTextDescending ]
        else
            [
                Array.append
                    [|
                        row newer (boundarySecond.Plus(Duration.FromMilliseconds(1300L)))
                        row whole boundarySecond
                    |]
                    hiddenByStoredTextDescending
            ]

    /// Every permission check is decided: the caller is denied administration.
    [<Literal>]
    let DecidedChecks = "decided"

    /// Every permission check fails to run, on another contributor's private Branch, so the first is the one that decides whether the Branch is observable.
    [<Literal>]
    let UnavailableBranchChecks = "unavailable-branch"

    /// Every permission check fails to run on a Repository-owned Branch, which is observable without one, so the first is for the Reference window.
    [<Literal>]
    let UnavailableReferenceChecks = "unavailable-references"

    /// Every permission check fails to run on a Branch whose References are all public, so no answer needs one.
    [<Literal>]
    let UnavailableChecksOnPublicBranch = "unavailable-public-branch"

    /// Checks are decided, and every Reference is gone from storage after the first query, as when a Save expires.
    [<Literal>]
    let EveryReferenceExpires = "every-reference-expires"

    /// Checks are decided, and only the older root that contains the nested DirectoryVersion loses its Reference after the
    /// first query.
    [<Literal>]
    let OlderOwnerExpires = "older-owner-expires"

    /// The same, but only the newer root loses its Reference.
    [<Literal>]
    let NewerOwnerExpires = "newer-owner-expires"

    /// The permission evaluator throws, as it would for a bug, on a Branch whose References are all public.
    [<Literal>]
    let BrokenChecksOnPublicBranch = "broken-public-branch"

    /// The failure a permission check that could not run reports.
    let unavailableCheck = TimeoutException("branch-reference-list permission store detail")

    /// Calls one real handler with a synthetic, ordinary caller through a request pipeline that runs the step Startup
    /// registers ahead of the endpoints, and returns what it wrote.
    let invokeAsync (route: string) (maxCount: int) (evaluation: string) (selector: string) =
        task {
            use activity = new Diagnostics.Activity("branch-reference-list-handler")
            activity.Start() |> ignore
            let correlationId = "branch-reference-list-handler"

            // #638's visible-Reference filter asks whether the caller has RepositoryAdmin or a Branch-scope role; this
            // caller has neither. References with no inherited visibility stay public and the filter keeps every one.
            let denied = Decided(Authorization.Denied "The test caller has no Repository administration.")

            let evaluator =
                { new IGracePermissionEvaluator with
                    member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route check in direct handler."
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected caller visibility check in direct handler."
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."

                    member _.CheckAsync(_, _, _, _) =
                        match evaluation with
                        | DecidedChecks
                        | EveryReferenceExpires
                        | OlderOwnerExpires
                        | NewerOwnerExpires -> Task.FromResult denied
                        | BrokenChecksOnPublicBranch -> raise (InvalidOperationException "The permission evaluator has a bug.")
                        | UnavailableBranchChecks
                        | UnavailableChecksOnPublicBranch
                        | UnavailableReferenceChecks -> Task.FromResult(CouldNotEvaluate unavailableCheck)
                        | other -> failwith $"Unknown evaluation {other}."
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                    .AddSingleton<IBranchScopeRoleReader>(
                        { new IBranchScopeRoleReader with
                            member _.ReadCandidatesAsync(_, _, _) = Task.FromResult Set.empty
                            member _.ReadAssignmentsAsync(_, _) = Task.FromResult []
                        }
                    )
                    .BuildServiceProvider()

            let parameters = Parameters.Branch.GetReferencesParameters()
            parameters.OwnerId <- $"{ownerId}"
            parameters.OrganizationId <- $"{organizationId}"
            parameters.RepositoryId <- $"{repositoryId}"
            parameters.BranchId <- $"{branchId}"
            parameters.MaxCount <- maxCount
            parameters.CorrelationId <- correlationId

            if route = "/branch/getTags" && selector <> String.Empty then
                parameters.TagName <- selector

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Request.Method <- "POST"
            context.Request.Path <- PathString route
            context.Request.ContentType <- "application/json"

            let request =
                match route with
                | "/diff/getDiffByBlake3Hash" -> box {| Blake3Hash1 = selector; Blake3Hash2 = previousHash; CorrelationId = correlationId |}
                | "/branch/getVersion"
                | "/branch/getRecursiveSize"
                | "/branch/listContents" ->
                    box
                        {|
                            OwnerId = parameters.OwnerId
                            OrganizationId = parameters.OrganizationId
                            RepositoryId = parameters.RepositoryId
                            BranchId = parameters.BranchId
                            CorrelationId = correlationId
                            Sha256Hash = if selector.StartsWith("blake3:") then String.Empty else selector
                            Blake3Hash = if selector.StartsWith("blake3:") then selector.Substring(7) else String.Empty
                        |}
                | _ -> box parameters

            context.Request.Body <- new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(request, Constants.JsonSerializerOptions))
            context.Response.Body <- new MemoryStream()
            context.Items[Constants.CorrelationId] <- correlationId

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = $"{ownerId}"
                    OrganizationId = organizationId
                    OrganizationIdString = $"{organizationId}"
                    RepositoryId = repositoryId
                    RepositoryIdString = $"{repositoryId}"
                    BranchId = branchId
                    BranchIdString = $"{branchId}"
                    CorrelationId = correlationId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim(PrincipalMapper.GraceUserIdClaim, callerUserId) ], "test"))

            let handler =
                match route with
                | "/diff/getDiffByBlake3Hash" ->
                    let reads: Grace.Server.DirectoryVersion.ReachabilityReads =
                        {
                            CallerUserId = None
                            ReadParents = fun _ -> failwith "Expected a visible root"
                            ScanReferences =
                                fun ids _ visit ->
                                    ids
                                    |> Array.map (fun id ->
                                        { Reference.ReferenceDto.Default with ReferenceId = Guid.NewGuid(); BranchId = branchId; DirectoryId = id })
                                    |> visit
                            ConfirmPath = fun row -> Task.FromResult(List.contains row.DirectoryId [ tenth; half; previousId ])
                            HasRepositoryAdministration = fun () -> failwith "Expected public References"
                            BranchScopeCandidates = fun () -> failwith "Expected public References"
                        }

                    Grace.Server.DirectoryVersion.bindRequestReachability context repositoryId reads (DirectoryVersionReachabilityWork())
                    |> ignore

                    Grace.Server.Diff.GetDiffByBlake3Hash
                | "/branch/getReferences" -> Grace.Server.Branch.GetReferences
                | "/branch/getSaves" -> Grace.Server.Branch.GetSaves
                | "/branch/getTags" -> Grace.Server.Branch.GetTags
                | "/branch/getVersion" -> Grace.Server.Branch.GetVersion
                | "/branch/listContents" -> Grace.Server.Branch.ListContents
                | "/branch/getRecursiveSize" -> Grace.Server.Branch.GetRecursiveSize
                | other -> failwith $"Unknown route {other}."

            let pipeline = ApplicationBuilder(services)

            pipeline.Use(Grace.Server.Security.AuthorizationMiddleware.answerUnavailableVisibilityChecks)
            |> ignore

            pipeline.Run(RequestDelegate(fun context -> handler (fun ctx -> Task.FromResult(Some ctx)) context :> Task))
            do! pipeline.Build().Invoke(context)
            let body = Encoding.UTF8.GetString((context.Response.Body :?> MemoryStream).ToArray())
            return context.Response.StatusCode, body
        }

    /// Runs one route at one MaxCount with one evaluation mode and prints its outcome as one base64 JSON line. Returns
    /// the process exit code.
    let run (route: string) (maxCount: int) (evaluation: string) (selector: string) =
        try
            // Services reads the logger factory when it first loads, so this comes before anything touches it.
            Grace.Actors.Context.setLoggerFactory NullLoggerFactory.Instance
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            let factory = DispatchProxy.Create<IGrainFactory, FixedBranchGrainFactory>()

            let answerQuery =
                match route with
                | "/diff/getDiffByBlake3Hash" ->
                    /// Return the stored creation event for each matching visible root.
                    let stored id hash =
                        let node = DirectoryVersion.CreateWithHashes id ownerId organizationId repositoryId "." hash hash (List()) (List()) 0L

                        let created: DirectoryVersion.DirectoryVersionEvent =
                            { Event = DirectoryVersion.DirectoryVersionEventType.Created node; Metadata = EventMetadata.New "rebase" "test" }

                        box (DirectoryVersionEventValue(State = [| created |]))

                    fun (query: QueryDefinition) ->
                        let prefix =
                            query.GetQueryParameters()
                            |> Seq.pick (fun struct (name, value) -> if name = "@hashPrefix" then Some(string value) else None)

                        if prefix = previousHash then
                            [ [| stored previousId previousHash |] ]
                        elif prefix = rebasedHash then
                            [ [| stored tenth rebasedHash |] ]
                        elif prefix = rebasedHash.Substring(0, 12) then
                            [
                                [| stored tenth rebasedHash; stored half (prefix + String.replicate 52 "1") |]
                            ]
                        else
                            failwith $"Unexpected hash {prefix}"
                | "/branch/getVersion"
                | "/branch/getRecursiveSize"
                | "/branch/listContents" ->
                    Utilities.memoryCache.CreateRepositoryIdEntry ownerId organizationId repositoryId Constants.MemoryCache.Exists
                    Utilities.memoryCache.CreateBranchIdEntry branchId Constants.MemoryCache.Exists

                    /// Pair a visible Reference with its current root and a fixed recursive response.
                    let rootWithRow storedRow properties prefix id referenceId timestamp suffix empty =
                        let hash = prefix + String.replicate 52 suffix
                        let node = DirectoryVersion.CreateWithHashes id ownerId organizationId repositoryId "." hash hash (List()) (List()) 0L
                        let actor = DispatchProxy.Create<IDirectoryVersionActor, BranchHashReadProxy>()
                        (actor :?> BranchHashReadProxy).Root <- { DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = node }
                        (actor :?> BranchHashReadProxy).EmptyListing <- empty

                        (factory :?> FixedBranchGrainFactory).Roots.Add(id, actor)

                        id, hash, box (storedRow id hash properties referenceId timestamp)

                    let rootWith = rootWithRow storedRootRow
                    let visible prefix = rootWith (Dictionary()) prefix
                    let hidden prefix = rootWith (hiddenProperties ()) prefix

                    let nested =
                        let hash = NestedPrefix + String.replicate 52 "8"

                        { DirectoryVersion.DirectoryVersionDto.Default with
                            DirectoryVersion =
                                DirectoryVersion.CreateWithHashes
                                    nestedDirectoryVersionId
                                    ownerId
                                    organizationId
                                    repositoryId
                                    "src"
                                    hash
                                    hash
                                    (List())
                                    (List())
                                    0L
                        }

                    let nestedActor = DispatchProxy.Create<IDirectoryVersionActor, BranchHashReadProxy>()
                    (nestedActor :?> BranchHashReadProxy).Root <- nested

                    (factory :?> FixedBranchGrainFactory).Roots.Add(nestedDirectoryVersionId, nestedActor)

                    /// A visible root that contains the nested DirectoryVersion.
                    let owning id timestamp suffix =
                        let row = visible "ffffffffffff" id (Guid.NewGuid()) timestamp suffix false

                        ((factory :?> FixedBranchGrainFactory).Roots[id] :?> BranchHashReadProxy).Nested <- Some nested

                        row

                    let publicRows =
                        [|
                            visible AmbiguousPrefix tenth (Guid.NewGuid()) (boundarySecond.PlusNanoseconds 1L) "1" true
                            visible AmbiguousPrefix half (Guid.NewGuid()) boundarySecond "2" false
                            visible VisibleAndHiddenPrefix visibleSharedRoot whole boundarySecond "4" false
                            let hash = VisibleAndHiddenPrefix + String.replicate 52 "4"
                            visibleSharedRoot, hash, box (storedRootRow visibleSharedRoot hash (Dictionary()) newer boundarySecond)

                            visibleSharedRoot,
                            hash,
                            box (storedRootRow visibleSharedRoot hash (Dictionary()) half (boundarySecond.Minus(Duration.FromSeconds 1L)))

                            owning olderOwningRoot (boundarySecond.Minus(Duration.FromSeconds 2L)) "6"
                            owning newerOwningRoot (boundarySecond.Minus(Duration.FromSeconds 1L)) "7"
                        |]

                    let hiddenRows =
                        [|
                            hidden HiddenPrefix (Guid.NewGuid()) (Guid.NewGuid()) boundarySecond "3" false
                            let hash = VisibleAndHiddenPrefix + String.replicate 52 "4"
                            visibleSharedRoot, hash, box (storedRootRow visibleSharedRoot hash (hiddenProperties ()) tenth (boundarySecond.PlusNanoseconds 1L))
                            hidden VisibleAndHiddenPrefix hiddenSharedRoot (Guid.NewGuid()) boundarySecond "5" false
                        |]

                    let rows =
                        if
                            selector = "blake3:" + rebasedHash
                            || selector = "blake3:" + rebasedHash.Substring(0, 12)
                        then
                            let prefix = rebasedHash.Substring(0, 12)
                            let parentId = Guid.NewGuid()
                            let rebase = storedReferenceRow ReferenceType.Rebase "Rebase"

                            [|
                                rootWithRow rebase (Dictionary()) prefix parentId (Guid.NewGuid()) (boundarySecond.PlusNanoseconds 1L) "f" false
                                parentId, rebasedHash, box (storedRootRow parentId rebasedHash (Dictionary()) (Guid.NewGuid()) boundarySecond)
                                if selector = "blake3:" + prefix then
                                    visible prefix (Guid.NewGuid()) (Guid.NewGuid()) boundarySecond "1" false
                            |]
                        elif
                            evaluation = UnavailableChecksOnPublicBranch
                            || evaluation = BrokenChecksOnPublicBranch
                        then
                            publicRows
                        else
                            Array.append publicRows hiddenRows

                    // Use the same nodes for the stored event queries and the recursive actor listings.
                    let nodes =
                        (factory :?> FixedBranchGrainFactory).Roots.Values
                        |> Seq.map (fun actor -> actor :?> BranchHashReadProxy)

                    fun (queryDefinition: QueryDefinition) ->
                        let parameters =
                            queryDefinition.GetQueryParameters()
                            |> Seq.map (fun struct (name, value) -> name, string value)
                            |> Map.ofSeq

                        /// Collect the numbered parameters of a batched lookup.
                        let batch (prefix: string) =
                            parameters
                            |> Map.toSeq
                            |> Seq.choose (fun (name, value) ->
                                if
                                    name.StartsWith(prefix, StringComparison.Ordinal)
                                    && (Int32.TryParse(name.Substring(prefix.Length)) |> fst)
                                then
                                    Some value
                                else
                                    None)
                            |> Set.ofSeq

                        let children = batch "@child"

                        match parameters.TryFind "@hashPrefix" with
                        | Some prefix ->
                            let byBlake3 = queryDefinition.QueryText.Contains(".Blake3Hash", StringComparison.Ordinal)

                            nodes
                            |> Seq.choose (fun actor ->
                                let node = actor.Root.DirectoryVersion
                                let hash = if byBlake3 then node.Blake3Hash else node.Sha256Hash

                                if hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
                                    let created: DirectoryVersion.DirectoryVersionEvent =
                                        {
                                            Event = DirectoryVersion.DirectoryVersionEventType.Created node
                                            Metadata = EventMetadata.New "recursive-size" "test"
                                        }

                                    Some(box (DirectoryVersionEventValue(State = [| created |])))
                                else
                                    None)
                            |> Seq.toArray
                            |> List.singleton
                        | None when not children.IsEmpty ->
                            nodes
                            |> Seq.choose (fun actor ->
                                match actor.Nested with
                                | Some child when children.Contains(string child.DirectoryVersion.DirectoryVersionId) ->
                                    Some(box (string actor.Root.DirectoryVersion.DirectoryVersionId))
                                | _ -> None)
                            |> Seq.toArray
                            |> List.singleton
                        | None ->
                            let roots = batch "@directory"
                            let owner = parameters.TryFind "@directoryVersionId"

                            let prefixes =
                                [ "@sha256Hash"; "@blake3Hash" ]
                                |> List.choose (fun name -> parameters.TryFind name)

                            /// Expire References only when the handler rechecks ownership after reading the trees.
                            let isStored id =
                                match owner, evaluation with
                                | Some _, EveryReferenceExpires -> false
                                | Some _, OlderOwnerExpires -> id <> olderOwningRoot
                                | Some _, NewerOwnerExpires -> id <> newerOwningRoot
                                | _ -> true

                            rows
                            |> Array.choose (fun (id: Guid, hash: string, row) ->
                                if
                                    isStored id
                                    && (roots.IsEmpty || roots.Contains(string id))
                                    && (owner |> Option.forall ((=) (string id)))
                                    && (prefixes
                                        |> List.forall (fun prefix -> hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                                then
                                    Some row
                                else
                                    None)
                            |> List.singleton
                | "/branch/getTags" when selector <> String.Empty ->
                    // The newest duplicate is private. The visible match is on the continuation page.
                    let tag = storedRowWith ReferenceType.Tag "Release-Blue"

                    fun _ ->
                        [
                            [|
                                box (tag (hiddenProperties ()) newer (boundarySecond.Plus(Duration.FromSeconds 1L)))
                            |]
                            [| box (tag (Dictionary()) whole boundarySecond) |]
                        ]
                | "/branch/getTags" -> answer ReferenceType.Tag maxCount
                | _ -> answer ReferenceType.Save maxCount

            let container = RecordingReferenceContainer(fun queryDefinition _ -> answerQuery queryDefinition)

            let branchDto =
                { Branch.BranchDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; BranchId = branchId }

            // The Branch-check failure needs a Branch whose visibility takes a check: another contributor's private one.
            let branchDto =
                if evaluation = UnavailableBranchChecks then
                    { branchDto with
                        Visibility = Grace.Types.Visibility.ResourceVisibility.Private
                        Ownership = Grace.Types.Visibility.ResourceOwnership.ContributorOwned
                        UserId = Grace.Types.Common.UserId "another-contributor"
                    }
                else
                    branchDto

            let grainContext = DispatchProxy.Create<IGrainContext, PhysicalDeletionTestGrainProxy>()
            (factory :?> FixedBranchGrainFactory).Actor <- box (FixedBranchActor(branchDto, grainContext))

            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
            Grace.Actors.Context.setCosmosContainer container
            Grace.Actors.Context.setOrleansClient factory

            let status, body = (invokeAsync route maxCount evaluation selector).GetAwaiter().GetResult()

            let queries =
                container.Received
                |> Seq.map (fun queryDefinition ->
                    {|
                        Text = queryDefinition.QueryText
                        Parameters =
                            queryDefinition.GetQueryParameters()
                            |> Seq.map (fun struct (name, value) -> {| Name = name; Value = $"{value}" |})
                            |> Seq.toArray
                    |})
                |> Seq.toArray

            let outcome =
                {|
                    Status = status
                    Body = body
                    Queries = queries
                    GrainKeys =
                        (factory :?> FixedBranchGrainFactory).RequestedKeys
                        |> Seq.map string
                        |> Seq.toArray
                |}

            Console.WriteLine(
                "OUTCOME "
                + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(outcome)))
            )

            0
        with ex ->
            Console.WriteLine($"ERROR {ex}")
            2

/// Runs the Branch reference-list and hash lookup handlers over fixed Cosmos pages, in a child process of this test
/// assembly. The pages are predetermined, so this checks the queries the handler sends and what it does with the rows
/// that come back; it does not check how Cosmos evaluates TOP, ORDER BY, or STARTSWITH, or its string ordering.
[<NonParallelizable>]
type BranchReferenceListHandlerTests() =

    /// Run a handler with a Tag name or hash prefix in a child process and return its parsed outcome.
    let runWithSelector (route: string) (maxCount: int) (evaluation: string) (selector: string) =
        let startInfo = Diagnostics.ProcessStartInfo("dotnet")
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true

        startInfo.ArgumentList.Add(typeof<BranchReferenceListHandlerTests>.Assembly.Location)

        startInfo.ArgumentList.Add(BranchReferenceListHandlerChild.Command)
        startInfo.ArgumentList.Add(route)
        startInfo.ArgumentList.Add($"{maxCount}")
        startInfo.ArgumentList.Add(evaluation)
        startInfo.ArgumentList.Add(selector)

        // Explicit local settings, as in PhysicalDeletionFailedWriteTests: Grace.Actors' context builds a Blob client from
        // them and never connects. UseDevelopmentStorage=true is Azurite's public value. Inherited credential settings are
        // removed, so the child can't pick any up.
        for name in
            [
                Constants.EnvironmentVariables.AzureStorageKey
                Constants.EnvironmentVariables.AzureCosmosDBConnectionString
                Constants.EnvironmentVariables.AzureServiceBusConnectionString
                "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
            ] do
            startInfo.Environment.Remove(name) |> ignore

        startInfo.Environment[Constants.EnvironmentVariables.DebugEnvironment] <- "Local"

        startInfo.Environment[Constants.EnvironmentVariables.AzureStorageConnectionString] <- "UseDevelopmentStorage=true"

        use child = Diagnostics.Process.Start(startInfo)
        let standardOutput = child.StandardOutput.ReadToEndAsync()
        let standardError = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit(TimeSpan.FromMinutes(2.0))) then
            child.Kill(true)
            Assert.Fail($"{route}: the child process did not finish.")

        let output = standardOutput.Result
        let errors = standardError.Result
        Assert.That(child.ExitCode, Is.EqualTo 0, $"{route}: child exit code. Output: {output} Errors: {errors}")

        let line =
            output.Split('\n')
            |> Array.map (fun line -> line.Trim())
            |> Array.find (fun line -> line.StartsWith("OUTCOME ", StringComparison.Ordinal))

        let json = Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring("OUTCOME ".Length)))
        JsonDocument.Parse(json)

    /// Omit TagName for ordinary listings. Hash lookups use the ambiguous prefix.
    let runChild route maxCount evaluation =
        let selector =
            if route = "/branch/getTags" then
                String.Empty
            else
                BranchReferenceListHandlerChild.AmbiguousPrefix

        runWithSelector route maxCount evaluation selector

    /// Runs one hash lookup and returns its status and body, with the prefix the caller sent and the time of the answer masked.
    let hashLookup route evaluation (hashPrefix: string) =
        use outcome = runWithSelector route 2 evaluation hashPrefix

        let body = outcome.RootElement.GetProperty("Body").GetString().Replace(hashPrefix, "<prefix>")

        outcome.RootElement.GetProperty("Status").GetInt32(),
        Text.RegularExpressions.Regex.Replace(body, "\"EventTime\": \"[^\"]+\"", "\"EventTime\": \"<time>\"")

    /// Reads one recorded query's parameters by name.
    let parametersOf (query: JsonElement) =
        query.GetProperty("Parameters").EnumerateArray()
        |> Seq.map (fun parameter -> parameter.GetProperty("Name").GetString(), parameter.GetProperty("Value").GetString())
        |> dict

    /// Asserts the retryable 503 from a check that could not run, with no Reference and no exception text, and returns the
    /// recorded queries and Branch grain keys.
    let assertUnavailable (outcome: JsonDocument) =
        let root = outcome.RootElement
        let status = root.GetProperty("Status").GetInt32()
        let body = root.GetProperty("Body").GetString()
        Assert.That(status, Is.EqualTo 503, body)

        use error = JsonDocument.Parse body
        Assert.That(error.RootElement.GetProperty("Error").GetString(), Is.EqualTo PermissionEvaluation.UnavailableMessage, body)
        Assert.That(body, Does.Not.Contain BranchReferenceListHandlerChild.unavailableCheck.Message)

        for referenceId in
            [
                BranchReferenceListHandlerChild.newer
                BranchReferenceListHandlerChild.whole
                BranchReferenceListHandlerChild.tenth
                BranchReferenceListHandlerChild.half
            ] do
            Assert.That(body, Does.Not.Contain $"{referenceId}", "No Reference reaches the body.")

        let queries = root.GetProperty("Queries").EnumerateArray() |> Seq.toArray

        let grainKeys =
            root.GetProperty("GrainKeys").EnumerateArray()
            |> Seq.map (fun key -> key.GetString())
            |> Seq.toArray

        queries, grainKeys

    /// Checks the forwarded queries and the response for one route at one MaxCount; typeFilter is the reader's ReferenceType
    /// filter, if any, and expectedIds are the References the route must return, oldest first.
    let assertRoute (route: string) (typeFilter: string option) (maxCount: int) (expectedIds: Guid array) =
        use outcome = runChild route maxCount BranchReferenceListHandlerChild.DecidedChecks
        let root = outcome.RootElement

        let queries = root.GetProperty("Queries").EnumerateArray() |> Seq.toArray

        let normalize (text: string) = RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim()

        let boundaryClause = "STARTSWITH(c.State[0].Metadata.Timestamp, @boundarySecond, false)"

        // Each reader's full WHERE clause, normalized for whitespace.
        let expectedWhere =
            match typeFilter with
            | None ->
                "WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true) AND c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey"
            | Some _ ->
                "WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true) AND STRINGEQUALS(c.State[0].Event.created.ReferenceType, @referenceType, true) AND c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey"

        // The exact parameter sets, by name and value.
        let scopeParameters =
            [
                "@branchId", string BranchReferenceListHandlerChild.branchId
                "@grainType", Grace.Actors.Constants.StateName.Reference
                "@partitionKey", string BranchReferenceListHandlerChild.repositoryId
            ]
            @ (typeFilter
               |> Option.map (fun referenceType -> [ "@referenceType", referenceType ])
               |> Option.defaultValue [])

        let sortedPairs (pairs: (string * string) seq) = pairs |> Seq.sortBy fst |> Seq.toArray

        // #638: the visible window's first read asks for max(32, MaxCount) References, then filters them to MaxCount.
        let expectedTopParameters =
            sortedPairs (
                ("@maxCount", $"{BranchReferenceListHandlerChild.visibleWindowScanLimit maxCount}")
                :: scopeParameters
            )

        let expectedBoundaryParameters =
            sortedPairs (
                ("@boundarySecond", BranchReferenceListHandlerChild.boundaryPrefix)
                :: scopeParameters
            )

        let expectedIds = expectedIds |> Array.map string

        Assert.Multiple(
            Action(fun () ->
                Assert.That(root.GetProperty("Status").GetInt32(), Is.EqualTo 200, root.GetProperty("Body").GetString())

                Assert.That(
                    root.GetProperty("GrainKeys").EnumerateArray()
                    |> Seq.map (fun key -> key.GetString())
                    |> Seq.toArray,
                    Is.EqualTo(
                        [|
                            string BranchReferenceListHandlerChild.branchId
                            string BranchReferenceListHandlerChild.branchId
                        |]
                    ),
                    "The handler asks for the requested branch's grain twice: #638's observable-branch check, then the query."
                )

                Assert.That(queries.Length, Is.EqualTo 2, "A full TOP read is followed by exactly one boundary-second read.")

                if queries.Length = 2 then
                    let top = normalize (queries[0].GetProperty("Text").GetString())
                    let boundary = normalize (queries[1].GetProperty("Text").GetString())

                    let topParameters =
                        parametersOf queries[0]
                        |> Seq.map (fun pair -> pair.Key, pair.Value)
                        |> sortedPairs

                    let boundaryParameters =
                        parametersOf queries[1]
                        |> Seq.map (fun pair -> pair.Key, pair.Value)
                        |> sortedPairs

                    // Full query text: the TOP query is exactly the reader's WHERE clause with TOP and ORDER BY, and the
                    // boundary query is exactly the same WHERE clause plus the STARTSWITH condition, with neither.
                    Assert.That(
                        top,
                        Is.EqualTo($"SELECT TOP @maxCount c.State FROM c {expectedWhere} ORDER BY c.State[0].Metadata.Timestamp DESC"),
                        "TOP query"
                    )

                    Assert.That(boundary, Is.EqualTo($"SELECT c.State FROM c {expectedWhere} AND {boundaryClause}"), "boundary query")

                    let whereOf (text: string) (endMarker: string) =
                        let start = text.IndexOf("WHERE ", StringComparison.Ordinal)

                        let finish =
                            if endMarker = "" then
                                text.Length
                            else
                                text.IndexOf(endMarker, StringComparison.Ordinal)

                        if start < 0 || finish < start then
                            text
                        else
                            text.Substring(start, finish - start).Trim()

                    let topWhere = whereOf top " ORDER BY "

                    Assert.That(
                        whereOf boundary "",
                        Is.EqualTo($"{topWhere} AND {boundaryClause}"),
                        "The boundary WHERE clause is the TOP WHERE clause plus only the STARTSWITH condition."
                    )

                    Assert.That(topParameters, Is.EqualTo(expectedTopParameters), "TOP query parameters")
                    Assert.That(boundaryParameters, Is.EqualTo(expectedBoundaryParameters), "boundary query parameters")

                use body = JsonDocument.Parse(root.GetProperty("Body").GetString())

                let returnedIds =
                    body.RootElement.GetProperty("ReturnValue").EnumerateArray()
                    |> Seq.map (fun reference -> reference.GetProperty("ReferenceId").GetString())
                    |> Seq.toArray

                // G (…05.5) is only in the boundary page; the TOP page alone would give W instead of G.
                Assert.That(returnedIds, Is.EqualTo(expectedIds), $"{route} MaxCount {maxCount}"))
        )

    /// The real getReferences handler sends a TOP query and a boundary-second query for the branch, and returns the newest
    /// two References by recorded time from the rows both reads return.
    [<Test>]
    member _.GetReferencesHandlerSelectsTheNewestReferencesFromTheTopAndBoundaryReads() =
        assertRoute
            "/branch/getReferences"
            None
            2
            [|
                BranchReferenceListHandlerChild.half
                BranchReferenceListHandlerChild.newer
            |]

    /// The real getSaves handler does the same with its Save filter on both queries.
    [<Test>]
    member _.GetSavesHandlerSelectsTheNewestSavesFromTheTopAndBoundaryReads() =
        assertRoute
            "/branch/getSaves"
            (Some "Save")
            2
            [|
                BranchReferenceListHandlerChild.half
                BranchReferenceListHandlerChild.newer
            |]

    /// Omitting TagName preserves both bounded listing queries and the oldest-first visible window.
    [<Test>]
    member _.GetTagsWithoutANameListsTheRequestedVisibleWindow() =
        assertRoute
            "/branch/getTags"
            (Some "Tag")
            2
            [|
                BranchReferenceListHandlerChild.half
                BranchReferenceListHandlerChild.newer
            |]

    /// The handler binds the exact name on both reads and skips another contributor's newer private Tag.
    [<Test>]
    member _.GetTagsBindsTheExactNameAndContinuesPastAHiddenDuplicate() =
        let name = "rELEASE-bLUE"
        use outcome = runWithSelector "/branch/getTags" 1 BranchReferenceListHandlerChild.DecidedChecks name
        let root = outcome.RootElement
        let response = root.GetProperty("Body").GetString()
        Assert.That(root.GetProperty("Status").GetInt32(), Is.EqualTo 200, response)

        let queries = root.GetProperty("Queries").EnumerateArray() |> Seq.toArray

        Assert.That(queries.Length, Is.EqualTo 2, "Expected the initial and continued reads.")

        for query in queries do
            let sql = query.GetProperty("Text").GetString()
            let parameters = parametersOf query
            Assert.That(sql, Does.Contain("AND STRINGEQUALS(c.State[0].Event.created.ReferenceText, @tagName, true)"))
            Assert.That(sql, Does.Not.Contain(name))
            Assert.That(parameters["@tagName"], Is.EqualTo name)
            Assert.That(parameters["@referenceType"], Is.EqualTo "Tag")
            Assert.That(parameters["@branchId"], Is.EqualTo(string BranchReferenceListHandlerChild.branchId))
            Assert.That(parameters["@partitionKey"], Is.EqualTo(string BranchReferenceListHandlerChild.repositoryId))

        use body = JsonDocument.Parse(response)
        let returned = body.RootElement.GetProperty("ReturnValue")
        Assert.That(returned.GetArrayLength(), Is.EqualTo 1)
        Assert.That(returned[0].GetProperty("ReferenceId").GetGuid(), Is.EqualTo BranchReferenceListHandlerChild.whole)

        Assert.That(returned[0].GetProperty("ReferenceText").GetString(), Is.EqualTo "Release-Blue")

    /// At MaxCount 1 with the cutoff inside the newest second, the real getReferences handler still reads that whole second
    /// and returns its newest Reference, not the one whose stored text sorts first.
    [<Test>]
    member _.GetReferencesHandlerSelectsTheNewestReferenceWhenMaxCountOneCutsInsideOneSecond() =
        assertRoute "/branch/getReferences" None 1 [| BranchReferenceListHandlerChild.half |]

    /// When the checks that decide whether the branch is observable can't run, the real getReferences handler answers the
    /// retryable 503 before reading any Reference, never a hidden-branch 400.
    [<Test>]
    member _.GetReferencesHandlerAnswers503WhenTheBranchVisibilityCheckCannotRun() =
        use outcome = runChild "/branch/getReferences" 2 BranchReferenceListHandlerChild.UnavailableBranchChecks
        let queries, grainKeys = assertUnavailable outcome
        Assert.That(queries, Is.Empty, "No Reference is read when the branch check can't run.")

        Assert.That(grainKeys, Is.EqualTo([| string BranchReferenceListHandlerChild.branchId |]))

    /// When the branch is observable but a Reference window check can't run, the real getReferences handler answers the
    /// retryable 503 from its query's error path, never a shortened list.
    [<Test>]
    member _.GetReferencesHandlerAnswers503WhenAReferenceVisibilityCheckCannotRun() =
        use outcome = runChild "/branch/getReferences" 2 BranchReferenceListHandlerChild.UnavailableReferenceChecks
        let queries, grainKeys = assertUnavailable outcome
        Assert.That(queries, Is.Not.Empty, "The Reference window is read before its checks run.")

        Assert.That(
            grainKeys,
            Is.EqualTo(
                [|
                    string BranchReferenceListHandlerChild.branchId
                    string BranchReferenceListHandlerChild.branchId
                |]
            )
        )

    /// Both hash selectors use the higher ReferenceId on a tie, skipping a newer hidden Reference and an older, higher ID.
    [<TestCase("")>]
    [<TestCase("blake3:")>]
    member _.GetVersionReturnsNewestVisibleOwnerOfRoot(prefix: string) =
        let selector = prefix + BranchReferenceListHandlerChild.VisibleAndHiddenPrefix

        use outcome = runWithSelector "/branch/getVersion" 2 BranchReferenceListHandlerChild.DecidedChecks selector
        let response = outcome.RootElement
        let body = response.GetProperty("Body").GetString()
        Assert.That(response.GetProperty("Status").GetInt32(), Is.EqualTo 200, body)
        use result = JsonDocument.Parse(body)
        let ids = result.RootElement.GetProperty("ReturnValue")
        Assert.That(ids[0].GetGuid(), Is.EqualTo BranchReferenceListHandlerChild.visibleSharedRoot)
        let properties = result.RootElement.GetProperty("Properties")
        Assert.That(properties.GetProperty("ReferenceId").GetGuid(), Is.EqualTo BranchReferenceListHandlerChild.whole)
        Assert.That(response.GetProperty("Queries").GetArrayLength(), Is.EqualTo 2)

    /// A missing root leaves the list empty and supplies no Reference for downloads.
    [<TestCase("")>]
    [<TestCase("blake3:")>]
    member _.MissingVersionHasNoDownloadReference(prefix: string) =
        let selector = prefix + BranchReferenceListHandlerChild.MissingPrefix

        use outcome = runWithSelector "/branch/getVersion" 2 BranchReferenceListHandlerChild.DecidedChecks selector
        let response = outcome.RootElement
        let body = response.GetProperty("Body").GetString()
        Assert.That(response.GetProperty("Status").GetInt32(), Is.EqualTo 200, body)
        use result = JsonDocument.Parse(body)

        Assert.That(result.RootElement.GetProperty("ReturnValue").GetArrayLength(), Is.Zero)

        let properties = result.RootElement.GetProperty("Properties")

        Assert.That(
            properties.EnumerateObject()
            |> Seq.exists (fun property -> property.Name = "ReferenceId"),
            Is.False
        )

    /// A second version sharing only the prefix still makes the short selector ambiguous.
    [<Test>]
    member _.RebasedShortBlake3IsAmbiguous([<Values("/branch/listContents", "/branch/getRecursiveSize", "/diff/getDiffByBlake3Hash")>] route: string) =
        let prefix = BranchReferenceListHandlerChild.rebasedHash.Substring(0, 12)
        let selector = if route.StartsWith("/branch/") then "blake3:" + prefix else prefix
        use outcome = runWithSelector route 2 BranchReferenceListHandlerChild.DecidedChecks selector
        let response = outcome.RootElement
        let body = response.GetProperty("Body").GetString()
        Assert.That(response.GetProperty("Status").GetInt32(), Is.EqualTo 400, body)
        Assert.That(body, Does.Contain("is ambiguous"))

    /// A Save and Rebase Reference sharing the Promotion's root leave its full hash readable.
    [<Test>]
    member _.RebasedFullBlake3ContentIsReadable([<Values("/branch/listContents", "/branch/getRecursiveSize", "/diff/getDiffByBlake3Hash")>] route: string) =
        let hash = BranchReferenceListHandlerChild.rebasedHash
        let selector = if route.StartsWith("/branch/") then "blake3:" + hash else hash
        use outcome = runWithSelector route 2 BranchReferenceListHandlerChild.DecidedChecks selector
        let response = outcome.RootElement
        let body = response.GetProperty("Body").GetString()
        let queries = response.GetProperty("Queries").GetArrayLength()
        TestContext.Progress.WriteLine($"{route} simulated Cosmos queries {queries} (excludes actor calls and Diff visibility reads)")
        Assert.That(response.GetProperty("Status").GetInt32(), Is.EqualTo 200, body)
        use result = JsonDocument.Parse(body)
        let value = result.RootElement.GetProperty("ReturnValue")

        match route with
        | "/branch/listContents" ->
            Assert.That(value.GetArrayLength(), Is.EqualTo 1)
            Assert.That(value[0].GetProperty("DirectoryVersion").GetProperty("Blake3Hash").GetString(), Is.EqualTo hash)
        | "/branch/getRecursiveSize" -> Assert.That(value.GetInt64(), Is.EqualTo 4096L)
        | _ ->
            let properties = result.RootElement.GetProperty("Properties")

            Assert.That(properties.GetProperty("DirectoryVersionId1").GetGuid(), Is.EqualTo BranchReferenceListHandlerChild.tenth)

            Assert.That(properties.GetProperty("DirectoryVersionId2").GetGuid(), Is.EqualTo BranchReferenceListHandlerChild.previousId)
            Assert.That(value.GetProperty("HasDifferences").GetBoolean(), Is.True)

    /// A recursive listing failure cannot turn two visible matching roots into one.
    [<TestCase("/branch/getVersion")>]
    [<TestCase("/branch/listContents")>]
    member _.SharedRootPrefixRemainsAmbiguousWhenOneListingIsEmpty(route: string) =
        use outcome = runChild route 2 BranchReferenceListHandlerChild.DecidedChecks
        let response = outcome.RootElement
        let body = response.GetProperty("Body").GetString()
        Assert.That(response.GetProperty("Status").GetInt32(), Is.EqualTo 400, body)
        Assert.That(body, Does.Contain("is ambiguous in repository scope"))

    /// A caller who can observe the Branch gets the same answer for a hash that only a hidden Reference on it has as for a
    /// hash that no Reference has, whether the checks that decide the hidden Reference run or can't run.
    [<TestCase("/branch/getVersion", BranchReferenceListHandlerChild.DecidedChecks, 200)>]
    [<TestCase("/branch/listContents", BranchReferenceListHandlerChild.DecidedChecks, 200)>]
    [<TestCase("/branch/getVersion", BranchReferenceListHandlerChild.UnavailableReferenceChecks, 503)>]
    [<TestCase("/branch/listContents", BranchReferenceListHandlerChild.UnavailableReferenceChecks, 503)>]
    member _.HiddenRootHashAnswersAsMissing(route: string, evaluation: string, expectedStatus: int) =
        let hiddenStatus, hiddenBody = hashLookup route evaluation BranchReferenceListHandlerChild.HiddenPrefix
        let missingStatus, missingBody = hashLookup route evaluation BranchReferenceListHandlerChild.MissingPrefix

        Assert.That(hiddenStatus, Is.EqualTo expectedStatus, hiddenBody)
        Assert.That(missingStatus, Is.EqualTo expectedStatus, missingBody)
        Assert.That(hiddenBody, Is.EqualTo missingBody)

    /// A hidden match cannot contribute a size or make the only visible match ambiguous.
    [<Test>]
    member _.RecursiveSizeUsesVisibleMatches() =
        let lookup = hashLookup "/branch/getRecursiveSize" BranchReferenceListHandlerChild.DecidedChecks
        let status, body = lookup BranchReferenceListHandlerChild.VisibleAndHiddenPrefix
        Assert.That(status, Is.EqualTo 200, body)
        Assert.That(body, Does.Contain "4096")
        let hiddenStatus, hidden = lookup BranchReferenceListHandlerChild.HiddenPrefix
        let missingStatus, missing = lookup BranchReferenceListHandlerChild.MissingPrefix
        Assert.That(hiddenStatus, Is.EqualTo 200, hidden)
        Assert.That(missingStatus, Is.EqualTo 200, missing)
        Assert.That(hidden, Is.EqualTo missing)

    /// A hidden Reference on the Branch whose root shares the prefix neither answers nor makes the prefix ambiguous.
    [<TestCase("/branch/getVersion")>]
    [<TestCase("/branch/listContents")>]
    member _.HiddenRootSharingThePrefixLeavesTheVisibleRootUnique(route: string) =
        let status, body = hashLookup route BranchReferenceListHandlerChild.DecidedChecks BranchReferenceListHandlerChild.VisibleAndHiddenPrefix

        Assert.That(status, Is.EqualTo 200, body)
        Assert.That(body, Does.Contain $"{BranchReferenceListHandlerChild.visibleSharedRoot}")
        Assert.That(body, Does.Not.Contain $"{BranchReferenceListHandlerChild.hiddenSharedRoot}")

    /// While permission checks can't run, a caller still gets the answer that needs none: every Reference on the Branch is
    /// public, so a visible root is found and a missing hash is missing.
    [<TestCase("/branch/getVersion")>]
    [<TestCase("/branch/listContents")>]
    member _.PublicBranchHashAnswersWhilePermissionChecksCannotRun(route: string) =
        let outage = BranchReferenceListHandlerChild.UnavailableChecksOnPublicBranch
        let foundStatus, foundBody = hashLookup route outage BranchReferenceListHandlerChild.VisibleAndHiddenPrefix
        let missingStatus, missingBody = hashLookup route outage BranchReferenceListHandlerChild.MissingPrefix

        Assert.That(foundStatus, Is.EqualTo 200, foundBody)
        Assert.That(foundBody, Does.Contain $"{BranchReferenceListHandlerChild.visibleSharedRoot}")
        Assert.That(missingStatus, Is.EqualTo 200, missingBody)
        Assert.That(missingBody, Does.Not.Contain $"{BranchReferenceListHandlerChild.visibleSharedRoot}")

    /// A match whose only References expire while the lookup runs gets the same answer as a hash that no Reference has.
    [<TestCase("/branch/getVersion", BranchReferenceListHandlerChild.VisibleAndHiddenPrefix)>]
    [<TestCase("/branch/listContents", BranchReferenceListHandlerChild.VisibleAndHiddenPrefix)>]
    [<TestCase("/branch/getRecursiveSize", BranchReferenceListHandlerChild.NestedPrefix)>]
    member _.MatchThatExpiresDuringTheLookupAnswersAsMissing(route: string, prefix: string) =
        let status, body = hashLookup route BranchReferenceListHandlerChild.EveryReferenceExpires prefix
        let missingStatus, missingBody = hashLookup route BranchReferenceListHandlerChild.DecidedChecks BranchReferenceListHandlerChild.MissingPrefix

        Assert.That(status, Is.EqualTo 200, body)
        Assert.That(missingStatus, Is.EqualTo 200, missingBody)
        Assert.That(body, Is.EqualTo missingBody)

    /// A bug in the permission evaluator reaches the caller as an error. It is not an outage, so it reads no Reference.
    [<TestCase("/branch/getVersion")>]
    [<TestCase("/branch/listContents")>]
    member _.HashLookupFailsWhenThePermissionEvaluatorHasABug(route: string) =
        use outcome = runWithSelector route 2 BranchReferenceListHandlerChild.BrokenChecksOnPublicBranch BranchReferenceListHandlerChild.VisibleAndHiddenPrefix

        let response = outcome.RootElement
        Assert.That(response.GetProperty("Status").GetInt32(), Is.EqualTo 500, response.GetProperty("Body").GetString())
        Assert.That(response.GetProperty("Queries").GetArrayLength(), Is.EqualTo 0)

    /// A nested DirectoryVersion is still found when one root that contains it expires during the lookup and another remains,
    /// whichever root the lookup confirms first.
    [<TestCase(BranchReferenceListHandlerChild.OlderOwnerExpires)>]
    [<TestCase(BranchReferenceListHandlerChild.NewerOwnerExpires)>]
    member _.NestedMatchIsFoundWhileAnyOwningRootRemains(expiry: string) =
        let route = "/branch/getRecursiveSize"
        let status, body = hashLookup route expiry BranchReferenceListHandlerChild.NestedPrefix

        Assert.That(status, Is.EqualTo 200, body)
        Assert.That(body, Does.Contain "4096")
