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

/// What one step of an upload left behind: the writes it committed, the stored events, and the session it returns.
type UploadSessionProgressStep =
    {
        Step: string
        WasIdempotentReplay: bool option
        CommittedWrites: int
        StoredEvents: UploadSessionEvent array
        Session: UploadSessionDto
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
/// record or don't. The grain may call no other grain on these paths, so any grain call fails the step.
type UploadSessionProgressFixture() =

    let started = Instant.FromUtc(2026, 12, 7, 9, 0)
    let fileBytes = Text.Encoding.UTF8.GetBytes("a block confirmed once and replayed")

    let block =
        match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = fileBytes } ] with
        | Ok block -> block
        | Error error -> failwith $"The test content block did not encode: {error}"

    let stored =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)),
            (fun () -> List<UploadSessionEvent>())
        )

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

    let steps = ResizeArray<UploadSessionProgressStep>()
    let mutable actor = Unchecked.defaultof<IUploadSessionActor>

    /// The instant the session started.
    member _.Started = started

    /// The block the upload confirms.
    member _.Block = block

    /// Every step recorded so far, in order.
    member _.Steps = steps.ToArray()

    /// The recorded step with this name.
    member _.StepNamed name = steps |> Seq.find (fun step -> step.Step = name)

    /// The grain factory the upload session and the actor context resolve other grains through.
    member _.Factory = factory

    /// Interfaces of any other grain the upload session called.
    member _.OtherGrainCalls = otherGrainCalls.ToArray()

    /// Starts one activation of the real grain over the stored document.
    member _.Activate() =
        task {
            let grain = Grace.Actors.UploadSession.UploadSessionActor(stored.Activate())
            ActorTestHarness.attachGrain grain (GrainId.Create("uploadsession", "upload-session-progress")) factory ignore
            do! grain.OnActivateAsync(CancellationToken.None)
            actor <- grain :> IUploadSessionActor
        }

    /// Runs `request` against the grain and records the writes it committed and the state it left.
    member private _.Record name (request: IUploadSessionActor -> Task<bool option>) =
        task {
            let writesBefore = stored.Writes
            let! wasReplay = request actor
            let! events = actor.GetEvents "progress-observe"
            let! session = actor.Get "progress-observe"

            steps.Add
                {
                    Step = name
                    WasIdempotentReplay = wasReplay
                    CommittedWrites = stored.Writes - writesBefore
                    StoredEvents = Seq.toArray events
                    Session = session
                }
        }

    /// Sends one command through the real Handle and records it.
    member this.Handle name command (timestamp: Instant) =
        this.Record name (fun grain ->
            task {
                match! grain.Handle command (metadata name timestamp) with
                | Ok result -> return Some result.ReturnValue.WasIdempotentReplay
                | Error error -> return failwith $"{name} failed: {error.Error}"
            })

    /// A status poll: the session read a client makes to see where its upload stands.
    member this.Poll name =
        this.Record name (fun grain ->
            task {
                let! _ = grain.Get name
                let! _ = grain.GetEvents name
                return None
            })

    /// The session reads an upload-URI request makes. GetContentBlockUploadUri reads the session through
    /// loadSessionForScope (Storage.Server.fs:384-396, a Get, then GetEvents only when Get returns an empty session)
    /// and validates it (Storage.Server.fs:1322-1370) before it signs the URI. It sends the session no command.
    member this.RequestUploadUri name =
        this.Record name (fun grain ->
            task {
                let! session = grain.Get name

                if session.UploadSessionId = UploadSessionId.Empty then
                    let! _ = grain.GetEvents name
                    ()

                return None
            })

    /// Starts the session and registers the block's upload intent.
    member this.StartAndRegister() =
        task {
            do! this.Activate()

            do!
                this.Handle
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

            do!
                this.Handle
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
        }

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

    /// Runs the whole safe path: start, a genuine confirmation, then a replay of it, a status poll and an upload-URI
    /// request, each later than the last.
    member this.RunSafePath() =
        task {
            do! this.StartAndRegister()
            do! this.Handle "confirm new block" (this.Confirm "confirm") (started.Plus(Duration.FromMinutes 10L))
            do! this.Handle "replay confirmation" (this.Confirm "confirm") (started.Plus(Duration.FromMinutes 20L))
            do! this.Poll "status poll"
            do! this.RequestUploadUri "upload-URI request"
        }

/// #1276, "A slow upload can finish": the progress and no-progress facts its deadline will key off, as main records them
/// today. Main has no inactivity deadline; these tests pin what each request leaves so the deadline can build on it.
[<Parallelizable(ParallelScope.Self)>]
type UploadSessionProgressActorTests() =

    /// Runs the safe path inside the actor context and hands the finished fixture to `check`.
    let runSafePath (check: UploadSessionProgressFixture -> unit) =
        let fixture = UploadSessionProgressFixture()

        ActorTestHarness.withActorContext fixture.Factory (fun () ->
            task {
                do! fixture.RunSafePath()
                check fixture
            })

    /// #1276 "A slow upload can finish": "Confirming new content ... moves the deadline to one hour from that
    /// progress." Main records that progress as one committed BlockUploadConfirmed event whose ConfirmedAt is the
    /// confirmation's instant; #1276's deadline keys off that instant. The confirmation calls no other grain.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConfirmingNewContentRecordsProgressAtItsInstant() =
        runSafePath (fun fixture ->
            let step = fixture.StepNamed "confirm new block"
            let confirmedAt = fixture.Started.Plus(Duration.FromMinutes 10L)

            let lastEvent = step.StoredEvents[step.StoredEvents.Length - 1]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(step.WasIdempotentReplay, Is.EqualTo(Some false), "A first confirmation is fresh work")
                    Assert.That(step.CommittedWrites, Is.EqualTo 1, "One committed write")

                    Assert.That(
                        (match lastEvent.Event with
                         | UploadSessionEventType.BlockUploadConfirmed (operationId, confirmed) ->
                             operationId = "confirm"
                             && confirmed.ContentBlockAddress = fixture.Block.Address
                         | _ -> false),
                        Is.True,
                        "The committed event is the block's BlockUploadConfirmed"
                    )

                    Assert.That(
                        step.Session.ConfirmedBlockUploads
                        |> Array.map (fun confirmed -> confirmed.ContentBlockAddress, confirmed.ConfirmedAt),
                        Is.EqualTo [| fixture.Block.Address, confirmedAt |],
                        "The progress instant"
                    )

                    Assert.That(step.Session.LastOperationId, Is.EqualTo(Some "confirm"), "LastOperationId")
                    Assert.That(fixture.OtherGrainCalls, Is.Empty, "No other grain"))
            ))

    /// #1276 "A slow upload can finish": "replaying a confirmation do[es] not move it." Main answers a replay of the same
    /// confirmation as an idempotent replay that commits nothing, so the session keeps its first progress instant and
    /// operation even though the replay arrived ten minutes later.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReplayingAConfirmationRecordsNoNewProgress() =
        runSafePath (fun fixture ->
            let confirmed = fixture.StepNamed "confirm new block"
            let replay = fixture.StepNamed "replay confirmation"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(replay.WasIdempotentReplay, Is.EqualTo(Some true), "The replay is answered as a replay")
                    Assert.That(replay.CommittedWrites, Is.Zero, "The replay commits nothing")

                    Assert.That(
                        UploadSessionProgressEvents.shape replay.StoredEvents,
                        Is.EqualTo(UploadSessionProgressEvents.shape confirmed.StoredEvents),
                        "The stored events are unchanged"
                    )

                    Assert.That(replay.Session, Is.EqualTo confirmed.Session, "The session, its progress instant included, is unchanged")
                    Assert.That(fixture.OtherGrainCalls, Is.Empty, "No other grain"))
            ))

    /// #1276 "A slow upload can finish": "Polling, requesting an upload URI ... do not move it." Main serves a status
    /// poll and an upload-URI request's session reads without a command, so neither commits a write or changes the
    /// session a later deadline would read.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PollingAndRequestingAnUploadUriLeaveTheSessionUnchanged() =
        runSafePath (fun fixture ->
            let before = fixture.StepNamed "replay confirmation"
            let poll = fixture.StepNamed "status poll"
            let uri = fixture.StepNamed "upload-URI request"

            Assert.Multiple(
                Action (fun () ->
                    for step in [ poll; uri ] do
                        Assert.That(step.CommittedWrites, Is.Zero, $"{step.Step} commits nothing")

                        Assert.That(
                            UploadSessionProgressEvents.shape step.StoredEvents,
                            Is.EqualTo(UploadSessionProgressEvents.shape before.StoredEvents),
                            $"{step.Step} leaves the stored events"
                        )

                        Assert.That(step.Session, Is.EqualTo before.Session, $"{step.Step} leaves the session")

                    Assert.That(fixture.OtherGrainCalls, Is.Empty, "No other grain"))
            ))
