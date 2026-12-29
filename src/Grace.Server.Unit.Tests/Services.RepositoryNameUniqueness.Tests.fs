namespace Grace.Server.Tests

open Grace.Actors
open Grace.Server.Unit.Tests
open Grace.Types.Common
open Grace.Types.Repository
open NUnit.Framework
open System

/// Covers how the repository-name uniqueness check decides that a name is already held within an organization.
[<NonParallelizable>]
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

    /// Return a stored history in the same wrapper the query deserializes.
    let row history = box (Services.RepositoryEventValue(State = history))

    /// Run the public check with scripted Cosmos pages and restore the shared actor context.
    let checkPages pages check =
        task {
            let container = RecordingCosmosContainer(fun _ -> pages)
            let previousContainer = Context.cosmosContainer
            let previousProvider = Context.actorStateStorageProvider

            try
                Context.setCosmosContainer container
                Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                let! result = check ()
                Assert.That(container.Received.Count, Is.EqualTo(1))
                return result, container
            finally
                Context.setActorStateStorageProvider previousProvider
                Context.setCosmosContainer previousContainer
        }

    /// Scripted pages do not evaluate SQL. Check the query the public create path actually submits.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.``the submitted query narrows histories to created or renamed names within the organization``() =
        ActorTestHarness.withActorContext (ActorTestHarness.grainFactory (fun _ _ -> failwith "Unexpected grain lookup.")) (fun () ->
            task {
                let! result, container = checkPages [ Ok [||] ] (fun () -> Services.repositoryNameIsUnique "owner" "org" "AtLaS" "create")
                Assert.That(result, Is.EqualTo(Ok true: Result<bool, string>))
                let query = container.Received[0]
                let sql = System.Text.RegularExpressions.Regex.Replace(query.QueryText, @"\s+", " ").Trim()

                let candidates =
                    "AND (STRINGEQUALS(c.State[0].Event.created.repositoryName, @repositoryName, true) "
                    + "OR EXISTS (SELECT VALUE e FROM e IN c.State WHERE STRINGEQUALS(e.Event.nameSet, @repositoryName, true)))"

                Assert.That(sql, Does.Contain(candidates), "The query must narrow histories by created or renamed name.")
                Assert.That(sql, Does.StartWith("SELECT c.State FROM c WHERE "))
                Assert.That(sql, Does.Contain("STRINGEQUALS(c.State[0].Event.created.organizationId, @organizationId, true)"))
                Assert.That(sql, Does.Contain("STRINGEQUALS(c.State[0].Event.created.ownerId, @ownerId, true)"))
                Assert.That(sql, Does.Contain("c.State[0].Event.created.repositoryName != ''"))
                Assert.That(sql, Does.Contain("c.PartitionKey2 = @grainType"))

                let parameters =
                    query.GetQueryParameters()
                    |> Seq.map (fun struct (name, value) -> name, string value)
                    |> dict

                Assert.That(parameters["@ownerId"], Is.EqualTo("owner"))
                Assert.That(parameters["@organizationId"], Is.EqualTo("org"))
                Assert.That(parameters["@grainType"], Is.EqualTo(Grace.Actors.Constants.StateName.Repository))
                Assert.That(parameters["@repositoryName"], Is.EqualTo("AtLaS"))
            })

    /// A logically deleted holder still blocks a rename. Reading another page would fail.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.``a current holder stops the iterator before the next page``() =
        ActorTestHarness.withActorContext (ActorTestHarness.grainFactory (fun _ _ -> failwith "Unexpected grain lookup.")) (fun () ->
            task {
                let self = Guid.NewGuid()
                let former = Array.append (createdAs "Atlas") [| repositoryEvent (NameSet "other") |]

                let current =
                    Array.append
                        (createdAs "before")
                        [|
                            repositoryEvent (NameSet "ATLAS")
                            repositoryEvent (LogicalDeleted(false, "test"))
                        |]

                let pages: Result<obj array, exn> list =
                    [
                        Ok [| row former |]
                        Ok [||]
                        Ok [| row (created self "Atlas") |]
                        Ok [| row current |]
                        Error(InvalidOperationException("Read past the holder."))
                    ]

                let! result, container = checkPages pages (fun () -> Services.repositoryNameIsUniqueForRename self "owner" "org" "atlas" "rename")
                Assert.That(container.PagesRead, Is.EqualTo(4))
                Assert.That(result, Is.EqualTo(Ok false: Result<bool, string>))
            })

    /// A historical match and an empty page cannot establish availability.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.``a released name is free only after the last page``() =
        ActorTestHarness.withActorContext (ActorTestHarness.grainFactory (fun _ _ -> failwith "Unexpected grain lookup.")) (fun () ->
            task {
                let former = Array.append (createdAs "Atlas") [| repositoryEvent (NameSet "other") |]
                let renamed = Array.append (createdAs "before") [| repositoryEvent (NameSet "atlas"); repositoryEvent (NameSet "after") |]
                let pages: Result<obj array, exn> list = [ Ok [| row former |]; Ok [||]; Ok [| row renamed |] ]
                let! result, container = checkPages pages (fun () -> Services.repositoryNameIsUnique "owner" "org" "ATLAS" "create")
                Assert.That(container.PagesRead, Is.EqualTo(3))
                Assert.That(result, Is.EqualTo(Ok true: Result<bool, string>))
            })

    /// A failed continuation leaves the name undecided.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.``a failed page refuses the availability check``() =
        ActorTestHarness.withActorContext (ActorTestHarness.grainFactory (fun _ _ -> failwith "Unexpected grain lookup.")) (fun () ->
            task {
                let pages: Result<obj array, exn> list = [ Ok [||]; Error(InvalidOperationException("Continuation failed.")); Ok [||] ]
                let! result, container = checkPages pages (fun () -> Services.repositoryNameIsUnique "owner" "org" "atlas" "create")
                Assert.That(container.PagesRead, Is.EqualTo(2))
                Assert.That(Result.isError result, Is.True)
            })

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
    member _.``a former holder does not hide a later repository that took the name by rename``() =
        let former = Array.append (createdAs "atlas") [| repositoryEvent (NameSet "other") |]
        let current = Array.append (createdAs "before") [| repositoryEvent (NameSet "Atlas") |]

        Assert.That(heldForCreate "ATLAS" [ former; current ], Is.True)

    [<Test>]
    member _.``a logically deleted repository still holds its name``() =
        let deleted = Array.append (createdAs "n") [| repositoryEvent (LogicalDeleted(false, "test")) |]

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

        let histories = [ created renamedId "myrepo"; createdAs "other" ]

        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "myrepo" histories, Is.False)
        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "MyRepo" histories, Is.False)

    [<Test>]
    member _.``a repository renamed to another repository's name still collides``() =
        let renamedId = Guid.NewGuid()

        let deletedOther = Array.append (createdAs "deleted") [| repositoryEvent (LogicalDeleted(false, "test")) |]

        let histories = [ created renamedId "myrepo"; createdAs "other"; deletedOther ]

        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "other" histories, Is.True)
        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "OTHER" histories, Is.True)
        Assert.That(Services.repositoryNameIsHeld (Some renamedId) "deleted" histories, Is.True)
