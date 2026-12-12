namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.UploadSession
open NodaTime
open NUnit.Framework
open System
open System.Threading.Tasks

/// Exercise the production session and Reminder actors over independent persisted documents.
[<Parallelizable(ParallelScope.Self)>]
type UploadSessionCleanupReminderTests() =

    /// Inspect the Reminder that Start actually committed.
    let scheduled (progress: UploadSessionProgressFixture) =
        let session = progress.StoredSession
        let id = Grace.Actors.UploadSession.cleanupReminderId session.RepositoryId session.UploadSessionId
        Assert.That(progress.Reminders.ReminderDocuments.Keys, Is.EquivalentTo [ id ], "Start schedules the derived Reminder")
        let document = progress.Reminders.Document id
        let read () = unbox<ReminderDto> document.Document.Value
        document, read

    /// Confirmations update only the session. Even after restart, the original wakeup remains available.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConfirmationAdvancesTheDeadlineWithoutWritingTheReminder() =
        let progress = UploadSessionProgressFixture()

        ActorTestHarness.withActorContext progress.Factory (fun () ->
            task {
                do! progress.StartAndRegister()
                let document, read = scheduled progress
                let first = read ()
                Assert.That(first.ReminderTime, Is.EqualTo(progress.Started.Plus(Duration.FromMinutes 60L)))
                Assert.That(document.Writes, Is.EqualTo 1)
                Assert.That(progress.Writes, Is.EqualTo 2)
                progress.Reminders.ClearCalls()
                let! confirmed = progress.RequireNewBlockConfirmed()
                Assert.That(confirmed.CommittedWrites, Is.EqualTo 1)
                Assert.That(read (), Is.EqualTo first)
                Assert.That(progress.Reminders.Calls, Is.Empty)
                let! _ = progress.Poll()
                let! _ = progress.ReadSessionAsTheUploadUriRouteDoes()
                let! _ = progress.ReplayConfirmation()
                let! repeated = progress.Handle "repeated" (progress.Confirm "again") (progress.Started.Plus(Duration.FromMinutes 30L))
                Assert.That(Result.isOk repeated.Outcome, Is.True)
                do! progress.Activate()
                let! replay = progress.ReplayConfirmation()
                Assert.That(replay.Outcome, Is.EqualTo(Ok(Some true): Result<bool option, string>))
                Assert.That(progress.Reminders.Calls, Is.Empty)
                Assert.That(progress.Reminders.ReminderDocuments.Count, Is.EqualTo 1)
                Assert.That(document.Writes, Is.EqualTo 1)
                Assert.That(read (), Is.EqualTo first)
            })

    /// Losing a replacement or its reply must leave a usable wakeup. Redelivery cannot grant a fresh hour.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InterruptedEarlyDelivery(lostReply: bool) =
        let progress = UploadSessionProgressFixture()

        ActorTestHarness.withActorContext progress.Factory (fun () ->
            task {
                do! progress.StartAndRegister()
                let document, read = scheduled progress
                let original = read ()
                let! _ = progress.RequireNewBlockConfirmed()
                do! progress.Activate()
                progress.AdvanceTo(original.ReminderTime)
                let fail _ = raise (IO.IOException "move")

                if lostReply then
                    document.AfterCommit <- fail
                else
                    document.BeforeCommit <- fail

                try
                    let! _ = progress.Deliver original
                    Assert.Fail "Expected interrupted move"
                with
                | :? IO.IOException as error -> Assert.That(error.Message, Is.EqualTo "move")

                document.BeforeCommit <- ignore
                document.AfterCommit <- ignore
                Assert.That(progress.StoredSession.ConfirmedBlockUploads, Has.Length.EqualTo 1)
                do! progress.Activate()
                let before = document.Writes
                Assert.That(before, Is.EqualTo(if lostReply then 2 else 1))
                let! _ = progress.ReplayConfirmation()
                let! _ = progress.Poll()
                Assert.That(document.Writes, Is.EqualTo before)
                progress.AdvanceTo(original.ReminderTime.Plus(Duration.FromMinutes 3L))

                let! delivered = progress.Deliver original
                Assert.That(Result.isOk delivered, Is.True)
                Assert.That(document.Writes, Is.EqualTo 2)
                Assert.That((read ()).ReminderTime, Is.EqualTo(progress.Started.Plus(Duration.FromMinutes 70L)))
                Assert.That(progress.Writes, Is.EqualTo 3)
            })
