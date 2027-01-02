namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Shared
open Grace.Shared.Parameters.Validation
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Validation
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Exercises the two handlers that check persisted state after the actor accepts a command.
[<NonParallelizable>]
type PersistenceFailureTests() =
    let ids = { GraceIds.Default with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = Guid.NewGuid() }

    /// Return the command outcome independently of the actor's next read.
    let reply rejected id =
        let result: GraceResult<string> =
            if rejected then
                Error(GraceError.Create "command refused" id)
            else
                Ok(GraceReturnValue.Create "accepted" id)

        box (Task.FromResult result)

    /// Capture the activity at the file write and include private values in the request and ambient scope.
    let checkResponse factory (handler: HttpHandler) parameters (route: string) (failure: string) (id: string) (status: int) =
        ActorTestHarness.withActorContext factory (fun () ->
            task {
                use output = new MemoryStream()
                use writer = new StreamWriter(output, UTF8Encoding(false))
                let scopes = LoggerExternalScopeProvider() :> IExternalScopeProvider
                use scope = scopes.Push("private-scope")
                let mutable logged = ActivityContext()

                /// FileLogger asks for scopes while writing the entry.
                let currentScopes () =
                    if not (isNull Activity.Current) then
                        logged <- Activity.Current.Context

                    scopes

                use logger =
                    { new ILoggerFactory with
                        member _.AddProvider _ = ()
                        member _.CreateLogger name = Program.FileLogger(name, LogLevel.Error, writer, currentScopes) :> ILogger
                        member _.Dispose() = ()
                    }

                use services =
                    ServiceCollection()
                        .AddGiraffe()
                        .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                        .AddSingleton<ILoggerFactory>(logger)
                        .BuildServiceProvider()

                let context = DefaultHttpContext()
                context.RequestServices <- services

                context.Items[nameof GraceIds] <-
                    { ids with
                        OwnerIdString = string ids.OwnerId
                        OrganizationIdString = string ids.OrganizationId
                        RepositoryIdString = string ids.RepositoryId
                    }

                context.Items[Constants.CorrelationId] <- id
                context.Request.Method <- "POST"
                context.Request.ContentType <- "application/json"
                context.Request.Path <- PathString("/private-path")
                context.Request.Headers["Authorization"] <- Microsoft.Extensions.Primitives.StringValues("Bearer private-credential")
                use request = new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
                use response = new MemoryStream()
                context.Request.Body <- request
                context.Response.Body <- response
                use activity = new Activity("persistence-test")
                activity.Start() |> ignore
                let previous = ApplicationContext.loggerFactory

                try
                    // Handler modules can retain their logger after the request writer closes.
                    ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
                    let! _ = handler earlyReturn context
                    let body = Encoding.UTF8.GetString(response.ToArray())
                    Assert.That(context.Response.StatusCode, Is.EqualTo status, body)
                    use json = JsonDocument.Parse body
                    Assert.That(json.RootElement.GetProperty("CorrelationId").GetString(), Is.EqualTo id)
                    writer.Flush()
                    let entry = Encoding.UTF8.GetString(output.ToArray())

                    if status = 500 then
                        Assert.That(entry.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), Has.Length.EqualTo 1)
                        Assert.That(entry, Does.Contain "[Error]")
                        Assert.That(entry, Does.Contain $"HTTP 500 at {route}: {failure}. CorrelationId: {id}")

                        Assert.That(entry, Does.Not.Contain "private-")
                        Assert.That(logged.TraceId, Is.EqualTo activity.TraceId)
                        Assert.That(logged.SpanId, Is.EqualTo activity.SpanId)
                    else
                        Assert.That(entry, Is.Empty)

                        if status = 400 then
                            Assert.That(body, Does.Contain "command refused")
                finally
                    ApplicationContext.loggerFactory <- previous
            }
            :> Task)

    /// A missing read after Record is a server failure. A rejected command must not read back.
    [<TestCase("missing", 500)>]
    [<TestCase("saved", 200)>]
    [<TestCase("rejected", 400)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecordValidationResult(outcome: string, status: int) =
        task {
            let id = $"record-{outcome}"

            let parameters =
                RecordValidationResultParameters(ValidationName = "private-name", ValidationVersion = "1", Status = "Pass", Summary = "private-summary")

            let mutable saved = None
            let calls = ResizeArray<string>()

            let factory =
                ActorTestHarness.grainFactory (fun kind _ ->
                    Assert.That(kind, Is.EqualTo typeof<IValidationResultActor>)

                    box (
                        ActorTestHarness.dispatchProxy<IValidationResultActor>(fun methodInfo arguments ->
                            calls.Add methodInfo.Name

                            match methodInfo.Name with
                            | "Handle" ->
                                let (ValidationResultCommand.Record dto) = unbox<ValidationResultCommand> arguments[0]
                                Assert.That(dto.Output.Summary, Is.EqualTo parameters.Summary)

                                if outcome = "saved" then
                                    saved <- Some dto

                                reply (outcome = "rejected") id
                            | "Get" -> box (Task.FromResult saved)
                            | name -> failwith $"Unexpected validation call {name}.")
                    ))

            do! checkResponse factory ValidationResult.Record parameters "/validation-result/record" "Saved validation result was missing" id status
            Assert.That(List.ofSeq calls, Is.EqualTo(if status = 400 then [ "Handle" ] else [ "Handle"; "Get" ]))
        }

    /// Start with an eligible attachment and vary only the state read after DeleteLogical.
    [<TestCase("missing", 500)>]
    [<TestCase("DeletedAt", 500)>]
    [<TestCase("PhysicalDeletionAt", 500)>]
    [<TestCase("WorkItemId", 500)>]
    [<TestCase("saved", 200)>]
    [<TestCase("rejected", 400)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeleteWorkItemAttachment(outcome: string, status: int) =
        task {
            let id = $"delete-{outcome}"
            let workItemId, artifactId = Guid.NewGuid(), Guid.NewGuid()
            let parameters = DeleteWorkItemAttachmentParameters(WorkItemId = string workItemId, ArtifactId = string artifactId, DeleteReason = "private-reason")
            let item = { Grace.Types.WorkItem.WorkItemDto.Default with WorkItemId = workItemId; ArtifactIds = [ artifactId ] }

            let artifact =
                { ArtifactMetadata.Default with
                    OwnerId = ids.OwnerId
                    OrganizationId = ids.OrganizationId
                    RepositoryId = ids.RepositoryId
                    ArtifactId = artifactId
                    WorkItemId = Some workItemId
                    ArtifactType = ArtifactType.AgentSummary
                }

            let mutable current = Some artifact
            let calls = ResizeArray<string>()

            let actor =
                ActorTestHarness.dispatchProxy<IArtifactActor>(fun methodInfo arguments ->
                    calls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult current)
                    | "GetEvents" -> box (Task.FromResult<IReadOnlyList<ArtifactEvent>> [||])
                    | "Handle" ->
                        let command = unbox<ArtifactCommand> arguments[0]
                        Assert.That(command.Command, Is.EqualTo "DeleteLogical")
                        Assert.That(command.DeleteReason, Is.EqualTo parameters.DeleteReason)

                        let deleted =
                            { artifact with
                                DeletedAt = Some(Instant.FromUnixTimeTicks command.DeletedAtUnixTimeTicks)
                                PhysicalDeletionAt = Some(Instant.FromUnixTimeTicks command.PhysicalDeletionAtUnixTimeTicks)
                                DeletionGeneration = command.DeletionGeneration
                                DeleteReason = command.DeleteReason
                            }

                        current <-
                            match outcome with
                            | "missing" -> None
                            | "DeletedAt" -> Some { deleted with DeletedAt = None }
                            | "PhysicalDeletionAt" -> Some { deleted with PhysicalDeletionAt = None }
                            | "WorkItemId" -> Some { deleted with WorkItemId = None }
                            | "rejected" -> Some artifact
                            | _ -> Some deleted

                        reply (outcome = "rejected") id
                    | name -> failwith $"Unexpected artifact call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IArtifactActor> && key = box artifactId then
                        box actor
                    elif kind = typeof<IWorkItemActor> && key = box workItemId then
                        box (
                            ActorTestHarness.dispatchProxy<IWorkItemActor>(fun methodInfo _ ->
                                match methodInfo.Name with
                                | "Exists" -> box (Task.FromResult true)
                                | "Get" -> box (Task.FromResult item)
                                | name -> failwith $"Unexpected WorkItem call {name}.")
                        )
                    elif kind = typeof<IRepositoryActor> && key = box ids.RepositoryId then
                        box (
                            ActorTestHarness.dispatchProxy<IRepositoryActor>(fun methodInfo _ ->
                                Assert.That(methodInfo.Name, Is.EqualTo "Get")
                                box (Task.FromResult Grace.Types.Repository.RepositoryDto.Default))
                        )
                    else
                        failwith $"Unexpected grain {kind.Name}/{key}.")

            do! checkResponse factory WorkItem.DeleteAttachment parameters "/work/attachments/delete" "Attachment deletion state was not persisted" id status
            let beforeRead = [ "Get"; "GetEvents"; "Handle" ]
            Assert.That(List.ofSeq calls, Is.EqualTo(if status = 400 then beforeRead else beforeRead @ [ "Get" ]))
        }
