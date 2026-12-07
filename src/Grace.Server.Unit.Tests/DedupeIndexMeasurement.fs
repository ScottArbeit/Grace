namespace Grace.Server.Tests.Measurement

open System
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
