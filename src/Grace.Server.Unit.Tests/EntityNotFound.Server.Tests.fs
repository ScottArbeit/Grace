namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Server
open Grace.Server.Middleware
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.IO
open System.Security.Claims
open System.Threading.Tasks

/// The answer one handler wrote: status, headers, and body.
type internal WrittenAnswer = { Status: int; Headers: (string * string) list; Body: string }

/// Writes route answers on a bare HttpContext for the #1117 tests: no host, no request pipeline, no credentials.
module internal EntityNotFoundAnswers =

    let ownerId = Guid.Parse("7b2e0c1f-1d1e-4c55-8f00-11117e000001")
    let organizationId = Guid.Parse("7b2e0c1f-1d1e-4c55-8f00-11117e000002")
    let repositoryId = Guid.Parse("7b2e0c1f-1d1e-4c55-8f00-11117e000003")
    let branchId = Guid.Parse("7b2e0c1f-1d1e-4c55-8f00-11117e000004")
    let correlationId = "entity-not-found-1117"
    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "entity-not-found-test" }

    /// A role assignment for the test principal.
    let assignment scope roleId =
        { Principal = principal; Scope = scope; RoleId = roleId; Source = "test"; SourceDetail = None; CreatedAt = getCurrentInstant () }

    /// A signed-in request whose services hold the real evaluator over `assignments`.
    let createContext (assignments: RoleAssignment list) =
        let context = DefaultHttpContext()
        context.Response.Body <- new MemoryStream()
        context.Items[ Constants.CorrelationId ] <- correlationId

        context.User <-
            ClaimsPrincipal(
                ClaimsIdentity(
                    [
                        Claim(PrincipalMapper.GraceUserIdClaim, principal.PrincipalId)
                    ],
                    "test"
                )
            )

        let loader (scope: Scope, _: string) =
            Task.FromResult(
                assignments
                |> List.filter (fun assignment -> assignment.Scope = scope)
            )

        let evaluator = GracePermissionEvaluator(loader, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

        context.RequestServices <-
            ServiceCollection()
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                .AddSingleton<IGracePermissionEvaluator>(evaluator)
                .BuildServiceProvider()

        context

    /// Drops the one field that differs between two otherwise identical answers: when the error was created.
    let withoutEventTime (body: string) =
        if String.IsNullOrWhiteSpace body then
            body
        else
            try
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
            with
            | :? System.Text.Json.JsonException -> body

    /// The error message a body carries: a Grace error's `Error`, or the plain-text body itself.
    let messageOf (body: string) =
        try
            use document = System.Text.Json.JsonDocument.Parse body

            document
                .RootElement
                .GetProperty("Error")
                .GetString()
        with
        | _ -> body

    /// Runs one handler and returns what it wrote. The creation time is removed from the body, and Content-Length, which
    /// follows the body's length and so the creation time's, is checked against the body instead of compared.
    let run (handler: HttpHandler) (context: HttpContext) =
        task {
            // ASP.NET Core sets the current activity in a hosted request; the shared result helpers expect one.
            use activity = new System.Diagnostics.Activity("entity-not-found-test")
            activity.Start() |> ignore
            let! _ = handler earlyReturn context
            let written = (context.Response.Body :?> MemoryStream).ToArray()
            let body = System.Text.Encoding.UTF8.GetString written

            if context.Response.ContentLength.HasValue then
                Assert.That(context.Response.ContentLength.Value, Is.EqualTo(int64 written.Length), "Content-Length is the body's length.")

            let headers =
                context.Response.Headers
                |> Seq.filter (fun header -> header.Key <> "Content-Length")
                |> Seq.map (fun header -> header.Key, string header.Value)
                |> Seq.sortBy fst
                |> Seq.toList

            return { Status = context.Response.StatusCode; Headers = headers; Body = withoutEventTime body }
        }

    /// What ValidateIds writes when an Organization, Repository or Branch named in the request doesn't resolve.
    let missingEntityAnswer () =
        run (fun _ context -> ValidateIdsDecisions.respondToRefusal ValidateIdsDecisions.ValidateIdsRefusal.NotFound context) (createContext [])

    /// Marks that the protected handler ran.
    let reached: HttpHandler =
        setStatusCode StatusCodes.Status200OK
        >=> text "reached"

    /// Each route guard, checking `operation` on `resource`.
    let guard (helper: string) (operation: Operation) (resource: Resource) : HttpHandler =
        let fromContext = fun (_: HttpContext) -> Task.FromResult resource

        match helper with
        | "requiresPermission" -> AuthorizationMiddleware.requiresPermission operation fromContext
        | "requiresAnyPermission" -> AuthorizationMiddleware.requiresAnyPermission [ operation; Operation.SystemAdmin ] fromContext
        | "requiresPermissions" -> AuthorizationMiddleware.requiresPermissions operation (fun _ -> Task.FromResult [ resource; resource ])
        | "requiresPermissionResolved" -> AuthorizationMiddleware.requiresPermissionResolved (fun _ -> Task.FromResult(Ok(operation, resource)))
        | "requiresPermissionResolvedOptional" ->
            AuthorizationMiddleware.requiresPermissionResolvedOptional (fun _ -> Task.FromResult(Ok(Some(operation, resource))))
        | other -> invalidArg (nameof helper) other

    /// The resource of one kind, with the write operation a reader of it lacks and the reader role at its own scope.
    let entity (kind: string) =
        match kind with
        | "Organization" ->
            Resource.Organization(ownerId, organizationId), Operation.OrganizationWrite, Scope.Organization(ownerId, organizationId), "OrganizationReader"
        | "Repository" ->
            Resource.Repository(ownerId, organizationId, repositoryId),
            Operation.RepositoryWrite,
            Scope.Repository(ownerId, organizationId, repositoryId),
            "RepositoryReader"
        | "Branch" ->
            Resource.Branch(ownerId, organizationId, repositoryId, branchId),
            Operation.BranchWrite,
            Scope.Branch(ownerId, organizationId, repositoryId, branchId),
            "BranchReader"
        | "Path" ->
            Resource.Path(ownerId, organizationId, repositoryId, "/docs/readme.md"),
            Operation.PathWrite,
            Scope.Repository(ownerId, organizationId, repositoryId),
            "RepositoryReader"
        | other -> invalidArg (nameof kind) other

/// #1117: a route guard answers a denial on an entity the caller can't see exactly as ValidateIds answers a missing one,
/// keeps 403 for an entity the caller can see, and keeps 403 on owners, whose names are public.
[<NonParallelizable>]
type EntityNotFoundAnswerTests() =
    let originalEnvironment = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment)
    let mutable originalLogger: Microsoft.Extensions.Logging.ILoggerFactory = null

    static member Cases =
        [|
            for helper in
                [
                    "requiresPermission"
                    "requiresAnyPermission"
                    "requiresPermissions"
                    "requiresPermissionResolved"
                    "requiresPermissionResolvedOptional"
                ] do
                for kind in
                    [
                        "Organization"
                        "Repository"
                        "Branch"
                        "Path"
                    ] do
                    TestCaseData(helper, kind)
        |]

    [<OneTimeSetUp>]
    member _.SetUp() =
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, "Local")
        originalLogger <- ApplicationContext.loggerFactory
        ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

    [<OneTimeTearDown>]
    member _.TearDown() =
        ApplicationContext.loggerFactory <- originalLogger
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, originalEnvironment)

    /// A caller with no role on the entity gets the same status, headers and body as a missing entity.
    [<TestCaseSource(nameof EntityNotFoundAnswerTests.Cases)>]
    member _.``a denial on a hidden entity is the missing-entity answer``(helper: string, kind: string) =
        task {
            let resource, operation, _, _ = EntityNotFoundAnswers.entity kind

            let! hidden =
                EntityNotFoundAnswers.run
                    (EntityNotFoundAnswers.guard helper operation resource
                     >=> EntityNotFoundAnswers.reached)
                    (EntityNotFoundAnswers.createContext [])

            let! missing = EntityNotFoundAnswers.missingEntityAnswer ()

            Assert.That(hidden.Status, Is.EqualTo 404, hidden.Body)
            Assert.That(hidden, Is.EqualTo missing)
            Assert.That(EntityNotFoundAnswers.messageOf hidden.Body, Is.EqualTo EntityNotFound.Message)
        }

    /// A caller who can read the entity but lacks the operation still gets 403, not the not-found answer.
    [<TestCaseSource(nameof EntityNotFoundAnswerTests.Cases)>]
    member _.``a denial on a visible entity keeps its 403``(helper: string, kind: string) =
        task {
            let resource, operation, readerScope, readerRole = EntityNotFoundAnswers.entity kind

            let! visible =
                EntityNotFoundAnswers.run
                    (EntityNotFoundAnswers.guard helper operation resource
                     >=> EntityNotFoundAnswers.reached)
                    (EntityNotFoundAnswers.createContext [ EntityNotFoundAnswers.assignment readerScope readerRole ])

            Assert.That(visible.Status, Is.EqualTo 403, visible.Body)
            Assert.That(EntityNotFoundAnswers.messageOf visible.Body, Is.Not.EqualTo EntityNotFound.Message)
            Assert.That(visible.Body, Does.Not.Contain "reached")
        }

    /// ValidateIds answers an unresolved Organization, Repository or Branch with the shared not-found answer, whichever
    /// kind it is and whether it was named by Id or by name.
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization, true)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Organization, false)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository, true)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Repository, false)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch, true)>]
    [<TestCase(ValidateIdsDecisions.EntityKind.Branch, false)>]
    member _.``an unresolved entity in ValidateIds is the shared not-found answer``(entityKind: ValidateIdsDecisions.EntityKind, hasId: bool) =
        task {
            let id = if hasId then $"{EntityNotFoundAnswers.repositoryId}" else ""

            let refusal = ValidateIdsDecisions.unresolvedEntityRefusal entityKind id EntityNotFoundAnswers.correlationId

            let! unresolved =
                EntityNotFoundAnswers.run (fun _ context -> ValidateIdsDecisions.respondToRefusal refusal context) (EntityNotFoundAnswers.createContext [])

            let! shared = EntityNotFoundAnswers.run (fun _ context -> EntityNotFound.respond context) (EntityNotFoundAnswers.createContext [])

            Assert.That(unresolved.Status, Is.EqualTo 404, unresolved.Body)
            Assert.That(unresolved, Is.EqualTo shared)
        }

    /// An unresolved Owner keeps its 400 with the precise message: owner names are public.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.``an unresolved owner in ValidateIds keeps its 400``(hasId: bool) =
        task {
            let id = if hasId then $"{EntityNotFoundAnswers.ownerId}" else ""

            let refusal = ValidateIdsDecisions.unresolvedEntityRefusal ValidateIdsDecisions.EntityKind.Owner id EntityNotFoundAnswers.correlationId

            let! owner =
                EntityNotFoundAnswers.run (fun _ context -> ValidateIdsDecisions.respondToRefusal refusal context) (EntityNotFoundAnswers.createContext [])

            Assert.That(owner.Status, Is.EqualTo 400, owner.Body)
            Assert.That(EntityNotFoundAnswers.messageOf owner.Body, Is.EqualTo(ValidateIdsDecisions.ownerNotFoundErrorMessage id))
        }

    /// Owner names are public: a caller with no role on an owner still gets 403 there.
    [<TestCase("requiresPermission")>]
    [<TestCase("requiresAnyPermission")>]
    [<TestCase("requiresPermissions")>]
    [<TestCase("requiresPermissionResolved")>]
    [<TestCase("requiresPermissionResolvedOptional")>]
    member _.``a denial on an owner keeps its 403``(helper: string) =
        task {
            let! owner =
                EntityNotFoundAnswers.run
                    (EntityNotFoundAnswers.guard helper Operation.OwnerAdmin (Resource.Owner EntityNotFoundAnswers.ownerId)
                     >=> EntityNotFoundAnswers.reached)
                    (EntityNotFoundAnswers.createContext [])

            Assert.That(owner.Status, Is.EqualTo 403, owner.Body)
            Assert.That(EntityNotFoundAnswers.messageOf owner.Body, Is.Not.EqualTo EntityNotFound.Message)
        }
