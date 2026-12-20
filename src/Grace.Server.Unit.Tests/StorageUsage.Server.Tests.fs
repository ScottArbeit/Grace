namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Types.Authorization
open Grace.Types.Usage
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Security.Claims
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Exercises `GET /usage/storage` through the real permission evaluator and Giraffe handler, without hosting.
[<NonParallelizable>]
type StorageUsageReadTests() =
    let originalEnvironment = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment)
    let mutable originalLogger: Microsoft.Extensions.Logging.ILoggerFactory = null
    let ownerId = Guid.Parse("0f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9a01")
    let organizationId = Guid.Parse("0f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9a02")
    let repositoryId = Guid.Parse("0f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9a03")
    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "storage-usage-test" }
    let query = $"?OwnerId={ownerId}&OrganizationId={organizationId}&RepositoryId={repositoryId}"

    /// Runs one request. `role` is the caller's only assignment; `repository` is what the repository lookup finds.
    let invokeWithCounts authenticated (role: string) (queryText: string) (repository: string) (scenario: string) =
        task {
            // ASP.NET Core sets the current activity in a hosted request; the shared result helpers expect one.
            use activity = new System.Diagnostics.Activity("storage-usage-test")
            activity.Start() |> ignore
            let mutable revoked = false
            let mutable reads = 0
            let mutable loads = 0
            let context = DefaultHttpContext()
            context.Request.QueryString <- QueryString queryText
            context.Response.Body <- new MemoryStream()

            if authenticated then
                context.User <-
                    ClaimsPrincipal(
                        ClaimsIdentity(
                            [
                                Claim(PrincipalMapper.GraceUserIdClaim, principal.PrincipalId)
                            ],
                            "test"
                        )
                    )

            /// Supplies fresh assignments on each permission check; a slow check answers long after the test's budget,
            /// and a failing loader throws on every check or only on the re-check after the reads.
            let assignments (scope, _) =
                task {
                    loads <- loads + 1

                    match scope with
                    | Scope.Repository _ when
                        scenario = "fallback-fails"
                        || (scenario = "fallback-recheck-fails" && reads > 0)
                        ->
                        raise (TimeoutException "private assignment lookup detail")
                    | _ -> ()

                    if scenario = "slow-first-check" then do! Task.Delay 2000

                    match scenario with
                    | "loader-fails" -> raise (TimeoutException "private assignment lookup detail")
                    | "loader-fails-second-check" when reads > 0 -> raise (TimeoutException "private assignment lookup detail")
                    | _ -> ()

                    let roleScope =
                        match role with
                        | "SystemAdmin"
                        | "SystemOperator" -> Scope.System
                        | "OrganizationAdmin" -> Scope.Organization(ownerId, organizationId)
                        | "RepositoryAdmin" -> Scope.Repository(ownerId, organizationId, repositoryId)
                        | "OtherOwnerAdmin" -> Scope.Owner(Guid.NewGuid())
                        | _ -> Scope.Owner ownerId

                    return
                        if not revoked && scope = roleScope && role <> "None" then
                            [
                                {
                                    Principal = principal
                                    Scope = scope
                                    RoleId = if role = "OtherOwnerAdmin" then "OwnerAdmin" else role
                                    Source = "test"
                                    SourceDetail = None
                                    CreatedAt = Instant.FromUnixTimeSeconds 0L
                                }
                            ]
                        else
                            []
                }

            let evaluator = GracePermissionEvaluator(assignments, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            context.RequestServices <- services

            let lookup _ _ (_: CancellationToken) =
                task {
                    reads <- reads + 1
                    if scenario = "revoke-during-lookup" then revoked <- true

                    return
                        match repository with
                        | "exists" -> Some(ownerId, organizationId)
                        | "other-owner" -> Some(Guid.NewGuid(), organizationId)
                        | "other-organization" -> Some(ownerId, Guid.NewGuid())
                        | _ -> None
                }

            let readBytes _ _ (_: CancellationToken) =
                task {
                    reads <- reads + 1
                    if scenario = "revoke-during-read" then revoked <- true
                    if scenario = "meter-failure" then failwith "private meter details"
                    return 2765L
                }

            let budget =
                if scenario = "slow-first-check" then
                    TimeSpan.FromMilliseconds 200.0
                else
                    StorageUsage.RouteBudget

            let! _ = StorageUsage.handleWith budget lookup readBytes (fun ctx -> Task.FromResult(Some ctx)) context
            context.Response.Body.Position <- 0L
            use reader = new StreamReader(context.Response.Body)
            let! body = reader.ReadToEndAsync()
            return context.Response.StatusCode, body, reads, loads
        }

    /// Runs a request when only the response and data reads matter.
    let invoke authenticated role queryText repository scenario =
        task {
            let! status, body, reads, _ = invokeWithCounts authenticated role queryText repository scenario
            return status, body, reads
        }

    /// Reads the error text so two responses can be compared without their correlation ids.
    let errorText (body: string) =
        use document = JsonDocument.Parse body

        document
            .RootElement
            .GetProperty("Error")
            .GetString()

    /// Drops the one field that differs between two otherwise identical answers: when the error was created.
    let withoutEventTime (body: string) =
        let node =
            System
                .Text
                .Json
                .Nodes
                .JsonNode
                .Parse(body)
                .AsObject()

        node.Remove("EventTime") |> ignore
        node.ToJsonString()

    /// True when a response body carries the byte count the test meter reports, as a JSON number or as a standalone number
    /// in any property name or string value. A plain substring check also matches the count's digits inside
    /// timestamps, correlation ids, and GUIDs, so each string is split into tokens and a token must equal the count.
    let disclosesMeteredBytes (body: string) =
        let meteredBytes = 2765m
        let separators = " \t\r\n:;\"'()[]{}=/".ToCharArray()

        let isMeteredBytes (text: string) =
            text.Split(separators)
            |> Array.exists (fun token ->
                match
                    Decimal.TryParse
                        (
                            token.TrimEnd([| '.'; ',' |]),
                            Globalization.NumberStyles.AllowDecimalPoint
                            ||| Globalization.NumberStyles.AllowThousands,
                            Globalization.CultureInfo.InvariantCulture
                        )
                    with
                | true, value -> value = meteredBytes
                | _ -> false)

        let rec carries (element: JsonElement) =
            match element.ValueKind with
            | JsonValueKind.Number ->
                match element.TryGetDecimal() with
                | true, value -> value = meteredBytes
                | _ -> false
            | JsonValueKind.String -> isMeteredBytes (element.GetString())
            | JsonValueKind.Array -> element.EnumerateArray() |> Seq.exists carries
            | JsonValueKind.Object ->
                element.EnumerateObject()
                |> Seq.exists (fun property ->
                    isMeteredBytes property.Name
                    || carries property.Value)
            | _ -> false

        // A plain-text body, such as the bare 403, is scanned as one string.
        try
            use document = JsonDocument.Parse body
            carries document.RootElement
        with
        | :? JsonException -> isMeteredBytes body

    [<OneTimeSetUp>]
    member _.SetUp() =
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, "Local")
        originalLogger <- ApplicationContext.loggerFactory
        ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

    [<OneTimeTearDown>]
    member _.TearDown() =
        ApplicationContext.loggerFactory <- originalLogger
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, originalEnvironment)

    /// Without applicable administration, existing and missing Repositories get the same answer before lookup.
    [<TestCase("None")>]
    [<TestCase("OwnerReader")>]
    [<TestCase("SystemReader")>]
    [<TestCase("OtherOwnerAdmin")>]
    member _.``a caller without administration gets the same answer for hidden and missing Repositories``(role: string) =
        task {
            let! hiddenStatus, hiddenBody, hiddenReads = invoke true role query "exists" "success"
            let! missingStatus, missingBody, missingReads = invoke true role query "missing" "success"

            Assert.That(hiddenReads, Is.Zero, "A hidden repository was read before authorization.")
            Assert.That(missingReads, Is.Zero, "A missing repository was looked up before authorization.")
            Assert.That(hiddenStatus, Is.EqualTo 403)
            Assert.That(missingStatus, Is.EqualTo hiddenStatus)
            Assert.That(missingBody, Is.EqualTo hiddenBody)
            Assert.That(disclosesMeteredBytes hiddenBody, Is.False, hiddenBody)
        }

    /// Direct and inherited administrators get the same partial reading, with two fresh decisions.
    [<TestCase("OwnerAdmin", 4)>]
    [<TestCase("SystemAdmin", 4)>]
    [<TestCase("SystemOperator", 4)>]
    [<TestCase("OrganizationAdmin", 12)>]
    [<TestCase("RepositoryAdmin", 12)>]
    member _.``administrators read manifest bytes with partial coverage``(role: string, expectedLoads: int) =
        task {
            let! status, body, reads, loads = invokeWithCounts true role query "exists" "success"
            Assert.That(status, Is.EqualTo 200, body)
            Assert.That(reads, Is.EqualTo 2)
            Assert.That(loads, Is.EqualTo expectedLoads)
            use document = JsonDocument.Parse body
            let usage = document.RootElement.GetProperty("ReturnValue")
            Assert.That(usage.GetProperty("MeasuredAt").GetString(), Is.Not.Empty)
            Assert.That(usage.GetProperty("Coverage").GetString(), Is.EqualTo "partial")

            Assert.That(
                usage
                    .GetProperty("Scope")
                    .GetProperty("RepositoryId")
                    .GetGuid(),
                Is.EqualTo repositoryId
            )

            let classes =
                usage
                    .GetProperty("ContentClasses")
                    .EnumerateArray()
                |> Seq.toList

            Assert.That(
                classes[0]
                    .GetProperty("ContentClass")
                    .GetString(),
                Is.EqualTo "manifestBackedFiles"
            )

            Assert.That(
                classes[0]
                    .GetProperty("RetainedLogicalBytes")
                    .GetInt64(),
                Is.EqualTo 2765L
            )

            Assert.That(
                classes.Tail
                |> List.map (fun item -> item.GetProperty("ContentClass").GetString(), item.GetProperty("Counted").GetBoolean()),
                Is.EqualTo [ "wholeFiles", false
                             "workItemText", false
                             "artifactPayloads", false ]
            )
        }

    /// Administration extends to the supplied scope only.
    [<TestCase("RepositoryAdmin", "RepositoryId")>]
    [<TestCase("OrganizationAdmin", "OrganizationId")>]
    [<TestCase("OrganizationAdmin", "OwnerId")>]
    member _.``an assignment outside the requested scope stops before lookup``(role: string, field: string) =
        task {
            let id =
                match field with
                | "RepositoryId" -> repositoryId
                | "OrganizationId" -> organizationId
                | _ -> ownerId

            let other = query.Replace(string id, string (Guid.NewGuid()))
            let! status, body, reads, loads = invokeWithCounts true role other "exists" "success"
            Assert.That(status, Is.EqualTo 403, body)
            Assert.That(reads, Is.Zero)
            Assert.That(loads, Is.EqualTo 6)
        }

    /// Missing and mismatched results still require a fresh decision before the 404.
    [<TestCase("missing", "success", 404, 1, 12)>]
    [<TestCase("other-organization", "success", 404, 1, 12)>]
    [<TestCase("other-owner", "success", 404, 1, 12)>]
    [<TestCase("missing", "revoke-during-lookup", 403, 1, 12)>]
    [<TestCase("exists", "revoke-during-read", 403, 2, 12)>]
    [<TestCase("exists", "loader-fails", 503, 0, 2)>]
    [<TestCase("exists", "loader-fails-second-check", 503, 2, 8)>]
    [<TestCase("exists", "fallback-fails", 503, 0, 6)>]
    [<TestCase("exists", "fallback-recheck-fails", 503, 2, 12)>]
    member _.``Repository administration preserves failure responses and read limits``
        (
            repository: string,
            scenario: string,
            expected: int,
            expectedReads: int,
            expectedLoads: int
        ) =
        task {
            let! status, body, reads, loads = invokeWithCounts true "RepositoryAdmin" query repository scenario
            Assert.That(status, Is.EqualTo expected, body)
            Assert.That(reads, Is.EqualTo expectedReads)
            Assert.That(loads, Is.EqualTo expectedLoads)
            Assert.That(body, Does.Not.Contain "private")
            Assert.That(disclosesMeteredBytes body, Is.False, body)
        }

    /// An OwnerAdmin sees the same 404 for a missing repository and one recorded under another owner or organization.
    [<TestCase("missing")>]
    [<TestCase("other-owner")>]
    [<TestCase("other-organization")>]
    member _.``an owner admin gets not found for a repository outside the scope``(repository: string) =
        task {
            let! status, body, _ = invoke true "OwnerAdmin" query repository "success"
            Assert.That(status, Is.EqualTo 404)
            Assert.That(errorText body, Is.EqualTo "Repository was not found.")
        }

    /// Permission revoked while the meter was read answers 403 and discloses nothing.
    [<Test>]
    member _.``permission is checked again after the read``() =
        task {
            let! status, body, _ = invoke true "OwnerAdmin" query "exists" "revoke-during-read"
            Assert.That(status, Is.EqualTo 403)
            Assert.That(disclosesMeteredBytes body, Is.False, body)
        }

    /// A meter failure is a retryable 503 without private details.
    [<Test>]
    member _.``a meter failure is a retryable unavailable answer``() =
        task {
            let! status, body, _ = invoke true "OwnerAdmin" query "exists" "meter-failure"
            Assert.That(status, Is.EqualTo 503)
            Assert.That(body, Does.Not.Contain "private")
        }

    /// A lookup that outlives the route's deadline is a retryable 503, not evidence that the repository is missing.
    [<Test>]
    member _.``a lookup that outlives the deadline is unavailable rather than not found``() =
        task {
            use deadline = new CancellationTokenSource()
            let scope = { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }

            let lookup (_: CancellationToken) =
                task {
                    deadline.Cancel()
                    return None
                }

            let! outcome =
                StorageUsage.readWith
                    ignore
                    (fun () -> Task.FromResult(Decided(Allowed "test")))
                    lookup
                    (fun _ -> Task.FromResult 0L)
                    (fun () -> Instant.FromUnixTimeSeconds 0L)
                    scope
                    deadline.Token

            Assert.That(outcome, Is.EqualTo StorageUsage.Unavailable)
        }

    /// A permission check that the deadline cuts short is a retryable 503, not a 403 or 404.
    [<Test>]
    member _.``a permission check that outlives the deadline is unavailable``() =
        task {
            use deadline = new CancellationTokenSource()
            let scope = { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }
            let never = TaskCompletionSource<PermissionEvaluation>()

            let check () =
                deadline.Cancel()
                never.Task

            let! outcome =
                StorageUsage.readWith
                    ignore
                    check
                    (fun _ -> Task.FromResult None)
                    (fun _ -> Task.FromResult 0L)
                    (fun () -> Instant.FromUnixTimeSeconds 0L)
                    scope
                    deadline.Token

            Assert.That(outcome, Is.EqualTo StorageUsage.Unavailable)
        }

    /// The route's deadline covers the first permission check too: a check that never answers is a retryable 503
    /// within the budget, and nothing is read.
    [<Test>]
    member _.``a first permission check that outlives the deadline is unavailable and reads nothing``() =
        task {
            let! status, body, reads = invoke true "OwnerAdmin" query "exists" "slow-first-check"
            Assert.That(status, Is.EqualTo 503, body)
            Assert.That(reads, Is.Zero)
            Assert.That(errorText body, Is.EqualTo "Permission could not be checked in time. Retry the request.")
        }

    /// An evaluator that fails on the re-check is a retryable 503 with the reason reported, not a 403 the client would
    /// not retry. The first check already confirmed OwnerAdmin, so the 503 reveals nothing.
    [<Test>]
    member _.``a re-check that throws is unavailable and reported``() =
        task {
            let scope = { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }
            let reported = Collections.Generic.List<exn>()

            let! outcome =
                StorageUsage.readWith
                    reported.Add
                    (fun () -> Task.FromResult(CouldNotEvaluate(InvalidOperationException "assignment store unavailable")))
                    (fun _ -> Task.FromResult(Some(ownerId, organizationId)))
                    (fun _ -> Task.FromResult 2765L)
                    (fun () -> Instant.FromUnixTimeSeconds 0L)
                    scope
                    CancellationToken.None

            Assert.That(outcome, Is.EqualTo StorageUsage.Unavailable)
            Assert.That(reported, Has.Count.EqualTo 1)
            Assert.That(reported[0].Message, Is.EqualTo "assignment store unavailable")
        }

    /// Authentication comes first; malformed IDs and name selectors are rejected before any read.
    [<Test>]
    member _.``unauthenticated and malformed requests read nothing``() =
        task {
            let! anonymousStatus, _, anonymousReads = invoke false "OwnerAdmin" "?OwnerId=bad" "exists" "success"
            Assert.That(anonymousStatus, Is.EqualTo 401)
            Assert.That(anonymousReads, Is.Zero)

            let invalid =
                [
                    query.Replace($"OwnerId={ownerId}", "OwnerId=bad")
                    query.Replace($"OrganizationId={organizationId}", $"OrganizationId={Guid.Empty}")
                    query.Replace($"&RepositoryId={repositoryId}", "")
                    query + "&RepositoryName=named"
                    ""
                ]

            let! results =
                invalid
                |> List.map (fun queryText -> invoke true "OwnerAdmin" queryText "exists" "success")
                |> Task.WhenAll

            for (queryText, (status, body, reads)) in List.zip invalid (List.ofArray results) do
                Assert.That(status, Is.EqualTo 400, $"{queryText}: {body}")
                Assert.That(reads, Is.Zero)
        }

    /// Done-when check: when the assignment loader fails, a hidden repository and a missing one get the same retryable
    /// 503 and body, nothing is read, and no exception text leaks.
    [<Test>]
    member _.``a loader failure answers the same retryable 503 for a hidden and a missing repository``() =
        task {
            let! hiddenStatus, hiddenBody, hiddenReads = invoke true "None" query "exists" "loader-fails"
            let! missingStatus, missingBody, missingReads = invoke true "None" query "missing" "loader-fails"

            Assert.That(hiddenStatus, Is.EqualTo 503, hiddenBody)
            Assert.That(missingStatus, Is.EqualTo hiddenStatus)
            Assert.That(withoutEventTime missingBody, Is.EqualTo(withoutEventTime hiddenBody))
            Assert.That(errorText hiddenBody, Is.EqualTo PermissionEvaluation.UnavailableMessage)
            Assert.That(hiddenBody, Does.Not.Contain "private")
            Assert.That(hiddenReads, Is.Zero)
            Assert.That(missingReads, Is.Zero)
        }

    /// Done-when check: through the real evaluator, a loader that fails only on the re-check after the reads is a
    /// retryable 503, not a 403, and the usage is not disclosed.
    [<Test>]
    member _.``a loader failure on the re-check is a retryable 503``() =
        task {
            let! status, body, reads = invoke true "OwnerAdmin" query "exists" "loader-fails-second-check"
            Assert.That(status, Is.EqualTo 503, body)
            Assert.That(reads, Is.EqualTo 2, "The first check should have passed and both reads run.")
            Assert.That(disclosesMeteredBytes body, Is.False, body)
            Assert.That(body, Does.Not.Contain "private")
        }

    /// The byte-count check ignores the count's digits inside timestamps, GUIDs, and correlation ids, which a substring
    /// check mistakes for the count, and still finds the count in numeric and string form anywhere in the body.
    [<Test>]
    member _.``the byte-count check ignores matching digits and finds the count``() =
        let incidental =
            """{"ReturnValue":null,"EventTime":"2026-12-19T10:00:41.2765037Z","CorrelationId":"Ab3-2765_x.2765.Qz9kLm0","Properties":{"Id":"0f8b8f7e-2765-4d0c-a1b4-0c5f1c4a9a01","Count":12765,"Ratio":41.2765,"Short":"41.2765Z","Plain":"27650 bytes"}}"""

        Assert.That(incidental, Does.Contain "2765", "The fixture should hold the digits a substring check matches.")
        Assert.That(disclosesMeteredBytes incidental, Is.False)
        Assert.That(disclosesMeteredBytes "Forbidden at 2026-12-19T10:00:41.2765037Z", Is.False)

        let disclosing =
            [
                """{"ReturnValue":{"RetainedLogicalBytes":2765}}"""
                """{"ReturnValue":{"RetainedLogicalBytes":2765.0}}"""
                """{"ReturnValue":[1,{"Nested":[2765]}]}"""
                """{"ReturnValue":{"RetainedLogicalBytes":"2765"}}"""
                """{"Error":"Repository uses 2765 bytes."}"""
                """{"Error":"Repository uses 2,765 bytes (2765)."}"""
                """{"Properties":{"2765":"name"}}"""
                """{"EventTime":"2026-12-19T10:00:41.1234567Z","Properties":{"Bytes":"RetainedLogicalBytes=2765"}}"""
                "Forbidden: 2765 bytes"
            ]

        for body in disclosing do
            Assert.That(disclosesMeteredBytes body, Is.True, body)
