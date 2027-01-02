namespace Grace.Server.Tests

open Azure.Storage.Blobs
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.WorkItem
open Microsoft.Extensions.Caching.Memory
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Exercises Artifact cleanup across activations with only the stored events surviving a failed write.
type ArtifactReminderActorTests() =
    /// A missing Blob must allow the retry to finish without unlinking before deletion progress is saved. The retry must report
    /// that its own delete found no Blob, because the first delete's result was lost with the rejected save.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RedeliveryAfterBlobDeletedWriteFails() =
        let repository =
            { RepositoryDto.Default with
                OwnerId = Guid.NewGuid()
                OrganizationId = Guid.NewGuid()
                RepositoryId = Guid.NewGuid()
                StorageAccountName = "artifact-test"
            }

        let id = Guid.NewGuid()
        let workItemId = Guid.NewGuid()
        let mutable workItem = { WorkItemDto.Default with WorkItemId = workItemId; RepositoryId = repository.RepositoryId; ArtifactIds = [ id ] }
        let created = Instant.FromUtc(2024, 1, 1, 0, 0)
        let path = Grace.Server.Artifact.buildBlobPath created id

        let summary =
            { ArtifactMetadata.Default with
                ArtifactId = id
                OwnerId = repository.OwnerId
                OrganizationId = repository.OrganizationId
                RepositoryId = repository.RepositoryId
                WorkItemId = Some workItemId
                CreatedAt = created
                ArtifactType = ArtifactType.AgentSummary
                BlobPath = path
                Size = 42L
                MimeType = "text/plain"
            }

        let deletion: Grace.Types.Artifact.PhysicalDeletionReminderState =
            {
                ArtifactId = id
                RepositoryId = repository.RepositoryId
                WorkItemId = workItemId
                DeletionGeneration = Guid.NewGuid()
                DeletedAt = created + Duration.FromHours(1)
                PhysicalDeletionAt = created + Duration.FromDays(1)
                CorrelationId = "remove"
            }

        let deleted =
            { summary with
                DeletedAt = Some deletion.DeletedAt
                PhysicalDeletionAt = Some deletion.PhysicalDeletionAt
                DeletionGeneration = deletion.DeletionGeneration
                DeleteReason = "removed"
            }

        let grainId = GrainId.Create("artifact", id.ToString("N"))

        let reminder =
            ReminderDto.CreateWithId
                deletion.DeletionGeneration
                Grace.Actors.Constants.ActorName.Artifact
                (string grainId)
                repository.OwnerId
                repository.OrganizationId
                repository.RepositoryId
                ReminderTypes.PhysicalDeletion
                deletion.PhysicalDeletionAt
                (ReminderState.ArtifactPhysicalDeletion deletion)
                deletion.CorrelationId

        let stored =
            StoredGrainDocument<List<ArtifactEvent>>(
                (ActorTestHarness.toCosmosGrainDocument >> box),
                (unbox<string>
                 >> ActorTestHarness.fromCosmosGrainDocument<List<ArtifactEvent>>),
                (fun () -> List<ArtifactEvent>())
            )

        let blobs = InMemoryStagingStore [ path ]

        let mutable clientRequests = 0
        let mutable deleteRemoved: string option = None

        let container =
            { new BlobContainerClient() with
                override _.GetBlobClient(key) =
                    clientRequests <- clientRequests + 1

                    { new BlobClient() with
                        override _.DeleteIfExistsAsync(_, _, _) = Task.FromResult(Azure.Response.FromValue(blobs.DeleteIfExists key, null))
                    }
            }

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IRepositoryActor>
                   && key = box repository.RepositoryId then
                    box (
                        ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then failwith methodInfo.Name
                            box (Task.FromResult repository))
                    )
                elif kind = typeof<IWorkItemActor>
                     && key = box workItemId then
                    box (
                        ActorTestHarness.dispatchProxy<IWorkItemActor> (fun methodInfo args ->
                            match methodInfo.Name with
                            | "Get" -> box (Task.FromResult workItem)
                            | "Handle" ->
                                match unbox<WorkItemCommand> args[0] with
                                | WorkItemCommand.UnlinkArtifact artifactId when workItem.ArtifactIds = [ artifactId ] ->
                                    let saved = stored.Activate().State
                                    Assert.That(saved[saved.Count - 1].ToMetadata().BlobDeleted, Is.True)
                                    let metadata = unbox<EventMetadata> args[1]
                                    deleteRemoved <- Some(metadata.Properties["ArtifactBlobDeleteRemoved"])
                                    workItem <- { workItem with ArtifactIds = [] }
                                    box (Task.FromResult<GraceResult<string>>(Ok(GraceReturnValue.Create "unlinked" deletion.CorrelationId)))
                                | _ -> failwith "Unexpected WorkItem command"
                            | name -> failwith name)
                    )
                else
                    failwith $"Unexpected grain {kind} {key}")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let seed = stored.Activate()
                seed.State.Add(ArtifactEvent.FromMetadata(ArtifactEventNames.Created, summary, EventMetadata.New "create" "tester"))
                seed.State.Add(ArtifactEvent.FromMetadata(ArtifactEventNames.LogicalDeleted, deleted, EventMetadata.New "delete" "tester"))
                do! seed.WriteStateAsync()
                let original = stored.Document
                let mutable rejected = false

                stored.BeforeCommit <-
                    fun events ->
                        if events[events.Count - 1].Event = ArtifactEventNames.BlobDeleted
                           && blobs.Deletes.Count = 1
                           && blobs.Existing.Count = 0
                           && not rejected then
                            rejected <- true
                            failwith "BlobDeleted write rejected"
                // Each delivery starts from the saved document, discarding the failed activation's event list.
                let deliver () =
                    task {
                        let grain = Grace.Actors.Artifact.ArtifactActor(stored.Activate())
                        ActorTestHarness.attachGrain grain grainId factory ignore
                        do! grain.OnActivateAsync(CancellationToken.None)

                        return!
                            (grain :> IArtifactActor)
                                .ReceiveReminderAsync reminder
                    }

                let key = $"Con:{repository.StorageAccountName}-{repository.RepositoryId}"

                Utilities.memoryCache.Set(key, container)
                |> ignore

                try
                    let! failed = deliver ()
                    Assert.That(Result.isError failed, Is.True)
                    Assert.That(rejected, Is.True)
                    Assert.That(stored.Document, Is.EqualTo(original))
                    Assert.That(workItem.ArtifactIds, Is.EqualTo([ id ]))
                    Assert.That(blobs.Deletes, Is.EqualTo([ path ]))
                    Assert.That(blobs.Existing, Is.Empty)

                    let! retry = deliver ()
                    Assert.That(Result.isOk retry, Is.True)
                    Assert.That(deleteRemoved, Is.EqualTo(Some "False"))
                    Assert.That(workItem.ArtifactIds, Is.Empty)
                    Assert.That(stored.Document.IsNone, Is.True)
                    Assert.That(blobs.Deletes, Is.EqualTo([ path; path ]))
                    let writes = stored.Writes
                    let requests = clientRequests
                    let! settled = deliver ()
                    Assert.That(Result.isOk settled, Is.True)
                    Assert.That(stored.Document.IsNone, Is.True)
                    Assert.That(stored.Writes, Is.EqualTo(writes))
                    Assert.That(clientRequests, Is.EqualTo(requests))
                    Assert.That(stored.ClearAttempts, Is.EqualTo(1))
                    Assert.That(blobs.Deletes, Is.EqualTo([ path; path ]))
                    Assert.That(blobs.Existing, Is.Empty)
                finally
                    Utilities.memoryCache.Remove key
            })

    /// After cleanup, Cosmos keeps the Artifact's item with an ETag and no events, so its ArtifactId looks unused. This test
    /// fails if a Create for that ArtifactId is accepted, by the activation that ran cleanup or by a later one, with the first
    /// correlation ID or a new one. It also fails if a refusal writes to the kept item, if AddSummary would treat the refusal
    /// as a retry it can continue, or if a new ArtifactId is refused too.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CreateAfterCleanupNeedsNewArtifactId() =
        let repository = { RepositoryDto.Default with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = Guid.NewGuid() }

        let workItemId = Guid.NewGuid()
        let cleanedId, newId = Guid.NewGuid(), Guid.NewGuid()
        let created = Instant.FromUtc(2024, 1, 1, 0, 0)

        let summary artifactId =
            { ArtifactMetadata.Default with
                ArtifactId = artifactId
                OwnerId = repository.OwnerId
                OrganizationId = repository.OrganizationId
                RepositoryId = repository.RepositoryId
                WorkItemId = Some workItemId
                CreatedAt = created
                ArtifactType = ArtifactType.AgentSummary
                BlobPath = $"grace-artifacts/by-id/{artifactId}"
                Size = 5L
                MimeType = "text/plain"
            }

        let deletion: Grace.Types.Artifact.PhysicalDeletionReminderState =
            {
                ArtifactId = cleanedId
                RepositoryId = repository.RepositoryId
                WorkItemId = workItemId
                DeletionGeneration = Guid.NewGuid()
                DeletedAt = created
                PhysicalDeletionAt = created
                CorrelationId = "remove"
            }

        // Only the final step of cleanup, clearing the Artifact's events, remains.
        let readyToClear =
            { summary cleanedId with
                DeletedAt = Some deletion.DeletedAt
                PhysicalDeletionAt = Some deletion.PhysicalDeletionAt
                DeletionGeneration = deletion.DeletionGeneration
                DeleteReason = "removed"
                BlobDeleted = true
                WorkItemLinkRemoved = true
            }

        let grainId (artifactId: ArtifactId) = GrainId.Create("artifact", artifactId.ToString("N"))

        let reminder =
            ReminderDto.CreateWithId
                deletion.DeletionGeneration
                Grace.Actors.Constants.ActorName.Artifact
                (string (grainId cleanedId))
                repository.OwnerId
                repository.OrganizationId
                repository.RepositoryId
                ReminderTypes.PhysicalDeletion
                deletion.PhysicalDeletionAt
                (ReminderState.ArtifactPhysicalDeletion deletion)
                deletion.CorrelationId

        let newStore () =
            StoredGrainDocument<List<ArtifactEvent>>(
                (ActorTestHarness.toCosmosGrainDocument >> box),
                (unbox<string>
                 >> ActorTestHarness.fromCosmosGrainDocument<List<ArtifactEvent>>),
                (fun () -> List<ArtifactEvent>()),
                EnforceEtag = true,
                KeepItemOnClear = true
            )

        let factory =
            ActorTestHarness.grainFactory (fun kind _ ->
                if kind = typeof<IRepositoryActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then failwith methodInfo.Name
                            box (Task.FromResult repository))
                    )
                elif kind = typeof<IWorkItemActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IWorkItemActor> (fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then failwith methodInfo.Name
                            box (Task.FromResult { WorkItemDto.Default with WorkItemId = workItemId; RepositoryId = repository.RepositoryId }))
                    )
                else
                    failwith $"Unexpected grain {kind}")

        /// Starts a new activation from what storage holds.
        let activate (store: StoredGrainDocument<List<ArtifactEvent>>) artifactId =
            task {
                let grain = Grace.Actors.Artifact.ArtifactActor(store.Activate())
                ActorTestHarness.attachGrain grain (grainId artifactId) factory ignore
                do! grain.OnActivateAsync(CancellationToken.None)
                return grain :> IArtifactActor
            }

        /// Sends the Create command that AddSummary sends.
        let create (artifact: IArtifactActor) artifactId correlationId =
            artifact.Handle (ArtifactCommand.Create(ArtifactCreated.FromMetadata(summary artifactId))) (EventMetadata.New correlationId "tester")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let store = newStore ()
                let seed = store.Activate()
                seed.State.Add(ArtifactEvent.FromMetadata(ArtifactEventNames.Created, summary cleanedId, EventMetadata.New "first" "tester"))
                seed.State.Add(ArtifactEvent.FromMetadata(ArtifactEventNames.WorkItemLinkRemoved, readyToClear, EventMetadata.New "cleanup" "tester"))
                do! seed.WriteStateAsync()

                let! cleaner = activate store cleanedId
                let! cleaned = cleaner.ReceiveReminderAsync reminder
                Assert.That(Result.isOk cleaned, Is.True, $"{cleaned}")
                Assert.That(store.ClearAttempts, Is.EqualTo 1)
                Assert.That(store.HoldsClearedItem, Is.True, "Cleanup must leave the cleared item.")
                let clearedEtag = store.CurrentEtag
                let writes = store.Writes

                let! reactivated = activate store cleanedId

                for name, artifact in
                    [
                        "the activation that ran cleanup", cleaner
                        "a later activation", reactivated
                    ] do
                    for correlationId in [ "first"; "unrelated" ] do
                        let step = $"{name}, correlation ID {correlationId}"

                        match! create artifact cleanedId correlationId with
                        | Ok _ -> Assert.Fail($"{step}: Create reused a cleaned-up ArtifactId.")
                        | Error graceError ->
                            Assert.That(graceError.Error, Does.Contain "new ArtifactId", step)
                            Assert.That(graceError.Error, Does.Contain "new correlation ID", step)

                            // AddSummary continues to its upload after either of these errors, so the refusal must be neither.
                            Assert.That(graceError.Error, Is.Not.EqualTo "Artifact already exists.", step)
                            Assert.That(graceError.Error, Is.Not.EqualTo "Duplicate correlation ID for Artifact command.", step)

                        let! exists = artifact.Exists "check"
                        Assert.That(exists, Is.False, step)
                        Assert.That(store.HoldsClearedItem, Is.True, step)
                        Assert.That(store.CurrentEtag, Is.EqualTo clearedEtag, step)
                        Assert.That(store.Writes, Is.EqualTo writes, step)

                let unused = newStore ()
                let! fresh = activate unused newId
                let! accepted = create fresh newId "second"
                Assert.That(Result.isOk accepted, Is.True, $"{accepted}")
                Assert.That(unused.Document.IsSome, Is.True)
            })
