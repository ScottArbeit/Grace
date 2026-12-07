namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Types.Authorization
open Grace.Types.Reference
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Security.Claims
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Covers how Grace answers when a permission check cannot run: a retryable 503 with no exception text, never a 403.
/// Every case runs the real `GracePermissionEvaluator` with an injected assignment loader.
[<NonParallelizable>]
type PermissionUnavailableTests() =
    let originalEnvironment = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment)
    let mutable originalLogger: Microsoft.Extensions.Logging.ILoggerFactory = null
    let ownerId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e01")
    let organizationId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e02")
    let hiddenRepositoryId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e03")
    let missingRepositoryId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e04")
    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "permission-unavailable-test" }
    let privateDetail = "private assignment store detail"

    /// The assignment loader for one scenario: it times out, or it answers with no roles.
    let loader (loaderFails: bool) (_scope: Scope, _correlationId: string) =
        if loaderFails then
            Task.FromException<RoleAssignment list>(TimeoutException privateDetail)
        else
            Task.FromResult []

    /// Builds an authenticated request whose services hold the real evaluator over the scenario's loader.
    let createContext (loaderFails: bool) (body: string option) =
        let context = DefaultHttpContext()
        context.Response.Body <- new MemoryStream()

        context.User <-
            ClaimsPrincipal(
                ClaimsIdentity(
                    [
                        Claim(PrincipalMapper.GraceUserIdClaim, principal.PrincipalId)
                    ],
                    "test"
                )
            )

        match body with
        | Some json ->
            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes json)
        | None -> ()

        let evaluator = GracePermissionEvaluator(loader loaderFails, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

        context.RequestServices <-
            ServiceCollection()
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                .AddSingleton<IGracePermissionEvaluator>(evaluator)
                .BuildServiceProvider()

        context

    /// Runs one handler and returns the status and body.
    let run (handler: HttpHandler) (context: HttpContext) =
        task {
            // ASP.NET Core sets the current activity in a hosted request; the shared result helpers expect one.
            use activity = new System.Diagnostics.Activity("permission-unavailable-test")
            activity.Start() |> ignore
            let! _ = handler earlyReturn context
            context.Response.Body.Position <- 0L
            use reader = new StreamReader(context.Response.Body)
            let! body = reader.ReadToEndAsync()
            return context.Response.StatusCode, body
        }

    /// Marks that the protected handler ran.
    let reached: HttpHandler =
        setStatusCode StatusCodes.Status200OK
        >=> text "reached"

    /// A repository resource, as a route would resolve it from the request.
    let repository repositoryId = Resource.Repository(ownerId, organizationId, repositoryId)

    /// Reads the error text of a Grace error body.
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

    /// Asserts the retryable answer: 503, the fixed message, and no exception text.
    let assertUnavailable (status: int, body: string) =
        Assert.That(status, Is.EqualTo 503, body)
        Assert.That(errorText body, Is.EqualTo "Permission could not be checked. Retry the request.")
        Assert.That(body, Does.Not.Contain privateDetail)
        Assert.That(body, Does.Not.Contain "reached")

    /// Each authorization middleware helper, guarding a repository resource.
    let middleware (helper: string) (resource: Resource) : HttpHandler =
        let fromContext = fun (_: HttpContext) -> Task.FromResult resource

        match helper with
        | "requiresPermission" -> AuthorizationMiddleware.requiresPermission Operation.RepositoryRead fromContext
        | "requiresAnyPermission" ->
            AuthorizationMiddleware.requiresAnyPermission
                [
                    Operation.RepositoryRead
                    Operation.RepositoryWrite
                ]
                fromContext
        | "requiresPermissions" -> AuthorizationMiddleware.requiresPermissions Operation.RepositoryRead (fun _ -> Task.FromResult [ resource; resource ])
        | "requiresPermissionResolved" -> AuthorizationMiddleware.requiresPermissionResolved (fun _ -> Task.FromResult(Ok(Operation.RepositoryRead, resource)))
        | "requiresPermissionResolvedOptional" ->
            AuthorizationMiddleware.requiresPermissionResolvedOptional (fun _ -> Task.FromResult(Ok(Some(Operation.RepositoryRead, resource))))
        | other -> invalidArg (nameof helper) other

    [<OneTimeSetUp>]
    member _.SetUp() =
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, "Local")
        originalLogger <- ApplicationContext.loggerFactory
        ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

    [<OneTimeTearDown>]
    member _.TearDown() =
        ApplicationContext.loggerFactory <- originalLogger
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, originalEnvironment)

    /// Done-when check: a route behind any middleware helper answers a retryable 503 when the assignment loader times
    /// out. When the loader answers with no role, the caller can't see the repository, so the denial is the not-found
    /// answer a missing repository gets (#1117).
    [<TestCase("requiresPermission")>]
    [<TestCase("requiresAnyPermission")>]
    [<TestCase("requiresPermissions")>]
    [<TestCase("requiresPermissionResolved")>]
    [<TestCase("requiresPermissionResolvedOptional")>]
    member _.``a route answers 503 when its permission check cannot run and not-found when it is denied``(helper: string) =
        task {
            let route =
                middleware helper (repository hiddenRepositoryId)
                >=> reached

            let! unavailable = run route (createContext true None)
            assertUnavailable unavailable

            let! deniedStatus, deniedBody = run route (createContext false None)
            Assert.That(deniedStatus, Is.EqualTo 404, deniedBody)
            Assert.That(errorText deniedBody, Is.EqualTo EntityNotFound.Message)
            Assert.That(deniedBody, Does.Not.Contain "reached")
        }

    /// With the loader throwing, a route guard answers two repositories it can't check with the same status and body:
    /// the answer doesn't depend on which repository the request names. Both requests reach the guard, so this doesn't
    /// cover a repository that ValidateIds refuses before any guard runs; the next test does.
    [<Test>]
    member _.``a route guard answers every repository alike when the check cannot run``() =
        task {
            let! firstStatus, firstBody =
                run
                    (middleware "requiresPermission" (repository hiddenRepositoryId)
                     >=> reached)
                    (createContext true None)

            let! secondStatus, secondBody =
                run
                    (middleware "requiresPermission" (repository missingRepositoryId)
                     >=> reached)
                    (createContext true None)

            assertUnavailable (firstStatus, firstBody)
            Assert.That(secondStatus, Is.EqualTo firstStatus)
            Assert.That(withoutEventTime secondBody, Is.EqualTo(withoutEventTime firstBody))
        }

    /// #1117 with #1141: with the loader throwing, a repository the caller can't see, which reaches the route guard, and
    /// a missing one, which ValidateIds refuses before any guard runs, get the same status and body. It holds whichever
    /// answer is chosen for an unavailable check, so it waits on that choice rather than asserting either one.
    [<Test>]
    [<Ignore("#1117 P1: awaiting the decision on how a missing repository answers while the assignment loader is unavailable.")>]
    member _.``a hidden repository and a missing one get the same answer when the check cannot run``() =
        task {
            let! hiddenStatus, hiddenBody =
                run
                    (middleware "requiresPermission" (repository hiddenRepositoryId)
                     >=> reached)
                    (createContext true None)

            let refusal =
                Grace.Server.Middleware.ValidateIdsDecisions.unresolvedEntityRefusal
                    Grace.Server.Middleware.ValidateIdsDecisions.EntityKind.Repository
                    $"{missingRepositoryId}"
                    "permission-unavailable-test"

            let! missingStatus, missingBody =
                run (fun _ context -> Grace.Server.Middleware.ValidateIdsDecisions.respondToRefusal refusal context) (createContext true None)

            Assert.That(missingStatus, Is.EqualTo hiddenStatus, missingBody)
            Assert.That(withoutEventTime missingBody, Is.EqualTo(withoutEventTime hiddenBody))
        }

    /// Done-when check: `POST /authorize/check-permission` answers 503 when the loader throws, not 200 with a Denied
    /// that carries the exception message. With a working loader it still answers 200 with the decision.
    [<Test>]
    member _.``check-permission answers 503 when the check cannot run``() =
        task {
            let body =
                JsonSerializer.Serialize(
                    {|
                        Operation = "RepositoryRead"
                        ResourceKind = "repository"
                        OwnerId = string ownerId
                        OrganizationId = string organizationId
                        RepositoryId = string hiddenRepositoryId
                        CorrelationId = "check-permission-test"
                    |}
                )

            let! unavailable = run Access.CheckPermission (createContext true (Some body))
            assertUnavailable unavailable

            let! decidedStatus, decidedBody = run Access.CheckPermission (createContext false (Some body))
            Assert.That(decidedStatus, Is.EqualTo 200, decidedBody)
            Assert.That(decidedBody, Does.Contain "Denied")
        }

    /// An annotation history never comes back shortened because a branch-read check could not run; the request fails
    /// with a retryable error instead.
    [<Test>]
    member _.``annotation history fails instead of stopping early when a branch read cannot be checked``() =
        task {
            let referenceDto =
                { ReferenceDto.Default with
                    ReferenceId = Guid.NewGuid()
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = hiddenRepositoryId
                    BranchId = Guid.NewGuid()
                    CreatedAt = Instant.FromUnixTimeSeconds 0L
                }

            let repositoryDto =
                { Grace.Types.Repository.RepositoryDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = hiddenRepositoryId }

            let! unavailable = Branch.buildEffectiveHistory (createContext true None) repositoryDto "file.txt" referenceDto.ReferenceId [| referenceDto |]

            match unavailable with
            | Error (Branch.AnnotationPermissionUnavailable (resource, ex)) ->
                Assert.That(resource, Is.EqualTo(Resource.Branch(ownerId, organizationId, hiddenRepositoryId, referenceDto.BranchId)))
                Assert.That(ex, Is.TypeOf<TimeoutException>())
            | other -> Assert.Fail($"Expected the history to fail as unavailable, but got {other}.")

            let! denied = Branch.buildEffectiveHistory (createContext false None) repositoryDto "file.txt" referenceDto.ReferenceId [| referenceDto |]

            match denied with
            | Ok history ->
                Assert.That(history, Has.Length.EqualTo 1)
                Assert.That(history[0].IsAuthorized, Is.False)
            | Error other -> Assert.Fail($"Expected a denied reference to end the history, but got {other}.")
        }

    /// A Library write the actor refused because its permission check could not run is a retryable 503; any other
    /// refusal stays a 403.
    [<Test>]
    member _.``a Library write refused as unavailable answers 503``() =
        task {
            let! unavailableStatus, unavailableBody =
                run (fun _ context -> Library.refusal context PermissionEvaluation.UnavailableMessage) (createContext false None)

            Assert.That(unavailableStatus, Is.EqualTo 503, unavailableBody)
            Assert.That(errorText unavailableBody, Is.EqualTo PermissionEvaluation.UnavailableMessage)

            let! deniedStatus, deniedBody = run (fun _ context -> Library.refusal context "No role grants LibraryWrite.") (createContext false None)
            Assert.That(deniedStatus, Is.EqualTo 403, deniedBody)
        }
