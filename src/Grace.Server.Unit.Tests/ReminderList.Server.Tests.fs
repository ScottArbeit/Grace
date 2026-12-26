namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Reminder
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Reminder
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Sends list requests to the real Reminder.List handler over made-up Cosmos DB answers (Issue #1696).
[<NonParallelizable>]
type ReminderListTests() =

    let ownerId = Guid.Parse("16960000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("16960000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("16960000-0000-4000-8000-000000000003")

    /// A reminder due at `reminderTime`, named by its ActorId.
    let reminder name reminderTime =
        { ReminderDto.Default with
            ReminderId = Guid.NewGuid()
            ActorId = name
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            ReminderTime = reminderTime
        }

    let second = Instant.FromUtc(2026, 12, 26, 10, 15, 5)

    // The middle four are due within the same second. Stored text drops trailing zeros, so "whole" is stored as "…05Z",
    // which sorts after "…05.1Z" and "…05.5Z" as plain text although it is the earliest.
    let stored =
        [
            reminder "earlier" (second.Minus(Duration.FromMilliseconds 1L))
            reminder "whole" second
            reminder "tenth" (second.Plus(Duration.FromMilliseconds 100L))
            reminder "half" (second.Plus(Duration.FromMilliseconds 500L))
            reminder "halfAndTick" (second.Plus(Duration.FromTicks 5_000_001L))
            reminder "later" (second.Plus(Duration.FromSeconds 1L))
        ]

    /// Whether the query's due conditions keep a reminder. Cosmos DB compares two strings by code point, and a string
    /// compared with a number never matches. A due condition written in any other form fails the test.
    let matchesDueConditions (query: QueryDefinition) (reminder: ReminderDto) =
        use document = JsonDocument.Parse(JsonSerializer.Serialize(reminder, Constants.JsonSerializerOptions))

        let storedText =
            document
                .RootElement
                .GetProperty("ReminderTime")
                .GetString()

        let parameters =
            query.GetQueryParameters()
            |> Seq.map (fun struct (name, value) -> name, value)
            |> Map.ofSeq

        Regex.Matches(query.QueryText, @"AND (?<left>[^\r\n]*?) (?<operator>>=|<=) (?<parameter>@\w+)")
        |> Seq.forall (fun condition ->
            let left =
                match condition.Groups["left"].Value with
                | "c.State.Reminder.ReminderTime" -> storedText
                | "REPLACE(c.State.Reminder.ReminderTime, \"Z\", \"\")" -> storedText.Replace("Z", "")
                | other -> failwith $"Unexpected due condition on {other}."

            match parameters[condition.Groups["parameter"].Value] with
            | :? string as bound ->
                let order = String.CompareOrdinal(left, bound)
                if condition.Groups["operator"].Value = ">=" then order >= 0 else order <= 0
            | _ -> false)

    /// Sends one list request and returns what the handler wrote and how many pages it read.
    let list (dueAfter: string) (dueBefore: string) (answer: QueryDefinition -> Result<obj array, exn> list) =
        task {
            let container = RecordingCosmosContainer answer
            let mutable written = Unchecked.defaultof<WrittenAnswer>
            let previousLoggerFactory = ApplicationContext.loggerFactory
            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext
                        (ActorTestHarness.grainFactory (fun kind key -> failwith $"Unexpected grain {kind.Name}/{key}."))
                        (fun () ->
                            task {
                                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                                Grace.Actors.Context.setCosmosContainer container
                                let context = EntityNotFoundAnswers.createContext []

                                context.Items[ nameof GraceIds ] <-
                                    { GraceIds.Default with
                                        OwnerId = ownerId
                                        OwnerIdString = string ownerId
                                        OrganizationId = organizationId
                                        OrganizationIdString = string organizationId
                                        RepositoryId = repositoryId
                                        RepositoryIdString = string repositoryId
                                    }

                                let parameters = ListRemindersParameters(MaxCount = 100, DueAfter = dueAfter, DueBefore = dueBefore)
                                context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
                                let! answer = EntityNotFoundAnswers.run Reminder.List context
                                written <- answer
                            }
                            :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                ApplicationContext.loggerFactory <- previousLoggerFactory

            return written, container.PagesRead
        }

    /// One page of stored reminders, as the query selects them.
    let page (reminders: ReminderDto list) : Result<obj array, exn> =
        reminders
        |> List.map (fun reminder -> box (Grace.Actors.Services.ReminderValue(Reminder = reminder)))
        |> Array.ofList
        |> Ok

    /// Both due filters include a reminder due exactly at the given time and compare by time, not by stored text.
    [<TestCase("", "", "earlier whole tenth half halfAndTick later")>]
    [<TestCase("2026-12-26T10:15:05Z", "", "whole tenth half halfAndTick later")>]
    [<TestCase("2026-12-26T10:15:05.5Z", "", "half halfAndTick later")>]
    [<TestCase("", "2026-12-26T10:15:05Z", "earlier whole")>]
    [<TestCase("", "2026-12-26T10:15:05.5Z", "earlier whole tenth half")>]
    [<TestCase("2026-12-26T10:15:05.1Z", "2026-12-26T10:15:05.500Z", "tenth half")>]
    [<TestCase("2026-12-26T10:15:07Z", "", "")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DueFiltersKeepTheMatchingReminders(dueAfter: string, dueBefore: string, expected: string) =
        task {
            let! written, _ =
                list dueAfter dueBefore (fun query ->
                    [
                        stored
                        |> List.filter (matchesDueConditions query)
                        |> page
                    ])

            Assert.That(written.Status, Is.EqualTo 200, written.Body)

            let returned =
                (deserialize<GraceReturnValue<ReminderDto array>> written.Body)
                    .ReturnValue
                |> Array.map (fun reminder -> reminder.ActorId)
                |> String.concat " "

            Assert.That(returned, Is.EqualTo expected)
        }

    /// A failed read is an error, whether it is the first page or follows a page of reminders.
    [<TestCase(0)>]
    [<TestCase(1)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedReadIsAnErrorAndNotAShorterList(pagesBeforeFailure: int) =
        task {
            let failure: Result<obj array, exn> = Error(CosmosException("made-up failure", Net.HttpStatusCode.ServiceUnavailable, 0, "1696", 0.0))

            let! written, pagesRead =
                list "" "" (fun _ ->
                    List.replicate pagesBeforeFailure (page stored)
                    @ [ failure ])

            Assert.That(pagesRead, Is.EqualTo(pagesBeforeFailure + 1))
            Assert.That(written.Status, Is.EqualTo 500, written.Body)
            Assert.That(EntityNotFoundAnswers.messageOf written.Body, Does.Contain "made-up failure")
        }
