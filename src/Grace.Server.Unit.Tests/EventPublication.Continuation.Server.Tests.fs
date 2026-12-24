namespace Grace.Server.Unit.Tests

open Azure.Messaging.ServiceBus
open Grace.Server.EventPublication
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System.Collections.Generic
open System.IO
open System.Net
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Answers each change feed pull with the next response and records whether the pull resumed from a continuation.
type private ChangeFeedContainer(responses: ResponseMessage list) =
    inherit RecordingCosmosContainer(fun _ -> [])
    let remaining = Queue<ResponseMessage>(responses)

    let continuationStart =
        ChangeFeedStartFrom
            .ContinuationToken("any")
            .GetType()

    /// One entry per pull, true when it resumed from a continuation instead of starting at Now.
    member val Resumed = ResizeArray<bool>()

    override this.GetChangeFeedStreamIterator(startFrom, _, _) =
        this.Resumed.Add(startFrom.GetType() = continuationStart)

        { new FeedIterator() with
            member _.HasMoreResults = true
            member _.ReadNextAsync _ = Task.FromResult(remaining.Dequeue())
        }

/// Accepts every message and records its identity.
type private RecordingSender() =
    inherit ServiceBusSender()
    member val Accepted = ResizeArray<string>()

    override this.SendMessageAsync(message: ServiceBusMessage, _: CancellationToken) : Task =
        this.Accepted.Add message.MessageId
        Task.CompletedTask

/// Covers what a worker sees when Cosmos DB rejects a continuation that Grace has already saved.
module EventPublicationContinuationTests =

    /// The SDK returns a provider error as a failed response instead of throwing it. The response offers a later
    /// continuation here so that saving it would show up as an advance.
    let private rejected (status: HttpStatusCode) =
        let response = new ResponseMessage(status, null, "provider reason")
        response.Headers[ "x-ms-continuation" ] <- "after"
        response

    /// The unread page behind the saved continuation.
    let private unreadPage () =
        let json = """{"Documents":[{"metadata":{"operationType":"create"},"current":{"events":["one","two"]}}]}"""
        let response = new ResponseMessage(HttpStatusCode.OK, Content = new MemoryStream(Encoding.UTF8.GetBytes json))
        response.Headers[ "x-ms-continuation" ] <- "after"
        response

    /// Stand in for the actor-specific projection, which owns message identity.
    let private messages (document: JsonElement) =
        [|
            for value in document.GetProperty("events").EnumerateArray() do
                yield ServiceBusMessage(MessageId = value.GetString())
        |]

    /// The last saved position. Every checkpoint write is kept, so an advance or a reset can't be overwritten unnoticed.
    let rec private position (saved: ResizeArray<string>) =
        {
            Token = saved[saved.Count - 1]
            Advance =
                fun token _ ->
                    saved.Add token
                    Task.FromResult(position saved)
        }

    /// A rejected continuation stops publication with the Cosmos error, however often a worker retries it. The saved
    /// position stays put, so the unread page is still published if Cosmos DB accepts the continuation again.
    /// Microsoft doesn't document which status an expired continuation returns, so no case claims to be that one.
    [<TestCase(HttpStatusCode.BadRequest)>]
    [<TestCase(HttpStatusCode.Gone)>]
    [<TestCase(HttpStatusCode.ServiceUnavailable)>]
    let RejectedContinuationStopsAtTheSavedPosition (status: HttpStatusCode) =
        task {
            let container =
                ChangeFeedContainer(
                    [
                        rejected status
                        rejected status
                        unreadPage ()
                    ]
                )

            let sender = RecordingSender()
            let saved = ResizeArray [ "saved" ]

            /// Each worker starts from the last saved position, as it would after a restart.
            let pull () = publishNext container (position saved) messages sender CancellationToken.None

            for attempt in 1..2 do
                let! error = Assert.ThrowsAsync<CosmosException>(fun () -> pull () :> Task)
                Assert.That(error.StatusCode, Is.EqualTo status)
                Assert.That(error.Message, Does.Contain "provider reason")
                Assert.That(saved, Is.EqualTo [ "saved" ])
                Assert.That(sender.Accepted, Is.Empty)
                Assert.That(container.Resumed, Is.EqualTo(List.replicate attempt true))

            let! _, idle, _ = pull ()
            Assert.That(idle, Is.False)
            Assert.That(sender.Accepted, Is.EqualTo [ "one"; "two" ])
            Assert.That(saved, Is.EqualTo [ "saved"; "after" ])
            Assert.That(container.Resumed, Is.EqualTo [ true; true; true ])
        }
