namespace Grace.Server.Unit.Tests

open NUnit.Framework

/// Groups server unit test helpers for program.
module Program =

    /// Runs nothing for the test host. A child process started by PhysicalDeletionFailedWriteTests runs one #1162
    /// actor case here, in a process of its own.
    [<EntryPoint>]
    let main argv =
        match argv with
        | [| command; kind; scenario |] when command = PhysicalDeletionActorChild.Command -> PhysicalDeletionActorChild.run kind scenario
        | [| command; route |] when command = BranchReferenceListHandlerChild.Command -> BranchReferenceListHandlerChild.run route
        | _ -> 0
