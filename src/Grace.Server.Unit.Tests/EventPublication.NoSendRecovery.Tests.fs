namespace Grace.Server.Unit.Tests

open Microsoft.Azure.Cosmos
open System.IO
open System.Net
open System.Text

/// Lets the Branch grain test, which is in the other test namespace, reuse this namespace's private change feed container.
module internal NoSendRecoveryFeed =

    /// Answers one pull with the given document versions as one page that ends at the continuation "after".
    let page (documents: string seq) : Container =
        let entries =
            documents
            |> Seq.map (fun document -> $"""{{"metadata":{{"operationType":"replace"}},"current":{document}}}""")
            |> String.concat ","

        let json = $"""{{"Documents":[{entries}]}}"""
        let response = new ResponseMessage(HttpStatusCode.OK, Content = new MemoryStream(Encoding.UTF8.GetBytes json))
        response.Headers[ "x-ms-continuation" ] <- "after"
        ChangeFeedContainer([ response ])

namespace Grace.Server.Tests

open Azure.Messaging.ServiceBus
open Grace.Actors.Constants
open Grace.Server.EventPublication
open Grace.Shared
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Reference
open Grace.Types.Visibility
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

/// Covers Branch events that Grace saved but never sent (#1448). The Branch grain, its stored document, the range
/// checkpoint and publishNext are Grace's own code. Grace has no projection yet, so the one here stands in for it.
[<NonParallelizable>]
type EventPublicationNoSendRecoveryTests() =
    let branchId = Guid.Parse "44444444-1448-4000-8000-000000000001"
    let repositoryId = Guid.Parse "11111111-1448-4000-8000-000000000001"

    /// The history that was already sent before the saved continuation.
    let sentHistory () =
        let created = EventMetadata.New "created" "user:test"
        created.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize ReferenceDto.Default

        List<BranchEvent>(
            [
                {
                    BranchEvent.Event =
                        BranchEventType.Created(
                            branchId,
                            BranchName "feature",
                            Guid.Empty,
                            Guid.Empty,
                            Guid.NewGuid(),
                            Guid.NewGuid(),
                            repositoryId,
                            [| ReferenceType.Save |],
                            ResourceVisibility.Public,
                            ResourceOwnership.RepositoryOwned,
                            UserId String.Empty
                        )
                    Metadata = created
                }
                { BranchEvent.Event = BranchEventType.LogicalDeleted(false, "test", false, None); Metadata = EventMetadata.New "delete" "user:test" }
            ]
        )

    /// Writes the Branch's history as Cosmos grain storage does. The shared helper labels every document as a counter.
    let toDocument (events: List<BranchEvent>) =
        let document = JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument events)
        document["GrainType"] <- JsonValue.Create StateName.Branch
        document.ToJsonString()

    /// Hold the reply after commit until the test cancels the simulated process to release its name locks.
    let stopAfterSave (stop: CancellationToken) (stored: IPersistentState<List<BranchEvent>>) =
        { new IPersistentState<List<BranchEvent>> with
            member _.State
                with get () = stored.State
                and set value = stored.State <- value

            member _.Etag = stored.Etag
            member _.RecordExists = stored.RecordExists
            member _.ReadStateAsync() = stored.ReadStateAsync()
            member _.ClearStateAsync() = stored.ClearStateAsync()

            member _.WriteStateAsync() =
                task {
                    do! stored.WriteStateAsync()
                    do! Task.Delay(Timeout.Infinite, stop)
                }
        }

    /// Routes by stored type. A document holds the whole history, and each Branch write appends one event, so only the
    /// last event is new in this version. An unregistered type stops the page instead of being skipped.
    let project (document: JsonElement) =
        match document.GetProperty("GrainType").GetString() with
        | StateName.Branch ->
            let events = JsonSerializer.Deserialize<List<BranchEvent>>(document.GetProperty "State", Constants.JsonSerializerOptions)
            let body = JsonSerializer.SerializeToUtf8Bytes(GraceEvent.BranchEvent events[events.Count - 1], Constants.JsonSerializerOptions)

            [|
                ServiceBusMessage(body, MessageId = $"Branch/{branchId}/{events.Count - 1}")
            |]
        | other -> invalidOp $"No change feed projection is registered for {other}."

    /// Two activations in turn save an event and never send it. A new worker then sends exactly those two events, in the
    /// order they were saved, with the bodies the grain would have sent, and doesn't resend the earlier history.
    [<TestCase(true, TestName = "ANewWorkerSendsBranchEventsWhoseProcessStoppedAfterTheSave")>]
    [<TestCase(false, TestName = "ANewWorkerSendsBranchEventsWhoseSaveLostItsReply")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ANewWorkerSendsSavedBranchEventsThatWereNeverSent(processStops: bool) =
        task {
            let document =
                StoredGrainDocument<List<BranchEvent>>(
                    (toDocument >> box),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> stored)),
                    (fun () -> List<BranchEvent>())
                )

            document.Document <- Some(box (toDocument (sentHistory ())))

            if not processStops then
                document.AfterCommit <- fun _ -> raise (TimeoutException "The save's reply was lost.")

            let versions = ResizeArray<string>()

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchNameActor> then
                        box (Grace.Actors.BranchName.BranchNameActor())
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor>
                         && unbox<Guid> key = repositoryId then
                        box (ActorTestHarness.readOnlyRepository repositoryId (fun () -> "main"))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            /// Sends one command to a new activation, which saves its event and never reaches its send. Returns the body
            /// that send would have carried.
            let saveWithoutSending command event correlationId =
                task {
                    let stored = document.Activate()

                    use stop = new CancellationTokenSource()
                    let grain = Grace.Actors.Branch.BranchActor(if processStops then stopAfterSave stop.Token stored else stored)

                    let grainId = GrainId.Create(GrainType.Create "branch", GrainIdKeyExtensions.CreateGuidKey branchId)
                    ActorTestHarness.attachGrain grain grainId factory ignore
                    do! grain.OnActivateAsync CancellationToken.None

                    let metadata = EventMetadata.New correlationId "user:test"
                    let writes = document.Writes

                    // Stop the individual Branch turn at the write, before the coordinator sees a reply.
                    let handled =
                        task {
                            if Grace.Actors.BranchRelationships.structural command then
                                RequestContext.Set(nameof RepositoryId, repositoryId)

                                let! result, _ =
                                    (grain :> Grace.Actors.BranchRelationships.IStep)
                                        .Apply(repositoryId, stored.Etag, command, metadata, None)

                                return result
                            else
                                return!
                                    (grain :> Grace.Actors.Interfaces.IBranchActor)
                                        .Handle
                                        command
                                        metadata
                        }

                    if processStops then
                        Assert.That(handled.IsCompleted, Is.False, "The grain is still waiting for its save.")
                        stop.Cancel()
                        let! _ = handled
                        ()
                    else
                        let! answer = handled
                        Assert.That(Result.isError answer, Is.True, "The caller is told the command failed.")

                    Assert.That(document.Writes, Is.EqualTo(writes + 1), "The event was saved.")
                    versions.Add(unbox<string> document.Document.Value)

                    return JsonSerializer.Serialize<GraceEvent>(GraceEvent.BranchEvent { Event = event; Metadata = metadata }, Constants.JsonSerializerOptions)
                }

            let table = InMemoryCheckpointTable()

            let! _ =
                RangeCheckpoint(table, "stream", "range")
                    .Initialize("before", CancellationToken.None)

            let unsent = ResizeArray<string>()

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let! undeleted = saveWithoutSending BranchCommand.Undelete BranchEventType.Undeleted "undelete"
                        unsent.Add undeleted
                        let name = BranchName "renamed"
                        let previous = Grace.Actors.Context.cosmosContainer

                        try
                            Grace.Actors.Context.setCosmosContainer (Grace.Server.Unit.Tests.RecordingCosmosContainer(fun _ -> [ Ok [||] ]))
                            let! renamed = saveWithoutSending (BranchCommand.SetName name) (BranchEventType.NameSet name) "rename"
                            unsent.Add renamed
                        finally
                            Grace.Actors.Context.setCosmosContainer previous
                    })

            let sent = ResizeArray<ServiceBusMessage>()

            let sender =
                { new ServiceBusSender() with
                    override _.SendMessageAsync(message: ServiceBusMessage, _: CancellationToken) : Task =
                        sent.Add message
                        Task.CompletedTask
                }

            // The new worker shares only the checkpoint row and the feed with the process that stopped.
            let! position =
                RangeCheckpoint(table, "stream", "range")
                    .Claim CancellationToken.None

            Assert.That(position.Token, Is.EqualTo "before")
            let! _ = publishNext (Grace.Server.Unit.Tests.NoSendRecoveryFeed.page versions) position project sender CancellationToken.None

            Assert.That(
                sent
                |> Seq.map (fun message -> message.Body.ToString()),
                Is.EqualTo unsent
            )

            Assert.That(
                sent |> Seq.map (fun message -> message.MessageId),
                Is.EqualTo [ $"Branch/{branchId}/2"
                             $"Branch/{branchId}/3" ]
            )

            // The subscriber refuses an Undeleted event that doesn't record these, so the save has to include them.
            match JsonSerializer.Deserialize<GraceEvent>(sent[ 0 ].Body.ToString(), Constants.JsonSerializerOptions) with
            | GraceEvent.BranchEvent undeleted ->
                Assert.That(undeleted.Event, Is.EqualTo BranchEventType.Undeleted)
                Assert.That(undeleted.Metadata.Properties[nameof BranchId], Is.EqualTo(string branchId))
                Assert.That(undeleted.Metadata.Properties[nameof RepositoryId], Is.EqualTo(string repositoryId))
            | other -> Assert.Fail $"The first message was {other}."

            Assert.That(table.Saved.GetString "Continuation", Is.EqualTo "after")
        }
