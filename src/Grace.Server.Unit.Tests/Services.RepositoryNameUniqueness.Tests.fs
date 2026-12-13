namespace Grace.Server.Tests

open Grace.Actors
open Grace.Types.Common
open Grace.Types.Repository
open NUnit.Framework
open System

/// Covers how the repository-name uniqueness check decides that a name is already held within an organization.
[<Parallelizable(ParallelScope.All)>]
type ServicesRepositoryNameUniquenessTests() =

    /// Wraps a repository event type in a stored repository event.
    let repositoryEvent eventType = { Event = eventType; Metadata = EventMetadata.New "repository-name-uniqueness-test" "test" }

    /// Builds the stored event history of the given repository, created with the given name.
    let created (repositoryId: RepositoryId) (repositoryName: string) =
        [|
            repositoryEvent (Created(repositoryName, repositoryId, Guid.NewGuid(), Guid.NewGuid(), ObjectStorageProvider.AzureBlobStorage))
            repositoryEvent Initialized
        |]

    /// Builds the stored event history of a new repository created with the given name.
    let createdAs (repositoryName: string) = created (Guid.NewGuid()) repositoryName

    /// Asks whether a create would find the name held: no repository is excluded.
    let heldForCreate repositoryName histories = Services.repositoryNameIsHeld None repositoryName histories

    [<Test>]
    member _.``a name no repository holds is free``() =
        let histories = [ createdAs "alpha"; createdAs "beta" ]

        Assert.That(heldForCreate "gamma" histories, Is.False)
        Assert.That(heldForCreate "gamma" [], Is.False)

    [<Test>]
    member _.``a repository's created name is held, ignoring case``() =
        let histories = [ createdAs "alpha"; createdAs "n" ]

        Assert.That(heldForCreate "n" histories, Is.True)
        Assert.That(heldForCreate "N" histories, Is.True)

    [<Test>]
    member _.``a name taken by a rename is held``() =
        let renamed = Array.append (createdAs "before") [| repositoryEvent (NameSet "after") |]

        Assert.That(heldForCreate "after" [ renamed ], Is.True)
        Assert.That(heldForCreate "AFTER" [ renamed ], Is.True)

    [<Test>]
    member _.``a name given up by a rename is free``() =
        let renamed = Array.append (createdAs "before") [| repositoryEvent (NameSet "after") |]

        Assert.That(heldForCreate "before" [ renamed ], Is.False)

    [<Test>]
    member _.``a logically deleted repository still holds its name``() =
        let deleted =
            Array.append
                (createdAs "n")
                [|
                    repositoryEvent (LogicalDeleted(false, "test"))
                |]

        Assert.That(heldForCreate "n" [ deleted ], Is.True)
        Assert.That(heldForCreate "N" [ deleted ], Is.True)

    [<Test>]
    member _.``a logically deleted repository holds the name it was renamed to``() =
        let deleted =
            Array.append
                (createdAs "before")
                [|
                    repositoryEvent (NameSet "after")
                    repositoryEvent (LogicalDeleted(true, "test"))
                |]

        Assert.That(heldForCreate "after" [ deleted ], Is.True)
        Assert.That(heldForCreate "before" [ deleted ], Is.False)

    [<Test>]
    member _.``a repository renamed to its own name or a case-only variant doesn't collide with itself``() =
        let renamedId = Guid.NewGuid()

        let histories =
            [
                created renamedId "myrepo"
                createdAs "other"
            ]

        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "myrepo" histories, Is.False)
        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "MyRepo" histories, Is.False)

    [<Test>]
    member _.``a repository renamed to another repository's name still collides``() =
        let renamedId = Guid.NewGuid()

        let deletedOther =
            Array.append
                (createdAs "deleted")
                [|
                    repositoryEvent (LogicalDeleted(false, "test"))
                |]

        let histories =
            [
                created renamedId "myrepo"
                createdAs "other"
                deletedOther
            ]

        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "other" histories, Is.True)
        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "OTHER" histories, Is.True)
        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "deleted" histories, Is.True)
