namespace Grace.Server.Tests

open Azure.Messaging.ServiceBus
open Grace.Server.EventPublication
open NUnit.Framework
open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks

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
