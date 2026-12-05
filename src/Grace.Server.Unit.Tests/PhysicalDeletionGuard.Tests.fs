namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Shared.Constants
open Grace.Shared.Utilities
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
        Undeleted: CorrelationId -> 'TEvent
        ReminderState: CorrelationId -> ReminderState
        /// Puts a deleted-state entry for the actor's ID in this process's cache, as a delete or undelete check would.
        CacheDeletedState: Guid -> string -> unit
        /// Reads the deleted-state entry for the actor's ID from this process's cache.
        CachedDeletedState: Guid -> string option
    }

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

    let private metadata correlationId = EventMetadata.New correlationId "test"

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
        }

    /// Builds the actor over `state` with a real grain identity, and returns what records its deactivation requests.
    let private activate (kind: PhysicalDeletionTestKind<'TEvent>) (state: PhysicalDeletionTestState<'TEvent>) =
        let actor = kind.Create state
        let deactivations = PhysicalDeletionTestDeactivations()
        let key = Guid.NewGuid()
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

            return deactivations.Requests > 0, state.ClearCount, state.DurableEvents.Count > 0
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
                state.ClearCount = 1
                && (kind.CachedDeletedState key).IsNone

            return goneAfterDelete, goneAfterUndelete, goneAfterErase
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
                        let! retired, clears, durableKept = storedDeleteAsync kind
                        return $"retired={retired} clears={clears} durableKept={durableKept}"
                    | CacheFollowsDeletedState ->
                        let! afterDelete, afterUndelete, afterErase = cacheFollowsDeletedStateAsync kind
                        return $"goneAfterDelete={afterDelete} goneAfterUndelete={afterUndelete} goneAfterErase={afterErase}"
                    | other -> return failwith $"Unknown scenario {other}."
                }

            let outcome =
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
        Assert.That(Int32.Parse outcome["clears"], Is.EqualTo 1, $"{kind}: a stored, current deletion's reminder erases.")

    /// Delete, undelete and erase each drop the cached deleted state, so the next delete or undelete check asks the
    /// actor instead of a cached answer from before the change. The stale answer made an undelete right after a delete
    /// fail with "is not deleted".
    let assertCacheFollowsDeletedState kind =
        let outcome = runChild kind PhysicalDeletionActorChild.CacheFollowsDeletedState
        Assert.That(Boolean.Parse outcome["goneAfterDelete"], Is.True, $"{kind}: a delete drops the cached not-deleted answer.")
        Assert.That(Boolean.Parse outcome["goneAfterUndelete"], Is.True, $"{kind}: an undelete drops the cached deleted answer.")
        Assert.That(Boolean.Parse outcome["goneAfterErase"], Is.True, $"{kind}: an erase drops the cached answer.")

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
