namespace Grace.Server.Tests

open Giraffe
open Giraffe.EndpointRouting
open Grace.Server
open Grace.Server.Middleware
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Branch
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.Visibility
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Routing
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Security.Claims
open System.Text
open System.Threading
open System.Threading.Tasks

/// Runs the Branch command endpoints that Startup registers, guards included, over a real Branch grain whose event history
/// the test holds in memory (Issue #1251). ValidateIds doesn't run here: the test sets the IDs it would resolve, and takes
/// the missing-Branch answer from the refusal ValidateIds sends.
[<NonParallelizable>]
type BranchHiddenCommandRouteTests() =

    let ownerId = Guid.Parse("12510000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("12510000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("12510000-0000-4000-8000-000000000003")
    let branchId = Guid.Parse("12510000-0000-4000-8000-000000000004")
    let parentBranchId = Guid.Parse("12510000-0000-4000-8000-000000000005")
    let creator = "hidden-command-creator"
    let outsider = "hidden-command-outsider"

    /// The parent Branch's Promotion that the private Branch was created on.
    let creationBase =
        let createdAt = Instant.FromUtc(2026, 12, 24, 12, 0, 0)

        { ReferenceDto.Default with
            ReferenceId = Guid.Parse("12510000-0000-4000-8000-000000000006")
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = parentBranchId
            DirectoryId = Guid.Parse("12510000-0000-4000-8000-000000000007")
            Sha256Hash = Sha256Hash "hidden-command-sha256"
            Blake3Hash = Blake3Hash "hidden-command-blake3"
            ReferenceType = ReferenceType.Promotion
            ReferenceText = ReferenceText "base"
            CreatedAt = createdAt
            UpdatedAt = Some createdAt
        }

    /// The stored history of a private Branch that its creator owns.
    let storedBranch () =
        let metadata = EventMetadata.New "hidden-command-created" creator
        metadata.Properties["basedOnReferenceDto"] <- Utilities.serialize creationBase

        let created: BranchEvent =
            {
                Event =
                    BranchEventType.Created(
                        branchId,
                        BranchName "hidden-command",
                        parentBranchId,
                        creationBase.ReferenceId,
                        ownerId,
                        organizationId,
                        repositoryId,
                        [ ReferenceType.Save ],
                        ResourceVisibility.Private,
                        ResourceOwnership.ContributorOwned,
                        UserId creator
                    )
                Metadata = metadata
            }

        let document =
            StoredGrainDocument<List<BranchEvent>>(
                (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>>(unbox<string> stored)),
                (fun () -> List<BranchEvent>())
            )

        document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<BranchEvent>([ created ]))))
        document

    /// Both users can write to the Repository's Branches. The creator also has the BranchAdmin grant that creating a Branch
    /// gives, and nothing gives the outsider a role on the private Branch.
    let assignments =
        let grant userId scope roleId =
            {
                Principal = { PrincipalType = PrincipalType.User; PrincipalId = userId }
                Scope = scope
                RoleId = roleId
                Source = "test"
                SourceDetail = None
                CreatedAt = creationBase.CreatedAt
            }

        [
            grant creator (Scope.Repository(ownerId, organizationId, repositoryId)) "RepositoryContributor"
            grant outsider (Scope.Repository(ownerId, organizationId, repositoryId)) "RepositoryContributor"
            grant creator (Scope.Branch(ownerId, organizationId, repositoryId, branchId)) "BranchAdmin"
        ]

    let assignmentsAt scope =
        assignments
        |> List.filter (fun assignment -> assignment.Scope = scope)
        |> Task.FromResult

    /// The services the guards and handlers use: the real permission evaluator over the grants above, and a fixed clock so
    /// two answers can be compared byte for byte.
    let buildServices () =
        let roleReader =
            { new IBranchScopeRoleReader with
                member _.ReadCandidatesAsync(_, principals, _) =
                    assignments
                    |> List.choose (fun assignment ->
                        match assignment.Scope with
                        | Scope.Branch(_, _, _, grantedBranchId) when principals |> List.contains assignment.Principal -> Some grantedBranchId
                        | _ -> None)
                    |> Set.ofList
                    |> Task.FromResult

                member _.ReadAssignmentsAsync(scope, _) = assignmentsAt scope
            }

        ServiceCollection()
            .AddLogging()
            .AddRouting()
            .AddGiraffe()
            .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
            .AddSingleton<IGracePermissionEvaluator>(GracePermissionEvaluator((fun (scope, _) -> assignmentsAt scope), (fun _ -> Task.FromResult [])))
            .AddSingleton<IBranchScopeRoleReader>(roleReader)
            .AddSingleton<IClock>(EntityNotFoundAnswers.clockAt EntityNotFoundAnswers.pinnedTime)
            .BuildServiceProvider()

    /// Whether a manifest entry guards a command with BranchWrite or BranchAdmin on the Branch the request names.
    let rec namesBranchCommand security =
        match security with
        | EndpointAuthorizationManifest.Authorized(operation, EndpointAuthorizationManifest.ResourceKind.Branch) ->
            operation = Operation.BranchWrite || operation = Operation.BranchAdmin
        | EndpointAuthorizationManifest.AnyOf securities
        | EndpointAuthorizationManifest.AllOf securities -> securities |> List.exists namesBranchCommand
        | _ -> false

    let commandRoutes =
        EndpointAuthorizationManifest.definitions
        |> List.filter (fun definition ->
            definition.Method = "POST"
            && definition.Path.StartsWith("/branch/", StringComparison.Ordinal)
            && namesBranchCommand definition.Security)
        |> List.map (fun definition -> definition.Path)

    /// The POST handlers Startup registers, by path. Startup's constructor reads the pub-sub provider from the environment,
    /// which the grain test process doesn't set, so it is named here only while the constructor runs.
    let registeredHandlers (services: IServiceProvider) =
        let pubSubSystem = Constants.EnvironmentVariables.GracePubSubSystem
        let previousPubSubSystem = Environment.GetEnvironmentVariable pubSubSystem
        let previousConfiguration = ApplicationContext.Configuration()

        let endpoints =
            try
                Environment.SetEnvironmentVariable(pubSubSystem, "none")
                let startup = Application.Startup(ConfigurationBuilder().Build())

                typeof<Application.Startup>.GetField("endpoints", BindingFlags.Instance ||| BindingFlags.NonPublic).GetValue(startup) :?> Routers.Endpoint list
            finally
                Environment.SetEnvironmentVariable(pubSubSystem, previousPubSubSystem)
                ApplicationContext.setConfiguration previousConfiguration

        let dataSources = List<EndpointDataSource>()

        let builder =
            { new IEndpointRouteBuilder with
                member _.CreateApplicationBuilder() = ApplicationBuilder(services)
                member _.DataSources = dataSources
                member _.ServiceProvider = services
            }

        builder.MapGiraffeEndpoints endpoints

        dataSources
        |> Seq.collect (fun dataSource -> dataSource.Endpoints)
        |> Seq.choose (fun endpoint ->
            match endpoint with
            | :? RouteEndpoint as routeEndpoint when
                routeEndpoint.Metadata.GetMetadata<HttpMethodMetadata>().HttpMethods
                |> Seq.contains "POST"
                ->
                Some(routeEndpoint.RoutePattern.RawText, routeEndpoint.RequestDelegate)
            | _ -> None)
        |> Seq.groupBy fst
        |> Seq.map (fun (path, handlers) -> path, handlers |> Seq.map snd |> Seq.toList)
        |> Map.ofSeq

    /// A signed-in request to `route` whose body names only the Branch, with the IDs ValidateIds would have resolved.
    /// setPromotionMode also gets a mode, because it refuses a request without one.
    let createContext (services: IServiceProvider) (userId: string) (route: string) (correlationId: string) =
        let parameters = EnableFeatureParameters()
        parameters.OwnerId <- string ownerId
        parameters.OrganizationId <- string organizationId
        parameters.RepositoryId <- string repositoryId
        parameters.BranchId <- string branchId
        parameters.Enabled <- true
        parameters.CorrelationId <- correlationId

        let body =
            if route = "/branch/setPromotionMode" then
                Utilities.serialize (
                    SetPromotionModeParameters(
                        OwnerId = parameters.OwnerId,
                        OrganizationId = parameters.OrganizationId,
                        RepositoryId = parameters.RepositoryId,
                        BranchId = parameters.BranchId,
                        PromotionMode = nameof BranchPromotionMode.GroupOnly,
                        CorrelationId = correlationId
                    )
                )
            else
                Utilities.serialize parameters

        let context = DefaultHttpContext()
        context.RequestServices <- services

        context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim(PrincipalMapper.GraceUserIdClaim, userId) ], "test"))

        context.Request.Method <- "POST"
        context.Request.Path <- PathString route
        context.Request.ContentType <- "application/json"
        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
        context.Response.Body <- new MemoryStream()
        context.Items[Constants.CorrelationId] <- correlationId

        context.Items[nameof GraceIds] <-
            { GraceIds.Default with
                OwnerId = ownerId
                OwnerIdString = string ownerId
                OrganizationId = organizationId
                OrganizationIdString = string organizationId
                RepositoryId = repositoryId
                RepositoryIdString = string repositoryId
                BranchId = branchId
                BranchIdString = string branchId
                HasOwner = true
                HasOrganization = true
                HasRepository = true
                HasBranch = true
            }

        context

    /// Send JSON through the registered BranchRead guard, Reference audience check and a real, read-only Reminder actor.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SwitchProtectionUsesStoredDeadlineOnlyForVisibleReference() =
        task {
            let created = SystemClock.Instance.GetCurrentInstant() - Duration.FromHours(2)

            let latest =
                { creationBase with
                    BranchId = branchId
                    ReferenceType = ReferenceType.Save
                    CreatedAt = created
                    UpdatedAt = Some created
                    CreatorUserId = Some(UserId creator)
                    Visibility = ResourceVisibility.Private
                    Ownership = ResourceOwnership.ContributorOwned
                }

            let branch =
                { BranchDto.Default with
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    Visibility = ResourceVisibility.Public
                    SaveEnabled = true
                    LatestReference = latest
                    LatestSave = latest
                    ShouldRecomputeLatestReferences = false
                }

            let reminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryId latest.ReferenceId

            let reminder =
                { ReminderDto.Default with
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    ReminderId = reminderId
                    ActorName = "ReferenceActor"
                    ActorId = $"referenceactor/{latest.ReferenceId:N}"
                    ReminderType = ReminderTypes.PhysicalDeletion
                    ReminderTime = created + Duration.FromDays(7)
                    CreatedAt = created
                    State =
                        ReminderState.ReferencePhysicalDeletion
                            {
                                RepositoryId = repositoryId
                                BranchId = branchId
                                DirectoryVersionId = latest.DirectoryId
                                Sha256Hash = latest.Sha256Hash
                                Blake3Hash = latest.Blake3Hash
                                DeleteReason = "automatic Save expiry"
                                CorrelationId = "switch-expiry"
                            }
                }

            let document =
                StoredGrainDocument<ReminderWrapper>(
                    (fun state -> box state.Reminder),
                    (fun stored -> ReminderWrapper(Reminder = unbox stored)),
                    (fun () -> ReminderWrapper())
                )

            document.Document <- Some(box reminder)
            let mutable currentDays = 7.0f
            let mutable reads = 0

            let factory =
                ActorTestHarness.grainFactory (fun grain key ->
                    let id = unbox<Guid> key

                    if grain = typeof<Grace.Actors.Interfaces.IBranchActor> && id = branchId then
                        box (
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor>(fun methodInfo _ ->
                                if methodInfo.Name <> "Get" then
                                    failwith methodInfo.Name

                                box (Task.FromResult branch))
                        )
                    elif grain = typeof<Grace.Actors.Interfaces.IRepositoryActor> && id = repositoryId then
                        reads <- reads + 1

                        let repository =
                            { Grace.Types.Repository.RepositoryDto.Default with
                                OwnerId = ownerId
                                OrganizationId = organizationId
                                RepositoryId = repositoryId
                                SaveDays = currentDays
                            }

                        box (
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryActor>(fun methodInfo _ ->
                                if methodInfo.Name <> "Get" then
                                    failwith methodInfo.Name

                                box (Task.FromResult repository))
                        )
                    elif grain = typeof<Grace.Actors.Interfaces.IReminderActor> && id = reminderId then
                        reads <- reads + 1
                        box (Grace.Actors.Reminder.ReminderActor(document.Activate()))
                    else
                        failwith $"Unexpected grain {grain.Name}/{id}")

            let previousLoggerFactory = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            use services = buildServices ()
                            let path = "/branch/get"
                            let handler = registeredHandlers services |> Map.find path |> List.exactlyOne

                            /// A missing flag must leave both the response property and the extra actor reads absent.
                            let request user optIn (expected: bool) (expectedReads: int) =
                                task {
                                    reads <- 0
                                    let context = createContext services user path "switch-expiry"
                                    let flag = if optIn then ""","IncludeSwitchSaveProtection":true""" else ""

                                    let body =
                                        $"""{{"OwnerId":"{ownerId}","OrganizationId":"{organizationId}","RepositoryId":"{repositoryId}","BranchId":"{branchId}"{flag}}}"""

                                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)

                                    let! answer =
                                        EntityNotFoundAnswers.run
                                            (fun _ ctx ->
                                                task {
                                                    do! handler.Invoke ctx
                                                    return Some ctx
                                                })
                                            context

                                    Assert.That(answer.Status, Is.EqualTo 200, answer.Body)
                                    let result = Utilities.deserialize<GraceReturnValue<BranchDto>> answer.Body
                                    let property = "SwitchSaveProtectedReferenceId"
                                    Assert.That(result.Properties.ContainsKey property, Is.EqualTo expected, answer.Body)

                                    if expected then
                                        Assert.That(string result.Properties[property], Is.EqualTo(string latest.ReferenceId))

                                    Assert.That(reads, Is.EqualTo expectedReads)
                                    Assert.That(document.Writes, Is.Zero)
                                }

                            do! request creator false false 0
                            do! request outsider true false 0
                            do! request creator true true 2
                            currentDays <- 14.0f
                            do! request creator true false 2
                            currentDays <- 1.0f
                            do! request creator true true 2
                        }
                        :> Task)
            finally
                ApplicationContext.loggerFactory <- previousLoggerFactory
        }

    /// Every registered Branch command answers a Repository contributor who can't see a private Branch exactly as it answers
    /// a missing Branch, reaches no other grain, and leaves the Branch's stored history unchanged. The creator then sends the
    /// same requests: each settings command stores one event, and each command that needs more input fails its own
    /// validation. Delete has no creator request here because it reads child Branches from Cosmos DB.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RegisteredCommandsOnAHiddenBranchAnswerAsMissingAndStoreNothing() =
        task {
            let document = storedBranch ()
            let storedBefore = unbox<string> document.Document.Value
            let grains = Dictionary<Guid, obj>()
            let requestedGrains = List<string>()

            let reference =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult creationBase)
                    | name -> failwith $"Unexpected Reference call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    requestedGrains.Add $"{grainInterface.Name}/{key}"

                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        grains[unbox<Guid> key]
                    elif
                        grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor>
                        && unbox<Guid> key = creationBase.ReferenceId
                    then
                        box reference
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // No Reference has been created on the private Branch.
            let container = RecordingReferenceContainer(fun queryDefinition options -> RecordedReferenceStorage.answer Array.empty queryDefinition options)

            let previousLoggerFactory = ApplicationContext.loggerFactory
            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                            Grace.Actors.Context.setCosmosContainer container

                            let grain = Grace.Actors.Branch.BranchActor(document.Activate())
                            let grainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))
                            ActorTestHarness.attachGrain grain grainId factory ignore
                            do! grain.OnActivateAsync CancellationToken.None
                            grains[branchId] <- box grain

                            // Activation's own reads are done here, so the refusals below show only what they read.
                            let! _ = (grain :> Grace.Actors.Interfaces.IBranchActor).Get "hidden-command-activation"

                            use services = buildServices ()
                            let handlers = registeredHandlers services

                            /// Sends one request through the one handler Startup registers for `route`.
                            let send userId route correlationId =
                                match handlers |> Map.tryFind route with
                                | Some [ handler ] ->
                                    EntityNotFoundAnswers.run
                                        (fun _ context ->
                                            task {
                                                do! handler.Invoke context
                                                return Some context
                                            })
                                        (createContext services userId route correlationId)
                                | registered -> failwith $"Startup must register POST {route} once, but found {registered}."

                            Assert.That(commandRoutes, Has.Length.EqualTo 20, "Every Branch command route in the manifest.")

                            for route in commandRoutes do
                                let correlationId = $"hidden{route}"
                                requestedGrains.Clear()
                                let! hidden = send outsider route correlationId
                                let grainsReached = requestedGrains.ToArray()

                                let! missing =
                                    EntityNotFoundAnswers.run
                                        (fun _ context ->
                                            ValidateIdsDecisions.respondToRefusal
                                                (ValidateIdsDecisions.unresolvedEntityRefusal
                                                    ValidateIdsDecisions.EntityKind.Branch
                                                    (string branchId)
                                                    correlationId)
                                                context)
                                        (createContext services outsider route correlationId)

                                Assert.Multiple(
                                    Action(fun () ->
                                        Assert.That(hidden.Status, Is.EqualTo 404, $"{route}: {hidden.Body}")
                                        Assert.That(hidden, Is.EqualTo missing, route)
                                        Assert.That(grainsReached, Is.EqualTo [| $"IBranchActor/{branchId}" |], route)
                                        Assert.That(unbox<string> document.Document.Value, Is.EqualTo storedBefore, $"{route} stored an event."))
                                )

                            Assert.That(document.Writes, Is.Zero, "No refused command writes the Branch's stored history.")

                            let settingsRoutes =
                                set
                                    [
                                        "/branch/enableAssign"
                                        "/branch/enableAutoRebase"
                                        "/branch/enableCheckpoint"
                                        "/branch/enableCommit"
                                        "/branch/enableExternal"
                                        "/branch/enablePromotion"
                                        "/branch/enableSave"
                                        "/branch/enableTag"
                                        "/branch/setPromotionMode"
                                    ]

                            for route in commandRoutes |> List.filter (fun route -> route <> "/branch/delete") do
                                let writesBefore = document.Writes
                                let! answer = send creator route $"creator{route}"

                                let expectedStatus, expectedWrites = if settingsRoutes.Contains route then 200, 1 else 400, 0

                                Assert.That(answer.Status, Is.EqualTo expectedStatus, $"{route}: {answer.Body}")
                                Assert.That(document.Writes - writesBefore, Is.EqualTo expectedWrites, route)
                        }
                        :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                ApplicationContext.loggerFactory <- previousLoggerFactory
        }
