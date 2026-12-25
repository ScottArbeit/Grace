namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Validation.Errors
open Grace.Types.Authorization
open Grace.Types.Reference
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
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

        // The Branch-scope role reader fails or answers with no roles, as the loader does.
        let roleReader =
            { new IBranchScopeRoleReader with
                member _.ReadCandidatesAsync(_, _, _) =
                    if loaderFails then
                        Task.FromException<Set<Guid>>(TimeoutException privateDetail)
                    else
                        Task.FromResult Set.empty

                member _.ReadAssignmentsAsync(scope, correlationId) = loader loaderFails (scope, correlationId)
            }

        context.RequestServices <-
            ServiceCollection()
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                .AddSingleton<IGracePermissionEvaluator>(evaluator)
                .AddSingleton<IBranchScopeRoleReader>(roleReader)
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

    /// A tree read cannot turn an unavailable rules grain into a missing result or an unrestricted tree.
    [<Test>]
    member _.TreeReadReportsPermissionStoreFailure() =
        task {
            let context = createContext false None
            context.Items[ Constants.CorrelationId ] <- "tree-policy-test"
            let unavailable _ = Task.FromException<Grace.Types.Common.PathPermission list>(TimeoutException privateDetail)
            let! result = run (CompleteTree.withRules unavailable (fun _ -> reached)) context
            assertUnavailable result
        }

    /// With the loader throwing, a route guard answers two repositories it can't check with the same status and body:
    /// the answer doesn't depend on which repository the request names.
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

    /// A branch the test caller can't see without branch administration: private, contributor-owned, created by another user.
    member private _.ContributorBranch() : Grace.Types.Branch.BranchDto =
        { Grace.Types.Branch.BranchDto.Default with
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = hiddenRepositoryId
            BranchId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e05")
            Visibility = Grace.Types.Visibility.ResourceVisibility.Private
            Ownership = Grace.Types.Visibility.ResourceOwnership.ContributorOwned
            UserId = Grace.Types.Common.UserId "another-contributor"
        }

    /// A public Reference on that branch; its id is the data a visible answer would carry.
    member private this.PublicReference() =
        let branchDto = this.ContributorBranch()

        { ReferenceDto.Default with
            ReferenceId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e06")
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = hiddenRepositoryId
            BranchId = branchDto.BranchId
            CreatedAt = Instant.FromUnixTimeSeconds 0L
        }

    /// A PromotionSet the test caller can't see without repository administration.
    member private _.ContributorPromotionSet() : Grace.Types.PromotionSet.PromotionSetDto =
        { Grace.Types.PromotionSet.PromotionSetDto.Default with
            PromotionSetId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e07")
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = hiddenRepositoryId
            Visibility = Grace.Types.Visibility.ResourceVisibility.Private
            Ownership = Grace.Types.Visibility.ResourceOwnership.ContributorOwned
            CreatorUserId = Some(Grace.Types.Common.UserId "another-contributor")
        }

    /// Answers with what a visibility decision returned. Branch, Repository and DirectoryVersion handlers catch a failure
    /// and answer it through `serverErrorOrUnavailableVisibilityCheck`, as this does.
    member private _.CatchingHandler(decide: HttpContext -> Task<string>) : HttpHandler =
        fun next context ->
            task {
                try
                    let! data = decide context
                    return! text $"data:{data}" next context
                with
                | ex ->
                    return!
                        AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (Grace.Types.Common.GraceError.CreateWithException ex String.Empty "visibility-unavailable-test")
                            context
            }

    /// Runs a handler the way PromotionSet and ApprovalRequest handlers run: failures escape the handler to a request
    /// pipeline built with the step Startup registers, `answerUnavailableVisibilityChecks`.
    member private _.RunEscaping (decide: HttpContext -> Task<string>) (context: HttpContext) =
        task {
            use activity = new System.Diagnostics.Activity("permission-unavailable-test")
            activity.Start() |> ignore

            let handler: HttpHandler =
                fun next context ->
                    task {
                        let! data = decide context
                        return! text $"data:{data}" next context
                    }

            let pipeline = ApplicationBuilder(context.RequestServices)

            pipeline.Use(AuthorizationMiddleware.answerUnavailableVisibilityChecks)
            |> ignore

            pipeline.Run(RequestDelegate(fun context -> handler earlyReturn context :> Task))
            do! pipeline.Build().Invoke(context)
            context.Response.Body.Position <- 0L
            use reader = new StreamReader(context.Response.Body)
            let! body = reader.ReadToEndAsync()
            return context.Response.StatusCode, body
        }

    /// Asserts the retryable answer and that the decision's data never reached the body.
    member private _.AssertUnavailableWithoutData(status: int, body: string) =
        assertUnavailable (status, body)
        Assert.That(body, Does.Not.Contain "data:")

    /// Asserts that, with a check that can run, the same decision answers normally.
    member private _.AssertDecided (expectedData: string) (status: int, body: string) =
        Assert.That(status, Is.EqualTo 200, body)
        Assert.That(body, Is.EqualTo $"data:{expectedData}")

    /// Repository's branch-list visibility check: a check that can't run answers 503 with no branch, never hidden.
    [<Test>]
    member this.``Repository branch visibility answers 503 when its check cannot run``() =
        task {
            let branchDto = this.ContributorBranch()

            let decide context =
                task {
                    let! visible = BranchAudience.canObserveBranch context branchDto
                    return if visible then $"{branchDto.BranchId}" else "hidden"
                }

            let! unavailable = run (this.CatchingHandler decide) (createContext true None)
            this.AssertUnavailableWithoutData unavailable

            let! decided = run (this.CatchingHandler decide) (createContext false None)
            this.AssertDecided "hidden" decided
        }

    /// Rebase accepts a visible BasedOn and gives the same validation error for a hidden Reference or Branch as for a missing Reference.
    [<Test>]
    member this.``Rebase checks both the BasedOn Reference and its owning Branch``() =
        task {
            let branch = this.ContributorBranch()
            let visibleBranch = { branch with Visibility = Grace.Types.Visibility.ResourceVisibility.Public }
            let reference = this.PublicReference()

            let privateReference =
                { reference with
                    Visibility = Grace.Types.Visibility.ResourceVisibility.Private
                    Ownership = Grace.Types.Visibility.ResourceOwnership.ContributorOwned
                    CreatorUserId = Some branch.UserId
                }

            /// Supply the owning Branch without starting Orleans.
            let validate owner dto = Branch.validateRebaseReference (createContext false None) hiddenRepositoryId (fun _ -> Task.FromResult owner) dto

            let! authorized = validate visibleBranch reference
            let! ownReference = validate visibleBranch { privateReference with CreatorUserId = Some(Grace.Types.Common.UserId principal.PrincipalId) }
            let! missing = validate visibleBranch ReferenceDto.Default
            let! hiddenReference = validate visibleBranch privateReference
            let! hiddenBranch = validate branch reference
            Assert.That(authorized |> Result.isOk, Is.True)
            Assert.That(ownReference |> Result.isOk, Is.True)
            Assert.That(missing, Is.EqualTo(Error BranchError.ReferenceIdDoesNotExist: Result<unit, _>))
            Assert.That(hiddenReference, Is.EqualTo missing)
            Assert.That(hiddenBranch, Is.EqualTo missing)
        }

    /// Reject a BasedOn outside the request Repository before looking up its owning Branch.
    [<Test>]
    member this.``Rebase treats a Reference from another Repository as missing without loading its Branch``() =
        task {
            let reference = { this.PublicReference() with RepositoryId = missingRepositoryId }
            let mutable branchLoaded = false

            /// Record any attempt to resolve the owning Branch.
            let loadBranch _ =
                branchLoaded <- true
                Task.FromResult(this.ContributorBranch())

            let! result = Branch.validateRebaseReference (createContext false None) hiddenRepositoryId loadBranch reference
            Assert.That(branchLoaded, Is.False, "Rebase must check the Repository before loading the Branch.")
            Assert.That(result, Is.EqualTo(Error BranchError.ReferenceIdDoesNotExist: Result<unit, _>))
        }

    /// Branch's visible Reference window: a check that can't run answers 503 with no Reference, never a shortened list.
    [<Test>]
    member this.``Branch reference visibility answers 503 when its check cannot run``() =
        task {
            // Another contributor's Branch, so deciding the window needs a check; the caller's own would need none.
            let branchDto = this.ContributorBranch()
            let referenceDto = this.PublicReference()

            let decide context =
                task {
                    let! visible = Branch.filterVisibleReferenceWindowForBranch context branchDto -1 [| referenceDto |]

                    return
                        String.Join(
                            ",",
                            visible
                            |> Array.map (fun reference -> $"{reference.ReferenceId}")
                        )
                }

            let! unavailable = run (this.CatchingHandler decide) (createContext true None)
            this.AssertUnavailableWithoutData unavailable
            Assert.That(snd unavailable, Does.Not.Contain $"{referenceDto.ReferenceId}")

            let! decided = run (this.CatchingHandler decide) (createContext false None)
            this.AssertDecided "" decided
        }

    /// DirectoryVersion's observable-root check: a check that can't run answers 503 with no Reference, never hidden.
    [<Test>]
    member this.``DirectoryVersion reference visibility answers 503 when its check cannot run``() =
        task {
            let branchDto = this.ContributorBranch()
            let referenceDto = this.PublicReference()

            let decide context =
                task {
                    let! visible = BranchAudience.observableLiveReferencesInBranch context branchDto [ referenceDto ]
                    return if visible.Length = 1 then $"{referenceDto.ReferenceId}" else "hidden"
                }

            let! unavailable = run (this.CatchingHandler decide) (createContext true None)
            this.AssertUnavailableWithoutData unavailable

            let! decided = run (this.CatchingHandler decide) (createContext false None)
            this.AssertDecided "hidden" decided
        }

    /// PromotionSet visibility, whose handlers let failures escape: the pipeline answers 503 with no PromotionSet.
    [<Test>]
    member this.``PromotionSet visibility answers 503 when its check cannot run``() =
        task {
            let promotionSet = this.ContributorPromotionSet()

            let decide context =
                task {
                    let! visible = PromotionSet.canObservePromotionSet context promotionSet
                    return if visible then $"{promotionSet.PromotionSetId}" else "hidden"
                }

            let! unavailable = this.RunEscaping decide (createContext true None)
            this.AssertUnavailableWithoutData unavailable

            let! decided = this.RunEscaping decide (createContext false None)
            this.AssertDecided "hidden" decided
        }

    /// An approval request's PromotionSet visibility, whose handlers let failures escape: the pipeline answers 503 with
    /// no approval request.
    [<Test>]
    member this.``ApprovalRequest PromotionSet visibility answers 503 when its check cannot run``() =
        task {
            let promotionSet = this.ContributorPromotionSet()

            let decide context =
                task {
                    let! visible = ApprovalRequest.canObservePromotionSet context promotionSet
                    return if visible then $"{promotionSet.PromotionSetId}" else "hidden"
                }

            let! unavailable = this.RunEscaping decide (createContext true None)
            this.AssertUnavailableWithoutData unavailable

            let! decided = this.RunEscaping decide (createContext false None)
            this.AssertDecided "hidden" decided
        }

    /// A failure that isn't a visibility check still propagates from the pipeline runner, and the catch path still
    /// answers 500: the 503 is only for a check that could not run.
    [<Test>]
    member this.``other failures keep their answer``() =
        task {
            let failing (_: HttpContext) : Task<string> = Task.FromException<string>(InvalidOperationException "not a permission check")

            let! status, body = run (this.CatchingHandler failing) (createContext true None)
            Assert.That(status, Is.EqualTo 500, body)

            let escaping () = this.RunEscaping failing (createContext true None) :> Task

            Assert.ThrowsAsync<InvalidOperationException>(fun () -> escaping ())
            |> ignore
        }

    /// A visibility failure a handler handled itself does not turn a later, different failure into a 503: that failure
    /// keeps its 500 on the catch path and propagates from the pipeline.
    [<Test>]
    member this.``a different failure after a handled visibility failure keeps its answer``() =
        task {
            let branchDto = this.ContributorBranch()

            let failLater context =
                task {
                    try
                        let! _ = BranchAudience.canObserveBranch context branchDto
                        ()
                    with
                    | :? TimeoutException -> ()

                    return! Task.FromException<string>(InvalidOperationException "a later failure")
                }

            let! status, body = run (this.CatchingHandler failLater) (createContext true None)
            Assert.That(status, Is.EqualTo 500, body)
            Assert.That(errorText body, Is.Not.EqualTo PermissionEvaluation.UnavailableMessage)

            let escaping () = this.RunEscaping failLater (createContext true None) :> Task

            Assert.ThrowsAsync<InvalidOperationException>(fun () -> escaping ())
            |> ignore
        }

    /// The recorded failure is answered once: taking it removes it, so a second error path for the same failure gets
    /// nothing; a wrapper around the failure still counts as that failure.
    [<Test>]
    member this.``a visibility failure is answered once``() =
        task {
            let branchDto = this.ContributorBranch()
            let context = createContext true None
            let mutable recorded: exn = null

            try
                let! _ = BranchAudience.canObserveBranch context branchDto
                Assert.Fail("The check should not have answered.")
            with
            | ex -> recorded <- ex

            Assert.That(recorded, Is.TypeOf<TimeoutException>())

            let unrelated = InvalidOperationException "not the recorded failure"

            Assert.That(
                (AuthorizationMiddleware.tryTakeUnavailableVisibilityCheck context unrelated)
                    .IsNone,
                Is.True
            )

            let wrapped = AggregateException(InvalidOperationException("outer", recorded))

            Assert.That(
                (AuthorizationMiddleware.tryTakeUnavailableVisibilityCheck context wrapped)
                    .IsSome,
                Is.True
            )

            Assert.That(
                (AuthorizationMiddleware.tryTakeUnavailableVisibilityCheck context recorded)
                    .IsNone,
                Is.True
            )
        }

    /// Startup registers the 503 step once, after the request is routed and its ids validated and before the endpoints
    /// run, so every endpoint's escaping failure passes through it.
    [<Test>]
    member _.``Startup registers the unavailable visibility check step before the endpoints``() =
        let startupPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Startup.Server.fs"))
        // Formatting may wrap the calls, so whitespace is ignored.
        let startup = RegularExpressions.Regex.Replace(File.ReadAllText startupPath, @"\s+", String.Empty)
        let registration = ".Use(AuthorizationMiddleware.answerUnavailableVisibilityChecks)"
        let registrationIndex = startup.IndexOf(registration, StringComparison.Ordinal)

        Assert.That(registrationIndex, Is.GreaterThanOrEqualTo 0, "Startup must register the step.")
        Assert.That(startup.IndexOf(registration, registrationIndex + 1, StringComparison.Ordinal), Is.EqualTo -1, "Startup registers the step once.")

        let routing = startup.IndexOf(".UseRouting()", StringComparison.Ordinal)
        let validateIds = startup.IndexOf(".UseMiddleware<ValidateIdsMiddleware>()", StringComparison.Ordinal)
        let endpoints = startup.IndexOf(".UseEndpoints(", StringComparison.Ordinal)

        Assert.That(routing, Is.GreaterThanOrEqualTo 0)
        Assert.That(validateIds, Is.GreaterThan routing)
        Assert.That(registrationIndex, Is.GreaterThan validateIds)
        Assert.That(endpoints, Is.GreaterThan registrationIndex)

        Assert.That(
            startup
                .Substring(registrationIndex, endpoints - registrationIndex)
                .Trim(),
            Is.EqualTo registration
        )

/// Covers what the server's log says about a request that fails with an exception (Issue #1767). Every failure is
/// synthetic: the grain factory throws before any actor, store or network is reached. `syntheticDetail` stands in for
/// private text wherever a real failure could carry some.
[<NonParallelizable>]
type RequestFailureLogTests() =
    let ownerId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e11")
    let organizationId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e12")
    let repositoryId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e13")
    let branchId = Guid.Parse("6a1d0b0e-36c5-4a54-9f33-1a2b3c4d5e14")
    let correlationId = "request-failure-log-test"
    let syntheticDetail = "synthetic-private-detail"

    /// Records each entry's category, level, exception, text and structured values.
    let recordingFactory (entries: Collections.Concurrent.ConcurrentQueue<string * LogLevel * exn * string * (string * string) list>) =
        { new ILoggerFactory with
            member _.AddProvider _ = ()
            member _.Dispose() = ()

            member _.CreateLogger category =
                { new ILogger with
                    member _.IsEnabled _ = true
                    member _.BeginScope _ = null

                    member _.Log(level, _, state, ex, formatter) =
                        let values =
                            match box state with
                            | :? Collections.Generic.IReadOnlyList<Collections.Generic.KeyValuePair<string, obj>> as pairs ->
                                [
                                    for pair in pairs do
                                        if pair.Key <> "{OriginalFormat}" then pair.Key, $"{pair.Value}"
                                ]
                            | _ -> []

                        entries.Enqueue(category, level, ex, formatter.Invoke(state, ex), values)
                }
        }

    /// Builds a POST that has passed ValidateIds for one Branch.
    let createContext (path: string) =
        let context = DefaultHttpContext()
        context.Response.Body <- new MemoryStream()
        context.Request.Method <- "POST"
        context.Request.Path <- PathString $"{path}/{syntheticDetail}"
        context.Request.QueryString <- QueryString $"?detail={syntheticDetail}"
        context.Request.ContentType <- "application/json"
        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes $"""{{"Unknown":"{syntheticDetail}"}}""")
        context.Items[ Constants.CorrelationId ] <- correlationId

        context.SetEndpoint(
            Microsoft.AspNetCore.Routing.RouteEndpoint(
                (fun _ -> Task.CompletedTask),
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse path,
                0,
                EndpointMetadataCollection.Empty,
                path
            )
        )

        context.Items[ nameof Grace.Types.Common.GraceIds ] <-
            { Grace.Types.Common.GraceIds.Default with
                OwnerId = ownerId
                OwnerIdString = $"{ownerId}"
                OrganizationId = organizationId
                OrganizationIdString = $"{organizationId}"
                RepositoryId = repositoryId
                RepositoryIdString = $"{repositoryId}"
                BranchId = branchId
                BranchIdString = $"{branchId}"
                HasOwner = true
                HasOrganization = true
                HasRepository = true
                HasBranch = true
            }

        context.RequestServices <-
            ServiceCollection()
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                .BuildServiceProvider()

        context

    /// Reads everything the response holds.
    let responseText (context: HttpContext) = Encoding.UTF8.GetString((context.Response.Body :?> MemoryStream).ToArray())

    /// Runs `body` while every actor lookup throws `failure`, and returns the log entries it caused.
    let captureLog (failure: exn) (body: unit -> Task) =
        task {
            let entries = Collections.Concurrent.ConcurrentQueue<string * LogLevel * exn * string * (string * string) list>()
            let previous = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- recordingFactory entries
            use activity = new System.Diagnostics.Activity("request-failure-log-test")
            activity.Start() |> ignore

            try
                do! Grace.Server.Tests.ActorTestHarness.withActorContext (Grace.Server.Tests.ActorTestHarness.grainFactory (fun _ _ -> raise failure)) body
            finally
                ApplicationContext.loggerFactory <- previous

            return entries.ToArray()
        }

    /// A failure with private text in its message, inner exception and data. It is thrown, so it has a stack trace.
    let privateFailure () =
        try
            let failure = TimeoutException(syntheticDetail, InvalidOperationException syntheticDetail)
            failure.Data[ syntheticDetail ] <- syntheticDetail
            raise failure
        with
        | ex -> ex

    /// The Error entries.
    let errorsIn (entries: (string * LogLevel * exn * string * (string * string) list) array) =
        entries
        |> Array.filter (fun (_, level, _, _, _) -> level >= LogLevel.Error)

    /// Requires exactly one Error entry, holding exactly the redacted summary and no exception.
    let assertOnlySummary (category: string) (route: string) (loggedCorrelationId: string) entries =
        let errors = errorsIn entries
        Assert.That(errors.Length, Is.EqualTo 1, $"{route} must log one Error entry.")
        let logger, _, logged, message, values = errors[0]
        Assert.That(logger, Is.EqualTo "RequestFailure.Server")
        Assert.That(isNull logged, Is.True, "The exception must not reach the logger.")
        Assert.That(message, Is.EqualTo $"Request failed. Category: {category}; Route: {route}; CorrelationId: {loggedCorrelationId}.")

        let expected =
            [
                "Category", category
                "Route", route
                "CorrelationId", loggedCorrelationId
            ]

        Assert.That((values = expected), Is.True, $"Unexpected structured values: {values}")

        for _, _, _, message, values in entries do
            Assert.That($"{message} {values}", Does.Not.Contain syntheticDetail)

    /// Requires one Error entry for an escaped exception, naming the route but not ValidateIds.
    let assertEscaped (route: string) (failure: exn) entries =
        let errors = errorsIn entries
        Assert.That(errors.Length, Is.EqualTo 1)
        let logger, _, logged, message, _ = errors[0]
        // ApplyFailure finds these entries by logger and by the text that ends the message.
        Assert.That(logger, Is.EqualTo "RequestFailure.Server")
        Assert.That(logged, Is.SameAs failure)
        Assert.That(message, Is.EqualTo $"Route: {route}; CorrelationId: {correlationId}; An unhandled exception escaped the request handler.")

    /// Sends a request to one real handler or query runner. The Owner, Organization and Policy handlers validate through
    /// actors first, so their shared query runner is called without validations.
    let send (path: string) (context: HttpContext) =
        match path with
        | "/branch/getReferences" ->
            let parameters = Parameters.Branch.GetReferencesParameters()
            Grace.Server.Branch.processQuery context parameters (fun _ -> [||]) 1 (fun _ _ actor -> actor.Get correlationId)
        | "/branch/get" -> Grace.Server.Branch.Get earlyReturn context
        | "/branch/replayReferenceEvents" -> Grace.Server.Branch.ReplayReferenceEvents earlyReturn context
        | "/organization/get" ->
            let parameters = Parameters.Organization.GetOrganizationParameters()
            Grace.Server.Organization.processQuery context parameters (fun _ -> [||]) 1 (fun _ _ actor -> actor.Get correlationId)
        | "/owner/get" ->
            let parameters = Parameters.Owner.GetOwnerParameters()
            Grace.Server.Owner.processQuery context parameters (fun _ -> [||]) 1 (fun _ _ actor -> actor.Get correlationId)
        | "/policy/current" ->
            let parameters = Parameters.Policy.GetPolicyParameters(TargetBranchId = $"{branchId}")
            Grace.Server.Policy.processQuery context parameters (fun _ -> [||]) (fun _ _ actor -> actor.GetCurrent correlationId)
        | "/repository/get" ->
            let parameters = Parameters.Repository.GetRepositoryParameters()
            Grace.Server.Repository.processQuery context parameters (fun _ -> [||]) 1 (fun _ _ actor -> actor.Get correlationId)
        | other -> invalidArg (nameof path) other

    /// A query whose catch logged nothing answers 500 and leaves one redacted Error entry.
    [<TestCase("/branch/getReferences")>]
    [<TestCase("/branch/replayReferenceEvents")>]
    [<TestCase("/organization/get")>]
    [<TestCase("/owner/get")>]
    [<TestCase("/policy/current")>]
    [<Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``a failed query answers 500 and logs one redacted summary``(path: string) =
        task {
            let context = createContext path

            let! entries =
                captureLog (privateFailure ()) (fun () ->
                    task {
                        let! _ = send path context
                        ()
                    })

            Assert.That(context.Response.StatusCode, Is.EqualTo 500)
            assertOnlySummary "Timeout" path correlationId entries
        }

    /// A catch that already logs its exception doesn't log the summary too. Its own logger is fixed when its module
    /// loads, so in the shared grain process that entry can go to an earlier test's logger.
    [<TestCase("/branch/get")>]
    [<TestCase("/repository/get")>]
    [<Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``a catch that already logs doesn't log a summary too``(path: string) =
        task {
            let context = createContext path

            let! entries =
                captureLog (privateFailure ()) (fun () ->
                    task {
                        let! _ = send path context
                        ()
                    })

            Assert.That(context.Response.StatusCode, Is.EqualTo 500)
            let errors = errorsIn entries
            Assert.That(errors.Length, Is.LessThanOrEqualTo 1)

            Assert.That(
                errors
                |> Array.exists (fun (logger, _, _, _, _) -> logger = "RequestFailure.Server"),
                Is.False
            )
        }

    /// Categories come from a fixed list, and nothing in the exception or its type name changes that.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``each failure is named from the fixed category list``() =
        task {
            let cosmos status = Microsoft.Azure.Cosmos.CosmosException(syntheticDetail, status, 0, syntheticDetail, 0.0) :> exn

            let cases: (exn * string) list =
                [
                    TimeoutException syntheticDetail, "Timeout"
                    TaskCanceledException syntheticDetail, "Canceled"
                    cosmos Net.HttpStatusCode.RequestTimeout, "Timeout"
                    cosmos Net.HttpStatusCode.TooManyRequests, "StorageThrottled"
                    cosmos Net.HttpStatusCode.Forbidden, "Storage"
                    Azure.RequestFailedException(503, syntheticDetail), "Storage"
                    JsonException syntheticDetail, "InvalidJson"
                    ArgumentException(syntheticDetail, syntheticDetail), "InvalidArgument"
                    InvalidOperationException syntheticDetail, "InvalidOperation"
                    Exception syntheticDetail, "Unexpected"
                ]

            for failure, category in cases do
                let context = createContext "/synthetic/category"

                let! entries =
                    captureLog failure (fun () ->
                        Services.logFailureSummary context failure
                        Task.CompletedTask)

                assertOnlySummary category "/synthetic/category" correlationId entries
        }

    /// A caller chooses the correlation ID header, so only a short identifier is logged. A request that matched no
    /// route is logged as unmatched, because its path is the caller's text.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``caller text can't enter the summary``() =
        task {
            let generated = Utilities.generateCorrelationId ()

            for sent, logged in
                [
                    generated, generated
                    String('a', 64), String('a', 64)
                    String('a', 65), "omitted"
                    "synthetic@example.test", "omitted"
                    "synthetic\nsecond line", "omitted"
                    "", "omitted"
                    null, "omitted"
                ] do
                let context = createContext "/synthetic/caller"
                context.SetEndpoint null
                context.Items[ Constants.CorrelationId ] <- sent
                let failure = privateFailure ()

                let! entries =
                    captureLog failure (fun () ->
                        Services.logFailureSummary context failure
                        Task.CompletedTask)

                assertOnlySummary "Timeout" "unmatched" logged entries
        }

    /// A visibility check that could not run still answers 503, with no Error entry and no exception text.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``an unavailable visibility check answers 503 without an Error entry``() =
        task {
            let failure = TimeoutException syntheticDetail
            let context = createContext "/branch/get"

            let! entries =
                captureLog failure (fun () ->
                    task {
                        try
                            AuthorizationMiddleware.failVisibilityCheck context Operation.RepositoryRead Resource.System failure
                        with
                        | ex ->
                            let! _ =
                                AuthorizationMiddleware.loggedServerErrorOrUnavailableVisibilityCheck
                                    ex
                                    (Grace.Types.Common.GraceError.CreateWithException ex String.Empty correlationId)
                                    context

                            ()
                    })

            Assert.That(context.Response.StatusCode, Is.EqualTo 503)
            Assert.That(responseText context, Does.Not.Contain syntheticDetail)

            Assert.That((errorsIn entries).Length, Is.Zero)
        }

    /// An exception that escapes a handler is logged once with its route and correlation ID. Neither the entry nor the
    /// response blames ValidateIds, and the response holds no exception text.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``an escaped exception is logged and answered without blaming ValidateIds``() =
        task {
            let path = "/synthetic/escape"
            let failure = InvalidOperationException syntheticDetail
            let context = createContext path

            context.Items.Remove(nameof Grace.Types.Common.GraceIds)
            |> ignore

            let! entries =
                captureLog failure (fun () ->
                    Grace
                        .Server
                        .Middleware
                        .ValidateIdsMiddleware(RequestDelegate(fun _ -> Task.FromException failure))
                        .Invoke context)

            Assert.That(context.Response.StatusCode, Is.EqualTo 500)
            Assert.That(responseText context, Does.Contain "An unhandled exception occurred")
            Assert.That(responseText context, Does.Not.Contain "ValidateIds")
            Assert.That(responseText context, Does.Not.Contain syntheticDetail)
            assertEscaped path failure entries
        }

    /// Once the response has started, its status and body can't change. The exception is logged, the connection is
    /// aborted so the client can't mistake a partial body for a complete one, and no second exception is raised.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``an exception after the response started aborts it without a second exception``() =
        task {
            let path = "/synthetic/started"
            let failure = InvalidOperationException syntheticDetail
            let context = createContext path

            context.Items.Remove(nameof Grace.Types.Common.GraceIds)
            |> ignore

            let body = context.Response.Body

            context.Features.Set<Features.IHttpResponseFeature>(
                { new Features.HttpResponseFeature() with
                    member _.HasStarted = true
                }
            )

            let mutable aborted = false

            context.Features.Set<Features.IHttpRequestLifetimeFeature>(
                { new Features.IHttpRequestLifetimeFeature with
                    member _.RequestAborted
                        with get () = Threading.CancellationToken.None
                        and set _ = ()

                    member _.Abort() = aborted <- true
                }
            )

            let! entries =
                captureLog failure (fun () ->
                    Grace
                        .Server
                        .Middleware
                        .ValidateIdsMiddleware(RequestDelegate(fun _ -> Task.FromException failure))
                        .Invoke context)

            Assert.That(context.Response.StatusCode, Is.EqualTo 200)
            Assert.That(body.Length, Is.Zero)
            Assert.That(aborted, Is.True)
            assertEscaped path failure entries
        }

#if DEBUG
    /// In a Debug build, the completion entry is written after the handler finishes, so it has the handler's status and
    /// includes the handler's time.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``the Debug completion entry has the final status and full duration``() =
        task {
            let context = createContext "/synthetic/complete"

            context.Items.Remove(nameof Grace.Types.Common.GraceIds)
            |> ignore

            let next =
                RequestDelegate (fun context ->
                    task {
                        do! Task.Delay 200
                        context.Response.StatusCode <- 418
                    })

            let! entries =
                captureLog (InvalidOperationException syntheticDetail) (fun () ->
                    Grace
                        .Server
                        .Middleware
                        .ValidateIdsMiddleware(next)
                        .Invoke context)

            let message =
                entries
                |> Array.pick (fun (_, level, _, message, _) ->
                    if level = LogLevel.Debug
                       && message.Contains "Status code:" then
                        Some message
                    else
                        None)

            Assert.That(message, Does.Contain "Status code: 418")

            let elapsed =
                RegularExpressions
                    .Regex
                    .Match(
                        message,
                        @"Elapsed:\s*([0-9.,]+)ms"
                    )
                    .Groups[1]
                    .Value

            Assert.That(Double.Parse(elapsed, Globalization.CultureInfo.InvariantCulture), Is.GreaterThanOrEqualTo 190.0)
        }
#endif
