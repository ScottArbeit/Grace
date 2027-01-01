namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Reminder
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Reminder
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open Orleans
open System
open System.IO
open System.Text
open System.Threading.Tasks

/// Exercises the two scheduling handlers through the failed-save wrapper and an in-memory document store.
[<NonParallelizable>]
type ReminderSchedulingTests() =

    /// A refused write keeps the old time. A lost reply keeps the new time. Both requests can be retried.
    [<TestCase(false, false); TestCase(false, true); TestCase(true, false); TestCase(true, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.Issue1696ScheduleRetry(relative: bool, lostReply: bool) =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromMinutes 2.0)
            let previous = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                        task {
                            let id = Guid.NewGuid()
                            let grain = silo.GrainFactory.GetGrain<IReminderActor> id
                            let key = GrainExtensions.GetGrainId grain

                            let original =
                                { ReminderDto.Default with
                                    ReminderId = id
                                    ActorName = Grace.Actors.Constants.ActorName.Branch
                                    ActorId = $"branchactor/{Guid.NewGuid():N}"
                                    RepositoryId = Guid.NewGuid()
                                    CreatedAt = Instant.FromUtc(2026, 1, 1, 0, 0)
                                    ReminderTime = Instant.FromUtc(2026, 1, 2, 0, 0)
                                    CorrelationId = "original"
                                }

                            silo.Storage.Seed(key, ReminderWrapper(Reminder = original))

                            let handler, body =
                                if relative then
                                    Reminder.Reschedule, serialize (RescheduleReminderParameters(ReminderId = string id, After = "+15m"))
                                else
                                    Reminder.UpdateTime, serialize (UpdateReminderTimeParameters(ReminderId = string id, FireAt = "2027-02-03T04:05:00Z"))

                            /// Bound the relative time by this particular request, including on retry.
                            let send () =
                                task {
                                    let context = EntityNotFoundAnswers.createContext []
                                    context.Items[nameof GraceIds] <- { GraceIds.Default with RepositoryId = original.RepositoryId }
                                    context.Items[Constants.CorrelationId] <- "schedule"
                                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
                                    let start = getCurrentInstant ()
                                    let! answer = EntityNotFoundAnswers.run handler context
                                    return answer, start, getCurrentInstant ()
                                }

                            /// Read storage independently of the activation that attempted the write.
                            let stored () =
                                match silo.Storage.Stored<ReminderWrapper> key with
                                | Some wrapper -> wrapper.Reminder
                                | None -> failwith "The scheduling request lost the stored Reminder."

                            let checkTime (start: Instant) (finish: Instant) =
                                let saved = stored ()
                                Assert.That(saved, Is.EqualTo { original with ReminderTime = saved.ReminderTime; CorrelationId = "schedule" })

                                if relative then
                                    let delay = Duration.FromMinutes 15.0
                                    Assert.That(saved.ReminderTime, Is.InRange(start + delay, finish + delay))
                                else
                                    Assert.That(saved.ReminderTime, Is.EqualTo(Instant.FromUtc(2027, 2, 3, 4, 5)))

                            let mutable clears = 0
                            let mutable writes = 0
                            let mutable reads = 0

                            silo.Storage.BeforeClear <-
                                fun k ->
                                    if k = key then
                                        clears <- clears + 1

                            silo.Storage.BeforeRead <-
                                fun k ->
                                    if k = key then
                                        reads <- reads + 1

                            silo.Storage.BeforeWrite <-
                                fun k ->
                                    if k = key then
                                        writes <- writes + 1

                                        if not lostReply then
                                            raise (IOException "schedule refused")

                            silo.Storage.AfterWrite <-
                                fun k ->
                                    if k = key && lostReply then
                                        raise (IOException "schedule reply lost")

                            let! failed, start, finish = send ()
                            Assert.That(writes, Is.EqualTo 1)
                            Assert.That(failed.Status, Is.EqualTo 500, failed.Body)

                            if lostReply then
                                checkTime start finish
                            else
                                Assert.That(stored (), Is.EqualTo original)

                            Assert.That(clears, Is.Zero, "The first request must never clear the Reminder.")

                            silo.Storage.BeforeWrite <-
                                fun k ->
                                    if k = key then
                                        writes <- writes + 1

                            silo.Storage.AfterWrite <- ignore
                            let! retry, retryStart, retryFinish = send ()
                            Assert.That(retry.Status, Is.EqualTo 200, retry.Body)
                            checkTime retryStart retryFinish
                            Assert.That((reads, writes, clears), Is.EqualTo((2, 2, 0)), "Each activation reads once and each request writes once.")
                        }
                        :> Task)
            finally
                ApplicationContext.loggerFactory <- previous
        }
