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

    /// A DedupeIndex double that counts the publications the grain makes after each accepted command.
    let dedupeDouble (publications: int ref) =
        ActorTestHarness.dispatchProxy<IDedupeIndexActor> (fun methodInfo _ ->
            match methodInfo.Name with
            | "WriteAfterAuthoritativeMetadata" ->
                publications.Value <- publications.Value + 1
                box (Task.FromResult(Array.empty<DedupeIndex.DedupeIndexRecord>))
            | name -> failwith $"Unexpected DedupeIndex call {name}.")

    /// Runs `body` with one activation of the real grain over `document`; the activation stays active between calls.
    let withActivation (document: StoredGrainDocument<List<ContentBlockMetadataEvent>>) (publications: int ref) (body: IContentBlockMetadataActor -> Task) =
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
        let publications = ref 0

        withActivation document publications (fun actor ->
            task {
                let! older = send actor "older-upload-merge" olderRange
                expectDecision "The older merge" older |> ignore

                let rejectOnce = failNext 1 "simulated rejected ContentBlockMetadata write"
                document.BeforeCommit <- fun _ -> rejectOnce ()

                let! rejected = send actor "later-upload-merge" laterRange
                expectFailure "The rejected merge" rejected
                Assert.That(durableMerges document, Is.EqualTo([ "older-upload-merge" ]), "Storage does not hold the rejected merge.")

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
        let publications = ref 0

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
                let publicationsBeforeRetry = publications.Value

                let! retry = send actor "later-upload-merge" laterRange
                expectFailure "A retry whose reload fails" retry
                Assert.That(document.Writes, Is.EqualTo(1), "Nothing was written after the failed reload.")
                Assert.That(publications.Value, Is.EqualTo(publicationsBeforeRetry), "Nothing was published after the failed reload.")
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
    /// nothing more to the metadata document. (The grain still publishes to DedupeIndex on the replay.)
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ACommittedMergeWhoseReplyWasLostIsReplayedWithoutAnotherWrite() =
        let document = storedEvents ()
        document.EnforceEtag <- true
        let publications = ref 0

        withActivation document publications (fun actor ->
            task {
                let! older = send actor "older-upload-merge" olderRange
                expectDecision "The older merge" older |> ignore

                let loseReplyOnce = failNext 1 "simulated lost ContentBlockMetadata write reply"
                document.AfterCommit <- fun _ -> loseReplyOnce ()

                let! lost = send actor "later-upload-merge" laterRange
                expectFailure "The merge whose reply was lost" lost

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
            })
