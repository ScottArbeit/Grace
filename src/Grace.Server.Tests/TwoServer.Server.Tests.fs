namespace Grace.Server.PeerTests

open Aspire.Hosting.ApplicationModel
open Grace.Actors.Interfaces
open Grace.Server.Tests
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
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
