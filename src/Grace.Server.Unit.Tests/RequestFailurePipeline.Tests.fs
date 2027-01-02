namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Middleware
open Grace.Shared
open Grace.Shared.Parameters.Owner
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.Organization
open Grace.Types.Common
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open NUnit.Framework
open Grace.Server.Tests
open System
open System.Collections.Concurrent
open System.Net
open System.Threading.Tasks

/// Exercise the property builder used by Owner, Organization and Repository when applying an event fails.
module ActorExceptionDetailsTests =
    /// Preserve the outer details and append only a real cause.
    [<Test>]
    let ``Actor errors retain the exact details for absent and present causes`` () =
        let outer = Utilities.ExceptionResponse.Create(Exception("Apply failed"))
        let nested = Utilities.ExceptionResponse.Create(Exception("Apply failed", Exception("Read failed")))

        for response, expected in
            [
                outer, outer.``exception``
                { outer with innerException = null }, outer.``exception``
                nested, nested.``exception`` + nested.innerException
            ] do
            let error =
                GraceError.Create "Apply event" "example"
                |> Grace.Actors.Types.withExceptionDetails response

            Assert.That(error.Properties["Exception details"], Is.EqualTo expected)

/// Run the production correlation and ID middleware over an in-memory HTTP transport.
[<NonParallelizable>]
type RequestFailurePipelineTests() =
    /// Observe all errors from both the middleware and the request's logger factory.
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    [<TestCase("query")>]
    [<TestCase("list")>]
    [<TestCase("diff")>]
    [<TestCase("diffQuery")>]
    [<TestCase("diffSha256")>]
    [<TestCase("diffBlake3")>]
    [<TestCase("diffResult")>]
    [<TestCase("review")>]
    [<TestCase("directory")>]
    [<TestCase("queue")>]
    [<TestCase("queueUnavailable")>]
    [<TestCase("work")>]
    [<TestCase("organization")>]
    [<TestCase("organizationGet")>]
    [<TestCase("repositories")>]
    [<TestCase("references")>]
    [<TestCase("replay")>]
    [<TestCase("boundary")>]
    [<TestCase("connect")>]
    [<TestCase("resolve")>]
    [<TestCase("unavailable")>]
    [<TestCase("escaped")>]
    [<TestCase("started")>]
    member _.``a failed request logs once and preserves a started response``(scenario: string) =
        let failure = InvalidOperationException("synthetic query failure")
        let hashDiff = scenario = "diffSha256" || scenario = "diffBlake3"
        let mutable pagesRead = 0
        let mutable reachedQuery = false

        let branchHandler =
            match scenario with
            | "boundary" -> Some Grace.Server.Branch.GetReferenceMaterializationBoundary
            | "connect" -> Some Grace.Server.Branch.GetConnect
            | "resolve" -> Some Grace.Server.Branch.ResolveReferenceEventBoundary
            | "replay" -> Some Grace.Server.Branch.ReplayReferenceEvents
            | _ -> None

        /// Fail the first lookup inside the production handler.
        let failLookup (methodInfo: System.Reflection.MethodInfo) _ =
            if methodInfo.Name <> "Exists" then
                invalidOp $"Unexpected call: {methodInfo.Name}"

            reachedQuery <- true
            raise failure

        let factory =
            ActorTestHarness.grainFactory (fun actor _ ->
                if actor = typeof<IBranchActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                            if branchHandler.IsSome && methodInfo.Name = "Get" then
                                reachedQuery <- true

                                if scenario = "boundary" || scenario = "connect" then
                                    raise (ArgumentException("synthetic boundary failure"))

                                raise failure

                            invalidOp $"Unexpected call: {methodInfo.Name}")
                    )
                elif actor = typeof<IPromotionSetActor> then
                    box (ActorTestHarness.dispatchProxy<IPromotionSetActor> failLookup)
                elif actor = typeof<IWorkItemActor> then
                    box (ActorTestHarness.dispatchProxy<IWorkItemActor> failLookup)
                elif actor = typeof<IPromotionQueueActor> then
                    box (ActorTestHarness.dispatchProxy<IPromotionQueueActor>(fun _ _ -> invalidOp "Unexpected queue call"))
                elif actor = typeof<IDirectoryVersionActor> then
                    box (ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun _ _ -> invalidOp "Unexpected directory call"))
                elif actor = typeof<IOrganizationActor> then
                    box (ActorTestHarness.dispatchProxy<IOrganizationActor>(fun methodInfo _ -> invalidOp $"Unexpected call: {methodInfo.Name}"))
                elif actor = typeof<IOwnerActor> then
                    box (ActorTestHarness.dispatchProxy<IOwnerActor>(fun methodInfo _ -> invalidOp $"Unexpected call: {methodInfo.Name}"))
                else
                    invalidOp $"Unexpected actor: {actor.Name}")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let errors = ConcurrentQueue<exn * string>()
                let id = Guid.NewGuid().ToString("N")

                let route =
                    match scenario with
                    | "list" -> "/owner/listOrganizations"
                    | "diffSha256" -> "/diff/getDiffBySha256Hash"
                    | "diffBlake3" -> "/diff/getDiffByBlake3Hash"
                    | "diffResult"
                    | "diffQuery"
                    | "diff" -> "/diff/getDiff"
                    | "review" -> "/review/notes"
                    | "work" -> "/work/attachments/list"
                    | "directory" -> "/directory/get"
                    | "queueUnavailable"
                    | "queue" -> "/queue/status"
                    | "organization"
                    | "organizationGet" -> "/organization/get"
                    | "repositories" -> "/organization/listRepositories"
                    | "references"
                    | "unavailable" -> "/branch/getReferences"
                    | "boundary" -> "/branch/getReferenceMaterializationBoundary"
                    | "connect" -> "/branch/getConnect"
                    | "resolve" -> "/branch/resolveReferenceEventBoundary"
                    | "replay" -> "/branch/replayReferenceEvents"
                    | _ -> "/owner/get"

#if DEBUG
                let completions = ConcurrentQueue<int * float>()
                let handlerTime = System.Diagnostics.Stopwatch()
#endif

                use sink =
                    { new ILoggerProvider with
                        member _.Dispose() = ()

                        member _.CreateLogger _ =
                            { new ILogger with
                                member _.BeginScope _ = null
                                member _.IsEnabled level = level >= LogLevel.Debug

                                member _.Log(level, _, state, ex, format) =
                                    if level >= LogLevel.Error then
                                        errors.Enqueue((ex, format.Invoke(state, ex)))
#if DEBUG
                                    elif level = LogLevel.Debug then
                                        match box state with
                                        | :? System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, obj>> as values ->
                                            let fields = values |> Seq.map (fun item -> item.Key, item.Value) |> dict

                                            if fields.ContainsKey "elapsed" && fields.ContainsKey "graceIds" then
                                                completions.Enqueue((unbox<int> fields["statusCode"], Double.Parse(string fields["elapsed"])))
                                        | _ -> ()
#endif
                            }
                    }

                /// Fail inside the query, after validation and proxy creation.
                let query context _ _ : Task<string> =
                    reachedQuery <- true

                    task {
#if DEBUG
                        handlerTime.Start()
                        do! Task.Delay(40)
                        handlerTime.Stop()
#endif
                        if scenario = "unavailable" || scenario = "queueUnavailable" then
                            let resource = Grace.Types.Authorization.Resource.Repository(Guid.Empty, Guid.Empty, Guid.Empty)

                            return
                                Grace.Server.Security.AuthorizationMiddleware.failVisibilityCheck
                                    context
                                    Grace.Types.Authorization.Operation.RepositoryRead
                                    resource
                                    failure
                        else
                            return raise failure
                    }

                /// Use a synthetic endpoint so no real Owner or repository is read.
                let handle (context: HttpContext) =
                    task {
                        use activity = new System.Diagnostics.Activity("synthetic-query")
                        activity.Start() |> ignore

                        if scenario = "started" then
                            context.Response.StatusCode <- 202
                            do! context.Response.WriteAsync("accepted")
                            do! context.Response.Body.FlushAsync()
                            raise failure
                        elif scenario = "escaped" then
                            raise failure
                        elif hashDiff then
                            let repository = Guid.NewGuid()
                            context.Items[nameof GraceIds] <- { GraceIds.Default with RepositoryId = repository; RepositoryIdString = string repository }

                            let container =
                                RecordingCosmosContainer(fun _ ->
                                    [
                                        if scenario = "diffBlake3" then
                                            yield Ok [||]
                                        // The read policy propagates this error without retrying the scripted page.
                                        yield Error(System.Collections.Generic.KeyNotFoundException(failure.Message) :> exn)
                                    ])

                            let provider, previous = Grace.Actors.Context.actorStateStorageProvider, Grace.Actors.Context.cosmosContainer
                            let actorLogger = Grace.Actors.Context.loggerFactory

                            try
                                Grace.Actors.Context.setLoggerFactory ApplicationContext.loggerFactory
                                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                                Grace.Actors.Context.setCosmosContainer container

                                let handler =
                                    if scenario = "diffSha256" then
                                        Grace.Server.Diff.GetDiffBySha256Hash
                                    else
                                        Grace.Server.Diff.GetDiffByBlake3Hash

                                let! _ = handler (fun ctx -> Task.FromResult(Some ctx)) context
                                pagesRead <- container.PagesRead
                            finally
                                Grace.Actors.Context.setCosmosContainer previous
                                Grace.Actors.Context.setActorStateStorageProvider provider
                                Grace.Actors.Context.setLoggerFactory actorLogger
                        elif scenario = "diff" || scenario = "organizationGet" || scenario = "repositories" then
                            let handler =
                                match scenario with
                                | "organizationGet" -> Grace.Server.Organization.Get
                                | "repositories" -> Grace.Server.Organization.ListRepositories
                                | _ -> Grace.Server.Diff.GetDiff

                            let! _ = handler (fun ctx -> Task.FromResult(Some ctx)) context
                            ()
                        elif branchHandler.IsSome then
                            let! _ = branchHandler.Value (fun ctx -> Task.FromResult(Some ctx)) context
                            ()
                        elif scenario = "diffResult" then
                            let actor =
                                ActorTestHarness.dispatchProxy<IDiffActor>(fun methodInfo _ ->
                                    if methodInfo.Name <> "GetDiff" then
                                        invalidOp "Unexpected Diff call"

                                    reachedQuery <- true
                                    let result: Result<Grace.Types.Diff.DiffDto, GraceError> option = Some(Error(GraceError.Create failure.Message id))
                                    box (Task.FromResult result))

                            let! _ = Grace.Server.Diff.readObservableDiff context (Grace.Shared.Parameters.Diff.GetDiffParameters()) actor
                            ()
                        elif scenario = "diffQuery" then
                            let! _ =
                                Grace.Server.Diff.processQuery context (Grace.Shared.Parameters.Diff.GetDiffParameters()) (fun _ ->
                                    reachedQuery <- true
                                    raise failure)

                            ()
                        elif
                            List.contains
                                scenario
                                [
                                    "organization"
                                    "references"
                                    "unavailable"
                                    "queue"
                                    "queueUnavailable"
                                    "directory"
                                    "review"
                                    "work"
                                ]
                        then
                            // The processors read the selected IDs before calling the fabricated query.
                            let ids =
                                { GraceIds.Default with
                                    OrganizationIdString = string Guid.Empty
                                    RepositoryIdString = string Guid.Empty
                                    BranchIdString = string Guid.Empty
                                }

                            context.Items[nameof GraceIds] <- ids

                            if scenario = "review" || scenario = "work" then
                                let handler =
                                    if scenario = "review" then
                                        Grace.Server.Review.GetNotes
                                    else
                                        Grace.Server.WorkItem.ListAttachments

                                let! _ = handler (fun ctx -> Task.FromResult(Some ctx)) context
                                ()
                            elif scenario = "queue" || scenario = "queueUnavailable" then
                                let parameters = Grace.Shared.Parameters.Queue.QueueStatusParameters(TargetBranchId = id)
                                let! _ = Grace.Server.Queue.processQuery context parameters (fun _ -> [||]) query
                                ()
                            elif scenario = "directory" then
                                let parameters =
                                    Grace.Shared.Parameters.DirectoryVersion.GetParameters(DirectoryVersionId = id, RepositoryId = ids.RepositoryIdString)

                                let! _ = Grace.Server.DirectoryVersion.processQuery context parameters (fun _ -> [||]) 1 query
                                ()
                            elif scenario = "organization" then
                                let! _ = Grace.Server.Organization.processQuery context (GetOrganizationParameters()) (fun _ -> [||]) 1 query
                                ()
                            else
                                let! _ = Grace.Server.Branch.processQuery context (GetReferencesParameters()) (fun _ -> [||]) 1 query
                                ()
                        else
                            let runQuery = if scenario = "list" then Owner.processRawQuery else Owner.processQuery
                            let! _ = runQuery context (GetOwnerParameters()) (fun _ -> [||]) 1 query
                            ()
                    }
                    :> Task

                let previousLogger = ApplicationContext.loggerFactory

                try
                    use host =
                        HostBuilder()
                            .ConfigureWebHost(fun web ->
                                web
                                    .UseTestServer()
                                    .ConfigureServices(fun services ->
                                        services.AddRouting().AddGiraffe().AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                                        |> ignore)
                                    .Configure(fun app ->
                                        ApplicationContext.loggerFactory <- app.ApplicationServices.GetRequiredService<ILoggerFactory>()

                                        app
                                            .UseMiddleware<CorrelationIdMiddleware>()
                                            .UseRouting()
                                            .UseMiddleware<ValidateIdsMiddleware>()
                                            .UseEndpoints(fun endpoints -> endpoints.MapPost(route, RequestDelegate handle) |> ignore)
                                        |> ignore)
                                |> ignore)
                            .ConfigureLogging(fun logging -> logging.SetMinimumLevel(LogLevel.Debug).AddProvider(sink) |> ignore)
                            .Build()

                    do! host.StartAsync()
                    use client = host.GetTestClient()
                    client.DefaultRequestHeaders.Add(Constants.CorrelationIdHeaderKey, id)
                    use request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, route)

                    if hashDiff then
                        let hash = String('a', 64)
                        let body = Grace.Shared.Utilities.serialize {| Sha256Hash1 = hash; Sha256Hash2 = hash; Blake3Hash1 = hash; Blake3Hash2 = hash |}
                        request.Content <- new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json")
                    elif scenario = "review" || scenario = "work" then
                        let field = if scenario = "review" then "PromotionSetId" else "WorkItemId"

                        request.Content <-
                            new System.Net.Http.StringContent($"{{\"{field}\":\"{Guid.NewGuid()}\"}}", System.Text.Encoding.UTF8, "application/json")
                    elif branchHandler.IsSome then
                        request.Content <- new System.Net.Http.StringContent("{}", System.Text.Encoding.UTF8, "application/json")

                    use! response = client.SendAsync(request, System.Net.Http.HttpCompletionOption.ResponseHeadersRead)

                    let! body =
                        task {
                            try
                                let! text = response.Content.ReadAsStringAsync()
                                return Ok text
                            with ex ->
                                return Error(ex.GetBaseException())
                        }

                    do! host.StopAsync()
                    let unavailable = scenario = "unavailable" || scenario = "queueUnavailable"
                    let expectedErrors = if unavailable then 0 else 1
                    Assert.That(errors.Count, Is.EqualTo expectedErrors)
                    let logged, text = if errors.IsEmpty then null, "" else errors.ToArray()[0]

                    if scenario = "escaped" || scenario = "started" then
                        Assert.That(text, Does.Contain route)
                        Assert.That(text, Does.Contain id)
                        Assert.That(text, Does.Not.Contain failure.Message)

                    if hashDiff then
                        Assert.That(pagesRead, Is.EqualTo(if scenario = "diffSha256" then 1 else 2))
                        Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.ServiceUnavailable)
                        Assert.That(text, Does.Contain route)
                        Assert.That(text, Does.Contain id)
                        Assert.That(text, Does.Contain "KeyNotFoundException")
                        Assert.That(text, Does.Not.Contain failure.Message)

                        match body with
                        | Ok message ->
                            Assert.That(message, Does.Contain("try again").IgnoreCase)
                            Assert.That(message, Does.Not.Contain failure.Message)
                        | Error cause -> raise cause
                    elif unavailable then
                        Assert.That(reachedQuery, Is.True)
                        Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.ServiceUnavailable)
                    elif scenario = "started" then
                        Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.Accepted)

                        match body with
                        | Ok _ -> Assert.Fail("The client accepted a truncated response.")
                        | Error cause -> Assert.That(cause, Is.SameAs failure)

                        Assert.That(logged, Is.SameAs failure)
                    elif scenario = "escaped" then
                        Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.InternalServerError)
                        Assert.That(logged, Is.SameAs failure)

                        match body with
                        | Error _ -> Assert.Fail("The fallback response did not finish.")
                        | Ok text ->
                            Assert.That(text, Does.Contain "An unhandled exception occurred while handling the request.")
                            Assert.That(text, Does.Not.Contain failure.Message)
                    else
                        let failedBeforeQuery = scenario = "diff" || scenario = "organizationGet" || scenario = "repositories"

                        if not failedBeforeQuery then
                            Assert.That(reachedQuery, Is.True)

                        Assert.That(Result.isOk body, Is.True)
                        Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.InternalServerError)
                        Assert.That(text, Does.Contain $"HTTP 500 at {route}: ")
                        Assert.That(text, Does.Contain $"CorrelationId: {id}")
                        Assert.That(logged, Is.Null)

                        if scenario = "boundary" || scenario = "connect" then
                            Assert.That(text, Does.Contain "ArgumentException")
                        elif scenario = "diffResult" then
                            Assert.That(text, Does.Contain "Diff computation failed")
                        elif not failedBeforeQuery then
                            Assert.That(text, Does.Contain "InvalidOperationException")

                        Assert.That(text, Does.Not.Contain failure.Message)
#if DEBUG
                        Assert.That(completions.Count, Is.EqualTo 1)
                        let status, elapsed = completions.ToArray()[0]
                        Assert.That(status, Is.EqualTo 500)
                        Assert.That(elapsed, Is.GreaterThanOrEqualTo(handlerTime.Elapsed.TotalMilliseconds - 1.0))
#endif
                finally
                    ApplicationContext.loggerFactory <- previousLogger
            })
