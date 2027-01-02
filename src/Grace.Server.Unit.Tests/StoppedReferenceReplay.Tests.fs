namespace Grace.Server.Tests

open Grace.Actors.Branch
open Grace.Shared.Constants
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open NodaTime
open NUnit.Framework
open System

/// Checks replay from the actual Branch command response when the Reference query lags.
module StoppedReferenceReplayTests =
    /// The query still sees an older Save, while the Branch already points beyond our local Reference.
    [<Test>]
    let StoppedReferenceCursorExcludesOlderResultsWhenQueryOmitsLocalReference () =
        let repositoryId = Guid.NewGuid()
        let branchId = Guid.NewGuid()

        /// Give each event a distinct root and creation time.
        let referenceAt kind second =
            { ReferenceDto.Default with
                RepositoryId = repositoryId
                BranchId = branchId
                ReferenceId = Guid.NewGuid()
                DirectoryId = Guid.NewGuid()
                Sha256Hash = Sha256Hash $"sha-{second}"
                Blake3Hash = Blake3Hash $"blake-{second}"
                ReferenceType = kind
                CreatedAt = Instant.FromUtc(2026, 7, 24, 12, 0, second)
            }

        let older = referenceAt ReferenceType.Save 1
        let newer = referenceAt ReferenceType.Save 3
        let branch = { BranchDto.Default with RepositoryId = repositoryId; BranchId = branchId; LatestReference = newer; LatestSave = newer }

        for kind, makeEvent in
            [
                ReferenceType.Save, Saved
                ReferenceType.Commit, Committed
                ReferenceType.Checkpoint, Checkpointed
            ] do
            let local = referenceAt kind 2
            let metadata = EventMetadata.New "local-reference" GraceSystemUser
            metadata.Properties[nameof ReferenceId] <- string local.ReferenceId
            let event = makeEvent (local, local.DirectoryId, local.Sha256Hash, local.Blake3Hash, local.ReferenceText)
            let response = createBranchCommandReturnValue branch { Event = event; Metadata = metadata }
            let cursor = string response.Properties["ReferenceEventCursor"]
            Assert.That(cursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor local.CreatedAt))

            match Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId branchId cursor [ older, "old" ] [ newer ] with
            | Error failure -> Assert.Fail($"Replay rejected the returned cursor: {failure}")
            | Ok replay -> Assert.That(replay.Events |> Array.map (fun item -> item.Reference.ReferenceId), Is.EqualTo([| newer.ReferenceId |]))
