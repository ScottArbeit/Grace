namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Reminder
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Reminder
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NodaTime.Text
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

    /// The names of these reminders, in order.
    let names (reminders: ReminderDto seq) = reminders |> Seq.map (fun reminder -> reminder.ActorId) |> String.concat " "

    /// A reminder's ReminderTime as Cosmos DB stores it.
    let storedText (reminder: ReminderDto) =
        use document = JsonDocument.Parse(JsonSerializer.Serialize(reminder, Constants.JsonSerializerOptions))

        document.RootElement.GetProperty("ReminderTime").GetString()

    /// The left side of a due condition that Cosmos DB can look up in its index.
    let indexed = "c.State.Reminder.ReminderTime"

    /// Whether the query's due conditions on the `considered` left sides keep a reminder. Cosmos DB compares two strings by
    /// code point, and a string compared with a number never matches. A due condition in any other form fails the test.
    let matchesDueConditions (considered: string -> bool) (query: QueryDefinition) (reminder: ReminderDto) =
        let storedText = storedText reminder

        let parameters =
            query.GetQueryParameters()
            |> Seq.map (fun struct (name, value) -> name, value)
            |> Map.ofSeq

        Regex.Matches(query.QueryText, @"AND (?<left>[^\r\n]*?) (?<operator>>=|<=) (?<parameter>@\w+)")
        |> Seq.filter (fun condition -> considered condition.Groups["left"].Value)
        |> Seq.forall (fun condition ->
            let left =
                match condition.Groups["left"].Value with
                | left when left = indexed -> storedText
                | "REPLACE(c.State.Reminder.ReminderTime, \"Z\", \"\")" -> storedText.Replace("Z", "")
                | other -> failwith $"Unexpected due condition on {other}."

            match parameters[condition.Groups["parameter"].Value] with
            | :? string as bound ->
                let order = String.CompareOrdinal(left, bound)
                if condition.Groups["operator"].Value = ">=" then order >= 0 else order <= 0
            | _ -> false)

    /// One page of stored reminders, as the query selects them.
    let page (reminders: ReminderDto list) : Result<obj array, exn> =
        reminders
        |> List.map (fun reminder -> box (Grace.Actors.Services.ReminderValue(Reminder = reminder)))
        |> Array.ofList
        |> Ok

    /// Answers the query's due conditions, ORDER BY ReminderTime and TOP over `reminders`, in pages of `pageSize`.
    let answerFrom (reminders: ReminderDto list) (pageSize: int) (query: QueryDefinition) =
        let matching =
            reminders
            |> List.filter (matchesDueConditions (fun _ -> true) query)
            |> List.sortWith (fun left right -> String.CompareOrdinal(storedText left, storedText right))

        let selected =
            if query.QueryText.Contains "TOP @maxCount" then
                let struct (_, maxCount) =
                    query.GetQueryParameters()
                    |> Seq.find (fun struct (name, _) -> name = "@maxCount")

                matching |> List.truncate (unbox<int> maxCount)
            else
                matching

        match List.chunkBySize pageSize selected with
        | [] -> [ page [] ]
        | pages -> pages |> List.map page

    /// Sends one list request and returns what the handler wrote and the container it asked.
    let list (maxCount: int) (dueAfter: string) (dueBefore: string) (answer: QueryDefinition -> Result<obj array, exn> list) =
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

                                context.Items[nameof GraceIds] <-
                                    { GraceIds.Default with
                                        OwnerId = ownerId
                                        OwnerIdString = string ownerId
                                        OrganizationId = organizationId
                                        OrganizationIdString = string organizationId
                                        RepositoryId = repositoryId
                                        RepositoryIdString = string repositoryId
                                    }

                                let parameters = ListRemindersParameters(MaxCount = maxCount, DueAfter = dueAfter, DueBefore = dueBefore)
                                context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
                                let! answer = EntityNotFoundAnswers.run Reminder.List context
                                written <- answer
                            }
                            :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                ApplicationContext.loggerFactory <- previousLoggerFactory

            return written, container
        }

    /// The names of the reminders in a successful answer, in order.
    let returned (written: WrittenAnswer) =
        Assert.That(written.Status, Is.EqualTo 200, written.Body)

        (deserialize<GraceReturnValue<ReminderDto array>> written.Body).ReturnValue
        |> names

    /// Runs a manual Reminder command against the same simulated documents used for delivery.
    let runCommand (fixture: ReminderDeliveryFixture) assignments handler body =
        task {
            let mutable written = Unchecked.defaultof<WrittenAnswer>
            let previous = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext fixture.Factory (fun () ->
                        task {
                            let context = EntityNotFoundAnswers.createContext assignments

                            context.Items[nameof GraceIds] <-
                                { GraceIds.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }

                            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(body: string))
                            let! answer = EntityNotFoundAnswers.run handler context
                            written <- answer
                        }
                        :> Task)
            finally
                ApplicationContext.loggerFactory <- previous

            return written
        }

    /// A reader cannot dispatch writes. An authorized caller sees the same answer before and after
    /// another Repository stores the requested ID, and neither request changes the stored Reminder.
    [<TestCase("get"); TestCase("delete"); TestCase("updateTime"); TestCase("reschedule")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReminderIdIsScopedToTheAuthorizedRepository(command: string) =
        task {
            let fixture = ReminderDeliveryFixture()
            let original = { reminder "branchactor/16960000000040008000000000000004" second with ActorName = "BranchActor"; RepositoryId = Guid.NewGuid() }
            let id = string original.ReminderId

            let handler, body =
                match command with
                | "get" -> Reminder.Get, serialize (GetReminderParameters(ReminderId = id))
                | "delete" -> Reminder.Delete, serialize (DeleteReminderParameters(ReminderId = id))
                | "updateTime" -> Reminder.UpdateTime, serialize (UpdateReminderTimeParameters(ReminderId = id, FireAt = "2035-02-03T04:05:00Z"))
                | "reschedule" -> Reminder.Reschedule, serialize (RescheduleReminderParameters(ReminderId = id, After = "+15m"))
                | _ -> invalidArg (nameof command) command

            let scope = Scope.Repository(ownerId, organizationId, repositoryId)

            let operation, role =
                if command = "get" then
                    Operation.RepositoryRead, "RepositoryReader"
                else
                    Operation.RepositoryAdmin, "RepositoryAdmin"

            let guard =
                AuthorizationMiddleware.requiresPermission operation (fun _ -> Task.FromResult(Resource.Repository(ownerId, organizationId, repositoryId)))

            let mutable dispatched = false

            let guarded next =
                guard (fun context ->
                    dispatched <- true
                    handler next context)

            let send role = runCommand fixture [ EntityNotFoundAnswers.assignment scope role ] guarded body

            let! missing = send role
            Assert.That(missing.Status, Is.EqualTo(if command = "get" then 200 else 400), missing.Body)
            do! ActorTestHarness.withActorContext fixture.Factory (fun () -> fixture.StoreReminder original :> Task)
            let document = fixture.Document original.ReminderId
            let writes = document.Writes
            fixture.ClearCalls()
            dispatched <- false

            if command <> "get" then
                let! denied = send "RepositoryReader"
                Assert.That(denied.Status, Is.EqualTo 403, denied.Body)
                Assert.That(dispatched, Is.False)
                Assert.That(fixture.Calls, Is.Empty)

            let! foreign = send role
            Assert.That(dispatched, Is.True)
            Assert.That(foreign.Status, Is.EqualTo missing.Status, foreign.Body)

            // Both requests use the same ID. Only the response timestamp can differ.
            let payload (answer: WrittenAnswer) =
                let value = Nodes.JsonNode.Parse(answer.Body).AsObject()
                value.Remove("EventTime") |> ignore
                value

            Assert.That(Nodes.JsonNode.DeepEquals(payload missing, payload foreign), Is.True, foreign.Body)
            Assert.That(fixture.Calls, Does.Contain "Reminder.Get")
            Assert.That(fixture.Calls, Is.SubsetOf [| "Reminder.Exists"; "Reminder.Get" |])
            Assert.That(document.Writes, Is.EqualTo writes)
            Assert.That(document.ClearAttempts, Is.Zero)
        }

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
            let! written, container = list 100 dueAfter dueBefore (answerFrom stored 100)

            Assert.That(returned written, Is.EqualTo expected)

            // The conditions the index can answer must already leave out every reminder outside the seconds of the bounds.
            let boundSecond (text: string) fallback =
                if text = "" then
                    fallback
                else
                    (InstantPattern.ExtendedIso.Parse text).Value.ToUnixTimeSeconds()

            let expectedFromIndex =
                stored
                |> List.filter (fun reminder ->
                    let second = reminder.ReminderTime.ToUnixTimeSeconds()

                    second >= boundSecond dueAfter Int64.MinValue
                    && second <= boundSecond dueBefore Int64.MaxValue)
                |> names

            let fromIndex =
                stored
                |> List.filter (matchesDueConditions ((=) indexed) (Seq.exactlyOne container.Received))
                |> names

            Assert.That(fromIndex, Is.EqualTo expectedFromIndex)
        }

    /// MaxCount keeps the earliest reminders by time, also when it cuts through a second whose reminders Cosmos DB returns in
    /// another order. Reading stops at the first reminder after that second.
    [<TestCase(1, 1, "earlier", 2)>]
    [<TestCase(2, 1, "earlier whole", 6)>]
    [<TestCase(4, 2, "earlier whole tenth half", 3)>]
    [<TestCase(5, 1, "earlier whole tenth half halfAndTick", 6)>]
    [<TestCase(6, 1, "earlier whole tenth half halfAndTick later", 7)>]
    [<TestCase(3, 100, "earlier whole tenth", 1)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.MaxCountKeepsTheEarliestReminders(maxCount: int, pageSize: int, expected: string, expectedPagesRead: int) =
        task {
            let muchLater = List.init 20 (fun index -> reminder $"muchLater{index}" (second.Plus(Duration.FromSeconds(int64 (index + 10)))))

            let! written, container = list maxCount "" "" (answerFrom (stored @ muchLater) pageSize)

            Assert.That(returned written, Is.EqualTo expected)
            Assert.That(container.PagesRead, Is.EqualTo expectedPagesRead)
        }

    /// A due filter that isn't a time answers 400 with the filter's name and value, and nothing is read.
    [<TestCase("yesterday", "", "DueAfter", "yesterday")>]
    [<TestCase("", "2026-12-26", "DueBefore", "2026-12-26")>]
    [<TestCase("2026-12-26T10:15:05Z", "2026-13-26T10:15:05Z", "DueBefore", "2026-13-26T10:15:05Z")>]
    [<TestCase(" ", "tomorrow", "DueAfter", "' '")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUnreadableDueFilterIsRefused(dueAfter: string, dueBefore: string, name: string, value: string) =
        task {
            let! written, container = list 100 dueAfter dueBefore (answerFrom stored 100)

            Assert.That(written.Status, Is.EqualTo 400, written.Body)
            let message = EntityNotFoundAnswers.messageOf written.Body
            Assert.That(message, Does.Contain name)
            Assert.That(message, Does.Contain value)
            Assert.That(container.Received, Is.Empty)
        }

    /// A failed read is an error, whether it is the first page or follows a page of reminders.
    [<TestCase(0)>]
    [<TestCase(1)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedReadIsAnErrorAndNotAShorterList(pagesBeforeFailure: int) =
        task {
            let failure: Result<obj array, exn> = Error(CosmosException("made-up failure", Net.HttpStatusCode.ServiceUnavailable, 0, "1696", 0.0))

            let! written, container = list 100 "" "" (fun _ -> List.replicate pagesBeforeFailure (page stored) @ [ failure ])

            Assert.That(container.PagesRead, Is.EqualTo(pagesBeforeFailure + 1))
            Assert.That(written.Status, Is.EqualTo 500, written.Body)
            Assert.That(EntityNotFoundAnswers.messageOf written.Body, Does.Contain "made-up failure")
        }

    /// A storage refusal must reach the administrator and leave the same Reminder listed.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.Issue1696RejectedDelete() =
        task {
            let fixture = ReminderDeliveryFixture()
            let original = { reminder "branchactor/16960000000040008000000000000004" second with ActorName = "BranchActor" }
            do! ActorTestHarness.withActorContext fixture.Factory (fun () -> fixture.StoreReminder original :> Task)
            fixture.RejectClears original.ReminderId
            let! written = runCommand fixture [] Reminder.Delete (serialize (DeleteReminderParameters(ReminderId = string original.ReminderId)))
            let document = fixture.Document original.ReminderId
            Assert.That(document.RejectedClears, Is.EqualTo 1)
            let! listed, _ = list 100 "" "" (answerFrom (document.Document |> Option.toList |> List.map unbox<ReminderDto>) 100)
            Assert.That(returned listed, Is.EqualTo original.ActorId)
            Assert.That(written.Status, Is.EqualTo 500, written.Body)
            Assert.That(EntityNotFoundAnswers.messageOf written.Body, Does.Contain "If-Match failed")
        }

    /// An abbreviated name has no delivery handler. The error must tell the caller which names work.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.Issue1696UnsupportedCreate() =
        task {
            let fixture = ReminderDeliveryFixture()

            let parameters =
                CreateReminderParameters(
                    ActorName = "Branch",
                    ActorId = "branchactor/16960000000040008000000000000004",
                    ReminderType = "PhysicalDeletion",
                    FireAt = "2026-12-26T10:15:05Z"
                )

            let! written = runCommand fixture [] Reminder.Create (serialize parameters)
            Assert.That(written.Status, Is.EqualTo 400, written.Body)
            let message = EntityNotFoundAnswers.messageOf written.Body

            for name in
                [
                    "OwnerActor"
                    "OrganizationActor"
                    "RepositoryActor"
                    "BranchActor"
                    "DirectoryVersionActor"
                    "ReferenceActor"
                    "UploadSessionActor"
                    "ArtifactActor"
                    "DiffActor"
                ] do
                Assert.That(message, Does.Contain name)

            Assert.That(fixture.Calls, Is.Empty)
        }
