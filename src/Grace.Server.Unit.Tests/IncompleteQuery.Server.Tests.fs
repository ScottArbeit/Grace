namespace Grace.Server.Unit.Tests

open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Tests
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.IO
open System.Text
open System.Threading.Tasks

/// Exercises HTTP callers against scripted pages. No grain reference can leave the test process.
[<NonParallelizable>]
type IncompleteQueryTests() =
    let owner, org, repo = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

    /// Run the real handler with the supplied in-memory actor and reject all other actor requests.
    let runPages
        (roots: obj array)
        retries
        (failedPage: int)
        (firstRows: obj array)
        (body: string)
        handler
        (prepare: unit -> Task<(Type -> obj -> obj option) * (unit -> unit)>)
        =
        let mutable resolve = fun (_: Type) (_: obj) -> None
        let unexpected = System.Collections.Concurrent.ConcurrentQueue<string>()

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                match resolve kind key with
                | Some actor -> actor
                | None ->
                    unexpected.Enqueue kind.Name
                    failwith kind.Name)

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let logger = ApplicationContext.loggerFactory
                let provider, previous = Grace.Actors.Context.actorStateStorageProvider, Grace.Actors.Context.cosmosContainer

                let pages =
                    [
                        if failedPage = 2 then
                            yield Ok firstRows
                        for _ in 0..retries do
                            yield Error(TimeoutException("scripted query timeout") :> exn)
                    ]

                let precedingReads = if Array.isEmpty roots then 0 else 1
                let mutable opened = 0

                let container =
                    RecordingCosmosContainer(fun _ ->
                        opened <- opened + 1
                        if opened <= precedingReads then [ Ok roots ] else pages)

                try
                    ApplicationContext.loggerFactory <- NullLoggerFactory.Instance
                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                    Grace.Actors.Context.setCosmosContainer container
                    let! actorFor, verify = prepare ()
                    resolve <- actorFor
                    let context = EntityNotFoundAnswers.createContext []

                    context.Items[nameof GraceIds] <-
                        { GraceIds.Default with
                            OwnerId = owner
                            OrganizationId = org
                            RepositoryId = repo
                            OwnerIdString = string owner
                            OrganizationIdString = string org
                            RepositoryIdString = string repo
                        }

                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
                    let! answer = EntityNotFoundAnswers.run handler context
                    Assert.That(container.Received.Count, Is.EqualTo(1 + precedingReads), answer.Body)
                    Assert.That(container.PagesRead, Is.EqualTo(failedPage + retries + precedingReads))
                    Assert.That(unexpected, Is.Empty)
                    verify ()
                    Assert.That(answer.Status, Is.EqualTo 503, answer.Body)
                    Assert.That(answer.Body, Does.Contain("try again").IgnoreCase)
                    Assert.That(answer.Body, Does.Not.Contain "scripted query timeout")
                finally
                    Grace.Actors.Context.setCosmosContainer previous
                    Grace.Actors.Context.setActorStateStorageProvider provider
                    ApplicationContext.loggerFactory <- logger
            })

    /// Fail the initial query after any configured retries.
    let runWithRetries = runPages [||]

    /// Most callers read the failing page once.
    let run = runWithRetries 0

    /// Only the parent may be consulted. A failed page must leave its original Created event intact.
    let parent (kind: Type) (key: Guid) (actor: Grain) (state: PhysicalDeletionTestState<'Event>) =
        task {
            let grainId = GrainId.Create(GrainType.Create "query-test", GrainIdKeyExtensions.CreateGuidKey key)
            ActorTestHarness.attachGrain actor grainId Grace.Actors.Context.orleansClient ignore
            do! actor.OnActivateAsync(Threading.CancellationToken.None)
            let actorFor requested id = if requested = kind && id = box key then Some(box actor) else None

            let verify () =
                Assert.That(state.WriteCount, Is.Zero)
                Assert.That(state.ClearCount, Is.Zero)
                Assert.That(state.DurableEvents.Count, Is.EqualTo 1)

            return actorFor, verify
        }

    /// Even Force must wait for a complete child list before dispatching any delete.
    [<TestCase(true, false, 1); TestCase(true, true, 1); TestCase(true, false, 2); TestCase(true, true, 2)>]
    [<TestCase(false, false, 1); TestCase(false, true, 1); TestCase(false, false, 2); TestCase(false, true, 2)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ParentDelete(isOwner: bool, force: bool, page: int) =
        let metadata = EventMetadata.New "created" "test"
        let organization: Grace.Types.Organization.OrganizationEvent = { Event = Grace.Types.Organization.Created(org, "org", owner); Metadata = metadata }
        let body = serialize {| Force = force; DeleteReason = "synthetic" |}

        if isOwner then
            let row = Grace.Actors.Services.OrganizationEventValue(State = [| organization |])

            run page [| box row |] body Owner.Delete (fun () ->
                let created: Grace.Types.Owner.OwnerEvent = { Event = Grace.Types.Owner.Created(owner, "owner"); Metadata = metadata }
                let state = PhysicalDeletionTestState([ created ], false)
                parent typeof<IOwnerActor> owner (Grace.Actors.Owner.OwnerActor(state)) state)
        else
            let repository: Grace.Types.Repository.RepositoryEvent =
                { Event = Grace.Types.Repository.Created("repo", repo, owner, org, ObjectStorageProvider.AzureBlobStorage); Metadata = metadata }

            let row = Grace.Actors.Services.RepositoryEventValue(State = [| repository |])

            run page [| box row |] body Organization.Delete (fun () ->
                let state = PhysicalDeletionTestState([ organization ], false)
                parent typeof<IOrganizationActor> org (Grace.Actors.Organization.OrganizationActor(state)) state)

    /// A number cache miss may need a second page after an empty first page.
    [<TestCase(1); TestCase(2)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.WorkItemNumber(page: int) = run page [||] """{"WorkItemId":"1677"}""" WorkItem.Get IncompleteQueryTests.NumberMiss

    /// A failed number lookup must stop AddSummary before it reads the requested PromotionSet or writes anything.
    [<TestCase(1); TestCase(2)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AddSummaryNumber(page: int) =
        let body = serialize {| WorkItemId = "1677"; SummaryContent = "summary"; PromotionSetId = string (Guid.NewGuid()) |}
        run page [||] body WorkItem.AddSummary IncompleteQueryTests.NumberMiss

    /// Only the number cache may be consulted before the scripted query fails.
    static member private NumberMiss() : Task<(Type -> obj -> obj option) * (unit -> unit)> =
        let number =
            ActorTestHarness.dispatchProxy<IWorkItemNumberActor>(fun methodInfo _ ->
                if methodInfo.Name <> "GetWorkItemId" then
                    failwith methodInfo.Name

                box (Task.FromResult(None: Guid option)))

        Task.FromResult((fun kind _ -> if kind = typeof<IWorkItemNumberActor> then Some(box number) else None), ignore)

    /// Assign must not dispatch a command using the sole match on an incomplete first page.
    member private _.CheckAssign(sha: bool, blake: bool, page: int, retries: int) =
        let full = String('a', 64)

        let root =
            DirectoryVersion.CreateWithHashes
                (Guid.NewGuid())
                owner
                org
                repo
                (RelativePath Constants.RootDirectoryPath)
                (Sha256Hash full)
                (Blake3Hash full)
                (ResizeArray())
                (ResizeArray())
                0L

        let created: Grace.Types.DirectoryVersion.DirectoryVersionEvent =
            { Event = Grace.Types.DirectoryVersion.Created root; Metadata = EventMetadata.New "created" "test" }

        let row = Grace.Actors.Services.DirectoryVersionEventValue(State = [| created |])
        let body = serialize {| Sha256Hash = (if sha then full else ""); Blake3Hash = (if blake then full else "") |}
        runWithRetries retries page [| box row |] body Branch.Assign (fun () -> Task.FromResult((fun _ _ -> None), ignore))

    /// Single-hash queries propagate a failed read immediately.
    [<TestCase(true, false, 1); TestCase(true, false, 2); TestCase(false, true, 1); TestCase(false, true, 2)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.AssignByHash(sha: bool, blake: bool, page: int) = this.CheckAssign(sha, blake, page, 0)

    /// The combined query retries the same page. Keep failing it until the configured retries run out.
    [<TestCase(1); TestCase(2)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.AssignByBothHashes(page: int) = this.CheckAssign(true, true, page, Seq.length Constants.backoffWithJitter)

    /// Two roots have the same hashes. One live Save on an incomplete page cannot settle which root to assign.
    [<TestCase(1); TestCase(2)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AssignByLiveReference(page: int) =
        let full = String('b', 64)
        let first = Guid.NewGuid()
        let metadata = EventMetadata.New "created" "test"

        let rootRow id =
            let root =
                DirectoryVersion.CreateWithHashes
                    id
                    owner
                    org
                    repo
                    (RelativePath Constants.RootDirectoryPath)
                    (Sha256Hash full)
                    (Blake3Hash full)
                    (ResizeArray())
                    (ResizeArray())
                    0L

            let created: Grace.Types.DirectoryVersion.DirectoryVersionEvent = { Event = Grace.Types.DirectoryVersion.Created root; Metadata = metadata }
            box (Grace.Actors.Services.DirectoryVersionEventValue(State = [| created |]))

        let save: Grace.Types.Reference.ReferenceEvent =
            {
                Event =
                    Grace.Types.Reference.ReferenceEventType.Created(
                        Guid.NewGuid(),
                        owner,
                        org,
                        repo,
                        Guid.NewGuid(),
                        first,
                        Sha256Hash full,
                        Blake3Hash full,
                        ReferenceType.Save,
                        "save",
                        Seq.empty,
                        System.Text.Json.Serialization.Skippable.Skip
                    )
                Metadata = metadata
            }

        let reference = Grace.Actors.Services.ReferenceEventValue(State = [| save |])
        let body = serialize {| Sha256Hash = full; Blake3Hash = full |}

        runPages [| rootRow first; rootRow (Guid.NewGuid()) |] 0 page [| box reference |] body Branch.Assign (fun () ->
            Task.FromResult((fun _ _ -> None), ignore))
