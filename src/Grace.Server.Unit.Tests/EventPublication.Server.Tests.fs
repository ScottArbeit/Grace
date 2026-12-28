namespace Grace.Server.Tests

open Azure
open Azure.Core
open Azure.Data.Tables
open Azure.Messaging.ServiceBus
open Grace.Server.EventPublication
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Carries the row's ETag back to the caller as Table Storage does after a successful write.
type private TableWriteResponse(etag: ETag) =
    inherit Response()
    override _.Status = 204
    override _.ReasonPhrase = "No Content"
    override val ContentStream: Stream = null with get, set
    override val ClientRequestId = "" with get, set
    override _.Dispose() = ()
    override _.ContainsHeader name = String.Equals(name, "ETag", StringComparison.OrdinalIgnoreCase)
    override _.EnumerateHeaders() = [ HttpHeader("ETag", etag.ToString()) ]

    override this.TryGetHeader(name: string, value: byref<string>) =
        let found = this.ContainsHeader name
        value <- if found then etag.ToString() else null
        found

    override this.TryGetHeaderValues(name: string, values: byref<IEnumerable<string>>) =
        let found = this.ContainsHeader name
        values <- if found then [| etag.ToString() |] else null
        found

/// Holds one checkpoint row in memory with Table Storage's rules for ETags, Merge and Replace.
/// Calls that RangeCheckpoint doesn't make reach the unconfigured base client and throw.
type private InMemoryCheckpointTable() =
    inherit TableClient()

    let mutable row: TableEntity = null
    let mutable version = 0

    /// Save a copy under a new ETag so callers can't change the stored row through their own entity.
    let store (entity: TableEntity) =
        version <- version + 1
        row <- TableEntity(entity)
        row.ETag <- ETag($"W/\"{version}\"")
        Task.FromResult(new TableWriteResponse(row.ETag) :> Response)

    /// Read what a new worker would find, without going through the code under test.
    member _.Saved = TableEntity(row)

    override _.AddEntityAsync<'T when 'T :> ITableEntity>(entity: 'T, _: CancellationToken) : Task<Response> =
        if isNull row then
            store (box entity :?> TableEntity)
        else
            Task.FromException<Response>(RequestFailedException(409, "EntityAlreadyExists"))

    override _.GetEntityAsync<'T when 'T: not struct and 'T :> ITableEntity>
        (
            partitionKey: string,
            rowKey: string,
            _: IEnumerable<string>,
            _: CancellationToken
        ) : Task<Response<'T>> =
        if isNull row
           || row.PartitionKey <> partitionKey
           || row.RowKey <> rowKey then
            Task.FromException<Response<'T>>(RequestFailedException(404, "ResourceNotFound"))
        else
            Task.FromResult(Response.FromValue(box (TableEntity(row)) :?> 'T, null))

    override _.UpdateEntityAsync<'T when 'T :> ITableEntity>(entity: 'T, ifMatch: ETag, mode: TableUpdateMode, _: CancellationToken) : Task<Response> =
        if isNull row
           || row.PartitionKey <> entity.PartitionKey
           || row.RowKey <> entity.RowKey then
            Task.FromException<Response>(RequestFailedException(404, "ResourceNotFound"))
        elif ifMatch <> ETag.All && ifMatch <> row.ETag then
            Task.FromException<Response>(RequestFailedException(412, "UpdateConditionNotSatisfied"))
        else
            let update = box entity :?> TableEntity

            if mode = TableUpdateMode.Merge then
                let merged = TableEntity(row)

                for property in update do
                    merged[property.Key] <- property.Value

                store merged
            else
                store update

/// Drives the publication boundary with a durable position independent of the worker's lifetime.
module EventPublicationTests =

    /// Include multiple intended sends, a delete and a write with no publication.
    let private changes =
        """[{"metadata":{"operationType":"create"},"current":{"events":["one","two"]}},
            {"metadata":{"operationType":"replace"},"current":{"events":["three","four"]}},
            {"metadata":{"operationType":"delete"},"current":null},
            {"metadata":{"operationType":"replace"},"current":{"events":[]}}]"""

    /// Stand in for the actor-specific projection, which owns message identity.
    let private messages (document: JsonElement) =
        [|
            for value in document.GetProperty("events").EnumerateArray() do
                let id = value.GetString()
                yield ServiceBusMessage(id, MessageId = id)
        |]

    /// Interrupt the first worker, start a new one from storage and finally restart after a clean drain.
    [<TestCase("clean", 0)>]
    [<TestCase("before sends", 0)>]
    [<TestCase("partial", 2)>]
    [<TestCase("lost send acknowledgment", 4)>]
    [<TestCase("checkpoint unavailable", 4)>]
    [<TestCase("lost checkpoint acknowledgment", 0)>]
    [<TestCase("handoff", 4)>]
    let RestartReplaysOnlyTheUncommittedPage (cut: string, duplicates: int) =
        task {
            let accepted = ResizeArray<string>()
            let mutable saved = "before"
            let mutable version = 1
            let mutable writes = 0
            use page = JsonDocument.Parse(changes)

            // Keep accepted sends and storage across worker failures, discarding local progress.
            let run fault =
                /// Simulate failure before or after acceptance and a concurrent assignment change.
                let send (message: ServiceBusMessage) =
                    if fault = "before sends"
                       || (fault = "partial" && accepted.Count = 2) then
                        invalidOp "refused"

                    accepted.Add message.MessageId

                    if fault = "lost send acknowledgment"
                       && accepted.Count = 4 then
                        invalidOp "unknown"

                    if fault = "handoff" then version <- 2
                    Task.CompletedTask

                /// The supplied version belongs to the worker which read the page.
                let rec save loadedVersion token (_: CancellationToken) =
                    if loadedVersion <> version then invalidOp "stale owner"
                    if fault = "checkpoint unavailable" then invalidOp "unavailable"
                    saved <- token
                    version <- version + 1
                    writes <- writes + 1
                    if fault = "lost checkpoint acknowledgment" then invalidOp "unknown"
                    Task.FromResult { Token = saved; Advance = save version }

                task {
                    if saved = "before" then
                        let loaded = { Token = saved; Advance = save version }
                        let! _ = publishPage loaded "after" page.RootElement messages send CancellationToken.None
                        ()
                }

            if cut = "clean" then
                do! run cut
            else
                try
                    do! run cut
                    Assert.Fail("expected interruption")
                with
                | :? InvalidOperationException -> ()

            let ids = [| "one"; "two"; "three"; "four" |]

            let committed =
                cut = "clean"
                || cut = "lost checkpoint acknowledgment"

            let expected = if committed then "after" else "before"
            Assert.That(saved, Is.EqualTo expected)

            do! run "clean"
            do! run "clean"
            Assert.That(writes, Is.EqualTo 1)
            Assert.That(saved, Is.EqualTo "after")
            Assert.That(accepted.ToArray(), Is.EqualTo(Array.append (Array.take duplicates ids) ids))
        }

    /// Unknown operations and damaged versions must block progress even when earlier sends succeeded.
    [<TestCase("""[{"metadata":{"operationType":"update"},"current":{"events":[]}}]""")>]
    [<TestCase("""[{"metadata":{"operationType":"replace"},"current":null}]""")>]
    [<TestCase("""[{"metadata":{"operationType":"create"},"current":{"events":["one"]}},{}]""")>]
    let InvalidPageNeverAdvances (json: string) =
        use page = JsonDocument.Parse(json)
        let mutable saved = false

        /// Record the attempt even if malformed input would also throw after the write.
        let save _ _ =
            saved <- true
            Task.FromException<Position>(InvalidOperationException("unexpected checkpoint"))

        let start = { Token = "before"; Advance = save }

        Assert.CatchAsync(fun () -> publishPage start "after" page.RootElement messages (fun _ -> Task.CompletedTask) CancellationToken.None :> Task)
        |> ignore

        Assert.That(saved, Is.False)

    /// A successor claims the range while its predecessor is still sending a page. The predecessor can finish
    /// its sends but not its checkpoint, so the successor repeats the whole page from the saved position.
    [<Test>]
    let ClaimStopsThePredecessorAndReplaysItsPage () =
        task {
            let table = InMemoryCheckpointTable()
            /// Each worker builds its own checkpoint, sharing only the saved row.
            let worker () = RangeCheckpoint(table, "stream", "range")
            let accepted = ResizeArray<string>()
            use page = JsonDocument.Parse(changes)

            let! _ =
                worker()
                    .Initialize("before", CancellationToken.None)

            let! predecessor = worker().Claim CancellationToken.None
            let predecessorAssignment = table.Saved.GetString "Assignment"
            let mutable successor = predecessor

            /// Hand the range over between two sends of the predecessor's page.
            let sendThenHandOff (message: ServiceBusMessage) : Task =
                task {
                    accepted.Add message.MessageId

                    if accepted.Count = 2 then
                        let! claimed = worker().Claim CancellationToken.None
                        successor <- claimed
                }

            let! refused =
                Assert.ThrowsAsync<RequestFailedException> (fun () ->
                    publishPage predecessor "predecessor" page.RootElement messages sendThenHandOff CancellationToken.None :> Task)

            let successorAssignment = table.Saved.GetString "Assignment"
            Assert.That(refused.Status, Is.EqualTo 412)
            Assert.That(table.Saved.GetString "Continuation", Is.EqualTo "before")
            Assert.That(successorAssignment, Is.Not.Null.And.Not.EqualTo predecessorAssignment)
            Assert.That(successor.Token, Is.EqualTo "before")

            /// Accept every message of the successor's replay.
            let send (message: ServiceBusMessage) =
                accepted.Add message.MessageId
                Task.CompletedTask

            let! next = publishPage successor "successor" page.RootElement messages send CancellationToken.None

            let ids = [| "one"; "two"; "three"; "four" |]
            Assert.That(accepted.ToArray(), Is.EqualTo(Array.append ids ids))
            Assert.That(next.Token, Is.EqualTo "successor")
            Assert.That(table.Saved.GetString "Continuation", Is.EqualTo "successor")
            Assert.That(table.Saved.GetString "Assignment", Is.EqualTo successorAssignment)
        }
