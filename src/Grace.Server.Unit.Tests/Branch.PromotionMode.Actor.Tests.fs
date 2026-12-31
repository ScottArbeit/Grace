namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open NUnit.Framework
open System
open System.Threading.Tasks

/// Drives one Branch activation against in-memory Reference grains and a recorded latest-Reference query.
[<NonParallelizable>]
type BranchPromotionModeActorTests() =
    let repositoryId = Guid.NewGuid()
    let branchId = Guid.NewGuid()

    /// Give every test its own history and a first Promotion on the receiving Branch.
    let run (body: RebaseRetryWorld -> IBranchActor -> ReferenceId -> Task) =
        let parent =
            { ReferenceDto.Default with
                OwnerId = Guid.NewGuid()
                OrganizationId = Guid.NewGuid()
                RepositoryId = repositoryId
                BranchId = Guid.NewGuid()
                ReferenceId = Guid.NewGuid()
                DirectoryId = Guid.NewGuid()
                ReferenceType = ReferenceType.Promotion
                CreatedAt = NodaTime.Instant.FromUtc(2026, 12, 25, 0, 0)
            }

        let world = RebaseRetryWorld(repositoryId, branchId, parent, [])

        world.Run(fun activate ->
            task {
                let branch = activate ()
                let first = Guid.NewGuid()

                let! result =
                    branch.Handle
                        (BranchCommand.Assign(first, Guid.NewGuid(), "initial", "initial", ReferenceText "initial"))
                        (EventMetadata.New "initial" "user:test")

                Assert.That(Result.isOk result, Is.True, string result)
                do! body world branch first
            })

    /// A normal Promote names the current base so it also exercises the ordering of the two checks.
    let command assign id basedOn =
        let root = Guid.NewGuid()

        if assign then
            BranchCommand.Assign(id, root, "sha", "blake", ReferenceText "assign")
        else
            BranchCommand.Promote(id, root, "sha", "blake", ReferenceText "promote", None, basedOn)

    /// Keep the original answer for comparisons across a mode change.
    let accept (branch: IBranchActor) request correlation =
        task {
            match! branch.Handle request (EventMetadata.New correlation "user:test") with
            | Ok answer -> return answer
            | Error error -> return failwith error.Error
        }

    /// Change the mode on the same activation that handles the next command.
    let setMode branch mode = accept branch (BranchCommand.SetPromotionMode mode) (string (Guid.NewGuid()))

    /// Check both the live projection and the writes, since Reference creation stores no Branch event.
    let refused (world: RebaseRetryWorld) (branch: IBranchActor) id request =
        task {
            let! before = branch.Get "before"
            let! events = branch.GetEvents "before"
            let history = Seq.toArray events
            let writes = world.BranchWrites

            match! branch.Handle request (EventMetadata.New "refused" "user:test") with
            | Ok _ -> Assert.Fail("The Branch accepted the command.")
            | Error error -> Assert.That(error.Error, Is.EqualTo("This Branch accepts Promotions only through a PromotionSet."))

            let! latest = branch.GetLatestPromotion "after"
            Assert.That(latest.ReferenceId, Is.EqualTo(before.LatestPromotion.ReferenceId))
            let! after = branch.Get "after"
            let! stored = branch.GetEvents "after"
            Assert.That(after, Is.EqualTo(before))
            Assert.That(Seq.toArray stored, Is.EqualTo(history))
            Assert.That(world.BranchWrites, Is.EqualTo(writes))
            // The recording grain stores every new Create under its caller-owned ID.
            Assert.Throws<Collections.Generic.KeyNotFoundException>(fun () -> world.Reference id |> ignore)
            |> ignore
        }

    /// Neither command may store a Reference under the requested identity.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GroupOnlyRefusesNewAssignAndPromoteWithoutChangingBranch(assign: bool) =
        run (fun world branch first ->
            task {
                let! _ = setMode branch BranchPromotionMode.GroupOnly
                let id = Guid.NewGuid()
                do! refused world branch id (command assign id first)
            })

    /// The saved result survives a mode change, but changing the content under the same ID is not a retry.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GroupOnlyPreservesAnExactSavedPromotionRetry() =
        run (fun world branch first ->
            task {
                let id = Guid.NewGuid()
                let request = command false id first
                let! original = accept branch request "saved"
                let saved = world.Reference id
                let! _ = setMode branch BranchPromotionMode.GroupOnly
                let writes = world.BranchWrites
                let! retry = accept branch request "saved"
                Assert.That(retry.ReturnValue, Is.EqualTo(original.ReturnValue))
                Assert.That(retry.Properties["ReferenceId"], Is.EqualTo(original.Properties["ReferenceId"]))
                Assert.That(world.Reference id, Is.EqualTo(saved))
                Assert.That(world.BranchWrites, Is.EqualTo(writes))
                let! latest = branch.GetLatestPromotion "after-retry"
                Assert.That(latest, Is.EqualTo(saved))

                match! branch.Handle (command false id first) (EventMetadata.New "different" "user:test") with
                | Ok _ -> Assert.Fail("Changed content was treated as an exact retry.")
                | Error error -> Assert.That(error.Error, Is.EqualTo("This Branch accepts Promotions only through a PromotionSet."))

                Assert.That(world.Reference id, Is.EqualTo(saved))
            })

    /// Each successful command advances the same Branch, including the first command after leaving GroupOnly.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DirectPromotionCommandsFollowTheCurrentBranchMode(assign: bool) =
        run (fun world branch first ->
            task {
                let mutable current = first

                for mode in
                    [
                        BranchPromotionMode.IndividualOnly
                        BranchPromotionMode.GroupOnly
                        BranchPromotionMode.Hybrid
                    ] do
                    let! _ = setMode branch mode
                    let id = Guid.NewGuid()
                    let request = command assign id current

                    if mode = BranchPromotionMode.GroupOnly then
                        do! refused world branch id request
                    else
                        let! _ = accept branch request (string id)
                        let! latest = branch.GetLatestPromotion "latest"
                        Assert.That(latest.ReferenceId, Is.EqualTo(id))
                        Assert.That(world.Reference id, Is.EqualTo(latest))
                        current <- id
            })
