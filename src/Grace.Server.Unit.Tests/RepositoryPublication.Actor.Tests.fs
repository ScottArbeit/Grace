namespace Grace.Server.Tests

open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Shared.Utilities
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
open System.Threading
open System.Threading.Tasks

/// Exercises the same SetRepositoryType command as RepositoryAdmin with independent Branch and Repository storage.
[<NonParallelizable>]
type RepositoryPublicationTests() =
    /// Each activation reads a new copy of the last committed event stream.
    let document (events: 'a list) =
        let store = StoredGrainDocument<List<'a>>((fun state -> box (List<'a>(state))), (fun saved -> List<'a>(unbox<List<'a>> saved)), (fun () -> List<'a>()))
        store.Document <- Some(box (List<'a>(events)))
        store.EnforceEtag <- true
        store

    /// Delete holds the Branch turn when publication asks for it. Only the committed Repository read can break the cycle.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeleteReadsCommittedRepositoryWhilePublicationWaitsForDefaultBranch() =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 60.)
            let limit = TimeSpan.FromSeconds 5.
            let owner, org, repo, id = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let name = "release"
            let metadata key = EventMetadata.New key "admin"
            let repository = silo.GrainFactory.GetGrain<IRepositoryActor>(repo)
            let branch = silo.GrainFactory.GetGrain<IBranchActor>(id)
            let repositoryId, branchId = repository.GetGrainId(), branch.GetGrainId()
            let creation = metadata "branch"
            creation.Properties[ "basedOnReferenceDto" ] <- serialize ReferenceDto.Default

            silo.Storage.Seed(
                repositoryId,
                List<RepositoryEvent>(
                    [
                        {
                            Event = RepositoryEventType.Created("publication", repo, owner, org, ObjectStorageProvider.AzureBlobStorage)
                            Metadata = metadata "repository"
                        }
                        { Event = RepositoryEventType.DefaultBranchNameSet name; Metadata = metadata "default" }
                    ]
                )
            )

            silo.Storage.Seed(
                branchId,
                List<BranchEvent>(
                    [
                        {
                            Event =
                                BranchEventType.Created(
                                    id,
                                    name,
                                    Guid.Empty,
                                    Guid.Empty,
                                    owner,
                                    org,
                                    repo,
                                    [],
                                    ResourceVisibility.Private,
                                    ResourceOwnership.RepositoryOwned,
                                    "user"
                                )
                            Metadata = creation
                        }
                    ]: BranchEvent list
                )
            )

            let factory =
                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IReminderActor> then
                        let reminder =
                            ActorTestHarness.dispatchProxy<IReminderActor> (fun methodInfo _ ->
                                if methodInfo.Name <> "Create" then
                                    failwith $"Unexpected reminder call {methodInfo.Name}"

                                box Task.CompletedTask)

                        let grainId = GrainId.Create(GrainType.Create "reminder", GrainIdKeyExtensions.CreateGuidKey(unbox<Guid> key))
                        box (ActorTestHarness.turnGated<IGatedReminderActor> (SimulatedGrainTurns("reminder", limit)) grainId reminder)
                    else
                        box (silo.GrainFactory.GetGrain(kind, unbox<Guid> key)))

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let reading = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                        let publishing = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                        let snapshot = TaskCompletionSource<RepositoryDto>(TaskCreationOptions.RunContinuationsAsynchronously)
                        let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                        let previousContainer = Grace.Actors.Context.cosmosContainer
                        memoryCache.CreateBranchNameEntry(repo, name, id)
                        // The delete asks storage for child Branches. This Branch has none.
                        Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                        Grace.Actors.Context.setCosmosContainer (Grace.Server.Unit.Tests.RecordingCosmosContainer(fun _ -> []))

                        try
                            let! committed = repository.Get "before"
                            Assert.That(committed.RepositoryType, Is.EqualTo(RepositoryType.Private))

                            InProcessSilo.Outgoing <-
                                Func<_, _> (fun context ->
                                    if context.SourceId = Nullable branchId
                                       && context.TargetId = repositoryId
                                       && context.MethodName = "Get" then
                                        task {
                                            reading.TrySetResult() |> ignore
                                            do! publishing.Task.WaitAsync(limit)
                                            do! context.Invoke()

                                            snapshot.TrySetResult(context.Result :?> RepositoryDto)
                                            |> ignore
                                        }
                                        :> Task
                                    elif context.SourceId = Nullable repositoryId
                                         && context.TargetId = branchId
                                         && context.MethodName = "Handle" then
                                        match context.Request.GetArgument(0) :?> BranchCommand with
                                        | BranchCommand.PublishDefault _ ->
                                            // Dispatch first so the Repository is waiting on the occupied Branch when Get resumes.
                                            let pending = context.Invoke()
                                            publishing.TrySetResult() |> ignore
                                            pending
                                        | _ -> context.Invoke()
                                    else
                                        context.Invoke())

                            let delete = branch.Handle (BranchCommand.DeleteLogical(false, "delete default", false, None)) (metadata "delete")
                            do! reading.Task.WaitAsync(limit)
                            let publish = repository.Handle (RepositoryCommand.SetRepositoryType RepositoryType.Public) (metadata "publish")
                            do! publishing.Task.WaitAsync(limit)

                            do!
                                Task
                                    .WhenAll([| delete :> Task; publish :> Task |])
                                    .WaitAsync(limit)

                            let! observed = snapshot.Task.WaitAsync(limit)
                            Assert.That(observed, Is.EqualTo(committed))
                            Assert.That(Result.isOk delete.Result, Is.True, $"%A{delete.Result}")
                            Assert.That(Result.isError publish.Result, Is.True, $"%A{publish.Result}")
                            let! after = repository.Get "after"
                            Assert.That(after, Is.EqualTo(committed))

                            let events =
                                silo.Storage.Stored<List<BranchEvent>>(branchId)
                                |> Option.get

                            let repositoryEvents =
                                silo.Storage.Stored<List<RepositoryEvent>>(repositoryId)
                                |> Option.get

                            Assert.That(events.Count, Is.EqualTo(2))
                            Assert.That(events[1].Event, Is.EqualTo(BranchEventType.LogicalDeleted(false, "delete default", false, None)))

                            Assert.That(repositoryEvents.Count, Is.EqualTo(2))
                        finally
                            publishing.TrySetCanceled() |> ignore
                            memoryCache.RemoveBranchNameEntry(repo, name)
                            Grace.Actors.Context.setActorStateStorageProvider previousProvider
                            Grace.Actors.Context.setCosmosContainer previousContainer
                    }
                    :> Task)
        }

    /// Refusals must leave both histories alone. Lost acknowledgments must survive a fresh pair of activations.
    [<TestCase("ordinary");
      TestCase("unresolved");
      TestCase("deleted repository");
      TestCase("missing");
      TestCase("deleted");
      TestCase("name");
      TestCase("scope");
      TestCase("id");
      TestCase("contributor");
      TestCase("branch rejected");
      TestCase("branch reply lost");
      TestCase("repository rejected");
      TestCase("repository reply lost");
      TestCase("deleted after write");
      TestCase("rebound")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PublishDefaultBranch(scenario: string) =
        let owner, org, repo, id = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let name = "release"
        let metadata key = EventMetadata.New key "admin"

        let repository =
            document [ yield
                           {
                               Event = RepositoryEventType.Created("publication", repo, owner, org, ObjectStorageProvider.AzureBlobStorage)
                               Metadata = metadata "repository"
                           }
                       yield { Event = RepositoryEventType.DefaultBranchNameSet name; Metadata = metadata "default" }
                       if scenario = "deleted repository" then
                           yield { Event = RepositoryEventType.LogicalDeleted(false, "deleted"); Metadata = metadata "delete repository" } ]

        let creation = metadata "branch"
        creation.Properties[ "basedOnReferenceDto" ] <- serialize ReferenceDto.Default

        let created =
            BranchEventType.Created(
                (if scenario = "id" then Guid.NewGuid() else id),
                (if scenario = "name" then "other" else name),
                Guid.Empty,
                Guid.Empty,
                owner,
                org,
                (if scenario = "scope" then Guid.NewGuid() else repo),
                [],
                ResourceVisibility.Private,
                (if scenario = "contributor" then
                     ResourceOwnership.ContributorOwned
                 else
                     ResourceOwnership.RepositoryOwned),
                "user"
            )

        let branch: StoredGrainDocument<List<BranchEvent>> =
            document [ if scenario <> "missing" then
                           yield { Event = created; Metadata = creation }
                           // Exercise duplicate correlation checking on retries after the fourth event.
                           yield { Event = BranchEventType.EnabledCommit true; Metadata = metadata "commit" }
                           yield { Event = BranchEventType.EnabledSave true; Metadata = metadata "save" }

                           if scenario = "deleted" then
                               yield { Event = BranchEventType.LogicalDeleted(false, "deleted", false, None); Metadata = metadata "delete" } ]

        let mutable active = Unchecked.defaultof<IBranchActor>

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IBranchActor>
                   && unbox<Guid> key = id then
                    box active
                else
                    failwith $"Unexpected grain {kind.Name} {key}")

        let grainId kind key = GrainId.Create(GrainType.Create(kind), GrainIdKeyExtensions.CreateGuidKey(key))

        let visibility () =
            let saved = branch.Activate().State

            (saved
             |> Seq.fold (fun dto event -> BranchDto.UpdateDto event dto) BranchDto.Default)
                .Visibility

        let publish () =
            task {
                let b = Grace.Actors.Branch.BranchActor(branch.Activate())
                let r = Grace.Actors.Repository.RepositoryActor(repository.Activate(), factory)
                ActorTestHarness.attachGrain b (grainId "branchactor" id) factory ignore
                ActorTestHarness.attachGrain r (grainId "repositoryactor" repo) factory ignore
                do! b.OnActivateAsync CancellationToken.None
                do! r.OnActivateAsync CancellationToken.None

                active <-
                    if scenario = "deleted after write" then
                        // A separate turn deletes the Branch before the Repository receives the successful reply.
                        ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo arguments ->
                            if methodInfo.Name = "Handle" then
                                box (
                                    task {
                                        let! response = methodInfo.Invoke(b, arguments) :?> Task<GraceResult<string>>
                                        let state = branch.Activate()
                                        state.State.Add { Event = BranchEventType.LogicalDeleted(false, "deleted", false, None); Metadata = metadata "delete" }
                                        do! state.WriteStateAsync()
                                        let replacement = Grace.Actors.Branch.BranchActor(branch.Activate())
                                        ActorTestHarness.attachGrain replacement (grainId "branchactor" id) factory ignore
                                        do! replacement.OnActivateAsync CancellationToken.None
                                        active <- replacement
                                        return response
                                    }
                                )
                            else
                                methodInfo.Invoke(active, arguments))
                    else
                        b

                return! (r :> IRepositoryActor).Handle (RepositoryCommand.SetRepositoryType RepositoryType.Public) (metadata "publish")
            }

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let binding =
                    if scenario = "unresolved" then
                        Grace.Shared.Constants.MemoryCache.EntityDoesNotExistGuid
                    else
                        id

                memoryCache.CreateBranchNameEntry(repo, name, binding)

                try
                    match scenario with
                    | "branch rejected" -> branch.BeforeCommit <- fun _ -> failwith "rejected"
                    | "branch reply lost" -> branch.AfterCommit <- fun _ -> failwith "lost"
                    | "repository rejected" -> repository.BeforeCommit <- fun _ -> failwith "rejected"
                    | "repository reply lost" -> repository.AfterCommit <- fun _ -> failwith "lost"
                    | "rebound" -> branch.AfterCommit <- fun _ -> memoryCache.CreateBranchNameEntry(repo, name, Guid.NewGuid())
                    | _ -> ()

                    let! result = publish ()
                    Assert.That(Result.isOk result, Is.EqualTo((scenario = "ordinary")), $"%A{result}")

                    match scenario with
                    | "repository rejected"
                    | "branch reply lost"
                    | "branch rejected" ->
                        Assert.That(repository.Writes, Is.Zero)
                        Assert.That(branch.Writes, Is.EqualTo(if scenario = "branch rejected" then 0 else 1))
                        repository.BeforeCommit <- ignore
                        branch.BeforeCommit <- ignore
                        branch.AfterCommit <- ignore
                        let! retry = publish ()
                        Assert.That(Result.isOk retry, Is.True, $"%A{retry}")
                    | _ -> ()

                    match scenario with
                    | "ordinary"
                    | "repository rejected"
                    | "repository reply lost"
                    | "branch rejected"
                    | "branch reply lost" ->
                        Assert.That(branch.Writes, Is.EqualTo(1))
                        Assert.That(visibility (), Is.EqualTo(ResourceVisibility.Public))
                        Assert.That(repository.Writes, Is.EqualTo(1))
                        Assert.That(repository.Activate().State[2].Event, Is.EqualTo(RepositoryEventType.RepositoryTypeSet RepositoryType.Public))
                    | "deleted after write" ->
                        Assert.That(branch.Writes, Is.EqualTo(2))
                        Assert.That(repository.Writes, Is.Zero)
                    | "rebound" -> Assert.That(repository.Writes, Is.Zero)
                    | _ ->
                        Assert.That(repository.Writes, Is.Zero)
                        Assert.That(branch.Writes, Is.Zero)
                finally
                    memoryCache.RemoveBranchNameEntry(repo, name)
            }
            :> Task)
