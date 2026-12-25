namespace Grace.Server.Tests

open Azure.Messaging.ServiceBus
open Grace.Shared
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Events
open Grace.Types.Repository
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Linq
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

/// Covers the Service Bus message for a DirectoryVersion with many files (#1634). The DirectoryVersion grain and Grace's
/// publisher, settlement and event handler are real. The stored document and the Service Bus sender are in memory.
[<NonParallelizable>]
type DirectoryVersionNotificationTests() =
    let ownerId = Guid.Parse "16340000-0000-4000-8000-000000000001"
    let organizationId = Guid.Parse "16340000-0000-4000-8000-000000000002"
    let repositoryId = Guid.Parse "16340000-0000-4000-8000-000000000003"

    /// The largest message the Service Bus test namespace accepted when Issue #1634 was reported.
    let messageSizeLimit = 262_144

    /// Builds a DirectoryVersion with valid directory hashes and the given number of synthetic files.
    let directoryVersionWith fileCount =
        let files =
            List<FileVersion>(
                [
                    for index in 1..fileCount ->
                        FileVersion.CreateWithHashes
                            (RelativePath $"src/Components/Generated/GeneratedComponent{index:D5}.fs")
                            (Sha256Hash(index.ToString("x64")))
                            (Blake3Hash(index.ToString("x64")))
                            String.Empty
                            false
                            1024L
                ]
            )

        let relativePath = RelativePath "src/Components/Generated"
        let sha256Hash, blake3Hash = Grace.Actors.DirectoryVersion.computeDirectoryVersionHashesFromChildren relativePath [||] files

        DirectoryVersion.CreateWithHashes
            (Guid.NewGuid())
            ownerId
            organizationId
            repositoryId
            relativePath
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>())
            files
            (files.Sum(fun file -> file.Size))

    /// The property names of a JSON object.
    let namesOf (node: JsonNode) =
        node.AsObject()
        |> Seq.map (fun property -> property.Key)
        |> Seq.toArray

    /// The message body Grace would send if it published the stored event unchanged.
    let storedEventBody (stored: DirectoryVersionEvent) =
        JsonSerializer.SerializeToUtf8Bytes({| directoryVersionEvent = stored |}, Constants.JsonSerializerOptions)

    /// Gives one message body to Grace's settlement and event handler, and returns how the message was settled.
    let receive (message: ServiceBusMessage) =
        task {
            let settled = ResizeArray<string>()

            /// Records one settlement.
            let settle outcome =
                settled.Add outcome
                Task.CompletedTask

            let dependencies: Grace.Server.Notification.Subscriber.GraceEventSettlementDependencies =
                {
                    Parse = fun body -> Ok(JsonSerializer.Deserialize<GraceEvent>(body.ToStream(), Constants.JsonSerializerOptions))
                    Handle = fun graceEvent _ -> Grace.Server.Notification.Subscriber.handleEvent graceEvent
                    Complete = fun _ -> settle "complete"
                    Abandon = fun _ -> settle "abandon"
                    DeadLetter = fun _ _ _ -> settle "dead-letter"
                }

            do!
                Grace.Server.Notification.Subscriber.processGraceEventWith
                    dependencies
                    { MessageId = message.MessageId; CorrelationId = message.CorrelationId; DeliveryCount = 1 }
                    message.Body
                    CancellationToken.None

            return settled.ToArray()
        }

    /// Every event type other than Created is sent exactly as it is stored.
    static member UnchangedEventTypes: DirectoryVersionEventType array =
        [|
            DirectoryVersionEventType.RecursiveSizeSet 4096L
            DirectoryVersionEventType.LogicalDeleted "No longer needed."
            DirectoryVersionEventType.PhysicalDeleted
            DirectoryVersionEventType.Undeleted
        |]

    /// Subscribers see no change in the other DirectoryVersion events.
    [<TestCaseSource("UnchangedEventTypes")>]
    member _.OtherEventTypesAreSentAsStored(eventType: DirectoryVersionEventType) =
        let stored: DirectoryVersionEvent = { Event = eventType; Metadata = EventMetadata.New "corr-other" "user:test" }
        let graceEvent = GraceEvent.DirectoryVersionEvent(DirectoryVersionNotification.FromEvent stored)
        Assert.That(JsonSerializer.SerializeToUtf8Bytes(graceEvent, Constants.JsonSerializerOptions), Is.EqualTo(storedEventBody stored))

    /// Creating a DirectoryVersion stores its complete Created event with one write, and sends only its four IDs and the
    /// event metadata, whether or not the complete event would fit in a message. The next event type is sent as stored.
    [<TestCase(1, false)>]
    [<TestCase(400, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CreatedIsStoredCompleteAndSentCompact(fileCount: int, exceedsLimitWhenComplete: bool) =
        task {
            let directoryVersion = directoryVersionWith fileCount

            let document =
                StoredGrainDocument<List<DirectoryVersionEvent>>(
                    (ActorTestHarness.toCosmosGrainDocument >> box),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<DirectoryVersionEvent>> (unbox<string> stored)),
                    (fun () -> List<DirectoryVersionEvent>())
                )

            /// The events in storage now.
            let storedEvents () = ActorTestHarness.fromCosmosGrainDocument<List<DirectoryVersionEvent>> (unbox<string> document.Document.Value)

            // An earlier DirectoryVersion already holds the same files, so the Create reads no file content.
            let previous = Grace.Actors.Services.DirectoryVersionEventValue()

            previous.State <-
                [|
                    { Event = DirectoryVersionEventType.Created directoryVersion; Metadata = EventMetadata.New "earlier" "user:test" }
                |]

            let cosmos = Grace.Server.Unit.Tests.RecordingCosmosContainer(fun _ -> [ Ok [| box previous |] ])
            let messages = ResizeArray<ServiceBusMessage>()

            let sender =
                { new ServiceBusSender() with
                    override _.SendMessageAsync(message: ServiceBusMessage, _: CancellationToken) : Task =
                        messages.Add message
                        Task.CompletedTask
                }

            let factory = ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Unexpected grain {grainInterface.Name}.")
            let grainId = GrainId.Create(GrainType.Create "directoryversion", GrainIdKeyExtensions.CreateGuidKey directoryVersion.DirectoryVersionId)

            /// Sends one command to the grain and requires it to succeed.
            let handle grain command metadata =
                task {
                    let! answer =
                        (grain: Grace.Actors.Interfaces.IDirectoryVersionActor)
                            .Handle
                            command
                            metadata

                    Assert.That(Result.isOk answer, Is.True, $"The grain answered {answer}.")
                }

            let createMetadata = EventMetadata.New "corr-create" "user:test"
            createMetadata.Properties[ nameof RepositoryId ] <- $"{repositoryId}"

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                        let previousContainer = Grace.Actors.Context.cosmosContainer
                        let previousServices = Grace.Server.ApplicationContext.serviceProvider
                        use services = ServiceCollection().BuildServiceProvider()
                        let restoreSenders = ServiceBusPublishers.redirect sender

                        try
                            // The event handler looks up the SignalR hub, which this test doesn't host.
                            Grace.Server.ApplicationContext.serviceProvider <- services
                            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                            Grace.Actors.Context.setCosmosContainer cosmos
                            let grain = Grace.Actors.DirectoryVersion.DirectoryVersionActor(document.Activate(), Unchecked.defaultof<_>)
                            ActorTestHarness.attachGrain grain grainId factory ignore
                            do! grain.OnActivateAsync CancellationToken.None
                            let repository = { RepositoryDto.Default with RepositoryId = repositoryId }
                            do! handle grain (DirectoryVersionCommand.Create(directoryVersion, repository)) createMetadata

                            Assert.That(document.Writes, Is.EqualTo 1, "Create writes storage once.")
                            Assert.That(cosmos.Received, Has.Count.EqualTo 2, "Create looks up the earlier DirectoryVersion for its two validations.")

                            do! handle grain (DirectoryVersionCommand.SetRecursiveSize 4096L) (EventMetadata.New "corr-size" "user:test")

                            for message in messages do
                                let! settled = receive message
                                Assert.That(settled, Is.EqualTo [| "complete" |])
                        finally
                            restoreSenders ()
                            Grace.Server.ApplicationContext.serviceProvider <- previousServices
                            Grace.Actors.Context.setActorStateStorageProvider previousProvider
                            Grace.Actors.Context.setCosmosContainer previousContainer
                    }
                    :> Task)

            let stored = storedEvents ()
            Assert.That(stored, Has.Count.EqualTo 2)

            match stored[0].Event with
            | DirectoryVersionEventType.Created created ->
                directoryVersion.HashesValidated <- true
                Assert.That(Utilities.serialize created, Is.EqualTo(Utilities.serialize directoryVersion), "Storage holds the complete DirectoryVersion.")
            | other -> Assert.Fail $"The first stored event was {other}."

            Assert.That((storedEventBody stored[0]).Length > messageSizeLimit, Is.EqualTo exceedsLimitWhenComplete)

            Assert.That(messages, Has.Count.EqualTo 2)
            let message = messages[0]
            Assert.That(message.Body.ToMemory().Length, Is.LessThan messageSizeLimit)
            Assert.That(message.CorrelationId, Is.EqualTo "corr-create")
            Assert.That(message.ApplicationProperties["graceEventType"], Is.EqualTo "GraceEvent.DirectoryVersionEvent")
            Assert.That(message.ApplicationProperties[nameof RepositoryId], Is.EqualTo $"{repositoryId}")

            let body = JsonNode.Parse(message.Body.ToString())
            Assert.That(namesOf body, Is.EqualTo [| "directoryVersionEvent" |])
            let directoryVersionEvent = body["directoryVersionEvent"]
            Assert.That(namesOf directoryVersionEvent, Is.EquivalentTo [ "Event"; "Metadata" ])
            Assert.That(namesOf directoryVersionEvent["Event"], Is.EqualTo [| "created" |])
            let created = directoryVersionEvent["Event"]["created"]

            let expectedIds =
                [
                    nameof DirectoryVersionId, directoryVersion.DirectoryVersionId
                    nameof OwnerId, ownerId
                    nameof OrganizationId, organizationId
                    nameof RepositoryId, repositoryId
                ]

            Assert.That(namesOf created, Is.EquivalentTo(List.map fst expectedIds))

            for name, id in expectedIds do
                Assert.That(created[ name ].GetValue<Guid>(), Is.EqualTo id, name)

            Assert.That(
                JsonNode.DeepEquals(directoryVersionEvent["Metadata"], JsonNode.Parse(Utilities.serialize stored[0].Metadata)),
                Is.True,
                "The message carries the stored event's metadata."
            )

            // A subscriber that reads the body as a GraceEvent keeps everything in it.
            let readBack = JsonSerializer.Deserialize<GraceEvent>(message.Body.ToString(), Constants.JsonSerializerOptions)
            Assert.That(Utilities.serialize readBack, Is.EqualTo(message.Body.ToString()))

            Assert.That(messages[ 1 ].Body.ToArray(), Is.EqualTo(storedEventBody stored[1]), "A RecursiveSizeSet event is sent exactly as it is stored.")
        }
