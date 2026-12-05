namespace Grace.Server.Unit.Tests

open NUnit.Framework

/// Groups server unit test helpers for program.
module Program =

    /// Runs nothing for the test host. A child process started by PhysicalDeletionFailedWriteTests runs one #1162
    /// actor case here, and one started by LibraryActorTests runs one #1144 story, each in a process of its own.
    [<EntryPoint>]
    let main argv =
        match argv with
        | [| command; kind; scenario |] when command = PhysicalDeletionActorChild.Command -> PhysicalDeletionActorChild.run kind scenario
        | [| command; scenario |] when command = Grace.Server.Tests.LibraryActorTests.FolderRestoreCommand ->
            Grace.Server.Tests.LibraryActorTests.RunFolderRestoreChild scenario
        | _ -> 0
