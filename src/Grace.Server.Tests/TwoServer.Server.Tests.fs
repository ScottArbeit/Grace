namespace Grace.Server.PeerTests

open Aspire.Hosting.ApplicationModel
open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Server.Tests
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open Microsoft.AspNetCore.SignalR.Client
open Microsoft.AspNetCore.Http.Connections.Client
open Grace.Types.Reference
open System.Collections.Concurrent
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open Orleans.Runtime
open Orleans.Runtime.Placement
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Own both servers outside the shared integration namespace and its setup fixture.
[<TestFixture; NonParallelizable>]
type TwoServerTests() =
    let mutable owned: TestHostState option = None

    /// Run two independent deployments on the same Redis. Both must receive their own distinct marker.
    let verifyDeploymentIsolation (state: TestHostState) (ct: CancellationToken) =
        task {
            let endpoint = AspireTestHost.getRedisEndpoint state

            let connect () =
                new Grace.Server.RepositoryCounterRecentResult.RedisRepositoryCounterRecentResult(
                    endpoint.Host,
                    endpoint.Port,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
                )

            use connectionA = connect ()
            use connectionB = connect ()

            let settings topic =
                Some
                    {
                        FullyQualifiedNamespace = "example.servicebus.windows.net"
                        TopicName = topic
                        SubscriptionName = "server"
                        ConnectionString = ""
                        UseManagedIdentity = false
                    }

            let first = settings (Guid.NewGuid().ToString("N"))
            let second = settings (Guid.NewGuid().ToString("N"))
            let sendA = Grace.Server.Notification.NotificationRelay(connectionA)
            let sendB = Grace.Server.Notification.NotificationRelay(connectionB)
            let readA = Grace.Server.Notification.NotificationRelay(connectionB)
            let readB = Grace.Server.Notification.NotificationRelay(connectionA)
            let observedA, observedB = ConcurrentQueue<Guid>(), ConcurrentQueue<Guid>()

            let record (observed: ConcurrentQueue<Guid>) message =
                task {
                    match message with
                    | Grace.Server.Notification.LiveNotification.Catalog id -> observed.Enqueue id
                    | _ -> ()
                }

            do! sendA.Start(first, record observedA)
            do! sendB.Start(second, record observedB)
            do! readA.Start(first, record observedA)
            do! readB.Start(second, record observedB)
            let a, b = Guid.NewGuid(), Guid.NewGuid()
            do! sendA.Publish(Grace.Server.Notification.LiveNotification.Catalog a)
            do! sendB.Publish(Grace.Server.Notification.LiveNotification.Catalog b)
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(ct)
            deadline.CancelAfter(TimeSpan.FromSeconds 10.)

            while observedA.IsEmpty || observedB.IsEmpty do
                do! Task.Delay(50, deadline.Token)

            do! Task.Delay(500, ct)

            for relay in [ sendA; sendB; readA; readB ] do
                do! relay.Stop()

            Assert.That(observedA.ToArray(), Is.EqualTo([| a |]))
            Assert.That(observedB.ToArray(), Is.EqualTo([| b |]))
        }

    /// Wait for both servers to resubscribe after Redis restarts. Health alone says nothing about subscriptions.
    let waitForSubscriptions (state: TestHostState) ct =
        task {
            let endpoint = AspireTestHost.getRedisEndpoint state
            let settings = Grace.Server.RepositoryCounterRecentResult.configurationForEndpoint endpoint.Host endpoint.Port
            let! redis = StackExchange.Redis.ConnectionMultiplexer.ConnectAsync settings
            use connection = redis
            let server = connection.GetServer(endpoint.Host, endpoint.Port)
            let ns = Azure.Messaging.ServiceBus.ServiceBusConnectionStringProperties.Parse(state.ServiceBusConnectionString).Endpoint.Host
            let channel = Grace.Server.Notification.notificationChannel ns state.ServiceBusTopic state.ServiceBusServerSubscription
            let mutable count = 0L
            let until = DateTime.UtcNow.AddSeconds 60.

            while count < 2L && DateTime.UtcNow < until do
                let! subscribers = server.SubscriptionSubscriberCountAsync(channel)
                count <- int64 subscribers

                if count < 2L then
                    do! Task.Delay(250, (ct: CancellationToken))

            Assert.That(count, Is.EqualTo(2L), "Both servers must have resubscribed")
        }

    /// Dispose the dedicated pair even when a placement or restart assertion fails.
    [<TearDown>]
    member _.Stop() =
        task {
            match owned with
            | None -> ()
            | Some state ->
                owned <- None
                do! AspireTestHost.stopIsolatedAsync state
        }

    /// Track an exact Owner activation through loss of the peer and a read on the survivor.
    [<Test; Explicit("Starts a dedicated pair of Grace servers.")>]
    member _.PeerRestartKeepsPrimaryServing() =
        task {
            let user = Guid.NewGuid().ToString()
            let! state = AspireTestHost.startPairAsync user
            owned <- Some state
            state.Client.DefaultRequestHeaders.Add("x-grace-user-id", user)
            let commands = state.App.Services.GetRequiredService<ResourceCommandService>()
            let notifications = state.App.Services.GetRequiredService<ResourceNotificationService>()
            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 5.)
            let ct = deadline.Token
            let! address, peerPort = AspireTestHost.readyPeerAsync state ct
            Assert.That(address.Port, Is.Not.EqualTo(state.Client.BaseAddress.Port))
            use peer = PublishedAnswerCheck.CreateClient address
            peer.DefaultRequestHeaders.Add("x-grace-user-id", user)

            /// Read through the primary's HTTP route, which calls IOwnerActor.Get.
            let read (id: Guid, name: string) =
                task {
                    use timeout = CancellationTokenSource.CreateLinkedTokenSource(ct)
                    timeout.CancelAfter(TimeSpan.FromSeconds 15.)
                    let request = Parameters.Owner.GetOwnerParameters()
                    request.OwnerId <- string id
                    request.CorrelationId <- generateCorrelationId ()
                    use body = createJsonContent request
                    use! response = state.Client.PostAsync("/owner/get", body, timeout.Token)
                    response.EnsureSuccessStatusCode() |> ignore
                    let! result = deserializeContent<GraceReturnValue<Owner.OwnerDto>> response
                    Assert.That(result.ReturnValue.OwnerId, Is.EqualTo(id))
                    Assert.That(result.ReturnValue.OwnerName, Is.EqualTo(name))
                    TestContext.Progress.WriteLine($"Primary read Owner {id} ({request.CorrelationId})")
                }

            /// Only the peer receives lifecycle commands.
            let command name =
                task {
                    let! result = commands.ExecuteCommandAsync("grace-server-peer", name, ct)
                    Assert.That(result.Success, Is.True, result.Message)
                }

            do!
                AspireTestHost.OrleansClient.withPrimaryAsync state (fun primaryPort client ->
                    task {
                        let management = client.GetGrain<IManagementGrain>(0L)

                        /// Wait for exactly the requested active generations.
                        let waitForPorts expected =
                            task {
                                let mutable active = Map.empty

                                while (active |> Map.keys |> Set.ofSeq) <> expected do
                                    let! hosts = management.GetHosts(true).WaitAsync(ct)

                                    active <- hosts.Keys |> Seq.map (fun silo -> silo.Endpoint.Port, silo) |> Map.ofSeq

                                    Assert.That(active.Count, Is.EqualTo(hosts.Count))

                                    if (active |> Map.keys |> Set.ofSeq) <> expected then
                                        do! Task.Delay(500, ct)

                                TestContext.Progress.WriteLine($"Active silos {active}")
                                return active
                            }

                        /// Locate the exact typed grain reference, never an aggregate activation count.
                        let placement (id: Guid, _) (silos: SiloAddress array) =
                            task {
                                let grain = client.GetGrain<IOwnerActor>(id).GetGrainId()

                                let! stats = management.GetDetailedGrainStatistics(null, silos).WaitAsync(ct)

                                let found = stats |> Array.filter (fun row -> row.GrainId = grain) |> Array.exactlyOne

                                TestContext.Progress.WriteLine($"Owner {id} grain {grain} on {found.SiloAddress}")
                                return found.SiloAddress
                            }

                        Assert.That(peerPort, Is.Not.EqualTo(primaryPort))
                        let both = set [ primaryPort; peerPort ]
                        let! before = waitForPorts both
                        let primary, secondary = before[primaryPort], before[peerPort]
                        let mutable candidate = None
                        let mutable attempts = 0

                        while candidate.IsNone && attempts < 16 do
                            attempts <- attempts + 1
                            let id = Guid.NewGuid()
                            let name = "TestOwner" + id.ToString("N").Substring(0, 12)
                            let request = Parameters.Owner.CreateOwnerParameters()
                            request.OwnerId <- string id
                            request.OwnerName <- name
                            request.CorrelationId <- generateCorrelationId ()
                            use body = createJsonContent request
                            use! response = peer.PostAsync("/owner/create", body, ct)
                            response.EnsureSuccessStatusCode() |> ignore
                            do! read (id, name)
                            let! actual = placement (id, name) [| primary; secondary |]

                            if actual = secondary then
                                candidate <- Some(id, name)

                        let owner =
                            candidate
                            |> Option.defaultWith (fun () -> failwith "No tested Owner was active on the peer after 16 creates.")

                        do! command KnownResourceCommands.StopCommand

                        let! _ =
                            notifications.WaitForResourceAsync(
                                "grace-server-peer",
                                [|
                                    KnownResourceStates.Exited
                                    KnownResourceStates.Finished
                                    KnownResourceStates.NotStarted
                                |],
                                ct
                            )

                        let! alone = waitForPorts (Set.singleton primaryPort)
                        Assert.That(alone[primaryPort], Is.EqualTo(primary))
                        do! read owner
                        let! recovered = placement owner [| primary |]
                        Assert.That(recovered, Is.EqualTo(primary))
                        do! command KnownResourceCommands.StartCommand
                        do! read owner
                        let! restarted = AspireTestHost.readyPeerAsync state ct
                        Assert.That(restarted, Is.EqualTo((address, peerPort)))
                        let! after = waitForPorts both
                        Assert.That(after[primaryPort], Is.EqualTo(primary))
                        Assert.That(after[peerPort], Is.Not.EqualTo(secondary))
                        do! read owner
                    })
        }

    /// Two repositories' Branch, RepositoryPermission and PromotionSet grains load and save on the peer, for requests that
    /// only the primary receives, and each repository's state stays in its own partition. Each PromotionSet is blocked,
    /// and its full conflict report is the same after the peer loads it.
    [<Test; Explicit("Starts a dedicated pair of Grace servers.")>]
    member _.PeerLoadsAndSavesRepositoryStateInItsOwnPartition() =
        task {
            let user = Guid.NewGuid().ToString()
            let! state = AspireTestHost.startPairAsync user
            owned <- Some state
            state.Client.DefaultRequestHeaders.Add("x-grace-user-id", user)
            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 8.)
            let ct = deadline.Token
            let! _, peerPort = AspireTestHost.readyPeerAsync state ct

            /// Send one request to the primary.
            let send (path: string) parameters =
                task {
                    use body = createJsonContent parameters
                    use! response = state.Client.PostAsync(path, body, ct)
                    let! content = response.Content.ReadAsStringAsync ct
                    return response.StatusCode, content
                }

            /// Send one request to the primary and require success.
            let post path parameters =
                task {
                    let! status, content = send path parameters
                    Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{path}: {content}")
                    return content
                }

            let ownerId, organizationId = Guid.NewGuid(), Guid.NewGuid()

            let! _ =
                post
                    "/owner/create"
                    (Parameters.Owner.CreateOwnerParameters(
                        OwnerId = string ownerId,
                        OwnerName = $"PeerOwner{ownerId:N}"[..20],
                        CorrelationId = generateCorrelationId ()
                    ))

            let! _ =
                post
                    "/organization/create"
                    (Parameters.Organization.CreateOrganizationParameters(
                        OwnerId = string ownerId,
                        OrganizationId = string organizationId,
                        OrganizationName = $"PeerOrg{organizationId:N}"[..20],
                        CorrelationId = generateCorrelationId ()
                    ))

            let getBranch (repositoryId: Guid) =
                task {
                    let! content =
                        post
                            "/branch/get"
                            (Parameters.Branch.GetBranchParameters(
                                OwnerId = string ownerId,
                                OrganizationId = string organizationId,
                                RepositoryId = string repositoryId,
                                BranchName = Constants.InitialBranchName,
                                CorrelationId = generateCorrelationId ()
                            ))

                    let branch = (deserialize<GraceReturnValue<Branch.BranchDto>> content).ReturnValue

                    Assert.That(branch.RepositoryId, Is.EqualTo repositoryId)
                    return branch
                }

            let setSaveEnabled (repositoryId: Guid) (branchId: Guid) enabled =
                post
                    "/branch/enableSave"
                    (Parameters.Branch.EnableFeatureParameters(
                        OwnerId = string ownerId,
                        OrganizationId = string organizationId,
                        RepositoryId = string repositoryId,
                        BranchId = string branchId,
                        Enabled = enabled,
                        CorrelationId = generateCorrelationId ()
                    ))

            let addPathPermission (repositoryId: Guid) path =
                let parameters =
                    Parameters.Access.UpsertPathPermissionParameters(
                        OwnerId = string ownerId,
                        OrganizationId = string organizationId,
                        RepositoryId = string repositoryId,
                        Path = path,
                        CorrelationId = generateCorrelationId ()
                    )

                parameters.ClaimPermissions.Add(Parameters.Access.ClaimPermissionParameters(Claim = "engineering", DirectoryPermission = "Modify"))
                post "/authorize/upsert-path-permission" parameters

            let listPathPermissions (repositoryId: Guid) =
                post
                    "/authorize/list-path-permissions"
                    (Parameters.Access.ListPathPermissionsParameters(
                        OwnerId = string ownerId,
                        OrganizationId = string organizationId,
                        RepositoryId = string repositoryId,
                        CorrelationId = generateCorrelationId ()
                    ))

            /// Create a PromotionSet that its repository's policy blocks: its Promotion and the target Branch each add
            /// conflict.txt with different content. The shared helpers read their client and owner from Services.
            let createBlockedPromotionSet (repositoryId: Guid) =
                task {
                    let repository = string repositoryId
                    let! target, pointer, _, _ = BranchServerTestHelpers.conflictingPromotionAsync repository ct
                    let promotionSetId = Guid.NewGuid()

                    let! _ =
                        post
                            "/promotion-set/create"
                            (Parameters.PromotionSet.CreatePromotionSetParameters(
                                OwnerId = string ownerId,
                                OrganizationId = string organizationId,
                                RepositoryId = repository,
                                PromotionSetId = string promotionSetId,
                                TargetBranchId = string target.BranchId,
                                CorrelationId = generateCorrelationId ()
                            ))

                    let! status, content =
                        send
                            "/promotion-set/update-input-promotions"
                            (Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters(
                                OwnerId = string ownerId,
                                OrganizationId = string organizationId,
                                RepositoryId = repository,
                                PromotionSetId = string promotionSetId,
                                PromotionPointers = [ pointer ],
                                CorrelationId = generateCorrelationId ()
                            ))

                    Assert.That(status, Is.EqualTo HttpStatusCode.BadRequest, content)
                    return promotionSetId
                }

            /// Read a blocked PromotionSet's full conflict report, as JSON.
            let inspectConflicts (promotionSetIds: Map<Guid, Guid>) (repositoryId: Guid) =
                task {
                    let! content =
                        post
                            "/promotion-set/get"
                            (Parameters.PromotionSet.GetPromotionSetParameters(
                                OwnerId = string ownerId,
                                OrganizationId = string organizationId,
                                RepositoryId = string repositoryId,
                                PromotionSetId = string promotionSetIds[repositoryId],
                                ConflictInspection = Some { BlockedCorrelationId = String.Empty; Offset = 0; PageSize = 10; Path = String.Empty },
                                CorrelationId = generateCorrelationId ()
                            ))

                    use document = JsonDocument.Parse content

                    let report = document.RootElement.GetProperty("Properties").GetProperty("ConflictInspection").GetRawText()

                    let inspection = deserialize<PromotionSet.ConflictInspection> report
                    Assert.That(inspection.PromotionSetId, Is.EqualTo promotionSetIds[repositoryId])
                    Assert.That(inspection.Complete, Is.True, report)

                    Assert.That(inspection.Entries |> List.map (fun entry -> string entry.RelativePath), Is.EqualTo [ "conflict.txt" ])

                    return inspection.BlockedCorrelationId, report
                }

            /// Recompute a blocked PromotionSet, which blocks it again and saves that under the correlation ID it returns.
            let recompute (promotionSetIds: Map<Guid, Guid>) (repositoryId: Guid) =
                task {
                    let! status, content =
                        send
                            "/promotion-set/recompute"
                            (Parameters.PromotionSet.RecomputePromotionSetParameters(
                                OwnerId = string ownerId,
                                OrganizationId = string organizationId,
                                RepositoryId = string repositoryId,
                                PromotionSetId = string promotionSetIds[repositoryId],
                                Reason = "two-server test",
                                CorrelationId = generateCorrelationId ()
                            ))

                    Assert.That(status, Is.EqualTo HttpStatusCode.BadRequest, content)
                    return (deserialize<GraceError> content).CorrelationId
                }

            /// Run one step for both repositories at the same time.
            let both (step: Guid -> Task<'T>) (repositories: Guid array) = repositories |> Array.map step |> Task.WhenAll

            // Orleans puts a new grain on the calling silo unless that silo is clearly busier, and reloads a grain where it
            // was first placed. So fill the primary with grains that save nothing before creating the repositories.
            do!
                AspireTestHost.OrleansClient.withPrimaryAsync state (fun primaryPort client ->
                    task {
                        let! hosts = client.GetGrain<IManagementGrain>(0L).GetHosts(true).WaitAsync(ct)

                        let primary = hosts.Keys |> Seq.find (fun silo -> silo.Endpoint.Port = primaryPort)

                        RequestContext.Set(IPlacementDirector.PlacementHintKey, primary)

                        let! _ =
                            [|
                                for index in 1..2000 -> client.GetGrain<IBranchNameActor>($"filler-{index}").GetBranchId(generateCorrelationId ())
                            |]
                            |> Task.WhenAll

                        // Silos share their activation counts once a second.
                        do! Task.Delay(3000, ct)
                    })

            let repositories = [| Guid.NewGuid(); Guid.NewGuid() |]

            let! _ =
                repositories
                |> both (fun repositoryId ->
                    post
                        "/repository/create"
                        (Parameters.Repository.CreateRepositoryParameters(
                            OwnerId = string ownerId,
                            OrganizationId = string organizationId,
                            RepositoryId = string repositoryId,
                            RepositoryName = $"PeerRepo{repositoryId:N}"[..20],
                            CorrelationId = generateCorrelationId ()
                        )))

            let! created = repositories |> both getBranch

            let branchIds =
                Array.zip repositories (created |> Array.map (fun branch -> branch.BranchId))
                |> Map.ofArray

            let permissionPath (repositoryId: Guid) round = $"/peer/{repositoryId:N}/{round}"

            let! _ =
                repositories
                |> both (fun repositoryId -> addPathPermission repositoryId (permissionPath repositoryId 0))

            let shared = Services.Client, Services.ownerId, Services.organizationId
            Services.Client <- state.Client
            Services.ownerId <- string ownerId
            Services.organizationId <- string organizationId

            let! promotionSetIds =
                task {
                    try
                        let! created = repositories |> both createBlockedPromotionSet
                        return Array.zip repositories created |> Map.ofArray
                    finally
                        let client, owner, organization = shared
                        Services.Client <- client
                        Services.ownerId <- owner
                        Services.organizationId <- organization
                }

            let! initialReports = repositories |> both (inspectConflicts promotionSetIds)

            do!
                AspireTestHost.OrleansClient.withPrimaryAsync state (fun _ client ->
                    task {
                        let management = client.GetGrain<IManagementGrain>(0L)

                        let grains =
                            [|
                                for repositoryId in repositories do
                                    client.GetGrain<IBranchActor>(branchIds[repositoryId]) :> IAddressable
                                    client.GetGrain<IRepositoryPermissionActor>(string repositoryId) :> IAddressable
                                    client.GetGrain<IPromotionSetActor>(promotionSetIds[repositoryId]) :> IAddressable
                            |]

                        /// The next request loads each grain from storage on whichever silo Orleans picks.
                        let deactivateAll () =
                            grains
                            |> Array.map (fun grain -> grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle().AsTask())
                            |> Task.WhenAll

                        /// The grains whose activation is on the peer now.
                        let onPeer () =
                            task {
                                let ids = grains |> Array.map (fun grain -> grain.GetGrainId()) |> HashSet

                                let! statistics = management.GetDetailedGrainStatistics().WaitAsync(ct)

                                return
                                    statistics
                                    |> Array.filter (fun row -> ids.Contains row.GrainId && row.SiloAddress.Endpoint.Port = peerPort)
                                    |> Array.map (fun row -> row.GrainId)
                            }

                        // Both main Branches start the same, so this changes each one.
                        let saveEnabled = not created[0].SaveEnabled

                        // Load each grain, then save it where it loaded.
                        do! deactivateAll ()
                        let! _ = repositories |> both getBranch
                        let! _ = repositories |> both listPathPermissions

                        let! reloaded = repositories |> both (inspectConflicts promotionSetIds)

                        Assert.That(reloaded, Is.EqualTo initialReports)
                        let! loaded = onPeer ()
                        Assert.That(loaded.Length, Is.EqualTo grains.Length, "Every grain must load on the peer.")

                        let! _ =
                            repositories
                            |> both (fun repositoryId -> setSaveEnabled repositoryId branchIds[repositoryId] saveEnabled)

                        let! _ =
                            repositories
                            |> both (fun repositoryId -> addPathPermission repositoryId (permissionPath repositoryId 1))

                        let! recomputed = repositories |> both (recompute promotionSetIds)

                        // Read the saves back from storage.
                        do! deactivateAll ()
                        let! branches = repositories |> both getBranch
                        let! permissions = repositories |> both listPathPermissions

                        let! saved = repositories |> both (inspectConflicts promotionSetIds)

                        for index in 0 .. repositories.Length - 1 do
                            let other = repositories[1 - index]
                            Assert.That(branches[index].BranchId, Is.EqualTo branchIds[repositories[index]])
                            Assert.That(branches[index].SaveEnabled, Is.EqualTo saveEnabled)
                            Assert.That(permissions[index], Does.Contain(permissionPath repositories[index] 1))
                            Assert.That(permissions[index], Does.Not.Contain(other.ToString("N")))

                        Assert.That(saved |> Array.map fst, Is.EqualTo recomputed)
                    })

            use cosmos = AspireTestHost.createCosmosClient state
            let container = cosmos.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            /// Every partition holding a document for one grain.
            let partitions (stateName: string) (key: string) =
                task {
                    let query =
                        QueryDefinition("SELECT VALUE c.PartitionKey FROM c WHERE c.PartitionKey2 = @state AND c.PartitionKey3 = @key")
                            .WithParameter("@state", stateName)
                            .WithParameter("@key", key)

                    use iterator = container.GetItemQueryIterator<string>(query)
                    let found = ResizeArray<string>()

                    while iterator.HasMoreResults do
                        let! page = iterator.ReadNextAsync ct
                        found.AddRange page

                    return found.ToArray()
                }

            for repositoryId in repositories do
                let! branch = partitions StateName.Branch (branchIds[repositoryId].ToString("N"))
                let! permission = partitions StateName.RepositoryPermission (string repositoryId)
                Assert.That(branch, Is.EqualTo [| string repositoryId |])
                let! promotionSet = partitions StateName.PromotionSet (promotionSetIds[repositoryId].ToString("N"))
                Assert.That(permission, Is.EqualTo [| string repositoryId |])
                Assert.That(promotionSet, Is.EqualTo [| string repositoryId |])
        }

    /// Verify distinct Watch deliveries and continued writes across a Redis outage on the dedicated pair.
    [<TestCase(true, TestName = "CrossServerCommitDelivery");
      TestCase(false, TestName = "SingleServerWithoutRedis");
      Explicit("Starts a dedicated Aspire application.")>]
    member _.CrossServerCommitDelivery(pair: bool) =
        task {
            let user = Guid.NewGuid().ToString()

            let! state =
                if pair then
                    AspireTestHost.startPairAsync user
                else
                    AspireTestHost.startWithoutRedisAsync user

            owned <- Some state
            state.Client.DefaultRequestHeaders.Add("x-grace-user-id", user)
            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 8.)
            let ct = deadline.Token

            let! address, _ =
                if pair then
                    AspireTestHost.readyPeerAsync state ct
                else
                    Task.FromResult(state.Client.BaseAddress, 0)

            /// Send one request to the primary.
            let send (path: string) parameters =
                task {
                    use body = createJsonContent parameters
                    use! response = state.Client.PostAsync(path, body, ct)
                    let! content = response.Content.ReadAsStringAsync ct
                    return response.StatusCode, content
                }

            /// Send one request to the primary and require success.
            let post path parameters =
                task {
                    let! status, content = send path parameters
                    Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{path}: {content}")
                    return content
                }

            let ownerId, organizationId = Guid.NewGuid(), Guid.NewGuid()

            let! _ =
                post
                    "/owner/create"
                    (Parameters.Owner.CreateOwnerParameters(
                        OwnerId = string ownerId,
                        OwnerName = $"PeerOwner{ownerId:N}"[..20],
                        CorrelationId = generateCorrelationId ()
                    ))

            let! _ =
                post
                    "/organization/create"
                    (Parameters.Organization.CreateOrganizationParameters(
                        OwnerId = string ownerId,
                        OrganizationId = string organizationId,
                        OrganizationName = $"PeerOrg{organizationId:N}"[..20],
                        CorrelationId = generateCorrelationId ()
                    ))

            let id = Guid.NewGuid()
            let repository = string id

            let! _ =
                post
                    "/repository/create"
                    (Parameters.Repository.CreateRepositoryParameters(
                        OwnerId = string ownerId,
                        OrganizationId = string organizationId,
                        RepositoryId = repository,
                        RepositoryName = $"Notify{id:N}"[..20],
                        CorrelationId = generateCorrelationId ()
                    ))

            let previous = Services.Client, Services.ownerId, Services.organizationId
            Services.Client <- state.Client
            Services.ownerId <- string ownerId
            Services.organizationId <- string organizationId

            try
                let! mainId = BranchServerTestHelpers.stagingBranchId repository
                let! main = BranchServerTestHelpers.getBranchAsync repository mainId
                let! branch = BranchServerTestHelpers.createBranchAsync repository main $"Watch{id:N}"
                let! root = BranchServerTestHelpers.saveRootWithFilesAsync repository []

                let connection (uri: Uri) =
                    HubConnectionBuilder()
                        .WithUrl(Uri(uri, "/notifications"), fun (options: HttpConnectionOptions) -> options.Headers.Add("x-grace-user-id", user))
                        .AddJsonProtocol(fun options -> options.PayloadSerializerOptions <- Constants.JsonSerializerOptions)
                        .Build()

                use first = connection state.Client.BaseAddress
                use second = connection address

                let observe (hub: HubConnection) (received: ConcurrentQueue<Guid>) =
                    hub.On<CurrentBranchReferenceNotification>(
                        "NotifyCurrentBranchReference",
                        Action<CurrentBranchReferenceNotification>(fun p ->
                            if p.ReferenceType = ReferenceType.Commit then
                                received.Enqueue p.ReferenceId)
                    )

                let a, b = ConcurrentQueue<Guid>(), ConcurrentQueue<Guid>()
                use subA = observe first a
                use subB = observe second b

                for hub in [ first; second ] do
                    do! hub.StartAsync ct
                    do! hub.InvokeAsync("RegisterCurrentBranch", id, branch.BranchId, ct)

                let expected = ResizeArray<Guid>()

                let commit () =
                    task {
                        let! reference = BranchServerTestHelpers.createRootReferenceAsync repository "/branch/commit" branch root
                        expected.Add reference
                    }

                let verify () =
                    task {
                        let until = DateTime.UtcNow.AddSeconds 60.

                        while (a.Count < expected.Count || b.Count < expected.Count)
                              && DateTime.UtcNow < until do
                            do! Task.Delay(200, ct)

                        do! Task.Delay(1500, ct)

                        for received in [ a; b ] do
                            Assert.That(received.ToArray(), Is.EquivalentTo(expected.ToArray()))

                        TestContext.Progress.WriteLine($"Both clients received {expected.Count} distinct Commits")
                    }

                for _ in 1..10 do
                    do! commit ()

                do! verify ()

                if pair then
                    do! verifyDeploymentIsolation state ct
                    let commands = state.App.Services.GetRequiredService<ResourceCommandService>()
                    let notifications = state.App.Services.GetRequiredService<ResourceNotificationService>()

                    let command name =
                        task {
                            let! result = commands.ExecuteCommandAsync("redis", name, ct)
                            Assert.That(result.Success, Is.True, result.Message)
                        }

                    do! command KnownResourceCommands.StopCommand

                    let! _ =
                        notifications.WaitForResourceAsync(
                            "redis",
                            [|
                                KnownResourceStates.Exited
                                KnownResourceStates.Finished
                                KnownResourceStates.NotStarted
                            |],
                            ct
                        )

                    let! offline = BranchServerTestHelpers.createRootReferenceAsync repository "/branch/commit" branch root
                    let until = DateTime.UtcNow.AddSeconds 60.

                    while a.Count + b.Count = 20 && DateTime.UtcNow < until do
                        do! Task.Delay(200, ct)

                    Assert.That(Array.append (a.ToArray()) (b.ToArray()) |> Array.filter ((=) offline), Has.Length.EqualTo(1))
                    let! file = BranchServerTestHelpers.uploadTextFileAsync repository "outage.txt" "offline"
                    let! _ = BranchServerTestHelpers.createBasedPromotionAsync repository "Offline" [] [ file ]

                    let! _ =
                        post
                            "/branch/save"
                            (Parameters.Branch.CreateReferenceParameters(
                                OwnerId = string ownerId,
                                OrganizationId = string organizationId,
                                RepositoryId = repository,
                                BranchId = string branch.BranchId,
                                ReferenceId = Guid.NewGuid(),
                                DirectoryVersionId = root.DirectoryVersionId,
                                Sha256Hash = root.Sha256Hash,
                                Blake3Hash = root.Blake3Hash,
                                Message = "offline",
                                CorrelationId = generateCorrelationId ()
                            ))

                    a.Clear()
                    b.Clear()
                    expected.Clear()
                    do! command KnownResourceCommands.StartCommand
                    let! _ = notifications.WaitForResourceHealthyAsync("redis", ct)
                    do! waitForSubscriptions state ct
                    do! commit ()
                    do! verify ()
            finally
                let client, owner, org = previous
                Services.Client <- client
                Services.ownerId <- owner
                Services.organizationId <- org
        }
