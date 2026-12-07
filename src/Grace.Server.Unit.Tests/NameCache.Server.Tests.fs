namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System

/// Covers the server's in-memory organization- and repository-name entries: a name is cached within its owner (and
/// organization), so an entry under one owner never answers, hides, or evicts the same name under another (#1176).
///
/// Every test uses fresh owner and organization IDs and a fresh name, so tests share the process cache without meeting.
[<Parallelizable(ParallelScope.All)>]
type NameCacheScopeTests() =

    let correlationId = "name-cache-scope-test"

    /// Returns a name no other test uses, shaped like the common names that collide across owners.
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

    [<Test>]
    member _.``an organization name cached under one owner does not answer under another owner``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let firstOrganizationId = Guid.NewGuid()
        let organizationName = freshName "sandbox"

        memoryCache.CreateOrganizationNameEntry firstOwnerId organizationName firstOrganizationId

        Assert.That(memoryCache.GetOrganizationNameEntry secondOwnerId organizationName, Is.EqualTo(None: OrganizationId option))
        Assert.That(memoryCache.GetOrganizationNameEntry firstOwnerId organizationName, Is.EqualTo(Some firstOrganizationId))

    [<Test>]
    member _.``each owner's cached organization name resolves to that owner's organization``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let firstOrganizationId = Guid.NewGuid()
        let secondOrganizationId = Guid.NewGuid()
        let organizationName = freshName "sandbox"

        memoryCache.CreateOrganizationNameEntry firstOwnerId organizationName firstOrganizationId
        memoryCache.CreateOrganizationNameEntry secondOwnerId organizationName secondOrganizationId

        Assert.That(resolveOrganization firstOwnerId organizationName, Is.EqualTo(Some $"{firstOrganizationId}"))
        Assert.That(resolveOrganization secondOwnerId organizationName, Is.EqualTo(Some $"{secondOrganizationId}"))

    [<Test>]
    member _.``an organization name cached as missing under one owner does not hide it under another owner``() =
        let ownerWithoutName = Guid.NewGuid()
        let ownerWithName = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let organizationName = freshName "sandbox"

        memoryCache.CreateOrganizationNameEntry ownerWithName organizationName organizationId
        memoryCache.CreateOrganizationNameEntry ownerWithoutName organizationName Grace.Shared.Constants.MemoryCache.EntityDoesNotExistGuid

        Assert.That(resolveOrganization ownerWithName organizationName, Is.EqualTo(Some $"{organizationId}"))
        Assert.That(resolveOrganization ownerWithoutName organizationName, Is.EqualTo(None: string option))

        // With only the missing entry cached, the other owner gets no cached answer and falls through to the
        // authoritative lookup.
        let otherOwnerId = Guid.NewGuid()
        Assert.That(memoryCache.GetOrganizationNameEntry otherOwnerId organizationName, Is.EqualTo(None: OrganizationId option))

    [<Test>]
    member _.``removing an organization name under one owner keeps the same name under another owner``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let secondOrganizationId = Guid.NewGuid()
        let organizationName = freshName "sandbox"

        memoryCache.CreateOrganizationNameEntry firstOwnerId organizationName (Guid.NewGuid())
        memoryCache.CreateOrganizationNameEntry secondOwnerId organizationName secondOrganizationId

        memoryCache.RemoveOrganizationNameEntry firstOwnerId organizationName

        Assert.That(memoryCache.GetOrganizationNameEntry firstOwnerId organizationName, Is.EqualTo(None: OrganizationId option))
        Assert.That(memoryCache.GetOrganizationNameEntry secondOwnerId organizationName, Is.EqualTo(Some secondOrganizationId))

    [<Test>]
    member _.``an organization rename evicts its old and new names under its owner only``() =
        let ownerId = Guid.NewGuid()
        let otherOwnerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let otherOrganizationId = Guid.NewGuid()
        let oldName = freshName "sandbox"
        let newName = freshName "docs"

        memoryCache.CreateOrganizationNameEntry ownerId oldName organizationId
        memoryCache.CreateOrganizationNameEntry ownerId newName Grace.Shared.Constants.MemoryCache.EntityDoesNotExistGuid
        memoryCache.CreateOrganizationNameEntry otherOwnerId oldName otherOrganizationId
        memoryCache.CreateOrganizationNameEntry otherOwnerId newName otherOrganizationId

        forgetStaleOrganizationNames memoryCache ownerId oldName (Grace.Types.Organization.OrganizationEventType.NameSet newName)

        Assert.That(memoryCache.GetOrganizationNameEntry ownerId oldName, Is.EqualTo(None: OrganizationId option))
        Assert.That(memoryCache.GetOrganizationNameEntry ownerId newName, Is.EqualTo(None: OrganizationId option))
        Assert.That(memoryCache.GetOrganizationNameEntry otherOwnerId oldName, Is.EqualTo(Some otherOrganizationId))
        Assert.That(memoryCache.GetOrganizationNameEntry otherOwnerId newName, Is.EqualTo(Some otherOrganizationId))

    [<Test>]
    member _.``an organization create or delete evicts its name under its owner only``() =
        let ownerId = Guid.NewGuid()
        let otherOwnerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let otherOrganizationId = Guid.NewGuid()
        let organizationName = freshName "sandbox"
        let deleteReason: DeleteReason = "name-cache-scope-test"

        let events: Grace.Types.Organization.OrganizationEventType list =
            [
                Grace.Types.Organization.OrganizationEventType.Created(organizationId, organizationName, ownerId)
                Grace.Types.Organization.OrganizationEventType.LogicalDeleted(false, deleteReason)
                Grace.Types.Organization.OrganizationEventType.PhysicalDeleted
            ]

        for eventType in events do
            memoryCache.CreateOrganizationNameEntry ownerId organizationName Grace.Shared.Constants.MemoryCache.EntityDoesNotExistGuid
            memoryCache.CreateOrganizationNameEntry otherOwnerId organizationName otherOrganizationId

            forgetStaleOrganizationNames memoryCache ownerId organizationName eventType

            Assert.That(memoryCache.GetOrganizationNameEntry ownerId organizationName, Is.EqualTo(None: OrganizationId option), $"{eventType}")
            Assert.That(memoryCache.GetOrganizationNameEntry otherOwnerId organizationName, Is.EqualTo(Some otherOrganizationId), $"{eventType}")

    [<Test>]
    member _.``each owner's cached repository name resolves to that owner's repository``() =
        let firstOwnerId = Guid.NewGuid()
        let secondOwnerId = Guid.NewGuid()
        let firstOrganizationId = Guid.NewGuid()
        let secondOrganizationId = Guid.NewGuid()
        let firstRepositoryId = Guid.NewGuid()
        let secondRepositoryId = Guid.NewGuid()
        let repositoryName = freshName "hello"

        memoryCache.CreateRepositoryNameEntry firstOwnerId firstOrganizationId repositoryName firstRepositoryId
        memoryCache.CreateRepositoryNameEntry secondOwnerId secondOrganizationId repositoryName secondRepositoryId

        Assert.That(resolveRepository firstOwnerId firstOrganizationId repositoryName, Is.EqualTo(Some firstRepositoryId))
        Assert.That(resolveRepository secondOwnerId secondOrganizationId repositoryName, Is.EqualTo(Some secondRepositoryId))

        // An organization ID cached under one owner doesn't answer for the same organization ID under another owner.
        Assert.That(memoryCache.GetRepositoryNameEntry secondOwnerId firstOrganizationId repositoryName, Is.EqualTo(None: RepositoryId option))

    [<Test>]
    member _.``a repository name cached as missing under one owner does not hide it under another owner``() =
        let ownerWithoutName = Guid.NewGuid()
        let ownerWithName = Guid.NewGuid()
        let organizationWithoutName = Guid.NewGuid()
        let organizationWithName = Guid.NewGuid()
        let repositoryId = Guid.NewGuid()
        let repositoryName = freshName "hello"

        memoryCache.CreateRepositoryNameEntry ownerWithName organizationWithName repositoryName repositoryId

        memoryCache.CreateRepositoryNameEntry ownerWithoutName organizationWithoutName repositoryName Grace.Shared.Constants.MemoryCache.EntityDoesNotExistGuid

        Assert.That(resolveRepository ownerWithName organizationWithName repositoryName, Is.EqualTo(Some repositoryId))
        Assert.That(resolveRepository ownerWithoutName organizationWithoutName repositoryName, Is.EqualTo(None: RepositoryId option))

    [<Test>]
    member _.``a repository rename or delete evicts its names under its owner and organization only``() =
        let ownerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let otherOwnerId = Guid.NewGuid()
        let otherOrganizationId = Guid.NewGuid()
        let otherRepositoryId = Guid.NewGuid()
        let oldName = freshName "hello"
        let newName = freshName "world"
        let deleteReason: DeleteReason = "name-cache-scope-test"

        let events: Grace.Types.Repository.RepositoryEventType list =
            [
                Grace.Types.Repository.RepositoryEventType.Created(oldName, Guid.NewGuid(), ownerId, organizationId, ObjectStorageProvider.AzureBlobStorage)
                Grace.Types.Repository.RepositoryEventType.NameSet newName
                Grace.Types.Repository.RepositoryEventType.LogicalDeleted(false, deleteReason)
                Grace.Types.Repository.RepositoryEventType.PhysicalDeleted
            ]

        for eventType in events do
            for name in [ oldName; newName ] do
                memoryCache.CreateRepositoryNameEntry ownerId organizationId name (Guid.NewGuid())
                memoryCache.CreateRepositoryNameEntry otherOwnerId otherOrganizationId name otherRepositoryId
                memoryCache.CreateRepositoryNameEntry otherOwnerId organizationId name otherRepositoryId

            forgetStaleRepositoryNames memoryCache ownerId organizationId oldName eventType

            Assert.That(memoryCache.GetRepositoryNameEntry ownerId organizationId oldName, Is.EqualTo(None: RepositoryId option), $"{eventType}")

            for name in [ oldName; newName ] do
                Assert.That(memoryCache.GetRepositoryNameEntry otherOwnerId otherOrganizationId name, Is.EqualTo(Some otherRepositoryId), $"{eventType}")

                Assert.That(memoryCache.GetRepositoryNameEntry otherOwnerId organizationId name, Is.EqualTo(Some otherRepositoryId), $"{eventType}")

            match eventType with
            | Grace.Types.Repository.RepositoryEventType.NameSet _ ->
                Assert.That(memoryCache.GetRepositoryNameEntry ownerId organizationId newName, Is.EqualTo(None: RepositoryId option))
            | _ -> ()
