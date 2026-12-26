namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Server.Unit.Tests
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Deletes and moves real Branch grains in an Orleans silo, over a Cosmos stand-in that searches the records
/// those grains stored. Every Branch starts under main, or under the parent the test names (Issue #1677 and Issue #1678).
[<NonParallelizable>]
type BranchChildSearchSiloTests() =
    let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let mainId = Guid.NewGuid()

    /// A Branch's stored Created event.
    let created (branchId: BranchId) (parentBranchId: BranchId) : BranchEvent =
        let metadata = EventMetadata.New $"created-{branchId}" GraceSystemUser

        let basedOn =
            { ReferenceDto.Default with
                ReferenceId = Guid.NewGuid()
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = parentBranchId
                DirectoryId = Guid.NewGuid()
                Sha256Hash = Sha256Hash "based-on-sha256"
                Blake3Hash = Blake3Hash "based-on-blake3"
                ReferenceType = ReferenceType.Promotion
            }

        metadata.Properties[ "basedOnReferenceDto" ] <- serialize basedOn

        {
            Event =
                BranchEventType.Created(
                    branchId,
                    BranchName $"branch-{branchId:N}",
                    parentBranchId,
                    basedOn.ReferenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    [| ReferenceType.Save |],
                    ResourceVisibility.Public,
                    ResourceOwnership.RepositoryOwned,
                    UserId String.Empty
                )
            Metadata = metadata
        }

    /// Stores each Branch under the given parent, then runs `body` with the silo and the stand-in container.
    let run (branches: (BranchId * BranchId) list) (body: InProcessSilo -> StoredRecordCosmosContainer -> Task) =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 5.0)

            let grainId (branchId: BranchId) =
                silo
                    .GrainFactory
                    .GetGrain<IBranchActor>(branchId)
                    .GetGrainId()

            for branchId, parentBranchId in branches do
                silo.Storage.Seed(grainId branchId, List<BranchEvent>([ created branchId parentBranchId ]))

            silo.Storage.Seed(
                silo
                    .GrainFactory
                    .GetGrain<IRepositoryActor>(repositoryId)
                    .GetGrainId(),
                List<RepositoryEvent>(
                    [
                        {
                            Event = RepositoryEventType.Created("children", repositoryId, ownerId, organizationId, ObjectStorageProvider.AzureBlobStorage)
                            Metadata = EventMetadata.New "repository" GraceSystemUser
                        }
                    ]
                )
            )

            let container =
                StoredRecordCosmosContainer (fun () ->
                    branches
                    |> List.choose (fun (branchId, _) -> silo.Storage.Stored<List<BranchEvent>>(grainId branchId))
                    |> List.map (fun events ->
                        { PartitionKey = $"{repositoryId}"; GrainType = Grace.Actors.Constants.StateName.Branch; State = serialize events }))

            let reminder =
                ActorTestHarness.dispatchProxy<IReminderActor> (fun methodInfo _ ->
                    if methodInfo.Name <> "Create" then
                        failwith $"Unexpected Reminder call {methodInfo.Name}."

                    box Task.CompletedTask)

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IReminderActor> then
                        let reminderId = GrainId.Create(GrainType.Create "reminder", GrainIdKeyExtensions.CreateGuidKey(unbox<Guid> key))
                        box (ActorTestHarness.turnGated<IGatedReminderActor> (SimulatedGrainTurns("reminder", TimeSpan.FromSeconds 5.0)) reminderId reminder)
                    else
                        box (silo.GrainFactory.GetGrain(kind, unbox<Guid> key)))

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container
                do! ActorTestHarness.withActorContext factory (fun () -> body silo container)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
        }

    /// Sends a command to a Branch, as the Branch routes do.
    let handle (silo: InProcessSilo) (branchId: BranchId) command =
        silo
            .GrainFactory
            .GetGrain<IBranchActor>(
                branchId
            )
            .Handle
            command
            (EventMetadata.New $"{Guid.NewGuid()}" "user:test")

    /// Moves a Branch to another parent and requires that to work.
    let move silo (branchId: BranchId) (parentBranchId: BranchId) =
        task {
            let! moved = handle silo branchId (BranchCommand.UpdateParentBranch parentBranchId)
            Assert.That(Result.isOk moved, Is.True, $"%A{moved}")
        }

    /// What a Branch's grain says now: its parent, and whether it is deleted.
    let now (silo: InProcessSilo) (branchId: BranchId) =
        task {
            let! branch =
                silo
                    .GrainFactory
                    .GetGrain<IBranchActor>(branchId)
                    .Get "now"

            return branch.ParentBranchId, branch.DeletedAt.IsSome
        }

    /// A delete, forced or not, that doesn't reassign children.
    let delete force = BranchCommand.DeleteLogical(force, "test", false, None)

    /// Deleting A deletes only A when its one child was moved to B, with or without force.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADeleteLeavesABranchThatWasMovedAway(force: bool) =
        let a, b, c = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        run [ a, mainId; b, mainId; c, a ] (fun silo _ ->
            task {
                do! move silo c b
                let! deleted = handle silo a (delete force)
                let! child = now silo c
                let! parent = now silo a
                Assert.That(child, Is.EqualTo((b, false)), "C stays live under B.")
                Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
                Assert.That(snd parent, Is.True, "A is deleted.")
            })

    /// C moves to B after A's delete has found it under A, and before A tells it what to do. C stays live under B, and A is
    /// deleted.
    [<TestCase(true); TestCase(false)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADeleteLeavesABranchThatMovesAwayMeanwhile(force: bool) =
        let a, b, c = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        run [ a, mainId; b, mainId; c, a ] (fun silo _ ->
            task {
                let mutable moves = 0

                InProcessSilo.Outgoing <-
                    Func<_, _> (fun context ->
                        task {
                            if context.MethodName = "HandleAsChildOf" then
                                moves <- moves + 1
                                do! move silo c b

                            do! context.Invoke()
                        }
                        :> Task)

                let! deleted = handle silo a (BranchCommand.DeleteLogical(force, "test", not force, None))
                let! child = now silo c
                let! parent = now silo a
                Assert.That(moves, Is.EqualTo 1, "A found C and sent it one command.")
                Assert.That(child, Is.EqualTo((b, false)), "C stays live under B.")
                Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
                Assert.That(snd parent, Is.True, "A is deleted.")
            })

    /// C is deleted after a reassigning delete of A has found it, and before A sends its command. C keeps its parent.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReassigningDeleteLeavesABranchThatIsDeletedMeanwhile() =
        let a, c = Guid.NewGuid(), Guid.NewGuid()

        run [ a, mainId; c, a ] (fun silo _ ->
            task {
                InProcessSilo.Outgoing <-
                    Func<_, _> (fun context ->
                        task {
                            if context.MethodName = "HandleAsChildOf" then
                                let! childDeleted = handle silo c (delete false)
                                Assert.That(Result.isOk childDeleted, Is.True, $"%A{childDeleted}")

                            do! context.Invoke()
                        }
                        :> Task)

                let! deleted = handle silo a (BranchCommand.DeleteLogical(false, "test", true, None))
                let! child = now silo c
                Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
                Assert.That(child, Is.EqualTo((a, true)))
            })

    /// A, C and E were stored as a loop before Grace refused that, so a forced delete is refused at once and changes nothing. After
    /// A moves out of the loop, a forced delete of A deletes all three. Asking to reassign the children too makes no difference,
    /// because force comes first.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AForcedDeleteInAStoredLoopIsRefused(reassign: bool) =
        let a, c, e = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let forced = BranchCommand.DeleteLogical(true, "test", reassign, (if reassign then Some mainId else None))
        let states silo = [ a; c; e ] |> List.map (now silo) |> Task.WhenAll

        run [ a, e; c, a; e, c ] (fun silo _ ->
            task {
                match! handle silo a forced with
                | Ok deleted -> Assert.Fail $"%A{deleted}"
                | Error error -> Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.ParentBranchesFormALoop))

                let! refused = states silo
                Assert.That(refused, Is.EqualTo([| e, false; a, false; c, false |]))

                do! move silo a mainId
                let! deleted = handle silo a forced
                let! after = states silo
                Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
                Assert.That(after, Is.EqualTo([| mainId, true; a, true; c, true |]))
            })

    /// B's child was moved in, so a plain delete of B is refused, a forced one deletes the child, and a reassigning one
    /// moves it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADeleteFindsABranchThatWasMovedIn() =
        let a, b, c, d, e = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        run
            [
                a, mainId
                b, mainId
                c, a
                d, mainId
                e, a
            ]
            (fun silo _ ->
                task {
                    do! move silo c b
                    do! move silo e d
                    let! refused = handle silo b (delete false)
                    let! parent = now silo b
                    Assert.That(Result.isError refused, Is.True, "A plain delete of B is refused, because C is its child.")
                    Assert.That(snd parent, Is.False)

                    let! forced = handle silo b (delete true)
                    let! child = now silo c
                    Assert.That(Result.isOk forced, Is.True, $"%A{forced}")
                    Assert.That(child, Is.EqualTo((b, true)), "A forced delete of B deletes C.")

                    let! reassigned = handle silo d (BranchCommand.DeleteLogical(false, "test", true, Some a))
                    let! moved = now silo e
                    Assert.That(Result.isOk reassigned, Is.True, $"%A{reassigned}")
                    Assert.That(moved, Is.EqualTo((a, false)), "A reassigning delete of D moves E.")
                })

    /// A search that fails on its first page, or after returning one, refuses the delete, says it can be tried again, and leaves
    /// every Branch live.
    [<TestCase(false, 0); TestCase(true, 0); TestCase(true, 1)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedSearchStopsTheDelete(force: bool, pagesBeforeFailure: int) =
        let first, a, second = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        run [ first, a; a, mainId; second, a ] (fun silo container ->
            task {
                container.FailAfterPages <- Some pagesBeforeFailure
                let! deleted = handle silo a (delete force)
                let! parent = now silo a
                let! firstChild = now silo first
                let! secondChild = now silo second

                match deleted with
                | Ok deleted -> Assert.Fail $"%A{deleted}"
                | Error error ->
                    Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.BranchesCouldNotBeRead))
                    Assert.That(string error.Properties["IsRetryable"], Is.EqualTo "true")

                Assert.That([ parent; firstChild; secondChild ], Is.EqualTo([ mainId, false; a, false; a, false ]))
            })

    /// The search still returns C's record from before the move, but C's grain already names B. The delete believes the grain.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADeleteBelievesTheChildsGrainOverAnOldRecord(force: bool) =
        let a, b, c = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        run [ a, mainId; b, mainId; c, a ] (fun silo _ ->
            task {
                do! move silo c b

                Grace.Actors.Context.setCosmosContainer (
                    StoredRecordCosmosContainer (fun () ->
                        [
                            {
                                PartitionKey = $"{repositoryId}"
                                GrainType = Grace.Actors.Constants.StateName.Branch
                                State = serialize (List<BranchEvent>([ created c a ]))
                            }
                        ])
                )

                let! deleted = handle silo a (delete force)
                let! child = now silo c
                Assert.That(child, Is.EqualTo((b, false)), "C stays live under B.")
                Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
            })

    /// A Branch erased earlier can leave a record without events. It doesn't stop other deletes in its Repository.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AClearedRecordDoesNotStopADelete() =
        let a = Guid.NewGuid()

        run [ a, mainId ] (fun silo _ ->
            task {
                Grace.Actors.Context.setCosmosContainer (
                    StoredRecordCosmosContainer (fun () ->
                        [
                            { PartitionKey = $"{repositoryId}"; GrainType = Grace.Actors.Constants.StateName.Branch; State = "null" }
                            { PartitionKey = $"{repositoryId}"; GrainType = Grace.Actors.Constants.StateName.Branch; State = "[]" }
                        ])
                )

                let! deleted = handle silo a (delete false)
                Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
            })

    /// Moving a Branch under itself, its child or its grandchild is refused and saves nothing. So is a move whose search fails.
    /// A Branch whose parents already loop, because they were stored before Grace refused that, doesn't stop other moves.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AMoveThatWouldLoopIsRefused() =
        let a, child, grandchild, other = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let loopX, loopY = Guid.NewGuid(), Guid.NewGuid()

        run
            [
                a, mainId
                child, a
                grandchild, child
                other, mainId
                loopX, loopY
                loopY, loopX
            ]
            (fun silo container ->
                task {
                    for newParent in [ a; child; grandchild ] do
                        match! handle silo a (BranchCommand.UpdateParentBranch newParent) with
                        | Ok moved -> Assert.Fail $"%A{moved}"
                        | Error error -> Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.NewParentIsBranchOrDescendant))

                    container.FailAfterPages <- Some 1
                    let! unread = handle silo a (BranchCommand.UpdateParentBranch other)
                    Assert.That(Result.isError unread, Is.True, "A move whose search fails is refused.")
                    container.FailAfterPages <- None

                    let! unchanged = now silo a
                    Assert.That(unchanged, Is.EqualTo((mainId, false)))

                    do! move silo a loopX
                    do! move silo grandchild other
                })

    /// A delete that would move the children under one of themselves is refused before anything moves.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReassigningDeleteToADescendantChangesNothing() =
        let a, child, sibling, grandchild = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        run
            [
                a, mainId
                child, a
                sibling, a
                grandchild, child
            ]
            (fun silo _ ->
                task {
                    match! handle silo a (BranchCommand.DeleteLogical(false, "test", true, Some grandchild)) with
                    | Ok deleted -> Assert.Fail $"%A{deleted}"
                    | Error error -> Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.NewParentIsBranchOrDescendant))

                    let! states =
                        [ a; child; sibling; grandchild ]
                        |> List.map (now silo)
                        |> Task.WhenAll

                    Assert.That(
                        states,
                        Is.EqualTo(
                            [|
                                mainId, false
                                a, false
                                a, false
                                child, false
                            |]
                        )
                    )
                })

    /// A Branch stored as its own parent, before Grace refused that, can be deleted, and a forced delete deletes its child too. The
    /// delete doesn't wait on its own busy grain.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ABranchThatIsItsOwnParentCanBeDeleted(hasChild: bool) =
        let a, c = Guid.NewGuid(), Guid.NewGuid()

        run
            [
                a, a
                c, (if hasChild then a else mainId)
            ]
            (fun silo _ ->
                task {
                    let! deleted = handle silo a (delete hasChild)
                    let! _, childIsDeleted = now silo c
                    Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
                    Assert.That(childIsDeleted, Is.EqualTo hasChild)
                })

    /// A and B were stored as each other's parent, and then B was deleted. Nothing leads a forced delete of A back to A, so it
    /// deletes A and C.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AForcedDeleteIgnoresADeletedParentInALoop() =
        let a, b, c = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        run [ a, b; b, a; c, a ] (fun silo _ ->
            task {
                let bGrainId =
                    silo
                        .GrainFactory
                        .GetGrain<IBranchActor>(b)
                        .GetGrainId()

                let bDeleted: BranchEvent =
                    { Event = BranchEventType.LogicalDeleted(true, "test", false, None); Metadata = EventMetadata.New "deleted-b" GraceSystemUser }

                silo.Storage.Seed(bGrainId, List<BranchEvent>([ created b a; bDeleted ]))

                let! deleted = handle silo a (delete true)
                let! parent = now silo a
                let! child = now silo c
                Assert.That(Result.isOk deleted, Is.True, $"%A{deleted}")
                Assert.That([ parent; child ], Is.EqualTo([ b, true; a, true ]))
            })
