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
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open Orleans.Runtime
open Orleans.Runtime.Placement
open System
open System.Collections.Generic
open System.Net.Http
open System.Threading
open System.Threading.Tasks

/// Own both servers outside the shared integration namespace and its setup fixture.
[<TestFixture; NonParallelizable>]
type TwoServerTests() =
    let mutable owned: TestHostState option = None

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
            use peer = new HttpClient(BaseAddress = address)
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

                                    active <-
                                        hosts.Keys
                                        |> Seq.map (fun silo -> silo.Endpoint.Port, silo)
                                        |> Map.ofSeq

                                    Assert.That(active.Count, Is.EqualTo(hosts.Count))
                                    if (active |> Map.keys |> Set.ofSeq) <> expected then do! Task.Delay(500, ct)

                                TestContext.Progress.WriteLine($"Active silos {active}")
                                return active
                            }

                        /// Locate the exact typed grain reference, never an aggregate activation count.
                        let placement (id: Guid, _) (silos: SiloAddress array) =
                            task {
                                let grain = client.GetGrain<IOwnerActor>(id).GetGrainId()

                                let! stats =
                                    management
                                        .GetDetailedGrainStatistics(null, silos)
                                        .WaitAsync(ct)

                                let found =
                                    stats
                                    |> Array.filter (fun row -> row.GrainId = grain)
                                    |> Array.exactlyOne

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
                            if actual = secondary then candidate <- Some(id, name)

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

    /// Two repositories' Branch and RepositoryPermission grains load and save on the peer, for requests that only the
    /// primary receives, and each repository's state stays in its own partition.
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

            /// Send one request to the primary and require success.
            let post (path: string) parameters =
                task {
                    use body = createJsonContent parameters
                    use! response = state.Client.PostAsync(path, body, ct)
                    let! content = response.Content.ReadAsStringAsync ct
                    Assert.That(response.IsSuccessStatusCode, Is.True, $"{path}: {int response.StatusCode} {content}")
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

                    let branch =
                        (deserialize<GraceReturnValue<Branch.BranchDto>> content)
                            .ReturnValue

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

            /// Run one step for both repositories at the same time.
            let both (step: Guid -> Task<'T>) (repositories: Guid array) = repositories |> Array.map step |> Task.WhenAll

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
                Array.zip
                    repositories
                    (created
                     |> Array.map (fun branch -> branch.BranchId))
                |> Map.ofArray

            let permissionPath (repositoryId: Guid) round = $"/peer/{repositoryId:N}/{round}"

            let! _ =
                repositories
                |> both (fun repositoryId -> addPathPermission repositoryId (permissionPath repositoryId 0))

            do!
                AspireTestHost.OrleansClient.withPrimaryAsync state (fun primaryPort client ->
                    task {
                        let management = client.GetGrain<IManagementGrain>(0L)

                        let grains =
                            [|
                                for repositoryId in repositories do
                                    client.GetGrain<IBranchActor>(branchIds[repositoryId]) :> IAddressable
                                    client.GetGrain<IRepositoryPermissionActor>(string repositoryId) :> IAddressable
                            |]

                        /// The next request loads each grain from storage on whichever silo Orleans picks.
                        let deactivateAll () =
                            grains
                            |> Array.map (fun grain ->
                                grain
                                    .AsReference<IGrainManagementExtension>()
                                    .DeactivateOnIdle()
                                    .AsTask())
                            |> Task.WhenAll

                        /// The grains whose activation is on the peer now.
                        let onPeer () =
                            task {
                                let ids =
                                    grains
                                    |> Array.map (fun grain -> grain.GetGrainId())
                                    |> HashSet

                                let! statistics =
                                    management
                                        .GetDetailedGrainStatistics()
                                        .WaitAsync(ct)

                                return
                                    statistics
                                    |> Array.filter (fun row ->
                                        ids.Contains row.GrainId
                                        && row.SiloAddress.Endpoint.Port = peerPort)
                                    |> Array.map (fun row -> row.GrainId)
                            }

                        /// Orleans prefers the calling silo unless it is clearly busier, so fill the primary with grains
                        /// that save nothing. Later activations then go to the peer.
                        let fillPrimary () =
                            task {
                                let! hosts = management.GetHosts(true).WaitAsync(ct)

                                let primary =
                                    hosts.Keys
                                    |> Seq.find (fun silo -> silo.Endpoint.Port = primaryPort)

                                RequestContext.Set(IPlacementDirector.PlacementHintKey, primary)

                                let! _ =
                                    [|
                                        for index in 1..2000 ->
                                            client
                                                .GetGrain<IBranchNameActor>($"filler-{index}")
                                                .GetBranchId(generateCorrelationId ())
                                    |]
                                    |> Task.WhenAll

                                return ()
                            }

                        do! fillPrimary ()
                        let savedOnPeer = HashSet<GrainId>()
                        let mutable round = 0

                        while savedOnPeer.Count < grains.Length && round < 30 do
                            round <- round + 1
                            let current = round
                            do! deactivateAll ()

                            // Load each grain, then save it where it loaded.
                            let! _ = repositories |> both getBranch
                            let! _ = repositories |> both listPathPermissions
                            let! loaded = onPeer ()

                            let! _ =
                                repositories
                                |> both (fun repositoryId -> setSaveEnabled repositoryId branchIds[repositoryId] (current % 2 = 0))

                            let! _ =
                                repositories
                                |> both (fun repositoryId -> addPathPermission repositoryId (permissionPath repositoryId current))

                            // Read the saves back from storage.
                            do! deactivateAll ()
                            let! branches = repositories |> both getBranch
                            let! permissions = repositories |> both listPathPermissions

                            for index in 0 .. repositories.Length - 1 do
                                let other = repositories[1 - index]
                                Assert.That(branches[index].BranchId, Is.EqualTo branchIds[repositories[index]])
                                Assert.That(branches[index].SaveEnabled, Is.EqualTo((current % 2 = 0)))
                                Assert.That(permissions[index], Does.Contain(permissionPath repositories[index] current))
                                Assert.That(permissions[index], Does.Not.Contain(other.ToString("N")))

                            savedOnPeer.UnionWith loaded

                        TestContext.Progress.WriteLine($"{savedOnPeer.Count} of {grains.Length} grains loaded and saved on the peer in {round} rounds.")
                        Assert.That(savedOnPeer.Count, Is.EqualTo grains.Length, "Every grain must load and save on the peer at least once.")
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
                let! branch = partitions StateName.Branch (branchIds[ repositoryId ].ToString("N"))
                let! permission = partitions StateName.RepositoryPermission (string repositoryId)
                Assert.That(branch, Is.EqualTo [| string repositoryId |])
                Assert.That(permission, Is.EqualTo [| string repositoryId |])
        }
