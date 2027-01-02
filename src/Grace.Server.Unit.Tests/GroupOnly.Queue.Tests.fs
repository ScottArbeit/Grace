namespace Grace.Server.Tests

open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Shared.Utilities
open NUnit.Framework
open System
open System.Threading.Tasks

/// Dispatches one ready queue head in the disposable silo. No background queue processor is installed.
[<NonParallelizable>]
type GroupOnlyQueueTests() =
    /// Requires separate queue and Apply authorization and the isolated grain child environment.
    [<Test; Explicit("Issue #1978 queue dispatch and Apply only in the isolated grain process")>]
    member _.GroupOnlyAcceptsTheReadyQueueHead() =
        task {
            for name, value in ActorTestHarness.inProcessGrainEnvironment do
                if Environment.GetEnvironmentVariable name <> value then
                    Assert.Fail("Run only in the isolated grain test environment.")

            let owner, organization = Guid.NewGuid(), Guid.NewGuid()
            let world = Fixture.Create(owner, organization, NodaTime.Instant.FromUtc(2026, 12, 7, 12, 0, 0))

            let check (fixture: Fixture) =
                task {
                    fixture.SerializeQueueReplies <- true
                    let branch = fixture.Branch "mode"
                    let! changed = branch.Handle (BranchCommand.SetPromotionMode BranchPromotionMode.GroupOnly) (EventMetadata.New "mode" "admin")
                    Assert.That(Result.isOk changed, Is.True, string changed)
                    let! history = branch.GetEvents "mode-read"

                    let state =
                        history
                        |> Seq.fold (fun dto event -> BranchDto.UpdateDto event dto) BranchDto.Default

                    Assert.That(state.PromotionMode, Is.EqualTo(BranchPromotionMode.GroupOnly))
                    let scope = Scope.Repository(owner, organization, fixture.RepositoryId)
                    let processor = { PrincipalType = PrincipalType.Service; PrincipalId = "group-only-test-processor" }
                    fixture.Processor <- Some processor
                    let access = Grace.Actors.Extensions.ActorProxy.AccessControl.CreateActorProxy (Grace.Actors.AccessControl.getScopeKey scope) "access"

                    let grant: RoleAssignment =
                        {
                            Principal = processor
                            Scope = scope
                            RoleId = "QueueProcessor"
                            Source = "test"
                            SourceDetail = None
                            CreatedAt = getCurrentInstant ()
                        }

                    let! granted = access.Handle (GrantRole grant) (EventMetadata.New "grant" "admin")
                    Assert.That(Result.isOk granted, Is.True, string granted)
                    Assert.That(fixture.ApplyCalls, Is.Empty)
                    let! result = Grace.Server.PromotionSet.applyQueuedHead fixture.RepositoryId fixture.BranchId fixture.AppliedSetId
                    Assert.That(Result.isOk result, Is.True, string result)
                    Assert.That(fixture.ApplyCalls.ToArray(), Is.EqualTo([| processor.PrincipalId |]))
                    Assert.That(fixture.AppliedEvents().Length, Is.EqualTo(1))
                    let! terminal = branch.GetLatestPromotion "terminal"
                    Assert.That(terminal.ReferenceId, Is.EqualTo(fixture.TerminalPromotionId))
                    Assert.That(terminal.DirectoryId, Is.EqualTo(fixture.AppliedDirectoryId))
                }
                :> Task

            do! world.Run(TimeSpan.FromSeconds 5., TimeSpan.FromSeconds 10., "queue-1978", check)
        }
