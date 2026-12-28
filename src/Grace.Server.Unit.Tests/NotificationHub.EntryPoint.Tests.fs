namespace Grace.Server.Tests

open Grace.Server.Notification
open Grace.Server.Security
open Grace.Types.Authorization
open Grace.Types.Automation
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Connections.Features
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.SignalR
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Security.Claims
open System.Threading
open System.Threading.Tasks

/// An in-memory stand-in for SignalR's group routing: it keeps each connection's group memberships, and a send to a
/// group reaches only the connections in that group, each of which records what it received.
type InMemoryNotificationGroups() =
    let members = Dictionary<string, HashSet<string>>()
    let received = Dictionary<string, ResizeArray<string>>()
    let gate = obj ()

    let deliver groupName notification =
        lock gate (fun () ->
            match members.TryGetValue groupName with
            | true, connections ->
                for connectionId in connections do
                    match received.TryGetValue connectionId with
                    | true, deliveries -> deliveries.Add notification
                    | false, _ -> received[connectionId] <- ResizeArray [ notification ]
            | false, _ -> ())

        Task.CompletedTask

    let groupClient groupName =
        { new IGraceClientConnection with
            member _.RegisterRepository _ = Task.CompletedTask
            member _.RegisterParentBranch _ _ = Task.CompletedTask
            member _.RegisterCurrentBranch _ _ = Task.CompletedTask
            member _.RegisterLibraryContent _ = Task.CompletedTask
            member _.NotifyRepository(_, _) = deliver groupName "NotifyRepository"
            member _.NotifyLibraryCatalogChanged id = deliver groupName $"NotifyLibraryCatalogChanged/{id}"
            member _.NotifyLibraryContentAvailable _ = deliver groupName "NotifyLibraryContentAvailable"
            member _.NotifyCurrentBranchReference _ = deliver groupName "NotifyCurrentBranchReference"
            member _.NotifyParentBranchUpdated(_, _) = deliver groupName "NotifyParentBranchUpdated"
            member _.NotifyOnCommit(_, _, _, _) = deliver groupName "NotifyOnCommit"
            member _.NotifyOnCheckpoint(_, _, _, _) = deliver groupName "NotifyOnCheckpoint"
            member _.NotifyOnSave(_, _, _, _) = deliver groupName "NotifyOnSave"
            member _.NotifyAutomationEvent _ = deliver groupName "NotifyAutomationEvent"
            member _.ServerToClientMessage _ = deliver groupName "ServerToClientMessage"
        }

    let unexpected name : IGraceClientConnection = failwith $"The hub sent to {name}; these tests expect group sends only."

    /// The connections in `groupName`.
    member _.Members(groupName: string) =
        lock gate (fun () ->
            match members.TryGetValue groupName with
            | true, connections -> List.ofSeq connections |> List.sort
            | false, _ -> [])

    /// What `connectionId` received, in order.
    member _.Received(connectionId: string) =
        lock gate (fun () ->
            match received.TryGetValue connectionId with
            | true, deliveries -> List.ofSeq deliveries
            | false, _ -> [])

    /// The group manager a hub instance adds and removes connections through.
    member _.Groups =
        { new IGroupManager with
            member _.AddToGroupAsync(connectionId, groupName, _: CancellationToken) =
                lock gate (fun () ->
                    match members.TryGetValue groupName with
                    | true, connections -> connections.Add connectionId |> ignore
                    | false, _ -> members[groupName] <- HashSet [ connectionId ])

                Task.CompletedTask

            member _.RemoveFromGroupAsync(connectionId, groupName, _: CancellationToken) =
                lock gate (fun () ->
                    match members.TryGetValue groupName with
                    | true, connections -> connections.Remove connectionId |> ignore
                    | false, _ -> ())

                Task.CompletedTask
        }

    /// The clients a hub instance sends through; only group sends are routed.
    member _.Clients =
        { new IHubCallerClients<IGraceClientConnection> with
            member _.All = unexpected "All"
            member _.AllExcept _ = unexpected "AllExcept"
            member _.Caller = unexpected "Caller"
            member _.Client _ = unexpected "Client"
            member _.Clients _ = unexpected "Clients"
            member _.Group groupName = groupClient groupName
            member _.GroupExcept(_, _) = unexpected "GroupExcept"
            member _.Groups _ = unexpected "Groups"
            member _.Others = unexpected "Others"
            member _.OthersInGroup _ = unexpected "OthersInGroup"
            member _.User _ = unexpected "User"
            member _.Users _ = unexpected "Users"
        }

/// #1244 through the hub's own entry points: `NotificationHub.RegisterRepository` and `NotificationHub.RegisterParentBranch`
/// load the stored repository or parent branch through the process-wide grain factory, check permission with the
/// connection's evaluator, and join the SignalR group, and the hub's publishers then send to that group. The grain
/// factory is process-wide, so these run in the grain test process.
[<Parallelizable(ParallelScope.Self)>]
type NotificationHubEntryPointTests() =

    let ownerId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e11")
    let organizationId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e12")
    let repositoryId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e13")
    let branchId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e14")
    let parentBranchId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e15")
    let repositoryScope = Scope.Repository(ownerId, organizationId, repositoryId)

    let storedRepository = { Grace.Types.Repository.RepositoryDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }

    let storedBranch id parentId : Grace.Types.Branch.BranchDto =
        { Grace.Types.Branch.BranchDto.Default with
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = id
            ParentBranchId = parentId
        }

    /// A signed-in caller named `userId`, as the hub sees it.
    let signedIn (userId: string) =
        ClaimsPrincipal(
            ClaimsIdentity(
                [|
                    Claim(PrincipalMapper.GraceUserIdClaim, userId)
                |],
                "test"
            )
        )

    /// The real permission evaluator over `grants`, each a user, the scope of the assignment, and its role.
    let evaluatorGranting (grants: (string * Scope * string) list) =
        let loadAssignments (scope: Scope, _correlationId: string) =
            Task.FromResult(
                grants
                |> List.filter (fun (_, grantScope, _) -> grantScope = scope)
                |> List.map (fun (user, grantScope, roleId) ->
                    {
                        Principal = { PrincipalType = PrincipalType.User; PrincipalId = user }
                        Scope = grantScope
                        RoleId = roleId
                        Source = "test"
                        SourceDetail = None
                        CreatedAt = NodaTime.Instant.FromUnixTimeSeconds 0L
                    })
            )

        GracePermissionEvaluator(loadAssignments, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

    /// The real permission evaluator, granting `RepositoryReader` on the test repository to `readers` only.
    let evaluatorGrantingRepositoryReaderTo (readers: string list) =
        evaluatorGranting (
            readers
            |> List.map (fun reader -> reader, repositoryScope, "RepositoryReader")
        )

    /// Passes each check to `evaluator` and records the operation it was asked about.
    let recordingOperations (asked: ResizeArray<Operation>) (evaluator: IGracePermissionEvaluator) =
        { new IGracePermissionEvaluator with
            member _.CheckAsync(principals, claims, operation, resource) =
                asked.Add operation
                evaluator.CheckAsync(principals, claims, operation, resource)

            member _.CheckForRouteAsync(principals, claims, operation, resource) =
                asked.Add operation
                evaluator.CheckForRouteAsync(principals, claims, operation, resource)

            member _.CheckWithCallerVisibilityAsync(principals, claims, operation, resource, callerPrincipals) =
                asked.Add operation
                evaluator.CheckWithCallerVisibilityAsync(principals, claims, operation, resource, callerPrincipals)

            member _.ReadScopeAssignmentsAsync(resource, correlationId) = evaluator.ReadScopeAssignmentsAsync(resource, correlationId)
        }

    /// The grain factory the hub reaches through `Repository.CreateActorProxy` and `Branch.CreateActorProxy`, over the
    /// stored test repository, its current branch, and that branch's parent. Each stored Branch exists.
    let storedGrains () =
        let branchTurns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)

        let repository =
            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryActor> (fun methodInfo _ ->
                match methodInfo.Name with
                | "Get" -> box (Task.FromResult storedRepository)
                | name -> failwith $"Unexpected Repository call {name}.")

        let branch (id: BranchId) =
            let stored =
                if id = parentBranchId then
                    storedBranch parentBranchId Guid.Empty
                else
                    storedBranch branchId parentBranchId

            let grain =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult true)
                    | "Get" -> box (Task.FromResult stored)
                    | name -> failwith $"Unexpected Branch call {name}.")

            ActorTestHarness.turnGated<IGatedBranchActor> branchTurns (GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(id))) grain

        ActorTestHarness.grainFactory (fun grainInterface key ->
            if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor>
               && key = box repositoryId then
                box repository
            elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                box (branch (unbox<Guid> key))
            else
                failwith $"Unexpected grain {grainInterface.Name} {key}.")

    /// A hub instance serving one connection: its caller context carries `user`, an empty connection item bag, and an
    /// HTTP context whose services give `evaluator`; its groups and clients are the shared in-memory routing.
    let hubFor (server: InMemoryNotificationGroups) (connectionId: string) (user: ClaimsPrincipal) (evaluator: IGracePermissionEvaluator) =
        let services =
            ServiceCollection()
                .AddSingleton<IGracePermissionEvaluator>(evaluator)
                .BuildServiceProvider()

        let httpContext = DefaultHttpContext(RequestServices = services)
        let features = FeatureCollection()

        features.Set<IHttpContextFeature>(
            { new IHttpContextFeature with
                member _.HttpContext
                    with get () = httpContext :> HttpContext
                    and set (_: HttpContext) = ()
            }
        )

        let items = Dictionary<obj, obj>() :> IDictionary<obj, obj>

        let context =
            { new HubCallerContext() with
                member _.ConnectionId = connectionId
                member _.UserIdentifier = connectionId
                member _.User = user
                member _.Items = items
                member _.Features = features :> IFeatureCollection
                member _.ConnectionAborted = CancellationToken.None
                member _.Abort() = ()
            }

        let hub = new NotificationHub()
        hub.Context <- context
        hub.Groups <- server.Groups
        hub.Clients <- server.Clients
        hub

    /// Runs a hub registration and returns the message it was refused with, if any.
    let refusalOf (registration: unit -> Task) =
        task {
            try
                do! registration ()
                return None
            with
            | :? HubException as ex -> return Some ex.Message
        }

    /// A signed-in caller with repository read joins the repository group through `RegisterRepository` and receives the
    /// repository's automation events and catalog changes. A caller with no grant receives neither.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RegisterRepositoryAddsOnlyAReaderAndOnlyTheReaderReceivesRepositoryEvents() =
        task {
            let server = InMemoryNotificationGroups()
            let evaluator = evaluatorGrantingRepositoryReaderTo [ "repository-reader" ]
            use reader = hubFor server "reader" (signedIn "repository-reader") evaluator
            use noGrant = hubFor server "no-grant" (signedIn "no-grant-user") evaluator
            use publisher = hubFor server "publisher" (signedIn "publisher") evaluator
            let observed = ref (None, None)

            do!
                ActorTestHarness.withActorContext (storedGrains ()) (fun () ->
                    task {
                        let! readerRefusal = refusalOf (fun () -> reader.RegisterRepository repositoryId)
                        let! noGrantRefusal = refusalOf (fun () -> noGrant.RegisterRepository repositoryId)
                        observed.Value <- (readerRefusal, noGrantRefusal)
                    }
                    :> Task)

            let envelope =
                AutomationEventEnvelope.Create
                    AutomationEventType.PromotionSetApplied
                    (NodaTime.Instant.FromUnixTimeSeconds 0L)
                    "correlation"
                    ownerId
                    organizationId
                    repositoryId
                    "actor"
                    "{}"

            do! publisher.NotifyAutomationEvent envelope
            let clients () = server.Clients :> IHubClients<IGraceClientConnection>
            do! notifyLibraryCatalogChanged clients repositoryId Grace.Types.Library.OutcomeKind.Rejected
            do! notifyLibraryCatalogChanged clients (Guid.NewGuid()) Grace.Types.Library.OutcomeKind.Accepted
            do! notifyLibraryCatalogChanged clients repositoryId Grace.Types.Library.OutcomeKind.Accepted
            let readerRefusal, noGrantRefusal = observed.Value

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(readerRefusal, Is.EqualTo(None))
                    Assert.That(noGrantRefusal, Is.EqualTo(Some repositorySubscriptionRefusedMessage))
                    Assert.That(server.Members(repositoryGroupKey repositoryId), Is.EqualTo([ "reader" ]))

                    Assert.That(
                        server.Received "reader",
                        Is.EqualTo(
                            [
                                "NotifyAutomationEvent"
                                $"NotifyLibraryCatalogChanged/{repositoryId}"
                            ]
                        )
                    )

                    Assert.That(server.Received "no-grant", Is.Empty))
            )
        }

    /// `RegisterParentBranch` adds a connection to the parent-branch group only when that connection registered the
    /// child as its current branch and may read the parent's repository; only that connection receives the parent's
    /// saves. A connection with only a branch-scoped `BranchReader` grant on its current branch is refused by the real
    /// evaluator's repository read check, and a reader
    /// that never registered its current branch is refused without one.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RegisterParentBranchAddsOnlyAReaderOfItsOwnCurrentBranchAndOnlyItReceivesParentSaves() =
        task {
            let server = InMemoryNotificationGroups()
            let readerEvaluator = evaluatorGrantingRepositoryReaderTo [ "repository-reader" ]
            let branchOnlyAsked = ResizeArray<Operation>()
            // A real branch-scoped BranchReader grant on the current branch, which gives branch read but not repository read.
            let branchOnlyEvaluator =
                evaluatorGranting [ "branch-only-user", Scope.Branch(ownerId, organizationId, repositoryId, branchId), "BranchReader" ]
                |> recordingOperations branchOnlyAsked

            use reader = hubFor server "reader" (signedIn "repository-reader") readerEvaluator
            use branchOnly = hubFor server "branch-only" (signedIn "branch-only-user") branchOnlyEvaluator
            use unregistered = hubFor server "unregistered" (signedIn "repository-reader") readerEvaluator
            use publisher = hubFor server "publisher" (signedIn "publisher") readerEvaluator
            let observed = ref (None, None, None, None, None)

            do!
                ActorTestHarness.withActorContext (storedGrains ()) (fun () ->
                    task {
                        let! readerCurrent = refusalOf (fun () -> reader.RegisterCurrentBranch(repositoryId, branchId))
                        let! readerParent = refusalOf (fun () -> reader.RegisterParentBranch(branchId, parentBranchId))
                        let! branchOnlyCurrent = refusalOf (fun () -> branchOnly.RegisterCurrentBranch(repositoryId, branchId))
                        let! branchOnlyParent = refusalOf (fun () -> branchOnly.RegisterParentBranch(branchId, parentBranchId))
                        let! unregisteredParent = refusalOf (fun () -> unregistered.RegisterParentBranch(branchId, parentBranchId))
                        observed.Value <- (readerCurrent, readerParent, branchOnlyCurrent, branchOnlyParent, unregisteredParent)
                    }
                    :> Task)

            do! publisher.NotifyOnSave(BranchName "child", BranchName "parent", parentBranchId, Guid.NewGuid())
            let readerCurrent, readerParent, branchOnlyCurrent, branchOnlyParent, unregisteredParent = observed.Value

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(readerCurrent, Is.EqualTo(None))
                    Assert.That(readerParent, Is.EqualTo(None))
                    Assert.That(branchOnlyCurrent, Is.EqualTo(None))
                    Assert.That(branchOnlyParent, Is.EqualTo(Some parentBranchSubscriptionRefusedMessage))
                    Assert.That(unregisteredParent, Is.EqualTo(Some parentBranchSubscriptionRefusedMessage))

                    Assert.That(
                        List.ofSeq branchOnlyAsked,
                        Is.EqualTo([ BranchRead; RepositoryRead ]),
                        "The branch-only refusal came from the repository read check on the stored parent."
                    )

                    Assert.That(server.Members(parentBranchGroupKey parentBranchId), Is.EqualTo([ "reader" ]))
                    Assert.That(server.Received "reader", Is.EqualTo([ "NotifyOnSave" ]))
                    Assert.That(server.Received "branch-only", Is.Empty)
                    Assert.That(server.Received "unregistered", Is.Empty))
            )
        }
