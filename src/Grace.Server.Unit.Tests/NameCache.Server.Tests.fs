namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions
open System.Threading.Tasks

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
    member _.``an organization name cached under one owner answers only under that owner``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let firstOrganizationId = Guid.NewGuid()
        let organizationName = freshName "Sandbox"

        memoryCache.CreateOrganizationNameEntry firstOwnerId organizationName firstOrganizationId

        Assert.That(memoryCache.GetOrganizationNameEntry firstOwnerId organizationName, Is.EqualTo(Some firstOrganizationId))
        Assert.That(memoryCache.GetOrganizationNameEntry secondOwnerId organizationName, Is.EqualTo noOrganization)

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

            // An erase that completes only when the test says so.
            let erase () =
                task {
                    eraseStarted.SetResult()
                    do! finishErase.Task
                    recordStored.Value <- false
                }
                :> Task

            let deletionTask =
                releaseNamesThenErase
                    gate
                    [ organizationName ]
                    (organizationNameKey ownerId)
                    (fun name ->
                        memoryCache.RemoveOrganizationNameEntry ownerId name
                        Task.CompletedTask)
                    erase

            do! eraseStarted.Task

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
            do! deletionTask
            let! found = lookupTask

            Assert.That(found, Is.EqualTo noOrganization)
            Assert.That(memoryCache.GetOrganizationNameEntry ownerId organizationName, Is.EqualTo noOrganization)
            Assert.That(gate.Count, Is.EqualTo 0)
        }

/// Checks, by reading the production source, that the code which erases or resolves an organization or repository by name
/// goes through the helpers NameLifecycleTests proves (#1176): every physical deletion releases its names through
/// releaseNamesThenErase, nothing else erases that record, and the resolvers publish a name only inside a lookup held
/// under the name's gate and keyed by its scoped name key.
[<Parallelizable(ParallelScope.All)>]
type NameLifecycleWiringTests() =

    let actorsDirectory = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors"))

    /// Reads one Grace.Actors source file, with line endings normalized.
    let readActorSource (fileName: string) =
        File
            .ReadAllText(Path.Combine(actorsDirectory, fileName))
            .Replace("\r\n", "\n")

    /// Returns the source from `startMarker` up to the next `endMarker`.
    let section (source: string) (startMarker: string) (endMarker: string) =
        let start = source.IndexOf(startMarker, StringComparison.Ordinal)
        Assert.That(start, Is.GreaterThanOrEqualTo 0, $"Missing: {startMarker}")
        let finish = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal)
        Assert.That(finish, Is.GreaterThan start, $"Missing after {startMarker}: {endMarker}")
        source.Substring(start, finish - start)

    /// Counts the occurrences of `value` in `text`.
    let count (text: string) (value: string) = Regex.Matches(text, Regex.Escape value).Count

    /// Checks one actor's physical-deletion wiring.
    let assertPhysicalDeletionWiring
        (fileName: string)
        (reminderArm: string)
        (commandArm: string)
        (nextCommandArm: string)
        (createdName: string)
        (keyOf: string)
        (clearCall: string)
        (removeCall: string)
        =
        let source = readActorSource fileName
        let release = "do! this.ReleaseNamesThenErase"

        let reminder = section source reminderArm "| reminderType, state ->"
        Assert.That(reminder, Does.Contain(release), $"{fileName}: the physical-deletion reminder must release names before erasing.")

        let command = section source commandArm nextCommandArm
        Assert.That(command, Does.Contain(release), $"{fileName}: the DeletePhysical command must release names before erasing.")

        let helper = section source "member private this.ReleaseNamesThenErase" "override this.OnActivateAsync"

        for expected in
            [
                "releaseNamesThenErase"
                "nameLookupGate"
                $"namesReleasedByPhysicalDeletion ({createdName} state.State)"
                $"({keyOf})"
                removeCall
                clearCall
                "(fun () -> state.ClearStateAsync())"
            ] do
            Assert.That(helper, Does.Contain(expected), $"{fileName}: ReleaseNamesThenErase must use {expected}.")

        Assert.That(
            count source "state.ClearStateAsync()",
            Is.EqualTo 1,
            $"{fileName}: only ReleaseNamesThenErase may erase the record, after its names are released."
        )

    /// Checks that one resolver publishes a name only from its gated lookup.
    let assertResolverWiring
        (lookupStart: string)
        (resolverStart: string)
        (resolverEnd: string)
        (lookupName: string)
        (keyCall: string)
        (cacheWrite: string)
        (actorWrite: string)
        =
        let source = readActorSource "Services.Actor.fs"
        let lookup = section source lookupStart resolverStart
        let resolver = section source resolverStart resolverEnd

        let gateIndex = resolver.IndexOf("lookupUnderNameGate", StringComparison.Ordinal)
        Assert.That(gateIndex, Is.GreaterThanOrEqualTo 0, $"{resolverStart}: a miss must be looked up under lookupUnderNameGate.")

        let gated = resolver.Substring(gateIndex)
        Assert.That(gated, Does.Contain("nameLookupGate"), $"{resolverStart}: the lookup must use the process-wide name gate.")
        Assert.That(gated, Does.Contain(keyCall), $"{resolverStart}: the gate must be keyed by {keyCall}.")
        Assert.That(gated, Does.Contain($"return! {lookupName}"), $"{resolverStart}: the gated lookup must call {lookupName}.")

        Assert.That(count source lookupName, Is.EqualTo 2, $"{lookupName} must be defined once and called only from its resolver's gated lookup.")

        for write in [ cacheWrite; actorWrite ] do
            Assert.That(count lookup write, Is.GreaterThan 0, $"{lookupName} publishes through {write}.")
            Assert.That(count source write, Is.EqualTo(count lookup write), $"Only {lookupName} may publish through {write}.")

    [<Test>]
    member _.``every organization physical deletion releases its names before erasing the record``() =
        assertPhysicalDeletionWiring
            "Organization.Actor.fs"
            "ReminderState.OrganizationPhysicalDeletion physicalDeletionReminderState ->"
            "| OrganizationCommand.DeletePhysical ->"
            "| OrganizationCommand.Undelete ->"
            "createdOrganizationName"
            "organizationNameKey ownerId"
            "ClearOrganizationId"
            "RemoveOrganizationNameEntry"

    [<Test>]
    member _.``every repository physical deletion releases its names before erasing the record``() =
        assertPhysicalDeletionWiring
            "Repository.Actor.fs"
            "ReminderState.RepositoryPhysicalDeletion physicalDeletionReminderState ->"
            "| DeletePhysical ->"
            "| RepositoryCommand.Undelete ->"
            "createdRepositoryName"
            "repositoryNameKey ownerId organizationId"
            "ClearRepositoryId"
            "RemoveRepositoryNameEntry"

    [<Test>]
    member _.``the organization resolver publishes a name only from a lookup under its scoped name gate``() =
        assertResolverWiring
            "let private lookupOrganizationIdByName"
            "let resolveOrganizationId"
            "let getRecordedRepositoryScope"
            "lookupOrganizationIdByName"
            "organizationNameKey ownerId organizationName"
            "memoryCache.CreateOrganizationNameEntry"
            ".SetOrganizationId"

    [<Test>]
    member _.``the repository resolver publishes a name only from a lookup under its scoped name gate``() =
        assertResolverWiring
            "let private lookupRepositoryIdByName"
            "let resolveRepositoryId"
            "let branchIsDeleted"
            "lookupRepositoryIdByName"
            "repositoryNameKey ownerId organizationId repositoryName"
            "memoryCache.CreateRepositoryNameEntry"
            ".SetRepositoryId"
