namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open Orleans
open Orleans.Runtime
open Orleans.Storage
open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Case variants use the same OwnerName grain and the same cached ID, without retrying other spellings.
[<NonParallelizable>]
type OwnerNameLookupTests() =

    /// A second spelling should hit the entry populated by the first lookup.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OwnerSpellingsShareOneGrainRead() =
        let ownerId = Guid.NewGuid()
        let mixed = $"MixedCase-{Guid.NewGuid():N}"
        let reads = ResizeArray<string>()

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind
                   <> typeof<Grace.Actors.Interfaces.IOwnerNameActor> then
                    failwith $"Unexpected grain {kind.Name}."

                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IOwnerNameActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetOwnerId" ->
                        reads.Add(unbox<string> key)
                        box (Task.FromResult(Some ownerId))
                    | name -> failwith $"Unexpected OwnerName call {name}.")
                |> box)

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                try
                    let! first = Services.resolveOwnerId String.Empty mixed "mixed"
                    let! second = Services.resolveOwnerId String.Empty (mixed.ToUpperInvariant()) "upper"
                    Assert.That(first, Is.EqualTo(Some(string ownerId)))
                    Assert.That(second, Is.EqualTo(first))
                    Assert.That(reads, Is.EqualTo [ mixed.ToLowerInvariant() ])
                    Assert.That(memoryCache.GetOwnerIdEntry ownerId, Is.EqualTo(Some Grace.Shared.Constants.MemoryCache.Exists))
                    memoryCache.RemoveOwnerNameEntry(mixed.ToLowerInvariant())
                    Assert.That(memoryCache.GetOwnerNameEntry mixed, Is.EqualTo(None: OwnerId option))
                finally
                    memoryCache.RemoveOwnerNameEntry mixed
                    memoryCache.RemoveOwnerNameEntry(mixed.ToUpperInvariant())
                    memoryCache.RemoveOwnerIdEntry ownerId
            }
            :> Task)

    /// Only the current holder can recase its name. Save the requested spelling and clear the shared key once.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OwnerCaseOnlyRenameKeepsRequestedSpelling() =
        let ownerId = Guid.NewGuid()
        let original = $"Original-{Guid.NewGuid():N}"
        let requested = original.ToUpperInvariant()
        let clears = ResizeArray<string>()

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind <> typeof<IOwnerNameActor>
                   || unbox<string> key <> original.ToLowerInvariant() then
                    failwith $"Unexpected name lookup {kind.Name} {key}."

                ActorTestHarness.dispatchProxy<IOwnerNameActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetOwnerId" -> box (Task.FromResult(Some ownerId))
                    | "ClearOwnerId" ->
                        clears.Add(unbox<string> key)
                        box Task.CompletedTask
                    | name -> failwith $"Unexpected OwnerName call {name}.")
                |> box)

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let previous = Grace.Actors.Context.pubSubSettings
                Grace.Actors.Context.setPubSubSettings GracePubSubSettings.Empty

                try
                    let! onCreate = Services.ownerNameExists None requested "create"
                    let! otherOwner = Services.ownerNameExists (Some(Guid.NewGuid())) requested "other"
                    let! sameOwner = Services.ownerNameExists (Some ownerId) requested "same"
                    Assert.That(onCreate, Is.True)
                    Assert.That(otherOwner, Is.True)
                    Assert.That(sameOwner, Is.False)

                    let created: Grace.Types.Owner.OwnerEvent =
                        { Event = Grace.Types.Owner.OwnerEventType.Created(ownerId, original); Metadata = EventMetadata.New "created" "test" }

                    let state = Grace.Server.Unit.Tests.PhysicalDeletionTestState([ created ], false)
                    let actor = Grace.Actors.Owner.OwnerActor(state)
                    let grainId = GrainId.Create(GrainType.Create("owner"), GrainIdKeyExtensions.CreateGuidKey ownerId)
                    ActorTestHarness.attachGrain actor grainId factory ignore
                    do! actor.OnActivateAsync Threading.CancellationToken.None
                    let! result = (actor :> IOwnerActor).Handle (Grace.Types.Owner.OwnerCommand.SetName requested) (EventMetadata.New "rename" "test")
                    Assert.That(Result.isOk result, Is.True, $"%A{result}")
                    Assert.That(clears, Is.EqualTo [ original.ToLowerInvariant() ])
                    let! current = (actor :> IOwnerActor).Get "read"
                    Assert.That(current.OwnerName, Is.EqualTo requested)
                    let _, stored, _ = Services.ownerNames (state.DurableEvents.ToArray())
                    Assert.That(stored, Is.EqualTo requested)
                finally
                    Grace.Actors.Context.setPubSubSettings previous
                    memoryCache.RemoveOwnerNameEntry original
                    memoryCache.RemoveOwnerIdEntry ownerId
            }
            :> Task)

/// Covers the server's in-memory organization- and repository-name entries (#1176): a name is cached within its owner
/// (and organization), under one key for every spelling storage treats as the same name, and create, rename and delete
/// drop the entries they make stale.
///
/// Every test uses fresh owner and organization IDs and a fresh name, so tests share the process cache without meeting.
[<Parallelizable(ParallelScope.All)>]
type NameCacheScopeTests() =

    let correlationId = "name-cache-scope-test"
    let deleteReason: DeleteReason = "name-cache-scope-test"

    /// Returns a mixed-case name no other test uses, shaped like the common names that repeat across owners.
    let freshName (stem: string) = $"{stem}-{Guid.NewGuid():N}"

    /// Resolves an organization name under an owner through the server's resolver.
    let resolveOrganization (ownerId: OwnerId) organizationName =
        (Services.resolveOrganizationId ownerId String.Empty organizationName correlationId)
            .GetAwaiter()
            .GetResult()

    /// Resolves a repository name under an owner and organization through the server's resolver.
    let resolveRepository (ownerId: OwnerId) (organizationId: OrganizationId) repositoryName =
        (Services.resolveRepositoryId ownerId organizationId String.Empty repositoryName correlationId)
            .GetAwaiter()
            .GetResult()

    let noOrganization: OrganizationId option = None
    let noRepository: RepositoryId option = None

    [<Test>]
    member _.``each owner's cached organization name resolves to that owner's organization``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let firstOrganizationId = Guid.NewGuid()
        let secondOrganizationId = Guid.NewGuid()
        let organizationName = freshName "Sandbox"

        memoryCache.CreateOrganizationNameEntry firstOwnerId organizationName firstOrganizationId
        memoryCache.CreateOrganizationNameEntry secondOwnerId organizationName secondOrganizationId

        Assert.That(resolveOrganization firstOwnerId organizationName, Is.EqualTo(Some $"{firstOrganizationId}"))
        Assert.That(resolveOrganization secondOwnerId organizationName, Is.EqualTo(Some $"{secondOrganizationId}"))

    [<Test>]
    member _.``an organization name is cached under one key for every spelling storage treats as the same``() =
        let ownerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let organizationName = freshName "Sandbox"

        memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationId

        Assert.That(memoryCache.GetOrganizationNameEntry ownerId (organizationName.ToLowerInvariant()), Is.EqualTo(Some organizationId))
        Assert.That(memoryCache.GetOrganizationNameEntry ownerId (organizationName.ToUpperInvariant()), Is.EqualTo(Some organizationId))
        Assert.That(resolveOrganization ownerId (organizationName.ToLowerInvariant()), Is.EqualTo(Some $"{organizationId}"))

        memoryCache.RemoveOrganizationNameEntry ownerId (organizationName.ToUpperInvariant())

        Assert.That(memoryCache.GetOrganizationNameEntry ownerId organizationName, Is.EqualTo noOrganization)

    [<Test>]
    member _.``removing an organization name under one owner keeps the same name under another owner``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let secondOrganizationId = Guid.NewGuid()
        let organizationName = freshName "Sandbox"

        memoryCache.CreateOrganizationNameEntry firstOwnerId organizationName (Guid.NewGuid())
        memoryCache.CreateOrganizationNameEntry secondOwnerId organizationName secondOrganizationId

        memoryCache.RemoveOrganizationNameEntry firstOwnerId organizationName

        Assert.That(memoryCache.GetOrganizationNameEntry firstOwnerId organizationName, Is.EqualTo noOrganization)
        Assert.That(memoryCache.GetOrganizationNameEntry secondOwnerId organizationName, Is.EqualTo(Some secondOrganizationId))

    [<Test>]
    member _.``an organization create drops the created name under the event's owner, in any spelling``() =
        // The prior owner and name differ from the event's, so only the event's values can find the entry to drop.
        let priorOwnerId = Guid.NewGuid()
        let priorName = freshName "Prior"
        let createdOwnerId = Guid.NewGuid()
        let createdName = freshName "Sandbox"
        let organizationId = Guid.NewGuid()
        let priorOrganizationId = Guid.NewGuid()

        memoryCache.CreateOrganizationNameEntry createdOwnerId (createdName.ToLowerInvariant()) (Guid.NewGuid())
        memoryCache.CreateOrganizationNameEntry priorOwnerId priorName priorOrganizationId

        forgetStaleOrganizationNames
            memoryCache
            priorOwnerId
            priorName
            (Grace.Types.Organization.OrganizationEventType.Created(organizationId, createdName, createdOwnerId))

        Assert.That(memoryCache.GetOrganizationNameEntry createdOwnerId (createdName.ToLowerInvariant()), Is.EqualTo noOrganization)
        Assert.That(memoryCache.GetOrganizationNameEntry priorOwnerId priorName, Is.EqualTo(Some priorOrganizationId))

    [<Test>]
    member _.``an organization rename or delete drops its names under its owner only``() =
        let ownerId = Guid.NewGuid()
        let otherOwnerId = Guid.NewGuid()
        let otherOrganizationId = Guid.NewGuid()
        let currentName = freshName "Sandbox"
        let newName = freshName "Docs"

        let cases: (Grace.Types.Organization.OrganizationEventType * string list) list =
            [
                Grace.Types.Organization.OrganizationEventType.NameSet newName, [ currentName; newName ]
                Grace.Types.Organization.OrganizationEventType.LogicalDeleted(false, deleteReason), [ currentName ]
                Grace.Types.Organization.OrganizationEventType.PhysicalDeleted, [ currentName ]
            ]

        for eventType, dropped in cases do
            for name in [ currentName; newName ] do
                memoryCache.CreateOrganizationNameEntry ownerId name (Guid.NewGuid())
                memoryCache.CreateOrganizationNameEntry otherOwnerId name otherOrganizationId

            forgetStaleOrganizationNames memoryCache ownerId currentName eventType

            for name in dropped do
                Assert.That(memoryCache.GetOrganizationNameEntry ownerId name, Is.EqualTo noOrganization, $"{eventType}: {name}")

            for name in [ currentName; newName ] do
                Assert.That(memoryCache.GetOrganizationNameEntry otherOwnerId name, Is.EqualTo(Some otherOrganizationId), $"{eventType}: {name}")

    [<Test>]
    member _.``each owner's cached repository name resolves to that owner's repository``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let firstOrganizationId = Guid.NewGuid()
        let secondOrganizationId = Guid.NewGuid()
        let firstRepositoryId = Guid.NewGuid()
        let secondRepositoryId = Guid.NewGuid()
        let repositoryName = freshName "Hello"

        memoryCache.CreateRepositoryNameEntry firstOwnerId firstOrganizationId repositoryName firstRepositoryId
        memoryCache.CreateRepositoryNameEntry secondOwnerId secondOrganizationId repositoryName secondRepositoryId

        Assert.That(resolveRepository firstOwnerId firstOrganizationId repositoryName, Is.EqualTo(Some firstRepositoryId))
        Assert.That(resolveRepository secondOwnerId secondOrganizationId repositoryName, Is.EqualTo(Some secondRepositoryId))
        Assert.That(memoryCache.GetRepositoryNameEntry secondOwnerId firstOrganizationId repositoryName, Is.EqualTo noRepository)

    [<Test>]
    member _.``each organization's cached repository name under one owner resolves to that organization's repository``() =
        let ownerId = Guid.NewGuid()
        let firstOrganizationId = Guid.NewGuid()
        let secondOrganizationId = Guid.NewGuid()
        let firstRepositoryId = Guid.NewGuid()
        let secondRepositoryId = Guid.NewGuid()
        let repositoryName = freshName "Hello"

        memoryCache.CreateRepositoryNameEntry ownerId firstOrganizationId repositoryName firstRepositoryId
        memoryCache.CreateRepositoryNameEntry ownerId secondOrganizationId repositoryName secondRepositoryId

        Assert.That(resolveRepository ownerId firstOrganizationId repositoryName, Is.EqualTo(Some firstRepositoryId))
        Assert.That(resolveRepository ownerId secondOrganizationId repositoryName, Is.EqualTo(Some secondRepositoryId))

    [<Test>]
    member _.``a repository name is cached under one key for every spelling storage treats as the same``() =
        let ownerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let repositoryId = Guid.NewGuid()
        let repositoryName = freshName "Hello"

        memoryCache.CreateRepositoryNameEntry ownerId organizationId repositoryName repositoryId

        Assert.That(memoryCache.GetRepositoryNameEntry ownerId organizationId (repositoryName.ToLowerInvariant()), Is.EqualTo(Some repositoryId))

        Assert.That(memoryCache.GetRepositoryNameEntry ownerId organizationId (repositoryName.ToUpperInvariant()), Is.EqualTo(Some repositoryId))

        Assert.That(resolveRepository ownerId organizationId (repositoryName.ToLowerInvariant()), Is.EqualTo(Some repositoryId))

        memoryCache.RemoveRepositoryNameEntry ownerId organizationId (repositoryName.ToUpperInvariant())

        Assert.That(memoryCache.GetRepositoryNameEntry ownerId organizationId repositoryName, Is.EqualTo noRepository)

    [<Test>]
    member _.``a repository create drops the created name under the event's owner and organization, in any spelling``() =
        // The prior scope and name differ from the event's, so only the event's values can find the entry to drop.
        let priorOwnerId = Guid.NewGuid()
        let priorOrganizationId = Guid.NewGuid()
        let priorName = freshName "Prior"
        let priorRepositoryId = Guid.NewGuid()
        let createdOwnerId = Guid.NewGuid()
        let createdOrganizationId = Guid.NewGuid()
        let createdName = freshName "Hello"

        memoryCache.CreateRepositoryNameEntry createdOwnerId createdOrganizationId (createdName.ToLowerInvariant()) (Guid.NewGuid())
        memoryCache.CreateRepositoryNameEntry priorOwnerId priorOrganizationId priorName priorRepositoryId

        forgetStaleRepositoryNames
            memoryCache
            priorOwnerId
            priorOrganizationId
            priorName
            (Grace.Types.Repository.RepositoryEventType.Created(
                createdName,
                Guid.NewGuid(),
                createdOwnerId,
                createdOrganizationId,
                ObjectStorageProvider.AzureBlobStorage
            ))

        Assert.That(memoryCache.GetRepositoryNameEntry createdOwnerId createdOrganizationId (createdName.ToLowerInvariant()), Is.EqualTo noRepository)
        Assert.That(memoryCache.GetRepositoryNameEntry priorOwnerId priorOrganizationId priorName, Is.EqualTo(Some priorRepositoryId))

    [<Test>]
    member _.``a repository rename or delete drops its names under its owner and organization only``() =
        let ownerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let otherOwnerId = Guid.NewGuid()
        let otherOrganizationId = Guid.NewGuid()
        let otherRepositoryId = Guid.NewGuid()
        let currentName = freshName "Hello"
        let newName = freshName "World"

        let cases: (Grace.Types.Repository.RepositoryEventType * string list) list =
            [
                Grace.Types.Repository.RepositoryEventType.NameSet newName, [ currentName; newName ]
                Grace.Types.Repository.RepositoryEventType.LogicalDeleted(false, deleteReason), [ currentName ]
                Grace.Types.Repository.RepositoryEventType.PhysicalDeleted, [ currentName ]
            ]

        for eventType, dropped in cases do
            for name in [ currentName; newName ] do
                memoryCache.CreateRepositoryNameEntry ownerId organizationId name (Guid.NewGuid())
                memoryCache.CreateRepositoryNameEntry otherOwnerId organizationId name otherRepositoryId
                memoryCache.CreateRepositoryNameEntry ownerId otherOrganizationId name otherRepositoryId

            forgetStaleRepositoryNames memoryCache ownerId organizationId currentName eventType

            for name in dropped do
                Assert.That(memoryCache.GetRepositoryNameEntry ownerId organizationId name, Is.EqualTo noRepository, $"{eventType}: {name}")

            for name in [ currentName; newName ] do
                Assert.That(memoryCache.GetRepositoryNameEntry otherOwnerId organizationId name, Is.EqualTo(Some otherRepositoryId), $"{eventType}: {name}")

                Assert.That(memoryCache.GetRepositoryNameEntry ownerId otherOrganizationId name, Is.EqualTo(Some otherRepositoryId), $"{eventType}: {name}")

    [<Test>]
    member _.``a physical deletion releases the created name and the current name, once each regardless of case``() =
        Assert.That(namesReleasedByPhysicalDeletion (Some "Before") "After", Is.EqualTo([ "Before"; "After" ]))
        Assert.That(namesReleasedByPhysicalDeletion (Some "Sandbox") "sandbox", Is.EqualTo([ "Sandbox" ]))
        Assert.That(namesReleasedByPhysicalDeletion None "sandbox", Is.EqualTo([ "sandbox" ]))

    [<Test>]
    member _.``the created name is read from the stored events, after a rename``() =
        let metadata = Grace.Types.Common.EventMetadata.New "name-cache-scope-test" "test"

        let organizationEvents: Grace.Types.Organization.OrganizationEvent list =
            [
                { Event = Grace.Types.Organization.OrganizationEventType.Created(Guid.NewGuid(), "Before", Guid.NewGuid()); Metadata = metadata }
                { Event = Grace.Types.Organization.OrganizationEventType.NameSet "After"; Metadata = metadata }
            ]

        let repositoryEvents: Grace.Types.Repository.RepositoryEvent list =
            [
                {
                    Event =
                        Grace.Types.Repository.RepositoryEventType.Created(
                            "Before",
                            Guid.NewGuid(),
                            Guid.NewGuid(),
                            Guid.NewGuid(),
                            ObjectStorageProvider.AzureBlobStorage
                        )
                    Metadata = metadata
                }
                { Event = Grace.Types.Repository.RepositoryEventType.NameSet "After"; Metadata = metadata }
            ]

        Assert.That(createdOrganizationName organizationEvents, Is.EqualTo(Some "Before"))
        Assert.That(createdRepositoryName repositoryEvents, Is.EqualTo(Some "Before"))
        Assert.That(createdOrganizationName [], Is.EqualTo(None: string option))

/// Exercises cold lookups with the event histories a query can return, including empty continuation pages.
[<Parallelizable(ParallelScope.All)>]
type StoredNameTests() =

    let metadata = EventMetadata.New "stored-name" "test"

    /// Supplies a finite sequence of pages without a storage connection.
    let resolve name (pages: seq<Guid * string * string option> list) =
        let remaining = System.Collections.Generic.Queue<seq<Guid * string * string option>>(pages)
        Services.findNameHolder name (fun () -> remaining.Count > 0) (fun () -> Task.FromResult(remaining.Dequeue()))

    /// An Owner has no created-name fallback, even after several renames.
    [<Test>]
    member _.``only the last saved Owner name resolves``() =
        task {
            let ownerId = Guid.NewGuid()

            let history: Grace.Types.Owner.OwnerEvent array =
                [|
                    { Event = Grace.Types.Owner.OwnerEventType.Created(ownerId, "First"); Metadata = metadata }
                    { Event = Grace.Types.Owner.OwnerEventType.NameSet "Second"; Metadata = metadata }
                    { Event = Grace.Types.Owner.OwnerEventType.NameSet "Third"; Metadata = metadata }
                |]

            let page = Seq.singleton (Services.ownerNames history)
            let! created = resolve "First" [ page ]
            let! previous = resolve "Second" [ page ]
            let! current = resolve "THIRD" [ page ]
            Assert.That(created, Is.EqualTo(None: OwnerId option))
            Assert.That(previous, Is.EqualTo(None: OwnerId option))
            Assert.That(current, Is.EqualTo(Some ownerId))
        }

    /// A later page can supersede a created-name match. An intermediate name never qualifies.
    [<TestCase("Organization")>]
    [<TestCase("Repository")>]
    member _.``the current holder wins even after a fallback and an empty page``(kind: string) =
        task {
            let ownerId, organizationId = Guid.NewGuid(), Guid.NewGuid()
            let firstId, secondId = Guid.NewGuid(), Guid.NewGuid()

            /// Models two records in one scope that were renamed in succession.
            let candidate id created current =
                if kind = "Organization" then
                    Services.organizationNames [| { Event = Grace.Types.Organization.OrganizationEventType.Created(id, created, ownerId); Metadata = metadata }
                                                  { Event = Grace.Types.Organization.OrganizationEventType.NameSet "Middle"; Metadata = metadata }
                                                  { Event = Grace.Types.Organization.OrganizationEventType.NameSet current; Metadata = metadata } |]
                else
                    Services.repositoryNames [| {
                                                    Event =
                                                        Grace.Types.Repository.RepositoryEventType.Created(
                                                            created,
                                                            id,
                                                            ownerId,
                                                            organizationId,
                                                            ObjectStorageProvider.AzureBlobStorage
                                                        )
                                                    Metadata = metadata
                                                }
                                                { Event = Grace.Types.Repository.RepositoryEventType.NameSet "Middle"; Metadata = metadata }
                                                { Event = Grace.Types.Repository.RepositoryEventType.NameSet current; Metadata = metadata } |]

            let first = Seq.singleton (candidate firstId "Alpha" "Beta")
            let second = Seq.singleton (candidate secondId "Gamma" "ALPHA")
            let! fallback = resolve "alpha" [ first; Seq.empty ]
            let! holder = resolve "alpha" [ first; Seq.empty; second ]
            let! earlierHolder = resolve "alpha" [ second; first ]
            let! previous = resolve "Middle" [ first; second ]
            Assert.That(fallback, Is.EqualTo(Some firstId))
            Assert.That(holder, Is.EqualTo(Some secondId))
            Assert.That(earlierHolder, Is.EqualTo(Some secondId))
            Assert.That(previous, Is.EqualTo(None: Guid option))
        }

    /// On a rejected write the next lookup must read the saved name, without seeing the proposed name in either cache.
    [<Test>]
    member _.``a failed Owner rename leaves the saved name resolvable``() =
        task {
            let ownerId = Guid.NewGuid()
            let oldName, newName = $"Old-{Guid.NewGuid():N}", $"New-{Guid.NewGuid():N}"

            let history: Grace.Types.Owner.OwnerEvent array =
                [|
                    { Event = Grace.Types.Owner.OwnerEventType.Created(ownerId, oldName); Metadata = metadata }
                |]

            let cleared = ResizeArray<string>()
            memoryCache.CreateOwnerNameEntry oldName ownerId
            Assert.That(memoryCache.GetOwnerNameEntry(oldName.ToUpperInvariant()), Is.EqualTo(Some ownerId))

            /// Records the name grain clears before the failed save.
            let clear name =
                cleared.Add name
                Task.CompletedTask

            /// Refuses the write after checking that neither name can still answer from the cache.
            let failWrite () =
                Assert.That(cleared, Is.EquivalentTo [ oldName; newName ])
                Assert.That(memoryCache.GetOwnerNameEntry oldName, Is.EqualTo(None: OwnerId option))
                Assert.That(memoryCache.GetOwnerNameEntry newName, Is.EqualTo(None: OwnerId option))
                Task.FromException(InvalidOperationException("Save failed"))

            try
                do! Grace.Actors.Owner.saveOwnerEvent oldName (Grace.Types.Owner.OwnerEventType.NameSet newName) clear failWrite
                Assert.Fail("The failed save must reach the caller.")
            with
            | :? InvalidOperationException as ex -> Assert.That(ex.Message, Is.EqualTo "Save failed")

            let page = Seq.singleton (Services.ownerNames history)
            let! oldId = resolve oldName [ page ]
            let! newId = resolve newName [ page ]
            Assert.That(oldId, Is.EqualTo(Some ownerId))
            Assert.That(newId, Is.EqualTo(None: OwnerId option))
            Assert.That(memoryCache.GetOwnerNameEntry newName, Is.EqualTo(None: OwnerId option))
        }

/// Send SetName through each real actor and reject the write before the new name reaches storage.
[<NonParallelizable>]
type FailedRenameTests() =

    /// Route the in-memory write through the same storage wrapper that retires failed activations in Grace.
    let wrapWrite (stateName: string) grainId (onRetire: unit -> unit) (state: IPersistentState<'T>) =
        let context =
            ActorTestHarness.dispatchProxy<IGrainContext> (fun methodInfo _ ->
                match methodInfo.Name with
                | "Deactivate" ->
                    onRetire ()
                    null
                | name -> failwith $"Unexpected context call {name}.")

        let accessor =
            ActorTestHarness.dispatchProxy<IGrainContextAccessor> (fun methodInfo _ ->
                match methodInfo.Name with
                | "get_GrainContext" -> box context
                | name -> failwith $"Unexpected accessor call {name}.")

        let inner =
            ActorTestHarness.dispatchProxy<IGrainStorage> (fun methodInfo _ ->
                match methodInfo.Name with
                | "WriteStateAsync" -> box (state.WriteStateAsync())
                | name -> failwith $"Unexpected storage call {name}.")

        let storage = RetireOnFailedSave.RetireOnFailedSaveStorage(inner, accessor, Seq.empty) :> IGrainStorage

        ActorTestHarness.dispatchProxy<IPersistentState<'T>> (fun methodInfo arguments ->
            match methodInfo.Name with
            | "WriteStateAsync" -> box (storage.WriteStateAsync(stateName, grainId, GrainState<'T>(state.State)))
            | _ -> methodInfo.Invoke(state, arguments))

    /// Check the attempted write, then resolve both names from a fresh read of the committed history.
    let checkFailedRename
        stateName
        (id: Guid)
        (history: 'Event list)
        (names: 'Event array -> Guid * string * string option)
        (keyPrefix: string)
        (create: IPersistentState<ResizeArray<'Event>> -> IGrainFactory -> Grain)
        (rename: Grain -> EventMetadata -> Task<GraceResult<string>>)
        =
        let clears = ResizeArray<string>()

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IOwnerNameActor> then
                    ActorTestHarness.clearingNameGrain<IOwnerNameActor> key "ClearOwnerId" clears.Add
                elif kind = typeof<IOrganizationNameActor> then
                    ActorTestHarness.clearingNameGrain<IOrganizationNameActor> key "ClearOrganizationId" clears.Add
                elif kind = typeof<IRepositoryNameActor> then
                    ActorTestHarness.clearingNameGrain<IRepositoryNameActor> key "ClearRepositoryId" clears.Add
                else
                    failwith $"Unexpected grain {kind.Name}.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let store =
                    StoredGrainDocument<ResizeArray<'Event>>(
                        (fun events -> box (events.ToArray())),
                        (fun saved -> ResizeArray<'Event>(unbox<'Event array> saved)),
                        (fun () -> ResizeArray<'Event>())
                    )

                store.Document <- Some(box (List.toArray history))
                let attempts = ResizeArray<string>()
                let mutable clearedBeforeWrite = []

                store.BeforeCommit <-
                    fun events ->
                        let _, attemptedName, _ = names (events.ToArray())
                        attempts.Add attemptedName
                        clearedBeforeWrite <- List.ofSeq clears
                        raise (InvalidOperationException("Simulated rename write failure."))

                let grainId = GrainId.Create(GrainType.Create("failed-rename"), GrainIdKeyExtensions.CreateGuidKey id)
                let mutable retired = false
                let state = wrapWrite stateName grainId (fun () -> retired <- true) (store.Activate())
                let actor = create state factory
                ActorTestHarness.attachGrain actor grainId factory ignore
                do! actor.OnActivateAsync Threading.CancellationToken.None
                let! result = rename actor (EventMetadata.New "attempt" "test")

                Assert.That(attempts, Is.EqualTo [ "Proposed" ], "The failure must come from saving the rename.")
                Assert.That(Result.isError result, Is.True)
                Assert.That(retired, Is.True, "The failed activation must not serve its uncommitted event.")
                Assert.That(store.Writes, Is.EqualTo 0)

                Assert.That(
                    clearedBeforeWrite,
                    Is.EquivalentTo [ $"{keyPrefix}current"
                                      $"{keyPrefix}proposed" ]
                )

                let saved = store.Activate().State.ToArray()

                /// Send the stored row through the cold lookup, including its created-name fallback rules.
                let lookup name =
                    let mutable pending = true

                    Services.findNameHolder
                        name
                        (fun () -> pending)
                        (fun () ->
                            pending <- false
                            Task.FromResult(Seq.singleton (names saved)))

                let! current = lookup "CURRENT"
                let! proposed = lookup "Proposed"
                Assert.That(current, Is.EqualTo(Some id))
                Assert.That(proposed, Is.EqualTo(None: Guid option))
            }
            :> Task)

    /// The last saved Owner name survives a second rename that fails.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OwnerRenameWriteFails() =
        let ownerId = Guid.NewGuid()

        let history: Grace.Types.Owner.OwnerEvent list =
            [
                { Event = Grace.Types.Owner.OwnerEventType.Created(ownerId, "Original"); Metadata = EventMetadata.New "create" "test" }
                { Event = Grace.Types.Owner.OwnerEventType.NameSet "Current"; Metadata = EventMetadata.New "rename" "test" }
            ]

        checkFailedRename
            Grace.Actors.Constants.StateName.Owner
            ownerId
            history
            Services.ownerNames
            String.Empty
            (fun state _ -> Grace.Actors.Owner.OwnerActor(state))
            (fun actor metadata -> (box actor :?> IOwnerActor).Handle (Grace.Types.Owner.OwnerCommand.SetName "Proposed") metadata)

    /// The Organization's previous rename must still resolve within its Owner.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OrganizationRenameWriteFails() =
        let ownerId, organizationId = Guid.NewGuid(), Guid.NewGuid()

        let history: Grace.Types.Organization.OrganizationEvent list =
            [
                {
                    Event = Grace.Types.Organization.OrganizationEventType.Created(organizationId, "Original", ownerId)
                    Metadata = EventMetadata.New "create" "test"
                }
                { Event = Grace.Types.Organization.OrganizationEventType.NameSet "Current"; Metadata = EventMetadata.New "rename" "test" }
            ]

        checkFailedRename
            Grace.Actors.Constants.StateName.Organization
            organizationId
            history
            Services.organizationNames
            $"{ownerId}|"
            (fun state _ -> Grace.Actors.Organization.OrganizationActor(state))
            (fun actor metadata -> (box actor :?> IOrganizationActor).Handle (Grace.Types.Organization.OrganizationCommand.SetName "Proposed") metadata)

    /// The Repository's previous rename must still resolve within its Organization.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RepositoryRenameWriteFails() =
        let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let history: Grace.Types.Repository.RepositoryEvent list =
            [
                {
                    Event =
                        Grace.Types.Repository.RepositoryEventType.Created(
                            "Original",
                            repositoryId,
                            ownerId,
                            organizationId,
                            ObjectStorageProvider.AzureBlobStorage
                        )
                    Metadata = EventMetadata.New "create" "test"
                }
                { Event = Grace.Types.Repository.RepositoryEventType.NameSet "Current"; Metadata = EventMetadata.New "rename" "test" }
            ]

        checkFailedRename
            Grace.Actors.Constants.StateName.Repository
            repositoryId
            history
            Services.repositoryNames
            $"{ownerId}|{organizationId}|"
            (fun state factory -> Grace.Actors.Repository.RepositoryActor(state, factory))
            (fun actor metadata -> (box actor :?> IRepositoryActor).Handle (Grace.Types.Repository.RepositoryCommand.SetName "Proposed") metadata)

/// Covers the order of a physical deletion's name release and its serialization with by-name lookups (#1176). Each
/// test uses its own NameGate and controls every step with tasks it completes, so the order never depends on timing.
[<Parallelizable(ParallelScope.All)>]
type NameLifecycleTests() =

    let noOrganization: OrganizationId option = None

    /// Builds a fresh owner and organization name.
    let freshScope () = Guid.NewGuid(), $"Sandbox-{Guid.NewGuid():N}"

    /// Publishes an organization name's ID, as a lookup does when it finds one.
    let publish ownerId organizationName (organizationId: OrganizationId) = memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationId

    [<Test>]
    member _.``a name gate takes its keys in one order for every caller and keeps no idle entries``() =
        task {
            let gate = NameGate()
            let firstKey = $"a-{Guid.NewGuid():N}"
            let secondKey = $"b-{Guid.NewGuid():N}"

            let! holdsSecond = gate.AcquireAsync [ secondKey ]

            // Named second-then-first, this caller still takes the first key, then waits for the second.
            let wantsBoth =
                gate.AcquireAsync [ secondKey
                                    firstKey ]

            let wantsFirst = gate.AcquireAsync [ firstKey ]

            Assert.That(wantsBoth.IsCompleted, Is.False)
            Assert.That(wantsFirst.IsCompleted, Is.False, "The first key is held by the caller waiting for both.")

            holdsSecond.Dispose()
            let! holdsBoth = wantsBoth
            Assert.That(wantsFirst.IsCompleted, Is.False)

            holdsBoth.Dispose()
            let! holdsFirst = wantsFirst
            holdsFirst.Dispose()

            Assert.That(gate.Count, Is.EqualTo 0)
        }

    [<Test>]
    member _.``a physical deletion whose name clear fails keeps the stored history for a retry``() =
        task {
            let gate = NameGate()
            let ownerId, currentName = freshScope ()
            let createdName = $"Created-{Guid.NewGuid():N}"
            let names = [ createdName; currentName ]
            let historyStored = ref true
            let failClears = ref true

            for name in names do
                publish ownerId name (Guid.NewGuid())

            let clear (name: string) =
                task {
                    memoryCache.RemoveOrganizationNameEntry ownerId name

                    if failClears.Value && name = currentName then
                        invalidOp "The name actor could not be cleared."
                }
                :> Task

            let erase () =
                historyStored.Value <- false
                Task.CompletedTask

            let deletion () = releaseNamesThenErase gate names (organizationNameKey ownerId) clear erase

            let! failed =
                task {
                    try
                        do! deletion ()
                        return false
                    with
                    | :? InvalidOperationException -> return true
                }

            Assert.That(failed, Is.True)
            Assert.That(historyStored.Value, Is.True, "A failed clear must leave the history for the retry.")
            Assert.That(gate.Count, Is.EqualTo 0, "A failed release must not keep its gates.")

            failClears.Value <- false
            do! deletion ()

            Assert.That(historyStored.Value, Is.False)

            for name in names do
                Assert.That(memoryCache.GetOrganizationNameEntry ownerId name, Is.EqualTo noOrganization, name)
        }

    [<Test>]
    member _.``a lookup that read a name before its physical deletion cannot publish it after the deletion's cleanup``() =
        task {
            let gate = NameGate()
            let ownerId, organizationName = freshScope ()
            let key = organizationNameKey ownerId organizationName
            let organizationId = Guid.NewGuid()
            let recordStored = ref true
            let lookupHasRead = TaskCompletionSource()
            let allowPublish = TaskCompletionSource()

            // A lookup that reads storage, then waits before publishing what it read.
            let lookupThatPauses () =
                task {
                    let found = if recordStored.Value then Some organizationId else None
                    lookupHasRead.SetResult()
                    do! allowPublish.Task

                    found
                    |> Option.iter (publish ownerId organizationName)

                    return found
                }

            let lookupTask = lookupUnderNameGate gate [ key ] lookupThatPauses
            do! lookupHasRead.Task

            let deletionTask =
                releaseNamesThenErase
                    gate
                    [ organizationName ]
                    (organizationNameKey ownerId)
                    (fun name ->
                        memoryCache.RemoveOrganizationNameEntry ownerId name
                        Task.CompletedTask)
                    (fun () ->
                        recordStored.Value <- false
                        Task.CompletedTask)

            Assert.That(deletionTask.IsCompleted, Is.False, "The deletion waits for the lookup that holds the name.")
            Assert.That(recordStored.Value, Is.True)

            allowPublish.SetResult()
            let! _ = lookupTask
            do! deletionTask

            Assert.That(recordStored.Value, Is.False)
            Assert.That(memoryCache.GetOrganizationNameEntry ownerId organizationName, Is.EqualTo noOrganization)

            // A lookup after the deletion reads nothing and publishes nothing.
            let! afterDeletion =
                lookupUnderNameGate gate [ key ] (fun () ->
                    task {
                        let found = if recordStored.Value then Some organizationId else None

                        found
                        |> Option.iter (publish ownerId organizationName)

                        return found
                    })

            Assert.That(afterDeletion, Is.EqualTo noOrganization)
            Assert.That(memoryCache.GetOrganizationNameEntry ownerId organizationName, Is.EqualTo noOrganization)
            Assert.That(gate.Count, Is.EqualTo 0)
        }

    [<Test>]
    member _.``a lookup waits until a physical deletion's erase has completed``() =
        task {
            let gate = NameGate()
            let ownerId, organizationName = freshScope ()
            let key = organizationNameKey ownerId organizationName
            let organizationId = Guid.NewGuid()
            let recordStored = ref true
            let eraseStarted = TaskCompletionSource()
            let finishErase = TaskCompletionSource()

            // Bounds every wait, so a helper that faults or never calls erase fails the test instead of hanging it.
            let timeout = TimeSpan.FromSeconds(30.0)

            // An erase that completes only when the test says so.
            let erase () =
                task {
                    eraseStarted.SetResult()
                    do! finishErase.Task
                    recordStored.Value <- false
                }
                :> Task

            try
                let deletionTask =
                    releaseNamesThenErase
                        gate
                        [ organizationName ]
                        (organizationNameKey ownerId)
                        (fun name ->
                            memoryCache.RemoveOrganizationNameEntry ownerId name
                            Task.CompletedTask)
                        erase

                let! first =
                    Task
                        .WhenAny(eraseStarted.Task, (deletionTask :> Task))
                        .WaitAsync(timeout)

                if not (Object.ReferenceEquals(first, eraseStarted.Task)) then
                    // Surfaces the deletion's fault, if it has one.
                    do! deletionTask
                    Assert.Fail("The deletion finished without calling erase.")

                let lookupTask =
                    lookupUnderNameGate gate [ key ] (fun () ->
                        task {
                            let found = if recordStored.Value then Some organizationId else None

                            found
                            |> Option.iter (publish ownerId organizationName)

                            return found
                        })

                Assert.That(lookupTask.IsCompleted, Is.False, "The lookup waits while the erase is still running.")

                finishErase.SetResult()
                do! deletionTask.WaitAsync(timeout)
                let! found = lookupTask.WaitAsync(timeout)

                Assert.That(found, Is.EqualTo noOrganization)
                Assert.That(memoryCache.GetOrganizationNameEntry ownerId organizationName, Is.EqualTo noOrganization)
                Assert.That(gate.Count, Is.EqualTo 0)
            finally
                finishErase.TrySetResult() |> ignore
        }

/// Source-text checks for the name-lifecycle wiring (#1176). Each check returns the problems it finds, so a test can run
/// it on the production source and on altered copies of that source built inside the test.
module NameLifecycleWiring =

    /// Removes `//` and `(* *)` comments, keeping string and character literals intact, so text inside a comment can't
    ///   satisfy a check.
    let stripComments (source: string) =
        let output = StringBuilder(source.Length)
        let length = source.Length
        let charAt index = if index < length then source[index] else char 0
        let mutable index = 0

        while index < length do
            let current = source[index]

            if current = '/' && charAt (index + 1) = '/' then
                while index < length && source[index] <> '\n' do
                    index <- index + 1
            elif current = '('
                 && charAt (index + 1) = '*'
                 && charAt (index + 2) <> ')' then
                let close = source.IndexOf("*)", index + 2, StringComparison.Ordinal)
                index <- if close < 0 then length else close + 2
                output.Append(' ') |> ignore
            elif current = '"'
                 && charAt (index + 1) = '"'
                 && charAt (index + 2) = '"' then
                let close = source.IndexOf("\"\"\"", index + 3, StringComparison.Ordinal)
                let finish = if close < 0 then length else close + 3

                output.Append(source, index, finish - index)
                |> ignore

                index <- finish
            elif current = '"' then
                let verbatim = index > 0 && source[index - 1] = '@'
                output.Append(current) |> ignore
                index <- index + 1
                let mutable closed = false

                while not closed && index < length do
                    let next = source[index]
                    output.Append(next) |> ignore
                    index <- index + 1

                    if next = '\\' && not verbatim && index < length then
                        output.Append(source[index]) |> ignore
                        index <- index + 1
                    elif next = '"' then
                        if verbatim && charAt index = '"' then
                            output.Append('"') |> ignore
                            index <- index + 1
                        else
                            closed <- true
            elif current = '\'' && charAt (index + 2) = '\'' then
                output.Append(source, index, 3) |> ignore
                index <- index + 3
            elif current = '\''
                 && charAt (index + 1) = '\\'
                 && charAt (index + 3) = '\'' then
                output.Append(source, index, 4) |> ignore
                index <- index + 4
            else
                output.Append(current) |> ignore
                index <- index + 1

        output.ToString()

    let private tokenRegex = Regex(@"[A-Za-z_][\w']*|\S")

    /// Whether a token is an identifier rather than punctuation.
    let private isIdentifier (token: string) = Char.IsLetter token[0] || token[0] = '_'

    /// A pattern that matches `snippet` token by token: any whitespace, including line breaks, may separate tokens, and
    ///   an identifier at either end must be a whole identifier, not part of a longer one.
    let codePattern (snippet: string) =
        let tokens =
            tokenRegex.Matches(snippet)
            |> Seq.map (fun tokenMatch -> tokenMatch.Value)
            |> Seq.toList

        let pattern = StringBuilder()

        if isIdentifier tokens.Head then pattern.Append(@"(?<![\w'])") |> ignore

        tokens
        |> List.iteri (fun position token ->
            if position > 0 then
                let previous = tokens[position - 1]

                pattern.Append(if isIdentifier previous && isIdentifier token then @"\s+" else @"\s*")
                |> ignore

            pattern.Append(Regex.Escape token) |> ignore)

        if isIdentifier (List.last tokens) then pattern.Append(@"(?![\w'])") |> ignore
        Regex(pattern.ToString())

    /// Counts the places `snippet` occurs in `code` as code.
    let countCode (code: string) (snippet: string) = (codePattern snippet).Matches(code).Count

    /// Finds `snippet` in `code` at or after `startAt`.
    let findCode (code: string) (snippet: string) (startAt: int) =
        let codeMatch = (codePattern snippet).Match(code, startAt)
        if codeMatch.Success then Some codeMatch else None

    /// Returns the code from `startSnippet` up to the next `endSnippet`, with its start offset.
    let section (code: string) (startSnippet: string) (endSnippet: string) =
        match findCode code startSnippet 0 with
        | None -> Error $"Missing: {startSnippet}"
        | Some startMatch ->
            match findCode code endSnippet (startMatch.Index + startMatch.Length) with
            | None -> Error $"Missing after {startSnippet}: {endSnippet}"
            | Some endMatch -> Ok(startMatch.Index, code.Substring(startMatch.Index, endMatch.Index - startMatch.Index))

    /// Returns the parenthesized lambda that starts at `openIndex`, through its matching close parenthesis.
    let parenthesized (code: string) (openIndex: int) =
        let mutable depth = 0
        let mutable index = openIndex
        let mutable close = -1
        let mutable inString = false

        while close < 0 && index < code.Length do
            match code[index] with
            | '"' -> inString <- not inString
            | '(' when not inString -> depth <- depth + 1
            | ')' when not inString ->
                depth <- depth - 1

                if depth = 0 then close <- index
            | _ -> ()

            index <- index + 1

        if close < 0 then
            code.Substring(openIndex)
        else
            code.Substring(openIndex, close - openIndex + 1)

    /// What one actor's physical deletion must look like.
    type PhysicalDeletionWiring =
        {
            /// Starts the reminder arm that erases the record.
            ReminderArm: string
            /// Starts the DeletePhysical command arm.
            CommandArm: string
            /// Starts the command arm after DeletePhysical.
            NextCommandArm: string
            /// Code the ReleaseNamesThenErase member must contain once each.
            ReleaseMember: string list
            /// The one call in the member that erases the record.
            Erase: string
            /// Names the member must bind once each.
            Bindings: string list
        }

    /// Lists what's wrong with an actor's physical-deletion wiring.
    let physicalDeletionProblems (wiring: PhysicalDeletionWiring) (source: string) =
        let code = stripComments source

        [
            match section code wiring.ReminderArm "| reminderType, state ->" with
            | Error problem -> problem
            | Ok (_, reminder) ->
                if countCode reminder "do! this.ReleaseNamesThenErase physicalDeletionReminderState.CorrelationId"
                   <> 1 then
                    "The physical-deletion reminder must release names before erasing."

            match section code wiring.CommandArm wiring.NextCommandArm with
            | Error problem -> problem
            | Ok (_, command) ->
                if countCode command "do! this.ReleaseNamesThenErase metadata.CorrelationId"
                   <> 1 then
                    "The DeletePhysical command must release names before erasing."

            match section code "member private this.ReleaseNamesThenErase correlationId =" "override this.OnActivateAsync" with
            | Error problem -> problem
            | Ok (memberStart, releaseMember) ->
                for expected in wiring.ReleaseMember do
                    if countCode releaseMember expected <> 1 then
                        $"ReleaseNamesThenErase must contain, once: {expected}"

                for binding in wiring.Bindings do
                    if countCode releaseMember $"let {binding}" <> 1 then
                        $"ReleaseNamesThenErase must bind {binding} once."

                let erases =
                    [
                        wiring.Erase
                        "state.ClearStateAsync()"
                    ]
                    |> List.distinct
                    |> List.collect (fun erase -> (codePattern erase).Matches(code) |> Seq.toList)

                match erases with
                | [ erase ] when
                    erase.Index >= memberStart
                    && erase.Index < memberStart + releaseMember.Length
                    ->
                    ()
                | _ -> "Only ReleaseNamesThenErase may erase the record, after its names are released."
        ]

    /// What one resolver's by-name lookup must look like.
    type ResolverWiring =
        {
            /// Starts the lookup function.
            LookupStart: string
            /// Starts the resolver.
            ResolverStart: string
            /// Starts the code after the resolver.
            ResolverEnd: string
            /// The lookup function's name.
            LookupName: string
            /// The gated call, through the opening of its callback.
            GatedCall: string
            /// The call the callback must make.
            CallbackCall: string
            /// Code the lookup must contain, with the number of times.
            LookupCode: (string * int) list
            /// Each way to publish a name, with the number of times the whole file uses it, all in the lookup.
            Publishers: (string * int) list
        }

    /// Lists what's wrong with a resolver's wiring.
    let resolverProblems (wiring: ResolverWiring) (source: string) =
        let code = stripComments source

        [
            match section code wiring.ResolverStart wiring.ResolverEnd with
            | Error problem -> problem
            | Ok (_, resolver) ->
                match findCode resolver wiring.GatedCall 0 with
                | None -> $"A miss must be looked up under: {wiring.GatedCall}"
                | Some gated ->
                    let openIndex =
                        gated.Index
                        + Regex.Match(gated.Value, @"\(\s*fun\b").Index

                    let callback = parenthesized resolver openIndex

                    if countCode callback wiring.CallbackCall <> 1 then
                        $"The gated callback must call: {wiring.CallbackCall}"

                    if countCode resolver wiring.LookupName <> 1 then
                        $"The resolver may call {wiring.LookupName} only from the gated callback."

            if countCode code wiring.LookupName <> 2 then
                $"{wiring.LookupName} must be defined once and called once."

            match section code wiring.LookupStart wiring.ResolverStart with
            | Error problem -> problem
            | Ok (_, lookup) ->
                for expected, times in wiring.LookupCode do
                    if countCode lookup expected <> times then
                        $"{wiring.LookupName} must contain {times} time(s): {expected}"

                for publisher, times in wiring.Publishers do
                    if countCode lookup publisher <> times
                       || countCode code publisher <> times then
                        $"Only {wiring.LookupName} may publish through {publisher}, {times} time(s)."
        ]

/// Runs the name-lifecycle wiring checks on the production source, and on altered copies of it built here that each check
/// must catch (or, for a change of layout alone, must accept). Nothing here changes or builds production code.
[<Parallelizable(ParallelScope.All)>]
type NameLifecycleWiringTests() =

    let actorsDirectory = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors"))

    /// Reads one Grace.Actors source file, with line endings normalized.
    let readActorSource (fileName: string) =
        File
            .ReadAllText(Path.Combine(actorsDirectory, fileName))
            .Replace("\r\n", "\n")

    /// Replaces the only occurrence of `oldText`; fails if the source no longer has exactly one.
    let replaceOnce (oldText: string) (newText: string) (source: string) =
        let occurrences =
            (source.Length - source.Replace(oldText, "").Length)
            / oldText.Length

        Assert.That(occurrences, Is.EqualTo 1, $"The altered copy expects one occurrence of: {oldText}")
        source.Replace(oldText, newText)

    /// Replaces the first occurrence of `oldText`.
    let replaceFirst (oldText: string) (newText: string) (source: string) =
        let index = source.IndexOf(oldText, StringComparison.Ordinal)
        Assert.That(index, Is.GreaterThanOrEqualTo 0, $"The altered copy expects: {oldText}")

        source.Substring(0, index)
        + newText
        + source.Substring(index + oldText.Length)

    /// Checks that the production source passes, every altered copy fails with the problem named, and every copy that
    /// changes layout alone passes.
    let assertCatches
        (problems: string -> string list)
        (source: string)
        (alterations: (string * (string -> string) * string) list)
        (layoutOnly: (string * (string -> string)) list)
        =
        Assert.That(problems source, Is.Empty, "The production source must pass.")

        for name, alter, expectedProblem in alterations do
            let found = problems (alter source)

            Assert.That(
                found
                |> List.exists (fun problem -> problem.Contains(expectedProblem)),
                Is.True,
                $"{name}: expected '{expectedProblem}', found {found}"
            )

        for name, alter in layoutOnly do
            Assert.That(problems (alter source), Is.Empty, $"{name}: a change of layout alone must pass.")

    let organizationDeletion: NameLifecycleWiring.PhysicalDeletionWiring =
        {
            ReminderArm = "ReminderState.OrganizationPhysicalDeletion physicalDeletionReminderState ->"
            CommandArm = "| OrganizationCommand.DeletePhysical ->"
            NextCommandArm = "| OrganizationCommand.Undelete ->"
            ReleaseMember =
                [
                    "let ownerId = organizationDto.OwnerId"
                    "let names = namesReleasedByPhysicalDeletion (createdOrganizationName state.State) organizationDto.OrganizationName"
                    "releaseNamesThenErase nameLookupGate names (organizationNameKey ownerId) (fun organizationName ->"
                    "memoryCache.RemoveOrganizationNameEntry ownerId organizationName"
                    "let organizationNameActor = OrganizationName.CreateActorProxy ownerId organizationName correlationId"
                    "do! organizationNameActor.ClearOrganizationId correlationId"
                    "(fun () -> state.ClearStateAsync())"
                ]
            Erase = "state.ClearStateAsync()"
            Bindings =
                [
                    "ownerId"
                    "names"
                    "organizationNameActor"
                ]
        }

    let repositoryDeletion: NameLifecycleWiring.PhysicalDeletionWiring =
        {
            ReminderArm = "ReminderState.RepositoryPhysicalDeletion physicalDeletionReminderState ->"
            CommandArm = "| DeletePhysical ->"
            NextCommandArm = "| RepositoryCommand.Undelete ->"
            ReleaseMember =
                [
                    "let ownerId = repositoryDto.OwnerId"
                    "let organizationId = repositoryDto.OrganizationId"
                    "let names = namesReleasedByPhysicalDeletion (createdRepositoryName state.State) repositoryDto.RepositoryName"
                    "releaseNamesThenErase nameLookupGate names (repositoryNameKey ownerId organizationId) (fun repositoryName ->"
                    "memoryCache.RemoveRepositoryNameEntry ownerId organizationId repositoryName"
                    "let repositoryNameActor = RepositoryName.CreateActorProxy ownerId organizationId repositoryName correlationId"
                    "do! repositoryNameActor.ClearRepositoryId correlationId"
                    "(fun () -> this.KeepPermanentlyDeletedRecord(getCurrentInstant ()))"
                ]
            Erase = "this.KeepPermanentlyDeletedRecord(getCurrentInstant ())"
            Bindings =
                [
                    "ownerId"
                    "organizationId"
                    "names"
                    "repositoryNameActor"
                ]
        }

    let organizationResolver: NameLifecycleWiring.ResolverWiring =
        {
            LookupStart = "let private lookupOrganizationIdByName"
            ResolverStart = "let resolveOrganizationId"
            ResolverEnd = "let getRecordedRepositoryScope"
            LookupName = "lookupOrganizationIdByName"
            GatedCall = "lookupUnderNameGate nameLookupGate [ organizationNameKey ownerId organizationName ] (fun () ->"
            CallbackCall = "return! lookupOrganizationIdByName ownerId organizationName correlationId"
            LookupCode =
                [
                    "let organizationNameActorProxy = OrganizationName.CreateActorProxy ownerId organizationName correlationId", 1
                    "memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationId", 1
                    "memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationGuid", 1
                    "do! organizationNameActorProxy.SetOrganizationId organizationGuid correlationId", 1
                ]
            Publishers =
                [
                    "memoryCache.CreateOrganizationNameEntry", 2
                    ".SetOrganizationId", 1
                ]
        }

    let repositoryResolver: NameLifecycleWiring.ResolverWiring =
        {
            LookupStart = "let private lookupRepositoryIdByName"
            ResolverStart = "let resolveRepositoryId"
            ResolverEnd = "let branchIsDeleted"
            LookupName = "lookupRepositoryIdByName"
            GatedCall = "lookupUnderNameGate nameLookupGate [ repositoryNameKey ownerId organizationId repositoryName ] (fun () ->"
            CallbackCall = "return! lookupRepositoryIdByName ownerId organizationId repositoryName correlationId"
            LookupCode =
                [
                    "let repositoryNameActorProxy = RepositoryName.CreateActorProxy ownerId organizationId repositoryName correlationId", 1
                    "memoryCache.CreateRepositoryNameEntry ownerId organizationId repositoryName repositoryId", 2
                    "do! repositoryNameActorProxy.SetRepositoryId repositoryId correlationId", 1
                ]
            Publishers =
                [
                    "memoryCache.CreateRepositoryNameEntry", 2
                    ".SetRepositoryId", 1
                ]
        }

    [<Test>]
    member _.``comments are removed, but strings and character literals are kept``() =
        let source = "let a = \"x // y\" // gone\nlet b = '\"' (* gone *) let c = (*)\nlet d = \"\"\"// kept\"\"\""

        let code = NameLifecycleWiring.stripComments source

        Assert.That(code, Does.Contain("\"x // y\""))
        Assert.That(code, Does.Not.Contain("gone"))
        Assert.That(code, Does.Contain("'\"'"))
        Assert.That(code, Does.Contain("(*)"))
        Assert.That(code, Does.Contain("\"\"\"// kept\"\"\""))

    [<Test>]
    member _.``every organization physical deletion releases its names before erasing the record``() =
        let release = "do! this.ReleaseNamesThenErase metadata.CorrelationId"
        let indent = "\n                                        "

        assertCatches
            (NameLifecycleWiring.physicalDeletionProblems organizationDeletion)
            (readActorSource "Organization.Actor.fs")
            [
                "command call commented out, record erased directly",
                replaceOnce release $"// {release}{indent}do! state.ClearStateAsync()",
                "The DeletePhysical command must release names"

                "reminder calls a longer identifier",
                replaceOnce
                    "do! this.ReleaseNamesThenErase physicalDeletionReminderState.CorrelationId"
                    "do! this.ReleaseNamesThenEraseLater physicalDeletionReminderState.CorrelationId",
                "The physical-deletion reminder must release names"

                "a second erase, spaced oddly",
                replaceOnce release $"{release}{indent}do! state .ClearStateAsync( )",
                "Only ReleaseNamesThenErase may erase the record"

                "the name actor is cleared for the current name only",
                replaceOnce
                    "OrganizationName.CreateActorProxy ownerId organizationName correlationId"
                    "OrganizationName.CreateActorProxy ownerId organizationDto.OrganizationName correlationId",
                "OrganizationName.CreateActorProxy ownerId organizationName correlationId"

                "the clear gets another argument",
                replaceOnce "organizationNameActor.ClearOrganizationId correlationId" "organizationNameActor.ClearOrganizationId String.Empty",
                "ClearOrganizationId correlationId"

                "the key's owner is not the organization's",
                replaceOnce "let ownerId = organizationDto.OwnerId" "let ownerId = OwnerId.Empty",
                "let ownerId = organizationDto.OwnerId"

                "the owner is rebound after it is set",
                replaceOnce "let names = namesReleasedByPhysicalDeletion" "let ownerId = OwnerId.Empty\n            let names = namesReleasedByPhysicalDeletion",
                "must bind ownerId once"

                "the created name is not released", replaceOnce "(createdOrganizationName state.State)" "None", "createdOrganizationName state.State"
            ]
            [
                "the call split across lines",
                replaceOnce
                    release
                    "do!\n                                            this.ReleaseNamesThenErase\n                                                metadata.CorrelationId"
            ]

    [<Test>]
    member _.``every repository physical deletion releases its names before erasing the record``() =
        let release = "do! this.ReleaseNamesThenErase metadata.CorrelationId"
        let indent = "\n                                        "

        assertCatches
            (NameLifecycleWiring.physicalDeletionProblems repositoryDeletion)
            (readActorSource "Repository.Actor.fs")
            [
                "command call commented out, record erased directly",
                replaceOnce release $"// {release}{indent}do! state.ClearStateAsync()",
                "The DeletePhysical command must release names"

                "reminder call in a block comment",
                replaceOnce
                    "do! this.ReleaseNamesThenErase physicalDeletionReminderState.CorrelationId"
                    "(* do! this.ReleaseNamesThenErase physicalDeletionReminderState.CorrelationId *) ()",
                "The physical-deletion reminder must release names"

                "the name actor's organization is not the repository's",
                replaceOnce
                    "RepositoryName.CreateActorProxy ownerId organizationId repositoryName correlationId"
                    "RepositoryName.CreateActorProxy ownerId OrganizationId.Empty repositoryName correlationId",
                "RepositoryName.CreateActorProxy ownerId organizationId repositoryName correlationId"

                "the key's organization is not the repository's",
                replaceOnce "let organizationId = repositoryDto.OrganizationId" "let organizationId = OrganizationId.Empty",
                "let organizationId = repositoryDto.OrganizationId"

                "the key leaves out the organization",
                replaceOnce "(repositoryNameKey ownerId organizationId)" "(repositoryNameKey ownerId OrganizationId.Empty)",
                "repositoryNameKey ownerId organizationId"
            ]
            [
                "the erase lambda spaced differently",
                replaceOnce
                    "(fun () -> this.KeepPermanentlyDeletedRecord(getCurrentInstant ()))"
                    "(fun () ->\n                    this.KeepPermanentlyDeletedRecord(getCurrentInstant ()))"
            ]

    [<Test>]
    member _.``the organization resolver publishes a name only from a lookup under its scoped name gate``() =
        let callbackCall = "| None -> return! lookupOrganizationIdByName ownerId organizationName correlationId"
        let gateStart = "                    return!\n                        lookupUnderNameGate"

        assertCatches
            (NameLifecycleWiring.resolverProblems organizationResolver)
            (readActorSource "Services.Actor.fs")
            [
                "the lookup runs before the gate, outside its callback",
                (replaceOnce callbackCall "| None -> return None"
                 >> replaceFirst gateStart $"                    let! _ = lookupOrganizationIdByName ownerId organizationName correlationId\n{gateStart}"),
                "The gated callback must call"

                "the callback's call is commented out", replaceOnce callbackCall $"| None -> return None // {callbackCall}", "The gated callback must call"

                "the gate uses a key whose name only starts the same",
                replaceOnce "organizationNameKey ownerId organizationName" "organizationNameKeyGlobal ownerId organizationName",
                "A miss must be looked up under"

                "the storage path stops publishing to the MemoryCache",
                replaceOnce "memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationGuid\n" "",
                "memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationGuid"

                "the resolver publishes outside its lookup",
                replaceOnce
                    "                    memoryCache.CreateOrganizationIdEntry organizationGuid MemoryCache.Exists\n                    return Some $\"{organizationGuid}\""
                    "                    memoryCache.CreateOrganizationIdEntry organizationGuid MemoryCache.Exists\n                    memoryCache.CreateOrganizationNameEntry ownerId organizationName organizationGuid\n                    return Some $\"{organizationGuid}\"",
                "Only lookupOrganizationIdByName may publish through memoryCache.CreateOrganizationNameEntry"
            ]
            [
                "return! split from the call",
                replaceOnce
                    callbackCall
                    "| None ->\n                                        return!\n                                            lookupOrganizationIdByName ownerId organizationName correlationId"
            ]

    [<Test>]
    member _.``the repository resolver publishes a name only from a lookup under its scoped name gate``() =
        let write = "memoryCache.CreateRepositoryNameEntry ownerId organizationId repositoryName repositoryId\n"

        assertCatches
            (NameLifecycleWiring.resolverProblems repositoryResolver)
            (readActorSource "Services.Actor.fs")
            [
                "the gate is keyed without the organization",
                replaceOnce "repositoryNameKey ownerId organizationId repositoryName\n" "repositoryNameKey ownerId OrganizationId.Empty repositoryName\n",
                "A miss must be looked up under"

                "the name-actor path stops publishing to the MemoryCache",
                replaceFirst write "",
                "memoryCache.CreateRepositoryNameEntry ownerId organizationId repositoryName repositoryId"

                "the storage path stops setting the name actor",
                replaceOnce "do! repositoryNameActorProxy.SetRepositoryId repositoryId correlationId" "()",
                "do! repositoryNameActorProxy.SetRepositoryId repositoryId correlationId"

                "the resolver publishes outside its lookup",
                replaceOnce
                    "                    // We have already checked and the repository exists.\n"
                    "                    // We have already checked and the repository exists.\n                    memoryCache.CreateRepositoryNameEntry ownerId organizationId repositoryName repositoryGuid\n",
                "Only lookupRepositoryIdByName may publish through memoryCache.CreateRepositoryNameEntry"
            ]
            [
                "the gate's key list on one line",
                replaceOnce
                    "[\n                                repositoryNameKey ownerId organizationId repositoryName\n                            ]"
                    "[ repositoryNameKey ownerId organizationId repositoryName ]"
            ]
