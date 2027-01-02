namespace Grace.Server.Unit.Tests

open Giraffe
open Giraffe.EndpointRouting
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Parameters.Validation
open Grace.Types
open Grace.Types.Authorization
open Grace.Types.Automation
open Grace.Types.Common
open Grace.Types.Validation
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.IO
open System.Net.Http
open System.Reflection
open System.Security.Claims
open System.Text
open System.Threading.Tasks

/// Return the handler's response to HttpClient. ConnectCallback already consumed the SDK request.
type private ValidationSetReply(bytes: byte array) =
    inherit MemoryStream(bytes)
    override _.Write(_, _, _) = ()
    override _.WriteAsync(_, _) = ValueTask.CompletedTask

/// Return the selected recorder or real actor only for the test's ValidationSet ID.
type ValidationSetGrainFactory() =
    inherit DispatchProxy()
    member val Id = Guid.Empty with get, set
    member val Actor: obj = null with get, set

    override this.Invoke(methodInfo, arguments) =
        if
            methodInfo.Name = "GetGrain"
            && methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IValidationSetActor>
            && arguments[0] = box this.Id
        then
            this.Actor
        else
            failwith $"Unexpected grain request {methodInfo.Name}."

/// Exercise the public SDK and registered handlers in the isolated ValidationSet child process.
module ValidationSetPositive =
    let private callerId = "validation-set-test"

    /// One isolated SDK connection with a selected actor and either a single operation or a fabricated role assignment.
    type RouteSession(factory: ValidationSetGrainFactory) =
        member val Grant: Operation option = None with get, set
        member val Evaluator: IGracePermissionEvaluator option = None with get, set
        member val Checks = ResizeArray<Operation>()
        member val Statuses = ResizeArray<int>()

        /// Point subsequent calls at this activation of the same ValidationSet.
        member _.UseActor(actor: IValidationSetActor) = factory.Actor <- box actor

        /// Let the production evaluator derive permissions and visibility from one in-memory assignment.
        member this.UseRepositoryRole(snapshot: ValidationSetDto, role: string) =
            let assignment: RoleAssignment =
                {
                    Principal = { PrincipalType = PrincipalType.User; PrincipalId = callerId }
                    Scope = Scope.Repository(snapshot.OwnerId, snapshot.OrganizationId, snapshot.RepositoryId)
                    RoleId = role
                    Source = "test"
                    SourceDetail = None
                    CreatedAt = snapshot.CreatedAt
                }

            /// No parent scope contributes grants and no assignment lookup leaves this process.
            let load (scope, _) = Task.FromResult(if scope = assignment.Scope then [ assignment ] else [])
            this.Evaluator <- Some(GracePermissionEvaluator(load, fun _ -> failwith "Unexpected path lookup.") :> IGracePermissionEvaluator)

    /// Run one scenario through the registered routes without opening a socket or contacting a publisher.
    let withRoutes (snapshot: ValidationSetDto) (exercise: RouteSession -> Task<unit>) =
        task {
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance
            let owner, organization, repository = snapshot.OwnerId, snapshot.OrganizationId, snapshot.RepositoryId
            let factory = DispatchProxy.Create<IGrainFactory, ValidationSetGrainFactory>()
            let proxy = factory :?> ValidationSetGrainFactory
            proxy.Id <- snapshot.ValidationSetId
            let session = RouteSession(proxy)
            Grace.Actors.Context.setOrleansClient factory

            let evaluator =
                { new IGracePermissionEvaluator with
                    member _.CheckForRouteAsync(principals, claims, operation, resource) =
                        Assert.That(resource, Is.EqualTo(Resource.Repository(owner, organization, repository)))
                        session.Checks.Add operation

                        match session.Evaluator with
                        | Some real -> real.CheckForRouteAsync(principals, claims, operation, resource)
                        | None ->
                            let answer =
                                if session.Grant = Some operation then
                                    Allowed "synthetic grant"
                                else
                                    Denied "other permission"

                            Task.FromResult(Decided answer, EntityVisibility.Visible)

                    member _.CheckAsync(_, _, _, _) = failwith "Unexpected permission lookup."
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected visibility lookup."
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected assignment lookup."
                }

            use services =
                ServiceCollection()
                    .AddLogging()
                    .AddRouting()
                    .AddSingleton<Diagnostics.DiagnosticListener>(new Diagnostics.DiagnosticListener "validation-set-positive")
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            let startup = Application.Startup(ConfigurationBuilder().Build())
            let app = ApplicationBuilder(services)

            app.UseRouting().UseEndpoints(fun routes -> routes.MapGiraffeEndpoints(startup.Endpoints))
            |> ignore

            let invoke = app.Build()

            /// Supply the resolved request scope and principal normally populated before the route guard.
            let connect (connection: SocketsHttpConnectionContext) cancellation =
                task {
                    let request = connection.InitialRequestMessage
                    let! bytes = request.Content.ReadAsByteArrayAsync(cancellation)
                    let correlation = request.Headers.GetValues("X-Correlation-Id") |> Seq.exactlyOne
                    let context = DefaultHttpContext()
                    context.RequestServices <- services
                    context.Request.Method <- request.Method.Method
                    context.Request.Path <- PathString request.RequestUri.AbsolutePath
                    context.Request.ContentType <- "application/json"
                    context.Request.Body <- new MemoryStream(bytes)
                    use output = new MemoryStream()
                    context.Response.Body <- output
                    context.Items[Constants.CorrelationId] <- correlation

                    context.Items[nameof GraceIds] <-
                        { GraceIds.Default with
                            OwnerId = owner
                            OwnerIdString = string owner
                            HasOwner = true
                            OrganizationId = organization
                            OrganizationIdString = string organization
                            HasOrganization = true
                            RepositoryId = repository
                            RepositoryIdString = string repository
                            HasRepository = true
                            CorrelationId = correlation
                        }

                    context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim(PrincipalMapper.GraceUserIdClaim, callerId) ], "test"))
                    // The web host normally starts the activity tagged by Services.returnResult.
                    use activity = new Diagnostics.Activity("validation-set-request")
                    activity.Start() |> ignore
                    do! invoke.Invoke context
                    session.Statuses.Add context.Response.StatusCode
                    let body = Encoding.UTF8.GetString(output.ToArray())

                    let response =
                        $"HTTP/1.1 {context.Response.StatusCode} Reply\r\nContent-Type: application/json\r\nContent-Length: {output.Length}\r\nConnection: close\r\n\r\n{body}"

                    return new ValidationSetReply(Encoding.UTF8.GetBytes response) :> Stream
                }
                |> ValueTask<Stream>

            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, "http://127.0.0.1:32123")
            use handler = Utilities.socketsHttpHandler
            handler.UseProxy <- false
            handler.ConnectCallback <- Func<_, _, _>(connect)

            Grace.Actors.Context.setPubSubSettings GracePubSubSettings.Empty
            do! exercise session
        }

    /// Keep the Repository visible while granting one operation at a time or refusing all operations.
    let run denyAll =
        let owner, organization, repository, id, branch = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let snapshot =
            { ValidationSetDto.Default with
                OwnerId = owner
                OrganizationId = organization
                RepositoryId = repository
                ValidationSetId = id
                TargetBranchId = Guid.NewGuid()
            }

        /// Record calls without executing any actor commands.
        let exercise (session: RouteSession) =
            task {
                session.Grant <- if denyAll then None else Some RepositoryRead
                let checks = session.Checks
                let statuses = session.Statuses
                let reads = ResizeArray<string>()
                let commands = ResizeArray<ValidationSetCommand * string>()
                let created: ValidationSetEvent = { Event = ValidationSetEventType.Created snapshot; Metadata = EventMetadata.New "saved" "test" }
                let history = ResizeArray<ValidationSetEvent>([ created ])

                let recorder =
                    { new IValidationSetActor with
                        member _.Get correlation =
                            Assert.That(RequestContext.Get(nameof RepositoryId), Is.EqualTo repository)
                            reads.Add correlation
                            Task.FromResult(Some snapshot)

                        member _.Handle command metadata =
                            Assert.That(RequestContext.Get(nameof RepositoryId), Is.EqualTo repository)
                            commands.Add((command, metadata.CorrelationId))
                            // Record what reached the actor boundary without applying a command or writing storage.
                            let recorded =
                                match command with
                                | ValidationSetCommand.Update dto -> ValidationSetEventType.Updated dto
                                | ValidationSetCommand.DeleteLogical(force, reason) -> ValidationSetEventType.LogicalDeleted(force, reason)
                                | ValidationSetCommand.Create _ -> failwith "Unexpected Create."

                            let entry: ValidationSetEvent = { Event = recorded; Metadata = metadata }
                            history.Add entry
                            Task.FromResult(Ok(GraceReturnValue.Create "recorded" metadata.CorrelationId))

                        member _.GetEvents _ = failwith "Unexpected event read."
                        member _.Exists _ = failwith "Unexpected existence read."
                        member _.IsDeleted _ = failwith "Unexpected deletion read."
                    }

                session.UseActor recorder

                /// Check the actual response, not just an SDK error that could also come from a failed transport.
                let assertForbidden (route: string) (operations: Operation array) =
                    Assert.That(statuses.ToArray(), Is.EqualTo [| StatusCodes.Status403Forbidden |], route)
                    Assert.That(checks.ToArray(), Is.EquivalentTo operations, route)
                    Assert.That(reads, Is.Empty, route)
                    Assert.That(commands, Is.Empty, route)
                    Assert.That(history.ToArray(), Is.EqualTo [| created |], route)

                let! result =
                    Grace.SDK.ValidationSet.Get(
                        GetValidationSetParameters(RepositoryId = string repository, ValidationSetId = string id, CorrelationId = "read")
                    )

                if denyAll then
                    assertForbidden "get" [| RepositoryRead |]
                    Assert.That(Result.isError result, Is.True)
                else
                    match result with
                    | Error error -> Assert.Fail error.Error
                    | Ok response ->
                        Assert.That(response.ReturnValue.ValidationSetId, Is.EqualTo id)
                        Assert.That(response.ReturnValue.RepositoryId, Is.EqualTo repository)
                        Assert.That(response.CorrelationId, Is.EqualTo "read")

                    Assert.That(checks.ToArray(), Is.EqualTo [| RepositoryRead |])
                    Assert.That(reads.ToArray(), Is.EqualTo [| "read" |])
                    Assert.That(commands, Is.Empty)

                let commandGrants = if denyAll then [ None ] else [ Some RepositoryWrite; Some RepositoryAdmin ]

                for commandGrant in commandGrants do
                    session.Grant <- commandGrant

                    let update =
                        UpdateValidationSetParameters(
                            RepositoryId = string repository,
                            ValidationSetId = string id,
                            TargetBranchId = string branch,
                            CorrelationId = "update"
                        )

                    update.Rules <-
                        [
                            { EventTypes = [ AutomationEventType.ValidationRequested ]; BranchNameGlob = "release/*" }
                        ]

                    update.Validations <-
                        [
                            { Name = "compile"; Version = "2"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = false }
                        ]

                    let expected = { snapshot with TargetBranchId = branch; Rules = update.Rules; Validations = update.Validations }

                    for isUpdate in [ true; false ] do
                        statuses.Clear()
                        checks.Clear()
                        reads.Clear()
                        commands.Clear()
                        let correlation = if isUpdate then "update" else "delete"

                        let! answer =
                            if isUpdate then
                                Grace.SDK.ValidationSet.Update update
                            else
                                Grace.SDK.ValidationSet.Delete(
                                    DeleteValidationSetParameters(
                                        RepositoryId = string repository,
                                        ValidationSetId = string id,
                                        Force = true,
                                        DeleteReason = "retired",
                                        CorrelationId = correlation
                                    )
                                )

                        match commandGrant with
                        | None ->
                            assertForbidden correlation [| RepositoryAdmin; RepositoryWrite |]
                            Assert.That(Result.isError answer, Is.True)
                        | Some permission ->
                            match answer with
                            | Error error -> Assert.Fail error.Error
                            | Ok response ->
                                Assert.That(response.ReturnValue, Is.EqualTo "recorded")
                                Assert.That(response.CorrelationId, Is.EqualTo correlation)

                            Assert.That(checks, Does.Contain permission)
                            Assert.That(checks |> Seq.forall (fun op -> op = RepositoryAdmin || op = RepositoryWrite), Is.True)
                            let command, actualCorrelation = Seq.exactlyOne commands
                            Assert.That(actualCorrelation, Is.EqualTo correlation)

                            if isUpdate then
                                Assert.That(reads.ToArray(), Is.EqualTo [| correlation |])
                                Assert.That(command, Is.EqualTo(ValidationSetCommand.Update expected))
                            else
                                Assert.That(reads, Is.Empty)
                                Assert.That(command, Is.EqualTo(ValidationSetCommand.DeleteLogical(true, "retired")))
            }

        withRoutes snapshot exercise
