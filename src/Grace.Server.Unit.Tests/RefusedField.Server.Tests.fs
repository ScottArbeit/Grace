namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Artifact
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading.Tasks

/// Sends requests with one wrong input to the real Artifact and WorkItem handlers and checks that the 400 names that input
/// (Issue #1769). Every grain and Cosmos DB answer is made up. The recorded grain calls show that a refusal only reads.
[<NonParallelizable>]
type RefusedFieldTests() =

    let ownerId = Guid.Parse("17690000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("17690000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("17690000-0000-4000-8000-000000000003")
    let workItemId = Guid.Parse("17690000-0000-4000-8000-000000000004")
    let otherWorkItemId = Guid.Parse("17690000-0000-4000-8000-000000000005")
    let artifactId = Guid.Parse("17690000-0000-4000-8000-000000000006")

    /// The only WorkItemNumber in the made-up Repository.
    let usedNumber = 7L

    /// Runs one handler against a Repository that holds WorkItem 7 and, when given, one Artifact. Returns the answer and the
    /// name of every grain call the handler made.
    let send (artifact: ArtifactMetadata option) (handler: HttpHandler) (prepare: HttpContext -> unit) =
        task {
            let calls = List<string>()

            /// Records each call to one kind of grain, then answers it. A call without an answer here fails.
            let recorded grainName (answer: string -> obj array -> obj option) (methodInfo: Reflection.MethodInfo) arguments =
                calls.Add $"{grainName}.{methodInfo.Name}"

                match answer methodInfo.Name arguments with
                | Some result -> result
                | None -> failwith $"Unexpected {grainName} call {methodInfo.Name}."

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IWorkItemNumberActor> then
                        recorded kind.Name (fun name arguments ->
                            match name with
                            | "GetWorkItemId" ->
                                let found = if unbox<int64> arguments[0] = usedNumber then Some workItemId else None
                                Some(box (Task.FromResult found))
                            | _ -> None)
                        |> ActorTestHarness.dispatchProxy<IWorkItemNumberActor>
                        |> box
                    elif kind = typeof<IArtifactActor>
                         && key = box artifactId then
                        recorded kind.Name (fun name _ -> if name = "Get" then Some(box (Task.FromResult artifact)) else None)
                        |> ActorTestHarness.dispatchProxy<IArtifactActor>
                        |> box
                    else
                        calls.Add $"{kind.Name}/{key}"
                        failwith $"Unexpected grain {kind.Name}/{key}.")

            let mutable answer = Unchecked.defaultof<WrittenAnswer>
            let previousLoggerFactory = ApplicationContext.loggerFactory
            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                            // No stored WorkItem has the number either.
                            Grace.Actors.Context.setCosmosContainer (RecordingCosmosContainer(fun _ -> [ Ok [||] ]))

                            let context = EntityNotFoundAnswers.createContext []

                            context.Items[ nameof GraceIds ] <-
                                { GraceIds.Default with
                                    OwnerId = ownerId
                                    OwnerIdString = string ownerId
                                    OrganizationId = organizationId
                                    OrganizationIdString = string organizationId
                                    RepositoryId = repositoryId
                                    RepositoryIdString = string repositoryId
                                }

                            prepare context
                            let! written = EntityNotFoundAnswers.run handler context
                            answer <- written
                        }
                        :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                ApplicationContext.loggerFactory <- previousLoggerFactory

            return answer, List.ofSeq calls
        }

    /// Puts parameters in the request body.
    let withBody (parameters: obj) (context: HttpContext) = context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))

    /// Checks that a request was refused with this message after exactly these grain calls.
    let refusedWith (message: string) (calls: string list) (answer: WrittenAnswer, actualCalls: string list) =
        Assert.That(answer.Status, Is.EqualTo 400, answer.Body)
        Assert.That(EntityNotFoundAnswers.messageOf answer.Body, Is.EqualTo message)
        Assert.That(actualCalls, Is.EqualTo calls)

    /// Sends one link request for the made-up Artifact.
    let link artifact workItemIdentifier =
        send artifact WorkItem.LinkArtifact (withBody (LinkArtifactParameters(WorkItemId = workItemIdentifier, ArtifactId = string artifactId)))

    let storedArtifact =
        { ArtifactMetadata.Default with ArtifactId = artifactId; OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }

    /// Artifact create names the WorkItem ID or the Artifact ID, whichever is wrong, and reaches no grain.
    [<TestCase("123", "", "The work item ID is invalid.")>]
    [<TestCase("00000000-0000-0000-0000-000000000000", "", "The work item ID is invalid.")>]
    [<TestCase("", "123", "The artifact ID is invalid.")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ArtifactCreateNamesTheWrongId(workItemId: string, artifactId: string, message: string) =
        task {
            let parameters =
                CreateArtifactParameters(WorkItemId = workItemId, ArtifactId = artifactId, ArtifactType = "Prompt", MimeType = "text/plain", Size = 1L)

            let! refused = send None Artifact.Create (withBody parameters)
            refusedWith message [] refused
        }

    /// The Artifact download handler names the scope ID that is malformed, empty or missing, and never looks up the Artifact.
    [<TestCase("ownerId", "The owner ID is invalid.")>]
    [<TestCase("organizationId", "The organization ID is invalid.")>]
    [<TestCase("repositoryId", "The repository ID is invalid.")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ArtifactDownloadNamesTheWrongScopeId(wrongField: string, message: string) =
        task {
            for wrongValue in
                [
                    Some "123"
                    Some(string Guid.Empty)
                    None
                ] do
                let query =
                    [
                        "ownerId", ownerId
                        "organizationId", organizationId
                        "repositoryId", repositoryId
                    ]
                    |> List.choose (fun (field, id) ->
                        (if field = wrongField then wrongValue else Some(string id))
                        |> Option.map (fun value -> $"{field}={value}"))
                    |> String.concat "&"

                let! refused =
                    send (Some storedArtifact) (Artifact.GetDownloadUri artifactId) (fun context -> context.Request.QueryString <- QueryString $"?{query}")

                refusedWith message [] refused
        }

    /// Linking names the WorkItem when the WorkItem is wrong. An unused number gets one answer whether or not the Artifact can
    /// be linked, because the Artifact is never looked up.
    [<TestCase("8", "The specified work item does not exist.")>]
    [<TestCase("0", "The work item number is invalid. Use a positive integer.")>]
    [<TestCase("not-an-id", "The work item ID is invalid.")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ArtifactLinkNamesTheWrongWorkItem(workItemIdentifier: string, message: string) =
        task {
            let expectedCalls =
                if workItemIdentifier = "8" then
                    [ "IWorkItemNumberActor.GetWorkItemId" ]
                else
                    []

            for artifact in
                [
                    Some storedArtifact
                    Some { storedArtifact with WorkItemId = Some otherWorkItemId }
                    None
                ] do
                let! refused = link artifact workItemIdentifier
                refusedWith message expectedCalls refused
        }

    /// Linking to a real WorkItem answers an unknown Artifact, one that belongs to another WorkItem and one in another
    /// Repository alike, so the answer doesn't show that a hidden Artifact exists.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ArtifactLinkAnswersAHiddenArtifactAsUnknown() =
        task {
            for artifact in
                [
                    None
                    Some { storedArtifact with WorkItemId = Some otherWorkItemId }
                    Some { storedArtifact with RepositoryId = Guid.NewGuid() }
                ] do
                let! (answer, calls) = link artifact (string usedNumber)

                refusedWith
                    "The artifact ID is invalid."
                    [
                        "IWorkItemNumberActor.GetWorkItemId"
                        "IArtifactActor.Get"
                    ]
                    (answer, calls)

                Assert.That(answer.Body, Does.Not.Contain(string otherWorkItemId))
        }
