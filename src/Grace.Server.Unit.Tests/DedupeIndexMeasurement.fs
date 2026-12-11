namespace Grace.Server.Tests.Measurement

open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Globalization
open System.IO
open System.Net
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open System.Text.Json.Nodes

/// Reads stored dedupe index items and bounds polling for `MeasureDedupeIndexRequestUnits` (#1175). Compiled into both
/// test projects, so the hosted measurement and its offline unit tests behave the same way.
module DedupeIndexMeasurement =

    /// The number of window references in one stored token posting, read only at `State.References` of the Cosmos
    /// grain document that grain storage writes. An item with no `State` object, or no `References` array there, is an
    /// error. A `References` array anywhere else in the item is never counted.
    let postingReferenceCount (item: JsonNode) : Result<int, string> =
        match item with
        | :? JsonObject as document ->
            match document["State"] with
            | :? JsonObject as state ->
                match state["References"] with
                | :? JsonArray as references -> Ok references.Count
                | null -> Error "The stored posting has no State.References array."
                | other -> Error $"The stored posting's State.References is {other.GetValueKind()}, not an array."
            | null -> Error "The stored posting has no State object."
            | other -> Error $"The stored posting's State is {other.GetValueKind()}, not an object."
        | null -> Error "The stored posting is empty."
        | other -> Error $"The stored posting is {other.GetValueKind()}, not an object."

    /// Checks every stored posting a measurement read. Each must hold between 1 and `maxReferences` references, and
    /// exactly `expectedReferences` when the input fixes it. Returns the largest count, or every posting that failed.
    let checkPostingReferences (maxReferences: int) (expectedReferences: int option) (postings: (string * JsonNode) array) =
        let failures = ResizeArray<string>()
        let mutable largest = 0

        for key, item in postings do
            match postingReferenceCount item with
            | Error message -> failures.Add $"{key}: {message}"
            | Ok count ->
                largest <- max largest count

                if count < 1 || count > maxReferences then
                    failures.Add $"{key}: {count} references, outside 1 to {maxReferences}."
                else
                    match expectedReferences with
                    | Some expected when count <> expected -> failures.Add $"{key}: {count} references, expected exactly {expected}."
                    | _ -> ()

        if postings.Length = 0 then failures.Add "No stored posting was read."

        if failures.Count = 0 then Ok largest else Error(List.ofSeq failures)

    /// Polls `isDone` every 250 ms until it holds or `budget` has passed since `startedAt`, a timestamp from `clock`, and
    /// returns whether it held in time. In time means by `clock`'s monotonic elapsed time when the check's result is
    /// accepted, not merely before the deadline's timer fires, which can run late. The deadline's token goes into every
    /// check and every delay, and each check's await stops at the deadline even if the check ignores its token, as a
    /// Cosmos client awaiting its own initialization can. No check starts once the budget has passed, on the first try or
    /// after a delay. A check that completes after the budget counts as a timeout, whatever it returns; it may keep
    /// running in the background.
    let pollUntilWithinAsync (clock: TimeProvider) (startedAt: int64) (budget: TimeSpan) (isDone: CancellationToken -> Task<bool>) =
        task {
            let inTime () = clock.GetElapsedTime startedAt <= budget
            use deadline = new CancellationTokenSource(max TimeSpan.Zero (budget - clock.GetElapsedTime startedAt), clock)
            let mutable isDoneNow = false

            let check () =
                task {
                    if
                        deadline.IsCancellationRequested
                        || not (inTime ())
                    then
                        return false
                    else
                        let! result = (isDone deadline.Token).WaitAsync(deadline.Token)

                        return
                            result
                            && not deadline.IsCancellationRequested
                            && inTime ()
                }

            try
                let! first = check ()
                isDoneNow <- first

                while not isDoneNow && inTime () do
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0), clock, deadline.Token)
                    let! next = check ()
                    isDoneNow <- next
            with
            | :? OperationCanceledException when deadline.IsCancellationRequested -> isDoneNow <- false

            return isDoneNow
        }

    /// Polls `isDone` every 250 ms until it holds or `timeout` passes from now, by the system's monotonic clock. See
    /// `pollUntilWithinAsync`.
    let pollUntilAsync (timeout: TimeSpan) (isDone: CancellationToken -> Task<bool>) =
        pollUntilWithinAsync TimeProvider.System (TimeProvider.System.GetTimestamp()) timeout isDone

    /// The record grain activations a fresh-key Finalize and its upkeep make, each one point read that finds no item.
    type ActivationMisses = { Manifest: int; BlockWindows: int; Postings: int }

    /// The activation misses of one fresh-key Finalize and its upkeep, for `blockCount` new blocks whose chunks give
    /// `postingCount` distinct protected tokens. Each record grain's persistent state is read once when the grain
    /// activates, and every record starts missing: one read for the manifest record, awaited by Finalize, then one per
    /// block-window record and one per posting during upkeep.
    let freshKeyActivationMisses (blockCount: int) (postingCount: int) =
        ArgumentOutOfRangeException.ThrowIfLessThan(blockCount, 1, nameof blockCount)
        ArgumentOutOfRangeException.ThrowIfLessThan(postingCount, 1, nameof postingCount)
        { Manifest = 1; BlockWindows = blockCount; Postings = postingCount }

    /// The Cosmos response header that carries a request's charge in request units.
    [<Literal>]
    let RequestChargeHeader = "x-ms-request-charge"

    /// The request charge `headers` report, or an error when the endpoint sent no charge, one that is not a number, or
    /// one that is not a finite positive number. The SDK's `Headers.RequestCharge` reads a missing charge as 0, which
    /// would pass for a free request. A charge of zero or less is placeholder data, not a measured charge, so it is
    /// refused too: every request a measurement charges, a point read that finds no item included, costs request units.
    let requestChargeOf (headers: Headers) : Result<float, string> =
        match headers.TryGetValue RequestChargeHeader with
        | true, value ->
            match Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, charge when Double.IsFinite charge && charge > 0.0 -> Ok charge
            | true, charge when Double.IsFinite charge ->
                Error $"The endpoint did not supply RU data: its {RequestChargeHeader} header was '{value}', placeholder data, not a positive charge."
            | _ -> Error $"The endpoint did not supply RU data: its {RequestChargeHeader} header was '{value}', not a charge."
        | false, _ -> Error $"The endpoint did not supply RU data: the response had no {RequestChargeHeader} header."

    /// The request charge of the response to `operation`, failing the test when the endpoint supplied none.
    let requireRequestCharge (operation: string) (headers: Headers) =
        match requestChargeOf headers with
        | Ok charge -> charge
        | Error message ->
            Assert.Fail $"{operation}: {message}"
            nan

    /// Deletes the one scratch item a measurement created, by its exact id, and nothing else. Not found counts as
    /// deleted. Returns a message when the delete fails, and never throws. Its charge is not counted.
    let deleteScratchAsync (container: Container) (partitionKey: string) (scratchId: string) =
        task {
            try
                use! deleted = container.DeleteItemStreamAsync(scratchId, PartitionKey partitionKey)

                if deleted.IsSuccessStatusCode
                   || deleted.StatusCode = HttpStatusCode.NotFound then
                    return None
                else
                    return Some $"Scratch delete of {scratchId} in partition {partitionKey} returned {deleted.StatusCode}."
            with
            | ex -> return Some $"Scratch delete of {scratchId} in partition {partitionKey} threw: {ex.Message}"
        }

    /// Runs one scratch measurement, then tries to delete its scratch item whether it succeeded or threw, as a create
    /// that committed but lost its reply would. The measurement's own exception always wins; a cleanup failure after a
    /// successful measurement fails the test, naming the scratch id and partition key.
    let withScratchCleanupAsync (container: Container) (partitionKey: string) (scratchId: string) (measure: unit -> Task<'T>) : Task<'T> =
        task {
            let mutable result = None
            let mutable failure: ExceptionDispatchInfo = null

            try
                let! measured = measure ()
                result <- Some measured
            with
            | ex -> failure <- ExceptionDispatchInfo.Capture ex

            let! cleanup = deleteScratchAsync container partitionKey scratchId

            if not (isNull failure) then
                cleanup
                |> Option.iter (fun message -> TestContext.Out.WriteLine $"After a failed measurement: {message}")

                failure.Throw()
                return Unchecked.defaultof<'T>
            else
                match cleanup, result with
                | Some message, _ ->
                    Assert.Fail message
                    return Unchecked.defaultof<'T>
                | None, Some measured -> return measured
                | None, None -> return failwith "A scratch measurement returned no result."
        }

    /// Creates `payload`, whose `id` must be `scratchId`, and returns the create's request charge. The scratch item is
    /// then deleted, uncharged.
    let createScratchChargeAsync (container: Container) (partitionKey: string) (scratchId: string) (payload: byte array) =
        withScratchCleanupAsync container partitionKey scratchId (fun () ->
            task {
                use content = new MemoryStream(payload)
                use! created = container.CreateItemStreamAsync(content, PartitionKey partitionKey)
                Assert.That(created.IsSuccessStatusCode, Is.True, $"Scratch create of {scratchId} in {partitionKey} returned {created.StatusCode}.")
                return requireRequestCharge $"Scratch create of {scratchId}" created.Headers
            })

    /// Creates `before` as setup, uncharged, then replaces it with `after`, matching the ETag that create returned, and
    /// returns only the replace's request charge. Both payloads' `id` must be `scratchId`. The scratch item is then
    /// deleted, uncharged.
    let replaceScratchChargeAsync (container: Container) (partitionKey: string) (scratchId: string) (before: byte array) (after: byte array) =
        withScratchCleanupAsync container partitionKey scratchId (fun () ->
            task {
                use beforeContent = new MemoryStream(before)
                use! created = container.CreateItemStreamAsync(beforeContent, PartitionKey partitionKey)
                Assert.That(created.IsSuccessStatusCode, Is.True, $"Scratch setup create of {scratchId} in {partitionKey} returned {created.StatusCode}.")
                use afterContent = new MemoryStream(after)

                use! replaced =
                    container.ReplaceItemStreamAsync(afterContent, scratchId, PartitionKey partitionKey, ItemRequestOptions(IfMatchEtag = created.Headers.ETag))

                Assert.That(replaced.IsSuccessStatusCode, Is.True, $"Scratch replace of {scratchId} in {partitionKey} returned {replaced.StatusCode}.")
                return requireRequestCharge $"Scratch replace of {scratchId}" replaced.Headers
            })

    /// Creates `payload` as setup, uncharged, then point-reads it and returns only the read's request charge. The
    /// payload's `id` must be `scratchId`. The scratch item is then deleted, uncharged.
    let pointReadScratchChargeAsync (container: Container) (partitionKey: string) (scratchId: string) (payload: byte array) =
        withScratchCleanupAsync container partitionKey scratchId (fun () ->
            task {
                use content = new MemoryStream(payload)
                use! created = container.CreateItemStreamAsync(content, PartitionKey partitionKey)
                Assert.That(created.IsSuccessStatusCode, Is.True, $"Scratch setup create of {scratchId} in {partitionKey} returned {created.StatusCode}.")
                use! read = container.ReadItemStreamAsync(scratchId, PartitionKey partitionKey)
                Assert.That(read.IsSuccessStatusCode, Is.True, $"Point read of {scratchId} in {partitionKey} returned {read.StatusCode}.")
                return requireRequestCharge $"Point read of {scratchId}" read.Headers
            })

    /// Point-reads an id that does not exist, as a grain activation reads a record not yet written, and returns that
    /// read's request charge. Nothing is written, so nothing is deleted.
    let missingPointReadChargeAsync (container: Container) (partitionKey: string) (missingId: string) =
        task {
            use! read = container.ReadItemStreamAsync(missingId, PartitionKey partitionKey)
            Assert.That(read.StatusCode, Is.EqualTo HttpStatusCode.NotFound, $"Point read of missing {missingId} in {partitionKey} returned {read.StatusCode}.")
            return requireRequestCharge $"Point read of missing {missingId}" read.Headers
        }
