namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Owner
open Grace.Types.Reminder
open Grace.Server.Unit.Tests
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Threading.Tasks

/// Verify the Owner name that a subsequent request can use after physical deletion.
[<NonParallelizable>]
type OwnerNameDeletionTests() =
    /// Exercise both permanent deletion callers against warmed names and the histories a fresh activation would read.
    [<TestCase("command", false)>]
    [<TestCase("reminder", false)>]
    [<TestCase("command", true)>]
    [<TestCase("reminder", true)>]
    [<TestCase("stale", false)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OwnerNameAfterDeletion(path: string, failFirst: bool) =
        let id, other, replacement = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let current, former = $"Current-{id:N}", $"Former-{id:N}"
        let key = current.ToLowerInvariant()
        let mutable grains = Map [ key, id; former.ToLowerInvariant(), other ]
        let clears = ResizeArray<string>()
        let mutable failClear = failFirst

        let factory =
            ActorTestHarness.grainFactory (fun kind raw ->
                if kind <> typeof<IOwnerNameActor> then
                    failwith $"Unexpected grain {kind.Name}"

                let name = unbox<string> raw

                ActorTestHarness.dispatchProxy<IOwnerNameActor>(fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "GetOwnerId" -> box (Task.FromResult(Map.tryFind name grains))
                    | "SetOwnerId" ->
                        grains <- Map.add name (unbox arguments[0]) grains
                        box Task.CompletedTask
                    | "ClearOwnerId" ->
                        clears.Add name

                        if failClear then
                            box (Task.FromException(InvalidOperationException("name clear failed")))
                        else
                            grains <- Map.remove name grains
                            box Task.CompletedTask
                    | methodName -> failwith methodName)
                |> box)

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let previous = Context.pubSubSettings, Context.actorStateStorageProvider, Context.cosmosContainer
                /// Build the history loaded before deletion.
                let event value correlation : OwnerEvent = { Event = value; Metadata = EventMetadata.New correlation "test" }

                let history =
                    [
                        event (OwnerEventType.Created(id, former)) "create"
                        event (OwnerEventType.NameSet current) "rename"
                        event (OwnerEventType.LogicalDeleted(true, "test")) "delete"
                    ]

                let mutable state = PhysicalDeletionTestState(history, false)
                let newState = PhysicalDeletionTestState<OwnerEvent>([], false)

                let container =
                    RecordingCosmosContainer(fun _ ->
                        [
                            Ok
                                [|
                                    for saved in [ state; newState ] do
                                        if saved.DurableEvents.Count > 0 then
                                            yield box (Services.OwnerEventValue(State = saved.DurableEvents.ToArray()))
                                |]
                        ])

                /// Reload the Owner from saved events, including on retry.
                let activate ownerId saved =
                    task {
                        let actor = Grace.Actors.Owner.OwnerActor(saved)

                        ActorTestHarness.attachGrain
                            actor
                            (GrainId.Create(GrainType.Create("owner"), GrainIdKeyExtensions.CreateGuidKey ownerId))
                            factory
                            ignore

                        do! actor.OnActivateAsync Threading.CancellationToken.None
                        return actor
                    }

                /// Commands return errors, while a failed reminder propagates the clear exception.
                let delete () =
                    task {
                        let! actor = activate id state

                        if path = "command" then
                            let! result = (actor :> IOwnerActor).Handle OwnerCommand.DeletePhysical (EventMetadata.New "erase" "test")
                            return Result.isOk result
                        else
                            let correlation = if path = "stale" then "earlier" else "delete"

                            let reminder =
                                { ReminderDto.Default with
                                    ReminderType = ReminderTypes.PhysicalDeletion
                                    CorrelationId = correlation
                                    State = ReminderState.OwnerPhysicalDeletion { DeleteReason = "test"; CorrelationId = correlation }
                                }

                            try
                                let! result = (actor :> IGraceReminderWithGuidKey).ReceiveReminderAsync reminder
                                return Result.isOk result
                            with :? InvalidOperationException as ex when ex.Message = "name clear failed" ->
                                return false
                    }

                try
                    Context.setPubSubSettings GracePubSubSettings.Empty
                    Context.setCosmosContainer container
                    Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                    /// Resolve through both caches and the synthetic query results.
                    let resolve name = Services.resolveOwnerId "" name "lookup"
                    let! warm = resolve (current.ToUpperInvariant())
                    Assert.That(warm, Is.EqualTo(Some(string id)))
                    let! held = resolve former
                    Assert.That(held, Is.EqualTo(Some(string other)))

                    if failFirst then
                        let! succeeded = delete ()
                        Assert.That(succeeded, Is.False, "A failed name clear must stop deletion.")
                        Assert.That(clears, Is.EqualTo [ key ])
                        Assert.That(state.ClearCount, Is.Zero)
                        Assert.That(state.DurableEvents, Is.EqualTo history)
                        state <- state.Reactivated()
                        failClear <- false
                        clears.Clear()

                    let! succeeded = delete ()
                    Assert.That(succeeded, Is.True)
                    let! found = resolve current

                    if path = "stale" then
                        Assert.That(found, Is.EqualTo(Some(string id)))
                        Assert.That(clears, Is.Empty)
                        Assert.That(state.DurableEvents, Is.EqualTo history)
                    else
                        Assert.That(found, Is.EqualTo(None: string option), "The warmed name must no longer resolve.")
                        Assert.That(state.ClearCount, Is.EqualTo 1)
                        Assert.That(clears, Is.EqualTo [ key ])
                        Assert.That(grains[former.ToLowerInvariant()], Is.EqualTo other)
                        Assert.That(memoryCache.GetOwnerNameEntry former, Is.EqualTo(Some other))
                        let! taken = Services.ownerNameExists None current "check"
                        Assert.That(taken, Is.False)
                        let! next = activate replacement newState
                        let! created = (next :> IOwnerActor).Handle (OwnerCommand.Create(replacement, key)) (EventMetadata.New "reuse" "test")
                        Assert.That(Result.isOk created, Is.True)
                        let! reused = resolve current
                        Assert.That(reused, Is.EqualTo(Some(string replacement)))
                finally
                    let settings, provider, cosmos = previous
                    Context.setPubSubSettings settings
                    Context.setActorStateStorageProvider provider
                    Context.setCosmosContainer cosmos

                    for name in [ former; current ] do
                        memoryCache.RemoveOwnerNameEntry name

                    for ownerId in [ id; other; replacement ] do
                        memoryCache.RemoveOwnerIdEntry ownerId
            }
            :> Task)
