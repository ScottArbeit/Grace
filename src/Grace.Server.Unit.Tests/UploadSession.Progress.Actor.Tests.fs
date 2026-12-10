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
/// what each request leaves. Main has no inactivity deadline yet; #1276 keys its deadline off the progress these steps
/// record or don't. Each test runs only the requests it needs, so one refused request fails only the tests that send it.
///
/// Current-main assumption, which a deadline implementation may change: these paths call no other grain, so any grain
/// call fails the step. A deadline reminder could make one.
type UploadSessionProgressFixture() =

    let started = Instant.FromUtc(2026, 12, 7, 9, 0)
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

    let factory =
        ActorTestHarness.grainFactory (fun grainInterface _ ->
            otherGrainCalls.Add grainInterface.Name
            failwith $"The upload session called {grainInterface.Name} on a path that calls no other grain.")

    let metadata correlationId timestamp =
        {
            Timestamp = timestamp
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    let mutable actor = Unchecked.defaultof<IUploadSessionActor>

    /// The instant the session started.
    member _.Started = started

    /// The block the upload confirms.
    member _.Block = block

    /// The grain factory the upload session and the actor context resolve other grains through.
    member _.Factory = factory

    /// Interfaces of any other grain the upload session called.
    member _.OtherGrainCalls = otherGrainCalls.ToArray()

    /// Every write committed to the stored document so far.
    member _.Writes = stored.Writes

    /// Starts one activation of the real grain over the stored document.
    member _.Activate() =
        task {
            let grain = Grace.Actors.UploadSession.UploadSessionActor(stored.Activate())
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

    /// The actor reads GetContentBlockUploadUri makes for an active session: loadSessionForScope
    /// (Storage.Server.fs:384-396) calls Get, and GetEvents only when Get returns an empty session. This substitute
    /// skips the route's DTO reconstruction, its validation (Storage.Server.fs:1322-1370) and URI signing
    /// (Storage.Server.fs:1582-1616), so it pins the session reads, not the route.
    member this.ReadSessionAsTheUploadUriRouteDoes() =
        this.Record "upload-URI route session reads" (fun grain ->
            task {
                let! session = grain.Get "upload-uri"

                if session.UploadSessionId = UploadSessionId.Empty then
                    let! _ = grain.GetEvents "upload-uri"
                    ()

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

/// #1276, "A slow upload can finish": the progress and no-progress facts its deadline will key off, as main records them
/// today. Main has no inactivity deadline; these tests pin what each request leaves so the deadline can build on it.
[<Parallelizable(ParallelScope.Self)>]
type UploadSessionProgressActorTests() =

    /// Runs `body` with a fresh fixture inside the actor context.
    let inActorContext (body: UploadSessionProgressFixture -> Task<unit>) =
        let fixture = UploadSessionProgressFixture()
        ActorTestHarness.withActorContext fixture.Factory (fun () -> body fixture :> Task)

    /// #1276 "A slow upload can finish": "Confirming new content ... moves the deadline to one hour from that
    /// progress." Main records that progress as a committed BlockUploadConfirmed event whose ConfirmedAt is the
    /// confirmation's instant; #1276's deadline keys off that instant.
    ///
    /// Current-main assumptions, which a deadline implementation may change: the confirmation commits exactly one write,
    /// its event is the last one stored (a deadline event could follow it), and it calls no other grain.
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
                        Assert.That(fixture.OtherGrainCalls, Is.Empty, "No other grain (current main)"))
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

                        Assert.That(fixture.OtherGrainCalls, Is.Empty, "No other grain (current main)"))
                )
            })
