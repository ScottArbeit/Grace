namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Types
open Grace.Types.Common
open Grace.Types.Reminder
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Reflection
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

/// An actor's event list over scripted durable storage: writes can be made to fail, and clears are counted.
type PhysicalDeletionTestState<'TEvent>(durable: seq<'TEvent>, failWrites: bool) =
    let durableEvents = List<'TEvent>(durable)
    let mutable activationEvents = List<'TEvent>(durableEvents)
    let mutable clearCount = 0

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

        member _.WriteStateAsync() =
            if failWrites then
                Task.FromException(InvalidOperationException("simulated event write failure"))
            else
                durableEvents.Clear()
                durableEvents.AddRange activationEvents
                Task.CompletedTask

        member _.ClearStateAsync() =
            clearCount <- clearCount + 1
            durableEvents.Clear()
            activationEvents.Clear()
            Task.CompletedTask

/// One actor kind under test: how to build it over a state and what its delete-related events and reminder look like.
type PhysicalDeletionTestKind<'TEvent> =
    {
        Name: string
        Create: PhysicalDeletionTestState<'TEvent> -> Grain
        Stored: 'TEvent
        LogicalDeleted: CorrelationId -> 'TEvent
        ReminderState: CorrelationId -> ReminderState
    }

/// Covers #1162's failed-write case through the real Owner, Organization and Repository actors. A logical delete
/// schedules its reminder before writing LogicalDeleted. If that write fails, the activation still holds the unwritten
/// event in memory, and a reminder that reached that activation would see a matching deletion and erase the record.
/// Orleans sends a message to a new activation, which loads storage, once the current one has asked to deactivate, so
/// the tests deliver the reminder the same way: to the same activation unless it retired, otherwise to a new one.
[<NonParallelizable>]
type PhysicalDeletionFailedWriteTests() =

    let mutable originalLoggerFactory: Microsoft.Extensions.Logging.ILoggerFactory = null

    let metadata correlationId = EventMetadata.New correlationId "test"

    let owner: PhysicalDeletionTestKind<Owner.OwnerEvent> =
        {
            Name = "owner"
            Create = fun state -> Grace.Actors.Owner.OwnerActor(state) :> Grain
            Stored = { Event = Owner.OwnerEventType.DescriptionSet "kept"; Metadata = metadata "stored" }
            LogicalDeleted = fun correlationId -> { Event = Owner.OwnerEventType.LogicalDeleted(true, "test"); Metadata = metadata correlationId }
            ReminderState = fun correlationId -> ReminderState.OwnerPhysicalDeletion { DeleteReason = "test"; CorrelationId = correlationId }
        }

    let organization: PhysicalDeletionTestKind<Organization.OrganizationEvent> =
        {
            Name = "organization"
            Create = fun state -> Grace.Actors.Organization.OrganizationActor(state) :> Grain
            Stored = { Event = Organization.OrganizationEventType.DescriptionSet "kept"; Metadata = metadata "stored" }
            LogicalDeleted = fun correlationId -> { Event = Organization.OrganizationEventType.LogicalDeleted(true, "test"); Metadata = metadata correlationId }
            ReminderState = fun correlationId -> ReminderState.OrganizationPhysicalDeletion { DeleteReason = "test"; CorrelationId = correlationId }
        }

    let repository: PhysicalDeletionTestKind<Repository.RepositoryEvent> =
        {
            Name = "repository"
            Create = fun state -> Grace.Actors.Repository.RepositoryActor(state, null) :> Grain
            Stored = { Event = Repository.RepositoryEventType.DescriptionSet "kept"; Metadata = metadata "stored" }
            LogicalDeleted = fun correlationId -> { Event = Repository.RepositoryEventType.LogicalDeleted(true, "test"); Metadata = metadata correlationId }
            ReminderState = fun correlationId -> ReminderState.RepositoryPhysicalDeletion { DeleteReason = "test"; CorrelationId = correlationId }
        }

    /// Builds the actor over `state` with a real grain identity, and returns what records its deactivation requests.
    let activate (kind: PhysicalDeletionTestKind<'TEvent>) (state: PhysicalDeletionTestState<'TEvent>) =
        let actor = kind.Create state
        let deactivations = PhysicalDeletionTestDeactivations()
        let grainId = GrainId.Create(GrainType.Create("grace-test"), GrainIdKeyExtensions.CreateGuidKey(Guid.NewGuid()))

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

        actor, deactivations

    /// Applies one event through the actor's own ApplyEvent, the step every command ends with. It is private to the
    /// actor, so the test reaches it by reflection instead of rebuilding the command path's Cosmos and Orleans calls.
    let applyEventAsync (actor: Grain) (event: 'TEvent) =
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

    /// Delivers a physical-deletion reminder to the actor and requires it to answer Ok.
    let deliverAsync (kind: PhysicalDeletionTestKind<'TEvent>) (actor: Grain) (deleteCorrelationId: CorrelationId) =
        task {
            let reminder =
                { ReminderDto.Default with
                    ReminderType = ReminderTypes.PhysicalDeletion
                    ReminderTime = Instant.FromUtc(2026, 12, 10, 0, 0)
                    CorrelationId = deleteCorrelationId
                    State = kind.ReminderState deleteCorrelationId
                }

            let! result =
                (box actor :?> IGraceReminderWithGuidKey)
                    .ReceiveReminderAsync reminder

            match result with
            | Ok () -> ()
            | Error error -> Assert.Fail($"{kind.Name}: the reminder failed: {error.Error}")
        }

    /// A delete whose LogicalDeleted write fails, then its reminder: nothing is erased, and storage is unchanged.
    let assertFailedDeleteWriteErasesNothingAsync (kind: PhysicalDeletionTestKind<'TEvent>) =
        task {
            let state = PhysicalDeletionTestState<'TEvent>([ kind.Stored ], true)
            let actor, deactivations = activate kind state

            do! applyEventAsync actor (kind.LogicalDeleted "delete")

            let retired = deactivations.Requests > 0

            // Orleans delivers the next message to a new activation once this one has asked to deactivate.
            let receivingState = if retired then state.Reactivated() else state
            let receiver = if retired then fst (activate kind receivingState) else actor

            do! deliverAsync kind receiver "delete"

            Assert.That(receivingState.ClearCount, Is.EqualTo 0, $"{kind.Name}: a deletion that was never stored must not erase. Retired: {retired}.")
            Assert.That(receivingState.DurableEvents, Is.EqualTo [ kind.Stored ], $"{kind.Name}: storage keeps what it held.")
        }

    /// A stored deletion's reminder still erases, so the failed-write tests can't pass because nothing ever erases.
    let assertStoredDeleteErasesAsync (kind: PhysicalDeletionTestKind<'TEvent>) =
        task {
            let state =
                PhysicalDeletionTestState<'TEvent>(
                    [
                        kind.Stored
                        kind.LogicalDeleted "delete"
                    ],
                    false
                )

            let actor, _ = activate kind state

            do! deliverAsync kind actor "delete"

            Assert.That(state.ClearCount, Is.EqualTo 1, $"{kind.Name}: a stored, current deletion's reminder erases.")
        }

    /// Gives the actors a logger; Grace.Actors' context reads it when an actor is built.
    [<OneTimeSetUp>]
    member _.SetUp() =
        originalLoggerFactory <- Grace.Actors.Context.loggerFactory
        Grace.Actors.Context.setLoggerFactory NullLoggerFactory.Instance

    /// Restores the logger the setup replaced.
    [<OneTimeTearDown>]
    member _.TearDown() = Grace.Actors.Context.setLoggerFactory originalLoggerFactory

    [<Test>]
    member _.``an owner whose delete write failed survives the delete's reminder``() = assertFailedDeleteWriteErasesNothingAsync owner

    [<Test>]
    member _.``an organization whose delete write failed survives the delete's reminder``() = assertFailedDeleteWriteErasesNothingAsync organization

    [<Test>]
    member _.``a repository whose delete write failed survives the delete's reminder``() = assertFailedDeleteWriteErasesNothingAsync repository

    [<Test>]
    member _.``an owner's stored deletion is still erased by its reminder``() = assertStoredDeleteErasesAsync owner

    [<Test>]
    member _.``an organization's stored deletion is still erased by its reminder``() = assertStoredDeleteErasesAsync organization

    [<Test>]
    member _.``a repository's stored deletion is still erased by its reminder``() = assertStoredDeleteErasesAsync repository

namespace global

open Grace.Shared
open NUnit.Framework
open System

/// Lets Grace.Actors' process-wide context load in this test process, whichever test reaches it first. The context
/// builds a Blob client from Grace.Shared's Azure settings, which are read once per process, so they are supplied before
/// any test runs: local debug mode and Azurite's public development-storage value, each only when the variable is unset.
/// No test connects to storage. The physical-deletion actor tests (#1162) are the first unit tests to build Owner,
/// Organization and Repository actors.
[<SetUpFixture>]
type GraceServerUnitTestsActorContextSetup() =

    let settings =
        [
            Constants.EnvironmentVariables.DebugEnvironment, "Local"
            Constants.EnvironmentVariables.AzureStorageConnectionString, "UseDevelopmentStorage=true"
        ]

    let mutable supplied: string list = []

    /// Supplies each unset setting before any test in the assembly runs.
    [<OneTimeSetUp>]
    member _.SupplyActorContextSettings() =
        for name, value in settings do
            if String.IsNullOrEmpty(Environment.GetEnvironmentVariable name) then
                Environment.SetEnvironmentVariable(name, value)
                supplied <- name :: supplied

    /// Removes only the settings this setup supplied.
    [<OneTimeTearDown>]
    member _.RemoveSuppliedSettings() =
        for name in supplied do
            Environment.SetEnvironmentVariable(name, null)
