namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System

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
