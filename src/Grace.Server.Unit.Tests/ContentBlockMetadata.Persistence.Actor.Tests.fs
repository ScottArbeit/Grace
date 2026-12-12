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

    let storedEvents () =
        StoredGrainDocument<List<ContentBlockMetadataEvent>>(
            (fun events -> box (events.ToArray())),
            (fun stored -> List<ContentBlockMetadataEvent>(unbox<ContentBlockMetadataEvent array> stored)),
            (fun () -> List<ContentBlockMetadataEvent>())
        )

    /// The operation IDs of the merges storage holds.
    let durableMerges (document: StoredGrainDocument<List<ContentBlockMetadataEvent>>) =
        match document.Document with
        | Some stored ->
            unbox<ContentBlockMetadataEvent array> stored
            |> Array.choose (fun metadataEvent ->
                match metadataEvent.Event with
                | ContentBlockMetadataEventType.PhysicalRangesMerged (operationId, _) -> Some operationId
                | _ -> None)
            |> Array.toList
        | None -> []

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
