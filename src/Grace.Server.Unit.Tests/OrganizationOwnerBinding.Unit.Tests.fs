namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Types.Authorization
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Security.Claims
open System.Threading.Tasks

/// Covers the OrganizationAdmin check that first confirms the request's owner is the owner Grace recorded for the
/// organization (#1254). The route cases run the real `GracePermissionEvaluator` with an injected assignment loader;
/// the others call the confirmation directly.
[<NonParallelizable>]
type OrganizationOwnerBindingTests() =
    let originalEnvironment = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment)
    let mutable originalLogger: Microsoft.Extensions.Logging.ILoggerFactory = null
    let ownerA = Guid.Parse("7b2e1c1f-47d6-4b65-8a44-2b3c4d5e6f01")
    let ownerB = Guid.Parse("7b2e1c1f-47d6-4b65-8a44-2b3c4d5e6f02")
    let organizationId = Guid.Parse("7b2e1c1f-47d6-4b65-8a44-2b3c4d5e6f03")
    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "organization-owner-binding-test" }

    /// An assignment loader that grants the test principal OwnerAdmin on owner A, and nothing else.
    let ownerAdminOnOwnerA (scope: Scope, _correlationId: string) =
        match scope with
        | Scope.Owner ownerId when ownerId = ownerA ->
            Task.FromResult [ {
                                  Principal = principal
                                  Scope = scope
                                  RoleId = "OwnerAdmin"
                                  Source = "test"
                                  SourceDetail = None
                                  CreatedAt = Instant.FromUnixTimeSeconds 0L
                              } ]
        | _ -> Task.FromResult []

    /// Builds a signed-in request whose services hold the real evaluator over `loader`.
    let createContext loader =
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

        let evaluator = GracePermissionEvaluator(loader, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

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
            use activity = new System.Diagnostics.Activity("organization-owner-binding-test")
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

    /// The OrganizationAdmin route as Startup.Server.fs builds it, for a request that names `requestOwnerId` and the
    /// organization, over a record read that answers `readRecordedOwner`.
    let route (requestOwnerId: Guid) (readRecordedOwner: Guid -> Task<Guid option>) =
        AuthorizationMiddleware.requiresPermissionOnRecordedScope
            Operation.OrganizationAdmin
            (fun _ -> Task.FromResult(Resource.Organization(requestOwnerId, organizationId)))
            (fun _ resource -> AuthorizationMiddleware.organizationRecordedUnderRequestOwner readRecordedOwner resource)
        >=> reached

    /// A record read that finds the organization under `ownerId`.
    let recordedUnder (ownerId: Guid) = fun (_: Guid) -> Task.FromResult(Some ownerId)

    [<OneTimeSetUp>]
    member _.SetUp() =
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, "Local")
        originalLogger <- ApplicationContext.loggerFactory
        ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

    [<OneTimeTearDown>]
    member _.TearDown() =
        ApplicationContext.loggerFactory <- originalLogger
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, originalEnvironment)

    /// OwnerAdmin on owner A reaches an organization recorded under owner A.
    [<Test>]
    member _.``an owner admin reaches an organization recorded under that owner``() =
        task {
            let! status, body = run (route ownerA (recordedUnder ownerA)) (createContext ownerAdminOnOwnerA)
            Assert.That(status, Is.EqualTo 200, body)
            Assert.That(body, Is.EqualTo "reached")
        }

    /// Only an organization resource can be confirmed; anything else is not.
    [<Test>]
    member _.``only an organization resource is confirmed``() =
        task {
            let read = recordedUnder ownerA
            let! owner = AuthorizationMiddleware.organizationRecordedUnderRequestOwner read (Resource.Owner ownerA)

            let! repository = AuthorizationMiddleware.organizationRecordedUnderRequestOwner read (Resource.Repository(ownerA, organizationId, Guid.NewGuid()))

            let! organization = AuthorizationMiddleware.organizationRecordedUnderRequestOwner read (Resource.Organization(ownerA, organizationId))

            Assert.That(owner, Is.False)
            Assert.That(repository, Is.False)
            Assert.That(organization, Is.True)
        }

    /// The confirmation itself, with no request: an organization recorded under another owner than the one named, or
    /// one with no record, is not confirmed.
    [<Test>]
    member _.``an organization recorded under another owner or with no record is not confirmed``() =
        task {
            let resource = Resource.Organization(ownerA, organizationId)
            let! recordedElsewhere = AuthorizationMiddleware.organizationRecordedUnderRequestOwner (recordedUnder ownerB) resource
            let! noRecord = AuthorizationMiddleware.organizationRecordedUnderRequestOwner (fun _ -> Task.FromResult None) resource
            let! recordedHere = AuthorizationMiddleware.organizationRecordedUnderRequestOwner (recordedUnder ownerA) resource

            Assert.That(recordedElsewhere, Is.False, "an organization recorded under another owner")
            Assert.That(noRecord, Is.False, "an organization with no record")
            Assert.That(recordedHere, Is.True, "an organization recorded under the named owner")
        }
