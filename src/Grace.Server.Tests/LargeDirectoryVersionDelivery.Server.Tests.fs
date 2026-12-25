namespace Grace.Server.Tests

open Azure.Messaging.ServiceBus
open Grace.Actors.Constants
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Events
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Collections.Generic
open System.Diagnostics
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks

/// Covers a DirectoryVersion whose complete Created event is too large for one Service Bus message (#1634), from the
/// save route through Azure Service Bus to Grace.Server's own subscription and a test subscriber.
[<NonParallelizable>]
type LargeDirectoryVersionDeliveryTests() =

    /// The largest message a Standard Service Bus namespace accepts.
    let messageSizeLimit = 262_144

    /// How long to wait for each step that happens after the save returns.
    let deliveryTimeout = TimeSpan.FromSeconds 30.0

    /// Repeats `check` until it answers true, and fails with `description` when time runs out.
    let waitUntilAsync description (check: unit -> Task<bool>) =
        task {
            let timer = Stopwatch.StartNew()
            let! first = check ()
            let mutable isDone = first

            while not isDone && timer.Elapsed < deliveryTimeout do
                do! Task.Delay 250
                let! next = check ()
                isDone <- next

            Assert.That(isDone, Is.True, $"{description} within {deliveryTimeout.TotalSeconds:n0} seconds.")
        }

    /// Uploads `count` small files with distinct content, and returns them in path order.
    let uploadFilesAsync repositoryId count =
        task {
            let files = Array.zeroCreate<FileVersion> count

            do!
                Parallel.ForEachAsync(
                    seq { 0 .. count - 1 },
                    ParallelOptions(MaxDegreeOfParallelism = 8),
                    fun index _ ->
                        ValueTask(
                            task {
                                let! file =
                                    BranchServerTestHelpers.uploadTextFileAsync
                                        repositoryId
                                        $"GeneratedComponent{index + 1:D5}.fs"
                                        $"module GeneratedComponent{index + 1:D5}\n"

                                files[index] <- file
                            }
                            :> Task
                        )
                )

            return files
        }

    /// Reads the events stored for one DirectoryVersion straight from its Cosmos document.
    let readStoredEventsAsync (state: TestHostState) (repositoryId: string) (directoryVersionId: DirectoryVersionId) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let query =
                QueryDefinition(
                    "SELECT VALUE c.State FROM c WHERE c.PartitionKey = @repositoryId AND c.PartitionKey2 = @grainType AND c.State[0].Event.created.DirectoryVersionId = @id"
                )
                    .WithParameter("@repositoryId", repositoryId)
                    .WithParameter("@grainType", StateName.DirectoryVersion)
                    .WithParameter("@id", $"{directoryVersionId}")

            use iterator = container.GetItemQueryIterator<List<DirectoryVersionEvent>>(query)
            let documents = ResizeArray<List<DirectoryVersionEvent>>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()
                documents.AddRange page

            Assert.That(documents, Has.Count.EqualTo 1, "One document holds the DirectoryVersion's events.")
            return documents[0]
        }

    /// Reports whether Grace.Server's subscription, or its dead-letter queue, still holds a message. Peek also returns
    /// messages a receiver has locked, so a message that is still being handled or will be redelivered counts as held.
    let isHeldAsync (state: TestHostState) subQueue messageId =
        task {
            use client = new ServiceBusClient(state.ServiceBusConnectionString)

            use receiver = client.CreateReceiver(state.ServiceBusTopic, state.ServiceBusServerSubscription, ServiceBusReceiverOptions(SubQueue = subQueue))

            let mutable found = false
            let mutable atEnd = false
            let mutable nextSequenceNumber = 0L

            while not found && not atEnd do
                let! page = receiver.PeekMessagesAsync(250, Nullable nextSequenceNumber)

                if page.Count = 0 then
                    atEnd <- true
                else
                    nextSequenceNumber <- page[page.Count - 1].SequenceNumber + 1L

                    found <-
                        page
                        |> Seq.exists (fun message -> message.MessageId = messageId)

            return found
        }

    /// The property names of a JSON object.
    let namesOf (node: JsonNode) =
        node.AsObject()
        |> Seq.map (fun property -> property.Key)
        |> Seq.toArray

    /// Saving 400 files in one directory stores the complete Created event, which would not fit in a message, and
    /// delivers a message that does. Grace.Server handles and completes it, and a subscriber that has only the message
    /// can fetch every file once a Reference makes the DirectoryVersion visible.
    [<Test>]
    member _.CreatedEventTooLargeForOneMessageIsDeliveredCompact() =
        task {
            let state =
                HostState
                |> Option.defaultWith (fun () -> failwith "The Aspire test host has not started.")

            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "LargeDirectoryDelivery"
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId (Array.exactlyOne branches) $"LargeDirectory{Guid.NewGuid():N}"
            let! files = uploadFilesAsync repositoryId 400

            let entries =
                files
                |> Array.map (fun file -> DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)

            let expected =
                DirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    (Guid.Parse ownerId)
                    (Guid.Parse organizationId)
                    (Guid.Parse repositoryId)
                    Constants.RootDirectoryPath
                    (computeSha256ForDirectoryEntries Constants.RootDirectoryPath entries)
                    (computeBlake3ForDirectory Constants.RootDirectoryPath entries)
                    (List<DirectoryVersionId>())
                    (List<FileVersion> files)
                    (files |> Array.sumBy (fun file -> file.Size))

            let! _ = AspireTestHost.drainServiceBusAsync state
            let save = DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ expected ]
            use request = new HttpRequestMessage(HttpMethod.Post, "/directory/saveDirectoryVersions", Content = createJsonContent save)
            request.Headers.Add(Constants.CorrelationIdHeaderKey, save.CorrelationId)
            use! saveResponse = Client.SendAsync request
            do! DirectoryVersionServerTestHelpers.assertOk saveResponse

            // The broker accepted the message and delivered this copy of it. The save succeeds even when the send fails.
            let! graceEvent, message =
                AspireTestHost.waitForGraceEventMessageAsync state deliveryTimeout "the large DirectoryVersion's Created event" (fun graceEvent ->
                    match graceEvent with
                    | GraceEvent.DirectoryVersionEvent { Event = DirectoryVersionNotificationType.Created created } ->
                        created.DirectoryVersionId = expected.DirectoryVersionId
                    | _ -> false)

            // Storage holds everything the message leaves out, and the stored event could not have been sent whole.
            let! stored = readStoredEventsAsync state repositoryId expected.DirectoryVersionId

            match stored[0].Event with
            | DirectoryVersionEventType.Created created ->
                expected.HashesValidated <- true
                Assert.That(serialize created, Is.EqualTo(serialize expected), "Storage holds the complete DirectoryVersion.")
            | other -> Assert.Fail $"The first stored event was {getDiscriminatedUnionCaseName other}."

            let storedSize =
                JsonSerializer
                    .SerializeToUtf8Bytes(
                        {| directoryVersionEvent = stored[0] |},
                        Constants.JsonSerializerOptions
                    )
                    .Length

            let messageSize = message.Body.ToMemory().Length
            Assert.That(storedSize, Is.GreaterThan messageSizeLimit, "The stored event is too large for one message.")
            Assert.That(messageSize, Is.LessThan messageSizeLimit)

            // The message carries four IDs and the stored event's metadata, and nothing else.
            Assert.That(message.CorrelationId, Is.EqualTo save.CorrelationId)
            Assert.That(message.ContentType, Is.EqualTo "application/json")
            Assert.That(message.Subject, Is.EqualTo "GraceEvent")
            Assert.That(message.ApplicationProperties["graceEventType"], Is.EqualTo "GraceEvent.DirectoryVersionEvent")
            Assert.That(message.ApplicationProperties[nameof RepositoryId], Is.EqualTo repositoryId)

            let body = JsonNode.Parse(message.Body.ToString())
            Assert.That(namesOf body, Is.EqualTo [| "directoryVersionEvent" |])
            let notification = body["directoryVersionEvent"]
            Assert.That(namesOf notification, Is.EquivalentTo [ "Event"; "Metadata" ])
            Assert.That(namesOf notification["Event"], Is.EqualTo [| "created" |])

            Assert.That(
                namesOf (notification["Event"]["created"]),
                Is.EquivalentTo [ nameof DirectoryVersionId
                                  nameof OwnerId
                                  nameof OrganizationId
                                  nameof RepositoryId ]
            )

            Assert.That(
                JsonNode.DeepEquals(notification["Metadata"], JsonNode.Parse(serialize stored[0].Metadata)),
                Is.True,
                "The message carries the stored event's metadata."
            )

            // Grace.Server handled its own copy. After that, a message leaves the subscription without reaching the
            // dead-letter queue only when it is completed: an abandoned one stays, and none expires for an hour.
            do!
                waitUntilAsync "Grace.Server should handle the DirectoryVersion event" (fun () ->
                    task {
                        let! lines = AspireTestHost.readGraceServerFileLogLinesAsync state

                        return
                            lines
                            |> List.exists (fun line ->
                                line.Contains("Received DirectoryVersionEvent notification.")
                                && line.Contains save.CorrelationId)
                    })

            do!
                waitUntilAsync "The handled message should leave Grace.Server's subscription" (fun () ->
                    task {
                        let! held = isHeldAsync state SubQueue.None message.MessageId
                        return not held
                    })

            let! deadLettered = isHeldAsync state SubQueue.DeadLetter message.MessageId
            Assert.That(deadLettered, Is.False, "Grace.Server should complete the message, not dead-letter it.")

            // A saved DirectoryVersion stays hidden until a Reference reaches it.
            use! referenceResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch expected.DirectoryVersionId expected.Sha256Hash
            do! BranchServerTestHelpers.assertOk referenceResponse

            // The subscriber takes every ID from the message.
            match graceEvent with
            | GraceEvent.DirectoryVersionEvent { Event = DirectoryVersionNotificationType.Created created } ->
                let parameters =
                    Parameters.DirectoryVersion.GetParameters(
                        OwnerId = $"{created.OwnerId}",
                        OrganizationId = $"{created.OrganizationId}",
                        RepositoryId = $"{created.RepositoryId}",
                        DirectoryVersionId = $"{created.DirectoryVersionId}",
                        CorrelationId = generateCorrelationId ()
                    )

                use! getResponse = Client.PostAsync("/directory/get", createJsonContent parameters)
                do! DirectoryVersionServerTestHelpers.assertOk getResponse
                let! fetched = deserializeContent<GraceReturnValue<DirectoryVersionDto>> getResponse

                Assert.That(
                    serialize fetched.ReturnValue.DirectoryVersion,
                    Is.EqualTo(serialize expected),
                    "The subscriber can fetch the complete DirectoryVersion."
                )
            | _ -> Assert.Fail "Expected a DirectoryVersion Created event."

            logToTestConsole
                $"Grace.Server.Tests progress: #1634 receipt: {files.Length} files; stored event {storedSize} bytes; message {messageSize} bytes; MessageId {message.MessageId}; handled and completed by Grace.Server; complete DirectoryVersion fetched from the message's IDs."
        }
