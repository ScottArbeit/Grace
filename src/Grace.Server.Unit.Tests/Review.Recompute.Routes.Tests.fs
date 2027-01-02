namespace Grace.Server.Tests

open Grace.Server
open Grace.Types.Common
open Grace.Types.PromotionSet
open Grace.Types.Visibility
open NUnit.Framework
open System
open System.Threading.Tasks
open Giraffe
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open System.Diagnostics
open System.IO
open System.Text
open Grace.Actors.Interfaces

/// Exercises both Review handlers with synthetic PromotionSet replies and no queue or storage actors.
[<NonParallelizable>]
type ReviewRecomputeRouteTests() =
    /// Checks the HTTP error and the exact calls made before the handler refused the request.
    [<TestCase("retry", "busy", 409)>]
    [<TestCase("gate-rerun", "busy", 409)>]
    [<TestCase("retry", "invalid", 400)>]
    [<TestCase("gate-rerun", "invalid", 400)>]
    [<TestCase("retry", "missing", 400)>]
    [<TestCase("gate-rerun", "missing", 400)>]
    [<TestCase("retry", "hidden", 400)>]
    [<TestCase("gate-rerun", "hidden", 400)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.Refusal(route: string, scenario: string, expectedStatus: int) =
        task {
            let id = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let correlationId = "review-recompute"
            let path = $"/review/candidate/{route}"

            let handler, command, reason =
                if route = "retry" then
                    Review.RetryCandidate, "RetryCandidate", "candidate retry"
                else
                    Review.RerunCandidateGate, "RerunCandidateGate", "candidate gate rerun (build)"

            let promotionSet =
                { PromotionSetDto.Default with
                    PromotionSetId = id
                    RepositoryId = repositoryId
                    Ownership = ResourceOwnership.ContributorOwned
                    CreatorUserId = Some(UserId "synthetic-creator")
                    Visibility =
                        if scenario = "hidden" then
                            ResourceVisibility.Private
                        else
                            ResourceVisibility.Public
                }

            let message =
                if scenario = "busy" then
                    Grace.Actors.PromotionSet.OperationInProgress
                else
                    "Invalid request"

            let calls = ResizeArray<string>()

            let actor =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IPromotionSetActor>(fun methodInfo arguments ->
                    calls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult(scenario <> "missing"))
                    | "Get" -> box (Task.FromResult promotionSet)
                    | "Recompute" ->
                        let error = (GraceError.Create message correlationId).enhance("Reason", Option.get (unbox<string option> arguments[0]))
                        box (Task.FromResult<GraceResult<string>>(Error error))
                    | name -> failwith $"Unexpected call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grain key ->
                    if
                        grain = typeof<Grace.Actors.Interfaces.IPromotionSetActor>
                        && unbox<Guid> key = id
                    then
                        box actor
                    else
                        calls.Add grain.Name
                        failwith $"Unexpected actor {grain.Name}.")

            use services =
                ServiceCollection()
                    .AddLogging()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(GracePermissionEvaluator((fun _ -> Task.FromResult []), (fun _ -> Task.FromResult [])))
                    .BuildServiceProvider()

            let context = DefaultHttpContext(RequestServices = services)
            context.Request.Method <- "POST"
            context.Request.Path <- PathString path
            context.Request.ContentType <- "application/json"
            let body = $$"""{"CandidateId":"{{id}}","Gate":"build"}"""
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
            context.Response.Body <- new MemoryStream()
            context.Items[Constants.CorrelationId] <- correlationId

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with RepositoryId = repositoryId; RepositoryIdString = string repositoryId; HasRepository = true }

            use _activity = (new Activity(command)).Start()
            let previous = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do! ActorTestHarness.withActorContext factory (fun () -> handler (fun ctx -> Task.FromResult(Some ctx)) context :> Task)
            finally
                ApplicationContext.loggerFactory <- previous

            context.Response.Body.Position <- 0L
            use reader = new StreamReader(context.Response.Body)
            let! response = reader.ReadToEndAsync()
            let error = Utilities.deserialize<GraceError> response

            let expectedCalls =
                match scenario with
                | "missing" -> [ "Exists" ]
                | "hidden" -> [ "Exists"; "Get" ]
                | _ -> [ "Exists"; "Get"; "Recompute" ]

            Assert.That(calls, Is.EqualTo expectedCalls, response)
            Assert.That(error.CorrelationId, Is.EqualTo correlationId)
            Assert.That(string error.Properties["Path"], Is.EqualTo path)
            Assert.That(string error.Properties["Command"], Is.EqualTo command)
            Assert.That(string error.Properties["RepositoryId"], Is.EqualTo(string repositoryId))
            Assert.That(string error.Properties["parameter:CandidateId"], Is.EqualTo(string id))

            if scenario = "hidden" || scenario = "missing" then
                Assert.That(error.Error, Is.EqualTo $"Candidate '{id}' was not found in repository scope.")
            else
                Assert.That(error.Error, Is.EqualTo message)
                Assert.That(string error.Properties["Reason"], Is.EqualTo reason)

            Assert.That(context.Response.StatusCode, Is.EqualTo expectedStatus, response)
        }

/// Exercise the public handlers without a server. The only actors that can answer are read-only doubles.
[<NonParallelizable>]
type PromotionSetScopeRouteTests() =
    /// Refusals must end at the lookup. Only the two successful reads may inspect review state.
    [<TestCase("/review/candidate/get")>]
    [<TestCase("/review/candidate/retry")>]
    [<TestCase("/review/notes")>]
    [<TestCase("/queue/enqueue")>]
    [<TestCase("/work/link/promotion-set")>]
    [<TestCase("/work/add-summary")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CheckScope(path: string) =
        task {
            let id, repositoryId, branchId, workItemId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let candidate = $"Candidate '{id}' was not found in repository scope."
            let missing = "PromotionSet does not exist."

            let handler, message =
                match path with
                | "/review/candidate/get" -> Review.GetCandidate, candidate
                | "/review/candidate/retry" -> Review.RetryCandidate, candidate
                | "/review/notes" -> Review.GetNotes, missing
                | "/queue/enqueue" -> Queue.Enqueue, "The specified promotion set does not exist."
                | "/work/link/promotion-set" -> WorkItem.LinkPromotionSet, missing
                | "/work/add-summary" -> WorkItem.AddSummary, missing
                | _ -> invalidArg (nameof path) path

            let visible =
                { PromotionSetDto.Default with
                    PromotionSetId = id
                    OwnerId = Guid.NewGuid()
                    OrganizationId = Guid.NewGuid()
                    RepositoryId = repositoryId
                    TargetBranchId = branchId
                    Visibility = ResourceVisibility.Public
                    Ownership = ResourceOwnership.ContributorOwned
                    CreatorUserId = Some(UserId "another-contributor")
                }

            let calls = ResizeArray<string>()
            let mutable current = PromotionSetDto.Default

            /// Record before failing so the handler cannot hide a write attempt by catching the exception.
            let unexpected name =
                calls.Add name
                failwith $"Unexpected actor call {name}."

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IPromotionSetActor> && key = box id then
                        box (
                            ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo _ ->
                                match methodInfo.Name with
                                | "Exists" ->
                                    calls.Add "Exists"
                                    box (Task.FromResult(current.PromotionSetId <> Guid.Empty))
                                | "Get" ->
                                    calls.Add "Get"
                                    box (Task.FromResult current)
                                | name -> unexpected name)
                        )
                    elif kind = typeof<IWorkItemActor> && key = box workItemId then
                        box (
                            ActorTestHarness.dispatchProxy<IWorkItemActor>(fun methodInfo _ ->
                                match methodInfo.Name with
                                | "Exists" ->
                                    calls.Add "WorkItem.Exists"
                                    box (Task.FromResult true)
                                | name -> unexpected name)
                        )
                    elif kind = typeof<IPromotionQueueActor> && key = box branchId then
                        box (
                            ActorTestHarness.dispatchProxy<IPromotionQueueActor>(fun methodInfo _ ->
                                match methodInfo.Name with
                                | "Exists" ->
                                    calls.Add "Queue.Exists"
                                    box (Task.FromResult false)
                                | name -> unexpected name)
                        )
                    elif kind = typeof<IReviewActor> && key = box id then
                        box (
                            ActorTestHarness.dispatchProxy<IReviewActor>(fun methodInfo _ ->
                                match methodInfo.Name with
                                | "GetNotes" ->
                                    calls.Add "GetNotes"
                                    box (Task.FromResult<Grace.Types.Review.ReviewNotes option> Option.None)
                                | "GetCheckpoints" ->
                                    calls.Add "GetCheckpoints"
                                    box (Task.FromResult<System.Collections.Generic.IReadOnlyList<Grace.Types.Review.ReviewCheckpoint>> Array.empty)
                                | name -> unexpected name)
                        )
                    else
                        unexpected kind.Name)

            /// Hold the request and caller constant and vary only the saved PromotionSet.
            let send dto =
                task {
                    calls.Clear()
                    current <- dto
                    let context = EntityNotFoundAnswers.createContext []
                    context.Request.Path <- PathString path
                    context.Request.Method <- "POST"
                    context.Request.ContentType <- "application/json"

                    let body =
                        $$"""{"CandidateId":"{{id}}","PromotionSetId":"{{id}}","TargetBranchId":"{{branchId}}","WorkItemId":"{{workItemId}}","SummaryContent":"summary","SummaryMimeType":"text/plain"}"""

                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)

                    context.Items[nameof GraceIds] <-
                        { GraceIds.Default with
                            OwnerId = visible.OwnerId
                            OwnerIdString = string visible.OwnerId
                            OrganizationId = visible.OrganizationId
                            OrganizationIdString = string visible.OrganizationId
                            RepositoryId = repositoryId
                            RepositoryIdString = string repositoryId
                            HasRepository = true
                        }

                    return! EntityNotFoundAnswers.run handler context
                }

            /// Compare the complete error apart from the clock reading.
            let refuse dto =
                task {
                    let! answer = send dto

                    let expected =
                        if path.StartsWith("/review/", StringComparison.Ordinal) then
                            if dto.PromotionSetId = Guid.Empty then [ "Exists" ] else [ "Exists"; "Get" ]
                        elif path.StartsWith("/work/", StringComparison.Ordinal) then
                            [ "WorkItem.Exists"; "Get" ]
                        else
                            [ "Get" ]

                    Assert.That(calls, Is.EqualTo expected, path)
                    Assert.That(answer.Status, Is.EqualTo 400, answer.Body)
                    let error = Utilities.deserialize<GraceError> answer.Body
                    Assert.That(error.Error, Is.EqualTo message)
                    return Utilities.serialize { error with EventTime = EntityNotFoundAnswers.pinnedTime }
                }

            let previous = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! hidden = refuse { visible with Visibility = ResourceVisibility.Private }
                            let! elsewhere = refuse { visible with RepositoryId = Guid.NewGuid() }
                            Assert.That(elsewhere, Is.EqualTo hidden)

                            // AddSummary already has a separate missing-ID test with stored document counters.
                            if path <> "/work/add-summary" then
                                let! absent = refuse PromotionSetDto.Default
                                Assert.That(elsewhere, Is.EqualTo absent)

                            if path = "/review/candidate/get" || path = "/review/notes" then
                                let! result = send visible
                                Assert.That(result.Status, Is.EqualTo 200, result.Body)
                                Assert.That(calls, Does.Contain "GetNotes")
                                Assert.That(result.Body, Does.Contain(string id))
                        })
            finally
                ApplicationContext.loggerFactory <- previous
        }
