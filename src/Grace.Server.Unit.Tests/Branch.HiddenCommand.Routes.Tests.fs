namespace Grace.Server.Tests

open Giraffe
open Giraffe.EndpointRouting
open Grace.Server
open Grace.Server.Middleware
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Branch
open Grace.Shared.Validation.Errors
open Grace.Actors.Extensions.MemoryCache
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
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
    let reader = "branch-reader"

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
        metadata.Properties[ "basedOnReferenceDto" ] <- Utilities.serialize creationBase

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
                (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> stored)),
                (fun () -> List<BranchEvent>())
            )

        document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<BranchEvent>([ created ]))))
        document

    /// All three users are Repository contributors. On the private Branch the creator has BranchAdmin,
    /// the reader has BranchReader and the outsider has no role.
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
            grant reader (Scope.Branch(ownerId, organizationId, repositoryId, branchId)) "BranchReader"
            grant reader (Scope.Repository(ownerId, organizationId, repositoryId)) "RepositoryContributor"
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
                        | Scope.Branch (_, _, _, grantedBranchId) when principals |> List.contains assignment.Principal -> Some grantedBranchId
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
        | EndpointAuthorizationManifest.Authorized (operation, EndpointAuthorizationManifest.ResourceKind.Branch) ->
            operation = Operation.BranchWrite
            || operation = Operation.BranchAdmin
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

                typeof<Application.Startup>
                    .GetField("endpoints", BindingFlags.Instance ||| BindingFlags.NonPublic)
                    .GetValue(startup)
                :?> Routers.Endpoint list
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
                routeEndpoint
                    .Metadata
                    .GetMetadata<HttpMethodMetadata>()
                    .HttpMethods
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

        context.User <-
            ClaimsPrincipal(
                ClaimsIdentity(
                    [
                        Claim(PrincipalMapper.GraceUserIdClaim, userId)
                    ],
                    "test"
                )
            )

        context.Request.Method <- "POST"
        context.Request.Path <- PathString route
        context.Request.ContentType <- "application/json"
        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
        context.Response.Body <- new MemoryStream()
        context.Items[ Constants.CorrelationId ] <- correlationId

        context.Items[ nameof GraceIds ] <-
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

    /// Every registered Branch command answers a Repository contributor who can't see a private Branch exactly as it answers
    /// a missing Branch, reaches no other grain, and leaves the Branch's stored history unchanged. The creator then sends the
    /// same requests. Settings with all required inputs store one event. Commands missing input, including the
    /// rename without NewName, fail validation. Delete would read child Branches, so the creator skips it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RegisteredCommandsOnAHiddenBranchAnswerAsMissingAndStoreNothing() =
        task {
            let document = storedBranch ()
            let storedBefore = unbox<string> document.Document.Value
            let grains = Dictionary<Guid, obj>()
            let requestedGrains = List<string>()

            let reference =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult creationBase)
                    | name -> failwith $"Unexpected Reference call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    requestedGrains.Add $"{grainInterface.Name}/{key}"

                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        grains[unbox<Guid> key]
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor>
                         && unbox<Guid> key = creationBase.ReferenceId then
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
                            let! _ =
                                (grain :> Grace.Actors.Interfaces.IBranchActor)
                                    .Get "hidden-command-activation"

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

                            Assert.That(commandRoutes, Has.Length.EqualTo 21, "Every Branch command route in the manifest.")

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
                                    Action (fun () ->
                                        Assert.That(hidden.Status, Is.EqualTo 404, $"{route}: {hidden.Body}")
                                        Assert.That(hidden, Is.EqualTo missing, route)
                                        Assert.That(grainsReached, Is.EqualTo [| $"IBranchActor/{branchId}" |], route)
                                        Assert.That(unbox<string> document.Document.Value, Is.EqualTo storedBefore, $"{route} stored an event."))
                                )

                            Assert.That(document.Writes, Is.Zero, "No refused command writes the Branch's stored history.")

                            let settingsRoutes =
                                set [ "/branch/enableAssign"
                                      "/branch/enableAutoRebase"
                                      "/branch/enableCheckpoint"
                                      "/branch/enableCommit"
                                      "/branch/enableExternal"
                                      "/branch/enablePromotion"
                                      "/branch/enableSave"
                                      "/branch/enableTag"
                                      "/branch/setPromotionMode" ]

                            for route in
                                commandRoutes
                                |> List.filter (fun route -> route <> "/branch/delete") do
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

    /// Exercises ordinary renames, then makes the renamed Branch the default and checks refusal through the same
    /// registered handler. The container supplies the stored histories in two pages. It doesn't execute Cosmos SQL.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RenameUsesTheCurrentHolderAndPreservesBranchRelationships() =
        task {
            let document = storedBranch ()
            /// Read the committed events, independently of the active grain.
            let history () = document.Activate().State.ToArray()
            let childId = Guid.NewGuid()

            let child: BranchEvent array =
                [|
                    {
                        Event =
                            BranchEventType.Created(
                                childId,
                                BranchName "child",
                                branchId,
                                creationBase.ReferenceId,
                                ownerId,
                                organizationId,
                                repositoryId,
                                [ ReferenceType.Save ],
                                ResourceVisibility.Private,
                                ResourceOwnership.RepositoryOwned,
                                UserId creator
                            )
                        Metadata = (history () |> Array.head).Metadata
                    }
                    { Event = BranchEventType.NameSet(BranchName "occupied"); Metadata = EventMetadata.New "child-rename" creator }
                |]

            let names = Dictionary<string, Grace.Actors.Interfaces.IBranchNameActor>()
            let mutable branch = Unchecked.defaultof<Grace.Actors.Interfaces.IBranchActor>
            let mutable defaultBranchName = "main"
            let mutable repositoryReads = 0

            let repository =
                ActorTestHarness.readOnlyRepository repositoryId (fun () ->
                    repositoryReads <- repositoryReads + 1
                    defaultBranchName)

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<Grace.Actors.Interfaces.IBranchActor>
                       && unbox<Guid> key = branchId then
                        box branch
                    elif kind = typeof<Grace.Actors.Interfaces.IRepositoryActor>
                         && unbox<Guid> key = repositoryId then
                        box repository
                    elif kind = typeof<Grace.Actors.Interfaces.IBranchNameActor> then
                        let key = unbox<string> key

                        if not (names.ContainsKey key) then
                            names[key] <- Grace.Actors.BranchName.BranchNameActor()

                        box names[key]
                    elif kind = typeof<Grace.Actors.Interfaces.IReferenceActor>
                         && unbox<Guid> key = creationBase.ReferenceId then
                        box (
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo _ ->
                                if methodInfo.Name <> "Get" then
                                    failwith $"Unexpected Reference call {methodInfo.Name}."

                                box (Task.FromResult creationBase))
                        )
                    else
                        failwith $"Unexpected grain {kind.Name}/{key}.")

            let container =
                RecordingReferenceContainer (fun query options ->
                    if query.GetQueryParameters()
                       |> Seq.exists (fun struct (name, _) -> name = "@branchName") then
                        [
                            [|
                                box (Grace.Actors.Services.BranchEventValue(State = child))
                            |]
                            [|
                                box (Grace.Actors.Services.BranchEventValue(State = history ()))
                            |]
                        ]
                    else
                        RecordedReferenceStorage.answer Array.empty query options)

            /// Discard both caches to force a fresh lookup from the saved histories.
            let clearNames () =
                names.Clear()

                for name in
                    [
                        "hidden-command"
                        "renamed"
                        "child"
                        "occupied"
                    ] do
                    Utilities.memoryCache.RemoveBranchNameEntry(repositoryId, name)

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

                            /// Start a new Branch activation over the last committed document.
                            let activate () =
                                task {
                                    let grain = Grace.Actors.Branch.BranchActor(document.Activate())
                                    let id = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey branchId)
                                    ActorTestHarness.attachGrain grain id factory ignore
                                    do! grain.OnActivateAsync CancellationToken.None
                                    branch <- grain
                                }

                            do! activate ()
                            use services = buildServices ()
                            let route = "/branch/setName"

                            let handler =
                                match registeredHandlers services |> Map.tryFind route with
                                | Some [ handler ] -> handler
                                | _ -> failwith $"Expected a single POST {route}."

                            /// Submit a synthetic request through the registered permission and visibility checks.
                            let rename user name (expected: int) =
                                task {
                                    let correlationId = string (Guid.NewGuid())
                                    let context = createContext services user route correlationId

                                    let body =
                                        Utilities.serialize (SetBranchNameParameters(BranchId = string branchId, NewName = name, CorrelationId = correlationId))

                                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)

                                    let! answer =
                                        EntityNotFoundAnswers.run
                                            (fun _ ctx ->
                                                task {
                                                    do! handler.Invoke ctx
                                                    return Some ctx
                                                })
                                            context

                                    Assert.That(answer.Status, Is.EqualTo expected, answer.Body)
                                    return answer.Body
                                }

                            /// Resolve by name alone, including the process cache and the BranchName actor.
                            let expectName name expected =
                                task {
                                    let! actual = Grace.Actors.Services.resolveBranchId ownerId organizationId repositoryId "" name "lookup"
                                    Assert.That(actual, Is.EqualTo(expected: Guid option), name)
                                }

                            /// Check the first lookup, then force another through the BranchName actor alone.
                            let expectImmediateLookup name =
                                task {
                                    let queries = container.Received.Length
                                    do! expectName name (Some branchId)
                                    Utilities.memoryCache.RemoveBranchNameEntry(repositoryId, name)
                                    do! expectName name (Some branchId)
                                    Assert.That(container.Received.Length, Is.EqualTo queries, $"Lookup of {name} queried storage after rename.")
                                }

                            /// Access the shared mapping independently of the local cache.
                            let mapping name = Grace.Actors.Extensions.ActorProxy.BranchName.CreateActorProxy repositoryId name "cache"
                            do! expectName "hidden-command" (Some branchId)
                            do! expectName "occupied" (Some childId)
                            let before = document.Document
                            let! _ = rename reader "renamed" 403

                            for name, error in
                                [
                                    "bad name", BranchError.InvalidBranchName
                                    "", BranchError.BranchNameIsRequired
                                    "OCCUPIED", BranchError.BranchNameAlreadyExists
                                ] do
                                let! body = rename creator name 400
                                Assert.That((Utilities.deserialize<GraceError> body).Error, Is.EqualTo(BranchError.getErrorMessage error))

                            Assert.That(document.Document, Is.EqualTo before)
                            Assert.That(document.Writes, Is.Zero)
                            do! expectName "occupied" (Some childId)
                            let! original = branch.Get "before"
                            use _ = Assert.EnterMultipleScope()
                            let readsBeforeRename = repositoryReads
                            let! _ = rename creator "Renamed" 200
                            do! expectImmediateLookup "RENAMED"
                            Assert.That(repositoryReads - readsBeforeRename, Is.LessThanOrEqualTo 1)

                            let! oldMapping =
                                (mapping "hidden-command")
                                    .GetBranchId "after-rename"

                            Assert.That(oldMapping, Is.EqualTo(None: Guid option), "A creation alias must not stay cached.")
                            do! expectName "hidden-command" (Some branchId)

                            let alias = Utilities.memoryCache.GetBranchNameEntry(repositoryId, "hidden-command")
                            Assert.That(alias, Is.EqualTo(None: Guid option))

                            clearNames ()
                            let! _ = rename creator "reNAMED" 200
                            do! expectImmediateLookup "Renamed"
                            clearNames ()
                            do! activate ()
                            let! renamed = branch.Get "after"
                            Assert.That(renamed.BranchName, Is.EqualTo "reNAMED")
                            Assert.That(renamed.ParentBranchId, Is.EqualTo parentBranchId)
                            Assert.That(renamed.BasedOn, Is.EqualTo original.BasedOn)
                            Assert.That(renamed.BasedOn.ReferenceId, Is.EqualTo creationBase.ReferenceId)
                            do! expectName "renamed" (Some branchId)
                            do! expectName "child" (Some childId)
                            // A failed save must leave the old name usable and the child's creation name uncached.
                            let incoming = mapping "child"
                            do! incoming.SetBranchId childId "stale"
                            document.BeforeCommit <- fun _ -> raise (TimeoutException "Write refused.")
                            let! failed = branch.Handle (BranchCommand.SetName "Child") (EventMetadata.New "failed-rename" creator)
                            document.BeforeCommit <- ignore
                            Assert.That(Result.isError failed, Is.True)
                            let! afterFailure = incoming.GetBranchId "after-failure"
                            Assert.That(afterFailure, Is.EqualTo(None: Guid option), "An unacknowledged write must force a fresh lookup.")
                            do! expectName "child" (Some childId)
                            do! expectName "renamed" (Some branchId)

                            // Model stale entries for the child's original name and a lookup that puts the outgoing
                            // name back in the shared actor while the save completes.
                            Utilities.memoryCache.CreateBranchNameEntry(repositoryId, "child", childId)
                            do! incoming.SetBranchId childId "stale"
                            let outgoing = mapping "renamed"

                            document.AfterCommit <-
                                fun _ ->
                                    (outgoing.SetBranchId branchId "late-lookup")
                                        .GetAwaiter()
                                        .GetResult()

                            let! _ = rename creator "Child" 200
                            do! expectImmediateLookup "CHILD"
                            do! expectName "renamed" None
                            clearNames ()
                            do! expectName "CHILD" (Some branchId)
                            do! expectName "occupied" (Some childId)
                            Assert.That(document.Writes, Is.EqualTo 3)

                            Assert.That(
                                history ()
                                |> Array.skip 1
                                |> Array.map (fun e -> e.Event),
                                Is.EqualTo [| BranchEventType.NameSet "Renamed"
                                              BranchEventType.NameSet "reNAMED"
                                              BranchEventType.NameSet "Child" |]
                            )

                            // The Repository now names this Branch by its current name, with different casing.
                            defaultBranchName <- "cHiLd"
                            let saved = document.Document
                            let reads = repositoryReads
                            let! _ = rename outsider "Renamed" 404
                            let! _ = rename reader "Renamed" 403
                            Assert.That(repositoryReads, Is.EqualTo reads)
                            let queries = container.Received.Length

                            for name in [ "CHILD"; "Renamed" ] do
                                let! body = rename creator name 400
                                Assert.That(body, Does.Contain(Utilities.serialize "Cannot rename the Repository's default Branch."))

                            Assert.That(repositoryReads - reads, Is.LessThanOrEqualTo 2)
                            Assert.That(container.Received.Length, Is.EqualTo queries)
                            Assert.That(document.Document, Is.EqualTo saved)
                            Assert.That(document.Writes, Is.EqualTo 3)
                            let! unchanged = branch.Get "after-refusal"
                            Assert.That(unchanged.BranchName, Is.EqualTo "Child")
                        }
                        :> Task)
            finally
                clearNames ()
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                ApplicationContext.loggerFactory <- previousLoggerFactory
        }
