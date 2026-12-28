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

            let reader = Branch.AnnotationPathReader(repositoryDto, "file.txt", "permission-unavailable-test", System.Threading.CancellationToken.None)
            let! unavailable = Branch.buildEffectiveHistory (createContext true None) reader "file.txt" referenceDto.ReferenceId [| referenceDto |]

            match unavailable with
            | Error (Branch.AnnotationPermissionUnavailable (resource, ex)) ->
                Assert.That(resource, Is.EqualTo(Resource.Branch(ownerId, organizationId, hiddenRepositoryId, referenceDto.BranchId)))
                Assert.That(ex, Is.TypeOf<TimeoutException>())
            | other -> Assert.Fail($"Expected the history to fail as unavailable, but got {other}.")

            let! denied = Branch.buildEffectiveHistory (createContext false None) reader "file.txt" referenceDto.ReferenceId [| referenceDto |]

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

    /// Fail before any actor call and check the actual file entry, including any request scopes the logger appends.
    [<TestCase("/diff/getDiff", false, "aB3dE6gH9jK0")>]
    [<TestCase("/owner/listOrganizations", false, "client-id.1767")>]
    [<TestCase("/owner/listOrganizations", true, "client-id_1767")>]
    [<TestCase("/owner/get", true, "owner-query-1767")>]
    [<TestCase("/owner/get", true, "Bearer private-token")>]
    member _.``a failed query logs one correlated Error without request details``(route: string, inner: bool, id: string) =
        task {
            use output = new MemoryStream()
            use writer = new StreamWriter(output, UTF8Encoding(false))
            let scopes = LoggerExternalScopeProvider() :> IExternalScopeProvider
            use scope = scopes.Push("private-scope")
            let expectedActivity = ref (null: System.Diagnostics.Activity)
            let loggedActivity = ref (null: System.Diagnostics.Activity)

            /// Inspect the ambient activity when FileLogger writes the entry.
            let currentScopes () =
                loggedActivity.Value <- System.Diagnostics.Activity.Current
                scopes

            use factory =
                { new ILoggerFactory with
                    member _.AddProvider _ = ()
                    member _.CreateLogger name = Program.FileLogger(name, LogLevel.Error, writer, currentScopes) :> ILogger
                    member _.Dispose() = ()
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<ILoggerFactory>(factory)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Response.Body <- new MemoryStream()
            context.Request.Method <- "POST"
            context.Request.Path <- PathString("/private-path")
            context.Request.ContentType <- "application/json"
            context.Request.Headers[ "Authorization" ] <- Microsoft.Extensions.Primitives.StringValues("Bearer private-credential")
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes """{"private-body":""")
            context.Items[ Constants.CorrelationId ] <- id

            if route <> "/diff/getDiff" then
                context.Request.Headers[ Constants.CorrelationIdHeaderKey ] <- Microsoft.Extensions.Primitives.StringValues(id)

            /// Stop inside the shared Owner query processor before it creates an actor proxy.
            let failValidation (_: Grace.Shared.Parameters.Owner.GetOwnerParameters) =
                expectedActivity.Value <- System.Diagnostics.Activity.Current
                raise (InvalidOperationException "private-exception")

            let handler: HttpHandler =
                fun next context ->
                    expectedActivity.Value <- System.Diagnostics.Activity.Current

                    if inner then
                        let query = if route = "/owner/get" then Owner.processQuery else Owner.processRawQuery
                        query context (Grace.Shared.Parameters.Owner.GetOwnerParameters()) failValidation 1 (fun _ _ _ -> Task.FromResult "unreachable")
                    elif route = "/diff/getDiff" then
                        Diff.GetDiff next context
                    else
                        Owner.ListOrganizations next context

            let! status, body = run handler context
            Assert.That(status, Is.EqualTo 500)
            use response = JsonDocument.Parse body

            Assert.That(
                response
                    .RootElement
                    .GetProperty("CorrelationId")
                    .GetString(),
                Is.EqualTo id
            )

            let entry = Encoding.UTF8.GetString(output.ToArray())

            Assert.That(
                entry
                    .Split(
                        Environment.NewLine,
                        StringSplitOptions.RemoveEmptyEntries
                    )
                    .Length,
                Is.EqualTo 1
            )

            Assert.That(entry, Does.Contain "[Error]")
            Assert.That(entry, Does.Contain route)
            Assert.That(entry, Does.Not.Contain "private-")
            if inner then Assert.That(entry, Does.Contain "InvalidOperationException")
            let expectedId = if id = "Bearer private-token" then "[redacted]" else id
            Assert.That(entry, Does.Contain $"CorrelationId: {expectedId}")
            Assert.That(loggedActivity.Value, Is.Not.Null)
            Assert.That(loggedActivity.Value.TraceId, Is.EqualTo expectedActivity.Value.TraceId)
            Assert.That(loggedActivity.Value.SpanId, Is.EqualTo expectedActivity.Value.SpanId)
        }

/// Covers how an exception that escapes a handler is described (Issue #1767). The exception is made up.
[<NonParallelizable>]
type EscapedExceptionWordingTests() =

    /// ValidateIds catches what the rest of the pipeline lets escape. Its one entry and its response describe the request
    /// as failing, not ValidateIds, and the entry's text and the response hold nothing from the exception or request.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``an escaped exception isn't blamed on ValidateIds``() =
        task {
            let placeholder = "synthetic-placeholder"
            let failure = InvalidOperationException placeholder
            let entries = ResizeArray<LogLevel * exn * string * string list>()

            let logger =
                { new ILogger with
                    member _.IsEnabled _ = true
                    member _.BeginScope _ = null

                    member _.Log(level, _, state, ex, formatter) =
                        let names =
                            (box state :?> Collections.Generic.IReadOnlyList<Collections.Generic.KeyValuePair<string, obj>>)
                            |> Seq.map (fun pair -> pair.Key)
                            |> List.ofSeq

                        entries.Add((level, ex, formatter.Invoke(state, ex), names))
                }

            let context = DefaultHttpContext()
            context.Request.Path <- PathString $"/{placeholder}"
            context.Items[ Constants.CorrelationId ] <- placeholder
            use body = new MemoryStream()
            context.Response.Body <- body
            let previous = ApplicationContext.loggerFactory

            try
                ApplicationContext.loggerFactory <-
                    { new ILoggerFactory with
                        member _.AddProvider _ = ()
                        member _.CreateLogger _ = logger
                        member _.Dispose() = ()
                    }

                do!
                    Grace
                        .Server
                        .Middleware
                        .ValidateIdsMiddleware(RequestDelegate(fun _ -> Task.FromException failure))
                        .Invoke context
            finally
                ApplicationContext.loggerFactory <- previous

            let errors = entries.FindAll(fun (level, _, _, _) -> level >= LogLevel.Error)

            Assert.That(errors.Count, Is.EqualTo 1)
            let _, logged, message, names = errors[0]
            Assert.That(logged, Is.SameAs failure)
            Assert.That(message, Does.Match @"^\S+: An unhandled exception occurred while handling the request\.$")
            Assert.That(message, Does.Not.Contain placeholder)
            Assert.That((names = [ "CurrentInstant"; "{OriginalFormat}" ]), Is.True, $"Unexpected values: {names}")
            Assert.That(context.Response.StatusCode, Is.EqualTo 500)
            let response = Encoding.UTF8.GetString(body.ToArray())
            Assert.That(response, Does.Match @"^\S+: An unhandled exception occurred while handling the request\.$")
            Assert.That(response, Does.Not.Contain placeholder)
        }

open Grace.Actors.Interfaces
open Grace.Server.Tests
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Repository
open Grace.Types.Validation
open Grace.Types.WorkItem

/// A successful command followed by a missing or unchanged result must produce one correlated error.
[<NonParallelizable>]
type MissingWriteResultTests() =
    let correlationId = "missing-write-result"

    let ids = { GraceIds.Default with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = Guid.NewGuid() }

    /// Acknowledge the command without changing the actor's answer to Get.
    let acknowledge () =
        let result: GraceResult<string> = Ok(GraceReturnValue.Create "ok" correlationId)
        box (Task.FromResult result)

    /// Run the handler with fake actors and collect only the diagnostic's three fixed fields.
    let check (handler: HttpHandler) parameters resolve (route: string) (failure: string) =
        ActorTestHarness.withActorContext (ActorTestHarness.grainFactory resolve) (fun () ->
            task {
                let errors = Collections.Concurrent.ConcurrentQueue<string * string * string>()

                let logger =
                    { new ILogger with
                        member _.IsEnabled _ = true
                        member _.BeginScope _ = null

                        member _.Log(level, _, state, _, _) =
                            if level >= LogLevel.Error then
                                let fields =
                                    match box state with
                                    | :? seq<Collections.Generic.KeyValuePair<string, obj>> as properties -> properties
                                    | _ -> Seq.empty

                                /// Read one named property without rendering the message or enumerating scopes.
                                let field name =
                                    fields
                                    |> Seq.tryPick (fun pair -> if pair.Key = name then Some(string pair.Value) else None)
                                    |> Option.defaultValue String.Empty

                                errors.Enqueue((field "Route", field "Failure", field "CorrelationId"))
                    }

                use factory =
                    { new ILoggerFactory with
                        member _.AddProvider _ = ()
                        member _.CreateLogger _ = logger
                        member _.Dispose() = ()
                    }

                use services =
                    ServiceCollection()
                        .AddGiraffe()
                        .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                        .AddSingleton<ILoggerFactory>(factory)
                        .BuildServiceProvider()

                use activity = new System.Diagnostics.Activity("missing-write-result")
                activity.Start() |> ignore
                use request = new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
                use response = new MemoryStream()
                let context = DefaultHttpContext()
                context.RequestServices <- services
                context.Request.Method <- "POST"
                context.Request.ContentType <- "application/json"
                context.Request.Body <- request
                context.Response.Body <- response
                context.Items[ Constants.CorrelationId ] <- correlationId
                context.Items[ nameof GraceIds ] <- ids
                let! _ = handler earlyReturn context
                Assert.That(context.Response.StatusCode, Is.EqualTo 500)
                Assert.That(errors.Count, Is.EqualTo 1)
                Assert.That(Seq.exactlyOne errors, Is.EqualTo((route, failure, correlationId)))
            })

    /// Record succeeds but the ValidationResult actor cannot return the saved result.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.MissingValidationResultLogsOnce() =
        let id = Guid.NewGuid()
        let mutable recorded = false

        let parameters =
            Grace.Shared.Parameters.Validation.RecordValidationResultParameters(
                ValidationResultId = string id,
                ValidationName = "build",
                ValidationVersion = "1",
                Status = "Pass"
            )

        /// Only the recorded ValidationResult may be read back.
        let resolve (kind: Type) key =
            if kind <> typeof<IValidationResultActor>
               || key <> box id then
                failwith "Unexpected actor."

            ActorTestHarness.dispatchProxy<IValidationResultActor> (fun methodInfo _ ->
                match methodInfo.Name with
                | "Handle" ->
                    recorded <- true
                    acknowledge ()
                | "Get" when recorded -> box (Task.FromResult(None: ValidationResultDto option))
                | name -> failwith $"Unexpected ValidationResult call {name}.")
            |> box

        check ValidationResult.Record parameters resolve "/validation-result/record" "Saved validation result was missing"

    /// The linked Artifact still has no deletion timestamp after DeleteLogical succeeds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UnchangedAttachmentLogsOnce() =
        let workItemId = Guid.NewGuid()
        let artifactId = Guid.NewGuid()
        let workItem = { WorkItemDto.Default with WorkItemId = workItemId; ArtifactIds = [ artifactId ] }

        let artifact =
            { ArtifactMetadata.Default with
                ArtifactId = artifactId
                OwnerId = ids.OwnerId
                OrganizationId = ids.OrganizationId
                RepositoryId = ids.RepositoryId
                WorkItemId = Some workItemId
                ArtifactType = ArtifactType.AgentSummary
            }

        let parameters =
            Grace.Shared.Parameters.WorkItem.DeleteWorkItemAttachmentParameters(
                WorkItemId = string workItemId,
                ArtifactId = string artifactId,
                DeleteReason = "test"
            )

        /// Return the same attachment before and after the delete command.
        let resolve (kind: Type) key =
            if kind = typeof<IWorkItemActor>
               && key = box workItemId then
                ActorTestHarness.dispatchProxy<IWorkItemActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult true)
                    | "Get" -> box (Task.FromResult workItem)
                    | name -> failwith $"Unexpected WorkItem call {name}.")
                |> box
            elif kind = typeof<IArtifactActor>
                 && key = box artifactId then
                ActorTestHarness.dispatchProxy<IArtifactActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult(Some artifact))
                    | "GetEvents" -> box (Task.FromResult(Array.empty<ArtifactEvent> :> Collections.Generic.IReadOnlyList<ArtifactEvent>))
                    | "Handle" -> acknowledge ()
                    | name -> failwith $"Unexpected Artifact call {name}.")
                |> box
            elif kind = typeof<IRepositoryActor>
                 && key = box ids.RepositoryId then
                ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult RepositoryDto.Default)
                    | name -> failwith $"Unexpected Repository call {name}.")
                |> box
            else
                failwith "Unexpected actor."

        check WorkItem.DeleteAttachment parameters resolve "/work/attachments/delete" "Attachment deletion state was not persisted"
