namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.UploadSession
open NodaTime
open NUnit.Framework
open System
open System.Threading.Tasks

/// #1276, Reminder decision A, under its derived id: the real UploadSession grain records each request over a stored
/// event document, and the test then makes the Reminder write `inactivityReminderMove` names, against a real Reminder
/// grain over a stored document, as a caller would. No production path writes this Reminder yet, and Start does not
/// create it, so the test stores the session's existing cleanup Reminder itself.
[<Parallelizable(ParallelScope.Self)>]
type UploadSessionCleanupReminderTests() =

    // Stated apart from UploadSessionActor.inactivityWindow, so a changed window fails these assertions.
    let hour = Duration.FromMinutes 60L

    /// #1276, Reminder decision A: genuine progress rewrites the session's one existing cleanup Reminder, under the id
    /// derived from the session, with one Reminder write and nothing else: no new Reminder and no UploadSession write. The
    /// move is a pure decision plus that one recorded Reminder call, so it makes no blob request. A status poll, a replayed confirmation and a repeated confirmation
    /// under a new operation ID move nothing and create nothing. A restarted activation derives the same id, and a
    /// retried confirmation after the restart is a replay that moves nothing.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GenuineProgressMovesTheSessionsOneDerivedCleanupReminder() =
        let progress = UploadSessionProgressFixture()
        let reminders = ReminderDeliveryFixture()

        ActorTestHarness.withActorContext progress.Factory (fun () ->
            task {
                do! progress.StartAndRegister()
                let! session = progress.LiveSession()
                let reminderId = Grace.Actors.UploadSession.cleanupReminderId session.RepositoryId session.UploadSessionId
                // The session's existing cleanup Reminder, due one hour after its Start.
                let existing =
                    ReminderDto.CreateWithId
                        reminderId
                        ActorName.UploadSession
                        "uploadsession/upload-session-progress"
                        session.OwnerId
                        session.OrganizationId
                        session.RepositoryId
                        ReminderTypes.PhysicalDeletion
                        (progress.Started.Plus hour)
                        (ReminderState.UploadSessionPhysicalDeletion(
                            Grace.Actors.UploadSession.createCleanupReminderState session.UploadSessionId session.RepositoryId "start" "store"
                        ))
                        "store"

                let! _ = reminders.StoreReminder existing
                let reminderDocument = reminders.ReminderDocuments[reminderId]
                // The events recorded before the next step, read without committing anything.
                let! (setup: UploadSessionProgressStep) = progress.Poll()
                let recorded = ref setup.CommittedEvents

                /// Makes the one Reminder write the step's move names, if any, as a caller rebuilding the session's
                /// Reminder would, and reports what the move cost.
                let applyMove (step: UploadSessionProgressStep) =
                    task {
                        let decided =
                            step.CommittedEvents[recorded.Value.Length ..]
                            |> Array.toList

                        let move = Grace.Actors.UploadSession.inactivityReminderMove recorded.Value decided
                        recorded.Value <- step.CommittedEvents
                        let reminderWritesBefore = reminderDocument.Writes
                        let sessionWritesBefore = progress.Writes
                        reminders.ClearCalls()

                        match move with
                        | Some (targetId, deadline) -> do! (reminders.Reminder targetId).Create { existing with ReminderTime = deadline } "move"
                        | None -> ()

                        return move, reminderDocument.Writes - reminderWritesBefore, progress.Writes - sessionWritesBefore, reminders.Calls
                    }

                let storedReminder () =
                    match reminderDocument.Document with
                    | Some stored -> unbox<ReminderDto> stored
                    | None -> failwith "The Reminder is not stored."

                // Genuine progress: the block's first confirmation.
                let! confirmed = progress.ConfirmNewBlock()
                let confirmedAt = progress.Started.Plus(Duration.FromMinutes 10L)
                let! move, reminderWrites, sessionWrites, calls = applyMove confirmed
                let afterMove = storedReminder ()

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(move, Is.EqualTo(Some(reminderId, confirmedAt.Plus hour)), "The move names the derived id")
                        Assert.That(reminderWrites, Is.EqualTo 1, "One Reminder write")
                        Assert.That(calls, Is.EqualTo [| "Reminder.Create" |], "The move's only Reminder call is that write")
                        Assert.That(sessionWrites, Is.Zero, "The move writes no UploadSession")
                        Assert.That(reminders.ReminderDocuments.Keys, Is.EquivalentTo [ reminderId ], "No new Reminder")
                        Assert.That(afterMove, Is.EqualTo { existing with ReminderTime = confirmedAt.Plus hour }, "The same Reminder, moved")
                        Assert.That(progress.OtherGrainCalls, Is.EqualTo [| "AcquireUploadHold" |], "The original confirmation acquires the hold"))
                )

                // No genuine progress: each leaves the Reminder as the confirmation moved it.
                let! poll = progress.Poll()
                let! pollMove, pollWrites, _, pollCalls = applyMove poll
                let! replay = progress.ReplayConfirmation()
                let! replayMove, replayWrites, _, replayCalls = applyMove replay

                let! repeated = progress.Handle "repeated confirmation" (progress.Confirm "confirm-again") (progress.Started.Plus(Duration.FromMinutes 30L))

                let! repeatedMove, repeatedWrites, _, repeatedCalls = applyMove repeated

                // A restart: a new activation over the same stored events derives the same id, and a retried confirmation
                // is a replay.
                do! progress.Activate()
                let! restarted = progress.LiveSession()
                let! retried = progress.ReplayConfirmation()
                let! retriedMove, retriedWrites, _, retriedCalls = applyMove retried
                let afterAll = storedReminder ()

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(repeated.CommittedEvents.Length, Is.GreaterThan confirmed.CommittedEvents.Length, "The repeat records an event")

                        for name, noMove, writes, calls in
                            [
                                "status poll", pollMove, pollWrites, pollCalls
                                "replayed confirmation", replayMove, replayWrites, replayCalls
                                "repeated confirmation", repeatedMove, repeatedWrites, repeatedCalls
                                "retried confirmation after a restart", retriedMove, retriedWrites, retriedCalls
                            ] do
                            Assert.That(noMove, Is.EqualTo(None: (ReminderId * Instant) option), $"A {name} moves nothing")
                            Assert.That(writes, Is.Zero, $"A {name} writes no Reminder")
                            Assert.That(calls, Is.Empty, $"A {name} calls no Reminder")

                        Assert.That(
                            Grace.Actors.UploadSession.cleanupReminderId restarted.RepositoryId restarted.UploadSessionId,
                            Is.EqualTo reminderId,
                            "A restarted activation derives the same id"
                        )

                        Assert.That(reminders.ReminderDocuments.Keys, Is.EquivalentTo [ reminderId ], "Still one Reminder")
                        Assert.That(afterAll, Is.EqualTo afterMove, "The Reminder is as the confirmation moved it")

                        Assert.That(
                            progress.OtherGrainCalls,
                            Is.EqualTo [| "AcquireUploadHold"
                                          "AcquireUploadHold" |],
                            "Only distinct confirmation operations acquire the hold"
                        ))
                )
            }
            :> Task)
