namespace Grace.Server.Tests

open Grace.Actors.BranchRelationships
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Visibility
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Threading.Tasks

/// Exercise scheduling through the public grain interfaces with independent callers.
[<NonParallelizable>]
type BranchRelationshipSiloTests() =
    /// Hold the Repository after its search. The Branch must still answer reads, and neither arrival may commit.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeleteExcludesArrivalsAndOpposingMovesCannotBothCommit() =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.)
            let limit = TimeSpan.FromSeconds 8.
            let repo, owner, org = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let root, a, b, c, fresh = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let child = Guid.NewGuid()
            let branch (id: Guid) = silo.GrainFactory.GetGrain<IBranchActor>(id)

            let create id name parent =
                BranchCommand.Create(
                    id,
                    name,
                    parent,
                    Guid.Empty,
                    Guid.NewGuid(),
                    owner,
                    org,
                    repo,
                    [],
                    ResourceVisibility.Private,
                    ResourceOwnership.RepositoryOwned,
                    ""
                )

            let seed id name parent =
                let metadata = EventMetadata.New name "user"

                let basis =
                    { ReferenceDto.Default with
                        ReferenceId = Guid.NewGuid()
                        BranchId = parent
                        RepositoryId = repo
                        Sha256Hash = Sha256Hash "sha256"
                        Blake3Hash = Blake3Hash "blake3"
                        ReferenceType = ReferenceType.Promotion
                    }

                metadata.Properties[ "basedOnReferenceDto" ] <- serialize basis
                let event: BranchEvent = { Event = intended (create id name parent); Metadata = metadata }
                silo.Storage.Seed((branch id).GetGrainId(), ResizeArray<BranchEvent>([ event ]))

            seed root InitialBranchName DefaultParentBranchId
            seed a "a" root
            seed child "child" a
            seed b "b" root
            seed c "c" root
            let searched = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let resume = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let pauseDelete id =
                if id = a then
                    searched.TrySetResult() |> ignore
                    resume.Task.WaitAsync(limit)
                else
                    Task.CompletedTask

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IReminderActor> then
                        let reminder = ActorTestHarness.dispatchProxy<IReminderActor> (fun _ _ -> box Task.CompletedTask)
                        let grain = GrainId.Create(GrainType.Create "reminder", GrainIdKeyExtensions.CreateGuidKey(unbox<Guid> key))
                        box (ActorTestHarness.turnGated<IGatedReminderActor> (SimulatedGrainTurns("reminder", limit)) grain reminder)
                    elif kind = typeof<IBranchNameActor> then
                        box (Grace.Actors.BranchName.BranchNameActor())
                    elif kind = typeof<IRepositoryActor>
                         && unbox<Guid> key = repo then
                        box (ActorTestHarness.readOnlyRepository repo (fun () -> "main"))
                    else
                        box (silo.GrainFactory.GetGrain(kind, unbox<Guid> key)))

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let restore = ServiceBusPublishers.redirect (RecordingServiceBusSender 0)

                        try
                            RequestContext.Set(nameof RepositoryId, repo)
                            // Change the same item after the coordinator has read the version and searched for children.
                            for failSave in [ false; true ] do
                                let leaf = Guid.NewGuid()
                                seed leaf "leaf" root
                                let paused = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                                let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                silo.Storage.AfterChildQuery <-
                                    fun id ->
                                        if id = leaf then
                                            paused.TrySetResult() |> ignore
                                            release.Task.WaitAsync(limit)
                                        else
                                            Task.CompletedTask

                                let leafId = (branch leaf).GetGrainId()
                                let delete = EventMetadata.New "delete-leaf" "user"
                                delete.Properties[ "RepositoryLogicalDeleteDays" ] <- "1"
                                let pending = (branch leaf).Handle (BranchCommand.DeleteLogical(false, "delete", false, None)) delete
                                do! paused.Task.WaitAsync(limit)

                                let! renamed =
                                    task {
                                        let previous = Grace.Actors.Context.cosmosContainer
                                        let afterWrite = silo.Storage.AfterWrite

                                        try
                                            Grace.Actors.Context.setCosmosContainer (Grace.Server.Unit.Tests.RecordingCosmosContainer(fun _ -> [ Ok [||] ]))
                                            silo.Storage.AfterWrite <- fun key -> if failSave && key = leafId then raise (TimeoutException("lost rename reply"))

                                            return!
                                                ((branch leaf).Handle (BranchCommand.SetName "renamed") (EventMetadata.New "rename" "user"))
                                                    .WaitAsync(limit)
                                        finally
                                            silo.Storage.AfterWrite <- afterWrite
                                            Grace.Actors.Context.setCosmosContainer previous
                                            memoryCache.RemoveBranchNameEntry(repo, "renamed")
                                    }

                                Assert.That(Result.isError renamed, Is.EqualTo(failSave))
                                release.TrySetResult() |> ignore
                                let! refused = pending.WaitAsync(limit)

                                match refused with
                                | Ok _ -> Assert.Fail("A delayed delete adopted the rename's version.")
                                | Error error -> Assert.That(string error.Properties["IsRetryable"], Is.EqualTo("true"))
                                // A second coordinator call drains the first turn before inspecting history.
                                let! barrier =
                                    ((branch leaf).Handle (BranchCommand.UpdateParentBranch leaf) (EventMetadata.New "barrier" "user"))
                                        .WaitAsync(limit)

                                Assert.That(Result.isError barrier, Is.True)

                                let events =
                                    silo
                                        .Storage
                                        .Stored<ResizeArray<BranchEvent>>(
                                            leafId
                                        )
                                        .Value

                                Assert.That(events.Count, Is.EqualTo(2))
                                Assert.That(events[1].Event, Is.EqualTo(NameSet "renamed"))

                            silo.Storage.AfterChildQuery <- pauseDelete
                            let metadata = EventMetadata.New "delete" "user"
                            metadata.Properties[ "RepositoryLogicalDeleteDays" ] <- "1"
                            let deletion = (branch a).Handle (BranchCommand.DeleteLogical(true, "delete", false, None)) metadata
                            do! searched.Task.WaitAsync(limit)
                            let move id parent = (branch id).Handle (BranchCommand.UpdateParentBranch parent) (EventMetadata.New (string id) "admin")
                            let arrival = move b a
                            let creation = (branch fresh).Handle (create fresh "fresh" a) (EventMetadata.New "create" "user")

                            let! parent =
                                ((branch child).GetParentBranch "read")
                                    .WaitAsync(limit)

                            Assert.That(parent.Value.BranchId, Is.EqualTo(a))
                            resume.TrySetResult() |> ignore

                            let! results =
                                Task
                                    .WhenAll([| deletion; arrival; creation |])
                                    .WaitAsync(limit)

                            Assert.That(Array.map Result.isOk results, Is.EqualTo([| true; false; false |]))

                            Assert.That(
                                silo
                                    .Storage
                                    .Stored<ResizeArray<BranchEvent>>(
                                        (branch fresh).GetGrainId()
                                    )
                                    .IsNone,
                                Is.True
                            )

                            let! moves =
                                Task
                                    .WhenAll([| move b c; move c b |])
                                    .WaitAsync(limit)

                            Assert.That(moves |> Array.filter Result.isOk |> Array.length, Is.EqualTo(1))

                            let read id =
                                let events =
                                    silo
                                        .Storage
                                        .Stored<ResizeArray<BranchEvent>>(
                                            (branch id).GetGrainId()
                                        )
                                        .Value

                                fold repo id null events

                            let left, right = read b, read c
                            Assert.That((read child).Deleted && (read a).Deleted, Is.True)

                            Assert.That(
                                (left.Parent = c && right.Parent = root)
                                || (right.Parent = b && left.Parent = root),
                                Is.True
                            )
                        finally
                            resume.TrySetResult() |> ignore
                            restore ()
                    }
                    :> Task)
        }
