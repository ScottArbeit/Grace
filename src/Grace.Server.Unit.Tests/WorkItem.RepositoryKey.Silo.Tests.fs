namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Constants
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.WorkItem
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading.Tasks

/// Sends one Repository's WorkItem GUID through another Repository (Issue #1664). The real handlers and grains run in an
/// in-process Orleans silo whose storage keeps partitions apart, as Cosmos does, and asks Grace.Server's own provider for
/// each partition.
[<NonParallelizable>]
type WorkItemRepositoryKeySiloTests() =

    let repositoryA, repositoryB = Guid.NewGuid(), Guid.NewGuid()
    let missing = WorkItemError.getErrorMessage WorkItemError.WorkItemDoesNotExist

    /// Sends one request through a server handler.
    let send (handler: HttpHandler) (repositoryId: RepositoryId) (parameters: #WorkItemParameters) =
        let context = EntityNotFoundAnswers.createContext []
        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
        context.Items[ Constants.CorrelationId ] <- $"{Guid.NewGuid():N}"

        context.Items[ nameof GraceIds ] <-
            { GraceIds.Default with
                OwnerId = EntityNotFoundAnswers.ownerId
                OwnerIdString = string EntityNotFoundAnswers.ownerId
                OrganizationId = EntityNotFoundAnswers.organizationId
                OrganizationIdString = string EntityNotFoundAnswers.organizationId
                RepositoryId = repositoryId
                RepositoryIdString = string repositoryId
            }

        EntityNotFoundAnswers.run handler context

    let links repositoryId identifier = send WorkItem.GetLinks repositoryId (GetWorkItemLinksParameters(WorkItemId = identifier))
    let get repositoryId identifier = send WorkItem.Get repositoryId (GetWorkItemParameters(WorkItemId = identifier))

    /// Every route that takes a WorkItem ID, sent through Repository B with IDs that A's WorkItem really holds.
    let throughB (workItemId: string) (referenceId: string) : (string * (unit -> Task<WrittenAnswer>)) list =
        let other = string (Guid.NewGuid())

        [
            "Get", (fun () -> get repositoryB workItemId)
            "GetLinks", (fun () -> links repositoryB workItemId)
            "ListAttachments", (fun () -> send WorkItem.ListAttachments repositoryB (ListWorkItemAttachmentsParameters(WorkItemId = workItemId)))
            "ShowAttachment",
            (fun () -> send WorkItem.ShowAttachment repositoryB (ShowWorkItemAttachmentParameters(WorkItemId = workItemId, AttachmentType = "summary")))
            "DownloadAttachment",
            (fun () -> send WorkItem.DownloadAttachment repositoryB (DownloadWorkItemAttachmentParameters(WorkItemId = workItemId, ArtifactId = other)))
            "DeleteAttachment",
            (fun () ->
                send
                    WorkItem.DeleteAttachment
                    repositoryB
                    (DeleteWorkItemAttachmentParameters(WorkItemId = workItemId, ArtifactId = other, DeleteReason = "test")))
            "UndeleteAttachment",
            (fun () -> send WorkItem.UndeleteAttachment repositoryB (UndeleteWorkItemAttachmentParameters(WorkItemId = workItemId, ArtifactId = other)))
            "Update", (fun () -> send WorkItem.Update repositoryB (UpdateWorkItemParameters(WorkItemId = workItemId, Title = "changed through B")))
            "SetDescription",
            (fun () -> send WorkItem.SetDescription repositoryB (SetWorkItemDescriptionParameters(WorkItemId = workItemId, Text = "changed through B")))
            "ClearDescription", (fun () -> send WorkItem.ClearDescription repositoryB (ClearWorkItemDescriptionParameters(WorkItemId = workItemId)))
            "LinkReference", (fun () -> send WorkItem.LinkReference repositoryB (LinkReferenceParameters(WorkItemId = workItemId, ReferenceId = other)))
            "RemoveReferenceLink",
            (fun () -> send WorkItem.RemoveReferenceLink repositoryB (RemoveReferenceLinkParameters(WorkItemId = workItemId, ReferenceId = referenceId)))
            "LinkPromotionSet",
            (fun () -> send WorkItem.LinkPromotionSet repositoryB (LinkPromotionSetParameters(WorkItemId = workItemId, PromotionSetId = other)))
            "RemovePromotionSetLink",
            (fun () -> send WorkItem.RemovePromotionSetLink repositoryB (RemovePromotionSetLinkParameters(WorkItemId = workItemId, PromotionSetId = other)))
            "LinkArtifact", (fun () -> send WorkItem.LinkArtifact repositoryB (LinkArtifactParameters(WorkItemId = workItemId, ArtifactId = other)))
            "RemoveArtifactLink",
            (fun () -> send WorkItem.RemoveArtifactLink repositoryB (RemoveArtifactLinkParameters(WorkItemId = workItemId, ArtifactId = other)))
            "RemoveArtifactTypeLinks",
            (fun () -> send WorkItem.RemoveArtifactTypeLinks repositoryB (RemoveArtifactTypeLinksParameters(WorkItemId = workItemId, ArtifactType = "summary")))
            "AddSummary",
            (fun () ->
                send
                    WorkItem.AddSummary
                    repositoryB
                    (AddSummaryParameters(WorkItemId = workItemId, SummaryContent = "changed through B", SummaryMimeType = "text/plain")))
        ]

    /// The routes that did not answer as they do for a WorkItem that was never created, with what they answered.
    let wrongAnswers (requests: (string * (unit -> Task<WrittenAnswer>)) list) =
        task {
            let wrong = List<string>()

            for name, request in requests do
                let! answer = request ()
                let message = EntityNotFoundAnswers.messageOf answer.Body

                if answer.Status <> 400 || message <> missing then
                    wrong.Add
                        $"{name}: {answer.Status} {message
                                                       .Substring(0, min 90 message.Length)
                                                       .ReplaceLineEndings(String.Empty)}"

            return List.ofSeq wrong
        }

    /// Runs `body` over one storage that outlives a restart. `body` gets a function that lists the saved WorkItem documents with
    /// their partitions, the partition of every WorkItem read and write, and a function that replaces the silo with a new one.
    let withServer (body: (unit -> (string * string) list) -> ConcurrentQueue<string> -> (unit -> Task<unit>) -> Task) =
        task {
            let storage = SiloGrainStorage()
            let touched = ConcurrentQueue<string>()
            let workItemGrains = ConcurrentDictionary<GrainId, string>()
            let silo: InProcessSilo option ref = ref None
            let previousLoggerFactory = ApplicationContext.loggerFactory
            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

            let documentIds =
                Grace.Server.Orleans.GraceDocumentIdProvider(
                    Microsoft.Extensions.Options.Options.Create(Orleans.Configuration.ClusterOptions(ServiceId = "repository-key")),
                    Grace.Server.Orleans.GracePartitionKeyProvider()
                )
                :> Orleans.Persistence.Cosmos.IDocumentIdProvider

            storage.PartitionOf <-
                fun stateName grainId ->
                    let struct (documentId, partition) =
                        documentIds
                            .GetDocumentIdentifiers(stateName, grainId)
                            .AsTask()
                            .GetAwaiter()
                            .GetResult()

                    if stateName = StateName.WorkItem then
                        touched.Enqueue partition
                        workItemGrains[grainId] <- documentId

                    partition

            /// Answers the by-number query over the saved documents, returning the key text that Orleans gave each grain.
            let container =
                RecordingCosmosContainer (fun query ->
                    let parameters =
                        query.GetQueryParameters()
                        |> Seq.map (fun struct (name, value) -> name, value)
                        |> dict


                    [
                        storage.Documents
                        |> List.choose (fun (partition, grainId, json) ->
                            if workItemGrains.ContainsKey grainId
                               && partition = string parameters["@partitionKey"] then
                                let events = deserialize<List<WorkItemEvent>> json

                                match events[0].Event with
                                | WorkItemEventType.Created (_, number, _, _, _, _, _) when box number = parameters["@workItemNumber"] ->
                                    Some(box (ActorIdValue(id = grainId.Key.ToString())))
                                | _ -> None
                            else
                                None)
                        |> List.toArray
                        |> Ok
                    ])

            let workItems () =
                storage.Documents
                |> List.filter (fun (_, grainId, _) -> workItemGrains.ContainsKey grainId)
                |> List.map (fun (partition, _, json) -> partition, json)
                |> List.sort

            let stop () =
                task {
                    match silo.Value with
                    | Some running ->
                        silo.Value <- None
                        do! (running :> IAsyncDisposable).DisposeAsync()
                    | None -> ()
                }

            let restart () =
                task {
                    do! stop ()
                    let! started = InProcessSilo.Start(TimeSpan.FromSeconds 30.0, savedStorage = storage)
                    silo.Value <- Some started
                    Grace.Actors.Context.setOrleansClient started.GrainFactory
                }

            try
                do!
                    ActorTestHarness.withActorContext (ActorTestHarness.grainFactory (fun _ _ -> failwith "No silo is running.")) (fun () ->
                        task {
                            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                            Grace.Actors.Context.setCosmosContainer container
                            do! restart ()
                            do! body workItems touched restart

                            for KeyValue (grainId, documentId) in workItemGrains do
                                TestContext.Out.WriteLine($"grain {grainId}  document {documentId}")
                        })
            finally
                (stop ()).GetAwaiter().GetResult()
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                ApplicationContext.loggerFactory <- previousLoggerFactory
        }

    /// Creates WorkItem number 1 in a Repository and links one Reference to it.
    let create repositoryId (workItemId: string) title (referenceId: string) =
        task {
            for request in
                [
                    fun () -> send WorkItem.Create repositoryId (CreateWorkItemParameters(WorkItemId = workItemId, Title = title))
                    fun () -> send WorkItem.LinkReference repositoryId (LinkReferenceParameters(WorkItemId = workItemId, ReferenceId = referenceId))
                ] do
                let! answer = request ()
                Assert.That(answer.Status, Is.EqualTo 200, answer.Body)
        }

    /// Checks that Repository A still reads its whole WorkItem by GUID and by number.
    let holdsInA (workItemId: string) (referenceId: string) =
        task {
            for identifier in [ workItemId; "1" ] do
                for request in [ get; links ] do
                    let! answer = request repositoryA identifier
                    Assert.That(answer.Status, Is.EqualTo 200, $"Repository A by {identifier}: {answer.Body}")
                    Assert.That(answer.Body, Does.Contain referenceId)
        }

    /// Repository B never reaches A's WorkItem, whether A's grain is loaded or the first request after a restart comes through B.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnotherRepositoryNeverLoadsTheWorkItem(restarted: bool) =
        withServer (fun workItems touched restart ->
            task {
                let workItemId, referenceId = string (Guid.NewGuid()), string (Guid.NewGuid())
                do! create repositoryA workItemId "A's title" referenceId
                let saved = workItems ()
                Assert.That(saved |> List.map fst |> List.toArray, Is.EqualTo [| string repositoryA |])
                if restarted then do! restart ()
                touched.Clear()
                use _ = Assert.EnterMultipleScope()

                let! wrong = wrongAnswers (throughB workItemId referenceId)
                Assert.That(wrong, Is.Empty, "Repository B must be told that the WorkItem does not exist.")
                Assert.That(touched, Is.All.EqualTo(string repositoryB), "Requests through B must not touch A's partition.")
                Assert.That((workItems () = saved), Is.True, "Requests through B must save nothing.")

                // A's own requests come after B's, so an empty grain left behind by B would show here.
                touched.Clear()
                do! holdsInA workItemId referenceId
                Assert.That(touched, Is.All.EqualTo(string repositoryA), "Requests through A must not touch B's partition.")
                Assert.That((workItems () = saved), Is.True, "Requests through A must save nothing.")
            })

    /// A GUID that was never used gets the same answer everywhere.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UnusedIdIsMissingOnEveryRoute() =
        withServer (fun workItems _ _ ->
            task {
                let! wrong = wrongAnswers (throughB (string (Guid.NewGuid())) (string (Guid.NewGuid())))
                Assert.That(wrong, Is.Empty)
                Assert.That(workItems (), Is.Empty)
            })

    /// The same GUID in two Repositories names two records, and neither create or edit reaches the other, even after a restart.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SameIdInTwoRepositoriesNamesTwoRecords() =
        withServer (fun workItems _ restart ->
            task {
                let workItemId, referenceA, referenceB = string (Guid.NewGuid()), string (Guid.NewGuid()), string (Guid.NewGuid())
                do! create repositoryA workItemId "A's title" referenceA
                do! create repositoryB workItemId "B's title" referenceB
                do! restart ()
                do! holdsInA workItemId referenceA
                let! answer = get repositoryB "1"
                Assert.That(answer.Body, Does.Contain referenceB)
                Assert.That(answer.Body, Does.Not.Contain referenceA)

                Assert.That(
                    workItems () |> List.map fst,
                    Is.EquivalentTo [| string repositoryA
                                       string repositoryB |]
                )
            })

    /// A proxy's key decides the partition, whichever proxy was built last before the call.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LaterProxyDoesNotChangeThePartition() =
        withServer (fun _ _ restart ->
            task {
                let workItemId, referenceId = Guid.NewGuid(), string (Guid.NewGuid())
                do! create repositoryA (string workItemId) "A's title" referenceId
                do! restart ()

                let inA = Grace.Actors.Extensions.ActorProxy.WorkItem.CreateActorProxy workItemId repositoryA "read"

                Artifact.CreateActorProxy (Guid.NewGuid()) repositoryB "read"
                |> ignore

                let! exists = inA.Exists "read"
                Assert.That(exists, Is.True, "The WorkItem was loaded from the Repository of the proxy built last.")
            })

    /// Orleans' untyped lookup still accepts a WorkItemId alone, so the partition provider must refuse it instead of guessing.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.KeyWithoutRepositoryIsRefused() =
        withServer (fun _ _ _ ->
            task {
                let bare = Grace.Actors.Context.orleansClient.GetGrain(typeof<IWorkItemActor>, Guid.NewGuid()) :?> IWorkItemActor
                let mutable refusal = String.Empty

                try
                    let! _ = bare.Exists "read"
                    ()
                with
                | ex -> refusal <- string ex

                Assert.That(refusal, Does.Contain "has no parent ID in its key")
            })
