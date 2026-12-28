namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Grace.Types.UploadSession
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Reflection
open System.Threading
open System.Threading.Tasks

/// What one request left behind. `CommittedWrites` counts only the writes committed while the request ran, and the
/// committed events and session are read from the stored document, not from the grain's memory.
type UploadSessionProgressStep =
    {
        Step: string
        /// `Ok (Some replay)` for an accepted command, `Ok None` for a read, and `Error` for a refused command.
        Outcome: Result<bool option, string>
        /// The session a read returned to its caller.
        Reply: UploadSessionDto option
        CommittedWrites: int
        CommittedEvents: UploadSessionEvent array
        CommittedSession: UploadSessionDto
    }

/// The stored events as their kind, operation and instant, so two reads compare by content.
module UploadSessionProgressEvents =
    let shape (events: UploadSessionEvent array) =
        events
        |> Array.map (fun stored ->
            let kind, operationId =
                match stored.Event with
                | UploadSessionEventType.Started start -> "Started", start.OperationId
                | UploadSessionEventType.BlockUploadIntentRegistered (operationId, _) -> "BlockUploadIntentRegistered", operationId
                | UploadSessionEventType.BlockUploadConfirmed (operationId, _) -> "BlockUploadConfirmed", operationId
                | other -> getDiscriminatedUnionCaseName other, String.Empty

            kind, operationId, stored.Metadata.Timestamp)

/// Drives one real UploadSession grain, over a stored event document, through the requests an upload makes, and records
/// what each request leaves. The default grain factory rejects unexpected calls before expiry.
type UploadSessionProgressFixture() =

    let started = Instant.FromUtc(2026, 12, 7, 9, 0)
    let mutable now = started

    let clock =
        { new IClock with
            member _.GetCurrentInstant() = now
        }

    let fileBytes = Text.Encoding.UTF8.GetBytes("a block confirmed once and replayed")

    let block =
        match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = fileBytes } ] with
        | Ok block -> block
        | Error error -> failwith $"The test content block did not encode: {error}"

    let load (document: obj) = ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)

    let stored =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            load,
            (fun () -> List<UploadSessionEvent>())
        )

    /// The events the stored document holds, as the last committed write left them.
    let committedEvents () =
        match stored.Document with
        | Some document -> (load document).ToArray()
        | None -> Array.empty

    let otherGrainCalls = ResizeArray<string>()

    let reminders = ReminderDeliveryFixture()

    let factory =
        ActorTestHarness.grainFactory (fun grainInterface key ->
            if grainInterface = typeof<IReminderActor> then
                box (reminders.Reminder(unbox<Guid> key))
            elif grainInterface = typeof<IContentBlockMetadataActor> then
                ActorTestHarness.dispatchProxy<IContentBlockMetadataActor> (fun methodInfo _ ->
                    otherGrainCalls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "AcquireUploadHold" -> box (Task.FromResult(Ok(): Result<unit, GraceError>))
                    | name -> failwith $"Unexpected block call {name}.")
                |> box
            else
                failwith $"Unexpected grain {grainInterface.Name}.")

    let metadata correlationId timestamp =
        {
            Timestamp = timestamp
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    let mutable actor = Unchecked.defaultof<IUploadSessionActor>

    /// The current activation for callers resolving the session through Orleans.
    member _.Actor = actor

    /// Controls failures independently of the current activation.
    member _.Storage = stored

    /// Reads the last committed document without calling the actor.
    member _.StoredEvents = committedEvents ()

    /// Rebuild the expected snapshot from the separately deserialized document.
    member _.StoredSession =
        committedEvents ()
        |> Array.fold (fun dto event -> UploadSessionDto.UpdateDto event dto) UploadSessionDto.Default

    /// Reads event history through the current activation.
    member _.History() = actor.GetEvents "history"

    /// Exercise the confirmation handler's private replay branch without changing server visibility or accessing blobs.
    member this.ServerReplay(session: UploadSessionDto) =
        let server =
            Assembly
                .Load("Grace.Server")
                .GetType("Grace.Server.Storage", true)

        let flags = BindingFlags.NonPublic ||| BindingFlags.Public

        let contextType = server.GetNestedType("UploadSessionRequestContext", flags)

        let context =
            Microsoft.FSharp.Reflection.FSharpValue.MakeRecord(
                contextType,
                [|
                    box actor
                    box (metadata "retry" started)
                    box session.RepositoryId
                    box session
                |],
                flags
            )

        let replay = server.GetMethod("tryReplayUploadSessionCommand", flags ||| BindingFlags.Static)

        replay.Invoke(
            null,
            [|
                context
                box (this.Confirm "confirm")
                box "confirm"
                box "retry"
            |]
        )
        :?> Task<GraceResult<UploadSessionDecision> option>

    /// A separate command must never persist a rejected confirmation along with its own event.
    member this.AnotherIntent() =
        this.Handle
            "another intent"
            (UploadSessionCommand.RegisterBlockUploadIntent
                {
                    OperationId = "another"
                    ContentBlockAddress = block.Address
                    LogicalOffset = 0L
                    LogicalLength = int64 fileBytes.Length
                    ExpectedPayloadLength = block.Payload.LongLength
                })
            started

    /// The instant the session started.
    member _.Started = started

    /// Advance the silo clock independently of the timestamp on a queued request.
    member _.AdvanceTo instant = now <- instant

    /// The block the upload confirms.
    member _.Block = block

    /// The grain factory the upload session and the actor context resolve other grains through.
    member _.Factory = factory

    /// Real Reminder documents accessed by this session.
    member _.Reminders = reminders

    /// Deliver a captured Reminder to the current activation.
    member _.Deliver reminder =
        (actor :> IGraceReminderWithGuidKey)
            .ReceiveReminderAsync reminder

    /// Calls made to the block actor.
    member _.OtherGrainCalls = otherGrainCalls.ToArray()

    /// Every write committed to the stored document so far.
    member _.Writes = stored.Writes

    /// Starts one activation of the real grain over the stored document.
    member _.Activate() =
        task {
            let grain = Grace.Actors.UploadSession.UploadSessionActor(stored.Activate(), clock)
            ActorTestHarness.attachGrain grain (GrainId.Create("uploadsession", "upload-session-progress")) factory ignore
            do! grain.OnActivateAsync(CancellationToken.None)
            actor <- grain :> IUploadSessionActor
        }

    /// Runs `request` against the grain, counts only the writes committed while it ran, then reads what the stored
    /// document holds. The recorder itself makes no grain call.
    member private _.Record name (request: IUploadSessionActor -> Task<Result<bool option, string> * UploadSessionDto option>) =
        task {
            let writesBefore = stored.Writes
            let! outcome, reply = request actor
            let writes = stored.Writes - writesBefore
            let events = committedEvents ()

            return
                {
                    Step = name
                    Outcome = outcome
                    Reply = reply
                    CommittedWrites = writes
                    CommittedEvents = events
                    CommittedSession =
                        events
                        |> Array.fold (fun dto event -> UploadSessionDto.UpdateDto event dto) UploadSessionDto.Default
                }
        }

    /// Sends one command through the real Handle and records whether it was accepted.
    member this.Handle name command (timestamp: Instant) =
        now <- max now timestamp

        this.Record name (fun grain ->
            task {
                match! grain.Handle command (metadata name timestamp) with
                | Ok result -> return Ok(Some result.ReturnValue.WasIdempotentReplay), None
                | Error error -> return Error error.Error, None
            })

    /// Sends a command the test needs only as setup, and fails the test if the session refuses it.
    member private this.Require name command timestamp =
        task {
            let! step = this.Handle name command timestamp

            match step.Outcome with
            | Ok _ -> return step
            | Error error -> return failwith $"Setup request {name} was refused: {error}"
        }

    /// The session the grain returns now, read outside any measured request.
    member _.LiveSession() = actor.Get "progress-live-read"

    /// A status poll's actor reads, Get then GetEvents; this doesn't run an HTTP status route.
    member this.Poll() =
        this.Record "status poll" (fun grain ->
            task {
                let! session = grain.Get "status poll"
                let! _ = grain.GetEvents "status poll"
                return Ok None, Some session
            })

    /// Invoke the server scope lookup used before issuing an upload URI, without signing or fetching blobs.
    member this.ReadSessionAsTheUploadUriRouteDoes() =
        this.Record "upload-URI route session reads" (fun grain ->
            task {
                let server =
                    Assembly
                        .Load("Grace.Server")
                        .GetType("Grace.Server.Storage", true)

                let lookup = server.GetMethod("loadSessionForScope", BindingFlags.NonPublic ||| BindingFlags.Static)
                let! session = lookup.Invoke(null, [| box grain; box "upload-uri" |]) :?> Task<UploadSessionDto>
                return Ok None, Some session
            })

    /// The block's confirmation under one operation ID.
    member _.Confirm operationId =
        UploadSessionCommand.ConfirmBlockUploaded
            {
                OperationId = operationId
                ContentBlockAddress = block.Address
                Payload = block.Payload
                StoragePlacement =
                    {
                        StorageAccountName = "cas-account"
                        StorageContainerName = StorageContainerName "cas-container"
                        ObjectKey = StorageKeys.contentBlockObjectKey block.Address
                        ETag = Some "etag-confirmed"
                    }
            }

    /// Starts the session and registers the block's upload intent.
    member this.StartAndRegister() =
        task {
            do! this.Activate()

            let! _ =
                this.Require
                    "start"
                    (UploadSessionCommand.Start
                        {
                            UploadSessionId = Guid.Parse("5f0f3a57-3c55-4f7b-9d4b-2f8b9e0c1276")
                            OwnerId = Guid.Parse("4f512f0d-d6b0-488a-934c-db16840d2a8d")
                            OrganizationId = Guid.Parse("2b4ffda8-1129-47df-9c0c-76371153a807")
                            RepositoryId = Guid.Parse("75ce5e36-25f6-4da0-afdd-ad4ad56540d5")
                            StoragePoolId = StoragePoolId "pool-session-progress"
                            AuthorizedScope = "/src"
                            FileContentHash = FileContentHash(ContentAddress.computeBlake3Hex fileBytes)
                            ExpectedSize = int64 fileBytes.Length
                            ChunkingSuiteId = RabinChunking.SuiteName
                            BranchId = None
                            SamplingPolicySnapshot = "sparse-key-v1"
                            OperationId = "start"
                            LibraryPreparation = None
                        })
                    started

            let! _ =
                this.Require
                    "register intent"
                    (UploadSessionCommand.RegisterBlockUploadIntent
                        {
                            OperationId = "intent"
                            ContentBlockAddress = block.Address
                            LogicalOffset = 0L
                            LogicalLength = int64 fileBytes.Length
                            ExpectedPayloadLength = block.Payload.LongLength
                        })
                    started

            ()
        }

    /// The block's first confirmation, ten minutes after the start.
    member this.ConfirmNewBlock() = this.Handle "confirm new block" (this.Confirm "confirm") (started.Plus(Duration.FromMinutes 10L))

    /// The block's first confirmation as setup for a later request.
    member this.RequireNewBlockConfirmed() = this.Require "confirm new block" (this.Confirm "confirm") (started.Plus(Duration.FromMinutes 10L))

    /// The same confirmation sent again ten minutes later.
    member this.ReplayConfirmation() = this.Handle "replay confirmation" (this.Confirm "confirm") (started.Plus(Duration.FromMinutes 20L))

/// #1276, "A slow upload can finish": the progress and no-progress facts its deadline will key off, as the grain records them,
/// including the first request or scope lookup after the hour passes.
[<Parallelizable(ParallelScope.Self)>]
type UploadSessionProgressActorTests() =

    /// Runs `body` with a fresh fixture inside the actor context.
    let inActorContext (body: UploadSessionProgressFixture -> Task<unit>) =
        let fixture = UploadSessionProgressFixture()
        ActorTestHarness.withActorContext fixture.Factory (fun () -> body fixture :> Task)


    /// Require the injected storage error, so an unrelated failure cannot satisfy an outage check.
    let expectFailure (message: string) (request: unit -> Task) =
        task {
            try
                do! request ()
                Assert.Fail $"Expected {message}"
            with
            | :? System.IO.IOException as ex -> Assert.That(ex.Message, Is.EqualTo message)
        }

    /// Count confirmations in the independently deserialized document, including any duplicate.
    let confirmations (fixture: UploadSessionProgressFixture) =
        fixture.StoredEvents
        |> Array.choose (fun event ->
            match event.Event with
            | UploadSessionEventType.BlockUploadConfirmed (id, block) -> Some(id, block)
            | _ -> None)

    /// Compare the live snapshot and history with storage before another write can conceal a discrepancy.
    let checkSession (fixture: UploadSessionProgressFixture) (expected: int) =
        task {
            let! session = fixture.LiveSession()
            let! history = fixture.History()
            let saved = confirmations fixture
            Assert.That(saved.Length, Is.EqualTo expected)
            Assert.That(session, Is.EqualTo fixture.StoredSession)
            Assert.That(session.ConfirmedBlockUploads, Is.EqualTo(Array.map snd saved))

            for id, block in saved do
                Assert.That(id, Is.EqualTo "confirm")
                Assert.That(block.ContentBlockAddress, Is.EqualTo fixture.Block.Address)

            Assert.That(ActorTestHarness.toCosmosGrainDocument (List<UploadSessionEvent>(history)), Is.EqualTo fixture.Storage.Document.Value)

        }

    /// Fail on either side of the commit, then leave storage available for retry.
    let interrupt (fixture: UploadSessionProgressFixture) committed =
        task {
            let store = fixture.Storage
            let fail _ = raise (System.IO.IOException "confirmation write")
            if committed then store.AfterCommit <- fail else store.BeforeCommit <- fail
            do! expectFailure "confirmation write" (fun () -> fixture.ConfirmNewBlock())
            store.BeforeCommit <- ignore
            store.AfterCommit <- ignore
            Assert.That((confirmations fixture).Length, Is.EqualTo(if committed then 1 else 0))
        }

    /// Run expiry against the real session and block actors with a separate Reminder double.
    let withExpiry (body: UploadSessionProgressFixture -> DedupeIndexCluster -> Task<unit>) =
        let cluster = DedupeIndexCluster(StoragePoolId "pool-session-progress")
        cluster.Run(fun () -> body (UploadSessionProgressFixture()) cluster :> Task)

    /// Retry only from a due wakeup, with no command or read to the session after the interruption.
    [<TestCase("expiry"); TestCase("release"); TestCase("abandon"); TestCase("abandon lost reply")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DueReminderRetiresHold(failure: string) =
        withExpiry (fun fixture cluster ->
            task {
                do! fixture.StartAndRegister()
                let! _ = fixture.RequireNewBlockConfirmed()
                let session = fixture.StoredSession
                let address = fixture.Block.Address
                let sibling = Guid.NewGuid()
                let! held = (cluster.MetadataGrain address).AcquireUploadHold session.RepositoryId sibling (EventMetadata.New "shared" "tester")
                Assert.That(Result.isOk held, Is.True)
                let block = cluster.BlockDocument address
                let deadline = fixture.Started.Plus(Duration.FromMinutes 70L)
                let first = deadline.Plus(Duration.FromSeconds 1L)
                let fail () = raise (System.IO.IOException failure)
                let abandonAt = fixture.Started.Plus(Duration.FromMinutes 30L)

                let abandoning =
                    failure = "abandon"
                    || failure = "abandon lost reply"

                if abandoning then
                    if failure = "abandon" then
                        fixture.Storage.BeforeCommit <- fun _ -> fail ()
                    else
                        fixture.Storage.AfterCommit <- fun _ -> fail ()

                    do! expectFailure failure (fun () -> fixture.Handle "abandon" (UploadSessionCommand.Abandon "stop") abandonAt)

                    let expected =
                        if failure = "abandon" then
                            session.LifecycleState
                        else
                            UploadSessionLifecycleState.Abandoned

                    Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo expected)
                else
                    fixture.AdvanceTo first

                    if failure = "expiry" then
                        fixture.Storage.BeforeCommit <- fun _ -> fail ()
                    else
                        block.BeforeCommit <- fun _ -> fail ()

                    do! expectFailure failure (fun () -> fixture.Deliver cluster.PendingReminder)

                fixture.Storage.BeforeCommit <- ignore
                fixture.Storage.AfterCommit <- ignore
                block.BeforeCommit <- ignore
                cluster.RestartBlocks()
                do! fixture.Activate()
                let retry = if abandoning then deadline else first.Plus(Duration.FromMinutes 1L)
                fixture.AdvanceTo retry
                Assert.That(cluster.PendingReminder.ReminderTime, Is.EqualTo(fixture.Started.Plus(Duration.FromMinutes 60L)))
                let! delivered = fixture.Deliver cluster.PendingReminder
                Assert.That(Result.isOk delivered, Is.True)
                let events = ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> block.Document.Value)

                let saved =
                    events
                    |> Seq.fold (fun dto event -> ContentBlockMetadataDto.UpdateDto event dto) ContentBlockMetadataDto.Empty

                Assert.That(saved.UploadHolds, Is.EqualTo(Set.singleton (session.RepositoryId, sibling)))
                Assert.That(saved.RetiredUploadHolds.Contains(session.RepositoryId, session.UploadSessionId), Is.True)

                let closedAt =
                    match failure with
                    | "abandon lost reply" -> abandonAt
                    | "release" -> first
                    | _ -> retry

                let due = closedAt.Plus(Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration)
                Assert.That(fixture.StoredSession.CleanupReminderScheduledAt, Is.EqualTo(Some due))
                Assert.That(cluster.PendingReminder.ReminderTime, Is.EqualTo due)
            })

    /// A queued confirmation arrives at +30s with a pre-deadline request stamp. Retry at +200s after restart.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExpiryRefusalSurvivesRestart(interruptRelease: bool) =
        withExpiry (fun fixture cluster ->
            task {
                do! fixture.StartAndRegister()
                let! invalid = fixture.Handle "invalid operation" (fixture.Confirm String.Empty) fixture.Started
                Assert.That(Result.isError invalid.Outcome, Is.True)
                let! _ = fixture.RequireNewBlockConfirmed()
                let original = fixture.StoredSession
                let address = fixture.Block.Address
                let block = cluster.MetadataGrain address
                let sibling = Guid.NewGuid()
                let acquire sessionId = block.AcquireUploadHold original.RepositoryId sessionId (EventMetadata.New "hold" "tester")
                let! held = acquire original.UploadSessionId
                let! other = acquire sibling
                Assert.That(Result.isOk held && Result.isOk other, Is.True)
                let document = cluster.BlockDocument address
                let deadline = fixture.Started.Plus(Duration.FromMinutes 70L)
                let refusedAt = deadline.Plus(Duration.FromSeconds 30L)
                let retryAt = deadline.Plus(Duration.FromSeconds 200L)
                fixture.AdvanceTo refusedAt
                let before = fixture.Writes
                let expire () = fixture.Handle "confirm after deadline" (fixture.Confirm "new") fixture.Started

                if interruptRelease then
                    document.BeforeCommit <- fun _ -> raise (System.IO.IOException "release")
                    do! expectFailure "release" (fun () -> expire ())
                    document.BeforeCommit <- ignore
                    Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.Expired)
                    Assert.That(fixture.StoredSession.CleanupReminderScheduledAt.IsNone, Is.True)
                else
                    let! result = expire ()
                    Assert.That(Result.isError result.Outcome, Is.True)

                let saved = fixture.StoredSession
                Assert.That(saved.CompletedAt, Is.EqualTo(Some refusedAt))
                Assert.That(saved.ConfirmedBlockUploads, Is.EqualTo original.ConfirmedBlockUploads)
                Assert.That(saved.BlockUploadIntents, Is.EqualTo original.BlockUploadIntents)
                cluster.RestartBlocks()
                do! fixture.Activate()
                Assert.That(Grace.Actors.UploadSession.inactivityDeadline fixture.StoredEvents, Is.EqualTo(Some deadline))
                let! mutation = fixture.Handle "new confirmation" (fixture.Confirm "new") retryAt
                Assert.That(Result.isError mutation.Outcome, Is.True)
                Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)

                Assert.That(
                    fixture.StoredSession.CleanupReminderScheduledAt,
                    Is.EqualTo(Some(refusedAt.Plus(Grace.Actors.Constants.DefaultPhysicalDeletionReminderDuration)))
                )

                let! cleanup = fixture.Handle "early cleanup" (UploadSessionCommand.DeletePhysicalState "delete") retryAt
                Assert.That(Result.isError cleanup.Outcome, Is.True)
                Assert.That(fixture.Writes - before, Is.EqualTo 2)
                let! late = (cluster.MetadataGrain address).AcquireUploadHold original.RepositoryId original.UploadSessionId (EventMetadata.New "late" "tester")
                Assert.That(Result.isError late, Is.True)
                let events = ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> document.Document.Value)

                let dto =
                    events
                    |> Seq.fold (fun dto e -> ContentBlockMetadataDto.UpdateDto e dto) ContentBlockMetadataDto.Empty

                Assert.That(dto.UploadHolds, Is.EqualTo(Set.singleton (original.RepositoryId, sibling)))
                Assert.That(document.Writes, Is.EqualTo 3)
            })

    /// Repeated confirmation and reactivation cannot move the deadline. Status and URI reads must not
    /// present a session as active after the hour, even when there was no delivery during an outage.
    [<TestCase(0L); TestCase(86400L)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExpiryOnFirstReadAfterOutage(seconds: int64) =
        withExpiry (fun fixture _ ->
            task {
                do! fixture.StartAndRegister()
                let! _ = fixture.RequireNewBlockConfirmed()
                let deadline = fixture.Started.Plus(Duration.FromMinutes 70L)
                let! _ = fixture.Handle "same block" (fixture.Confirm "again") (deadline.Minus(Duration.FromMinutes 1L))
                let before = fixture.Writes
                do! fixture.Activate()
                fixture.AdvanceTo(deadline.Minus(Duration.FromTicks 1L))
                let! openSession = fixture.LiveSession()
                Assert.That(openSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.UploadingBlocks)
                Assert.That(fixture.Writes, Is.EqualTo before)
                fixture.AdvanceTo(deadline.Plus(Duration.FromSeconds seconds))
                do! fixture.Activate()
                let! read = fixture.ReadSessionAsTheUploadUriRouteDoes()
                Assert.That(read.Reply.Value.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                Assert.That(Grace.Actors.UploadSession.inactivityDeadline fixture.StoredEvents, Is.EqualTo(Some deadline))
                do! fixture.Activate()
                let! retry = fixture.AnotherIntent()
                Assert.That(Result.isError retry.Outcome, Is.True)
                Assert.That(fixture.Writes - before, Is.EqualTo 2)
            })

    /// #1276 "A slow upload can finish": a new reuse range is progress when the silo admits the claim, even if the
    /// request was stamped earlier. Replaying the claim writes nothing, and the session stays open until exactly one hour
    /// after the first claim. No block is confirmed, so only the claim can move the deadline. With `reactivate`, the grain
    /// reloads before the replay and again before expiry, so the stored events set the deadline. Without it, one
    /// activation serves every request, so a replay that moved only the deadline held in memory would fail here.
    [<TestCase(true); TestCase(false)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReplayedReuseClaimKeepsItsDeadline(reactivate: bool) =
        withExpiry (fun fixture _ ->
            task {
                do! fixture.StartAndRegister()
                let at minutes = fixture.Started.Plus(Duration.FromMinutes(int64 minutes))
                let range = { OrdinalStart = 0; OrdinalCount = 1; ActiveManifestCount = 1; PhysicalOffset = 0L; PhysicalLength = 1L }

                let evidence: ContentBlockMetadata =
                    {
                        Class = nameof ContentBlockMetadata
                        StoragePoolId = fixture.StoredSession.StoragePoolId
                        ContentBlockAddress = fixture.Block.Address
                        BlockFormatVersion = 1s
                        StoragePlacement = ContentBlockStoragePlacement.Empty
                        Ranges = [| range |]
                        TotalPhysicalBytes = 1L
                        ActivePhysicalBytes = 1L
                        MetadataVersion = 1L
                        UpdatedAt = fixture.Started
                    }

                let hint: ContentBlockReuseRangeHint =
                    {
                        StoragePoolId = evidence.StoragePoolId
                        ContentBlockAddress = evidence.ContentBlockAddress
                        OrdinalStart = range.OrdinalStart
                        OrdinalCount = range.OrdinalCount
                        MetadataVersion = evidence.MetadataVersion
                    }

                let discovery =
                    UploadSessionCommand.IssueDedupeDiscovery { OperationId = "discovery"; ExpiresAt = at 65; MinimumReuseRunLength = 1; Hints = [| hint |] }

                let claim =
                    UploadSessionCommand.ClaimReuseRanges
                        {
                            OperationId = "claim"
                            DiscoveryOperationId = "discovery"
                            Ranges =
                                [|
                                    { Hint = hint; Metadata = evidence }
                                |]
                        }

                let! issued = fixture.Handle "discovery" discovery (at 50)
                Assert.That(issued.Outcome, Is.EqualTo(Ok(Some false): Result<bool option, string>))

                // The claim waited five minutes between its request stamp and its admission.
                fixture.AdvanceTo(at 55)
                let! claimed = fixture.Handle "claim" claim (at 50)
                Assert.That(claimed.Outcome, Is.EqualTo(Ok(Some false): Result<bool option, string>))
                let deadline = at 115
                let saved = fixture.Storage.Document.Value
                Assert.That(Grace.Actors.UploadSession.inactivityDeadline fixture.StoredEvents, Is.EqualTo(Some deadline))

                if reactivate then do! fixture.Activate()
                let! replay = fixture.Handle "claim replay" claim (at 62)
                Assert.That(replay.Outcome, Is.EqualTo(Ok(Some true): Result<bool option, string>))
                Assert.That(replay.CommittedWrites, Is.Zero)
                Assert.That(fixture.Storage.Document.Value, Is.EqualTo saved)

                if reactivate then do! fixture.Activate()
                fixture.AdvanceTo(deadline.Minus(Duration.FromTicks 1L))
                let! openSession = fixture.LiveSession()
                Assert.That(openSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.ClaimingRanges)
                Assert.That(fixture.Storage.Document.Value, Is.EqualTo saved)

                fixture.AdvanceTo deadline
                let! closed = fixture.LiveSession()
                Assert.That(closed.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                Assert.That(closed.CompletedAt, Is.EqualTo(Some deadline))
            })

    /// Neither a failed write nor an unreadable outcome can answer expired. Only a committed refusal survives.
    [<TestCase(false, false); TestCase(true, false); TestCase(false, true); TestCase(true, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExpiryRefusalWriteFailure(committed: bool, restart: bool) =
        withExpiry (fun fixture cluster ->
            task {
                let store = fixture.Storage
                store.EnforceEtag <- true
                do! fixture.StartAndRegister()
                let deadline = fixture.Started.Plus(Duration.FromMinutes 60L)
                let refusedAt = deadline.Plus(Duration.FromSeconds 30L)
                let retryAt = deadline.Plus(Duration.FromSeconds 200L)
                let before = store.Writes
                let fail _ = raise (System.IO.IOException "expiry write")
                if committed then store.AfterCommit <- fail else store.BeforeCommit <- fail
                do! expectFailure "expiry write" (fun () -> fixture.Handle "confirm" (fixture.Confirm "confirm") refusedAt)
                Assert.That(store.Writes - before, Is.EqualTo(if committed then 1 else 0))
                store.BeforeCommit <- ignore
                store.AfterCommit <- ignore
                let retry () = fixture.Handle "confirm" (fixture.Confirm "confirm") retryAt

                if restart then
                    do! fixture.Activate()
                else
                    store.BeforeRead <- fun () -> raise (System.IO.IOException "expiry reload")
                    do! expectFailure "expiry reload" (fun () -> retry ())
                    store.BeforeRead <- ignore

                let! confirmation = retry ()
                Assert.That(Result.isError confirmation.Outcome, Is.True)
                Assert.That(fixture.StoredSession.CompletedAt, Is.EqualTo(Some(if committed then refusedAt else retryAt)))
                Assert.That(fixture.Writes - before, Is.EqualTo 2)

                Assert.That(
                    (cluster.BlockDocument fixture.Block.Address)
                        .Writes,
                    Is.EqualTo 1
                )
            })

    /// Issue #1325. The first successful response must already have exactly one durable confirmation.
    [<TestCase(false, false); TestCase(true, false); TestCase(false, true); TestCase(true, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConfirmationRetry(committed: bool, restart: bool) =
        inActorContext (fun fixture ->
            task {
                let store = fixture.Storage
                store.EnforceEtag <- true
                do! fixture.StartAndRegister()
                let mutable reads = 0
                store.BeforeRead <- fun () -> reads <- reads + 1
                let before = store.Writes
                do! interrupt fixture committed
                if restart then do! fixture.Activate()
                let mutable attempts = 0
                store.BeforeCommit <- fun _ -> attempts <- attempts + 1
                let! retry = fixture.ReplayConfirmation()
                Assert.That((confirmations fixture |> Array.map fst), Is.EqualTo [| "confirm" |], (sprintf "First retry returned %A" retry.Outcome))
                Assert.That(attempts, Is.EqualTo(if committed then 0 else 1))
                let minutes = if committed then 10L else 20L

                Assert.That(
                    (confirmations fixture |> Array.exactlyOne |> snd)
                        .ConfirmedAt,
                    Is.EqualTo(fixture.Started.Plus(Duration.FromMinutes minutes))
                )

                Assert.That(retry.Outcome, Is.EqualTo(Ok(Some committed): Result<bool option, string>))
                Assert.That(store.Writes - before, Is.EqualTo 1)
                do! checkSession fixture 1
                Assert.That(reads, Is.EqualTo(if restart then 0 else 1))
                do! fixture.Activate()
                let! replay = fixture.ReplayConfirmation()
                Assert.That(replay.Outcome, Is.EqualTo(Ok(Some true): Result<bool option, string>))
                Assert.That(store.Writes - before, Is.EqualTo 1)
                do! checkSession fixture 1
            })

    /// Issue #1325. Neither replay nor a later write can use an uncertain list while reloads fail.
    [<TestCase(false, false); TestCase(true, false); TestCase(false, true); TestCase(true, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConfirmationReloadFailure(committed: bool, restart: bool) =
        inActorContext (fun fixture ->
            task {
                let store = fixture.Storage
                store.EnforceEtag <- true
                do! fixture.StartAndRegister()
                let! session = fixture.LiveSession()
                do! interrupt fixture committed
                let before = store.Writes
                let mutable attempts = 0
                let mutable failedReads = 0
                store.BeforeCommit <- fun _ -> attempts <- attempts + 1

                store.BeforeRead <-
                    fun () ->
                        failedReads <- failedReads + 1
                        raise (System.IO.IOException "reload")

                do! expectFailure "reload" (fun () -> fixture.ServerReplay session)
                do! expectFailure "reload" (fun () -> fixture.LiveSession())
                do! expectFailure "reload" (fun () -> fixture.ReplayConfirmation())
                do! expectFailure "reload" (fun () -> fixture.AnotherIntent())
                Assert.That(failedReads, Is.EqualTo 4)
                Assert.That(attempts, Is.Zero)
                Assert.That(store.RejectedWrites, Is.Zero)
                if restart then do! fixture.Activate()
                Assert.That(store.Writes, Is.EqualTo before)
                let mutable reads = 0
                store.BeforeRead <- fun () -> reads <- reads + 1
                let! result = fixture.ServerReplay session

                match result with
                | Some (Ok reply) when committed ->
                    Assert.That(reply.ReturnValue.WasIdempotentReplay, Is.True)
                    Assert.That(reply.ReturnValue.Session, Is.EqualTo fixture.StoredSession)

                    Assert.That(
                        reply.ReturnValue.Session.ConfirmedBlockUploads[0]
                            .ConfirmedAt,
                        Is.EqualTo(fixture.Started.Plus(Duration.FromMinutes 10L))
                    )
                | None when not committed -> ()
                | _ -> Assert.Fail $"Unexpected confirmation replay: {result}"

                Assert.That(store.Writes, Is.EqualTo before)
                Assert.That(attempts, Is.Zero)
                do! checkSession fixture (if committed then 1 else 0)
                let! next = fixture.AnotherIntent()
                Assert.That(attempts, Is.EqualTo 1)
                Assert.That(store.RejectedWrites, Is.Zero)
                Assert.That(next.Outcome, Is.EqualTo(Ok(Some false): Result<bool option, string>))
                Assert.That(store.Writes - before, Is.EqualTo 1)
                do! checkSession fixture (if committed then 1 else 0)
                Assert.That(reads, Is.EqualTo(if restart then 0 else 1))
            })

    /// A healthy confirmation and server replay need only the initial write.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.HealthyConfirmationCost() =
        inActorContext (fun fixture ->
            task {
                do! fixture.StartAndRegister()
                let store = fixture.Storage
                let mutable reads = 0
                store.BeforeRead <- fun () -> reads <- reads + 1
                let before = store.Writes
                let mutable attempts = 0
                store.BeforeCommit <- fun _ -> attempts <- attempts + 1
                let! first = fixture.RequireNewBlockConfirmed()
                Assert.That(attempts, Is.EqualTo 1)
                let! replay = fixture.ServerReplay first.CommittedSession

                Assert.That(
                    replay
                    |> Option.exists (Result.exists (fun reply -> reply.ReturnValue.WasIdempotentReplay)),
                    Is.True
                )

                do! checkSession fixture 1
                Assert.That(attempts, Is.EqualTo 1)
                Assert.That(reads, Is.Zero)
                Assert.That(store.Writes - before, Is.EqualTo 1)
            })

    /// #1276 "A slow upload can finish": "Confirming new content ... moves the deadline to one hour from that
    /// progress." Main records that progress as a committed BlockUploadConfirmed event whose ConfirmedAt is the
    /// confirmation's instant; #1276's deadline keys off that instant.
    ///
    /// Current-main assumptions, which a deadline implementation may change: the confirmation commits exactly one write,
    /// its event is the last one stored (a deadline event could follow it), and only the block hold is acquired.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConfirmingNewContentRecordsProgressAtItsInstant() =
        inActorContext (fun fixture ->
            task {
                do! fixture.StartAndRegister()
                let! step = fixture.ConfirmNewBlock()
                let confirmedAt = fixture.Started.Plus(Duration.FromMinutes 10L)

                Assert.That(
                    sprintf "%A" step.Outcome,
                    Is.EqualTo(sprintf "%A" (Ok(Some false): Result<bool option, string>)),
                    "A first confirmation is fresh work"
                )

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(step.CommittedWrites, Is.EqualTo 1, "One committed write (current main)")

                        Assert.That(
                            (match Array.tryLast step.CommittedEvents with
                             | Some { Event = UploadSessionEventType.BlockUploadConfirmed (operationId, confirmed) } ->
                                 operationId = "confirm"
                                 && confirmed.ContentBlockAddress = fixture.Block.Address
                             | _ -> false),
                            Is.True,
                            "The stored document ends with the block's BlockUploadConfirmed (current main)"
                        )

                        Assert.That(
                            step.CommittedSession.ConfirmedBlockUploads
                            |> Array.map (fun confirmed -> confirmed.ContentBlockAddress, confirmed.ConfirmedAt),
                            Is.EqualTo [| fixture.Block.Address, confirmedAt |],
                            "The committed progress instant"
                        )

                        Assert.That(step.CommittedSession.LastOperationId, Is.EqualTo(Some "confirm"), "LastOperationId")
                        Assert.That(fixture.OtherGrainCalls, Is.EqualTo [| "AcquireUploadHold" |], "Only the confirmation acquires a hold"))
                )
            })

    /// #1276 "A slow upload can finish": "replaying a confirmation do[es] not move it." Main answers a replay of the same
    /// confirmation as an idempotent replay (UploadSession.Actor.fs:1352-1357) that commits nothing, so both the stored
    /// session and the live session a later Get returns keep the first progress instant and operation, even though the
    /// replay arrived ten minutes later.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReplayingAConfirmationRecordsNoNewProgress() =
        inActorContext (fun fixture ->
            task {
                do! fixture.StartAndRegister()
                let! confirmed = fixture.RequireNewBlockConfirmed()
                let! replay = fixture.ReplayConfirmation()

                Assert.That(
                    sprintf "%A" replay.Outcome,
                    Is.EqualTo(sprintf "%A" (Ok(Some true): Result<bool option, string>)),
                    "The replay is answered as a replay"
                )

                let! live = fixture.LiveSession()

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(replay.CommittedWrites, Is.Zero, "The replay commits nothing")

                        Assert.That(
                            UploadSessionProgressEvents.shape replay.CommittedEvents,
                            Is.EqualTo(UploadSessionProgressEvents.shape confirmed.CommittedEvents),
                            "The stored events are unchanged"
                        )

                        Assert.That(
                            replay.CommittedSession,
                            Is.EqualTo confirmed.CommittedSession,
                            "The stored session, its progress instant included, is unchanged"
                        )

                        Assert.That(
                            live.ConfirmedBlockUploads
                            |> Array.map (fun confirmed -> confirmed.ContentBlockAddress, confirmed.ConfirmedAt),
                            Is.EqualTo [| fixture.Block.Address, fixture.Started.Plus(Duration.FromMinutes 10L) |],
                            "The live session keeps the first confirmation's instant"
                        )

                        Assert.That(live, Is.EqualTo replay.CommittedSession, "The live session matches the stored session"))
                )
            })

    /// #1276 "A slow upload can finish": "Polling, requesting an upload URI ... do not move it." Main serves a status
    /// poll's actor reads, and the actor reads the upload-URI route makes for an active session, without a command: neither commits
    /// a write or changes the stored session, and each returns the session as stored. This doesn't run the URI route
    /// itself; see ReadSessionAsTheUploadUriRouteDoes.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AStatusPollAndTheUploadUriRoutesSessionReadsLeaveTheSessionUnchanged() =
        inActorContext (fun fixture ->
            task {
                do! fixture.StartAndRegister()
                let! confirmed = fixture.RequireNewBlockConfirmed()
                let! poll = fixture.Poll()
                let! uri = fixture.ReadSessionAsTheUploadUriRouteDoes()

                Assert.Multiple(
                    Action (fun () ->
                        for step in [ poll; uri ] do
                            Assert.That(step.CommittedWrites, Is.Zero, $"{step.Step} commits nothing")

                            Assert.That(
                                UploadSessionProgressEvents.shape step.CommittedEvents,
                                Is.EqualTo(UploadSessionProgressEvents.shape confirmed.CommittedEvents),
                                $"{step.Step} leaves the stored events"
                            )

                            Assert.That(step.CommittedSession, Is.EqualTo confirmed.CommittedSession, $"{step.Step} leaves the stored session")
                            Assert.That(step.Reply, Is.EqualTo(Some confirmed.CommittedSession), $"{step.Step} returns the stored session")

                        Assert.That(fixture.OtherGrainCalls, Is.EqualTo [| "AcquireUploadHold" |], "Only the confirmation acquires a hold"))
                )
            })
