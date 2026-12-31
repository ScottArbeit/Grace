namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Branch
open Grace.Shared.Constants
open Grace.Server
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Claims
open System.Text
open System.Threading.Tasks

/// Runs the SetPromotionMode handler over a fake Branch actor that records each command it gets (Issue #1705). The
/// permission and visibility guards that Startup puts in front of this handler don't run here.
[<NonParallelizable>]
type BranchPromotionModeRouteTests() =

    let repositoryId = Guid.Parse("17050000-0000-4000-8000-000000000001")
    let branchId = Guid.Parse("17050000-0000-4000-8000-000000000002")
    let correlationId = "set-promotion-mode"

    /// A signed-in request with this JSON body and the IDs ValidateIds would have resolved.
    let createContext (services: IServiceProvider) (body: string) =
        let context = DefaultHttpContext()
        context.RequestServices <- services

        context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim(PrincipalMapper.GraceUserIdClaim, "promotion-mode-test") ], "test"))

        context.Request.Method <- "POST"
        context.Request.Path <- PathString "/branch/setPromotionMode"
        context.Request.ContentType <- "application/json"
        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
        context.Response.Body <- new MemoryStream()
        context.Items[Constants.CorrelationId] <- correlationId

        context.Items[nameof GraceIds] <-
            { GraceIds.Default with
                RepositoryId = repositoryId
                RepositoryIdString = string repositoryId
                BranchId = branchId
                BranchIdString = string branchId
                HasRepository = true
                HasBranch = true
            }

        context

    /// Sends one body to the handler. Returns the status, the response body and the commands the Branch actor got.
    let send (body: string) =
        task {
            let commands = List<BranchCommand>()

            let branchActor =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor>(fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Handle" ->
                        commands.Add(unbox<BranchCommand> arguments[0])
                        let result: GraceResult<string> = Ok(GraceReturnValue.Create "Branch command succeeded." correlationId)
                        box (Task.FromResult result)
                    | name -> failwith $"Unexpected Branch call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if
                        grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor>
                        && unbox<Guid> key = branchId
                    then
                        box branchActor
                    else
                        failwith $"Unexpected grain {grainInterface.Name}/{key}.")

            use services =
                ServiceCollection()
                    .AddLogging()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            let context = createContext services body
            // ASP.NET Core gives every request a current activity, and Grace's answers tag it.
            use _ = (new Activity("set-promotion-mode")).Start()
            let previousLoggerFactory = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! _ = Branch.SetPromotionMode (fun context -> Task.FromResult(Some context)) context
                            ()
                        }
                        :> Task)
            finally
                ApplicationContext.loggerFactory <- previousLoggerFactory

            context.Response.Body.Position <- 0L
            use reader = new StreamReader(context.Response.Body)
            let! responseBody = reader.ReadToEndAsync()
            return context.Response.StatusCode, responseBody, List.ofSeq commands
        }

    /// Verifies a mode Grace doesn't recognize gets 400 naming the allowed modes, and no command reaches the Branch.
    [<TestCase("""{"PromotionMode":"Group"}""")>]
    [<TestCase("""{"PromotionMode":""}""")>]
    [<TestCase("""{"PromotionMode":" "}""")>]
    [<TestCase("""{"PromotionMode":null}""")>]
    [<TestCase("""{}""")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUnrecognizedModeIsRefusedBeforeTheBranchIsAsked(body: string) =
        task {
            let! status, responseBody, commands = send body
            Assert.That(commands, Is.Empty, "No command reaches the Branch.")
            Assert.That(status, Is.EqualTo 400, responseBody)
            let error = Utilities.deserialize<GraceError> responseBody
            Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.InvalidPromotionMode))
        }

    /// Verifies each mode name, in any letter case, still sends the Branch one command with that mode.
    [<TestCase("IndividualOnly", "IndividualOnly")>]
    [<TestCase("individualonly", "IndividualOnly")>]
    [<TestCase("GroupOnly", "GroupOnly")>]
    [<TestCase("GROUPONLY", "GroupOnly")>]
    [<TestCase("Hybrid", "Hybrid")>]
    [<TestCase("hYBRID", "Hybrid")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AModeNameInAnyLetterCaseSetsThatMode(requested: string, expected: string) =
        task {
            let expectedMode =
                match expected with
                | "IndividualOnly" -> BranchPromotionMode.IndividualOnly
                | "GroupOnly" -> BranchPromotionMode.GroupOnly
                | _ -> BranchPromotionMode.Hybrid

            let! status, responseBody, commands = send $"""{{"PromotionMode":"{requested}"}}"""
            Assert.That(status, Is.EqualTo 200, responseBody)
            let returnValue = Utilities.deserialize<GraceReturnValue<string>> responseBody
            Assert.That(returnValue.ReturnValue, Is.EqualTo "Branch command succeeded.")

            Assert.That((commands = [ BranchCommand.SetPromotionMode expectedMode ]), Is.True, $"Commands: {commands}")
        }

/// Checks the mode using only Branch state and the saved Reference classification.
type BranchPromotionModeTests() =
    /// Mode changes affect new References immediately. An exact retry keeps the result saved under the previous mode.
    [<Test>]
    member _.PromotionSetRequirementFollowsBranchModeChanges() =
        let changeMode mode branch =
            BranchDto.UpdateDto ({ Event = PromotionModeSet mode; Metadata = EventMetadata.New "mode-change" GraceSystemUser }: BranchEvent) branch

        let initial = BranchDto.Default
        let grouped = initial |> changeMode BranchPromotionMode.GroupOnly
        let hybrid = grouped |> changeMode BranchPromotionMode.Hybrid
        let individual = grouped |> changeMode BranchPromotionMode.IndividualOnly

        Assert.That(requiresPromotionSet initial.PromotionMode (Some NewReference), Is.False)
        Assert.That(requiresPromotionSet grouped.PromotionMode (Some NewReference), Is.True)
        Assert.That(requiresPromotionSet grouped.PromotionMode (Some MatchingRetry), Is.False)
        Assert.That(requiresPromotionSet grouped.PromotionMode (Some ConflictingReference), Is.True)
        Assert.That(requiresPromotionSet hybrid.PromotionMode (Some NewReference), Is.False)
        Assert.That(requiresPromotionSet individual.PromotionMode (Some NewReference), Is.False)
