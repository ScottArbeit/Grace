namespace Grace.Server.Unit.Tests

open Grace.Actors.Extensions.MemoryCache
open Microsoft.Extensions.Caching.Memory
open NUnit.Framework
open System

/// Covers DeletedStateGeneration's ordinary publishing and forgetting of a Repository's cached deleted state (#1220).
/// Each test runs its steps in order on one thread over its own cache.
[<Parallelizable(ParallelScope.All)>]
type DeletedStateGenerationTests() =

    let exists = Grace.Shared.Constants.MemoryCache.Exists
    let doesNotExist = Grace.Shared.Constants.MemoryCache.DoesNotExist

    /// A fresh cache, generation, and Repository ID for one test.
    let fresh () = new Microsoft.Extensions.Caching.Memory.MemoryCache(MemoryCacheOptions()), DeletedStateGeneration(), Guid.NewGuid()

    /// Publishing with no Forget since the read caches the answer.
    [<Test>]
    member _.``a publish with no forget since its read caches the answer``() =
        let cache, generation, repositoryId = fresh ()
        use _ = cache
        let observed = generation.Read()

        Assert.Multiple(fun () ->
            Assert.That(generation.TryPublish(cache, repositoryId, observed, exists), Is.True)
            Assert.That(cache.GetDeletedRepositoryIdEntry repositoryId, Is.EqualTo(Some exists)))

    /// An answer read after a Forget is cached.
    [<Test>]
    member _.``a publish read after a forget caches the answer``() =
        let cache, generation, repositoryId = fresh ()
        use _ = cache
        generation.Forget(cache, repositoryId)
        let observed = generation.Read()

        Assert.Multiple(fun () ->
            Assert.That(generation.TryPublish(cache, repositoryId, observed, doesNotExist), Is.True)
            Assert.That(cache.GetDeletedRepositoryIdEntry repositoryId, Is.EqualTo(Some doesNotExist)))

    /// Forgetting one Repository leaves another Repository's cached answer in place.
    [<Test>]
    member _.``forgetting one repository leaves another's cached answer``() =
        let cache, generation, forgotten = fresh ()
        use _ = cache
        let kept = Guid.NewGuid()

        generation.TryPublish(cache, forgotten, generation.Read(), exists) |> ignore

        generation.TryPublish(cache, kept, generation.Read(), exists) |> ignore

        generation.Forget(cache, forgotten)

        Assert.Multiple(fun () ->
            Assert.That(cache.GetDeletedRepositoryIdEntry kept, Is.EqualTo(Some exists))
            Assert.That(cache.GetDeletedRepositoryIdEntry forgotten, Is.EqualTo(None: string option)))

    /// A Forget removes the Repository's cached answer and advances the generation by exactly one.
    [<Test>]
    member _.``a forget removes the cached answer and advances the generation once``() =
        let cache, generation, repositoryId = fresh ()
        use _ = cache

        generation.TryPublish(cache, repositoryId, generation.Read(), exists) |> ignore

        let before = generation.Read()
        generation.Forget(cache, repositoryId)

        Assert.Multiple(fun () ->
            Assert.That(cache.GetDeletedRepositoryIdEntry repositoryId, Is.EqualTo(None: string option))
            Assert.That(generation.Read(), Is.EqualTo(before + 1L)))


/// Covers the production lookup `Services.repositoryIsDeleted` against a real Repository actor in the grain test process
/// (#1220). The lookup reaches the actor through the process-wide grain factory, so it runs only there.
type RepositoryDeletedStateLookupTests() =

    /// A Repository that isn't deleted: its answer is None, and the lookup caches it as existing.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.RepositoryIsDeletedAnswersNoneAndCachesExistsForARepositoryThatIsNotDeleted() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()

            let created: Grace.Types.Repository.RepositoryEvent =
                {
                    Event =
                        Grace.Types.Repository.RepositoryEventType.Initialized(
                            "deleted-state-lookup",
                            repositoryId,
                            ownerId,
                            organizationId,
                            Grace.Types.Common.ObjectStorageProvider.AzureBlobStorage
                        )
                    Metadata = Grace.Types.Common.EventMetadata.New "create" "test"
                }

            let document =
                Grace.Server.Tests.StoredGrainDocument<Collections.Generic.List<Grace.Types.Repository.RepositoryEvent>>(
                    (fun events -> box (Collections.Generic.List<_>(events))),
                    (fun stored -> Collections.Generic.List<_>(unbox<Collections.Generic.List<Grace.Types.Repository.RepositoryEvent>> stored)),
                    (fun () -> Collections.Generic.List<_>())
                )

            document.Document <- Some(box (Collections.Generic.List<_>([ created ])))

            let repository = ref Unchecked.defaultof<Grace.Actors.Interfaces.IRepositoryActor>

            let factory =
                Grace.Server.Tests.ActorTestHarness.grainFactory (fun grainInterface key ->
                    if
                        grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor>
                        && unbox<Guid> key = repositoryId
                    then
                        box repository.Value
                    else
                        failwith $"Unexpected grain {grainInterface.Name} {key}.")

            let observed = ref None

            do!
                Grace.Server.Tests.ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let actor = Grace.Actors.Repository.RepositoryActor(document.Activate(), factory)

                        Grace.Server.Tests.ActorTestHarness.attachGrain
                            actor
                            (Orleans.Runtime.GrainId.Create(
                                Orleans.Runtime.GrainType.Create("repository"),
                                Orleans.Runtime.GrainIdKeyExtensions.CreateGuidKey(repositoryId)
                            ))
                            factory
                            ignore

                        do! actor.OnActivateAsync(Threading.CancellationToken.None)
                        repository.Value <- actor :> Grace.Actors.Interfaces.IRepositoryActor

                        let! answer = Grace.Actors.Services.repositoryIsDeleted $"{repositoryId}" "deleted-state-lookup"
                        observed.Value <- Some(answer, Grace.Shared.Utilities.memoryCache.GetDeletedRepositoryIdEntry repositoryId)
                    }
                    :> Threading.Tasks.Task)

            let answer, cached = observed.Value.Value

            Assert.Multiple(fun () ->
                Assert.That(answer, Is.EqualTo(None: string option))
                Assert.That(cached, Is.EqualTo(Some Grace.Shared.Constants.MemoryCache.Exists)))
        }
