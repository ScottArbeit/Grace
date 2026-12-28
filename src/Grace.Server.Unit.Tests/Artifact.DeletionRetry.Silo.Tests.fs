namespace Grace.Server.Tests

open Azure.Storage.Blobs
open Giraffe
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.WorkItem
open Microsoft.Extensions.Caching.Memory
open NodaTime
open NUnit.Framework
open Orleans
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading.Tasks

/// Repeats an attachment delete and undelete whose Artifact save was refused, with the real Artifact, WorkItem and
/// Reminder grains hosted by an in-process Orleans silo (#1365).
[<NonParallelizable>]
type ArtifactDeletionRetrySiloTests() =

    /// A refused save must leave the attachment as it was: storage, Get and GetEvents agree, and no Reminder can delete its
    /// Blob or link. Repeating the same request must then save its event once. The last delete lets cleanup run, which shows
    /// that the earlier Reminders deleted nothing because of the Artifact's state and not because cleanup cannot work here.
    /// That cleanup's first unlink is refused, so the WorkItem must end up with the first delivery's delete result and times.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RefusedDeleteAndUndeleteChangeNothingUntilRetried() =
        task {
            let! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            try
                let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
                let workItemId, artifactId = Guid.NewGuid(), Guid.NewGuid()
                let path = "deletion-retry/summary"

                let repository =
                    { RepositoryDto.Default with
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        StorageAccountName = "deletion-retry-test"
                    }

                let artifact = silo.GrainFactory.GetGrain<IArtifactActor>(artifactId)
                let artifactGrainId = GrainExtensions.GetGrainId artifact
                let workItemGrainId = GrainExtensions.GetGrainId(silo.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId))

                let summary =
                    { ArtifactMetadata.Default with
                        ArtifactId = artifactId
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        WorkItemId = Some workItemId
                        CreatedAt = getCurrentInstant ()
                        ArtifactType = ArtifactType.AgentSummary
                        BlobPath = path
                        Size = 5L
                        MimeType = "text/plain"
                    }

                silo.Storage.Seed(
                    artifactGrainId,
                    List<ArtifactEvent>(
                        [
                            ArtifactEvent.FromMetadata(ArtifactEventNames.Created, summary, EventMetadata.New "create-artifact" "tester")
                        ]
                    )
                )

                silo.Storage.Seed(
                    workItemGrainId,
                    List<WorkItemEvent>(
                        [
                            {
                                Event = WorkItemEventType.Created(workItemId, 1L, ownerId, organizationId, repositoryId, "title", None)
                                Metadata = EventMetadata.New "create-work-item" "tester"
                            }
                            { Event = WorkItemEventType.ArtifactLinked artifactId; Metadata = EventMetadata.New "link" "tester" }
                        ]
                    )
                )

                let blobs = InMemoryStagingStore [ path ]

                let container =
                    { new BlobContainerClient() with
                        override _.GetBlobClient(key) =
                            { new BlobClient() with
                                override _.DeleteIfExistsAsync(_, _, _) = Task.FromResult(Azure.Response.FromValue(blobs.DeleteIfExists key, null))
                            }
                    }

                /// Sends every call to the silo except the Repository read, which is answered here.
                let factory =
                    ActorTestHarness.grainFactory (fun kind key ->
                        if kind = typeof<IRepositoryActor>
                           && key = box repositoryId then
                            box (
                                ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                                    match methodInfo.Name with
                                    | "Get" -> box (Task.FromResult repository)
                                    | name -> failwith $"Unexpected Repository call {name}.")
                            )
                        elif kind = typeof<IWorkItemActor> then
                            box (silo.GrainFactory.GetGrain<IWorkItemActor>(unbox<Guid> key, string repositoryId))
                        elif [
                                 typeof<IArtifactActor>
                                 typeof<IReminderActor>
                             ]
                             |> List.contains kind then
                            box (silo.GrainFactory.GetGrain(kind, unbox<Guid> key))
                        else
                            failwith $"Unexpected grain {kind.Name}/{key}.")

                // One read per activation, because these grains load their state only when they activate.
                let mutable activations = 0
                let mutable refuseNext = false
                let mutable refuseUnlink = false
                let deletes = List<ArtifactCommand>()

                silo.Storage.BeforeRead <- fun grainId -> if grainId = artifactGrainId then activations <- activations + 1

                silo.Storage.BeforeWrite <-
                    fun grainId ->
                        if grainId = artifactGrainId && refuseNext then
                            refuseNext <- false
                            failwith "Artifact save refused"
                        elif grainId = workItemGrainId && refuseUnlink then
                            refuseUnlink <- false
                            failwith "WorkItem save refused"

                // Keeps each delete command, because a refused one leaves its generation nowhere else.
                InProcessSilo.Incoming <-
                    Func<_, _> (fun context ->
                        if context.TargetId = artifactGrainId
                           && context.MethodName = "Handle" then
                            let command = context.Request.GetArgument(0) :?> ArtifactCommand

                            if command.Command = ArtifactCommandNames.DeleteLogical then deletes.Add command

                        context.Invoke())

                /// The names and generations of the saved Artifact events.
                let saved () =
                    silo.Storage.Stored<List<ArtifactEvent>>(artifactGrainId)
                    |> Option.map (
                        Seq.map (fun event -> event.Event, event.DeletionGeneration)
                        >> Seq.toList
                    )

                /// The saved Reminder with this deletion generation as its ID.
                let savedReminder (generation: Guid) =
                    silo.Storage.Stored<ReminderWrapper>(GrainExtensions.GetGrainId(silo.GrainFactory.GetGrain<IReminderActor>(generation)))
                    |> Option.map (fun wrapper -> wrapper.Reminder)

                /// The Reminder this delete command would have saved, had its event been saved.
                let reminderFor (command: ArtifactCommand) =
                    let physicalDeletionAt = Instant.FromUnixTimeTicks command.PhysicalDeletionAtUnixTimeTicks

                    ReminderDto.CreateWithId
                        command.DeletionGeneration
                        Grace.Actors.Constants.ActorName.Artifact
                        (string artifactGrainId)
                        ownerId
                        organizationId
                        repositoryId
                        ReminderTypes.PhysicalDeletion
                        physicalDeletionAt
                        (ReminderState.ArtifactPhysicalDeletion
                            {
                                ArtifactId = artifactId
                                RepositoryId = repositoryId
                                WorkItemId = workItemId
                                DeletionGeneration = command.DeletionGeneration
                                DeletedAt = Instant.FromUnixTimeTicks command.DeletedAtUnixTimeTicks
                                PhysicalDeletionAt = physicalDeletionAt
                                CorrelationId = "refused"
                            })
                        "refused"

                /// Sends one request through the server handler.
                let send (handler: HttpHandler) correlationId (parameters: obj) =
                    let context = EntityNotFoundAnswers.createContext []
                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
                    context.Items[ Constants.CorrelationId ] <- correlationId

                    context.Items[ nameof GraceIds ] <-
                        { GraceIds.Default with
                            OwnerId = ownerId
                            OwnerIdString = string ownerId
                            OrganizationId = organizationId
                            OrganizationIdString = string organizationId
                            RepositoryId = repositoryId
                            RepositoryIdString = string repositoryId
                        }

                    EntityNotFoundAnswers.run handler context

                let delete correlationId =
                    send
                        WorkItem.DeleteAttachment
                        correlationId
                        (DeleteWorkItemAttachmentParameters(WorkItemId = string workItemId, ArtifactId = string artifactId, DeleteReason = "obsolete"))

                let undelete correlationId =
                    send
                        WorkItem.UndeleteAttachment
                        correlationId
                        (UndeleteWorkItemAttachmentParameters(WorkItemId = string workItemId, ArtifactId = string artifactId))

                let workItemLinks () =
                    task {
                        let! workItem =
                            silo
                                .GrainFactory
                                .GetGrain<IWorkItemActor>(workItemId, string repositoryId)
                                .Get "check"

                        return workItem.ArtifactIds
                    }

                /// Checks that storage and the grain both hold exactly `events`, and that the Blob and link remain.
                let holds step (events: (string * Guid) list) =
                    task {
                        Assert.That(saved (), Is.EqualTo(Some events), $"{step}: saved events")
                        let! seen = artifact.GetEvents "check"

                        Assert.That(
                            seen
                            |> Seq.map (fun event -> event.Event, event.DeletionGeneration)
                            |> Seq.toList,
                            Is.EqualTo events,
                            $"{step}: GetEvents"
                        )

                        let! current = artifact.Get "check"
                        let generation = snd (List.last events)
                        Assert.That(current.Value.DeletionGeneration, Is.EqualTo generation, $"{step}: generation")
                        Assert.That(current.Value.IsDeleted, Is.EqualTo((generation <> Guid.Empty)), $"{step}: IsDeleted")
                        Assert.That(blobs.Deletes, Is.Empty, $"{step}: Blob deletes")
                        let! links = workItemLinks ()
                        Assert.That(links, Is.EqualTo([ artifactId ]), $"{step}: WorkItem links")
                    }

                /// Delivers a Reminder that must not change anything.
                let deliverIgnored step reminder events =
                    task {
                        let! answer = artifact.ReceiveReminderAsync reminder
                        Assert.That(Result.isOk answer, Is.True, $"{step}: {answer}")
                        do! holds step events
                    }

                /// Sends a request whose Artifact save is refused, and checks that a new activation answers the next call.
                let refused step (request: unit -> Task<WrittenAnswer>) events =
                    task {
                        refuseNext <- true
                        let! answer = request ()
                        Assert.That(refuseNext, Is.False, $"{step}: the save was attempted")
                        Assert.That(answer.Status, Is.EqualTo 400, $"{step}: {answer.Body}")

                        Assert.That(
                            EntityNotFoundAnswers.messageOf answer.Body,
                            Is.EqualTo "Failed while applying Artifact event.",
                            $"{step}: the refused save caused the 400"
                        )

                        let before = activations
                        do! holds step events
                        Assert.That(activations, Is.EqualTo(before + 1), $"{step}: a new activation answered")
                    }

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let cacheKey = $"Con:{repository.StorageAccountName}-{repositoryId}"
                            let previousLoggerFactory = ApplicationContext.loggerFactory
                            ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                            memoryCache.Set(cacheKey, container) |> ignore

                            let created = ArtifactEventNames.Created, Guid.Empty

                            try
                                do! refused "refused delete" (fun () -> delete "delete") [ created ]
                                let refusedReminder = reminderFor (Seq.exactlyOne deletes)
                                Assert.That(savedReminder(refusedReminder.ReminderId).IsNone, Is.True, "A refused delete must save no Reminder.")
                                do! deliverIgnored "refused generation before retry" refusedReminder [ created ]

                                let! deleted = delete "delete"
                                Assert.That(deleted.Status, Is.EqualTo 200, deleted.Body)

                                let result =
                                    (deserialize<GraceReturnValue<ArtifactDeletionResult>> deleted.Body)
                                        .ReturnValue

                                let generation = result.DeletionGeneration
                                Assert.That(generation, Is.Not.EqualTo refusedReminder.ReminderId)

                                let deletedEvents =
                                    [
                                        created
                                        ArtifactEventNames.LogicalDeleted, generation
                                    ]

                                do! holds "retried delete" deletedEvents
                                let deletionReminder = (savedReminder generation).Value
                                Assert.That(deletionReminder.ReminderTime, Is.EqualTo result.PhysicalDeletionAt)
                                do! deliverIgnored "refused generation after retry" refusedReminder deletedEvents

                                do! refused "refused undelete" (fun () -> undelete "undelete") deletedEvents

                                // The new activation must keep the deadline that the successful delete returned to its caller.
                                let! reactivated = artifact.Get "check"

                                Assert.That(
                                    reactivated.Value.PhysicalDeletionAt,
                                    Is.EqualTo(Some result.PhysicalDeletionAt),
                                    "refused undelete: PhysicalDeletionAt"
                                )

                                let! restored = undelete "undelete"
                                Assert.That(restored.Status, Is.EqualTo 200, restored.Body)

                                let restoredEvents =
                                    deletedEvents
                                    @ [
                                        ArtifactEventNames.Undeleted, Guid.Empty
                                    ]

                                do! holds "retried undelete" restoredEvents
                                do! deliverIgnored "undeleted generation" deletionReminder restoredEvents

                                let! last = delete "delete-again"
                                Assert.That(last.Status, Is.EqualTo 200, last.Body)

                                let lastReminder =
                                    (savedReminder (Seq.last deletes).DeletionGeneration)
                                        .Value

                                refuseUnlink <- true
                                let beforeDelete = getCurrentInstant ()
                                let! interrupted = artifact.ReceiveReminderAsync lastReminder
                                let afterDelete = getCurrentInstant ()
                                Assert.That(Result.isError interrupted, Is.True, $"{interrupted}")
                                Assert.That(refuseUnlink, Is.False, "The unlink save was attempted.")
                                Assert.That(blobs.Deletes, Is.EqualTo([ path ]))
                                let! stillLinked = workItemLinks ()
                                Assert.That(stillLinked, Is.EqualTo([ artifactId ]))

                                let! cleaned = artifact.ReceiveReminderAsync lastReminder
                                Assert.That(Result.isOk cleaned, Is.True, $"{cleaned}")
                                Assert.That(blobs.Deletes, Is.EqualTo([ path ]))
                                Assert.That(blobs.Existing, Is.Empty)
                                let! links = workItemLinks ()
                                Assert.That(links, Is.Empty)
                                Assert.That((saved ()).IsNone, Is.True, "Cleanup must clear the Artifact.")

                                // The Artifact's events are gone, so only the WorkItem can still say what the delete did and when.
                                let unlink =
                                    (silo.Storage.Stored<List<WorkItemEvent>>(workItemGrainId))
                                        .Value
                                    |> Seq.last

                                Assert.That(unlink.Event, Is.EqualTo(WorkItemEventType.ArtifactUnlinked artifactId))
                                Assert.That(unlink.Metadata.Properties["ArtifactBlobDeleteRemoved"], Is.EqualTo "True")

                                let time name =
                                    (NodaTime.Text.InstantPattern.ExtendedIso.Parse(unlink.Metadata.Properties[name]))
                                        .Value

                                let started, finished = time "ArtifactBlobDeleteStartedAt", time "ArtifactBlobDeleteFinishedAt"
                                Assert.That(started, Is.GreaterThanOrEqualTo beforeDelete)
                                Assert.That(finished, Is.GreaterThanOrEqualTo started)
                                Assert.That(finished, Is.LessThanOrEqualTo afterDelete, "The retry must keep the original delete's times.")
                            finally
                                memoryCache.Remove cacheKey
                                ApplicationContext.loggerFactory <- previousLoggerFactory
                        })
            finally
                (silo :> IAsyncDisposable)
                    .DisposeAsync()
                    .AsTask()
                    .GetAwaiter()
                    .GetResult()
        }
