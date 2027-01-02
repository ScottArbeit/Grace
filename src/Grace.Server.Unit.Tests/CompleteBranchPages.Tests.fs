namespace Grace.Server.Unit.Tests

open Grace.Actors.Interfaces
open Grace.Server.Tests
open Grace.Types.Common
open NUnit.Framework
open System
open System.Threading.Tasks

/// Reads Branches from two scripted Cosmos pages with an in-process Branch actor for each ID.
[<NonParallelizable>]
type BranchPageTests() =
    /// Keep the page IDs fixed and swap the timestamps so dictionary order cannot stand in for UpdatedAt.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CompleteBranchPages() =
        let repositoryId = Guid.NewGuid()
        let ownerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()

        /// Supplies an ordinary Branch from this Repository for each projected ID.
        let branch seconds =
            { Grace.Types.Branch.BranchDto.Default with
                BranchId = Guid.NewGuid()
                RepositoryId = repositoryId
                OwnerId = ownerId
                OrganizationId = organizationId
                UpdatedAt = Some(NodaTime.Instant.FromUnixTimeSeconds seconds)
            }

        let newer = branch 200L
        let older = branch 100L
        let mutable branches = Map [ newer.BranchId, newer; older.BranchId, older ]

        let container =
            RecordingCosmosContainer(fun _ ->
                [
                    for id in [ newer.BranchId; older.BranchId ] -> Ok [| box (Grace.Actors.Services.BranchIdValue(branchId = id)) |]
                ])

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                Assert.That(kind, Is.EqualTo typeof<IBranchActor>)

                ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                    Assert.That(methodInfo.Name, Is.EqualTo "Get")
                    box (Task.FromResult branches[unbox<Guid> key]))
                |> box)

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let provider = Grace.Actors.Context.actorStateStorageProvider
                let previous = Grace.Actors.Context.cosmosContainer

                try
                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                    Grace.Actors.Context.setCosmosContainer container
                    let! result = Grace.Actors.Services.getBranches ownerId organizationId repositoryId Int32.MaxValue false "complete-pages"
                    Assert.That(container.Received.Count, Is.EqualTo 1)
                    Assert.That(container.PagesRead, Is.EqualTo 2)
                    Assert.That(result |> Array.map (fun item -> item.BranchId), Is.EqualTo [| older.BranchId; newer.BranchId |])

                    branches <-
                        Map
                            [
                                newer.BranchId, { newer with UpdatedAt = older.UpdatedAt }
                                older.BranchId, { older with UpdatedAt = newer.UpdatedAt }
                            ]

                    let! reversed = Grace.Actors.Services.getBranches ownerId organizationId repositoryId Int32.MaxValue false "swapped-times"
                    Assert.That(container.Received.Count, Is.EqualTo 2)
                    Assert.That(container.PagesRead, Is.EqualTo 4)
                    Assert.That(reversed |> Array.map (fun item -> item.BranchId), Is.EqualTo [| newer.BranchId; older.BranchId |])
                finally
                    Grace.Actors.Context.setActorStateStorageProvider provider
                    Grace.Actors.Context.setCosmosContainer previous
            })
