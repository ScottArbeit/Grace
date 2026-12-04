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

    /// Builds the stored event history of a repository created with the given name.
    let createdAs (repositoryName: string) =
        [|
            repositoryEvent (Created(repositoryName, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ObjectStorageProvider.AzureBlobStorage))
            repositoryEvent Initialized
        |]

    [<Test>]
    member _.``a name no repository holds is free``() =
        let histories = [ createdAs "alpha"; createdAs "beta" ]

        Assert.That(Services.repositoryNameIsHeld "gamma" histories, Is.False)
        Assert.That(Services.repositoryNameIsHeld "gamma" [], Is.False)

    [<Test>]
    member _.``a repository's created name is held, ignoring case``() =
        let histories = [ createdAs "alpha"; createdAs "n" ]

        Assert.That(Services.repositoryNameIsHeld "n" histories, Is.True)
        Assert.That(Services.repositoryNameIsHeld "N" histories, Is.True)

    [<Test>]
    member _.``a name taken by a rename is held``() =
        let renamed = Array.append (createdAs "before") [| repositoryEvent (NameSet "after") |]

        Assert.That(Services.repositoryNameIsHeld "after" [ renamed ], Is.True)
        Assert.That(Services.repositoryNameIsHeld "AFTER" [ renamed ], Is.True)

    [<Test>]
    member _.``a name given up by a rename is free``() =
        let renamed = Array.append (createdAs "before") [| repositoryEvent (NameSet "after") |]

        Assert.That(Services.repositoryNameIsHeld "before" [ renamed ], Is.False)

    [<Test>]
    member _.``a logically deleted repository still holds its name``() =
        let deleted =
            Array.append
                (createdAs "n")
                [|
                    repositoryEvent (LogicalDeleted(false, "test"))
                |]

        Assert.That(Services.repositoryNameIsHeld "n" [ deleted ], Is.True)
        Assert.That(Services.repositoryNameIsHeld "N" [ deleted ], Is.True)

    [<Test>]
    member _.``a logically deleted repository holds the name it was renamed to``() =
        let deleted =
            Array.append
                (createdAs "before")
                [|
                    repositoryEvent (NameSet "after")
                    repositoryEvent (LogicalDeleted(true, "test"))
                |]

        Assert.That(Services.repositoryNameIsHeld "after" [ deleted ], Is.True)
        Assert.That(Services.repositoryNameIsHeld "before" [ deleted ], Is.False)
