namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.Visibility
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Reflection
open System.Text.Json
open System.Threading.Tasks

/// Covers the physical-deletion guard (#1162): a reminder erases an owner, organization, or repository only while the
/// deletion that scheduled it is the most recent delete-related event.
[<Parallelizable(ParallelScope.All)>]
type PhysicalDeletionGuardTests() =

    let metadata correlationId = EventMetadata.New correlationId "test"

    let owner event correlationId : Owner.OwnerEvent = { Event = event; Metadata = metadata correlationId }
    let organization event correlationId : Organization.OrganizationEvent = { Event = event; Metadata = metadata correlationId }
    let repository event correlationId : Repository.RepositoryEvent = { Event = event; Metadata = metadata correlationId }

    let ownerAllows events reminderCorrelationId =
        Grace.Actors.Types.PhysicalDeletionGuard.isCurrentDeletion Grace.Actors.Types.PhysicalDeletionGuard.ownerDeletionEvent events reminderCorrelationId

    let ownerDeleted correlationId = owner (Owner.OwnerEventType.LogicalDeleted(true, "test")) correlationId
    let ownerUndeleted correlationId = owner Owner.OwnerEventType.Undeleted correlationId
    let ownerCreated = owner (Owner.OwnerEventType.Created(Guid.NewGuid(), "owner")) "create"

    /// A reminder for the deletion that is still current erases, as today.
    [<Test>]
    member _.``a current deletion's reminder may erase``() = Assert.That(ownerAllows [ ownerCreated; ownerDeleted "delete" ] "delete", Is.True)

    /// Events after the deletion that aren't delete-related don't change the answer.
    [<Test>]
    member _.``an unrelated event after the deletion does not stop its reminder``() =
        let described = owner (Owner.OwnerEventType.DescriptionSet "later") "describe"

        Assert.That(
            ownerAllows
                [
                    ownerCreated
                    ownerDeleted "delete"
                    described
                ]
                "delete",
            Is.True
        )

    /// Delete, then undelete: the delete's reminder erases nothing.
    [<Test>]
    member _.``an undelete makes the earlier deletion's reminder a no-op``() =
        Assert.That(
            ownerAllows
                [
                    ownerCreated
                    ownerDeleted "delete"
                    ownerUndeleted "undelete"
                ]
                "delete",
            Is.False
        )

    /// Delete, undelete, delete again: only the second deletion's reminder may erase.
    [<Test>]
    member _.``a later deletion replaces an earlier deletion's reminder``() =
        let events =
            [
                ownerCreated
                ownerDeleted "first"
                ownerUndeleted "undelete"
                ownerDeleted "second"
            ]

        Assert.That(ownerAllows events "first", Is.False, "the first deletion's reminder")
        Assert.That(ownerAllows events "second", Is.True, "the second deletion's reminder")

    /// A reminder whose deletion was never recorded erases nothing.
    [<Test>]
    member _.``a reminder with no matching deletion is a no-op``() =
        Assert.That(ownerAllows [ ownerCreated ] "delete", Is.False, "no deletion at all")
        Assert.That(ownerAllows [ ownerCreated; ownerDeleted "other" ] "delete", Is.False, "a different deletion")

    /// After a physical deletion, no logical deletion is current.
    [<Test>]
    member _.``a physical deletion ends the logical deletion``() =
        let events =
            [
                ownerCreated
                ownerDeleted "delete"
                owner Owner.OwnerEventType.PhysicalDeleted "physical"
            ]

        Assert.That(ownerAllows events "delete", Is.False)

    /// The Organization classifier sees its deletes and undeletes.
    [<Test>]
    member _.``an organization undelete makes the earlier reminder a no-op``() =
        let isCurrent events =
            Grace.Actors.Types.PhysicalDeletionGuard.isCurrentDeletion Grace.Actors.Types.PhysicalDeletionGuard.organizationDeletionEvent events "delete"

        let deleted = organization (Organization.OrganizationEventType.LogicalDeleted(true, "test")) "delete"
        Assert.That(isCurrent [ deleted ], Is.True, "current deletion")

        Assert.That(
            isCurrent [ deleted
                        organization Organization.OrganizationEventType.Undeleted "undelete" ],
            Is.False,
            "after undelete"
        )

    /// The Repository classifier sees its deletes and undeletes.
    [<Test>]
    member _.``a repository undelete makes the earlier reminder a no-op``() =
        let isCurrent events =
            Grace.Actors.Types.PhysicalDeletionGuard.isCurrentDeletion Grace.Actors.Types.PhysicalDeletionGuard.repositoryDeletionEvent events "delete"

        let deleted = repository (Repository.RepositoryEventType.LogicalDeleted(true, "test")) "delete"
        Assert.That(isCurrent [ deleted ], Is.True, "current deletion")

        Assert.That(
            isCurrent [ deleted
                        repository Repository.RepositoryEventType.Undeleted "undelete" ],
            Is.False,
            "after undelete"
        )

    /// #1220: the reminder ID and deadline a LogicalDeleted records survive the Repository actor's stored state, written
    /// and read back through the Cosmos serializer and grain document Grace's grain storage is configured with. A
    /// LogicalDeleted stored without them reads back as not recorded.
    [<Test>]
    member _.``a repository deletion's recorded reminder and deadline survive grain storage``() =
        let reminderId = Guid.NewGuid()
        let deadline = Instant.FromUnixTimeTicks(17_650_000_001_234_567L)
        let recorded = repository (Repository.RepositoryEventType.LogicalDeleted(true, "recorded")) "recorded-delete"
        Grace.Actors.Repository.recordPhysicalDeletion recorded.Metadata reminderId deadline
        let legacy = repository (Repository.RepositoryEventType.LogicalDeleted(false, "legacy")) "legacy-delete"

        let stored = Grace.Server.Tests.ActorTestHarness.toCosmosGrainDocument (List<Repository.RepositoryEvent>([ recorded; legacy ]))

        let loaded = Grace.Server.Tests.ActorTestHarness.fromCosmosGrainDocument<List<Repository.RepositoryEvent>> stored

        let property (repositoryEvent: Repository.RepositoryEvent) key =
            match repositoryEvent.Metadata.Properties.TryGetValue key with
            | true, value -> Some value
            | false, _ -> None

        let recordedKeys =
            [
                Grace.Actors.Repository.PhysicalDeletionReminderIdProperty
                Grace.Actors.Repository.PhysicalDeletionDeadlineProperty
            ]

        Assert.Multiple (fun () ->
            Assert.That(loaded.Count, Is.EqualTo 2, "Both events load.")
            Assert.That(loaded[0].Event, Is.EqualTo(Repository.RepositoryEventType.LogicalDeleted(true, "recorded")), "The recorded event's case.")
            Assert.That(loaded[0].Metadata.CorrelationId, Is.EqualTo "recorded-delete", "The recorded event's correlation.")

            for key in recordedKeys do
                Assert.That(property loaded[0] key, Is.EqualTo(property recorded key), $"{key} survives.")
                Assert.That(property loaded[0] key, Is.Not.EqualTo None, $"{key} is stored.")

            Assert.That(
                Grace.Actors.Repository.recordedPhysicalDeletion loaded[0].Metadata,
                Is.EqualTo(Grace.Actors.Repository.Recorded(reminderId, deadline)),
                "The loaded event reads back the same reminder and deadline."
            )

            Assert.That(loaded[1].Event, Is.EqualTo(Repository.RepositoryEventType.LogicalDeleted(false, "legacy")), "The legacy event's case.")
            Assert.That(loaded[1].Metadata.CorrelationId, Is.EqualTo "legacy-delete", "The legacy event's correlation.")

            for key in recordedKeys do
                Assert.That(property loaded[1] key, Is.EqualTo None, $"The legacy event has no {key}.")

            Assert.That(
                Grace.Actors.Repository.recordedPhysicalDeletion loaded[1].Metadata,
                Is.EqualTo Grace.Actors.Repository.NotRecorded,
                "The legacy event reads back as not recorded."
            ))

/// Counts the deactivations a directly constructed grain asks Orleans for.
type PhysicalDeletionTestDeactivations() =
    /// The number of times the grain asked to deactivate.
    member val Requests = 0 with get, set

/// Stands in for Orleans' grain context and runtime, so a directly constructed grain has a real identity and its
/// deactivation requests are recorded instead of acted on.
type PhysicalDeletionTestGrainProxy() =
    inherit DispatchProxy()

    member val GrainId = GrainId.Create(GrainType.Create("grace-test"), GrainIdKeyExtensions.CreateGuidKey(Guid.Empty)) with get, set

    member val Deactivations = PhysicalDeletionTestDeactivations() with get, set

    override this.Invoke(methodInfo, _arguments) =
        match methodInfo.Name with
        | "get_GrainId" -> box this.GrainId
        | "DeactivateOnIdle"
        | "Deactivate" ->
            this.Deactivations.Requests <- this.Deactivations.Requests + 1
            null
        | _ when methodInfo.ReturnType = typeof<Void> -> null
        | _ when methodInfo.ReturnType.IsValueType -> Activator.CreateInstance(methodInfo.ReturnType)
        | _ -> null

/// An actor's event list over scripted durable storage: writes can be made to fail, and writes and clears are counted.
type PhysicalDeletionTestState<'TEvent>(durable: seq<'TEvent>, failWrites: bool) =
    let durableEvents = List<'TEvent>(durable)
    let mutable activationEvents = List<'TEvent>(durableEvents)
    let mutable clearCount = 0
    let mutable writeCount = 0

    /// Simulates storage committing a clear and losing its reply.
    member val LoseClearReply = false with get, set

    /// Fails every write from now on, before it reaches storage.
    member val FailWrites = failWrites with get, set

    /// Simulates storage committing a write and losing its reply.
    member val LoseWriteReply = false with get, set

    /// The number of times the actor asked storage to write its state.
    member _.WriteCount = writeCount

    /// The number of times the actor cleared its state.
    member _.ClearCount = clearCount

    /// A copy of what storage holds.
    member _.DurableEvents = List<'TEvent>(durableEvents)

    /// The state a new activation loads from what storage holds.
    member _.Reactivated() = PhysicalDeletionTestState<'TEvent>(durableEvents, false)

    interface IPersistentState<List<'TEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = durableEvents.Count > 0

        member _.ReadStateAsync() =
            activationEvents <- List<'TEvent>(durableEvents)
            Task.CompletedTask

        member this.WriteStateAsync() =
            writeCount <- writeCount + 1

            if this.FailWrites then
                Task.FromException(InvalidOperationException("simulated event write failure"))
            else
                durableEvents.Clear()
                durableEvents.AddRange activationEvents

                if this.LoseWriteReply then
                    Task.FromException(TimeoutException("lost write reply"))
                else
                    Task.CompletedTask

        member this.ClearStateAsync() =
            clearCount <- clearCount + 1
            durableEvents.Clear()

            if this.LoseClearReply then
                Task.FromException(TimeoutException("lost clear reply"))
            else
                activationEvents.Clear()
                Task.CompletedTask

/// One actor kind under test: how to build it over a state and what its delete-related events and reminder look like.
type PhysicalDeletionTestKind<'TEvent> =
    {
        Name: string
        Create: PhysicalDeletionTestState<'TEvent> -> Grain
        Stored: 'TEvent
        LogicalDeleted: CorrelationId -> 'TEvent
        Undeleted: CorrelationId -> 'TEvent
        ReminderState: CorrelationId -> ReminderState
        /// Reports whether storage holds what this actor's physical deletion leaves.
        Erased: PhysicalDeletionTestState<'TEvent> -> bool
        /// Puts a deleted-state entry for the actor's ID in this process's cache, as a delete or undelete check would.
        CacheDeletedState: Guid -> string -> unit
        /// Reads the deleted-state entry for the actor's ID from this process's cache.
        CachedDeletedState: Guid -> string option
    }

/// A reminder grain a test stands in for: the Reminder actor's contract, plus the grain context Orleans reads its ID from.
type IPhysicalDeletionTestReminder =
    inherit IReminderActor
    inherit IGrainBase

/// The reminders a directly constructed actor stored through the fake grain factory, by reminder ID.
type PhysicalDeletionTestReminders() =
    /// What the Reminder actors hold, by reminder ID.
    member val Stored = Dictionary<Guid, ReminderDto>()

/// Stands in for one Reminder grain: Create overwrites its record, and GetOrAdd keeps the first one.
type PhysicalDeletionTestReminderProxy() =
    inherit DispatchProxy()

    member val ReminderId = Guid.Empty with get, set

    member val Reminders = PhysicalDeletionTestReminders() with get, set

    override this.Invoke(methodInfo, arguments) =
        match methodInfo.Name with
        | "get_GrainContext" ->
            let context = DispatchProxy.Create<IGrainContext, PhysicalDeletionTestGrainProxy>()

            (context :?> PhysicalDeletionTestGrainProxy).GrainId <- GrainId.Create(
                GrainType.Create("grace-test-reminder"),
                GrainIdKeyExtensions.CreateGuidKey(this.ReminderId)
            )

            box context
        | "Create" ->
            this.Reminders.Stored[ this.ReminderId ] <- arguments[0] :?> ReminderDto
            box Task.CompletedTask
        | "GetOrAdd" ->
            if not (this.Reminders.Stored.ContainsKey this.ReminderId) then
                this.Reminders.Stored[ this.ReminderId ] <- arguments[0] :?> ReminderDto

            box (Task.FromResult this.Reminders.Stored[this.ReminderId])
        | name -> failwith $"The test reminder doesn't implement {name}."

/// A RepositoryName grain a test stands in for: the actor's contract, plus the grain context Orleans reads its ID from.
type IPhysicalDeletionTestRepositoryName =
    inherit IRepositoryNameActor
    inherit IGrainBase

/// Stands in for one RepositoryName grain: an erase releasing the repository's name clears it, and nothing else is used.
type PhysicalDeletionTestRepositoryNameProxy() =
    inherit DispatchProxy()

    member val Key = String.Empty with get, set

    /// The grain keys of the names an erase cleared, in order.
    member val Cleared = List<string>() with get, set

    override this.Invoke(methodInfo, _arguments) =
        match methodInfo.Name with
        | "get_GrainContext" ->
            let context = DispatchProxy.Create<IGrainContext, PhysicalDeletionTestGrainProxy>()

            (context :?> PhysicalDeletionTestGrainProxy).GrainId <- GrainId.Create(GrainType.Create("grace-test-repository-name"), IdSpan.Create(this.Key))

            box context
        | "ClearRepositoryId" ->
            this.Cleared.Add this.Key
            box Task.CompletedTask
        | name -> failwith $"The test repository name doesn't implement {name}."

/// Stands in for Orleans' grain factory: it hands out the directly constructed actors it holds by key, test Reminder
/// grains that share one store, and test RepositoryName grains.
type PhysicalDeletionTestGrainFactoryProxy() =
    inherit DispatchProxy()

    member val Reminders = PhysicalDeletionTestReminders() with get, set

    /// The grain keys of the repository names erases cleared, in order.
    member val ClearedRepositoryNames = List<string>() with get, set

    /// Supplies one BranchName actor per Orleans key for Branch deletion cases.
    member val BranchName: string -> IBranchNameActor = fun key -> failwith key with get, set

    /// Directly constructed actors, by grain key.
    member val Grains = Dictionary<Guid, Grain>() with get, set

    override this.Invoke(methodInfo, arguments) =
        match methodInfo.Name, arguments with
        | "GetGrain", [| :? string as key; _ |] when
            methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IBranchNameActor>
            ->
            box (this.BranchName key)
        | "GetGrain", [| :? Guid as key; _ |] when
            methodInfo.IsGenericMethod
            && this.Grains.ContainsKey key
            && (Array.head (methodInfo.GetGenericArguments()))
                .IsInstanceOfType this.Grains[key]
            ->
            box this.Grains[key]
        | "GetGrain", [| :? Guid as reminderId; _ |] when
            methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IReminderActor>
            ->
            let reminder = DispatchProxy.Create<IPhysicalDeletionTestReminder, PhysicalDeletionTestReminderProxy>()
            (reminder :?> PhysicalDeletionTestReminderProxy).ReminderId <- reminderId
            (reminder :?> PhysicalDeletionTestReminderProxy).Reminders <- this.Reminders
            box reminder
        | "GetGrain", [| :? string as key; _ |] when
            methodInfo.IsGenericMethod
            && methodInfo.GetGenericArguments()[0] = typeof<IRepositoryNameActor>
            ->
            let repositoryName = DispatchProxy.Create<IPhysicalDeletionTestRepositoryName, PhysicalDeletionTestRepositoryNameProxy>()
            (repositoryName :?> PhysicalDeletionTestRepositoryNameProxy).Key <- key
            (repositoryName :?> PhysicalDeletionTestRepositoryNameProxy).Cleared <- this.ClearedRepositoryNames
            box repositoryName
        | name, _ -> failwith $"The test grain factory doesn't implement {name} for these arguments."

/// Runs #1162's failed-write cases through the real Owner, Organization and Repository actors, inside a child process of
/// this test assembly (see Program.fs). Building those actors loads Grace.Actors' process-wide context, which reads
/// Grace.Shared's Azure settings once per process, so it must not happen in the process that runs the other tests.
module PhysicalDeletionActorChild =

    /// The first argument that sends Program.main here.
    [<Literal>]
    let Command = "physical-deletion-actor"

    /// The scenario where the delete's LogicalDeleted write fails.
    [<Literal>]
    let FailedDeleteWrite = "failed-delete-write"

    /// The scenario where the deletion is stored and current.
    [<Literal>]
    let StoredDelete = "stored-delete"

    /// The scenario where deleted state is cached before each delete, undelete and erase.
    [<Literal>]
    let CacheFollowsDeletedState = "cache-follows-deleted-state"

    /// The scenario where a repository delete with Force runs with a live-branch query available, and opens none (#1220).
    [<Literal>]
    let ForceDeleteSkipsLiveBranchRead = "force-delete-skips-live-branch-read"

    /// The scenario where a delete without Force reads a live Branch on the query's second page (#1220).
    [<Literal>]
    let LiveBranchOnSecondPage = "live-branch-on-second-page"

    /// The scenario where a delete without Force reads two empty pages and the query completes (#1220).
    [<Literal>]
    let EmptyPagesThenComplete = "empty-pages-then-complete"

    /// The scenario where a committed deletion's reminder is delivered before its recovery deadline (#1220).
    [<Literal>]
    let DeliveredBeforeDeadline = "delivered-before-deadline"

    /// The scenario where a committed deletion's reminder is delivered once its recorded deadline has passed (#1220).
    [<Literal>]
    let DeliveredAfterDeadline = "delivered-after-deadline"

    /// The scenario where a replaced deletion's reminder and the current one's are delivered after their deadlines (#1220).
    [<Literal>]
    let ReplacedDeletionAfterDeadline = "replaced-deletion-after-deadline"

    /// The scenario where a delete's event write fails after its reminder is stored, and the retried delete commits (#1220).
    [<Literal>]
    let FailedWriteThenRetry = "failed-write-then-retry"

    /// The scenario where a reminder is delivered for a LogicalDeleted stored before reminders were recorded (#1220).
    [<Literal>]
    let LegacyDeletionErases = "legacy-deletion-erases"

    /// The scenario where a repository with a live Branch, its Save, and a deleted Branch is deleted with Force, then
    /// undeleted (#1220).
    [<Literal>]
    let UndeleteRestoresBranches = "undelete-restores-branches"

    /// The scenario where a permanently deleted repository's ID is refused, its names are free, and Get finds nothing (#1319).
    [<Literal>]
    let RetiredId = "retired-id"

    /// The scenario where the write that keeps the small record commits and its reply is lost (#1319).
    [<Literal>]
    let RetiredIdLostWrite = "retired-id-lost-write"

    /// The scenario where the write that keeps the small record fails, and the reminder is delivered again (#1319).
    [<Literal>]
    let RetiredIdFailedWrite = "retired-id-failed-write"

    /// The scenario where the DeletePhysical command, not a reminder, erases the repository (#1319).
    [<Literal>]
    let RetiredIdByCommand = "retired-id-by-command"

    /// The scenario where the name uniqueness query meets a small record and a logically deleted repository (#1319).
    [<Literal>]
    let RetiredIdNameCheck = "retired-id-name-check"

    let private metadata correlationId = EventMetadata.New correlationId "test"

    /// Reports whether storage holds only the small record a permanently deleted repository keeps (#1319). Every field
    /// except the IDs and the cutoff must hold a neutral value.
    let private onlySmallRecordKept (state: PhysicalDeletionTestState<Repository.RepositoryEvent>) =
        let neutral (repositoryEvent: Repository.RepositoryEvent) =
            repositoryEvent.Metadata.CorrelationId = String.Empty
            && repositoryEvent.Metadata.Principal = String.Empty
            && repositoryEvent.Metadata.ClientType.IsNone
            && repositoryEvent.Metadata.Properties.Count = 0

        let noTime (repositoryEvent: Repository.RepositoryEvent) = repositoryEvent.Metadata.Timestamp = Grace.Shared.Constants.DefaultTimestamp

        state.ClearCount = 0
        && Seq.forall neutral state.DurableEvents
        && (match List.ofSeq state.DurableEvents with
            | [ { Event = Repository.RepositoryEventType.Created (name, _, _, _, provider) } as created
                { Event = Repository.RepositoryEventType.LogicalDeleted (_, reason) } as deleted
                { Event = Repository.RepositoryEventType.PhysicalDeletionStarted } ] ->
                name = String.Empty
                && provider = ObjectStorageProvider.Unknown
                && reason = String.Empty
                && noTime created
                && noTime deleted
            | _ -> false)

    /// Reports whether an owner's or organization's record was cleared once and storage holds nothing.
    let private recordCleared (state: PhysicalDeletionTestState<'TEvent>) =
        state.ClearCount = 1
        && state.DurableEvents.Count = 0

    let private owner: PhysicalDeletionTestKind<Owner.OwnerEvent> =
        {
            Name = "owner"
            Create = fun state -> Grace.Actors.Owner.OwnerActor(state) :> Grain
            Stored = { Event = Owner.OwnerEventType.DescriptionSet "kept"; Metadata = metadata "stored" }
            LogicalDeleted = fun correlationId -> { Event = Owner.OwnerEventType.LogicalDeleted(true, "test"); Metadata = metadata correlationId }
            Undeleted = fun correlationId -> { Event = Owner.OwnerEventType.Undeleted; Metadata = metadata correlationId }
            CacheDeletedState = fun id value -> memoryCache.CreateDeletedOwnerIdEntry id value
            CachedDeletedState = fun id -> memoryCache.GetDeletedOwnerIdEntry id
            ReminderState = fun correlationId -> ReminderState.OwnerPhysicalDeletion { DeleteReason = "test"; CorrelationId = correlationId }
            Erased = recordCleared
        }

    let private organization: PhysicalDeletionTestKind<Organization.OrganizationEvent> =
        {
            Name = "organization"
            Create = fun state -> Grace.Actors.Organization.OrganizationActor(state) :> Grain
            Stored = { Event = Organization.OrganizationEventType.DescriptionSet "kept"; Metadata = metadata "stored" }
            LogicalDeleted = fun correlationId -> { Event = Organization.OrganizationEventType.LogicalDeleted(true, "test"); Metadata = metadata correlationId }
            Undeleted = fun correlationId -> { Event = Organization.OrganizationEventType.Undeleted; Metadata = metadata correlationId }
            CacheDeletedState = fun id value -> memoryCache.CreateDeletedOrganizationIdEntry id value
            CachedDeletedState = fun id -> memoryCache.GetDeletedOrganizationIdEntry id
            ReminderState = fun correlationId -> ReminderState.OrganizationPhysicalDeletion { DeleteReason = "test"; CorrelationId = correlationId }
            Erased = recordCleared
        }

    let private repository: PhysicalDeletionTestKind<Repository.RepositoryEvent> =
        {
            Name = "repository"
            Create = fun state -> Grace.Actors.Repository.RepositoryActor(state, null) :> Grain
            Stored = { Event = Repository.RepositoryEventType.DescriptionSet "kept"; Metadata = metadata "stored" }
            LogicalDeleted = fun correlationId -> { Event = Repository.RepositoryEventType.LogicalDeleted(true, "test"); Metadata = metadata correlationId }
            Undeleted = fun correlationId -> { Event = Repository.RepositoryEventType.Undeleted; Metadata = metadata correlationId }
            CacheDeletedState = fun id value -> memoryCache.CreateDeletedRepositoryIdEntry id value
            CachedDeletedState = fun id -> memoryCache.GetDeletedRepositoryIdEntry id
            ReminderState = fun correlationId -> ReminderState.RepositoryPhysicalDeletion { DeleteReason = "test"; CorrelationId = correlationId }
            Erased = onlySmallRecordKept
        }

    /// Gives a directly constructed actor a real grain identity with `key`, and returns what records its deactivation
    /// requests.
    let private attach (actor: Grain) (key: Guid) =
        let deactivations = PhysicalDeletionTestDeactivations()
        let grainId = GrainId.Create(GrainType.Create("grace-test"), GrainIdKeyExtensions.CreateGuidKey(key))

        let context = DispatchProxy.Create<IGrainContext, PhysicalDeletionTestGrainProxy>()
        (context :?> PhysicalDeletionTestGrainProxy).GrainId <- grainId
        (context :?> PhysicalDeletionTestGrainProxy).Deactivations <- deactivations

        let runtime = DispatchProxy.Create<IGrainRuntime, PhysicalDeletionTestGrainProxy>()
        (runtime :?> PhysicalDeletionTestGrainProxy).Deactivations <- deactivations

        let flags =
            BindingFlags.Instance
            ||| BindingFlags.Public
            ||| BindingFlags.NonPublic

        typeof<Grain>
            .GetProperty("GrainContext", flags)
            .SetValue(actor, context)

        typeof<Grain>
            .GetField("<Runtime>k__BackingField", flags)
            .SetValue(actor, runtime)

        deactivations

    /// Builds the actor over `state` with a real grain identity, and returns what records its deactivation requests.
    let private activate (kind: PhysicalDeletionTestKind<'TEvent>) (state: PhysicalDeletionTestState<'TEvent>) =
        let actor = kind.Create state
        let key = Guid.NewGuid()
        let deactivations = attach actor key
        actor, deactivations, key

    /// Applies one event through the actor's own ApplyEvent, the step every command ends with. It is private to the
    /// actor, so the test reaches it by reflection instead of rebuilding the command path's Cosmos and Orleans calls.
    let private applyEventAsync (actor: Grain) (event: 'TEvent) =
        let applyEvent =
            actor
                .GetType()
                .GetMethod(
                    "ApplyEvent",
                    BindingFlags.Instance
                    ||| BindingFlags.Public
                    ||| BindingFlags.NonPublic
                )

        applyEvent.Invoke(actor, [| box event |]) :?> Task

    /// Delivers a physical-deletion reminder to the actor, and fails if the actor doesn't answer Ok.
    let private deliverAsync (kind: PhysicalDeletionTestKind<'TEvent>) (actor: Grain) (deleteCorrelationId: CorrelationId) =
        task {
            let reminder =
                { ReminderDto.Default with
                    ReminderType = ReminderTypes.PhysicalDeletion
                    ReminderTime = Instant.FromUtc(2026, 12, 10, 0, 0)
                    CorrelationId = deleteCorrelationId
                    State = kind.ReminderState deleteCorrelationId
                }

            match! (box actor :?> IGraceReminderWithGuidKey)
                .ReceiveReminderAsync reminder
                with
            | Ok () -> ()
            | Error error -> failwith $"{kind.Name}: the reminder failed: {error.Error}"
        }

    /// A delete whose LogicalDeleted write fails, then its reminder. Orleans sends a message to a new activation, which
    /// loads storage, once the current one has asked to deactivate, so the reminder goes to the same activation unless
    /// it retired, otherwise to a new one. Returns whether it retired, the clears, and whether storage kept its event.
    let private failedDeleteWriteAsync (kind: PhysicalDeletionTestKind<'TEvent>) =
        task {
            let state = PhysicalDeletionTestState<'TEvent>([ kind.Stored ], true)
            let actor, deactivations, _ = activate kind state

            do! applyEventAsync actor (kind.LogicalDeleted "delete")

            let retired = deactivations.Requests > 0
            let receivingState = if retired then state.Reactivated() else state

            let receiver =
                if retired then
                    let reactivated, _, _ = activate kind receivingState
                    reactivated
                else
                    actor

            do! deliverAsync kind receiver "delete"

            return retired, receivingState.ClearCount, (List.ofSeq receivingState.DurableEvents = [ kind.Stored ])
        }

    /// A stored, current deletion's reminder, delivered to the live activation.
    let private storedDeleteAsync (kind: PhysicalDeletionTestKind<'TEvent>) =
        task {
            let state =
                PhysicalDeletionTestState<'TEvent>(
                    [
                        kind.Stored
                        kind.LogicalDeleted "delete"
                    ],
                    false
                )

            let actor, deactivations, _ = activate kind state

            do! deliverAsync kind actor "delete"

            return deactivations.Requests > 0, kind.Erased state
        }

    /// Delete, undelete, delete again and erase through the real actor, each with a stale deleted-state entry cached
    /// first, as the route's own check leaves one. After each applied change the entry must be gone, so the next delete
    /// or undelete check asks the actor. Returns whether the entry was gone after the delete, undelete and erase.
    let private cacheFollowsDeletedStateAsync (kind: PhysicalDeletionTestKind<'TEvent>) =
        task {
            let state = PhysicalDeletionTestState<'TEvent>([ kind.Stored ], false)
            let actor, _, key = activate kind state

            // "Not deleted", cached by the delete route's check before the delete runs.
            kind.CacheDeletedState key MemoryCache.Exists
            do! applyEventAsync actor (kind.LogicalDeleted "delete")
            let goneAfterDelete = (kind.CachedDeletedState key).IsNone

            // "Deleted", cached by the undelete route's check before the undelete runs.
            kind.CacheDeletedState key MemoryCache.DoesNotExist
            do! applyEventAsync actor (kind.Undeleted "undelete")
            let goneAfterUndelete = (kind.CachedDeletedState key).IsNone

            do! applyEventAsync actor (kind.LogicalDeleted "delete-again")
            kind.CacheDeletedState key MemoryCache.DoesNotExist
            do! deliverAsync kind actor "delete-again"

            let goneAfterErase =
                kind.Erased state
                && (kind.CachedDeletedState key).IsNone

            return goneAfterDelete, goneAfterUndelete, goneAfterErase
        }

    /// Points the actors' grain factory at the given actors by key and at test Reminder grains, and returns what the
    /// Reminder grains store.
    let private installTestGrains (grains: (Guid * Grain) list) =
        let reminders = PhysicalDeletionTestReminders()
        let factory = DispatchProxy.Create<IGrainFactory, PhysicalDeletionTestGrainFactoryProxy>()
        (factory :?> PhysicalDeletionTestGrainFactoryProxy).Reminders <- reminders

        for key, grain in grains do
            (factory :?> PhysicalDeletionTestGrainFactoryProxy).Grains[ key ] <- grain

        Grace.Actors.Context.setOrleansClient factory
        reminders

    /// Points the actors' grain factory at test Reminder grains, and returns what they store.
    let private installTestReminders () = installTestGrains []

    /// A repository's stored Created event in an owner and organization, so the actor's state says the repository exists.
    let private repositoryCreatedIn (ownerId: Guid) (organizationId: Guid) (repositoryId: Guid) : Repository.RepositoryEvent =
        {
            Event = Repository.RepositoryEventType.Created("deletion-test", repositoryId, ownerId, organizationId, ObjectStorageProvider.AzureBlobStorage)
            Metadata = metadata "create"
        }

    /// A repository's stored Created event, so the actor's state says the repository exists.
    let private repositoryCreated (repositoryId: Guid) = repositoryCreatedIn (Guid.NewGuid()) (Guid.NewGuid()) repositoryId

    /// Builds a Repository actor over `state` and loads it, as Orleans does when it activates the grain.
    let private activateRepositoryAsync (state: PhysicalDeletionTestState<Repository.RepositoryEvent>) =
        task {
            let actor, _, _ = activate repository state
            do! actor.OnActivateAsync(Threading.CancellationToken.None)
            return actor
        }

    /// Sends DeleteLogical through the actor's own Handle, the call the delete route makes, and reports whether it was Ok.
    let private handleDeleteWithAsync (actor: Grain) (force: bool) (eventMetadata: EventMetadata) =
        task {
            try
                match! (box actor :?> IRepositoryActor).Handle (Repository.RepositoryCommand.DeleteLogical(force, "test")) eventMetadata with
                | Ok _ -> return true
                | Error _ -> return false
            with
            | _ -> return false
        }

    /// Sends DeleteLogical through the actor's own Handle with new metadata for `correlationId`.
    let private handleDeleteAsync (actor: Grain) (force: bool) (correlationId: CorrelationId) = handleDeleteWithAsync actor force (metadata correlationId)

    /// Counts the stored LogicalDeleted events.
    let private logicalDeletes (events: seq<Repository.RepositoryEvent>) =
        events
        |> Seq.filter (fun repositoryEvent ->
            match repositoryEvent.Event with
            | Repository.RepositoryEventType.LogicalDeleted _ -> true
            | _ -> false)
        |> Seq.length

    /// The last stored LogicalDeleted event.
    let private committedDeletion (events: seq<Repository.RepositoryEvent>) =
        events
        |> Seq.filter (fun repositoryEvent ->
            match repositoryEvent.Event with
            | Repository.RepositoryEventType.LogicalDeleted _ -> true
            | _ -> false)
        |> Seq.tryLast

    /// The reminder and deadline the committed LogicalDeleted recorded, if it recorded them.
    let private recordedReminder (events: seq<Repository.RepositoryEvent>) =
        match committedDeletion events with
        | Some committed ->
            match Grace.Actors.Repository.recordedPhysicalDeletion committed.Metadata with
            | Grace.Actors.Repository.Recorded (reminderId, deadline) -> Some(committed, reminderId, deadline)
            | _ -> None
        | None -> None

    /// Delivers a stored reminder to the Repository actor, as the Reminder actor does, and reports whether it answered Ok.
    let private deliverStoredAsync (actor: Grain) (reminder: ReminderDto) =
        task {
            match! (box actor :?> IGraceReminderWithGuidKey)
                .ReceiveReminderAsync reminder
                with
            | Ok () -> return true
            | Error _ -> return false
        }

    /// A delete with Force, then its committed reminder delivered right away, before its recovery deadline. Returns what
    /// the delivery answered and what it changed.
    let private deliveredBeforeDeadlineAsync () =
        task {
            let reminders = installTestReminders ()
            let state = PhysicalDeletionTestState<Repository.RepositoryEvent>([ repositoryCreated (Guid.NewGuid()) ], false)
            let! actor = activateRepositoryAsync state
            let! deleted = handleDeleteAsync actor true "delete"
            let eventsBefore = state.DurableEvents.Count
            let remindersBefore = reminders.Stored.Count

            let armedReminder =
                match recordedReminder state.DurableEvents with
                | Some (_, reminderId, _) when reminders.Stored.ContainsKey reminderId -> Some reminders.Stored[reminderId]
                | _ -> None

            let! answeredOk =
                match armedReminder with
                | Some armed -> deliverStoredAsync actor armed
                | None -> Task.FromResult true

            return
                $"deleted={deleted} armed={armedReminder.IsSome} answeredOk={answeredOk} erased={onlySmallRecordKept state} "
                + $"eventsUnchanged={state.DurableEvents.Count = eventsBefore} remindersUnchanged={reminders.Stored.Count = remindersBefore}"
        }

    /// A repository with no recovery period, deleted with Force, then its committed reminder delivered once its recorded
    /// deadline has passed. Returns what the delivery answered and what it changed.
    let private deliveredAfterDeadlineAsync () =
        task {
            let reminders = installTestReminders ()

            let state =
                PhysicalDeletionTestState<Repository.RepositoryEvent>(
                    [
                        repositoryCreated (Guid.NewGuid())
                        { Event = Repository.RepositoryEventType.LogicalDeleteDaysSet 0.0f; Metadata = metadata "no-recovery-period" }
                    ],
                    false
                )

            let! actor = activateRepositoryAsync state
            let! deleted = handleDeleteAsync actor true "delete"
            let remindersBefore = reminders.Stored.Count

            let armedReminder =
                match recordedReminder state.DurableEvents with
                | Some (committed, reminderId, deadline) when reminders.Stored.ContainsKey reminderId -> Some(committed, reminders.Stored[reminderId], deadline)
                | _ -> None

            // The reminder is due at the deadline the committed deletion recorded, its own time with no recovery period.
            let deadlineAtDelete, due =
                match armedReminder with
                | Some (committed, armed, deadline) ->
                    (deadline = committed.Metadata.Timestamp
                     && armed.ReminderTime = deadline),
                    deadline
                    <= Grace.Shared.Utilities.getCurrentInstant ()
                | None -> false, false

            let! answeredOk =
                match armedReminder with
                | Some (_, armed, _) -> deliverStoredAsync actor armed
                | None -> Task.FromResult false

            return
                $"deleted={deleted} armed={armedReminder.IsSome} deadlineAtDelete={deadlineAtDelete} due={due} answeredOk={answeredOk} "
                + $"erased={onlySmallRecordKept state} remindersUnchanged={reminders.Stored.Count = remindersBefore}"
        }

    /// Sends a command through the actor's own Handle with new metadata for `correlationId`, and reports whether it was Ok.
    let private handleCommandAsync (actor: Grain) (command: Repository.RepositoryCommand) (correlationId: CorrelationId) =
        task {
            match! (box actor :?> IRepositoryActor).Handle command (metadata correlationId) with
            | Ok _ -> return true
            | Error _ -> return false
        }

    /// A repository set to no recovery period through its own command, deleted with Force, undeleted, and deleted again,
    /// so both deletions' reminders are past their recorded deadlines. Each guard gets its own delivery that only it
    /// stops: the first deletion's reminder after the undelete (only the current-deletion check stops it, since that
    /// deletion's record still names it), and, after the second delete, a reminder for the current deletion with another
    /// ID, as a failed attempt's would have (only the recorded-ID check stops it). Then the replaced deletion's reminder,
    /// then the current one's. Returns what each delivery answered and what it changed.
    let private replacedDeletionAfterDeadlineAsync () =
        task {
            let reminders = installTestReminders ()
            let state = PhysicalDeletionTestState<Repository.RepositoryEvent>([ repositoryCreated (Guid.NewGuid()) ], false)
            let! actor = activateRepositoryAsync state
            let! daysSet = handleCommandAsync actor (Repository.RepositoryCommand.SetLogicalDeleteDays 0.0f) "no-recovery-period"

            /// The stored reminder the last committed LogicalDeleted recorded, with its deadline.
            let committedReminder () =
                match recordedReminder state.DurableEvents with
                | Some (_, reminderId, deadline) when reminders.Stored.ContainsKey reminderId -> Some(reminders.Stored[reminderId], deadline)
                | _ -> None

            let deliver reminder =
                match reminder with
                | Some (stored, _) -> deliverStoredAsync actor stored
                | None -> Task.FromResult false

            let! firstDeleted = handleDeleteAsync actor true "first"
            let firstReminder = committedReminder ()
            let! undeleted = handleCommandAsync actor Repository.RepositoryCommand.Undelete "undelete"
            let eventsAfterUndelete = state.DurableEvents.Count
            let! undeletedAnsweredOk = deliver firstReminder

            let undeletedErasedNothing =
                state.ClearCount = 0
                && state.DurableEvents.Count = eventsAfterUndelete

            let! secondDeleted = handleDeleteAsync actor true "second"
            let secondReminder = committedReminder ()
            let eventsAfterSecondDelete = state.DurableEvents.Count

            let! otherIdAnsweredOk =
                match secondReminder with
                | Some (second, deadline) -> deliver (Some({ second with ReminderId = Guid.NewGuid() }, deadline))
                | None -> Task.FromResult false

            let otherIdErasedNothing =
                state.ClearCount = 0
                && state.DurableEvents.Count = eventsAfterSecondDelete

            let distinct =
                match firstReminder, secondReminder with
                | Some (first, _), Some (second, _) -> first.ReminderId <> second.ReminderId
                | _ -> false

            let now = Grace.Shared.Utilities.getCurrentInstant ()

            let bothDue =
                [ firstReminder; secondReminder ]
                |> List.forall (function
                    | Some (_, deadline) -> deadline <= now
                    | None -> false)

            let eventsBefore = state.DurableEvents.Count
            let! firstAnsweredOk = deliver firstReminder
            let firstErasedNothing = not (onlySmallRecordKept state)
            let firstEventsUnchanged = state.DurableEvents.Count = eventsBefore
            let! secondAnsweredOk = deliver secondReminder

            return
                $"daysSet={daysSet} firstDeleted={firstDeleted} undeleted={undeleted} secondDeleted={secondDeleted} "
                + $"undeletedAnsweredOk={undeletedAnsweredOk} undeletedErasedNothing={undeletedErasedNothing} "
                + $"otherIdAnsweredOk={otherIdAnsweredOk} otherIdErasedNothing={otherIdErasedNothing} "
                + $"armed={firstReminder.IsSome && secondReminder.IsSome} distinct={distinct} bothDue={bothDue} "
                + $"firstAnsweredOk={firstAnsweredOk} firstErasedNothing={firstErasedNothing} firstEventsUnchanged={firstEventsUnchanged} "
                + $"secondAnsweredOk={secondAnsweredOk} erased={onlySmallRecordKept state}"
        }

    /// A repository with no recovery period, deleted with Force through Handle while its event write fails: the attempt
    /// stores its reminder, then fails. A new activation loads what storage holds, and the same request is retried with
    /// the same correlation ID and commits. The failed attempt's reminder, past its deadline, goes to the committed
    /// activation; then the committed reminder goes to a reloaded one. Returns what each step answered and changed.
    let private failedWriteThenRetryAsync () =
        task {
            let reminders = installTestReminders ()

            let failing =
                PhysicalDeletionTestState<Repository.RepositoryEvent>(
                    [
                        repositoryCreated (Guid.NewGuid())
                        { Event = Repository.RepositoryEventType.LogicalDeleteDaysSet 0.0f; Metadata = metadata "no-recovery-period" }
                    ],
                    true
                )

            let! actor = activateRepositoryAsync failing
            let! firstOk = handleDeleteAsync actor true "delete"
            let firstReminder = reminders.Stored.Values |> Seq.tryExactlyOne

            // A new activation loads storage as the failed attempt left it.
            let retryState = failing.Reactivated()
            let reloadedDeletes = logicalDeletes retryState.DurableEvents
            let! retried = activateRepositoryAsync retryState
            let! beforeRetry = (box retried :?> IRepositoryActor).Get "read"

            let! retryOk = handleDeleteAsync retried true "delete"

            let committedReminder =
                match recordedReminder retryState.DurableEvents with
                | Some (_, reminderId, deadline) when reminders.Stored.ContainsKey reminderId -> Some(reminders.Stored[reminderId], deadline)
                | _ -> None

            let firstIsOther =
                match firstReminder, committedReminder with
                | Some first, Some (committed, _) -> first.ReminderId <> committed.ReminderId
                | _ -> false

            let now = Grace.Shared.Utilities.getCurrentInstant ()

            let firstDue =
                firstReminder
                |> Option.exists (fun first -> first.ReminderTime <= now)

            let committedDue =
                committedReminder
                |> Option.exists (fun (_, deadline) -> deadline <= now)

            let eventsBefore = List.ofSeq retryState.DurableEvents

            let! firstAnsweredOk =
                match firstReminder with
                | Some first -> deliverStoredAsync retried first
                | None -> Task.FromResult false

            // The committed deletion is as it was: storage unchanged, its recorded reminder still stored.
            let firstErasedNothing = retryState.ClearCount = 0

            let committedUntouched =
                List.ofSeq retryState.DurableEvents = eventsBefore
                && (match committedReminder, recordedReminder retryState.DurableEvents with
                    | Some (committed, _), Some (_, reminderId, _) ->
                        committed.ReminderId = reminderId
                        && reminders.Stored.ContainsKey reminderId
                    | _ -> false)

            let reloadState = retryState.Reactivated()
            let! reloaded = activateRepositoryAsync reloadState

            let! committedAnsweredOk =
                match committedReminder with
                | Some (committed, _) -> deliverStoredAsync reloaded committed
                | None -> Task.FromResult false

            return
                $"firstOk={firstOk} firstStored={firstReminder.IsSome} reloadedDeletes={reloadedDeletes} notDeletedBeforeRetry={beforeRetry.DeletedAt.IsNone} "
                + $"retryOk={retryOk} committedArmed={committedReminder.IsSome} firstIsOther={firstIsOther} firstDue={firstDue} committedDue={committedDue} "
                + $"firstAnsweredOk={firstAnsweredOk} firstErasedNothing={firstErasedNothing} committedUntouched={committedUntouched} "
                + $"committedAnsweredOk={committedAnsweredOk} erased={onlySmallRecordKept reloadState}"
        }

    /// A LogicalDeleted stored before reminders were recorded on it, then a reminder with its correlation ID. Returns
    /// whether the delivery answered Ok and erased the repository.
    let private legacyDeletionAsync () =
        task {
            installTestReminders () |> ignore
            let repositoryId = Guid.NewGuid()

            let state =
                PhysicalDeletionTestState<Repository.RepositoryEvent>(
                    [
                        repositoryCreated repositoryId
                        { Event = Repository.RepositoryEventType.LogicalDeleted(true, "test"); Metadata = metadata "legacy-delete" }
                    ],
                    false
                )

            let! actor = activateRepositoryAsync state

            let reminder =
                { ReminderDto.Default with
                    ReminderId = Guid.NewGuid()
                    ActorName = Grace.Actors.Constants.ActorName.Repository
                    RepositoryId = repositoryId
                    ReminderType = ReminderTypes.PhysicalDeletion
                    ReminderTime = Instant.FromUtc(2026, 1, 1, 0, 0)
                    CorrelationId = "legacy-delete"
                    State = ReminderState.RepositoryPhysicalDeletion { DeleteReason = "test"; CorrelationId = "legacy-delete" }
                }

            let! answeredOk = deliverStoredAsync actor reminder
            return $"answeredOk={answeredOk} erased={onlySmallRecordKept state}"
        }

    /// A renamed, described repository with no recovery period, activated and deleted with Force, with its committed
    /// reminder. Returns the state, the actor, its ID, its original Created event, that reminder, and the names cleared.
    let private deletedAndDueAsync () =
        task {
            installTestReminders () |> ignore
            let factory = Grace.Actors.Context.orleansClient :?> PhysicalDeletionTestGrainFactoryProxy
            let repositoryId = Guid.NewGuid()
            let created = repositoryCreated repositoryId

            let state =
                PhysicalDeletionTestState<Repository.RepositoryEvent>(
                    [
                        created
                        { Event = Repository.RepositoryEventType.NameSet "deletion-renamed"; Metadata = metadata "rename" }
                        { Event = Repository.RepositoryEventType.DescriptionSet "deletion-description"; Metadata = metadata "describe" }
                        { Event = Repository.RepositoryEventType.LogicalDeleteDaysSet 0.0f; Metadata = metadata "no-recovery-period" }
                    ],
                    false
                )

            let actor = repository.Create state
            let deactivations = attach actor repositoryId
            do! actor.OnActivateAsync(Threading.CancellationToken.None)
            let! deleted = handleDeleteAsync actor true "delete"

            let reminder =
                match recordedReminder state.DurableEvents with
                | Some (_, reminderId, _) when deleted -> factory.Reminders.Stored[reminderId]
                | _ -> failwith "The delete didn't commit with a stored reminder."

            return state, actor, deactivations, created, reminder, factory
        }

    /// Loads a new activation of the repository from what storage holds.
    let private reloadRepositoryAsync (state: PhysicalDeletionTestState<Repository.RepositoryEvent>) (repositoryId: Guid) =
        task {
            let reloadedState = state.Reactivated()
            let actor = repository.Create reloadedState
            attach actor repositoryId |> ignore
            do! actor.OnActivateAsync(Threading.CancellationToken.None)
            return reloadedState, actor
        }

    /// Sends commands a permanently deleted repository must refuse, and reports whether each was refused as expected and
    /// none reached storage.
    let private refusesEverythingAsync
        (state: PhysicalDeletionTestState<Repository.RepositoryEvent>)
        (actor: Grain)
        (created: Repository.RepositoryEvent)
        (factory: PhysicalDeletionTestGrainFactoryProxy)
        =
        task {
            let repositoryId, ownerId, organizationId =
                match created.Event with
                | Repository.RepositoryEventType.Created (_, repositoryId, ownerId, organizationId, _) -> repositoryId, ownerId, organizationId
                | _ -> failwith "Not a Created event."

            let create name ownerId organizationId =
                Repository.RepositoryCommand.Create(name, repositoryId, ownerId, organizationId, ObjectStorageProvider.AzureBlobStorage)

            let alreadyExists =
                Grace.Shared.Validation.Errors.RepositoryError.getErrorMessage Grace.Shared.Validation.Errors.RepositoryError.RepositoryIdAlreadyExists

            let doesNotExist =
                Grace.Shared.Validation.Errors.RepositoryError.getErrorMessage Grace.Shared.Validation.Errors.RepositoryError.RepositoryIdDoesNotExist

            let writesBefore = state.WriteCount
            let remindersBefore = factory.Reminders.Stored.Count
            let mutable refused = true

            for command, correlationId, expected in
                [
                    // The original create, sent again with its own correlation ID.
                    create "deletion-test" ownerId organizationId, "create", alreadyExists
                    create "deletion-test" ownerId organizationId, "create-again", alreadyExists
                    create "another-name" (Guid.NewGuid()) (Guid.NewGuid()), "create-elsewhere", alreadyExists
                    // The stored name is blank, so this one matches the small record's Created event exactly.
                    create String.Empty ownerId organizationId, "create-blank", alreadyExists
                    Repository.RepositoryCommand.Undelete, "undelete", doesNotExist
                    Repository.RepositoryCommand.SetDescription "back", "describe-again", doesNotExist
                    Repository.RepositoryCommand.DeleteLogical(true, "again"), "delete-again", doesNotExist
                    Repository.RepositoryCommand.DeletePhysical, "erase-again", doesNotExist
                ] do
                match! (box actor :?> IRepositoryActor).Handle command (metadata correlationId) with
                | Error error when error.Error = expected -> ()
                | Error error ->
                    Console.WriteLine($"{correlationId}: {error.Error}")
                    refused <- false
                | Ok _ ->
                    Console.WriteLine($"{correlationId}: accepted")
                    refused <- false

            return
                refused
                && state.WriteCount = writesBefore
                && factory.Reminders.Stored.Count = remindersBefore
        }

    /// Erases a repository through its reminder, then uses its ID and names again on the same activation and on a new one.
    let private retiredIdAsync () =
        task {
            let! state, actor, deactivations, created, reminder, factory = deletedAndDueAsync ()
            let repositoryId = reminder.RepositoryId
            let writesBefore = state.WriteCount
            let before = Grace.Shared.Utilities.getCurrentInstant ()
            let! answeredOk = deliverStoredAsync actor reminder
            let after = Grace.Shared.Utilities.getCurrentInstant ()
            let oneWrite = state.WriteCount = writesBefore + 1
            let stored = List.ofSeq state.DurableEvents
            let cutoff = (List.last stored).Metadata.Timestamp

            let idsKept =
                match (List.head stored).Event, created.Event with
                | Repository.RepositoryEventType.Created (_, keptId, keptOwner, keptOrganization, _),
                  Repository.RepositoryEventType.Created (_, id, owner, organization, _) -> (keptId, keptOwner, keptOrganization) = (id, owner, organization)
                | _ -> false

            // What storage would hold, through the serializer Grace's grain storage uses.
            let document = Grace.Server.Tests.ActorTestHarness.toCosmosGrainDocument (List<Repository.RepositoryEvent>(stored))
            let text = $"{document}"
            let loaded = Grace.Server.Tests.ActorTestHarness.fromCosmosGrainDocument<List<Repository.RepositoryEvent>> document

            let nothingElseKept =
                List.ofSeq loaded
                |> List.map (fun repositoryEvent -> repositoryEvent.Event) = (stored
                                                                              |> List.map (fun repositoryEvent -> repositoryEvent.Event))
                && [
                    "deletion-test"
                    "deletion-renamed"
                    "deletion-description"
                    "PhysicalDeletionReminderId"
                   ]
                   |> List.forall (fun value -> not (text.Contains(value, StringComparison.OrdinalIgnoreCase)))
                && stored
                   |> List.forall (fun repositoryEvent -> repositoryEvent.Metadata.Principal = String.Empty)

            let namesFree =
                factory.ClearedRepositoryNames.Count = 2
                && [ "deletion-test"; "deletion-renamed" ]
                   |> List.forall (fun name ->
                       not (Services.repositoryNameIsHeld None name [ Array.ofList stored ])
                       && not (
                           Grace.Actors.Repository.createdWithName
                               (stored
                                |> Seq.map (fun repositoryEvent -> repositoryEvent.Event))
                               name
                       ))

            let! refusedNow = refusesEverythingAsync state actor created factory
            let! reloadedState, reloaded = reloadRepositoryAsync state repositoryId
            let! refusedAfterReload = refusesEverythingAsync reloadedState reloaded created factory
            let! dto = (box reloaded :?> IRepositoryActor).Get "read"
            let! held = (box reloaded :?> IRepositoryActor).GetExpiryHold false before "read"
            let! redeliveredOk = deliverStoredAsync reloaded reminder

            return
                $"answeredOk={answeredOk} erased={onlySmallRecordKept state} oneWrite={oneWrite} deactivated={deactivations.Requests > 0} idsKept={idsKept} "
                + $"cutoffIsDelivery={before <= cutoff && cutoff <= after} nothingElseKept={nothingElseKept} namesFree={namesFree} "
                + $"refusedNow={refusedNow} refusedAfterReload={refusedAfterReload} getFindsNothing={(dto = Repository.RepositoryDto.Default)} "
                + $"expiryNotHeld={held.IsNone} redeliveredOk={redeliveredOk} redeliveryWroteNothing={reloadedState.WriteCount = 0
                                                                                                      && reloadedState.ClearCount = 0}"
        }

    /// Delivers the reminder while the write of the small record fails, or commits and loses its reply, then delivers it
    /// again to a new activation, as Orleans and the reminder service would.
    let private retiredIdWriteFaultAsync (commits: bool) =
        task {
            let! state, actor, deactivations, _, reminder, _ = deletedAndDueAsync ()
            let repositoryId = reminder.RepositoryId
            let eventsBefore = List.ofSeq state.DurableEvents
            let due = Grace.Shared.Utilities.getCurrentInstant ()
            let! heldBefore = (box actor :?> IRepositoryActor).GetExpiryHold false due "read"

            if commits then state.LoseWriteReply <- true else state.FailWrites <- true

            let! failed =
                task {
                    try
                        let! answeredOk = deliverStoredAsync actor reminder
                        return not answeredOk
                    with
                    | :? TimeoutException
                    | :? InvalidOperationException -> return true
                }

            // A read that interleaves before the activation is gone still sees what was committed before the write.
            let! heldAfter = (box actor :?> IRepositoryActor).GetExpiryHold false due "read"
            let eventsAfter = List.ofSeq state.DurableEvents

            let storageAsExpected = if commits then onlySmallRecordKept state else eventsAfter = eventsBefore

            let! reloadedState, reloaded = reloadRepositoryAsync state repositoryId
            let! redeliveredOk = deliverStoredAsync reloaded reminder

            let secondWriteAsExpected =
                if commits then
                    reloadedState.WriteCount = 0
                    && List.ofSeq reloadedState.DurableEvents = eventsAfter
                else
                    reloadedState.WriteCount = 1

            return
                $"failed={failed} deactivated={deactivations.Requests > 0} expiryStillHeld={heldBefore.IsSome && heldAfter = heldBefore} "
                + $"storageAsExpected={storageAsExpected} redeliveredOk={redeliveredOk} secondWriteAsExpected={secondWriteAsExpected} "
                + $"erased={onlySmallRecordKept reloadedState}"
        }

    /// Erases a repository through the DeletePhysical command, then uses its ID again on a new activation.
    let private retiredIdByCommandAsync () =
        task {
            let! state, actor, _, created, reminder, factory = deletedAndDueAsync ()
            let writesBefore = state.WriteCount
            let! accepted = handleCommandAsync actor Repository.RepositoryCommand.DeletePhysical "erase"
            let oneWrite = state.WriteCount = writesBefore + 1
            let! reloadedState, reloaded = reloadRepositoryAsync state reminder.RepositoryId
            let! refused = refusesEverythingAsync reloadedState reloaded created factory
            return $"accepted={accepted} erased={onlySmallRecordKept state} oneWrite={oneWrite} refused={refused}"
        }

    /// Checks names through the real uniqueness query while an organization holds a small record and a logically deleted
    /// repository. The container serves each stored record unless the query's SQL excludes a blank created name and the
    /// serialized record has one, as Cosmos would evaluate it. Returns what the query read and what it answered.
    let private retiredIdNameCheckAsync () =
        task {
            let! state, actor, _, _, reminder, _ = deletedAndDueAsync ()
            let! _ = deliverStoredAsync actor reminder
            let retired = List.ofSeq state.DurableEvents
            let deletedId = Guid.NewGuid()

            let logicallyDeleted: Repository.RepositoryEvent list =
                [
                    repositoryCreated deletedId
                    { Event = Repository.RepositoryEventType.NameSet "still-held"; Metadata = metadata "rename" }
                    { Event = Repository.RepositoryEventType.LogicalDeleted(true, "test"); Metadata = metadata "delete" }
                ]

            /// The created name in the record as Grace's grain storage serializes it, at the path the query reads.
            let storedCreatedName (events: Repository.RepositoryEvent list) =
                use document = JsonDocument.Parse(Grace.Server.Tests.ActorTestHarness.toCosmosGrainDocument (List<Repository.RepositoryEvent>(events)))

                let storedEvents = document.RootElement.GetProperty("State")
                let firstEvent = storedEvents[0]

                firstEvent
                    .GetProperty("Event")
                    .GetProperty("created")
                    .GetProperty("repositoryName")
                    .GetString()

            let served = List<Repository.RepositoryEvent list>()

            let container =
                RecordingCosmosContainer (fun queryDefinition ->
                    let excludesBlankNames = queryDefinition.QueryText.Contains("AND c.State[0].Event.created.repositoryName != ''", StringComparison.Ordinal)

                    let rows =
                        [ retired; logicallyDeleted ]
                        |> List.filter (fun events ->
                            not excludesBlankNames
                            || storedCreatedName events <> String.Empty)

                    served.AddRange rows

                    [
                        rows
                        |> List.map (fun events -> box (Services.RepositoryEventValue(State = Array.ofList events)))
                        |> Array.ofList
                        |> Ok
                    ])

            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
            Grace.Actors.Context.setCosmosContainer container

            let isFree name =
                task {
                    match! Services.repositoryNameIsUnique $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" name "check" with
                    | Ok free -> return free
                    | Error error -> return failwith error
                }

            let! retiredNameFree = isFree "deletion-renamed"
            let! deletedNameFree = isFree "still-held"

            let! deletedOwnNameFree = Services.repositoryNameIsUniqueForRename deletedId $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" "still-held" "check"

            return
                $"erased={onlySmallRecordKept state} retiredNotRead={not (served.Contains retired)} deletedRead={served.Contains logicallyDeleted} "
                + $"retiredNameFree={retiredNameFree} deletedNameHeld={not deletedNameFree} renameIgnoresItself={(deletedOwnNameFree = Ok true)} "
                + $"oneReadPerCheck={container.Received.Count = 3
                                     && container.PagesRead = 3}"
        }

    /// A delete whose Cosmos container answers every query with the given pages, through the real Repository actor.
    /// Returns whether the delete was Ok, how many queries were opened, how many pages were read, and the stored reminders
    /// and LogicalDeleted events, plus the change in the Repository event count.
    let private deleteWithScriptedLiveBranchQueryAsync (force: bool) (pages: Result<int list, exn> list) =
        task {
            let reminders = installTestReminders ()
            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb

            let container =
                RecordingCosmosContainer (fun _ ->
                    pages
                    |> List.map (Result.map (List.map box >> Array.ofList)))

            Grace.Actors.Context.setCosmosContainer container
            let state = PhysicalDeletionTestState<Repository.RepositoryEvent>([ repositoryCreated (Guid.NewGuid()) ], false)
            let! actor = activateRepositoryAsync state
            let eventsBefore = state.DurableEvents.Count
            let! deleted = handleDeleteAsync actor force "delete"

            return
                $"deleted={deleted} opens={container.Received.Count} reads={container.PagesRead} reminders={reminders.Stored.Count} logicalDeletes={logicalDeletes state.DurableEvents} eventDelta={state.DurableEvents.Count - eventsBefore}"
        }

    /// A Reference's stored Created event on a branch of the repository.
    let private referenceCreated ownerId organizationId referenceId repositoryId branchId referenceType : Reference.ReferenceEvent =
        {
            Event =
                Reference.ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    Guid.NewGuid(),
                    "0000000000000000000000000000000000000000000000000000000000001220",
                    "0000000000000000000000000000000000000000000000000000000000001220",
                    referenceType,
                    "Issue 1220 undelete",
                    Seq.empty,
                    System.Text.Json.Serialization.Skippable.Skip
                )
            Metadata = metadata "reference"
        }

    /// A branch's stored Created event, based on `basedOn`, with Saves enabled.
    let private branchCreated ownerId organizationId branchId repositoryId (basedOn: Reference.ReferenceDto) : Branch.BranchEvent =
        let eventMetadata = metadata "branch"
        eventMetadata.Properties[ "basedOnReferenceDto" ] <- serialize basedOn

        {
            Event =
                Branch.BranchEventType.Created(
                    branchId,
                    $"branch-{branchId}",
                    Guid.Empty,
                    basedOn.ReferenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    [ ReferenceType.Save ],
                    ResourceVisibility.Default,
                    ResourceOwnership.Default,
                    UserId String.Empty
                )
            Metadata = eventMetadata
        }

    /// Builds a Branch or Reference actor over its stored events with a grain identity, and loads it, as Orleans does
    /// when it activates the grain.
    let private activateWithKeyAsync (actor: Grain) (key: Guid) =
        task {
            attach actor key |> ignore
            do! actor.OnActivateAsync(Threading.CancellationToken.None)
            return actor
        }

    /// A repository with a live Branch that has a Save, and a Branch deleted before the repository, is deleted with Force
    /// and then undeleted through the real Repository actor, both recorded inside the recovery period. The deletion's own
    /// reminder is then delivered after its deadline. The deleted-repository gate decides from the Repository
    /// actor's own answer whether `/branch/get` and `/branch/getReference` run; the Branch and Reference actors answer
    /// what those routes read. Storage and the grain factory expose both Branches and the Save, so a delete or undelete
    /// that reached them would change what they answer. Returns the gate's answers and what the actors hold.
    let private undeleteRestoresBranchesAsync () =
        task {
            // One owner and organization for the repository and every record in it, as in a running server.
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let liveBranchId = Guid.NewGuid()
            let goneBranchId = Guid.NewGuid()
            let saveId = Guid.NewGuid()
            let referenceCreated = referenceCreated ownerId organizationId
            let branchCreated = branchCreated ownerId organizationId

            let basedOn =
                Reference.ReferenceDto.UpdateDto
                    (referenceCreated (Guid.NewGuid()) repositoryId Guid.Empty ReferenceType.Promotion)
                    Reference.ReferenceDto.Default

            let saveCreated = referenceCreated saveId repositoryId liveBranchId ReferenceType.Save
            let save = Reference.ReferenceDto.UpdateDto saveCreated Reference.ReferenceDto.Default
            let saveState = PhysicalDeletionTestState<Reference.ReferenceEvent>([ saveCreated ], false)
            let! saveActor = activateWithKeyAsync (Grace.Actors.Reference.ReferenceActor(saveState, null)) saveId

            let liveState =
                PhysicalDeletionTestState<Branch.BranchEvent>(
                    [
                        branchCreated liveBranchId repositoryId basedOn
                        {
                            Event = Branch.BranchEventType.Saved(save, save.DirectoryId, save.Sha256Hash, save.Blake3Hash, save.ReferenceText)
                            Metadata = metadata "save"
                        }
                    ],
                    false
                )

            let goneState =
                PhysicalDeletionTestState<Branch.BranchEvent>(
                    [
                        branchCreated goneBranchId repositoryId basedOn
                        { Event = Branch.BranchEventType.LogicalDeleted(true, "test", false, None); Metadata = metadata "branch-delete" }
                    ],
                    false
                )

            let! liveBranch = activateWithKeyAsync (Grace.Actors.Branch.BranchActor(liveState)) liveBranchId
            let! goneBranch = activateWithKeyAsync (Grace.Actors.Branch.BranchActor(goneState)) goneBranchId

            // Every Branch and Reference actor is reachable by its ID, as in a running server.
            let reminders =
                installTestGrains [ saveId, saveActor
                                    liveBranchId, liveBranch
                                    goneBranchId, goneBranch ]

            // Storage answers the way Cosmos would for this repository: a Branch listing in this repository's owner,
            // organization and partition that leaves out deleted Branches finds the live Branch, no Branch has children,
            // and a Reference query on the live Branch in this partition finds its Save as the Reference actor currently
            // stores it. A query for any other scope finds nothing. Any path that discovers the repository's Branches or
            // their References through storage finds them. A scope matches only when the query's SQL compares each field
            // with its own parameter and that parameter holds this repository's value, as Cosmos would evaluate it.
            let parameter name (queryDefinition: Microsoft.Azure.Cosmos.QueryDefinition) =
                queryDefinition.GetQueryParameters()
                |> Seq.tryPick (fun struct (parameterName, value) -> if parameterName = name then Some(string value) else None)

            /// Whether the query's SQL holds `predicate`, ignoring how whitespace is laid out.
            let hasPredicate (predicate: string) (queryDefinition: Microsoft.Azure.Cosmos.QueryDefinition) =
                let collapse (text: string) = String.Join(" ", text.Split((null: char array), StringSplitOptions.RemoveEmptyEntries))

                (collapse queryDefinition.QueryText)
                    .Contains(collapse predicate, StringComparison.Ordinal)

            /// Whether the query compares the Created event's `field` with `@parameter`, bound to `value`.
            let createdFieldIs field value queryDefinition =
                hasPredicate $"STRINGEQUALS(c.State[0].Event.created.{field}, @{field}, true)" queryDefinition
                && parameter $"@{field}" queryDefinition = Some value

            let container =
                RecordingCosmosContainer (fun queryDefinition ->
                    let grainType = parameter "@grainType" queryDefinition

                    let inPartition =
                        hasPredicate "c.PartitionKey = @partitionKey" queryDefinition
                        && parameter "@partitionKey" queryDefinition = Some $"{repositoryId}"

                    let inScope =
                        inPartition
                        && createdFieldIs "ownerId" $"{ownerId}" queryDefinition
                        && createdFieldIs "organizationId" $"{organizationId}" queryDefinition

                    let rows: obj array =
                        if grainType = Some Grace.Actors.Constants.StateName.Branch then
                            // A child-branch query names no owner or organization, so it finds nothing too.
                            if not inScope then
                                [||]
                            elif queryDefinition.QueryText.Contains("VALUE 1") then
                                [| box 1 |]
                            else
                                [|
                                    box (Services.BranchIdValue(branchId = liveBranchId))
                                |]
                        elif grainType = Some Grace.Actors.Constants.StateName.Reference
                             && inPartition
                             && hasPredicate "STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true)" queryDefinition
                             && parameter "@branchId" queryDefinition = Some $"{liveBranchId}"
                             && (parameter "@referenceType" queryDefinition
                                 |> Option.forall (fun referenceType -> referenceType = getDiscriminatedUnionCaseName ReferenceType.Save)) then
                            [|
                                box (Services.ReferenceEventValue(State = saveState.DurableEvents.ToArray()))
                            |]
                        else
                            [||]

                    [ Ok rows ])

            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
            Grace.Actors.Context.setCosmosContainer container

            let repositoryState =
                PhysicalDeletionTestState<Repository.RepositoryEvent>(
                    [
                        repositoryCreatedIn ownerId organizationId repositoryId
                    ],
                    false
                )

            let! repositoryActor = activateRepositoryAsync repositoryState
            let repositoryProxy = box repositoryActor :?> IRepositoryActor

            /// Whether the deleted-repository gate refuses a request to `path`, from the Repository actor's answer.
            let gateRefuses path =
                task {
                    let! message =
                        Grace.Server.Middleware.ValidateIdsDecisions.deletedRepositoryErrorMessage "POST" path (fun () -> repositoryProxy.IsDeleted "gate")

                    return message.IsSome
                }

            // Deleted 31 days ago and undeleted a day later, so the undelete came before the 30-day deadline, and the
            // deadline has passed by now.
            let deletedAt =
                Grace.Shared.Utilities.getCurrentInstant ()
                - Duration.FromDays 31

            let undeletedAt = deletedAt + Duration.FromDays 1
            let! deleted = handleDeleteWithAsync repositoryActor true { metadata "delete" with Timestamp = deletedAt }
            let! branchGateRefusedWhileDeleted = gateRefuses "/branch/get"
            let! saveGateRefusedWhileDeleted = gateRefuses "/branch/getReference"

            let! undeleted =
                task {
                    match! repositoryProxy.Handle Repository.RepositoryCommand.Undelete { metadata "undelete" with Timestamp = undeletedAt } with
                    | Ok _ -> return true
                    | Error _ -> return false
                }

            // The undone deletion's own reminder arrives after its deadline, before anything below is read.
            let eventsAfterUndelete = List.ofSeq repositoryState.DurableEvents

            let! undeletedBeforeDeadline, oldReminderDue, oldReminderAnsweredOk =
                task {
                    match recordedReminder repositoryState.DurableEvents with
                    | Some (_, reminderId, deadline) when reminders.Stored.ContainsKey reminderId ->
                        let due =
                            deadline
                            <= Grace.Shared.Utilities.getCurrentInstant ()

                        let! answeredOk = deliverStoredAsync repositoryActor reminders.Stored[reminderId]
                        return undeletedAt < deadline, due, answeredOk
                    | _ -> return false, false, false
                }

            let repositoryKept =
                repositoryState.ClearCount = 0
                && List.ofSeq repositoryState.DurableEvents = eventsAfterUndelete

            let! branchGateRefused = gateRefuses "/branch/get"
            let! saveGateRefused = gateRefuses "/branch/getReference"
            let! live = (box liveBranch :?> IBranchActor).Get "read"
            let! saveAfter = (box saveActor :?> IReferenceActor).Get "read"
            let! goneDeleted = (box goneBranch :?> IBranchActor).IsDeleted "read"

            // The live-branch probe a delete without Force runs still finds the live Branch, so deleting the repository
            // again still needs Force.
            let! liveBranchFound = Services.repositoryHasLiveBranch ownerId organizationId repositoryId "probe"

            // Delete, undelete and the old reminder change only the Repository's record.
            let recordsUnchanged =
                saveState.DurableEvents.Count = 1
                && liveState.DurableEvents.Count = 2
                && goneState.DurableEvents.Count = 2

            return
                $"deleted={deleted} branchGateRefusedWhileDeleted={branchGateRefusedWhileDeleted} "
                + $"saveGateRefusedWhileDeleted={saveGateRefusedWhileDeleted} undeleted={undeleted} "
                + $"undeletedBeforeDeadline={undeletedBeforeDeadline} oldReminderDue={oldReminderDue} "
                + $"oldReminderAnsweredOk={oldReminderAnsweredOk} repositoryKept={repositoryKept} "
                + $"branchGateRefused={branchGateRefused} saveGateRefused={saveGateRefused} "
                + $"liveBranchDeleted={live.DeletedAt.IsSome} liveBranchLatestSaveIsSave={live.LatestSave.ReferenceId = saveId} "
                + $"saveDeleted={saveAfter.DeletedAt.IsSome} saveReferenceIsSave={saveAfter.ReferenceId = saveId} "
                + $"goneBranchDeleted={goneDeleted} recordsUnchanged={recordsUnchanged} liveBranchFound={liveBranchFound}"
        }

    /// Resolve the same mixed-case names on both cache tiers before erasing the renamed Branch.
    let private eraseBranchAsync (scenario: string) =
        task {
            let repo, other, id, sibling = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let created = branchCreated (Guid.NewGuid()) (Guid.NewGuid()) id repo Reference.ReferenceDto.Default
            let original = $"branch-{id}"
            let renamed = "Feature"

            // A physical-deletion reminder erases a branch only when the deletion that scheduled it is stored (#1405).
            let deletion: Branch.BranchEvent = { Event = Branch.BranchEventType.LogicalDeleted(false, "test", false, None); Metadata = metadata "erase" }
            let renaming: Branch.BranchEvent = { Event = Branch.BranchEventType.NameSet renamed; Metadata = metadata "rename" }

            let stored =
                if scenario.StartsWith("reminder", StringComparison.Ordinal) then
                    [ created; renaming; deletion ]
                else
                    [ created; renaming ]

            let state = PhysicalDeletionTestState<Branch.BranchEvent>(stored, false)

            state.LoseClearReply <- scenario.EndsWith("-lost", StringComparison.Ordinal)
            let branch = Grace.Actors.Branch.BranchActor(state) :> Grain
            let deactivations = attach branch id
            do! branch.OnActivateAsync Threading.CancellationToken.None
            let factory = DispatchProxy.Create<IGrainFactory, PhysicalDeletionTestGrainFactoryProxy>()
            let names = Dictionary<string, IBranchNameActor>()

            /// Keep live name actors separate by the keys requested by production code.
            let resolveNameActor key =
                if not (names.ContainsKey key) then
                    let grain = Grace.Actors.BranchName.BranchNameActor()
                    attach grain (Guid.NewGuid()) |> ignore
                    names.Add(key, grain)

                names[key]

            (factory :?> PhysicalDeletionTestGrainFactoryProxy).BranchName <- resolveNameActor
            Grace.Actors.Context.setOrleansClient factory

            /// Use the same Orleans key construction for warming and checking the mapping.
            let proxy repository name = Grace.Actors.Extensions.ActorProxy.BranchName.CreateActorProxy repository name "lookup"

            let spellings =
                [
                    original.ToUpperInvariant()
                    "FeAtUrE"
                ]

            let mutable warmed = true

            for name in spellings do
                do! (proxy repo name).SetBranchId id "warm"
                let! resolved = Grace.Actors.Services.resolveBranchId Guid.Empty Guid.Empty repo "" name "warm"
                warmed <- warmed && resolved = Some id

            memoryCache.CreateDeletedBranchIdEntry id MemoryCache.Exists
            memoryCache.CreateBranchNameEntry(other, renamed, sibling)
            do! (proxy other renamed).SetBranchId sibling "other"

            if scenario.StartsWith("command", StringComparison.Ordinal) then
                let! result = (box branch :?> IBranchActor).Handle Branch.BranchCommand.DeletePhysical (metadata "erase")

                match result with
                | Error _ when state.LoseClearReply -> ()
                | Error error -> failwith error.Error
                | Ok _ when state.LoseClearReply -> failwith "command swallowed clear failure"
                | Ok _ -> ()
            else
                let notice =
                    { ReminderDto.Default with
                        ReminderType = ReminderTypes.PhysicalDeletion
                        State =
                            ReminderState.BranchPhysicalDeletion
                                {
                                    RepositoryId = repo
                                    BranchId = id
                                    BranchName = renamed
                                    ParentBranchId = Guid.Empty
                                    DeleteReason = "test"
                                    CorrelationId = "erase"
                                }
                    }

                try
                    let! result =
                        (box branch :?> IGraceReminderWithGuidKey)
                            .ReceiveReminderAsync notice

                    match result with
                    | Error error -> failwith error.Error
                    | Ok _ when state.LoseClearReply -> failwith "reminder swallowed clear failure"
                    | Ok _ -> ()
                with
                | :? TimeoutException when state.LoseClearReply -> ()

            // Orleans routes the next lookup to a fresh activation only if the previous one retired.
            let! receiver =
                if deactivations.Requests > 0 then
                    activateWithKeyAsync (Grace.Actors.Branch.BranchActor(state.Reactivated())) id
                else
                    Task.FromResult branch

            (factory :?> PhysicalDeletionTestGrainFactoryProxy).Grains[ id ] <- receiver
            let! resolved = Grace.Actors.Services.resolveBranchId Guid.Empty Guid.Empty repo (string id) "" "after-clear"

            let mutable released = true

            for name in spellings do
                let! cached = (proxy repo name).GetBranchId "check"

                released <-
                    released
                    && cached.IsNone
                    && memoryCache.GetBranchNameEntry(repo, name).IsNone

            let! kept = (proxy other renamed).GetBranchId "check"

            let isolated =
                kept = Some sibling
                && memoryCache.GetBranchNameEntry(other, renamed) = Some sibling

            let idsGone =
                memoryCache.GetBranchIdEntry(id).IsNone
                && memoryCache.GetDeletedBranchIdEntry(id).IsNone

            return $"warmed={warmed} isolated={isolated} released={released} idsGone={idsGone} missing={resolved.IsNone} rows={state.DurableEvents.Count}"
        }

    /// Runs one scenario for one actor kind and prints its outcome on one line. Returns the process exit code.
    let run (kindName: string) (scenario: string) =
        try
            Grace.Actors.Context.setLoggerFactory NullLoggerFactory.Instance

            let pick (kind: PhysicalDeletionTestKind<'TEvent>) : Task<string> =
                task {
                    match scenario with
                    | FailedDeleteWrite ->
                        let! retired, clears, durableKept = failedDeleteWriteAsync kind
                        return $"retired={retired} clears={clears} durableKept={durableKept}"
                    | StoredDelete ->
                        let! retired, erased = storedDeleteAsync kind
                        return $"retired={retired} erased={erased}"
                    | CacheFollowsDeletedState ->
                        let! afterDelete, afterUndelete, afterErase = cacheFollowsDeletedStateAsync kind
                        return $"goneAfterDelete={afterDelete} goneAfterUndelete={afterUndelete} goneAfterErase={afterErase}"
                    | other -> return failwith $"Unknown scenario {other}."
                }

            let outcome =
                match kindName, scenario with
                | "branch", _ -> eraseBranchAsync scenario
                | "repository", DeliveredBeforeDeadline -> deliveredBeforeDeadlineAsync ()
                | "repository", DeliveredAfterDeadline -> deliveredAfterDeadlineAsync ()
                | "repository", ReplacedDeletionAfterDeadline -> replacedDeletionAfterDeadlineAsync ()
                | "repository", FailedWriteThenRetry -> failedWriteThenRetryAsync ()
                | "repository", LegacyDeletionErases -> legacyDeletionAsync ()
                | "repository", RetiredId -> retiredIdAsync ()
                | "repository", RetiredIdLostWrite -> retiredIdWriteFaultAsync true
                | "repository", RetiredIdFailedWrite -> retiredIdWriteFaultAsync false
                | "repository", RetiredIdByCommand -> retiredIdByCommandAsync ()
                | "repository", RetiredIdNameCheck -> retiredIdNameCheckAsync ()
                | "repository", ForceDeleteSkipsLiveBranchRead -> deleteWithScriptedLiveBranchQueryAsync true [ Ok [] ]
                | "repository", LiveBranchOnSecondPage -> deleteWithScriptedLiveBranchQueryAsync false [ Ok []; Ok [ 1 ] ]
                | "repository", EmptyPagesThenComplete -> deleteWithScriptedLiveBranchQueryAsync false [ Ok []; Ok [] ]
                | "repository", UndeleteRestoresBranches -> undeleteRestoresBranchesAsync ()
                | _ ->

                    match kindName with
                    | "owner" -> pick owner
                    | "organization" -> pick organization
                    | "repository" -> pick repository
                    | other -> failwith $"Unknown actor kind {other}."

            Console.WriteLine($"OUTCOME {outcome.GetAwaiter().GetResult()}")
            0
        with
        | ex ->
            Console.WriteLine($"ERROR {ex}")
            2

/// Covers #1162's failed-write case through the real Owner, Organization and Repository actors. A logical delete
/// schedules its reminder before writing LogicalDeleted. If that write fails, the activation still holds the unwritten
/// event in memory, and a reminder that reached that activation would see a matching deletion and erase the record.
/// Each case runs in its own child process with explicit local settings (PhysicalDeletionActorChild), so building the
/// actors never fixes Grace.Shared's once-per-process Azure settings for the tests in this process.
[<NonParallelizable>]
type PhysicalDeletionFailedWriteTests() =

    /// Runs one case in a child process of this test assembly and returns its outcome values by name.
    let runChild (kind: string) (scenario: string) =
        let startInfo = Diagnostics.ProcessStartInfo("dotnet")
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true

        startInfo.ArgumentList.Add(
            typeof<PhysicalDeletionFailedWriteTests>
                .Assembly
                .Location
        )

        startInfo.ArgumentList.Add(PhysicalDeletionActorChild.Command)
        startInfo.ArgumentList.Add(kind)
        startInfo.ArgumentList.Add(scenario)
        // Explicit local settings: Grace.Actors' context builds a Blob client from them and never connects.
        // UseDevelopmentStorage=true is Azurite's public value.
        startInfo.Environment[
            Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment
        ] <- "Local"

        startInfo.Environment[
            Grace.Shared.Constants.EnvironmentVariables.AzureStorageConnectionString
        ] <- "UseDevelopmentStorage=true"

        use child = Diagnostics.Process.Start(startInfo)
        let standardOutput = child.StandardOutput.ReadToEndAsync()
        let standardError = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit(TimeSpan.FromMinutes(2.0))) then
            child.Kill(true)
            Assert.Fail($"{kind} {scenario}: the child process did not finish.")

        let output = standardOutput.Result
        let errors = standardError.Result
        Assert.That(child.ExitCode, Is.EqualTo 0, $"{kind} {scenario}: child exit code. Output: {output} Errors: {errors}")

        let line =
            output.Split('\n')
            |> Array.map (fun line -> line.Trim())
            |> Array.tryFind (fun line -> line.StartsWith("OUTCOME ", StringComparison.Ordinal))

        match line with
        | None ->
            Assert.Fail($"{kind} {scenario}: no outcome. Output: {output}")
            dict []
        | Some line ->
            line.Substring("OUTCOME ".Length).Split(' ')
            |> Array.map (fun pair ->
                let parts = pair.Split('=')
                parts[0], parts[1])
            |> dict

    /// A delete whose LogicalDeleted write fails, then its reminder: nothing is erased, and storage is unchanged.
    let assertFailedDeleteWriteErasesNothing kind =
        let outcome = runChild kind PhysicalDeletionActorChild.FailedDeleteWrite
        let retired = outcome["retired"]
        Assert.That(Int32.Parse outcome["clears"], Is.EqualTo 0, $"{kind}: a deletion that was never stored must not erase. Retired: {retired}.")
        Assert.That(Boolean.Parse outcome["durableKept"], Is.True, $"{kind}: storage keeps what it held.")

    /// A stored deletion's reminder still erases, so the failed-write cases can't pass because nothing ever erases.
    let assertStoredDeleteErases kind =
        let outcome = runChild kind PhysicalDeletionActorChild.StoredDelete
        Assert.That(Boolean.Parse outcome["erased"], Is.True, $"{kind}: a stored, current deletion's reminder erases.")

    /// Delete, undelete and erase each drop the cached deleted state, so the next delete or undelete check asks the
    /// actor instead of a cached answer from before the change. The stale answer made an undelete right after a delete
    /// fail with "is not deleted".
    let assertCacheFollowsDeletedState kind =
        let outcome = runChild kind PhysicalDeletionActorChild.CacheFollowsDeletedState
        Assert.That(Boolean.Parse outcome["goneAfterDelete"], Is.True, $"{kind}: a delete drops the cached not-deleted answer.")
        Assert.That(Boolean.Parse outcome["goneAfterUndelete"], Is.True, $"{kind}: an undelete drops the cached deleted answer.")
        Assert.That(Boolean.Parse outcome["goneAfterErase"], Is.True, $"{kind}: an erase drops the cached answer.")

    /// A physical erase must remove both spellings, both ID answers and the durable record.
    [<TestCase("reminder")>]
    [<TestCase("command")>]
    [<TestCase("command-lost")>]
    [<TestCase("reminder-lost")>]
    member _.BranchIdentityIsReleasedAfterPhysicalDeletion(scenario: string) =
        let result = runChild "branch" scenario

        Assert.Multiple (fun () ->
            for key in
                [
                    "warmed"
                    "isolated"
                    "released"
                    "idsGone"
                    "missing"
                ] do
                Assert.That(Boolean.Parse result[key], Is.True, key)

            Assert.That(Int32.Parse result["rows"], Is.Zero))

    [<Test>]
    member _.``an owner whose delete write failed survives the delete's reminder``() = assertFailedDeleteWriteErasesNothing "owner"

    [<Test>]
    member _.``an organization whose delete write failed survives the delete's reminder``() = assertFailedDeleteWriteErasesNothing "organization"

    [<Test>]
    member _.``a repository whose delete write failed survives the delete's reminder``() = assertFailedDeleteWriteErasesNothing "repository"

    [<Test>]
    member _.``an owner's stored deletion is still erased by its reminder``() = assertStoredDeleteErases "owner"

    [<Test>]
    member _.``an organization's stored deletion is still erased by its reminder``() = assertStoredDeleteErases "organization"

    [<Test>]
    member _.``a repository's stored deletion is still erased by its reminder``() = assertStoredDeleteErases "repository"

    [<Test>]
    member _.``an owner's delete, undelete and erase each drop its cached deleted state``() = assertCacheFollowsDeletedState "owner"

    [<Test>]
    member _.``an organization's delete, undelete and erase each drop its cached deleted state``() = assertCacheFollowsDeletedState "organization"

    [<Test>]
    member _.``a repository's delete, undelete and erase each drop its cached deleted state``() = assertCacheFollowsDeletedState "repository"

    /// #1220: a committed deletion's reminder delivered before its recorded deadline erases nothing and writes nothing,
    /// and answers an error so the reminder service keeps it for a later delivery.
    [<Test>]
    member _.``a repository's reminder delivered before its deadline erases nothing and is kept``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.DeliveredBeforeDeadline

        Assert.Multiple (fun () ->
            Assert.That(Boolean.Parse outcome["deleted"], Is.True, "The delete with Force succeeds.")
            Assert.That(Boolean.Parse outcome["armed"], Is.True, "The committed LogicalDeleted names a stored reminder.")
            Assert.That(Boolean.Parse outcome["answeredOk"], Is.False, "Before the deadline, the delivery answers an error, so the service keeps the reminder.")
            Assert.That(Boolean.Parse outcome["erased"], Is.False, "Before the deadline, nothing is erased.")
            Assert.That(Boolean.Parse outcome["eventsUnchanged"], Is.True, "Before the deadline, the delivery writes no event.")
            Assert.That(Boolean.Parse outcome["remindersUnchanged"], Is.True, "Before the deadline, the delivery writes no reminder."))

    /// #1220: a committed deletion's reminder, delivered once its recorded deadline has passed, answers Ok, so the
    /// reminder service deletes it, and erases the repository's record. The delivery adds no reminder entry.
    [<Test>]
    member _.``a repository's committed reminder delivered after its recorded deadline erases it``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.DeliveredAfterDeadline

        Assert.Multiple (fun () ->
            Assert.That(Boolean.Parse outcome["deleted"], Is.True, "The delete with Force succeeds.")
            Assert.That(Boolean.Parse outcome["armed"], Is.True, "The committed LogicalDeleted names a stored reminder.")

            Assert.That(
                Boolean.Parse outcome["deadlineAtDelete"],
                Is.True,
                "With no recovery period, the recorded deadline and the reminder's time are the deletion's time."
            )

            Assert.That(Boolean.Parse outcome["due"], Is.True, "The recorded deadline has passed before the delivery.")
            Assert.That(Boolean.Parse outcome["answeredOk"], Is.True, "After the deadline, the delivery answers Ok, so the service deletes the reminder.")
            Assert.That(Boolean.Parse outcome["erased"], Is.True, "After the deadline, storage holds only the small record.")
            Assert.That(Boolean.Parse outcome["remindersUnchanged"], Is.True, "The delivery adds no reminder entry."))

    /// #1220: with no recovery period, a deletion replaced by a later one has a reminder past its recorded deadline, and
    /// it still erases nothing; the later deletion's own reminder then erases the repository once.
    [<Test>]
    member _.``a replaced repository deletion's reminder past its deadline erases nothing, and the current one's erases it``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.ReplacedDeletionAfterDeadline

        Assert.Multiple (fun () ->
            Assert.That(Boolean.Parse outcome["daysSet"], Is.True, "The repository accepts no recovery period.")
            Assert.That(Boolean.Parse outcome["firstDeleted"], Is.True, "The first delete with Force succeeds.")
            Assert.That(Boolean.Parse outcome["undeleted"], Is.True, "The undelete succeeds.")
            Assert.That(Boolean.Parse outcome["secondDeleted"], Is.True, "The second delete with Force succeeds.")
            Assert.That(Boolean.Parse outcome["undeletedAnsweredOk"], Is.True, "After the undelete, the first deletion's reminder answers Ok.")

            Assert.That(
                Boolean.Parse outcome["undeletedErasedNothing"],
                Is.True,
                "After the undelete, the first deletion's reminder erases nothing and writes no event, though its deletion's record names it."
            )

            Assert.That(Boolean.Parse outcome["otherIdAnsweredOk"], Is.True, "A reminder for the current deletion with another ID answers Ok.")

            Assert.That(
                Boolean.Parse outcome["otherIdErasedNothing"],
                Is.True,
                "A reminder for the current deletion with another ID erases nothing and writes no event, though its deadline has passed."
            )

            Assert.That(Boolean.Parse outcome["armed"], Is.True, "Each committed LogicalDeleted names a stored reminder.")
            Assert.That(Boolean.Parse outcome["distinct"], Is.True, "The two deletions recorded different reminders.")
            Assert.That(Boolean.Parse outcome["bothDue"], Is.True, "Both recorded deadlines have passed before the deliveries.")
            Assert.That(Boolean.Parse outcome["firstAnsweredOk"], Is.True, "The replaced deletion's reminder answers Ok, so the service deletes it.")
            Assert.That(Boolean.Parse outcome["firstErasedNothing"], Is.True, "The replaced deletion's reminder erases nothing.")
            Assert.That(Boolean.Parse outcome["firstEventsUnchanged"], Is.True, "The replaced deletion's reminder writes no event.")
            Assert.That(Boolean.Parse outcome["secondAnsweredOk"], Is.True, "The current deletion's reminder answers Ok.")
            Assert.That(Boolean.Parse outcome["erased"], Is.True, "After the current deletion's reminder, storage holds only the small record."))

    /// #1220: a delete whose event write fails after its reminder is stored leaves no LogicalDeleted. When the same request
    /// is retried and commits, the failed attempt's reminder, past its deadline, erases nothing and leaves the committed
    /// deletion and its reminder as they were; the committed reminder then erases the repository once.
    [<Test>]
    member _.``a failed delete write's reminder can't erase a retried delete, and the committed reminder still erases``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.FailedWriteThenRetry

        Assert.Multiple (fun () ->
            Assert.That(Boolean.Parse outcome["firstOk"], Is.False, "The first attempt's event write fails.")
            Assert.That(Boolean.Parse outcome["firstStored"], Is.True, "The failed attempt stored exactly one reminder.")
            Assert.That(Int32.Parse outcome["reloadedDeletes"], Is.EqualTo 0, "Storage holds no LogicalDeleted after the failed attempt.")
            Assert.That(Boolean.Parse outcome["notDeletedBeforeRetry"], Is.True, "A new activation loads the repository as not deleted.")
            Assert.That(Boolean.Parse outcome["retryOk"], Is.True, "The retried delete commits.")
            Assert.That(Boolean.Parse outcome["committedArmed"], Is.True, "The committed LogicalDeleted names a stored reminder.")
            Assert.That(Boolean.Parse outcome["firstIsOther"], Is.True, "The failed attempt's reminder isn't the committed one.")
            Assert.That(Boolean.Parse outcome["firstDue"], Is.True, "The failed attempt's reminder is past its deadline.")
            Assert.That(Boolean.Parse outcome["committedDue"], Is.True, "The committed deadline has passed.")
            Assert.That(Boolean.Parse outcome["firstAnsweredOk"], Is.True, "The failed attempt's reminder answers Ok, so the service deletes it.")
            Assert.That(Boolean.Parse outcome["firstErasedNothing"], Is.True, "The failed attempt's reminder erases nothing.")

            Assert.That(
                Boolean.Parse outcome["committedUntouched"],
                Is.True,
                "After the failed attempt's reminder, storage and the committed reminder are unchanged."
            )

            Assert.That(Boolean.Parse outcome["committedAnsweredOk"], Is.True, "The committed reminder answers Ok.")
            Assert.That(Boolean.Parse outcome["erased"], Is.True, "After the committed reminder, storage holds only the small record."))

    /// #1220: a LogicalDeleted stored before deletions recorded their reminder is still erased by a reminder with its
    /// correlation ID, as the #1162 check alone decided then, so a pending deletion from an earlier version isn't lost.
    [<Test>]
    member _.``a repository deletion stored before reminders were recorded is still erased by its reminder``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.LegacyDeletionErases
        Assert.That(Boolean.Parse outcome["answeredOk"], Is.True, "The delivery answers Ok.")
        Assert.That(Boolean.Parse outcome["erased"], Is.True, "The earlier version's pending deletion is erased.")

    /// #1319: runs one permanent-deletion case and requires every outcome it reports to be true.
    [<TestCase(PhysicalDeletionActorChild.RetiredId)>]
    [<TestCase(PhysicalDeletionActorChild.RetiredIdLostWrite)>]
    [<TestCase(PhysicalDeletionActorChild.RetiredIdFailedWrite)>]
    [<TestCase(PhysicalDeletionActorChild.RetiredIdByCommand)>]
    [<TestCase(PhysicalDeletionActorChild.RetiredIdNameCheck)>]
    member _.``a permanently deleted repository keeps only the record that retires its ID``(scenario: string) =
        let outcome = runChild "repository" scenario

        Assert.Multiple (fun () ->
            for pair in outcome do
                Assert.That(Boolean.Parse pair.Value, Is.True, $"{scenario}: {pair.Key}"))

    /// #1220: a delete with Force opens no live-branch query, even when one is available.
    [<Test>]
    member _.``a repository delete with force makes no live-branch read``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.ForceDeleteSkipsLiveBranchRead
        Assert.That(Int32.Parse outcome["opens"], Is.EqualTo 0, "Force opens no live-branch query.")
        Assert.That(Boolean.Parse outcome["deleted"], Is.True, "Force deletes without reading for a live branch.")
        Assert.That(Int32.Parse outcome["reminders"], Is.EqualTo 1, "One reminder.")
        Assert.That(Int32.Parse outcome["logicalDeletes"], Is.EqualTo 1, "One LogicalDeleted.")

    /// #1220: an empty first page with more results isn't an empty result; a live Branch on the next page refuses.
    [<Test>]
    member _.``a live branch on the query's second page refuses a delete without force``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.LiveBranchOnSecondPage
        Assert.That(Boolean.Parse outcome["deleted"], Is.False, "A live Branch on the second page refuses the delete.")
        Assert.That(Int32.Parse outcome["reads"], Is.EqualTo 2, "Both pages were read.")
        Assert.That(Int32.Parse outcome["logicalDeletes"], Is.EqualTo 0, "No LogicalDeleted.")
        Assert.That(Int32.Parse outcome["eventDelta"], Is.Zero, "The Repository event count stays unchanged.")
        Assert.That(Int32.Parse outcome["reminders"], Is.Zero, "A refused delete creates no Reminder.")

    /// #1220: a query that completes after empty pages is an empty result, so a delete without Force proceeds.
    [<Test>]
    member _.``empty pages from a completed query let a delete without force proceed``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.EmptyPagesThenComplete
        Assert.That(Boolean.Parse outcome["deleted"], Is.True, "A completed empty query lets the delete proceed.")
        Assert.That(Int32.Parse outcome["opens"], Is.EqualTo 1, "One live-branch query.")
        Assert.That(Int32.Parse outcome["reads"], Is.EqualTo 2, "Every page was read.")
        Assert.That(Int32.Parse outcome["logicalDeletes"], Is.EqualTo 1, "One LogicalDeleted.")

    /// #1220: undeleting a repository makes its live Branch and that Branch's Save readable again, and a Branch deleted
    /// before the repository stays deleted. Delete and undelete write only the Repository's record. #1319: when the undelete
    /// came before the recovery deadline, the deletion's own reminder delivered after that deadline changes none of this.
    /// Every assertion is checked, so a failure names each outcome that broke.
    [<Test>]
    member _.``undeleting a repository restores its live branch and save, and a deleted branch stays deleted``() =
        let outcome = runChild "repository" PhysicalDeletionActorChild.UndeleteRestoresBranches

        Assert.Multiple (fun () ->
            Assert.That(Boolean.Parse outcome["deleted"], Is.True, "The delete with Force succeeds.")
            Assert.That(Boolean.Parse outcome["branchGateRefusedWhileDeleted"], Is.True, "While deleted, the gate refuses /branch/get.")
            Assert.That(Boolean.Parse outcome["saveGateRefusedWhileDeleted"], Is.True, "While deleted, the gate refuses /branch/getReference.")
            Assert.That(Boolean.Parse outcome["undeleted"], Is.True, "The undelete succeeds.")
            Assert.That(Boolean.Parse outcome["undeletedBeforeDeadline"], Is.True, "The undelete came before the recorded deadline.")
            Assert.That(Boolean.Parse outcome["oldReminderDue"], Is.True, "The old reminder is delivered after its recorded deadline.")
            Assert.That(Boolean.Parse outcome["oldReminderAnsweredOk"], Is.True, "The old reminder answers Ok, so the service deletes it.")
            Assert.That(Boolean.Parse outcome["repositoryKept"], Is.True, "The old reminder leaves the Repository's stored events as they were.")
            Assert.That(Boolean.Parse outcome["branchGateRefused"], Is.False, "After undelete, /branch/get runs.")
            Assert.That(Boolean.Parse outcome["liveBranchDeleted"], Is.False, "The live Branch is not deleted.")
            Assert.That(Boolean.Parse outcome["liveBranchLatestSaveIsSave"], Is.True, "The live Branch's latest Save is its original Save.")
            Assert.That(Boolean.Parse outcome["saveGateRefused"], Is.False, "After undelete, /branch/getReference runs.")
            Assert.That(Boolean.Parse outcome["saveDeleted"], Is.False, "The original Save is not deleted.")
            Assert.That(Boolean.Parse outcome["saveReferenceIsSave"], Is.True, "The Reference actor answers the original Save.")
            Assert.That(Boolean.Parse outcome["goneBranchDeleted"], Is.True, "The Branch deleted earlier stays deleted.")
            Assert.That(Boolean.Parse outcome["recordsUnchanged"], Is.True, "No Branch or Reference record was written.")

            Assert.That(
                Boolean.Parse outcome["liveBranchFound"],
                Is.True,
                "The live-branch probe finds the restored live Branch, so deleting the repository again needs Force."
            ))

/// #1220: a repository delete without Force proceeds only when the live-branch query completes and finds no live Branch.
[<Parallelizable(ParallelScope.All)>]
type RepositoryDeleteWithoutForceTests() =

    static let command = Repository.RepositoryCommand.DeleteLogical(false, "test")

    /// Decides the delete with an injected query, and returns the decision and how many times the query ran.
    static let decideAsync (query: unit -> Task<bool>) =
        task {
            let mutable calls = 0

            let counted () =
                calls <- calls + 1
                query ()

            let! decision = Grace.Actors.Repository.decideDeleteWithoutForce counted command "delete"
            return decision, calls
        }

    /// The error message of a refused delete, or fails when the delete proceeds.
    static let refusal decision =
        match decision with
        | Ok _ ->
            Assert.Fail("The delete proceeded.")
            String.Empty
        | Error (error: GraceError) -> error.Error

    [<Test>]
    member _.``an empty result from a completed query lets the delete proceed``() =
        task {
            let! decision, calls = decideAsync (fun () -> Task.FromResult false)

            match decision with
            | Ok decided -> Assert.That(decided, Is.EqualTo command)
            | Error error -> Assert.Fail($"The delete was refused: {error.Error}")

            Assert.That(calls, Is.EqualTo 1, "One live-branch query.")
        }

    [<Test>]
    member _.``a live branch refuses the delete``() =
        task {
            let! decision, calls = decideAsync (fun () -> Task.FromResult true)

            Assert.That(
                refusal decision,
                Is.EqualTo(
                    Grace.Shared.Validation.Errors.RepositoryError.getErrorMessage Grace.Shared.Validation.Errors.RepositoryError.RepositoryContainsBranches
                )
            )

            Assert.That(calls, Is.EqualTo 1, "One live-branch query.")
        }
