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

    /// Only the first confirmation moves the hour. Queries, retries and a second operation for the same block do nothing.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GenuineProgressMovesTheSessionsOneDerivedCleanupReminder() =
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
                let moved = read ()
                Assert.That(confirmed.CommittedWrites, Is.EqualTo 1)
                Assert.That(moved.ReminderId, Is.EqualTo first.ReminderId)
                Assert.That(moved.ReminderTime, Is.EqualTo(progress.Started.Plus(Duration.FromMinutes 70L)))
                Assert.That(progress.Reminders.Calls, Is.EqualTo [| "Reminder.Create" |])
                progress.Reminders.ClearCalls()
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
                Assert.That(document.Writes, Is.EqualTo 2)
                Assert.That(read (), Is.EqualTo moved)
            })

    /// A missed move must be repairable by the old delivery without a client retry or a fresh hour.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InterruptedProgressReminder(lostReply: bool) =
        let progress = UploadSessionProgressFixture()

        ActorTestHarness.withActorContext progress.Factory (fun () ->
            task {
                do! progress.StartAndRegister()
                let document, read = scheduled progress
                let original = read ()
                let fail _ = raise (IO.IOException "move")

                if lostReply then
                    document.AfterCommit <- fail
                else
                    document.BeforeCommit <- fail

                try
                    let! _ = progress.ConfirmNewBlock()
                    Assert.Fail "Expected interrupted move"
                with
                | :? IO.IOException as error -> Assert.That(error.Message, Is.EqualTo "move")

                document.BeforeCommit <- ignore
                document.AfterCommit <- ignore
                Assert.That(progress.StoredSession.ConfirmedBlockUploads, Has.Length.EqualTo 1)
                do! progress.Activate()
                let before = document.Writes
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
