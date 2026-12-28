namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.TextContent
open Grace.Types.WorkItem
open NodaTime
open NUnit.Framework
open Orleans
open System
open System.Collections.Generic
open System.Text.Json.Serialization
open System.Threading.Tasks

/// Sends comments to the real WorkItem grain through Orleans. Storage is in memory, so no hosted resource is used.
[<NonParallelizable>]
type WorkItemCommentsSiloTests() =

    /// Builds a comment whose content reference is distinct for each text.
    let comment (text: string) corrects : WorkItemComment =
        {
            CommentId = Guid.NewGuid()
            TextContent =
                {
                    TextContentId = Guid.NewGuid()
                    Blake3Hash = Grace.Shared.ContentAddress.computeBlake3Hex (Text.Encoding.UTF8.GetBytes text)
                    Utf8ByteLength = int64 text.Length
                }
            CorrectsCommentId = corrects
            CreatorUserId = Include "alice-id"
        }

    /// Builds request metadata whose timestamp shows which attempt was saved.
    let metadata correlationId (second: int64) : EventMetadata =
        {
            Timestamp = Instant.FromUnixTimeSeconds second
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Option.None
            Properties = Dictionary<string, string>()
        }

    /// Retries keep the first ID, position, and time, whichever way the first save failed. Corrections get their own
    /// position. Refused comments save nothing. A restarted server reads the same history and still recognizes a retry.
    [<TestCase("NoFault")>]
    [<TestCase("Refused")>]
    [<TestCase("ReplyLost")>]
    [<TestCase("RefusedAndReloadFailed")>]
    [<TestCase("ReplyLostAndReloadFailed")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetriesAndCorrectionsKeepSavedCommentOrder(fault: string) =
        task {
            let! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)
            let! restarted = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            try
                let workItemId, repositoryId = Guid.NewGuid(), Guid.NewGuid()
                let actor = silo.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId)
                let grainId = GrainExtensions.GetGrainId actor
                let created = WorkItemEventType.Created(workItemId, 1L, Guid.NewGuid(), Guid.NewGuid(), repositoryId, "title", None)

                silo.Storage.Seed(
                    grainId,
                    List<WorkItemEvent>(
                        [
                            { Event = created; Metadata = metadata "create" 0L }
                        ]
                    )
                )

                /// Each saved event with its correlation and time, in saved order.
                let describe (events: seq<WorkItemEvent>) =
                    events
                    |> Seq.map (fun event -> event.Event, event.Metadata.CorrelationId, event.Metadata.Timestamp.ToUnixTimeSeconds())
                    |> Seq.toList

                let saved (from: InProcessSilo) =
                    from
                        .Storage
                        .Stored<List<WorkItemEvent>>(
                            grainId
                        )
                        .Value
                    |> describe

                let send (target: IWorkItemActor) command correlationId second = target.Handle command (metadata correlationId second)

                /// Sends a command that must succeed.
                let accept target command correlationId second =
                    task {
                        match! send target command correlationId second with
                        | Ok _ -> ()
                        | Error error -> Assert.Fail($"{correlationId} at {second} must succeed, but got: {error.Error}")
                    }

                let first = comment "first" None
                let second = comment "second" None
                let correction = comment "first, corrected" (Some first.CommentId)
                let add value = WorkItemCommand.AddComment value

                do!
                    ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                        task {
                            let mutable writes = 0
                            let mutable failNextRead = false
                            let mutable faultPending = fault <> "NoFault"

                            /// Fails the first save once, and its reload too when the case asks for that.
                            let failOnce (prefix: string) =
                                if
                                    faultPending
                                    && fault.StartsWith(prefix, StringComparison.Ordinal)
                                then
                                    faultPending <- false
                                    failNextRead <- fault.EndsWith("ReloadFailed", StringComparison.Ordinal)
                                    failwith $"Simulated WorkItem save fault {fault}"

                            silo.Storage.BeforeWrite <-
                                fun _ ->
                                    writes <- writes + 1
                                    failOnce "Refused"

                            silo.Storage.AfterWrite <- fun _ -> failOnce "ReplyLost"

                            silo.Storage.BeforeRead <-
                                fun _ ->
                                    if failNextRead then
                                        failNextRead <- false
                                        failwith "Simulated WorkItem reload fault"

                            let! firstResult = send actor (add first) "first" 1L
                            let firstWasSaved = not (fault.StartsWith("Refused", StringComparison.Ordinal))

                            // The caller hears success only when the grain could confirm the save.
                            Assert.That(Result.isOk firstResult, Is.EqualTo((fault = "NoFault" || fault = "ReplyLost")))

                            Assert.That(
                                saved silo,
                                Is.EqualTo(
                                    [
                                        created, "create", 0L
                                        if firstWasSaved then WorkItemEventType.CommentAdded first, "first", 1L
                                    ]
                                )
                            )

                            do! accept actor (add first) "first" 2L
                            do! accept actor (WorkItemCommand.SetTitle "renamed") "title" 3L

                            // Two copies of one request in flight together save one comment.
                            let! both =
                                Task.WhenAll(
                                    [|
                                        send actor (add second) "second" 4L
                                        send actor (add second) "second" 4L
                                    |]
                                )

                            Assert.That(both |> Array.forall Result.isOk, Is.True, "Both copies of the request must succeed.")
                            do! accept actor (add correction) "correction" 5L

                            let expected =
                                [
                                    created, "create", 0L
                                    WorkItemEventType.CommentAdded first, "first", (if firstWasSaved then 1L else 2L)
                                    WorkItemEventType.TitleSet "renamed", "title", 3L
                                    WorkItemEventType.CommentAdded second, "second", 4L
                                    WorkItemEventType.CommentAdded correction, "correction", 5L
                                ]

                            Assert.That(saved silo, Is.EqualTo expected)

                            // Late retries succeed without a write, even under a new correlation ID.
                            let writesBeforeRetries = writes
                            do! accept actor (add first) "first" 6L
                            do! accept actor (add first) "first-again" 7L
                            do! accept actor (add correction) "correction" 8L

                            let refused =
                                [
                                    "changed content", "changed", { first with TextContent = second.TextContent }, WorkItemError.CommentIdAlreadyUsed
                                    "dropped correction", "dropped", { correction with CorrectsCommentId = None }, WorkItemError.CommentIdAlreadyUsed
                                    "unknown original", "unknown", comment "x" (Some(Guid.NewGuid())), WorkItemError.CorrectedCommentDoesNotExist
                                    "itself",
                                    "itself",
                                    { second with CommentId = workItemId; CorrectsCommentId = Some workItemId },
                                    WorkItemError.CorrectedCommentDoesNotExist
                                    "reused correlation", "first", comment "x" None, WorkItemError.DuplicateCorrelationId
                                ]

                            for reason, correlationId, value, expectedError in refused do
                                match! send actor (add value) correlationId 9L with
                                | Ok _ -> Assert.Fail($"A comment with {reason} must be refused.")
                                | Error error -> Assert.That(error.Error, Is.EqualTo(WorkItemError.getErrorMessage expectedError), reason)

                            Assert.That(saved silo, Is.EqualTo expected)
                            Assert.That(writes, Is.EqualTo writesBeforeRetries, "Retries and refused comments must not write.")
                            let! events = actor.GetEvents "read"
                            Assert.That(describe events, Is.EqualTo expected)

                            // A new silo that has only the saved document stands in for a restarted server.
                            restarted.Storage.Seed(
                                grainId,
                                silo
                                    .Storage
                                    .Stored<List<WorkItemEvent>>(
                                        grainId
                                    )
                                    .Value
                            )

                            let restartedActor = restarted.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId)
                            do! accept restartedActor (add first) "first" 10L
                            do! accept restartedActor (add correction) "correction" 11L
                            let! eventsAfterRestart = restartedActor.GetEvents "read"
                            Assert.That(describe eventsAfterRestart, Is.EqualTo expected)
                            Assert.That(saved restarted, Is.EqualTo expected)
                            TestContext.Out.WriteLine($"{fault}: saved comment history")

                            for index, event in Seq.indexed eventsAfterRestart do
                                match event.Event with
                                | WorkItemEventType.CommentAdded value ->
                                    TestContext.Out.WriteLine(
                                        $"  position {index}  comment {value.CommentId}  corrects {value.CorrectsCommentId}  saved at second {event.Metadata.Timestamp.ToUnixTimeSeconds()}"
                                    )
                                | _ -> ()
                        }
                        :> Task)
            finally
                for host in [ silo; restarted ] do
                    (host :> IAsyncDisposable)
                        .DisposeAsync()
                        .AsTask()
                        .GetAwaiter()
                        .GetResult()
        }

    /// Only the creator's Grace user ID may retry a comment. Display names, missing IDs, and comments saved without a
    /// creator prove nothing, so each is refused without a write and leaves the saved history as it was.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OnlyTheOriginalGraceUserCanRetryAComment() =
        task {
            let! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            try
                let workItemId, repositoryId = Guid.NewGuid(), Guid.NewGuid()
                let actor = silo.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId)
                let grainId = GrainExtensions.GetGrainId actor
                let created = WorkItemEventType.Created(workItemId, 1L, Guid.NewGuid(), Guid.NewGuid(), repositoryId, "title", None)
                let by userId (value: WorkItemComment) = { value with CreatorUserId = userId }
                let unproven = comment "saved without a creator" None |> by Skip

                let blank =
                    comment "saved with a blank creator" None
                    |> by (Include " ")

                let oldEvents =
                    List<WorkItemEvent>(
                        [
                            { Event = created; Metadata = metadata "create" 0L }
                            { Event = WorkItemEventType.CommentAdded unproven; Metadata = metadata "unproven" 1L }
                            { Event = WorkItemEventType.CommentAdded blank; Metadata = metadata "blank" 2L }
                        ]
                    )

                // An event saved before the field existed has no such property, and must still load.
                Assert.That(serialize oldEvents[1], Does.Not.Contain(nameof unproven.CreatorUserId))
                silo.Storage.Seed(grainId, oldEvents)

                let stored () =
                    silo
                        .Storage
                        .Stored<List<WorkItemEvent>>(
                            grainId
                        )
                        .Value

                let send value principal correlationId =
                    actor.Handle (WorkItemCommand.AddComment value) { metadata correlationId 9L with Principal = principal }

                do!
                    ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                        task {
                            let mutable writes = 0
                            silo.Storage.BeforeWrite <- fun _ -> writes <- writes + 1

                            let named = comment "from a named user" None
                            let unnamed = comment "from a user without a name claim" None

                            for value, principal, correlationId in
                                [
                                    named, "Sam", "named"
                                    unnamed, "http", "unnamed"
                                ] do
                                let! result = send value principal correlationId
                                Assert.That(Result.isOk result, Is.True, correlationId)

                            let! titled = actor.Handle (WorkItemCommand.SetTitle "renamed") (metadata "title" 9L)
                            Assert.That(Result.isOk titled, Is.True, "title")

                            // Appending rewrites the document, so this also proves the earlier events survive unchanged.
                            let history = serialize (stored ())
                            Assert.That(serialize (stored () |> Seq.take oldEvents.Count), Is.EqualTo(serialize oldEvents))
                            Assert.That(writes, Is.EqualTo 3)

                            let used = WorkItemError.CommentIdAlreadyUsed
                            let userRequired = WorkItemError.CommentCreatorUserIdRequired

                            let refused =
                                [
                                    "another user with the same display name", named |> by (Include "bob-id"), "Sam", "bob-1", used
                                    "another user when neither has a name", unnamed |> by (Include "bob-id"), "http", "bob-2", used
                                    "a user ID in different case", named |> by (Include "ALICE-ID"), "Sam", "case", used
                                    "another user under the original correlation",
                                    named |> by (Include "bob-id"),
                                    "Sam",
                                    "named",
                                    WorkItemError.DuplicateCorrelationId
                                    "the creator under another event's correlation", named, "Sam", "title", WorkItemError.DuplicateCorrelationId
                                    "a retry without a user ID", named |> by Skip, "Sam", "no-id", userRequired
                                    "a retry with a blank user ID", named |> by (Include " "), "Sam", "blank-id", userRequired
                                    "a claimed user for an unproven creator", unproven |> by (Include "alice-id"), "tester", "claim", used
                                    "an unproven creator without a user ID", unproven, "tester", "unproven-again", userRequired
                                    "a blank creator sent back", blank, "tester", "blank-again", userRequired
                                    "a new comment without a user ID", comment "new" None |> by Skip, "Sam", "new", userRequired
                                    "an empty comment ID", { comment "empty" None with CommentId = Guid.Empty }, "Sam", "empty", WorkItemError.InvalidCommentId
                                ]

                            let failures = List<string>()

                            for reason, value, principal, correlationId, expectedError in refused do
                                match! send value principal correlationId with
                                | Ok _ -> failures.Add $"{reason}: accepted"
                                | Error error when error.Error = WorkItemError.getErrorMessage expectedError -> ()
                                | Error error -> failures.Add $"{reason}: {error.Error}"

                            Assert.That(failures, Is.Empty, String.Join(Environment.NewLine, failures))

                            // The creator is recognized after a display-name change and under a new correlation ID.
                            let! renamed = send named "Samantha" "renamed-user"
                            Assert.That(Result.isOk renamed, Is.True, "The creator must be able to retry after changing display name.")
                            Assert.That(writes, Is.EqualTo 3, "Retries and refused comments must not write.")
                            Assert.That(serialize (stored ()), Is.EqualTo history)

                            // A write that loses to another user's identical comment must not be mistaken for a saved one.
                            let contested = comment "contested" None

                            silo.Storage.BeforeWrite <-
                                fun _ ->
                                    let events = stored ()
                                    events.Add { Event = WorkItemEventType.CommentAdded contested; Metadata = metadata "contested" 10L }
                                    silo.Storage.Seed(grainId, events)
                                    failwith "Simulated lost write"

                            let! lost = send (contested |> by (Include "bob-id")) "tester" "contested"
                            Assert.That(Result.isOk lost, Is.False, "Bob must not be told that Alice's saved comment is his.")
                            silo.Storage.BeforeWrite <- ignore
                            let! owner = send contested "tester" "contested"
                            Assert.That(Result.isOk owner, Is.True, "Alice's retry must find her saved comment.")
                        }
                        :> Task)
            finally
                (silo :> IAsyncDisposable)
                    .DisposeAsync()
                    .AsTask()
                    .GetAwaiter()
                    .GetResult()
        }
