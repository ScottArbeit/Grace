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
open System.Text.Json.Nodes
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

    let siblingId = Guid.NewGuid()
    let peerOrganizationId = Guid.NewGuid()
    let peerRepositoryId = Guid.NewGuid()
    let otherOwnerId = Guid.NewGuid()
    let otherOrganizationId = Guid.NewGuid()
    let otherRepositoryId = Guid.NewGuid()

    let repositories =
        Map.ofList [ repositoryId, (ownerId, organizationId, 2765L)
                     siblingId, (ownerId, organizationId, 4123L)
                     peerRepositoryId, (ownerId, peerOrganizationId, 6397L)
                     otherRepositoryId, (otherOwnerId, otherOrganizationId, 8101L) ]

    /// Bind each grant to its catalog scope so a misplaced role cannot masquerade as a denial.
    let grantsFor role =
        match role with
        | "None" -> []
        | "OtherOwnerAdmin" ->
            [
                Scope.Owner otherOwnerId, "OwnerAdmin"
            ]
        | "OwnerAndRepositoryAdmin" ->
            [
                Scope.Owner ownerId, "OwnerAdmin"
                Scope.Repository(ownerId, organizationId, repositoryId), "RepositoryAdmin"
            ]
        | _ ->
            let scope =
                match Grace.Shared.Authorization.RoleCatalog.tryGetSingleScopeKind role with
                | Some "system" -> Scope.System
                | Some "owner" -> Scope.Owner ownerId
                | Some "organization" -> Scope.Organization(ownerId, organizationId)
                | Some "repository" -> Scope.Repository(ownerId, organizationId, repositoryId)
                | _ -> invalidArg "role" role

            [ scope, role ]

    /// Resolve stored parents and bytes independently of the caller's supplied parents.
    let invokeAgainst (records: Map<Guid, Guid * Guid * int64>) authenticated (role: string) (queryText: string) (scenario: string) =
        task {
            // ASP.NET Core sets the current activity in a hosted request; the shared result helpers expect one.
            use activity = new System.Diagnostics.Activity("storage-usage-test")
            activity.Start() |> ignore
            let mutable revoked = false
            let mutable reads = 0
            let mutable meters = []
            let mutable loads = 0
            let grants = grantsFor role
            let mutable supplied = Set.empty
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

                    return
                        [
                            for grantScope, roleId in grants do
                                if scope = grantScope
                                   && (not revoked
                                       || (role = "OwnerAndRepositoryAdmin"
                                           && roleId = "RepositoryAdmin")) then
                                    supplied <- Set.add (roleId, revoked) supplied

                                    yield
                                        {
                                            Principal = principal
                                            Scope = scope
                                            RoleId = roleId
                                            Source = "test"
                                            SourceDetail = None
                                            CreatedAt = Instant.FromUnixTimeSeconds 0L
                                        }
                        ]
                }

            let evaluator = GracePermissionEvaluator(assignments, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            context.RequestServices <- services

            let lookup _ (scope: UsageScope) (_: CancellationToken) =
                task {
                    reads <- reads + 1
                    if scenario = "revoke-during-lookup" then revoked <- true

                    return
                        Map.tryFind scope.RepositoryId records
                        |> Option.map (fun (owner, organization, _) -> owner, organization)
                }

            let readBytes _ (scope: UsageScope) (_: CancellationToken) =
                task {
                    reads <- reads + 1
                    meters <- scope.RepositoryId :: meters
                    if scenario = "revoke-during-read" then revoked <- true
                    if scenario = "meter-failure" then failwith "private meter details"
                    let _, _, bytes = records[scope.RepositoryId]
                    return bytes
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
            return context.Response.StatusCode, body, reads, loads, meters, supplied
        }

    /// Model a missing or differently filed target for the original single-Repository scenarios.
    let invokeWithCounts authenticated role queryText repository scenario =
        task {
            let records =
                match repository with
                | "exists" -> repositories
                | "other-owner" -> repositories.Add(repositoryId, (otherOwnerId, organizationId, 2765L))
                | "other-organization" -> repositories.Add(repositoryId, (ownerId, otherOrganizationId, 2765L))
                | "missing" -> repositories.Remove repositoryId
                | _ -> invalidArg "repository" repository

            let! status, body, reads, loads, meters, _ = invokeAgainst records authenticated role queryText scenario
            if repository <> "exists" then Assert.That(meters, Is.Empty)
            return status, body, reads, loads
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

    /// Removes only the top-level EventTime before checking a JSON response for the byte count.
    /// Fractional seconds can contain the same digits. Plain-text responses pass through unchanged.
    let withoutEventTimeIfObject (body: string) = if body.TrimStart().StartsWith "{" then withoutEventTime body else body

    /// Check the entire reading, including uncounted classes and the absence of any broader total.
    let assertReading (owner: Guid) (organization: Guid) (repository: Guid) (bytes: int64) (body: string) =
        let response = JsonNode.Parse(withoutEventTime body)
        let usage = response[ "ReturnValue" ].AsObject()
        Assert.That(usage[ "MeasuredAt" ].GetValue<string>(), Is.Not.Empty)
        usage.Remove("MeasuredAt") |> ignore

        let expected =
            JsonNode.Parse(
                sprintf
                    """{
                    "Scope":{"OwnerId":"%O","OrganizationId":"%O","RepositoryId":"%O"},
                    "Coverage":"partial",
                    "ContentClasses":[
                        {"ContentClass":"manifestBackedFiles","Counted":true,"RetainedLogicalBytes":%d},
                        {"ContentClass":"wholeFiles","Counted":false,"RetainedLogicalBytes":null},
                        {"ContentClass":"workItemText","Counted":false,"RetainedLogicalBytes":null},
                        {"ContentClass":"artifactPayloads","Counted":false,"RetainedLogicalBytes":null}
                    ]
                }"""
                    owner
                    organization
                    repository
                    bytes
            )

        Assert.That(JsonNode.DeepEquals(usage, expected), Is.True, body)
        response

    /// Require one lookup and exactly the requested meter, then return the time-independent response.
    let reading records role owner organization repository bytes =
        task {
            let request = $"?OwnerId={owner}&OrganizationId={organization}&RepositoryId={repository}"
            let! status, body, reads, _, meters, _ = invokeAgainst records true role request "success"
            Assert.That(status, Is.EqualTo 200, body)
            Assert.That(reads, Is.EqualTo 2)
            Assert.That(meters, Is.EqualTo [ repository ])
            return assertReading owner organization repository bytes body
        }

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
    [<TestCase("OwnerContributor")>]
    [<TestCase("OwnerReader")>]
    [<TestCase("OrganizationContributor")>]
    [<TestCase("OrganizationReader")>]
    [<TestCase("RepositoryContributor")>]
    [<TestCase("RepositoryReader")>]
    [<TestCase("LibraryReader")>]
    [<TestCase("LibraryWriter")>]
    [<TestCase("DirectoryVersionWriter")>]
    [<TestCase("QueueProcessor")>]
    [<TestCase("RepositoryApprovalResponder")>]
    [<TestCase("SystemReader")>]
    [<TestCase("OtherOwnerAdmin")>]
    member _.``a caller without administration gets the same answer for hidden and missing Repositories``(role: string) =
        task {
            let! hiddenStatus, hiddenBody, hiddenReads, _, _, supplied = invokeAgainst repositories true role query "success"
            let! missingStatus, missingBody, missingReads = invoke true role query "missing" "success"

            if role <> "None" && role <> "OtherOwnerAdmin" then
                Assert.That(supplied.Contains(role, false), Is.True, role)

            Assert.That(hiddenReads, Is.Zero, "A hidden repository was read before authorization.")
            Assert.That(missingReads, Is.Zero, "A missing repository was looked up before authorization.")
            Assert.That(hiddenStatus, Is.EqualTo 403)
            Assert.That(missingStatus, Is.EqualTo hiddenStatus)
            Assert.That(missingBody, Is.EqualTo hiddenBody)
            Assert.That(withoutEventTimeIfObject hiddenBody, Does.Not.Contain "2765")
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

            assertReading ownerId organizationId repositoryId 2765L body
            |> ignore
        }

    /// The final decision can use RepositoryAdmin after the meter read revokes only OwnerAdmin.
    [<Test>]
    member _.``RepositoryAdmin still permits the reading when OwnerAdmin is revoked during the read``() =
        task {
            let! status, body, reads, _, meters, supplied = invokeAgainst repositories true "OwnerAndRepositoryAdmin" query "revoke-during-read"
            Assert.That(status, Is.EqualTo 200, body)
            Assert.That(reads, Is.EqualTo 2)
            Assert.That(meters, Is.EqualTo [ repositoryId ])

            Assert.That(
                supplied,
                Is.EqualTo(
                    set [ "OwnerAdmin", false
                          "RepositoryAdmin", true ]
                )
            )

            assertReading ownerId organizationId repositoryId 2765L body
            |> ignore
        }

    /// A caller with access sees the changed meter, while the narrower caller's response stays unchanged.
    [<TestCase("RepositoryAdmin")>]
    [<TestCase("OrganizationAdmin")>]
    member _.``changing bytes outside the grant leaves the permitted reading unchanged``(role: string) =
        task {
            let owner, organization, outside, viewer, original =
                if role = "RepositoryAdmin" then
                    ownerId, organizationId, siblingId, "OrganizationAdmin", 4123L
                else
                    otherOwnerId, otherOrganizationId, otherRepositoryId, "SystemOperator", 8101L

            let changed = repositories.Add(outside, (owner, organization, 9999L))
            let! _ = reading repositories viewer owner organization outside original
            let! before = reading repositories role ownerId organizationId repositoryId 2765L
            let! _ = reading changed viewer owner organization outside 9999L
            let! after = reading changed role ownerId organizationId repositoryId 2765L
            Assert.That(JsonNode.DeepEquals(before, after), Is.True, after.ToJsonString())
        }

    /// Within one Owner, supplied parents determine entry permission and recorded parents determine the 404.
    [<Test>]
    member _.``an OrganizationAdmin sees a Repository in another Organization as missing under their own Organization``() =
        task {
            let! _ = reading repositories "OwnerAdmin" ownerId peerOrganizationId peerRepositoryId 6397L
            let request = query.Replace(string repositoryId, string peerRepositoryId)

            /// Both outcomes require a lookup and a fresh permission check, without a meter read.
            let notFound records =
                task {
                    let! status, body, reads, loads, meters, _ = invokeAgainst records true "OrganizationAdmin" request "success"
                    Assert.That(status, Is.EqualTo 404, body)
                    Assert.That(errorText body, Is.EqualTo "Repository was not found.")
                    Assert.That(reads, Is.EqualTo 1)
                    Assert.That(loads, Is.EqualTo 12)
                    Assert.That(meters, Is.Empty)
                    return withoutEventTime body
                }

            let! present = notFound repositories
            let! missing = notFound (repositories.Remove peerRepositoryId)
            Assert.That(present, Is.EqualTo missing)

            let actual = request.Replace(string organizationId, string peerOrganizationId)
            let! status, body, reads, loads, _, _ = invokeAgainst repositories true "OrganizationAdmin" actual "success"
            Assert.That(status, Is.EqualTo 403, body)
            Assert.That(reads, Is.Zero)
            Assert.That(loads, Is.EqualTo 6)
        }

    /// Denial must be indistinguishable before lookup, even when the requested Repository is absent.
    [<TestCase("OwnerAdmin")>]
    [<TestCase("OrganizationAdmin")>]
    [<TestCase("RepositoryAdmin")>]
    member _.``ungranted existing and missing Repositories give the same denial``(role: string) =
        task {
            let request, target =
                if role = "RepositoryAdmin" then
                    query.Replace(string repositoryId, string siblingId), siblingId
                else
                    $"?OwnerId={otherOwnerId}&OrganizationId={otherOrganizationId}&RepositoryId={otherRepositoryId}", otherRepositoryId

            let! status, body, reads, _, _, _ = invokeAgainst repositories true role request "success"
            let! missingStatus, missingBody, missingReads, _, _, _ = invokeAgainst (repositories.Remove target) true role request "success"
            Assert.That(status, Is.EqualTo 403, body)
            Assert.That(missingStatus, Is.EqualTo status)
            Assert.That(missingBody, Is.EqualTo body)
            Assert.That(reads, Is.Zero)
            Assert.That(missingReads, Is.Zero)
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
            Assert.That(withoutEventTimeIfObject body, Does.Not.Contain "2765")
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
            Assert.That(withoutEventTimeIfObject body, Does.Not.Contain "2765")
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
            Assert.That(withoutEventTimeIfObject body, Does.Not.Contain "2765")
            Assert.That(body, Does.Not.Contain "private")
        }
