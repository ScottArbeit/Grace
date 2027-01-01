namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.UploadSession
open Microsoft.Extensions.Configuration
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Reflection
open System.Threading
open System.Threading.Tasks

/// An UploadSession grain reference that Orleans can identify, for a recording test double.
type IRecordedUploadSessionActor =
    inherit IUploadSessionActor
    inherit IGrainBase

/// A DirectoryVersion grain reference that Orleans can identify, for a recording test double.
type IRecordedDirectoryVersionActor =
    inherit IDirectoryVersionActor
    inherit IGrainBase

/// Drives ReminderService.deliverDueReminder against a real UploadSession grain and real Reminder grains over stored
/// documents, and records every call each grain receives, in order, with how many Reminder calls were still running
/// when the UploadSession grain was entered.
type ReminderDeliveryFixture() =

    let mutable now = Instant.FromUtc(2026, 12, 7, 9, 0)

    let clock =
        { new IClock with
            member _.GetCurrentInstant() = now
        }

    let sessionKey = Guid.Parse("8d3c1f4e-6a2b-4c9d-8e7f-1a2b3c4d1276")
    let sessionGrainId = GrainId.Create(GrainType.Create("uploadsession"), GrainIdKeyExtensions.CreateGuidKey(sessionKey))
    let calls = ResizeArray<string>()
    let mutable reminderCallsRunning = 0
    let mutable whileSessionHandles: unit -> Task = fun () -> Task.CompletedTask
    let mutable afterReminderCall: string -> Task = fun _ -> Task.CompletedTask
    let mutable directoryVersionAnswer: ReminderDto -> Result<unit, GraceError> = fun _ -> Ok()
    let reminderDocuments = Dictionary<ReminderId, StoredGrainDocument<ReminderWrapper>>()
    let reminderGrains = Dictionary<ReminderId, Grace.Actors.Reminder.ReminderActor>()
    let reminderReads = Dictionary<ReminderId, int>()

    let sessionEvents =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>>(unbox<string> document)),
            (fun () -> List<UploadSessionEvent>())
        )

    let mutable sessionGrain = Unchecked.defaultof<Grace.Actors.UploadSession.UploadSessionActor>
    let factory = ref Unchecked.defaultof<IGrainFactory>

    let grainContext (grainId: GrainId) =
        ActorTestHarness.dispatchProxy<IGrainContext>(fun methodInfo _ ->
            match methodInfo.Name with
            | "get_GrainId" -> box grainId
            | name -> failwith $"Unexpected grain context call {name}.")

    let invoke (methodInfo: MethodInfo) (target: obj) (arguments: obj array) =
        try
            methodInfo.Invoke(target, arguments)
        with :? TargetInvocationException as ex when not (isNull ex.InnerException) ->
            raise ex.InnerException

    let reminderDocument reminderId =
        match reminderDocuments.TryGetValue reminderId with
        | true, document -> document
        | _ ->
            let document =
                StoredGrainDocument<ReminderWrapper>(
                    (fun wrapper -> box wrapper.Reminder),
                    (fun stored ->
                        let wrapper = ReminderWrapper()
                        wrapper.Reminder <- unbox<ReminderDto> stored
                        wrapper),
                    (fun () -> ReminderWrapper())
                )

            // Counts the reloads a Reminder grain makes after activation.
            document.BeforeRead <- fun () -> reminderReads[reminderId] <- reminderReads.GetValueOrDefault(reminderId) + 1
            reminderDocuments[reminderId] <- document
            document

    let reminderGrain reminderId =
        match reminderGrains.TryGetValue reminderId with
        | true, grain -> grain
        | _ ->
            let grain = Grace.Actors.Reminder.ReminderActor((reminderDocument reminderId).Activate())

            ActorTestHarness.attachGrain
                grain
                (GrainId.Create(GrainType.Create("reminder"), GrainIdKeyExtensions.CreateGuidKey(reminderId)))
                factory.Value
                ignore

            (grain.OnActivateAsync CancellationToken.None).GetAwaiter().GetResult()

            reminderGrains[reminderId] <- grain
            grain

    /// A Reminder grain reference that records each call and counts it as running until its task completes.
    let reminderReference (reminderId: ReminderId) =
        let context = grainContext (GrainId.Create(GrainType.Create("reminder"), GrainIdKeyExtensions.CreateGuidKey(reminderId)))

        ActorTestHarness.dispatchProxy<IGatedReminderActor>(fun methodInfo arguments ->
            if methodInfo.Name = "get_GrainContext" then
                box context
            else
                calls.Add($"Reminder.{methodInfo.Name}")

                Interlocked.Increment(&reminderCallsRunning) |> ignore

                let result = invoke methodInfo (reminderGrain reminderId) arguments

                match result with
                | :? Task as running ->
                    running.ContinueWith(
                        (fun (_: Task) -> Interlocked.Decrement(&reminderCallsRunning) |> ignore),
                        TaskContinuationOptions.ExecuteSynchronously
                    )
                    |> ignore
                | _ -> Interlocked.Decrement(&reminderCallsRunning) |> ignore

                if methodInfo.Name = "Remind" then
                    // The Reminder grain's turn has ended; a call queued behind it runs before the caller's next call.
                    let remind = result :?> Task<Result<unit, GraceError>>

                    box (
                        task {
                            let! answer = remind
                            do! afterReminderCall methodInfo.Name
                            return answer
                        }
                    )
                else
                    result)

    /// The DirectoryVersion grain a DirectoryVersion Reminder is delivered to. It records the delivery and answers
    /// `directoryVersionAnswer`, by default Ok, as a reclaim that finds an incoming edge and keeps the DirectoryVersion does.
    let directoryVersionReference (directoryVersionId: Guid) =
        let context = grainContext (GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId)))

        ActorTestHarness.dispatchProxy<IRecordedDirectoryVersionActor>(fun methodInfo arguments ->
            match methodInfo.Name with
            | "get_GrainContext" -> box context
            | "ReceiveReminderAsync" ->
                let reminder = unbox<ReminderDto> arguments[0]

                match reminder.State with
                | ReminderState.DirectoryVersionPhysicalDeletion state -> calls.Add $"DirectoryVersion.ReceiveReminderAsync (position {state.ReclaimPosition})"
                | _ -> calls.Add "DirectoryVersion.ReceiveReminderAsync"

                box (Task.FromResult(directoryVersionAnswer reminder))
            | name -> failwith $"Unexpected DirectoryVersion call {name}.")

    /// The UploadSession grain reference: records each call, and for a delivery, how many Reminder calls were running.
    let sessionReference =
        let context = grainContext sessionGrainId

        ActorTestHarness.dispatchProxy<IRecordedUploadSessionActor>(fun methodInfo arguments ->
            if methodInfo.Name = "get_GrainContext" then
                box context
            else
                calls.Add($"UploadSession.{methodInfo.Name} (Reminder calls running: {Volatile.Read(&reminderCallsRunning)})")

                if methodInfo.Name = "ReceiveReminderAsync" then
                    // Runs after the delivery enters the session and before the session answers.
                    box (
                        task {
                            do! whileSessionHandles ()
                            return! (invoke methodInfo sessionGrain arguments :?> Task<Result<unit, GraceError>>)
                        }
                    )
                else
                    invoke methodInfo sessionGrain arguments)

    do
        factory.Value <-
            ActorTestHarness.grainFactory (fun grainInterface key ->
                if grainInterface = typeof<IReminderActor> then
                    box (reminderReference (unbox<Guid> key))
                elif grainInterface = typeof<IUploadSessionActor> then
                    if unbox<Guid> key <> sessionKey then
                        failwith "The delivery addressed a different UploadSession."

                    box sessionReference
                elif grainInterface = typeof<IBranchActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                            match methodInfo.Name with
                            | "ReceiveReminderAsync" ->
                                calls.Add "Branch.ReceiveReminderAsync"
                                box (Task.FromResult<Result<unit, GraceError>>(Ok()))
                            | name -> failwith $"Unexpected Branch call {name}.")
                    )
                elif grainInterface = typeof<IDirectoryVersionActor> then
                    box (directoryVersionReference (unbox<Guid> key))
                else
                    failwith $"Unexpected grain {grainInterface.Name}.")

    let metadata correlationId =
        {
            Timestamp = now
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// The grain factory the actor context resolves grains through.
    member _.Factory = factory.Value

    /// Every grain call recorded since the last `ClearCalls`.
    member _.Calls = calls.ToArray()

    member _.ClearCalls() = calls.Clear()

    /// Work that runs while the session handles a delivery, after it is entered and before it answers.
    member _.WhileSessionHandles
        with set (work: unit -> Task) = whileSessionHandles <- work

    /// Work that runs when a Reminder grain's Remind has answered, before its caller makes its next call, as a call
    /// queued on the Reminder grain while Remind ran does.
    member _.AfterRemind
        with set (work: unit -> Task) = afterReminderCall <- fun _ -> work ()

    /// How the DirectoryVersion answers each delivery.
    member _.DirectoryVersionAnswers
        with set (answer: ReminderDto -> Result<unit, GraceError>) = directoryVersionAnswer <- answer

    /// The session the stored events hold.
    member _.StoredSession =
        match sessionEvents.Document with
        | Some document ->
            (ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>>(unbox<string> document))
            |> Seq.fold (fun dto event -> UploadSessionDto.UpdateDto event dto) UploadSessionDto.Default
        | None -> UploadSessionDto.Default

    member _.SessionWrites = sessionEvents.Writes

    /// The stored Reminder documents by id.
    member _.ReminderDocuments = reminderDocuments

    /// How many storage reloads each Reminder grain made after activation.
    member _.ReminderReads(reminderId: ReminderId) = reminderReads.GetValueOrDefault(reminderId)

    /// A recorded reference to one Reminder grain.
    member _.Reminder(reminderId: ReminderId) = reminderReference reminderId :> IReminderActor

    /// Makes every later clear of this Reminder fail, as a storage delete that `If-Match` rejects: the stored document
    /// moves to a version the activation never read, and the document itself is unchanged.
    member _.RejectClears(reminderId: ReminderId) =
        let document = reminderDocuments[reminderId]
        document.EnforceEtag <- true
        document.Version <- document.Version + 1L

    /// Storage failure boundaries for the session event document.
    member _.SessionDocument = sessionEvents

    /// Allow storage faults on a Reminder before its first activation.
    member _.Document id = reminderDocument id

    /// Discard both actors and read the committed documents on their next turns.
    member _.Restart() =
        task {
            reminderGrains.Clear()
            sessionGrain <- Grace.Actors.UploadSession.UploadSessionActor(sessionEvents.Activate(), clock)
            ActorTestHarness.attachGrain sessionGrain sessionGrainId factory.Value ignore
            do! sessionGrain.OnActivateAsync(CancellationToken.None)
        }

    /// Set the actor clock without moving stored timestamps.
    member _.AdvanceTo at = now <- at

    /// The ordinary actor read used to establish upload scope.
    member _.Read() = (sessionGrain :> IUploadSessionActor).Get "scope"

    /// Start a session with no block intents, so its cleanup makes no blob request.
    member this.Start() =
        task {
            do! this.Restart()

            let start =
                UploadSessionCommand.Start
                    {
                        UploadSessionId = Guid.Parse("5a1d2c3b-4e5f-4a6b-9c7d-8e9f0a1b1276")
                        OwnerId = Guid.Parse("4f512f0d-d6b0-488a-934c-db16840d2a8d")
                        OrganizationId = Guid.Parse("2b4ffda8-1129-47df-9c0c-76371153a807")
                        RepositoryId = Guid.Parse("75ce5e36-25f6-4da0-afdd-ad4ad56540d5")
                        StoragePoolId = StoragePoolId "pool-reminder-delivery"
                        AuthorizedScope = "/src"
                        FileContentHash = FileContentHash(String.replicate 64 "a")
                        ExpectedSize = 1L
                        ChunkingSuiteId = RabinChunking.SuiteName
                        BranchId = None
                        SamplingPolicySnapshot = "sparse-key-v1"
                        OperationId = "op-start"
                        LibraryPreparation = None
                    }

            match! (sessionGrain :> IUploadSessionActor).Handle start (metadata "start") with
            | Ok _ -> ()
            | Error error -> failwith $"Start was refused: {error.Error}"
        }

    /// Abandons the session, which schedules its cleanup Reminder, and returns that Reminder's id.
    member this.Abandon() =
        task {
            match! (sessionGrain :> IUploadSessionActor).Handle (UploadSessionCommand.Abandon "op-abandon") (metadata "abandon") with
            | Ok _ -> ()
            | Error error -> failwith $"Abandon was refused: {error.Error}"

            return Seq.exactlyOne reminderDocuments.Keys
        }

    /// Stores a Reminder for this session directly, as a scheduled Reminder would be.
    member _.StoreReminder(reminder: ReminderDto) =
        task {
            do! (reminderGrain reminder.ReminderId :> IReminderActor).Create reminder "store"

            return reminder.ReminderId
        }

    /// The ActorId a Reminder for this session carries.
    member _.SessionActorId = sessionGrainId.ToString()

/// #1276: the reminder service hands an UploadSession Reminder straight to its UploadSession grain, so no Reminder call
/// is running while the session handles it, and a later slice can let the session write its own Reminder without
/// waiting on itself. Every other Reminder still goes through the Reminder grain's Remind.
[<Parallelizable(ParallelScope.Self)>]
type ReminderDeliveryTests() =

    let inActorContext (body: ReminderDeliveryFixture -> Task<unit>) =
        let fixture = ReminderDeliveryFixture()
        ActorTestHarness.withActorContext fixture.Factory (fun () -> body fixture :> Task)

    /// The session cannot commit Start without a wakeup. Retrying a failed Start uses the same id.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.StartupReminderFailure(lostReply: bool) =
        inActorContext (fun fixture ->
            task {
                let id =
                    Grace.Actors.UploadSession.cleanupReminderId
                        (Guid.Parse "75ce5e36-25f6-4da0-afdd-ad4ad56540d5")
                        (Guid.Parse "5a1d2c3b-4e5f-4a6b-9c7d-8e9f0a1b1276")

                let document = fixture.Document id
                let fail _ = raise (System.IO.IOException "start reminder")

                if lostReply then
                    document.AfterCommit <- fail
                else
                    document.BeforeCommit <- fail

                try
                    do! fixture.Start()
                    Assert.Fail "Start succeeded without writing its Reminder"
                with :? System.IO.IOException as e ->
                    Assert.That(e.Message, Is.EqualTo "start reminder")

                Assert.That(fixture.SessionWrites, Is.Zero)
                document.BeforeCommit <- ignore
                document.AfterCommit <- ignore
                do! fixture.Start()
                let deadline = fixture.StoredSession.StartedAt.Plus(Duration.FromMinutes 60L)
                let saved = unbox<ReminderDto> document.Document.Value
                Assert.That(saved.ReminderTime, Is.EqualTo deadline)
                let writes = document.Writes
                fixture.AdvanceTo(deadline.Minus(Duration.FromMinutes 1L))
                do! fixture.Start()
                Assert.That(document.Writes, Is.EqualTo writes)
                Assert.That(fixture.SessionWrites, Is.EqualTo 1)
                Assert.That(fixture.ReminderDocuments.Count, Is.EqualTo 1)
            })

    /// A lost Start acknowledgement must leave a wakeup at the original deadline. A rejected
    /// session write leaves only a harmless Reminder, which delivery can discard.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.StartupReminderSurvivesInterruptedSessionWrite(committed: bool) =
        inActorContext (fun fixture ->
            task {
                let fail _ = raise (System.IO.IOException "start write")

                if committed then
                    fixture.SessionDocument.AfterCommit <- fail
                else
                    fixture.SessionDocument.BeforeCommit <- fail

                try
                    do! fixture.Start()
                    Assert.Fail "Expected interrupted session write"
                with :? System.IO.IOException as error ->
                    Assert.That(error.Message, Is.EqualTo "start write")

                fixture.SessionDocument.AfterCommit <- ignore
                fixture.SessionDocument.BeforeCommit <- ignore
                let id = fixture.ReminderDocuments.Keys |> Seq.exactlyOne
                let document = fixture.Document id
                let wake = unbox<ReminderDto> document.Document.Value
                do! fixture.Restart()
                fixture.AdvanceTo(wake.ReminderTime.Plus(Duration.FromHours 3))
                let! delivered = Grace.Server.ReminderService.deliverDueReminder id "restart"
                Assert.That(Result.isOk delivered, Is.True)

                if committed then
                    Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                    Assert.That(document.Document.IsSome, Is.True)
                else
                    Assert.That(fixture.SessionWrites, Is.Zero)
                    Assert.That(document.Document.IsNone, Is.True)
            })

    /// Only a stored, due Reminder can cause a retry. A failed Expired write and a lost reply
    /// both leave the original wakeup due until the next pass, without any returning client.
    [<TestCase("none"); TestCase("before"); TestCase("after")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OverdueReminderResumesExpiryAfterRestart(failure: string) =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()
                let session = fixture.StoredSession
                let deadline = session.StartedAt.Plus(Duration.FromMinutes 60L)
                let id = Grace.Actors.UploadSession.cleanupReminderId session.RepositoryId session.UploadSessionId
                let initial = unbox<ReminderDto> (fixture.Document id).Document.Value
                Assert.That(initial.ReminderTime, Is.EqualTo deadline)
                let deliver () = Grace.Server.ReminderService.deliverDueReminder id "overdue"
                do! fixture.Restart()
                fixture.AdvanceTo(deadline.Minus(Duration.FromTicks 1L))
                let! early = deliver ()
                Assert.That(Result.isError early, Is.True)
                Assert.That(fixture.SessionWrites, Is.EqualTo 1)
                let at = deadline.Plus(Duration.FromHours 24)
                fixture.AdvanceTo at
                do! fixture.Restart()

                let document = fixture.Document id
                let nextPass = at.Plus(Duration.FromMinutes 1L)

                if failure <> "none" then
                    let fail _ = raise (System.IO.IOException "expiry write")

                    if failure = "before" then
                        fixture.SessionDocument.BeforeCommit <- fail
                    else
                        fixture.SessionDocument.AfterCommit <- fail

                    try
                        let! _ = deliver ()
                        Assert.Fail "Expected interrupted expiry write"
                    with :? System.IO.IOException as e ->
                        Assert.That(e.Message, Is.EqualTo "expiry write")

                    fixture.SessionDocument.BeforeCommit <- ignore
                    fixture.SessionDocument.AfterCommit <- ignore

                    Assert.That(
                        fixture.StoredSession.LifecycleState,
                        Is.EqualTo(
                            if failure = "before" then
                                UploadSessionLifecycleState.Started
                            else
                                UploadSessionLifecycleState.Expired
                        )
                    )

                    do! fixture.Restart()
                    fixture.AdvanceTo nextPass
                    let pending = unbox<ReminderDto> document.Document.Value
                    Assert.That(pending.ReminderTime, Is.LessThan nextPass, "The next scanner pass must find the original wakeup due")
                    Assert.That(pending, Is.EqualTo initial)

                let! moved = deliver ()
                Assert.That(Result.isOk moved, Is.True)
                let replacement = unbox<ReminderDto> document.Document.Value
                let expiredAt = if failure = "before" then nextPass else at
                let due = expiredAt.Plus(DefaultPhysicalDeletionReminderDuration)
                Assert.That(fixture.StoredSession.CompletedAt, Is.EqualTo(Some expiredAt))
                Assert.That(fixture.StoredSession.CleanupReminderScheduledAt, Is.EqualTo(Some due))
                fixture.AdvanceTo(due.Minus(Duration.FromTicks 1L))
                let! premature = deliver ()
                Assert.That(Result.isError premature, Is.True)
                Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                Assert.That(replacement.ReminderTime, Is.EqualTo due)
                Assert.That(fixture.ReminderDocuments.Count, Is.EqualTo 1)
                do! fixture.Restart()
                fixture.AdvanceTo due
                let! cleaned = deliver ()
                Assert.That(Result.isOk cleaned, Is.True)
                Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted)
                Assert.That(document.Document.IsNone, Is.True)
                Assert.That(document.Writes, Is.EqualTo 2)
                Assert.That(fixture.SessionWrites, Is.EqualTo 5)
            })

    /// With no prior wakeup the first write establishes one. Otherwise the failed write is the
    /// switch to retention, after expiry and retirement. A lost reply must not reset retention.
    [<TestCase(false, false); TestCase(false, true); TestCase(true, false); TestCase(true, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InterruptedExpiryScheduling(prior: bool, lostReply: bool) =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()
                let session = fixture.StoredSession
                let id = Grace.Actors.UploadSession.cleanupReminderId session.RepositoryId session.UploadSessionId
                let document = fixture.Document id
                document.EnforceEtag <- true
                let at = session.StartedAt.Plus(Duration.FromMinutes 61L)
                fixture.AdvanceTo at
                let due = at.Plus(DefaultPhysicalDeletionReminderDuration)

                if not prior then
                    // A session created before inactivity scheduling has no pending Reminder.
                    do! (fixture.Reminder id).Delete "no prior"

                let fail _ = raise (System.IO.IOException "schedule")

                if lostReply then
                    document.AfterCommit <- fail
                else
                    document.BeforeCommit <- fail

                try
                    let! _ = fixture.Read()
                    Assert.Fail "Expected a failed Reminder write"
                with :? System.IO.IOException as e ->
                    Assert.That(e.Message, Is.EqualTo "schedule")

                document.BeforeCommit <- ignore
                document.AfterCommit <- ignore

                let expected =
                    if prior then
                        UploadSessionLifecycleState.Expired
                    else
                        UploadSessionLifecycleState.Started

                Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo expected)
                Assert.That(document.Document.IsSome, Is.EqualTo(prior || lostReply))
                let deliver () = Grace.Server.ReminderService.deliverDueReminder id "deliver"
                let pending () = unbox<ReminderDto> document.Document.Value

                if prior && lostReply then
                    // Retirement finished. The scanner will next see this document at retention.
                    Assert.That((pending ()).ReminderTime, Is.EqualTo due)
                    do! fixture.Restart()
                else
                    if prior then
                        Assert.That((pending ()).ReminderTime, Is.LessThan at)
                        fixture.AdvanceTo(at.Plus(Duration.FromMinutes 1L))
                        let! _ = deliver ()
                        ()
                    else
                        let! retry = fixture.Read()
                        Assert.That(retry.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)

                    Assert.That(fixture.StoredSession.CleanupReminderScheduledAt, Is.EqualTo(Some due))
                    Assert.That((pending ()).ReminderTime, Is.EqualTo due)
                    do! fixture.Restart()
                    let! _ = deliver ()
                    Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.RetentionPending)
                    Assert.That(document.Document.IsSome, Is.True)
                    Assert.That(fixture.SessionWrites, Is.EqualTo 3)

                let writes = document.Writes
                fixture.AdvanceTo due
                let! cleaned = deliver ()
                Assert.That(Result.isOk cleaned, Is.True)
                Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted)
                Assert.That(document.RejectedWrites, Is.Zero)
                Assert.That(document.Writes, Is.EqualTo writes, "No second retention write")
                Assert.That(document.Document.IsNone, Is.True)
            })

    /// The scanner selected the inactivity id just as the session switched to retention. Delivery
    /// fetches the new value by id and must leave it in place until its own deadline.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeliveryReadsFutureReplacement() =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()
                let id = fixture.ReminderDocuments.Keys |> Seq.exactlyOne
                let document = fixture.Document id
                let original = unbox<ReminderDto> document.Document.Value
                fixture.AdvanceTo(original.ReminderTime.Minus(Duration.FromSeconds 1L))
                let! replacement = fixture.Abandon()
                Assert.That(replacement, Is.EqualTo id)
                let retained = document.Document
                let writes = fixture.SessionWrites
                fixture.AdvanceTo original.ReminderTime
                let! _ = Grace.Server.ReminderService.deliverDueReminder id "queued"
                Assert.That(fixture.SessionWrites, Is.EqualTo writes, "The replacement is not due")
                Assert.That(document.Document, Is.EqualTo retained)
                fixture.AdvanceTo fixture.StoredSession.CleanupReminderScheduledAt.Value
                let! delivered = Grace.Server.ReminderService.deliverDueReminder id "due"
                Assert.That(Result.isOk delivered, Is.True)
                Assert.That(document.Document.IsNone, Is.True)
            })

    /// An abandoned session's cleanup Reminder is read, handed to the session with no Reminder call running, and deleted
    /// once the session answers Ok. The delivery writes no Reminder and makes the session's usual two writes: the
    /// PhysicalStateDeleted event and the compaction.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUploadSessionReminderGoesStraightToItsSessionAndIsDeletedAfterItsCleanup() =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()
                let! reminderId = fixture.Abandon()
                fixture.AdvanceTo fixture.StoredSession.CleanupReminderScheduledAt.Value
                let reminderDocument = fixture.ReminderDocuments[reminderId]
                let reminderWritesBefore = reminderDocument.Writes
                let reminderClearsBefore = reminderDocument.ClearAttempts
                let reminderReadsBefore = fixture.ReminderReads reminderId
                let sessionWritesBefore = fixture.SessionWrites
                fixture.ClearCalls()

                let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(sprintf "%A" result, Is.EqualTo(sprintf "%A" (Ok(): Result<unit, GraceError>)), "The session answers Ok")

                        Assert.That(
                            fixture.Calls,
                            Is.EqualTo
                                [|
                                    "Reminder.Get"
                                    "UploadSession.ReceiveReminderAsync (Reminder calls running: 0)"
                                    "Reminder.DeleteIfUnchanged"
                                |],
                            "Read the Reminder, hand it to the session with no Reminder call running, then delete it if unchanged"
                        )

                        Assert.That(reminderDocument.Writes - reminderWritesBefore, Is.Zero, "The delivery writes no Reminder")

                        Assert.That(reminderDocument.ClearAttempts - reminderClearsBefore, Is.EqualTo 1, "The delivery clears the Reminder once")

                        Assert.That(fixture.ReminderReads reminderId - reminderReadsBefore, Is.Zero, "The delivery reloads no Reminder")

                        Assert.That(reminderDocument.Document, Is.EqualTo(None: obj option), "The Reminder is deleted")
                        Assert.That(fixture.SessionWrites - sessionWritesBefore, Is.EqualTo 2, "The session's usual cleanup writes")

                        Assert.That(
                            fixture.StoredSession.LifecycleState,
                            Is.EqualTo UploadSessionLifecycleState.StateDeleted,
                            "The session's physical state is deleted"
                        ))
                )
            })

    /// When the session answers an Error, the Reminder stays stored for the next pass, unchanged.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUploadSessionReminderTheSessionRefusesStaysStored() =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()

                // A cleanup Reminder for a session that is still open: the session refuses DeletePhysicalState.
                let started = fixture.StoredSession

                let! reminderId =
                    fixture.StoreReminder(
                        ReminderDto.Create
                            ActorName.UploadSession
                            fixture.SessionActorId
                            started.OwnerId
                            started.OrganizationId
                            started.RepositoryId
                            ReminderTypes.PhysicalDeletion
                            (SystemClock.Instance.GetCurrentInstant())
                            (ReminderState.UploadSessionPhysicalDeletion(
                                Grace.Actors.UploadSession.createCleanupReminderState started.UploadSessionId started.RepositoryId "op-open" "store"
                            ))
                            "store"
                    )

                let reminderDocument = fixture.ReminderDocuments[reminderId]
                let storedBefore = reminderDocument.Document
                let sessionWritesBefore = fixture.SessionWrites
                fixture.ClearCalls()

                let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(Result.isError result, Is.True, "The session refuses the cleanup")

                        Assert.That(
                            fixture.Calls,
                            Is.EqualTo
                                [|
                                    "Reminder.Get"
                                    "UploadSession.ReceiveReminderAsync (Reminder calls running: 0)"
                                |],
                            "Read the Reminder and hand it to the session; nothing deletes it"
                        )

                        Assert.That(reminderDocument.Document, Is.EqualTo storedBefore, "The Reminder stays stored, unchanged")
                        Assert.That(fixture.SessionWrites - sessionWritesBefore, Is.Zero, "The session writes nothing"))
                )
            })

    /// A successful Branch handler must not clear a reschedule queued behind Remind.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.Issue1696BranchRescheduleSurvivesSuccessfulDelivery() =
        inActorContext (fun fixture ->
            task {
                let original =
                    { ReminderDto.Default with
                        ReminderId = Guid.NewGuid()
                        ActorId = $"branchactor/{Guid.NewGuid():N}"
                        ActorName = ActorName.Branch
                        ReminderTime = Instant.FromUtc(2026, 12, 26, 10, 15)
                    }

                let! id = fixture.StoreReminder original
                let replacement = { original with ReminderTime = original.ReminderTime.Plus(Duration.FromHours 1.0) }
                fixture.AfterRemind <- fun () -> fixture.StoreReminder replacement :> Task
                fixture.ClearCalls()
                let! result = Grace.Server.ReminderService.deliverDueReminder id "deliver"
                Assert.That(Result.isOk result, Is.True)
                Assert.That(fixture.Calls, Has.Exactly(1).EqualTo("Branch.ReceiveReminderAsync"))
                Assert.That((fixture.Document id).ClearAttempts, Is.Zero)
                Assert.That((fixture.Document id).Document, Is.EqualTo(Some(box replacement)))
            })

    /// The delivery loop logs the returned error. It must identify the stored Reminder and leave it untouched.
    [<TestCase("unknown/16960000000040008000000000000004"); TestCase("opaque")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.Issue1696UnsupportedDelivery(actorId: string) =

        inActorContext (fun fixture ->
            task {
                let original =
                    { ReminderDto.Default with
                        ReminderId = Guid.NewGuid()
                        ActorId = actorId
                        ActorName = "UnknownActor"
                        ReminderTime = Instant.FromUtc(2026, 12, 26, 10, 15)
                    }

                let! id = fixture.StoreReminder original
                fixture.ClearCalls()

                match! Grace.Server.ReminderService.deliverDueReminder id "delivery" with
                | Ok() -> Assert.Fail "An unsupported ActorName was reported as delivered."
                | Error error ->
                    Assert.That(error.Error, Does.Contain original.ActorName)
                    Assert.That(error.Error, Does.Contain(string id))

                Assert.That(fixture.Calls, Is.EqualTo [| "Reminder.Get"; "Reminder.Remind" |])
                let document = fixture.Document id
                Assert.That(document.ClearAttempts, Is.Zero)
                Assert.That(document.Document, Is.EqualTo(Some(box original)))
            })

    /// An operator reschedules the Reminder while the session is still handling its delivery. The reschedule overwrites
    /// the Reminder under the same id with a later time, as `grace admin reminder reschedule` does. When the
    /// session then answers Ok, the delivery deletes nothing it didn't deliver, so the replacement stays stored.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReminderRescheduledWhileItsSessionHandlesItsDeliveryStaysStored() =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()
                let! reminderId = fixture.Abandon()
                fixture.AdvanceTo fixture.StoredSession.CleanupReminderScheduledAt.Value
                let reminderDocument = fixture.ReminderDocuments[reminderId]

                let rescheduledTo = SystemClock.Instance.GetCurrentInstant().Plus(Duration.FromHours 1.0)

                fixture.WhileSessionHandles <-
                    fun () ->
                        task {
                            match! Grace.Actors.Services.getReminderById reminderId "reschedule" with
                            | Some existing ->
                                do! Grace.Actors.Services.createReminder { existing with ReminderTime = rescheduledTo; CorrelationId = "reschedule" }
                            | None -> failwith "The Reminder to reschedule was not found."
                        }
                        :> Task

                let reminderWritesBefore = reminderDocument.Writes
                let reminderClearsBefore = reminderDocument.ClearAttempts
                fixture.ClearCalls()
                let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(sprintf "%A" result, Is.EqualTo(sprintf "%A" (Ok(): Result<unit, GraceError>)), "The session answers Ok")

                        Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted, "The delivered cleanup ran")

                        Assert.That(
                            (reminderDocument.Writes - reminderWritesBefore, reminderDocument.ClearAttempts - reminderClearsBefore),
                            Is.EqualTo((1, 0)),
                            "The reschedule writes once and neither operation clears the Reminder"
                        )

                        Assert.That(reminderDocument.Document.IsSome, Is.True, "The rescheduled Reminder stays stored")

                        Assert.That(
                            reminderDocument.Document
                            |> Option.map (fun stored -> (unbox<ReminderDto> stored).ReminderTime),
                            Is.EqualTo(Some rescheduledTo),
                            "It keeps its rescheduled time"
                        ))
                )
            })

    /// The storage rejects the clear after the session cleaned up. The failure surfaces instead of a claim of deletion,
    /// nothing else deletes the Reminder, and it stays stored, unchanged, for the next pass.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReminderWhoseClearFailsStaysStoredAndIsNotReportedDeleted() =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()
                let! reminderId = fixture.Abandon()
                fixture.AdvanceTo fixture.StoredSession.CleanupReminderScheduledAt.Value
                let reminderDocument = fixture.ReminderDocuments[reminderId]
                let storedBefore = reminderDocument.Document
                let delivered = unbox<ReminderDto> storedBefore.Value
                fixture.RejectClears reminderId
                let clearsBefore = reminderDocument.ClearAttempts
                fixture.ClearCalls()

                let! delivery =
                    task {
                        try
                            let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"
                            return Choice1Of2 result
                        with ex ->
                            return Choice2Of2 ex
                    }

                let deliveryCalls = fixture.Calls

                let! directDelete =
                    task {
                        try
                            let! deleted = fixture.Reminder(reminderId).DeleteIfUnchanged delivered "direct"
                            return Choice1Of2 deleted
                        with ex ->
                            return Choice2Of2 ex
                    }

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(
                            (match delivery with
                             | Choice2Of2 _ -> true
                             | Choice1Of2 _ -> false),
                            Is.True,
                            $"The delivery surfaces the failed clear instead of answering {delivery}"
                        )

                        Assert.That(
                            deliveryCalls,
                            Is.EqualTo
                                [|
                                    "Reminder.Get"
                                    "UploadSession.ReceiveReminderAsync (Reminder calls running: 0)"
                                    "Reminder.DeleteIfUnchanged"
                                |],
                            "Nothing else deletes the Reminder"
                        )

                        Assert.That(
                            (match directDelete with
                             | Choice1Of2 true -> false
                             | _ -> true),
                            Is.True,
                            $"DeleteIfUnchanged never claims a deletion that failed: {directDelete}"
                        )

                        Assert.That(reminderDocument.ClearAttempts - clearsBefore, Is.EqualTo 2, "One rejected clear per attempt")
                        Assert.That(reminderDocument.Document, Is.EqualTo storedBefore, "The Reminder stays stored, unchanged, for the next pass")

                        Assert.That(
                            fixture.StoredSession.LifecycleState,
                            Is.EqualTo UploadSessionLifecycleState.StateDeleted,
                            "The session cleanup itself ran"
                        ))
                )
            })

    /// #1401: a root reclaim is delivered while a late reference-root edge still reaches its DirectoryVersion, which
    /// keeps the DirectoryVersion and answers Ok. Accounting then removes that edge and requests the reclaim again under
    /// the same id, in the Reminder grain's next turn: after Remind answered and before the service deletes what it
    /// delivered. That request must survive the delivery, or nothing reclaims the root once its last edge is gone. The
    /// stored reminder was created either before the request's clock reading or after it (another node's clock). The
    /// next delivery gets a repeated request the same way, and a delivery with no new request then deletes the reminder.
    [<TestCase("stored-earlier")>]
    [<TestCase("stored-later")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReclaimRequestedAgainWhileItsReminderIsDeliveredStaysStored(storedCreatedAt: string) =
        inActorContext (fun fixture ->
            task {
                let repositoryId = Guid.Parse "75ce5e36-25f6-4da0-afdd-ad4ad56540d5"
                let referenceId = Guid.Parse "1d2c3b4a-5e6f-4a7b-8c9d-0e1f2a3b1401"
                let rootId = Guid.Parse "6b5a4c3d-2e1f-4a0b-9c8d-7e6f5a4b1401"
                let reminderId = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryId referenceId rootId

                do!
                    Grace.Actors.DirectoryVersion.scheduleReclaimAsync
                        reminderId
                        rootId
                        OwnerId.Empty
                        OrganizationId.Empty
                        repositoryId
                        "The Reference was physically deleted."
                        "handoff"

                let document = fixture.ReminderDocuments[reminderId]

                let stored () = document.Document |> Option.map (fun stored -> unbox<ReminderDto> stored)

                if storedCreatedAt = "stored-later" then
                    match stored () with
                    | Some handoff ->
                        let! _ = fixture.StoreReminder { handoff with CreatedAt = handoff.CreatedAt.Plus(Duration.FromHours 1.0) }
                        ()
                    | None -> failwith "The hand-off stored no reminder."

                let requestAgain () =
                    Grace.Actors.DirectoryVersion.replaceReclaimAsync
                        reminderId
                        rootId
                        OwnerId.Empty
                        OrganizationId.Empty
                        repositoryId
                        "Accounting removed a late reference-root edge."
                        "accounting"

                let deliverWithRequest () =
                    task {
                        let delivered = stored ()
                        fixture.AfterRemind <- requestAgain
                        fixture.ClearCalls()
                        let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"
                        fixture.AfterRemind <- fun () -> Task.CompletedTask
                        return delivered, result, fixture.Calls, stored ()
                    }

                let! firstDelivered, firstResult, firstCalls, afterFirst = deliverWithRequest ()
                let! secondDelivered, secondResult, _, afterSecond = deliverWithRequest ()
                fixture.ClearCalls()
                let! lastResult = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"
                let ok = sprintf "%A" (Ok(): Result<unit, GraceError>)

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(sprintf "%A" firstResult, Is.EqualTo ok, "The DirectoryVersion keeps itself and answers Ok")

                        Assert.That(
                            firstCalls,
                            Does.Contain "DirectoryVersion.ReceiveReminderAsync (position 0)",
                            "The reminder is delivered to its DirectoryVersion"
                        )

                        Assert.That(afterFirst.IsSome, Is.True, "The reclaim requested again after the DirectoryVersion answered stays stored")
                        Assert.That(afterFirst, Is.Not.EqualTo firstDelivered, "The stored request is not the reminder that was delivered")
                        Assert.That(sprintf "%A" secondResult, Is.EqualTo ok, "The next delivery answers Ok")
                        Assert.That(afterSecond.IsSome, Is.True, "A request repeated during the next delivery stays stored too")
                        Assert.That(afterSecond, Is.Not.EqualTo secondDelivered, "The repeated request is not the reminder that was delivered")
                        Assert.That(sprintf "%A" lastResult, Is.EqualTo ok, "A delivery with no new request answers Ok")
                        Assert.That(stored (), Is.EqualTo(None: ReminderDto option), "and deletes the reminder it delivered"))
                )
            })

    /// #1401: ReminderDto equality covers `CreatedAt`, and storage and grain calls keep an Instant to the nanosecond, so
    /// a reclaim requested again never equals the reminder stored when it was chosen: not when the requester's clock
    /// reads earlier (another node), not when it reads the same instant, and not when two requests choose from the same
    /// stored reminder at once. Each value equals itself after a storage round trip.
    [<TestCase("earlier")>]
    [<TestCase("same-instant")>]
    [<TestCase("later")>]
    member _.AReclaimRequestedAgainNeverEqualsTheStoredReminder(requestClock: string) =
        let storedAt = Instant.FromUtc(2026, 12, 19, 9, 0)

        let stored =
            { ReminderDto.Default with
                ReminderId = Guid.Parse "0f1e2d3c-4b5a-4968-8776-a5b4c3d21401"
                ActorName = ActorName.DirectoryVersion
                ActorId = "directoryversion/6b5a4c3d2e1f4a0b9c8d7e6f5a4b1401"
                RepositoryId = Guid.Parse "75ce5e36-25f6-4da0-afdd-ad4ad56540d5"
                ReminderType = ReminderTypes.PhysicalDeletion
                CreatedAt = storedAt
                ReminderTime = storedAt
                CorrelationId = "accounting"
                State =
                    ReminderState.DirectoryVersionPhysicalDeletion(
                        { DeleteReason = "Accounting removed a late reference-root edge."; CorrelationId = "accounting"; ReclaimPosition = 0 }
                        : Grace.Types.DirectoryVersion.PhysicalDeletionReminderState
                    )
            }

        let requestedAt =
            match requestClock with
            | "earlier" -> storedAt.Minus(Duration.FromSeconds 1.0)
            | "same-instant" -> storedAt
            | _ -> storedAt.Plus(Duration.Epsilon)

        // The same request a repeated delivery of the same event makes: only the clock reading can differ.
        let requested = { stored with CreatedAt = requestedAt; ReminderTime = requestedAt }
        let replacement = Grace.Actors.DirectoryVersion.reclaimReplacement stored requested
        let concurrent = Grace.Actors.DirectoryVersion.reclaimReplacement stored { requested with CorrelationId = "redelivery" }

        let roundTrip (reminder: ReminderDto) =
            let wrapper = ReminderWrapper()
            wrapper.Reminder <- reminder

            (System.Text.Json.JsonSerializer.Deserialize<ReminderWrapper>(
                System.Text.Json.JsonSerializer.Serialize(wrapper, Constants.JsonSerializerOptions),
                Constants.JsonSerializerOptions
            ))
                .Reminder

        Assert.Multiple(
            Action(fun () ->
                Assert.That(roundTrip stored, Is.EqualTo stored, "The stored reminder equals itself after a round trip")
                Assert.That(roundTrip replacement, Is.EqualTo replacement, "The replacement equals itself after a round trip")
                Assert.That(roundTrip replacement, Is.Not.EqualTo(roundTrip stored), "The replacement never equals the stored reminder")
                Assert.That(replacement.CreatedAt, Is.GreaterThan stored.CreatedAt, "It is created after the stored reminder")
                Assert.That(replacement.ReminderTime, Is.EqualTo requestedAt, "It is due when it was requested")
                Assert.That(roundTrip concurrent, Is.Not.EqualTo(roundTrip stored), "A request chosen at the same time never equals it either"))
        )

    /// #1401 15A: a reclaim that stops at its limit answers with the position its next delivery continues from, and the
    /// Reminder saves that position in the deferral it already writes: one write per delivery, the same reminder, and
    /// the position survives a restart. A reclaim requested again while a delivery runs starts the walk over, so an
    /// edge accounting wrote behind the saved position is read again.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReclaimThatStopsAtItsLimitSavesItsNextPositionInItsDeferral() =
        inActorContext (fun fixture ->
            task {
                let repositoryId = Guid.Parse "75ce5e36-25f6-4da0-afdd-ad4ad56540d5"
                let referenceId = Guid.Parse "1d2c3b4a-5e6f-4a7b-8c9d-0e1f2a3b15a0"
                let rootId = Guid.Parse "6b5a4c3d-2e1f-4a0b-9c8d-7e6f5a4b15a0"
                let reminderId = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryId referenceId rootId

                do!
                    Grace.Actors.DirectoryVersion.scheduleReclaimAsync
                        reminderId
                        rootId
                        OwnerId.Empty
                        OrganizationId.Empty
                        repositoryId
                        "The Reference was physically deleted."
                        "handoff"

                let document = fixture.ReminderDocuments[reminderId]

                let stored () =
                    match document.Document with
                    | Some stored -> unbox<ReminderDto> stored
                    | None -> ReminderDto.Default

                let position (reminder: ReminderDto) =
                    match reminder.State with
                    | ReminderState.DirectoryVersionPhysicalDeletion state -> state.ReclaimPosition
                    | _ -> -1

                // Each delivery handles 100 positions of a 600-position walk and answers as the DirectoryVersion does.
                fixture.DirectoryVersionAnswers <-
                    fun reminder ->
                        let outcome: Grace.Actors.DirectoryVersion.ReclaimOutcome =
                            { Disposition = Grace.Actors.DirectoryVersion.BatchLimitReached; NextPosition = position reminder + 100 }

                        Error(Grace.Actors.DirectoryVersion.reclaimError outcome "deliver")

                let deliver () =
                    task {
                        let writes = document.Writes
                        let delivered = stored ()
                        fixture.ClearCalls()
                        let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"
                        return delivered, result, fixture.Calls, stored (), document.Writes - writes
                    }

                let! firstDelivered, firstResult, firstCalls, afterFirst, firstWrites = deliver ()
                do! fixture.Restart()
                let! _, _, secondCalls, afterSecond, secondWrites = deliver ()

                let requestAgain () =
                    Grace.Actors.DirectoryVersion.replaceReclaimAsync
                        reminderId
                        rootId
                        OwnerId.Empty
                        OrganizationId.Empty
                        repositoryId
                        "Accounting removed a late reference-root edge."
                        "accounting"

                fixture.AfterRemind <- requestAgain
                let! _, _, thirdCalls, afterThird, _ = deliver ()
                fixture.AfterRemind <- fun () -> Task.CompletedTask
                let! _, _, fourthCalls, _, _ = deliver ()

                Assert.Multiple(
                    Action(fun () ->
                        Assert.That(Result.isError firstResult, Is.True, "A reclaim that stops at its limit answers a retryable error")
                        Assert.That(firstCalls, Does.Contain "DirectoryVersion.ReceiveReminderAsync (position 0)", "The first delivery starts at 0")
                        Assert.That(position afterFirst, Is.EqualTo 100, "The deferral saves the next position")
                        Assert.That(firstWrites, Is.EqualTo 1, "in the one write the deferral already makes")
                        Assert.That(afterFirst.ReminderId, Is.EqualTo firstDelivered.ReminderId, "to the same reminder")
                        Assert.That(afterFirst.ReminderTime, Is.GreaterThan firstDelivered.ReminderTime, "which is due again later")

                        Assert.That(
                            secondCalls,
                            Does.Contain "DirectoryVersion.ReceiveReminderAsync (position 100)",
                            "After a restart the next delivery continues from the saved position"
                        )

                        Assert.That(position afterSecond, Is.EqualTo 200)
                        Assert.That(secondWrites, Is.EqualTo 1)
                        Assert.That(thirdCalls, Does.Contain "DirectoryVersion.ReceiveReminderAsync (position 200)")
                        Assert.That(position afterThird, Is.EqualTo 0, "A reclaim requested again during a delivery starts the walk over")
                        Assert.That(fourthCalls, Does.Contain "DirectoryVersion.ReceiveReminderAsync (position 0)", "and its next delivery reads from 0"))
                )
            })

/// Covers how ReminderService reads `grace__reminder__batch__size` from configuration (#1696), using in-memory values.
[<Parallelizable(ParallelScope.All)>]
type ReminderBatchSizeSetting() =

    /// Reads the batch size from a configuration that holds only the given value, under the key .NET configuration uses
    /// for the setting's environment variable name. A null value leaves the setting out.
    let readBatchSize (configured: string) =
        let settings = Dictionary<string, string>()

        if not (isNull configured) then
            settings.Add("grace:reminder:batch:size", configured)

        ConfigurationBuilder().AddInMemoryCollection(settings).Build()
        |> Grace.Server.ReminderService.getReminderBatchSize

    /// Unset or blank uses 1,000. A positive whole number is used as given.
    [<TestCase(null, 1000)>]
    [<TestCase("", 1000)>]
    [<TestCase("  ", 1000)>]
    [<TestCase("5", 5)>]
    [<TestCase(" 1 ", 1)>]
    [<TestCase("2500", 2500)>]
    member _.UsesTheConfiguredBatchSizeOrTheDefault(configured: string, expected: int) =
        match readBatchSize configured with
        | Ok batchSize -> Assert.That(batchSize, Is.EqualTo expected)
        | Error error -> Assert.Fail error

    /// Anything but a positive whole number is an error that names the setting.
    [<TestCase("0")>]
    [<TestCase("-5")>]
    [<TestCase("1.5")>]
    [<TestCase("1,000")>]
    [<TestCase("ten")>]
    [<TestCase("2147483648")>]
    member _.RejectsABatchSizeThatIsNotAPositiveWholeNumber(configured: string) =
        match readBatchSize configured with
        | Ok batchSize -> Assert.Fail $"'{configured}' was accepted as {batchSize}."
        | Error error -> Assert.That(error, Does.Contain "grace__reminder__batch__size")

/// Uses ordered synthetic Cosmos rows, with failures retained and successful rows removed.
module ReminderSweepTests =
    open Grace.Server.ReminderService

    /// Five failures at the front cannot consume the next pass. New writes wait behind the sweep boundary.
    [<TestCase(5, 7); TestCase(12, 1); TestCase(0, 6)>]
    let Issue1696Sweep (failures: int, ready: int) =
        task {
            let row (n: int) = ReminderValue(Id = $"id{n:D3}", Written = int64 (n / 10))
            let mutable rows = [ for n in 1 .. failures + ready -> row n ]
            let original = rows
            let attempted = ResizeArray<ReminderValue>()
            let mutable bounds = 0

            let read limit after upper =
                let eligible =
                    rows
                    |> List.filter (fun r ->
                        Option.forall (fun key -> position r > key) after
                        && Option.forall (fun key -> position r <= key) upper)

                let ordered =
                    if upper.IsNone then
                        bounds <- bounds + 1
                        List.rev eligible
                    else
                        eligible

                Task.FromResult(ordered |> List.truncate limit |> List.toArray)

            let attempt (batch: ReminderValue array) =
                Assert.That(batch.Length, Is.LessThanOrEqualTo 5)
                attempted.AddRange batch

                rows <-
                    rows
                    |> List.filter (fun item ->
                        List.contains item (List.take failures original)
                        || not (Array.contains item batch))

                Task.CompletedTask

            let mutable cursor = None

            for pass in 1 .. ((original.Length + 4) / 5) do
                let! next = runPass 5 cursor read attempt
                cursor <- next

                if pass = 1 then
                    rows <- rows @ [ row 99 ]

            Assert.That(attempted.ToArray(), Is.EqualTo(List.toArray original))
            Assert.That(bounds, Is.EqualTo 1)
            Assert.That(cursor.IsNone, Is.True)
            attempted.Clear()
            let expected = rows |> List.truncate 5 |> List.toArray
            let! _ = runPass 5 cursor read attempt
            Assert.That(bounds, Is.EqualTo 2)
            Assert.That(attempted.ToArray(), Is.EqualTo(expected))
        }

    /// An interrupted pass leaves its previous position intact. A fresh instance starts from the oldest row.
    [<Test>]
    let Issue1696InterruptedSweep () =
        task {
            let rows = [| for n in 1..3 -> ReminderValue(Id = string n, Written = 1L) |]

            let read limit after upper =
                match upper with
                | None -> Task.FromResult [| Array.last rows |]
                | Some _ ->
                    rows
                    |> Array.filter (fun row -> Option.forall (fun key -> position row > key) after)
                    |> Array.truncate limit
                    |> Task.FromResult

            let seen = ResizeArray<string>()

            let attempt (batch: ReminderValue array) =
                seen.Add(batch[0].Id)

                if seen.Count = 2 then
                    Task.FromException(InvalidOperationException("synthetic interruption"))
                else
                    Task.CompletedTask

            let! first = runPass 1 None read attempt

            try
                let! _ = runPass 1 first read attempt
                Assert.Fail "The interruption must reach the caller."
            with :? InvalidOperationException as error ->
                Assert.That(error.Message, Is.EqualTo "synthetic interruption")

            let! _ = runPass 1 first read attempt
            let! _ = runPass 1 None read attempt
            Assert.That(seen.ToArray(), Is.EqualTo [| "1"; "2"; "2"; "1" |])
        }
