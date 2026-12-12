namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Drives the real ContentBlockMetadata grain over stored grain documents whose writes and reloads a test can fail, so a
/// retry's answer can be checked against what storage actually holds.
[<Parallelizable(ParallelScope.All)>]
type ContentBlockMetadataPersistenceActorTests() =

    let storagePoolId = StoragePoolId "pool-main"
    let contentBlockAddress = ContentBlockAddress "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
    let actorKey = ContentBlockMetadataActorKey.Create storagePoolId contentBlockAddress

    let placement =
        {
            StorageAccountName = "cas-account"
            StorageContainerName = StorageContainerName "cas-container"
            ObjectKey = StorageKeys.contentBlockObjectKey contentBlockAddress
            ETag = Some "etag-1"
        }

    /// Older metadata another upload already merged, and the later upload's own range of the same block.
    let olderRange = { OrdinalStart = 0; OrdinalCount = 8; ActiveManifestCount = 0; PhysicalOffset = 0L; PhysicalLength = 1024L }
    let laterRange = { OrdinalStart = 8; OrdinalCount = 4; ActiveManifestCount = 0; PhysicalOffset = 1024L; PhysicalLength = 512L }

    let mergeOf operationId range =
        {
            OperationId = operationId
            StoragePoolId = storagePoolId
            ContentBlockAddress = contentBlockAddress
            BlockFormatVersion = 1s
            StoragePlacement = placement
            Ranges = [| range |]
            ExpectedMetadataVersion = None
            RequireMissingMetadata = false
            ExpectedRanges = Array.empty
            IsFinalizeContribution = true
        }

    /// One stored block's events, kept as the Cosmos grain document JSON an activation reads.
    let storedEvents () =
        StoredGrainDocument<List<ContentBlockMetadataEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> document)),
            (fun () -> List<ContentBlockMetadataEvent>())
        )

    /// The events storage holds, read back from the stored document.
    let durableEvents (document: StoredGrainDocument<List<ContentBlockMetadataEvent>>) =
        match document.Document with
        | Some stored ->
            ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> stored)
            |> Seq.toArray
        | None -> Array.empty

    /// The operation IDs of the merges storage holds.
    let durableMerges (document: StoredGrainDocument<List<ContentBlockMetadataEvent>>) =
        durableEvents document
        |> Array.choose (fun metadataEvent ->
            match metadataEvent.Event with
            | ContentBlockMetadataEventType.PhysicalRangesMerged (operationId, _) -> Some operationId
            | _ -> None)
        |> Array.toList

    /// A DedupeIndex double that records the metadata the grain publishes after each accepted command.
    let dedupeDouble (publications: List<ContentBlockMetadata>) =
        ActorTestHarness.dispatchProxy<IDedupeIndexActor> (fun methodInfo arguments ->
            match methodInfo.Name with
            | "WriteAfterAuthoritativeMetadata" ->
                publications.Add(arguments[0] :?> ContentBlockMetadata)
                box (Task.FromResult(Array.empty<DedupeIndex.DedupeIndexRecord>))
            | name -> failwith $"Unexpected DedupeIndex call {name}.")

    /// Runs `body` with one activation of the real grain over `document`; the activation stays active between calls.
    let withActivation
        (document: StoredGrainDocument<List<ContentBlockMetadataEvent>>)
        (publications: List<ContentBlockMetadata>)
        (body: IContentBlockMetadataActor -> Task)
        =
        let dedupe = dedupeDouble publications

        let factory =
            ActorTestHarness.grainFactory (fun grainInterface _ ->
                if grainInterface = typeof<IDedupeIndexActor> then
                    box dedupe
                else
                    failwith $"Unexpected grain {grainInterface.Name}.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let grain = ContentBlockMetadata.ContentBlockMetadataActor(document.Activate())
                ActorTestHarness.attachGrain grain (GrainId.Create("contentblockmetadata", actorKey)) factory ignore
                do! grain.OnActivateAsync(CancellationToken.None)
                do! body (grain :> IContentBlockMetadataActor)
            })

    /// Sends one merge and reports its result, or the exception it failed with.
    let send (actor: IContentBlockMetadataActor) operationId range =
        task {
            try
                let! result = actor.MergePhysicalRanges (mergeOf operationId range) (EventMetadata.New operationId "tester")
                return Choice1Of2 result
            with
            | ex -> return Choice2Of2 ex
        }

    /// Runs one grain call and reports its result, or the exception it failed with.
    let attempt (call: unit -> Task<'T>) =
        task {
            try
                let! result = call ()
                return Choice1Of2 result
            with
            | ex -> return Choice2Of2 ex
        }

    /// The operation IDs of the merges in an event list read from the grain.
    let mergesIn (events: IReadOnlyList<ContentBlockMetadataEvent>) =
        events
        |> Seq.choose (fun metadataEvent ->
            match metadataEvent.Event with
            | ContentBlockMetadataEventType.PhysicalRangesMerged (operationId, _) -> Some operationId
            | _ -> None)
        |> Seq.toList

    let olderQuery = { OrdinalStart = olderRange.OrdinalStart; OrdinalCount = olderRange.OrdinalCount }
    let laterQuery = { OrdinalStart = laterRange.OrdinalStart; OrdinalCount = laterRange.OrdinalCount }

    /// Sends GetEvents, Exists, Get and GetRangePresence for the later range, in that order, and describes each one that
    /// answered rather than failed.
    let readAnswers (actor: IContentBlockMetadataActor) =
        task {
            let answered what (outcome: Choice<'T, exn>) =
                match outcome with
                | Choice1Of2 answer -> [ $"{what} answered %A{answer}" ]
                | Choice2Of2 _ -> []

            let! events =
                attempt (fun () ->
                    task {
                        let! events = actor.GetEvents "reader"
                        return mergesIn events
                    })

            let! exists = attempt (fun () -> actor.Exists "reader")

            let! metadata =
                attempt (fun () ->
                    task {
                        let! metadata = actor.Get "reader"

                        return
                            metadata
                            |> Option.map (fun metadata -> metadata.MetadataVersion, metadata.Ranges.Length)
                    })

            let! presence = attempt (fun () -> actor.GetRangePresence laterQuery "reader")

            return
                answered "GetEvents (merges)" events
                @ answered "Exists" exists
                  @ answered "Get (version, range count)" metadata
                    @ answered "GetRangePresence (later range)" presence
        }

    /// Two repositories may start sessions with the same caller-chosen GUID; a hold names the repository and the session.
    let sessionOneInRepositoryA = (Guid.Parse "11111111-1111-1111-1111-111111111111", Guid.Parse "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
    let sessionOneInRepositoryB = (Guid.Parse "22222222-2222-2222-2222-222222222222", Guid.Parse "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
    let sessionTwoInRepositoryA = (Guid.Parse "11111111-1111-1111-1111-111111111111", Guid.Parse "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")

    let noHolders: Set<RepositoryId * UploadSessionId> = Set.empty

    /// The holds and retirements storage records, folded from the stored events.
    let durableHolds (document: StoredGrainDocument<List<ContentBlockMetadataEvent>>) =
        let dto =
            durableEvents document
            |> Array.fold (fun dto metadataEvent -> ContentBlockMetadataDto.UpdateDto metadataEvent dto) ContentBlockMetadataDto.Empty

        dto.UploadHolds, dto.RetiredUploadHolds

    /// How many hold and release events storage holds.
    let durableHoldEvents (document: StoredGrainDocument<List<ContentBlockMetadataEvent>>) =
        let events = durableEvents document

        let count isMatch =
            events
            |> Array.filter (fun metadataEvent -> isMatch metadataEvent.Event)
            |> Array.length

        count (function
            | ContentBlockMetadataEventType.UploadHoldAcquired _ -> true
            | _ -> false),
        count (function
            | ContentBlockMetadataEventType.UploadHoldReleased _ -> true
            | _ -> false)

    let acquireHold (actor: IContentBlockMetadataActor) (repositoryId, uploadSessionId) =
        attempt (fun () -> actor.AcquireUploadHold repositoryId uploadSessionId (EventMetadata.New "hold" "tester"))

    let releaseHold (actor: IContentBlockMetadataActor) (repositoryId, uploadSessionId) =
        attempt (fun () -> actor.ReleaseUploadHold repositoryId uploadSessionId (EventMetadata.New "release" "tester"))

    let expectAccepted what outcome =
        match outcome with
        | Choice1Of2 (Ok ()) -> ()
        | Choice1Of2 (Error (error: GraceError)) -> Assert.Fail($"{what} was refused: {error.Error}")
        | Choice2Of2 (ex: Exception) -> Assert.Fail($"{what} failed: {ex.Message}")

    let expectRefused what outcome =
        match outcome with
        | Choice1Of2 (Error (_: GraceError)) -> ()
        | Choice1Of2 (Ok ()) -> Assert.Fail($"{what} must be refused, but it was accepted.")
        | Choice2Of2 (ex: Exception) -> Assert.Fail($"{what} must be refused, but it failed: {ex.Message}")

    /// Fails the next `count` calls of a storage hook with `message`.
    let failNext (count: int) (message: string) =
        let remaining = ref count

        fun () ->
            if remaining.Value > 0 then
                remaining.Value <- remaining.Value - 1
                raise (InvalidOperationException message)

    let expectFailure what outcome =
        match outcome with
        | Choice2Of2 (_: Exception) -> ()
        | Choice1Of2 result -> Assert.Fail($"{what} must fail, but it answered {result}.")

    let expectDecision what outcome =
        match outcome with
        | Choice1Of2 (Ok (returnValue: GraceReturnValue<ContentBlockMetadataDecision>)) -> returnValue.ReturnValue
        | Choice1Of2 (Error error) -> failwith $"{what} answered an error: {error.Error}"
        | Choice2Of2 (ex: Exception) -> failwith $"{what} failed: {ex.Message}"

    /// Use the upload actor's actual finalize command so a difference in either side's operation identity fails the test.
    let finalizeMergeId (repositoryId, sessionId) operationId address =
        let session =
            { Grace.Types.UploadSession.UploadSessionDto.Default with
                RepositoryId = repositoryId
                UploadSessionId = sessionId
                StoragePoolId = storagePoolId
                ConfirmedBlockUploads =
                    [|
                        {
                            ContentBlockAddress = address
                            PayloadLength = olderRange.PhysicalLength
                            StoragePlacement = placement
                            Ranges = [| olderRange |]
                            ConfirmedAt = NodaTime.Instant.FromUnixTimeSeconds 1L
                        }
                    |]
            }

        let manifest =
            FileManifest.Create(
                "manifest",
                olderRange.PhysicalLength,
                [
                    ContentBlock.Create(address, 0L, olderRange.PhysicalLength)
                ]
            )

        match Grace.Actors.UploadSession.createContentBlockMetadataMergeCommandsForFinalizedUploads storagePoolId operationId session manifest with
        | [| ContentBlockMetadataCommand.MergePhysicalRanges merge |] -> merge.OperationId
        | _ -> failwith "Expected one uploaded block merge."

    let holder = sessionOneInRepositoryA
    let finalizeId = "finalize:1"
    let expectedMerge = finalizeMergeId holder finalizeId contentBlockAddress

    /// Ask the real grain to release the included block for this repository, session and completion.
    let releaseCompleted (actor: IContentBlockMetadataActor) =
        attempt (fun () -> actor.ReleaseCompletedUploadHold (fst holder) (snd holder) finalizeId (EventMetadata.New "completion" "tester"))

    /// Start each completion scenario from a committed hold.
    let holdBlock actor =
        task {
            let! held = acquireHold actor holder
            expectAccepted "Acquire" held
        }

    /// With older metadata present, a rejected merge retried on the same activation must not be answered as a replay
    /// unless storage holds that merge: the retry writes it, and storage then holds it exactly once.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARejectedMergeRetriedOnTheSameActivationIsWrittenNotReplayed() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! older = send actor "older-upload-merge" olderRange
                expectDecision "The older merge" older |> ignore

                let rejectOnce = failNext 1 "simulated rejected ContentBlockMetadata write"
                document.BeforeCommit <- fun _ -> rejectOnce ()

                let! rejected = send actor "later-upload-merge" laterRange
                expectFailure "The rejected merge" rejected
                Assert.That(durableMerges document, Is.EqualTo([ "older-upload-merge" ]), "Storage does not hold the rejected merge.")
                Assert.That(publications.Count, Is.EqualTo(1), "The rejected merge published nothing.")

                let! retry = send actor "later-upload-merge" laterRange
                let decision = expectDecision "The retry" retry

                Assert.That(decision.WasIdempotentReplay, Is.False, "Storage held no such merge, so the retry is not a replay.")

                Assert.That(
                    durableMerges document,
                    Is.EqualTo(
                        [
                            "older-upload-merge"
                            "later-upload-merge"
                        ]
                    )
                )

                Assert.That(document.Writes, Is.EqualTo(2), "The older merge and the retried merge each committed once.")
            })

    /// After a rejected merge, a retry whose reload of persisted state fails decides nothing: it writes nothing and
    /// publishes nothing. The next retry reloads and writes the merge.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedReloadAfterARejectedMergeDecidesNothing() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! older = send actor "older-upload-merge" olderRange
                expectDecision "The older merge" older |> ignore

                let rejectOnce = failNext 1 "simulated rejected ContentBlockMetadata write"
                document.BeforeCommit <- fun _ -> rejectOnce ()
                // The reload right after the rejected write and the retry's reload both fail.
                document.BeforeRead <- failNext 2 "simulated ContentBlockMetadata reload failure"

                let! rejected = send actor "later-upload-merge" laterRange
                expectFailure "The rejected merge" rejected
                let publicationsBeforeRetry = publications.Count

                let! retry = send actor "later-upload-merge" laterRange
                expectFailure "A retry whose reload fails" retry
                Assert.That(document.Writes, Is.EqualTo(1), "Nothing was written after the failed reload.")
                Assert.That(publications.Count, Is.EqualTo(publicationsBeforeRetry), "Nothing was published after the failed reload.")
                Assert.That(durableMerges document, Is.EqualTo([ "older-upload-merge" ]))

                let! recovered = send actor "later-upload-merge" laterRange
                let decision = expectDecision "The retry after a successful reload" recovered

                Assert.That(decision.WasIdempotentReplay, Is.False)

                Assert.That(
                    durableMerges document,
                    Is.EqualTo(
                        [
                            "older-upload-merge"
                            "later-upload-merge"
                        ]
                    )
                )

                Assert.That(document.Writes, Is.EqualTo(2))
            })

    /// A merge that committed but lost its reply is a true replay on retry: storage holds it, so the retry writes
    /// nothing more to the metadata document, answers the committed metadata, and publishes that metadata once.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ACommittedMergeWhoseReplyWasLostIsReplayedWithoutAnotherWrite() =
        let document = storedEvents ()
        document.EnforceEtag <- true
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! older = send actor "older-upload-merge" olderRange
                expectDecision "The older merge" older |> ignore

                let loseReplyOnce = failNext 1 "simulated lost ContentBlockMetadata write reply"
                document.AfterCommit <- fun _ -> loseReplyOnce ()

                let! lost = send actor "later-upload-merge" laterRange
                expectFailure "The merge whose reply was lost" lost
                Assert.That(publications.Count, Is.EqualTo(1), "The merge whose reply was lost published nothing.")

                Assert.That(
                    durableMerges document,
                    Is.EqualTo(
                        [
                            "older-upload-merge"
                            "later-upload-merge"
                        ]
                    ),
                    "The merge committed."
                )

                let! retry = send actor "later-upload-merge" laterRange
                let decision = expectDecision "The retry" retry

                Assert.That(decision.WasIdempotentReplay, Is.True, "Storage holds the merge, so the retry is a replay.")
                Assert.That(decision.Metadata.MetadataVersion, Is.EqualTo(2L), "The replay answers the committed metadata.")
                Assert.That(decision.Metadata.Ranges, Is.EqualTo([| olderRange; laterRange |]))
                Assert.That(document.Writes, Is.EqualTo(2), "The replay wrote nothing to the metadata document.")
                Assert.That(document.RejectedWrites, Is.Zero)

                Assert.That(
                    durableMerges document,
                    Is.EqualTo(
                        [
                            "older-upload-merge"
                            "later-upload-merge"
                        ]
                    )
                )

                Assert.That(publications.Count, Is.EqualTo(2), "The replay published once.")
                Assert.That(publications[1].MetadataVersion, Is.EqualTo(2L), "The replay published the committed metadata.")
                Assert.That(publications[1].Ranges, Is.EqualTo([| olderRange; laterRange |]))
            })

    /// After a rejected merge whose reload fails, no read answers from this activation: storage may or may not hold the
    /// merge. Once a reload succeeds, the events read back are exactly the stored ones.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReadsAfterARejectedMergeAndAFailedReloadAnswerNothingUncommitted() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! older = send actor "older-upload-merge" olderRange
                expectDecision "The older merge" older |> ignore

                let rejectOnce = failNext 1 "simulated rejected ContentBlockMetadata write"
                document.BeforeCommit <- fun _ -> rejectOnce ()
                // The reload right after the rejected write, and each read's reload, fail.
                document.BeforeRead <- failNext 5 "simulated ContentBlockMetadata reload failure"

                let! rejected = send actor "later-upload-merge" laterRange
                expectFailure "The rejected merge" rejected

                let! answers = readAnswers actor
                Assert.That(answers, Is.Empty, "No read answers while the merge's outcome is unknown.")

                let! reloaded = actor.GetEvents "reader"
                Assert.That(mergesIn reloaded, Is.EqualTo([ "older-upload-merge" ]), "The events read are the stored ones.")
                Assert.That(document.Writes, Is.EqualTo(1))
                Assert.That(publications.Count, Is.EqualTo(1))
            })

    /// After a merge that committed but lost its reply, and whose reload fails, no read answers from this activation's
    /// earlier metadata. Once a reload succeeds, reads answer the committed metadata, and healthy reads reload nothing.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReadsAfterALostReplyAndAFailedReloadAnswerNothingStale() =
        let document = storedEvents ()
        document.EnforceEtag <- true
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let loseReplyOnce = failNext 1 "simulated lost ContentBlockMetadata write reply"
                document.AfterCommit <- fun _ -> loseReplyOnce ()
                let failReloads = failNext 5 "simulated ContentBlockMetadata reload failure"
                let reloads = ref 0

                document.BeforeRead <-
                    fun () ->
                        reloads.Value <- reloads.Value + 1
                        failReloads ()

                let! lost = send actor "first-upload-merge" laterRange
                expectFailure "The merge whose reply was lost" lost
                Assert.That(durableMerges document, Is.EqualTo([ "first-upload-merge" ]), "The merge committed.")

                let! answers = readAnswers actor
                Assert.That(answers, Is.Empty, "No read answers while the merge's outcome is unknown.")

                let! exists = actor.Exists "reader"
                Assert.That(exists, Is.True, "Storage holds the committed merge.")
                let reloadsAfterRecovery = reloads.Value

                let! metadata = actor.Get "reader"

                Assert.That(
                    metadata
                    |> Option.map (fun metadata -> metadata.MetadataVersion),
                    Is.EqualTo(Some 1L)
                )

                let! presence = actor.GetRangePresence laterQuery "reader"
                Assert.That(presence, Is.EqualTo(ContentBlockRangePresence.Reclaimable))
                let! events = actor.GetEvents "reader"
                Assert.That(mergesIn events, Is.EqualTo([ "first-upload-merge" ]))

                Assert.That(reloads.Value, Is.EqualTo(reloadsAfterRecovery), "Reads after a successful reload reload nothing.")
                Assert.That(document.Writes, Is.EqualTo(1))
                Assert.That(publications, Is.Empty, "The merge whose reply was lost published nothing.")
            })

    /// Reads on a healthy activation answer from memory and reload nothing from storage.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.HealthyReadsReloadNothing() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()
        let reloads = ref 0
        document.BeforeRead <- fun () -> reloads.Value <- reloads.Value + 1

        withActivation document publications (fun actor ->
            task {
                let! older = send actor "older-upload-merge" olderRange
                expectDecision "The older merge" older |> ignore

                let! exists = actor.Exists "reader"
                let! metadata = actor.Get "reader"
                let! presence = actor.GetRangePresence olderQuery "reader"
                let! events = actor.GetEvents "reader"

                Assert.That(exists, Is.True)
                Assert.That(metadata.IsSome, Is.True)
                Assert.That(presence, Is.EqualTo(ContentBlockRangePresence.Reclaimable))
                Assert.That(mergesIn events, Is.EqualTo([ "older-upload-merge" ]))
                Assert.That(reloads.Value, Is.Zero, "No read reloaded storage.")
                Assert.That(document.Writes, Is.EqualTo(1))
            })

    /// Each session holds the block on its own: a session's release ends only its own hold, a session with the same GUID
    /// in another repository is a different holder, and holding again writes nothing.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SessionsHoldABlockIndependentlyAndOnlyTheirOwnReleaseEndsTheirHold() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                for holder in
                    [
                        sessionOneInRepositoryA
                        sessionOneInRepositoryB
                        sessionTwoInRepositoryA
                    ] do
                    let! acquired = acquireHold actor holder
                    expectAccepted "An acquisition" acquired

                Assert.That(
                    fst (durableHolds document),
                    Is.EqualTo(
                        set [ sessionOneInRepositoryA
                              sessionOneInRepositoryB
                              sessionTwoInRepositoryA ]
                    )
                )

                Assert.That(document.Writes, Is.EqualTo(3))

                let! released = releaseHold actor sessionOneInRepositoryA
                expectAccepted "The first session's release" released

                Assert.That(
                    durableHolds document,
                    Is.EqualTo(
                        (set [ sessionOneInRepositoryB
                               sessionTwoInRepositoryA ],
                         set [ sessionOneInRepositoryA ])
                    )
                )

                let! heldAgain = acquireHold actor sessionOneInRepositoryB
                expectAccepted "Holding again" heldAgain
                Assert.That(document.Writes, Is.EqualTo(4), "Holding again wrote nothing.")

                for holder in
                    [
                        sessionOneInRepositoryB
                        sessionTwoInRepositoryA
                    ] do
                    let! released = releaseHold actor holder
                    expectAccepted "A release" released

                let! releasedAgain = releaseHold actor sessionTwoInRepositoryA
                expectAccepted "Releasing again" releasedAgain

                Assert.That(fst (durableHolds document), Is.Empty)
                Assert.That(snd (durableHolds document), Has.Count.EqualTo(3))
                Assert.That(document.Writes, Is.EqualTo(6), "Releasing again wrote nothing.")
                Assert.That(publications, Is.Empty, "Holds publish nothing to DedupeIndex.")
            })

    /// A session that released its hold cannot hold the block again, including when its release arrived before any hold.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ALateAcquisitionAfterReleaseIsRefused() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! acquired = acquireHold actor sessionOneInRepositoryA
                expectAccepted "The acquisition" acquired
                let! released = releaseHold actor sessionOneInRepositoryA
                expectAccepted "The release" released

                let! late = acquireHold actor sessionOneInRepositoryA
                expectRefused "An acquisition after the release" late

                let! releasedFirst = releaseHold actor sessionTwoInRepositoryA
                expectAccepted "A release before any hold" releasedFirst
                let! lateFirst = acquireHold actor sessionTwoInRepositoryA
                expectRefused "An acquisition after a release that arrived first" lateFirst

                Assert.That(
                    durableHolds document,
                    Is.EqualTo(
                        (noHolders,
                         set [ sessionOneInRepositoryA
                               sessionTwoInRepositoryA ])
                    )
                )

                Assert.That(document.Writes, Is.EqualTo(3), "Refused acquisitions wrote nothing.")
                Assert.That(publications, Is.Empty)
            })

    /// Holds never create, change or hide the block's Metadata: a held block without metadata still reads as absent, and
    /// releasing every hold on a block with metadata leaves that metadata exactly as it was.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.HoldsNeitherCreateNorChangeMetadata() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! acquired = acquireHold actor sessionOneInRepositoryA
                expectAccepted "The acquisition" acquired

                let! exists = actor.Exists "reader"
                let! metadata = actor.Get "reader"
                let! presence = actor.GetRangePresence olderQuery "reader"
                Assert.That(exists, Is.False, "A held block without metadata has no metadata.")
                Assert.That(metadata.IsNone, Is.True)
                Assert.That(presence, Is.EqualTo(ContentBlockRangePresence.Absent))
                Assert.That(publications, Is.Empty)

                let! merged = send actor "older-upload-merge" olderRange
                let mergedMetadata = (expectDecision "The merge" merged).Metadata

                let! acquiredAfterMerge = acquireHold actor sessionTwoInRepositoryA
                expectAccepted "An acquisition after the merge" acquiredAfterMerge

                for holder in
                    [
                        sessionOneInRepositoryA
                        sessionTwoInRepositoryA
                    ] do
                    let! released = releaseHold actor holder
                    expectAccepted "A release" released

                let! exists = actor.Exists "reader"
                let! metadata = actor.Get "reader"
                let! presence = actor.GetRangePresence olderQuery "reader"
                Assert.That(exists, Is.True)
                Assert.That(metadata, Is.EqualTo(Some mergedMetadata), "Releasing every hold left the metadata as it was.")
                Assert.That(presence, Is.EqualTo(ContentBlockRangePresence.Reclaimable))
                Assert.That(fst (durableHolds document), Is.Empty)
                Assert.That(publications, Has.Count.EqualTo(1), "Only the merge published to DedupeIndex.")
            })

    /// A rejected hold or release write is retried from what storage holds on the same activation: the retry writes the
    /// event once, and storage never holds an unwritten copy of it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARejectedHoldWriteIsRetriedFromWhatStorageHolds() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let rejectAcquisition = failNext 1 "simulated rejected hold write"
                document.BeforeCommit <- fun _ -> rejectAcquisition ()
                let! rejected = acquireHold actor sessionOneInRepositoryA
                expectFailure "The rejected acquisition" rejected
                Assert.That(document.Document, Is.Null, "Storage holds nothing.")

                let! retried = acquireHold actor sessionOneInRepositoryA
                expectAccepted "The retried acquisition" retried
                Assert.That(durableHoldEvents document, Is.EqualTo((1, 0)), "Storage holds the acquisition once.")
                Assert.That(fst (durableHolds document), Is.EqualTo(set [ sessionOneInRepositoryA ]))

                let rejectRelease = failNext 1 "simulated rejected release write"
                document.BeforeCommit <- fun _ -> rejectRelease ()
                let! rejectedRelease = releaseHold actor sessionOneInRepositoryA
                expectFailure "The rejected release" rejectedRelease
                Assert.That(durableHolds document, Is.EqualTo((set [ sessionOneInRepositoryA ], noHolders)), "Storage still holds the hold.")

                let! retriedRelease = releaseHold actor sessionOneInRepositoryA
                expectAccepted "The retried release" retriedRelease
                Assert.That(durableHoldEvents document, Is.EqualTo((1, 1)))
                Assert.That(durableHolds document, Is.EqualTo((noHolders, set [ sessionOneInRepositoryA ])))
                Assert.That(document.Writes, Is.EqualTo(2))
                Assert.That(publications, Is.Empty)
            })

    /// A release that committed but lost its reply still retires the session on the same activation: a later acquisition
    /// from that session is refused, because storage says it released.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReleaseWhoseReplyWasLostStillRefusesALateAcquisition() =
        let document = storedEvents ()
        document.EnforceEtag <- true
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! acquired = acquireHold actor sessionOneInRepositoryA
                expectAccepted "The acquisition" acquired

                let loseReply = failNext 1 "simulated lost release reply"
                document.AfterCommit <- fun _ -> loseReply ()
                let! lost = releaseHold actor sessionOneInRepositoryA
                expectFailure "The release whose reply was lost" lost
                Assert.That(durableHolds document, Is.EqualTo((noHolders, set [ sessionOneInRepositoryA ])), "The release committed.")

                let! late = acquireHold actor sessionOneInRepositoryA
                expectRefused "An acquisition after the committed release" late

                let! releasedAgain = releaseHold actor sessionOneInRepositoryA
                expectAccepted "Releasing again" releasedAgain
                Assert.That(document.Writes, Is.EqualTo(2), "Neither the refusal nor the repeated release wrote.")
                Assert.That(document.RejectedWrites, Is.Zero)
                Assert.That(publications, Is.Empty)
            })

    /// While the reload after a rejected release keeps failing, no hold or release is decided or written; once a reload
    /// succeeds, the release is written from what storage holds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedReloadDecidesNoHold() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                let! acquired = acquireHold actor sessionOneInRepositoryA
                expectAccepted "The acquisition" acquired

                let rejectRelease = failNext 1 "simulated rejected release write"
                document.BeforeCommit <- fun _ -> rejectRelease ()
                // The reload right after the rejected write, and the next two calls' reloads, fail.
                document.BeforeRead <- failNext 3 "simulated ContentBlockMetadata reload failure"

                let! rejected = releaseHold actor sessionOneInRepositoryA
                expectFailure "The rejected release" rejected
                let! otherAcquisition = acquireHold actor sessionTwoInRepositoryA
                expectFailure "An acquisition while the reload fails" otherAcquisition
                let! retriedRelease = releaseHold actor sessionOneInRepositoryA
                expectFailure "A release while the reload fails" retriedRelease
                Assert.That(document.Writes, Is.EqualTo(1), "Nothing was written while the reload failed.")
                Assert.That(durableHolds document, Is.EqualTo((set [ sessionOneInRepositoryA ], noHolders)))

                let! recovered = releaseHold actor sessionOneInRepositoryA
                expectAccepted "The release after a successful reload" recovered
                Assert.That(durableHolds document, Is.EqualTo((noHolders, set [ sessionOneInRepositoryA ])))
                Assert.That(durableHoldEvents document, Is.EqualTo((1, 1)))
                Assert.That(document.Writes, Is.EqualTo(2))
                Assert.That(publications, Is.Empty)
            })

    /// A completion release must not turn a held but unmerged block into an unprotected block.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CompletionReleaseBeforeTheMergeKeepsTheHold() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                do! holdBlock actor
                let! early = releaseCompleted actor
                expectRefused "Release before any merge" early
                Assert.That(document.Writes, Is.EqualTo(1))
                Assert.That(durableHolds document, Is.EqualTo((set [ holder ], noHolders)))
                Assert.That(publications, Is.Empty)
            })

    /// The merge ID alone cannot identify the storage pool. The recorded merge must belong to this grain.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AMergeForAnotherPoolCannotAuthorizeCompletionRelease() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                do! holdBlock actor
                let foreign = { mergeOf expectedMerge olderRange with StoragePoolId = StoragePoolId "other-pool" }
                let! result = actor.MergePhysicalRanges foreign (EventMetadata.New "merge" "tester")
                Assert.That(Result.isOk result, Is.True)
                let! refused = releaseCompleted actor
                expectRefused "A merge for another pool" refused
                Assert.That(durableHolds document, Is.EqualTo((set [ holder ], noHolders)))
                Assert.That(document.Writes, Is.EqualTo(2))
            })

    /// Neither an unrelated merge nor an event of a different kind with the right ID proves completion.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CompletionReleaseRequiresTheExactPersistedMerge() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                do! holdBlock actor

                let foreign =
                    [
                        finalizeMergeId sessionOneInRepositoryB finalizeId contentBlockAddress
                        finalizeMergeId sessionTwoInRepositoryA finalizeId contentBlockAddress
                        finalizeMergeId holder "other-finalize" contentBlockAddress
                        finalizeMergeId holder finalizeId (String('d', 64))
                    ]

                for id in foreign do
                    let! result = send actor id olderRange
                    expectDecision "Foreign merge" result |> ignore
                    let! refused = releaseCompleted actor
                    expectRefused $"Release after {id}" refused

                let! current = actor.Get "read"

                let replacement =
                    ContentBlockMetadataCommand.ReplaceWholeRecord
                        { OperationId = expectedMerge; ExpectedMetadataVersion = Some current.Value.MetadataVersion; Metadata = current.Value }

                let! replaced = actor.Handle replacement (EventMetadata.New "replace" "tester")
                Assert.That(Result.isOk replaced, Is.True)
                let! wrongKind = releaseCompleted actor
                expectRefused "Whole-record replacement under the merge ID" wrongKind
                Assert.That(durableHolds document, Is.EqualTo((set [ holder ], noHolders)))
                Assert.That(document.Writes, Is.EqualTo(6))
                Assert.That(publications, Has.Count.EqualTo(5))
            })

    /// The exact merge survives reactivation and a later merge. Releasing and replaying must leave both ranges intact.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CompletionReleaseAfterRestartPreservesMetadataAndReplaysWithoutWriting() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        task {
            do!
                withActivation document publications (fun actor ->
                    task {
                        do! holdBlock actor
                        let! merged = send actor expectedMerge olderRange
                        expectDecision "Completion merge" merged |> ignore
                        let! later = send actor "other-session" laterRange
                        expectDecision "Later merge" later |> ignore
                    })

            for _ in 1..2 do
                do!
                    withActivation document publications (fun actor ->
                        task {
                            document.BeforeRead <- fun () -> failwith "Healthy release should not reload"
                            let! released = releaseCompleted actor
                            expectAccepted "Completion release" released
                            let! current = actor.Get "after release"
                            Assert.That(current, Is.EqualTo(Some publications[1]))
                            Assert.That(durableHolds document, Is.EqualTo((noHolders, set [ holder ])))
                            Assert.That(document.Writes, Is.EqualTo(4))
                            Assert.That(publications, Has.Count.EqualTo(2))
                        })
        }

    /// A rejected write can leave an uncommitted merge in the activation until a reload succeeds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARejectedMergeCannotAuthorizeCompletionReleaseDuringOrAfterReloadFailure() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                do! holdBlock actor
                let! older = send actor "existing" olderRange
                expectDecision "Earlier merge" older |> ignore
                let reject = failNext 1 "rejected merge"
                document.BeforeCommit <- fun _ -> reject ()
                document.BeforeRead <- failNext 2 "reload unavailable"
                let! failed = send actor expectedMerge laterRange
                expectFailure "Rejected merge" failed
                let! blocked = releaseCompleted actor
                expectFailure "Release while reload fails" blocked
                let! refused = releaseCompleted actor
                expectRefused "Release after reloading the rejected merge" refused
                Assert.That(durableMerges document, Is.EqualTo([ "existing" ]))
                Assert.That(durableHolds document, Is.EqualTo((set [ holder ], noHolders)))
                Assert.That(document.Writes, Is.EqualTo(2))
                Assert.That(publications, Has.Count.EqualTo(1))
            })

    /// A committed merge needs no retry or DedupeIndex publication to prove completion after a lost reply.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ALostMergeReplyStillAllowsExactlyOneCompletionRelease() =
        let document = storedEvents ()
        document.EnforceEtag <- true
        let publications = List<ContentBlockMetadata>()

        withActivation document publications (fun actor ->
            task {
                do! holdBlock actor
                let lose = failNext 1 "lost merge reply"
                document.AfterCommit <- fun _ -> lose ()
                document.BeforeRead <- failNext 1 "first reload unavailable"
                let! lost = send actor expectedMerge olderRange
                expectFailure "Lost merge reply" lost
                Assert.That(durableMerges document, Is.EqualTo([ expectedMerge ]))

                for _ in 1..2 do
                    let! released = releaseCompleted actor
                    expectAccepted "Completion release" released

                Assert.That(durableHoldEvents document, Is.EqualTo((1, 1)))
                Assert.That(document.Writes, Is.EqualTo(3))
                Assert.That(document.RejectedWrites, Is.Zero)
                Assert.That(publications, Is.Empty)
            })

    /// An excluded upload can retire without a merge and remains absent after reactivation and replay.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnExcludedBlockNeedsNoMergeForOrdinaryRelease() =
        let document = storedEvents ()
        let publications = List<ContentBlockMetadata>()

        task {
            do!
                withActivation document publications (fun actor ->
                    task {
                        do! holdBlock actor
                        let! released = releaseHold actor holder
                        expectAccepted "Ordinary release" released
                    })

            do!
                withActivation document publications (fun actor ->
                    task {
                        let! replay = releaseHold actor holder
                        expectAccepted "Ordinary replay" replay
                        let! current = actor.Get "excluded"
                        Assert.That(current.IsNone, Is.True)
                        Assert.That(durableHolds document, Is.EqualTo((noHolders, set [ holder ])))
                        Assert.That(document.Writes, Is.EqualTo(2))
                        Assert.That(publications, Is.Empty)
                    })
        }
