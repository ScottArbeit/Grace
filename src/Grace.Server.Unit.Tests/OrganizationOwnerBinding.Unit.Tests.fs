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

/// Covers the administration and listing checks that confirm the request's owner is the owner Grace recorded for the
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
            Task.FromResult
                [
                    {
                        Principal = principal
                        Scope = scope
                        RoleId = "OwnerAdmin"
                        Source = "test"
                        SourceDetail = None
                        CreatedAt = Instant.FromUnixTimeSeconds 0L
                    }
                ]
        | _ -> Task.FromResult []

    /// Builds a signed-in request whose services hold the real evaluator over `loader`.
    let createContext loader =
        let context = DefaultHttpContext()
        context.Response.Body <- new MemoryStream()

        context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim(PrincipalMapper.GraceUserIdClaim, principal.PrincipalId) ], "test"))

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
    let reached: HttpHandler = setStatusCode StatusCodes.Status200OK >=> text "reached"

    /// The OrganizationAdmin route as Startup.Server.fs builds it, for a request that names `requestOwnerId` and the
    /// organization, over a record read that answers `readRecordedOwner`.
    let route (requestOwnerId: Guid) (readRecordedOwner: Guid -> Task<Guid option>) =
        AuthorizationMiddleware.requiresRecordedOrganizationPermission
            Operation.OrganizationAdmin
            (fun _ -> Task.FromResult(Resource.Organization(requestOwnerId, organizationId)))
            (fun _ -> readRecordedOwner)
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

    /// A Reader grant permits listing only while Grace can confirm the Organization's Owner.
    [<Test>]
    member _.RepositoryListingRequiresRecordedOrganization() =
        task {
            let grants =
                [
                    EntityNotFoundAnswers.assignment (Scope.Organization(ownerA, organizationId)) "OrganizationReader"
                ]

            /// Supply only in-memory records and assignments to the listing guard.
            let listing recordedOwner assignments =
                let guard =
                    AuthorizationMiddleware.requiresRecordedOrganizationPermission
                        Operation.OrganizationRead
                        (fun _ -> Task.FromResult(Resource.Organization(ownerA, organizationId)))
                        (fun _ id ->
                            Assert.That(id, Is.EqualTo organizationId)
                            Task.FromResult recordedOwner)

                EntityNotFoundAnswers.run (guard >=> reached) (EntityNotFoundAnswers.createContext assignments)

            let! allowed = listing (Some ownerA) grants
            Assert.That(allowed.Body, Is.EqualTo "reached")
            let! missing = EntityNotFoundAnswers.missingEntityAnswer ()
            let! hidden = listing (Some ownerA) []
            Assert.That(hidden, Is.EqualTo missing)
            let! unconfirmed = listing None grants
            Assert.That(unconfirmed, Is.EqualTo missing)
        }

    /// OwnerAdmin on owner A reaches an organization recorded under owner A.
    [<Test>]
    member _.``an owner admin reaches an organization recorded under that owner``() =
        task {
            let! status, body = run (route ownerA (recordedUnder ownerA)) (createContext ownerAdminOnOwnerA)
            Assert.That(status, Is.EqualTo 200, body)
            Assert.That(body, Is.EqualTo "reached")
        }

    /// A caller with no role gets the answer ValidateIds writes for a missing organization, byte for byte, whether the
    /// request names the recorded owner, another owner, or an organization with no record (#1704).
    [<Test>]
    member _.``a caller with no role gets the missing-organization answer whichever owner the request names``() =
        task {
            let! missing = EntityNotFoundAnswers.missingEntityAnswer ()

            for situation, recordedOwner in
                [
                    "the recorded owner", Some ownerA
                    "another owner", Some ownerB
                    "no record", None
                ] do
                let! answer = EntityNotFoundAnswers.run (route ownerA (fun _ -> Task.FromResult recordedOwner)) (EntityNotFoundAnswers.createContext [])
                Assert.That(answer, Is.EqualTo missing, situation)
        }

    /// An admin of one owner who names it for another owner's organization gets the missing-organization answer (#1704).
    [<Test>]
    member _.``an owner admin gets the missing-organization answer for another owner's organization``() =
        task {
            let grants = [ EntityNotFoundAnswers.assignment (Scope.Owner ownerA) "OwnerAdmin" ]

            let! missing = EntityNotFoundAnswers.missingEntityAnswer ()
            let! answer = EntityNotFoundAnswers.run (route ownerA (recordedUnder ownerB)) (EntityNotFoundAnswers.createContext grants)
            Assert.That(answer, Is.EqualTo missing)
        }

    /// A caller who can read the organization but isn't its admin still gets 403 (#1704).
    [<Test>]
    member _.``an organization reader who isn't an admin keeps the 403``() =
        task {
            let grants =
                [
                    EntityNotFoundAnswers.assignment (Scope.Organization(ownerA, organizationId)) "OrganizationReader"
                ]

            let! answer = EntityNotFoundAnswers.run (route ownerA (recordedUnder ownerA)) (EntityNotFoundAnswers.createContext grants)
            Assert.That(answer.Status, Is.EqualTo 403, answer.Body)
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
