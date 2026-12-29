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
