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

    /// Polls `isDone` every 250 ms until it holds or `timeout` passes, and returns whether it held. The deadline's token
    /// goes into every poll and every delay, so a slow query cannot outlast it.
    let pollUntilAsync (timeout: TimeSpan) (isDone: CancellationToken -> Task<bool>) =
        task {
            use deadline = new CancellationTokenSource(timeout)
            let mutable isDoneNow = false

            try
                let! first = isDone deadline.Token
                isDoneNow <- first

                while not isDoneNow do
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0), deadline.Token)
                    let! next = isDone deadline.Token
                    isDoneNow <- next
            with
            | :? OperationCanceledException when deadline.IsCancellationRequested -> ()

            return isDoneNow
        }
