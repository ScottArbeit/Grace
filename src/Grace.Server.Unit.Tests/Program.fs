namespace Grace.Server.Unit.Tests

open NUnit.Framework

/// Groups server unit test helpers for program.
module Program =

    /// Runs nothing for the test host. A child process started by PhysicalDeletionFailedWriteTests runs one #1162
    /// actor case here, one started by LibraryActorTests runs one #1144 story, and one started by
    /// BranchReferenceListHandlerTests runs one #1237 Reference list route, one started by OrganizationRecordedOwnerTests runs
    /// one #1254 recorded-owner case, and one started by ValidationSetActorTests runs one ValidationSet case, each in a process of
    /// its own.
    [<EntryPoint>]
    let main argv =
        match argv with
        | [| command; kind; scenario |] when command = PhysicalDeletionActorChild.Command -> PhysicalDeletionActorChild.run kind scenario
        | [| command; route; maxCount; evaluation; hashPrefix |] when command = BranchReferenceListHandlerChild.Command ->
            BranchReferenceListHandlerChild.run route (int maxCount) evaluation hashPrefix
        | [| command; scenario |] when command = OrganizationRecordedOwnerChild.Command -> OrganizationRecordedOwnerChild.run scenario
        | [| command; scenario |] when command = ValidationSetActorChild.Command -> ValidationSetActorChild.run scenario
        | [| command; scenario |] when command = Grace.Server.Tests.LibraryActorTests.FolderRestoreCommand ->
            Grace.Server.Tests.LibraryActorTests.RunFolderRestoreChild scenario
        | _ -> 0
