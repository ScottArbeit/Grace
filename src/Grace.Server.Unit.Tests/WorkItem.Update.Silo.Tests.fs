namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.WorkItem
open NUnit.Framework
open Orleans
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading.Tasks

/// Sends updates through the real /work/update handler to the real WorkItem grain in an in-process Orleans silo. Grain
/// storage is in memory, so no hosted resource is used (#1685).
[<NonParallelizable>]
type WorkItemUpdateSiloTests() =

    let ownerId, organizationId, repositoryId, workItemId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

    /// Sends one update request through the server handler.
    let send correlationId (parameters: UpdateWorkItemParameters) =
        parameters.WorkItemId <- string workItemId
        let context = EntityNotFoundAnswers.createContext []
        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
        context.Items[ Constants.CorrelationId ] <- correlationId

        context.Items[ nameof GraceIds ] <-
            { GraceIds.Default with
                OwnerId = ownerId
                OwnerIdString = string ownerId
                OrganizationId = organizationId
                OrganizationIdString = string organizationId
                RepositoryId = repositoryId
                RepositoryIdString = string repositoryId
            }

        EntityNotFoundAnswers.run WorkItem.Update context

    /// An update that changes every field the route accepts.
    let allFields () =
        UpdateWorkItemParameters(
            Title = "new title",
            Status = "Active",
            Constraints = "new constraints",
            Notes = "new notes",
            ArchitecturalNotes = "new architectural notes",
            MigrationNotes = "new migration notes"
        )

    /// The events that update saves, in order.
    let allEvents =
        [
            WorkItemEventType.TitleSet "new title"
            WorkItemEventType.StatusSet WorkItemStatus.Active
            WorkItemEventType.ConstraintsSet "new constraints"
            WorkItemEventType.NotesSet "new notes"
            WorkItemEventType.ArchitecturalNotesSet "new architectural notes"
            WorkItemEventType.MigrationNotesSet "new migration notes"
        ]

    /// Starts a silo that holds one WorkItem with these saved events, and passes the test its grain and a reader for the
    /// events saved after creation.
    let withWorkItem (body: InProcessSilo -> IWorkItemActor -> (unit -> WorkItemEventType list) -> Task<unit>) =
        task {
            let! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            try
                let actor = silo.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId)
                let grainId = GrainExtensions.GetGrainId actor

                silo.Storage.Seed(
                    grainId,
                    List<WorkItemEvent>(
                        [
                            {
                                Event = WorkItemEventType.Created(workItemId, 1L, ownerId, organizationId, repositoryId, "title", None)
                                Metadata = EventMetadata.New "create" "tester"
                            }
                        ]
                    )
                )

                /// Reads the events storage holds after the Created event.
                let saved () =
                    silo
                        .Storage
                        .Stored<List<WorkItemEvent>>(
                            grainId
                        )
                        .Value
                    |> Seq.skip 1
                    |> Seq.map (fun workItemEvent -> workItemEvent.Event)
                    |> Seq.toList

                do!
                    ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                        task {
                            let previousLoggerFactory = ApplicationContext.loggerFactory
                            ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                            try
                                do! body silo actor saved
                            finally
                                ApplicationContext.loggerFactory <- previousLoggerFactory
                        }
                        :> Task)
            finally
                (silo :> IAsyncDisposable)
                    .DisposeAsync()
                    .AsTask()
                    .GetAwaiter()
                    .GetResult()
        }

    /// Whichever way the save fails, storage holds the whole update or none of it. Sending the same request again saves
    /// it once, and does not undo an edit made in between.
    [<TestCase("NoFault")>]
    [<TestCase("Refused")>]
    [<TestCase("ReplyLost")>]
    [<TestCase("RefusedAndReloadFailed")>]
    [<TestCase("ReplyLostAndReloadFailed")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UpdateSavesEveryFieldOnceOrNone(fault: string) =
        withWorkItem (fun silo actor saved ->
            task {
                let mutable faultPending = fault <> "NoFault"
                let mutable failNextRead = false
                let mutable writes = 0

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

                let sender = RecordingServiceBusSender 0
                let restorePublishers = ServiceBusPublishers.redirect sender

                use _ =
                    { new IDisposable with
                        member _.Dispose() = restorePublishers ()
                    }

                let! first = send "update" (allFields ())
                let firstWasSaved = not (fault.StartsWith("Refused", StringComparison.Ordinal))
                Assert.That(saved (), Is.EqualTo(if firstWasSaved then allEvents else []), first.Body)
                Assert.That(writes, Is.EqualTo 1, "One update must cost one write.")

                // The caller hears success only when the grain could confirm the save.
                Assert.That(first.Status, Is.EqualTo(if fault = "NoFault" || fault = "ReplyLost" then 200 else 400), first.Body)

                // Two copies of the retry in flight together save the update at most once.
                let! retries =
                    Task.WhenAll(
                        [|
                            send "update" (allFields ())
                            send "update" (allFields ())
                        |]
                    )

                for retry in retries do
                    Assert.That(retry.Status, Is.EqualTo 200, retry.Body)

                Assert.That(saved (), Is.EqualTo allEvents)

                // Each saved event is published once, in order. As with every WorkItem command, a save the grain could not
                // confirm is never published.
                let published =
                    sender.Accepted
                    |> Seq.choose (fun graceEvent ->
                        match graceEvent with
                        | GraceEvent.WorkItemEvent workItemEvent -> Some workItemEvent.Event
                        | _ -> None)
                    |> Seq.toList

                Assert.That(published, Is.EqualTo(if fault = "ReplyLostAndReloadFailed" then [] else allEvents), "Published events")

                let! workItem = actor.Get "read"

                Assert.That(
                    [
                        workItem.Title
                        string workItem.Status
                        workItem.Constraints
                        workItem.Notes
                        workItem.ArchitecturalNotes
                        workItem.MigrationNotes
                    ],
                    Is.EqualTo(
                        [
                            "new title"
                            "Active"
                            "new constraints"
                            "new notes"
                            "new architectural notes"
                            "new migration notes"
                        ]
                    )
                )

                // A late retry succeeds without a write, so it can't undo a newer edit.
                let! edit = send "edit" (UpdateWorkItemParameters(Title = "newer title"))
                Assert.That(edit.Status, Is.EqualTo 200, edit.Body)
                let history = saved ()
                let writesBeforeRetry = writes
                let! late = send "update" (allFields ())
                Assert.That(late.Status, Is.EqualTo 200, late.Body)

                // The same CorrelationId with other content is not a retry.
                for changed in
                    [
                        UpdateWorkItemParameters(Title = "new title")
                        (let parameters = allFields ()
                         parameters.Status <- "Done"
                         parameters)
                    ] do
                    let! refused = send "update" changed
                    Assert.That(refused.Status, Is.EqualTo 400, refused.Body)
                    Assert.That(refused.Body, Does.Contain(WorkItemError.getErrorMessage WorkItemError.DuplicateCorrelationId))

                Assert.That(saved (), Is.EqualTo history)
                Assert.That(writes, Is.EqualTo writesBeforeRetry, "Retries and refused updates must not write.")
                let! afterRetry = actor.Get "read"
                Assert.That(afterRetry.Title, Is.EqualTo "newer title")
            })

    /// An invalid status saves none of the valid fields sent with it. The grain also refuses a batch that is empty or
    /// carries a command with checks of its own. A single status, as `grace workitem status` sends, saves one event.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InvalidStatusSavesNothingAndSingleStatusStillWorks() =
        withWorkItem (fun silo actor saved ->
            task {
                let mutable writes = 0
                silo.Storage.BeforeWrite <- fun _ -> writes <- writes + 1

                let invalid = allFields ()
                invalid.Status <- "NotAStatus"
                let! refused = send "invalid" invalid
                Assert.That(refused.Status, Is.EqualTo 400, refused.Body)
                Assert.That(refused.Body, Does.Contain(WorkItemError.getErrorMessage WorkItemError.InvalidStatus))

                for commands in
                    [
                        []
                        [
                            WorkItemCommand.SetTitle "new title"
                            WorkItemCommand.AddTag "tag"
                        ]
                    ] do
                    let! batch = actor.Handle (WorkItemCommand.UpdateFields commands) (EventMetadata.New "not-fields" "tester")
                    Assert.That(Result.isError batch, Is.True, $"{commands}")

                Assert.That(writes, Is.EqualTo 0)

                let! single = send "status" (UpdateWorkItemParameters(Status = "Blocked"))
                Assert.That(single.Status, Is.EqualTo 200, single.Body)

                Assert.That(
                    saved (),
                    Is.EqualTo(
                        [
                            WorkItemEventType.StatusSet WorkItemStatus.Blocked
                        ]
                    )
                )
            })

    /// A save that loses to another writer succeeds only when storage holds exactly this batch under its CorrelationId, in
    /// the same order, which is also what makes a later copy of the request a retry. Any other batch belongs to a different
    /// request, so the grain refuses it and publishes nothing.
    [<TestCase("Exact")>]
    [<TestCase("Superset")>]
    [<TestCase("Subset")>]
    [<TestCase("Reordered")>]
    [<TestCase("Repeated")>]
    [<TestCase("OtherValue")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LostSaveSucceedsOnlyWhenTheExactBatchWasSaved(winner: string) =
        withWorkItem (fun silo actor saved ->
            task {
                let title = WorkItemEventType.TitleSet "new title"
                let status = WorkItemEventType.StatusSet WorkItemStatus.Active

                /// What the other writer saved under the same CorrelationId.
                let winning =
                    match winner with
                    | "Exact" -> [ title; status ]
                    | "Superset" ->
                        [
                            title
                            status
                            WorkItemEventType.NotesSet "other notes"
                        ]
                    | "Subset" -> [ title ]
                    | "Reordered" -> [ status; title ]
                    | "Repeated" -> [ title; status; title ]
                    | _ ->
                        [
                            title
                            WorkItemEventType.StatusSet WorkItemStatus.Done
                        ]

                let grainId = GrainExtensions.GetGrainId actor
                let mutable writes = 0

                // The other writer's save lands first, so this grain's conditional write fails and it reloads.
                silo.Storage.BeforeWrite <-
                    fun _ ->
                        writes <- writes + 1

                        let events =
                            silo
                                .Storage
                                .Stored<List<WorkItemEvent>>(
                                    grainId
                                )
                                .Value

                        for workItemEventType in winning do
                            events.Add { Event = workItemEventType; Metadata = EventMetadata.New "shared" "other" }

                        silo.Storage.Seed(grainId, events)
                        failwith "Simulated version conflict"

                let sender = RecordingServiceBusSender 0
                let restorePublishers = ServiceBusPublishers.redirect sender

                use _ =
                    { new IDisposable with
                        member _.Dispose() = restorePublishers ()
                    }

                let send () =
                    actor.Handle
                        (WorkItemCommand.UpdateFields [ WorkItemCommand.SetTitle "new title"
                                                        WorkItemCommand.SetStatus WorkItemStatus.Active ])
                        (EventMetadata.New "shared" "tester")

                let isExact = (winner = "Exact")
                let! lost = send ()
                let! again = send ()
                Assert.That((Result.isOk lost, Result.isOk again), Is.EqualTo((isExact, isExact)), "The lost save and its retry must agree.")

                match again with
                | Error error -> Assert.That(error.Error, Is.EqualTo(WorkItemError.getErrorMessage WorkItemError.DuplicateCorrelationId))
                | Ok _ -> ()

                Assert.That(writes, Is.EqualTo 1, "Neither request may write again.")
                Assert.That(saved (), Is.EqualTo winning, "The other writer's batch must stay as it was.")

                let published =
                    sender.Accepted
                    |> Seq.choose (fun graceEvent ->
                        match graceEvent with
                        | GraceEvent.WorkItemEvent workItemEvent -> Some workItemEvent.Event
                        | _ -> None)
                    |> Seq.toList

                Assert.That(published, Is.EqualTo(if isExact then winning else []), "Published events")
            })
