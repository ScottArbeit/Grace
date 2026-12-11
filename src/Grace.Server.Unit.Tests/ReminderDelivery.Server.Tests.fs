namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.UploadSession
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

/// Drives ReminderService.deliverDueReminder against a real UploadSession grain and real Reminder grains over stored
/// documents, and records every call each grain receives, in order, with how many Reminder calls were still running
/// when the UploadSession grain was entered.
type ReminderDeliveryFixture() =

    let sessionKey = Guid.Parse("8d3c1f4e-6a2b-4c9d-8e7f-1a2b3c4d1276")
    let sessionGrainId = GrainId.Create(GrainType.Create("uploadsession"), GrainIdKeyExtensions.CreateGuidKey(sessionKey))
    let calls = ResizeArray<string>()
    let mutable reminderCallsRunning = 0
    let mutable whileSessionHandles: unit -> Task = fun () -> Task.CompletedTask
    let reminderDocuments = Dictionary<ReminderId, StoredGrainDocument<ReminderWrapper>>()
    let reminderGrains = Dictionary<ReminderId, Grace.Actors.Reminder.ReminderActor>()
    let reminderReads = Dictionary<ReminderId, int>()

    let sessionEvents =
        StoredGrainDocument<List<UploadSessionEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document)),
            (fun () -> List<UploadSessionEvent>())
        )

    let mutable sessionGrain = Unchecked.defaultof<Grace.Actors.UploadSession.UploadSessionActor>
    let factory = ref Unchecked.defaultof<IGrainFactory>

    let grainContext (grainId: GrainId) =
        ActorTestHarness.dispatchProxy<IGrainContext> (fun methodInfo _ ->
            match methodInfo.Name with
            | "get_GrainId" -> box grainId
            | name -> failwith $"Unexpected grain context call {name}.")

    let invoke (methodInfo: MethodInfo) (target: obj) (arguments: obj array) =
        try
            methodInfo.Invoke(target, arguments)
        with
        | :? TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException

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

            (grain.OnActivateAsync CancellationToken.None)
                .GetAwaiter()
                .GetResult()

            reminderGrains[reminderId] <- grain
            grain

    /// A Reminder grain reference that records each call and counts it as running until its task completes.
    let reminderReference (reminderId: ReminderId) =
        let context = grainContext (GrainId.Create(GrainType.Create("reminder"), GrainIdKeyExtensions.CreateGuidKey(reminderId)))

        ActorTestHarness.dispatchProxy<IGatedReminderActor> (fun methodInfo arguments ->
            if methodInfo.Name = "get_GrainContext" then
                box context
            else
                calls.Add($"Reminder.{methodInfo.Name}")

                Interlocked.Increment(&reminderCallsRunning)
                |> ignore

                let result = invoke methodInfo (reminderGrain reminderId) arguments

                match result with
                | :? Task as running ->
                    running.ContinueWith(
                        (fun (_: Task) ->
                            Interlocked.Decrement(&reminderCallsRunning)
                            |> ignore),
                        TaskContinuationOptions.ExecuteSynchronously
                    )
                    |> ignore
                | _ ->
                    Interlocked.Decrement(&reminderCallsRunning)
                    |> ignore

                result)

    /// The UploadSession grain reference: records each call, and for a delivery, how many Reminder calls were running.
    let sessionReference =
        let context = grainContext sessionGrainId

        ActorTestHarness.dispatchProxy<IRecordedUploadSessionActor> (fun methodInfo arguments ->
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
                else
                    failwith $"Unexpected grain {grainInterface.Name}.")

    let metadata correlationId =
        {
            Timestamp = SystemClock.Instance.GetCurrentInstant()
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

    /// The session the stored events hold.
    member _.StoredSession =
        match sessionEvents.Document with
        | Some document ->
            (ActorTestHarness.fromCosmosGrainDocument<List<UploadSessionEvent>> (unbox<string> document))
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

    /// Activates the real UploadSession grain and starts a session with no block intents, so its cleanup makes no
    /// blob request.
    member _.Start() =
        task {
            sessionGrain <- Grace.Actors.UploadSession.UploadSessionActor(sessionEvents.Activate())
            ActorTestHarness.attachGrain sessionGrain sessionGrainId factory.Value ignore
            do! sessionGrain.OnActivateAsync(CancellationToken.None)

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
            do!
                (reminderGrain reminder.ReminderId :> IReminderActor)
                    .Create
                    reminder
                    "store"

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
                let reminderDocument = fixture.ReminderDocuments[reminderId]
                let reminderWritesBefore = reminderDocument.Writes
                let reminderClearsBefore = reminderDocument.ClearAttempts
                let reminderReadsBefore = fixture.ReminderReads reminderId
                let sessionWritesBefore = fixture.SessionWrites
                fixture.ClearCalls()

                let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(sprintf "%A" result, Is.EqualTo(sprintf "%A" (Ok(): Result<unit, GraceError>)), "The session answers Ok")

                        Assert.That(
                            fixture.Calls,
                            Is.EqualTo [| "Reminder.Get"
                                          "UploadSession.ReceiveReminderAsync (Reminder calls running: 0)"
                                          "Reminder.DeleteIfUnchanged" |],
                            "Read the Reminder, hand it to the session with no Reminder call running, then delete it if unchanged"
                        )

                        Assert.That(reminderDocument.Writes - reminderWritesBefore, Is.Zero, "The delivery writes no Reminder")

                        Assert.That(
                            reminderDocument.ClearAttempts
                            - reminderClearsBefore,
                            Is.EqualTo 1,
                            "The delivery clears the Reminder once"
                        )

                        Assert.That(
                            fixture.ReminderReads reminderId
                            - reminderReadsBefore,
                            Is.Zero,
                            "The delivery reloads no Reminder"
                        )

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
                    Action (fun () ->
                        Assert.That(Result.isError result, Is.True, "The session refuses the cleanup")

                        Assert.That(
                            fixture.Calls,
                            Is.EqualTo [| "Reminder.Get"
                                          "UploadSession.ReceiveReminderAsync (Reminder calls running: 0)" |],
                            "Read the Reminder and hand it to the session; nothing deletes it"
                        )

                        Assert.That(reminderDocument.Document, Is.EqualTo storedBefore, "The Reminder stays stored, unchanged")
                        Assert.That(fixture.SessionWrites - sessionWritesBefore, Is.Zero, "The session writes nothing"))
                )
            })

    /// A Reminder for any other actor still goes through the Reminder grain's Remind, and is deleted when it answers Ok.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnotherActorsReminderStillGoesThroughRemind() =
        inActorContext (fun fixture ->
            task {
                // Remind answers Ok for an actor name it has no handler for, so no other grain is needed.
                let! reminderId =
                    fixture.StoreReminder(
                        ReminderDto.Create
                            "unhandled"
                            "unhandled/8d3c1f4e6a2b4c9d8e7f1a2b3c4d1276"
                            OwnerId.Empty
                            OrganizationId.Empty
                            RepositoryId.Empty
                            ReminderTypes.Maintenance
                            (SystemClock.Instance.GetCurrentInstant())
                            ReminderState.EmptyReminderState
                            "store"
                    )

                fixture.ClearCalls()
                let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(sprintf "%A" result, Is.EqualTo(sprintf "%A" (Ok(): Result<unit, GraceError>)), "Remind answers Ok")

                        Assert.That(
                            fixture.Calls,
                            Is.EqualTo [| "Reminder.Get"
                                          "Reminder.Remind"
                                          "Reminder.Delete" |],
                            "Read, Remind, then delete"
                        )

                        Assert.That(fixture.ReminderDocuments[reminderId].Document, Is.EqualTo(None: obj option), "The Reminder is deleted"))
                )
            })

    /// An operator reschedules the Reminder while the session is still handling its delivery: the reschedule deletes it
    /// and creates a replacement under the same id, due later, as `grace admin reminder reschedule` does. When the
    /// session then answers Ok, the delivery deletes nothing it didn't deliver, so the replacement stays stored.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReminderRescheduledWhileItsSessionHandlesItsDeliveryStaysStored() =
        inActorContext (fun fixture ->
            task {
                do! fixture.Start()
                let! reminderId = fixture.Abandon()
                let reminderDocument = fixture.ReminderDocuments[reminderId]

                let rescheduledTo =
                    SystemClock
                        .Instance
                        .GetCurrentInstant()
                        .Plus(Duration.FromHours 1.0)

                fixture.WhileSessionHandles <-
                    fun () ->
                        task {
                            match! Grace.Actors.Services.getReminderById reminderId "reschedule" with
                            | Some existing ->
                                let! _ = Grace.Actors.Services.deleteReminder reminderId "reschedule"
                                do! Grace.Actors.Services.createReminder { existing with ReminderTime = rescheduledTo; CorrelationId = "reschedule" }
                            | None -> failwith "The Reminder to reschedule was not found."
                        }
                        :> Task

                let reminderWritesBefore = reminderDocument.Writes
                let reminderClearsBefore = reminderDocument.ClearAttempts
                fixture.ClearCalls()
                let! result = Grace.Server.ReminderService.deliverDueReminder reminderId "deliver"

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(sprintf "%A" result, Is.EqualTo(sprintf "%A" (Ok(): Result<unit, GraceError>)), "The session answers Ok")

                        Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted, "The delivered cleanup ran")

                        Assert.That(
                            (reminderDocument.Writes - reminderWritesBefore,
                             reminderDocument.ClearAttempts
                             - reminderClearsBefore),
                            Is.EqualTo((1, 1)),
                            "Only the reschedule's own delete and write; the delivery clears nothing"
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
                        with
                        | ex -> return Choice2Of2 ex
                    }

                let deliveryCalls = fixture.Calls

                let! directDelete =
                    task {
                        try
                            let! deleted = fixture.Reminder(reminderId).DeleteIfUnchanged delivered "direct"
                            return Choice1Of2 deleted
                        with
                        | ex -> return Choice2Of2 ex
                    }

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(
                            (match delivery with
                             | Choice2Of2 _ -> true
                             | Choice1Of2 _ -> false),
                            Is.True,
                            $"The delivery surfaces the failed clear instead of answering {delivery}"
                        )

                        Assert.That(
                            deliveryCalls,
                            Is.EqualTo [| "Reminder.Get"
                                          "UploadSession.ReceiveReminderAsync (Reminder calls running: 0)"
                                          "Reminder.DeleteIfUnchanged" |],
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

                        Assert.That(fixture.StoredSession.LifecycleState, Is.EqualTo UploadSessionLifecycleState.StateDeleted, "The session cleanup itself ran"))
                )
            })
