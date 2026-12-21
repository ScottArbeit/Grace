namespace Grace.Server.Tests

open Aspire.Hosting.ApplicationModel
open Grace.Shared.Utilities
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Net.Http
open System.Threading
open System.Threading.Tasks

/// Verifies a peer restart without issuing commands against the shared primary.
[<NonParallelizable>]
module TwoServerTests =
    /// Exercise the two real HTTP listeners and identify each Orleans incarnation by its advertised address.
    [<Test; Explicit("Requires GRACE_TEST_TWO_SERVERS=1 in a dedicated hosted run.")>]
    let PeerRestartKeepsPrimaryServing () =
        task {
            let state = Services.HostState.Value
            let app = state.App
            let commands = app.Services.GetRequiredService<ResourceCommandService>()
            let notifications = app.Services.GetRequiredService<ResourceNotificationService>()
            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 5.)
            let ct = deadline.Token
            let! primaryPort, peerPort, file = AspireTestHost.peerEndpointsAsync state
            let mutable address = tryReadListenAddress file

            while address.IsNone do
                do! Task.Delay(250, ct)
                address <- tryReadListenAddress file

            use peer = new HttpClient(BaseAddress = address.Value)
            Assert.That(peer.BaseAddress.Port, Is.Not.EqualTo(state.Client.BaseAddress.Port))
            do! AspireTestHost.waitForGraceServerHttpReadyAsync peer ct

            /// A single failed primary response during the restart fails the test.
            let probe () =
                task {
                    use! response = state.Client.GetAsync("/healthz", ct)
                    response.EnsureSuccessStatusCode() |> ignore
                }

            /// Only the peer may be stopped or started by this test.
            let command name =
                task {
                    let! result = commands.ExecuteCommandAsync("grace-server-peer", name, ct)
                    Assert.That(result.Success, Is.True, result.Message)
                }

            do!
                AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                    task {
                        let management = client.GetGrain<IManagementGrain>(0L)

                        /// Require exactly the expected active generations, including during the outage.
                        let waitForPorts expected =
                            task {
                                let mutable active = Map.empty

                                while (active |> Map.keys |> Set.ofSeq) <> expected do
                                    do! probe ()
                                    let! hosts = management.GetHosts(true).WaitAsync(ct)

                                    active <-
                                        hosts.Keys
                                        |> Seq.map (fun silo -> silo.Endpoint.Port, silo)
                                        |> Map.ofSeq

                                    if active.Count <> hosts.Count then
                                        failwith "Multiple active generations on one port."

                                    if (active |> Map.keys |> Set.ofSeq) <> expected then do! Task.Delay(500, ct)

                                TestContext.Progress.WriteLine($"Active silos {active}")
                                return active
                            }

                        Assert.That(peerPort, Is.Not.EqualTo(primaryPort))
                        let both = set [ primaryPort; peerPort ]
                        let! before = waitForPorts both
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
                        Assert.That(alone[primaryPort], Is.EqualTo(before[primaryPort]))
                        do! probe ()
                        do! command KnownResourceCommands.StartCommand
                        let! after = waitForPorts both
                        do! AspireTestHost.waitForGraceServerHttpReadyAsync peer ct
                        do! probe ()
                        Assert.That(after[primaryPort], Is.EqualTo(before[primaryPort]))
                        Assert.That(after[peerPort], Is.Not.EqualTo(before[peerPort]))
                    })
        }
