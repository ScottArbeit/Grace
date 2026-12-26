namespace Grace.Server.Tests

// Orleans marks IPartitionKeyProvider as deprecated. Grace Server still registers it.
#nowarn "44"

open Grace.Actors.AccessControl
open Grace.Actors.Interfaces
open Grace.Actors.RepositoryPermission
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Queue
open Grace.Types.Review
open Grace.Types.Validation
open Grace.Types.Webhooks
open Grace.Server.Orleans
open Grace.Server.Unit.Tests
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans
open Orleans.Hosting
open Orleans.Persistence.Cosmos
open Orleans.Runtime
open Orleans.Storage
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// One actor under test. Each command, answer and saved change is named by the text the test gave it, so what the actor
/// answers can be compared with what storage holds.
type FailedSaveCase =
    {
        GrainId: GrainId
        /// Sends the command with this name, which is also its CorrelationId.
        Send: string -> Task<Result<unit, string>>
        /// The names of the changes the actor answers with.
        Read: unit -> Task<string list>
        /// The names of the changes storage holds.
        Saved: unit -> string list
    }

/// One Cosmos response that carries a stored document.
type StoredCosmosItem<'T>(document: 'T) =
    inherit ItemResponse<'T>()
    override _.Resource = document
    override _.ETag = "stored"

/// The answer to Cosmos storage's question about its container's partition key paths.
type ThreeLevelContainerResponse() =
    inherit ContainerResponse()

    override _.Resource =
        ContainerProperties(
            "actors",
            [|
                "/PartitionKey"
                "/PartitionKey2"
                "/PartitionKey3"
            |]
        )

/// A Cosmos container that keeps documents by partition key and id, and refuses writes while `Refusing` is true. It checks
/// no ETag.
type StoringCosmosContainer() =
    inherit RecordingCosmosContainer(fun _ -> [])
    let documents = ConcurrentDictionary<string, string>()

    let save (document: 'T) id (partitionKey: Nullable<PartitionKey>) refusing =
        if refusing then
            Task.FromException<ItemResponse<'T>>(CosmosException("Save refused", Net.HttpStatusCode.ServiceUnavailable, 0, String.Empty, 0.0))
        else
            use stream = ActorTestHarness.cosmosSerializer.ToStream document
            use reader = new IO.StreamReader(stream)
            documents[$"{partitionKey.Value} {id}"] <- reader.ReadToEnd()
            Task.FromResult(StoredCosmosItem document :> ItemResponse<'T>)

    /// The id Cosmos storage gave a document.
    let idOf (document: 'T) =
        document
            .GetType()
            .GetProperty("Id")
            .GetValue document
        |> string

    member val Refusing = false with get, set

    /// The partition key and id of each stored document.
    member _.Keys = List.ofSeq documents.Keys

    override _.ReadContainerAsync(_options: ContainerRequestOptions, _token: CancellationToken) =
        Task.FromResult(ThreeLevelContainerResponse() :> ContainerResponse)

    override _.ReadItemAsync<'T>(id: string, partitionKey: PartitionKey, _options: ItemRequestOptions, _token: CancellationToken) =
        match documents.TryGetValue $"{partitionKey} {id}" with
        | true, json ->
            let stream = new IO.MemoryStream(Text.Encoding.UTF8.GetBytes json)
            Task.FromResult(StoredCosmosItem(ActorTestHarness.cosmosSerializer.FromStream<'T> stream) :> ItemResponse<'T>)
        | _ -> Task.FromException<ItemResponse<'T>>(CosmosException("Not found", Net.HttpStatusCode.NotFound, 0, String.Empty, 0.0))

    override this.CreateItemAsync<'T>(document: 'T, partitionKey: Nullable<PartitionKey>, _options: ItemRequestOptions, _token: CancellationToken) =
        save document (idOf document) partitionKey this.Refusing

    override this.UpsertItemAsync<'T>(document: 'T, partitionKey: Nullable<PartitionKey>, _options: ItemRequestOptions, _token: CancellationToken) =
        save document (idOf document) partitionKey this.Refusing

    override this.ReplaceItemAsync<'T>
        (
            document: 'T,
            id: string,
            partitionKey: Nullable<PartitionKey>,
            _options: ItemRequestOptions,
            _token: CancellationToken
        ) =
        save document id partitionKey this.Refusing

/// Refuses saves by the real permission, approval, review and validation actors in an in-process Orleans silo (#1674).
[<NonParallelizable>]
type RetireOnFailedSaveSiloTests() =

    let ownerId = Guid.NewGuid()
    let scope = Scope.Owner ownerId
    let metadata correlationId = EventMetadata.New correlationId "tester"

    /// Runs a command and turns an Error answer or a thrown exception into its text.
    let outcome (command: unit -> Task<GraceResult<'T>>) =
        task {
            try
                match! command () with
                | Ok _ -> return Ok()
                | Error error -> return Error error.Error
            with
            | ex -> return Error ex.Message
        }

    /// Grants the "reader" role on `scope` to the user with this name.
    let grant name =
        AccessControlCommand.GrantRole
            {
                Principal = { PrincipalType = PrincipalType.User; PrincipalId = name }
                Scope = scope
                RoleId = "reader"
                Source = "test"
                SourceDetail = None
                CreatedAt = Constants.DefaultTimestamp
            }

    /// Revokes the "reader" role from the user with this name.
    let revoke name = AccessControlCommand.RevokeRole({ PrincipalType = PrincipalType.User; PrincipalId = name }, "reader")

    /// The users who hold a role, in name order.
    let holders (assignments: RoleAssignment list) =
        assignments
        |> List.map (fun assignment -> assignment.Principal.PrincipalId)
        |> List.sort

    /// The real AccessControl actor for `scope`, with `command` choosing what each named command does.
    let accessControl (silo: InProcessSilo) command =
        let grain = silo.GrainFactory.GetGrain<IAccessControlActor>(getScopeKey scope)
        let grainId = GrainExtensions.GetGrainId grain

        {
            GrainId = grainId
            Send = fun name -> outcome (fun () -> grain.Handle (command name) (metadata name))
            Read =
                fun () ->
                    task {
                        let! assignments = grain.GetAssignments None "read"
                        return holders assignments
                    }
            Saved =
                fun () ->
                    silo.Storage.Stored<AccessControlState> grainId
                    |> Option.map (fun state -> holders state.Assignments)
                    |> Option.defaultValue []
        }

    /// An actor that saves a list of events. Its changes are named by their CorrelationIds.
    let eventActor (silo: InProcessSilo) (grain: IAddressable) (send: string -> Task<GraceResult<'R>>) (read: unit -> Task<string list>) =
        let grainId = GrainExtensions.GetGrainId grain

        /// The CorrelationId of each event storage holds, whatever the event type.
        let saved () =
            silo.Storage.Stored<List<System.Text.Json.JsonElement>> grainId
            |> Option.map (
                Seq.map (fun event ->
                    event
                        .GetProperty("Metadata")
                        .GetProperty("CorrelationId")
                        .GetString())
                >> Seq.toList
            )
            |> Option.defaultValue []

        { GrainId = grainId; Send = (fun name -> outcome (fun () -> send name)); Read = read; Saved = saved }

    /// Asserts that two values are equal, and prints both when they are not.
    let assertSame (expected: 'T) (actual: 'T) (because: string) =
        Assert.That((actual = expected), Is.True, $"{because} Expected {expected}, but was {actual}.")

    /// Asserts that the command succeeded.
    let assertSucceeded because (answer: Result<unit, string>) =
        match answer with
        | Ok () -> ()
        | Error message -> Assert.Fail $"{because} It failed with: {message}"

    /// A new actor of this kind, whose named commands each add one change.
    let createCase (silo: InProcessSilo) kind =
        let id = Guid.NewGuid()

        match kind with
        | "AccessControl" -> accessControl silo grant
        | "RepositoryPermission" ->
            let grain = silo.GrainFactory.GetGrain<IRepositoryPermissionActor>(string id)
            let grainId = GrainExtensions.GetGrainId grain

            let paths (permissions: PathPermission list) =
                permissions
                |> List.map (fun permission -> string permission.Path)

            {
                GrainId = grainId
                Send =
                    fun name ->
                        outcome (fun () -> grain.Handle (RepositoryPermissionCommand.UpsertPathPermission { Path = name; Permissions = List() }) (metadata name))
                Read =
                    fun () ->
                        task {
                            let! permissions = grain.GetPathPermissions None "read"
                            return paths permissions
                        }
                Saved =
                    fun () ->
                        silo.Storage.Stored<RepositoryPermissionState> grainId
                        |> Option.map (fun state -> paths state.PathPermissions)
                        |> Option.defaultValue []
            }
        | "PromotionQueue" ->
            let grain = silo.GrainFactory.GetGrain<IPromotionQueueActor> id

            eventActor
                silo
                grain
                (fun name -> grain.Handle (PromotionQueueCommand.Initialize(id, Sha256Hash String.Empty)) (metadata name))
                (fun () ->
                    task {
                        let! events = grain.GetEvents "read"

                        return
                            [
                                for event in events -> event.Metadata.CorrelationId
                            ]
                    })
        | "ApprovalRequest" ->
            let grain = silo.GrainFactory.GetGrain<IApprovalRequestActor> id

            let request (name: string) =
                { ApprovalRequest.Default with
                    ApprovalRequestId = id
                    ApprovalPolicyId = Guid.NewGuid()
                    Subject = "subject"
                    RequiredResponder = "responder"
                    CreatedBy = UserId name
                }

            eventActor
                silo
                grain
                (fun name -> grain.Create (request name) (metadata name))
                (fun () ->
                    task {
                        let! history = grain.GetHistoryJson "read"

                        return
                            [
                                for request in deserialize<ApprovalRequest array> history -> string request.CreatedBy
                            ]
                    })
        | "Review" ->
            let grain = silo.GrainFactory.GetGrain<IReviewActor> id

            let checkpoint (name: string) =
                {
                    ReviewCheckpointId = id
                    PromotionSetId = None
                    ReviewedUpToReferenceId = ReferenceId.Empty
                    PolicySnapshotId = Sha256Hash String.Empty
                    Reviewer = UserId name
                    Timestamp = Constants.DefaultTimestamp
                }

            eventActor
                silo
                grain
                (fun name -> grain.Handle (ReviewCommand.AddCheckpoint(checkpoint name)) (metadata name))
                (fun () ->
                    task {
                        let! checkpoints = grain.GetCheckpoints "read"

                        return
                            [
                                for checkpoint in checkpoints -> string checkpoint.Reviewer
                            ]
                    })
        | "ValidationResult" ->
            let grain = silo.GrainFactory.GetGrain<IValidationResultActor> id

            eventActor
                silo
                grain
                (fun name -> grain.Handle (ValidationResultCommand.Record { ValidationResultDto.Default with ValidationResultId = id }) (metadata name))
                (fun () ->
                    task {
                        let! events = grain.GetEvents "read"

                        return
                            [
                                for event in events -> event.Metadata.CorrelationId
                            ]
                    })
        | "ValidationSet" ->
            let grain = silo.GrainFactory.GetGrain<IValidationSetActor> id

            eventActor
                silo
                grain
                (fun name -> grain.Handle (ValidationSetCommand.Create { ValidationSetDto.Default with ValidationSetId = id }) (metadata name))
                (fun () ->
                    task {
                        let! events = grain.GetEvents "read"

                        return
                            [
                                for event in events -> event.Metadata.CorrelationId
                            ]
                    })
        | other -> failwith $"Unknown actor {other}."

    /// Runs `body` with a silo whose actors also call each other through it.
    let withSilo (body: InProcessSilo -> Task<unit>) : Task =
        task {
            // The permission actors wait about 32 s in all before they give up on a save, so 30 s would hide the answer.
            use! silo = InProcessSilo.Start(TimeSpan.FromMinutes 2.0)
            do! ActorTestHarness.withActorContext silo.GrainFactory (fun () -> body silo :> Task)
        }

    /// Refuses every save and clear by this actor while `refusing` is true.
    let refuseSaves (silo: InProcessSilo) (case: FailedSaveCase) =
        let refusing = ref true

        let refuse grainId = if grainId = case.GrainId && refusing.Value then failwith "Save refused"

        silo.Storage.BeforeWrite <- refuse
        silo.Storage.BeforeClear <- refuse
        refusing

    /// Asserts that the command failed.
    let assertFailed because (answer: Result<unit, string>) =
        match answer with
        | Error message -> TestContext.Out.WriteLine $"{because}: {message}"
        | Ok () -> Assert.Fail $"{because}: the command reported success."

    /// A command whose save was refused changes nothing. The same command, with the same CorrelationId, can then be saved.
    [<TestCase("AccessControl");
      TestCase("RepositoryPermission");
      TestCase("PromotionQueue");
      TestCase("ApprovalRequest");
      TestCase("Review");
      TestCase("ValidationResult");
      TestCase("ValidationSet");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARefusedSaveChangesNothingAndCanBeRetried(kind: string) =
        withSilo (fun silo ->
            task {
                let case = createCase silo kind
                let refusing = refuseSaves silo case
                let! refused = case.Send "first"
                assertFailed "refused save" refused
                let! afterRefusal = case.Read()
                assertSame [] afterRefusal "The actor must not answer with a change it could not save."

                refusing.Value <- false
                let! retried = case.Send "first"
                assertSucceeded "The same command must be accepted once saves work." retried
                let! afterRetry = case.Read()
                assertSame [ "first" ] afterRetry "The actor must answer with the saved change."
                assertSame [ "first" ] (case.Saved()) "The change must be saved once."
            })

    /// The next command that saves does not also save the refused one.
    [<TestCase("AccessControl");
      TestCase("RepositoryPermission");
      TestCase("PromotionQueue");
      TestCase("ApprovalRequest");
      TestCase("Review");
      TestCase("ValidationResult");
      TestCase("ValidationSet");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.TheNextSaveLeavesOutTheRefusedOne(kind: string) =
        withSilo (fun silo ->
            task {
                let case = createCase silo kind
                let refusing = refuseSaves silo case
                let! refused = case.Send "refused"
                assertFailed "refused save" refused

                refusing.Value <- false
                let! next = case.Send "next"
                assertSucceeded "The next command must be saved." next
                assertSame [ "next" ] (case.Saved()) "Only the next command may be saved."
            })

    /// When storage kept a save but its reply was lost, the actor works from what storage holds.
    [<TestCase("AccessControl");
      TestCase("RepositoryPermission");
      TestCase("PromotionQueue");
      TestCase("ApprovalRequest");
      TestCase("Review");
      TestCase("ValidationResult");
      TestCase("ValidationSet");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ASaveWhoseReplyWasLostIsReadBackFromStorage(kind: string) =
        withSilo (fun silo ->
            task {
                let case = createCase silo kind
                let mutable reads = 0
                silo.Storage.BeforeRead <- fun grainId -> if grainId = case.GrainId then reads <- reads + 1
                silo.Storage.AfterWrite <- fun grainId -> if grainId = case.GrainId then failwith "Reply lost"
                let! lost = case.Send "kept"
                assertFailed "lost reply" lost
                let readsBefore = reads
                let! answered = case.Read()
                assertSame [ "kept" ] (case.Saved()) "Storage kept the change."
                assertSame [ "kept" ] answered "The actor must answer with what storage kept."
                Assert.That(reads, Is.GreaterThan readsBefore, "The answer must come from storage, not from memory.")
            })

    /// A role stays when its removal could not be saved, both when other roles remain (a write) and when it is the last
    /// one (a clear).
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARoleStaysWhenItsRemovalIsRefused() =
        withSilo (fun silo ->
            task {
                let granting = accessControl silo grant
                let revoking = accessControl silo revoke

                for name in [ "ada"; "bob" ] do
                    let! granted = granting.Send name
                    assertSucceeded "The grant must be saved." granted

                let refusing = refuseSaves silo revoking
                let! refusedWrite = revoking.Send "ada"
                assertFailed "refused write" refusedWrite
                let! afterWrite = revoking.Read()
                assertSame [ "ada"; "bob" ] afterWrite "A refused write must leave both roles."

                refusing.Value <- false
                let! revoked = revoking.Send "ada"
                assertSucceeded "The first removal must be saved." revoked

                refusing.Value <- true
                let! refusedClear = revoking.Send "bob"
                assertFailed "refused clear" refusedClear
                let! afterClear = revoking.Read()
                assertSame [ "bob" ] afterClear "A refused clear must leave the last role."

                refusing.Value <- false
                let! cleared = revoking.Send "bob"
                assertSucceeded "The last removal must be saved." cleared
                let! afterAll = revoking.Read()
                assertSame [] afterAll "No role is left."
            })

    /// Calls that were already waiting when a save failed are answered by the new activation, from storage. None of them is
    /// rejected.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CallsWaitingBehindAFailedSaveAreAnsweredFromStorage() =
        withSilo (fun silo ->
            task {
                let case = accessControl silo grant
                use saving = new ManualResetEventSlim()
                use release = new ManualResetEventSlim()
                let mutable refuseNext = true

                silo.Storage.BeforeWrite <-
                    fun grainId ->
                        if grainId = case.GrainId && refuseNext then
                            refuseNext <- false
                            saving.Set()
                            release.Wait()
                            failwith "Save refused"

                let refused = case.Send "refused"
                Assert.That(saving.Wait(TimeSpan.FromSeconds 30.0), Is.True)
                let waitingRead = case.Read()
                let waitingGrant = case.Send "waiting"
                // Both calls need to be in the actor's queue before the save fails.
                do! Task.Delay 1000

                Assert.That(
                    waitingRead.IsCompleted
                    || waitingGrant.IsCompleted,
                    Is.False
                )

                release.Set()

                let! refused = refused
                assertFailed "refused save" refused
                let! waitingRead = waitingRead
                assertSame [] waitingRead "The waiting read must not see the refused grant."
                let! waitingGrant = waitingGrant
                assertSucceeded "The waiting grant must be saved." waitingGrant
                assertSame [ "waiting" ] (case.Saved()) "Only the waiting grant may be saved."
            })

    /// Orleans passes a waiting call on twice at most. During an outage, the calls behind three failed saves are therefore
    /// rejected. No call hangs, and no refused grant is ever answered.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CallsWaitingBehindManyFailedSavesAllFinish() =
        withSilo (fun silo ->
            task {
                let case = accessControl silo grant
                use saving = new ManualResetEventSlim()
                use release = new ManualResetEventSlim()
                let mutable refusing = true

                silo.Storage.BeforeWrite <-
                    fun grainId ->
                        if grainId = case.GrainId && refusing then
                            saving.Set()
                            release.Wait()
                            failwith "Save refused"

                let first = case.Send "grant-1"
                Assert.That(saving.Wait(TimeSpan.FromSeconds 30.0), Is.True)

                let waiting =
                    [
                        for index in 2..5 -> case.Send $"grant-{index}"
                    ]

                let waitingRead = case.Read()
                do! Task.Delay 1000
                release.Set()

                for index, grant in List.indexed (first :: waiting) do
                    let! refused = grant.WaitAsync(TimeSpan.FromSeconds 30.0)
                    assertFailed $"grant-{index + 1}" refused

                let! read =
                    task {
                        try
                            let! answered = waitingRead.WaitAsync(TimeSpan.FromSeconds 30.0)
                            return $"%A{answered}"
                        with
                        | ex -> return ex.Message
                    }

                TestContext.Out.WriteLine $"The waiting read got: {read}"
                refusing <- false
                let! answered = case.Read()
                assertSame [] answered "No refused grant may be answered."
                let! recovered = case.Send "after"
                assertSucceeded "The actor must work again once saves do." recovered
                assertSame [ "after" ] (case.Saved()) "Only the last grant is saved."
            })

    /// The first administrator is saved while the actor activates. While that save is refused, a call fails instead of
    /// waiting forever, and the first call after saves work again creates the administrator.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFirstAdministratorThatCouldNotBeSavedIsTriedAgain() =
        withSilo (fun silo ->
            task {
                let name = Constants.EnvironmentVariables.GraceAuthzBootstrapSystemAdminUsers
                let previous = Environment.GetEnvironmentVariable name
                Environment.SetEnvironmentVariable(name, "ada")

                try
                    let grain = silo.GrainFactory.GetGrain<IAccessControlActor>(getScopeKey Scope.System)
                    let grainId = GrainExtensions.GetGrainId grain
                    let mutable refusing = true
                    let mutable refusals = 0

                    silo.Storage.BeforeWrite <-
                        fun saving ->
                            if saving = grainId && refusing then
                                refusals <- refusals + 1
                                failwith "Save refused"

                    let! refused = outcome (fun () -> grain.Handle (AccessControlCommand.ListAssignments None) (metadata "first"))
                    assertFailed "refused first administrator" refused
                    TestContext.Out.WriteLine $"One call tried the save {refusals} times."
                    refusing <- false
                    let! assignments = grain.GetAssignments None "second"
                    assertSame [ "ada" ] (holders assignments) "The next call must create the first administrator."

                    let stored = silo.Storage.Stored<AccessControlState> grainId

                    assertSame
                        (Some [ "ada" ])
                        (stored
                         |> Option.map (fun state -> holders state.Assignments))
                        "The first administrator must be saved."
                finally
                    Environment.SetEnvironmentVariable(name, previous)
            })

    /// DedupeBlockWindows keeps a hint it could not save and saves it later, so a failed save must not retire it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnActorThatRetriesItsOwnSavesKeepsItsUnsavedWork() =
        withSilo (fun silo ->
            task {
                let chunk = String('c', 64)
                let block = ContentAddress.computeContentBlockAddress ContentBlockFormat.FormatName [| chunk |]
                let grain = silo.GrainFactory.GetGrain<IDedupeBlockWindowsActor>($"pool|{block}")
                let grainId = GrainExtensions.GetGrainId grain
                let saved = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                let mutable refuseNext = true

                silo.Storage.BeforeWrite <-
                    fun saving ->
                        if saving = grainId && refuseNext then
                            refuseNext <- false
                            failwith "Save refused"

                silo.Storage.AfterWrite <- fun saving -> if saving = grainId then saved.TrySetResult() |> ignore

                do! grain.IndexBlock (String('a', 64)) [| chunk |] "hint"

                // The actor's own retry timer runs 30 s after the refusal. Nothing else sends the hint again.
                do! saved.Task.WaitAsync(TimeSpan.FromSeconds 60.0)
                Assert.That(refuseNext, Is.False, "The first save must have been refused.")
                let! windows = grain.Get "read"
                Assert.That(windows.ChunkAddresses.Length, Is.EqualTo 1, "The retried save must hold the hint.")
            })

    /// The server's Cosmos registration behind the wrapper: Orleans' real Cosmos storage starts, uses Grace's document keys,
    /// and an actor whose write Cosmos refused answers from the stored document.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CosmosStorageKeepsItsKeysBehindTheWrapper() =
        task {
            let container = StoringCosmosContainer()

            let client =
                { new CosmosClient() with
                    override _.GetContainer(_, _) = container
                }

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

            /// Grace Server's own registration, with the client above.
            let configure (silo: ISiloBuilder) =
                silo.Services.AddSingleton<IPartitionKeyProvider, Grace.Server.Orleans.GracePartitionKeyProvider>()
                |> ignore

                silo.AddGraceActorStorage (fun options ->
                    options.PartitionKeyLevelCount <- 3
                    options.ContainerName <- "actors"
                    options.DatabaseName <- "grace"
                    options.IsResourceCreationEnabled <- false
                    options.ConfigureCosmosClient(fun (_: IServiceProvider) -> ValueTask.FromResult client))
                |> ignore

            try
                use! silo = InProcessSilo.Start(TimeSpan.FromMinutes 2.0, configure = configure)

                do!
                    ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                        task {
                            let case = accessControl silo grant
                            let! first = case.Send "first"
                            assertSucceeded "The first grant must be saved." first
                            container.Refusing <- true
                            let! refused = case.Send "refused"
                            assertFailed "refused save" refused
                            let! answered = case.Read()
                            assertSame [ "first" ] answered "The actor must answer from the stored document."
                            container.Refusing <- false
                            let! second = case.Send "second"
                            assertSucceeded "The next grant must be saved." second
                            let! answered = case.Read()
                            assertSame [ "first"; "second" ] answered "Both saved grants are there, and the refused one is not."

                            for key in container.Keys do
                                TestContext.Out.WriteLine $"stored: {key}"

                            Assert.That(container.Keys.Length, Is.EqualTo 1)

                            Assert.That(
                                container.Keys.Head,
                                Does.StartWith $"[\"{getScopeKey scope}\",\"{Grace.Actors.Constants.StateName.AccessControl}\",\"{getScopeKey scope}\"]",
                                "The document keeps Grace's three partition key values."
                            )
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
        }

    /// A delete stores its physical-deletion reminder before its event. When the event's save is refused, that reminder
    /// erases nothing, because the actor that receives it no longer holds the unsaved delete (#1162).
    [<TestCase("owner");
      TestCase("organization");
      TestCase("repository");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARefusedDeletesReminderErasesNothing(kind: string) =
        withSilo (fun silo ->
            task {
                let id = Guid.NewGuid()

                /// Stores `events` for `grain`, and returns how to delete it, how to deliver a reminder, and how many events are stored.
                let prepare (grain: #IGraceReminderWithGuidKey) (events: 'Event list) (delete: unit -> Task<GraceResult<string>>) =
                    let grainId = GrainExtensions.GetGrainId grain
                    silo.Storage.Seed(grainId, List<'Event> events)

                    grainId,
                    delete,
                    (fun reminder -> grain.ReceiveReminderAsync reminder),
                    (fun () ->
                        silo.Storage.Stored<List<'Event>> grainId
                        |> Option.map Seq.length)

                let grainId, delete, deliver, stored =
                    match kind with
                    | "owner" ->
                        let grain = silo.GrainFactory.GetGrain<IOwnerActor> id

                        let created: Owner.OwnerEvent = { Event = Owner.OwnerEventType.Created(id, "owner"); Metadata = metadata "create" }

                        prepare grain [ created ] (fun () -> grain.Handle (Owner.OwnerCommand.DeleteLogical(true, "test")) (metadata "delete"))
                    | "organization" ->
                        let grain = silo.GrainFactory.GetGrain<IOrganizationActor> id

                        let created: Organization.OrganizationEvent =
                            { Event = Organization.OrganizationEventType.Created(id, "organization", ownerId); Metadata = metadata "create" }

                        prepare grain [ created ] (fun () -> grain.Handle (Organization.OrganizationCommand.DeleteLogical(true, "test")) (metadata "delete"))
                    | _ ->
                        let grain = silo.GrainFactory.GetGrain<IRepositoryActor> id

                        let created: Repository.RepositoryEvent =
                            {
                                Event =
                                    Repository.RepositoryEventType.Created("repository", id, ownerId, Guid.NewGuid(), ObjectStorageProvider.AzureBlobStorage)
                                Metadata = metadata "create"
                            }

                        // No recovery period, so the reminder is due at once and only the unsaved delete could make it erase.
                        let noWait: Repository.RepositoryEvent =
                            { Event = Repository.RepositoryEventType.LogicalDeleteDaysSet 0.0f; Metadata = metadata "days" }

                        prepare grain [ created; noWait ] (fun () -> grain.Handle (Repository.RepositoryCommand.DeleteLogical(true, "test")) (metadata "delete"))

                let before = stored ()
                let mutable reminderId = Unchecked.defaultof<GrainId>

                silo.Storage.AfterWrite <- fun saving -> if saving <> grainId then reminderId <- saving
                silo.Storage.BeforeWrite <- fun saving -> if saving = grainId then failwith "Save refused"

                // The delete looks for child records in Cosmos. There are none.
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer (RecordingCosmosContainer(fun _ -> []))
                let! refused = outcome delete
                assertFailed "refused delete" refused

                match silo.Storage.Stored<Reminder.ReminderWrapper> reminderId with
                | None -> Assert.Fail "The delete must have stored its reminder first."
                | Some wrapper ->
                    match! deliver wrapper.Reminder with
                    | Ok () -> ()
                    | Error error -> Assert.Fail $"The reminder failed: {error.Error}"

                assertSame before (stored ()) "The reminder of an unsaved delete must erase nothing."
            })
