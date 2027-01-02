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

/// One Cosmos response that carries a stored document and its ETag.
type StoredCosmosItem<'T>(document: 'T, etag: string) =
    inherit ItemResponse<'T>()
    override _.Resource = document
    override _.ETag = etag

/// The answer to Cosmos storage's question about its container's partition key paths.
type ThreeLevelContainerResponse() =
    inherit ContainerResponse()

    override _.Resource = ContainerProperties("actors", [| "/PartitionKey"; "/PartitionKey2"; "/PartitionKey3" |])

/// What the container does with the next write.
type NextCosmosWrite =
    | Save
    /// Fails without saving, once.
    | RefuseOnce
    /// Saves and then fails, as when the reply is lost, once.
    | LoseReplyOnce

/// A Cosmos container that keeps documents by partition key and id. As Cosmos does, it gives each saved document a new ETag
/// and refuses a write that names an older one.
type StoringCosmosContainer() =
    inherit RecordingCosmosContainer(fun _ -> [])
    let documents = ConcurrentDictionary<string, string * string>()
    let failure status = CosmosException("Write failed", status, 0, String.Empty, 0.0)

    /// A document's property, by name.
    let property name (document: 'T) = document.GetType().GetProperty(name: string)

    member val Next = Save with get, set

    /// How many writes reached the container.
    member val Writes = 0 with get, set

    /// The partition key and id of each stored document.
    member _.Keys = List.ofSeq documents.Keys

    /// Runs one write whose document must still have the ETag `expected`, or not exist when that is null.
    member private this.Write(document: 'T, partitionKey: Nullable<PartitionKey>, expected: string) =
        let next = this.Next
        this.Next <- Save
        this.Writes <- this.Writes + 1
        let id = (property "Id" document).GetValue document
        let key = $"{partitionKey.Value} {id}"

        let current =
            match documents.TryGetValue key with
            | true, (etag, _) -> etag
            | _ -> null

        if next = RefuseOnce then
            Task.FromException<ItemResponse<'T>>(failure Net.HttpStatusCode.ServiceUnavailable)
        elif current <> expected then
            Task.FromException<ItemResponse<'T>>(failure Net.HttpStatusCode.PreconditionFailed)
        else
            let etag = $"{Guid.NewGuid()}"
            // Cosmos returns the document with its new ETag, and Orleans keeps that one.
            (property "ETag" document).SetValue(document, etag)

            use stream = ActorTestHarness.cosmosSerializer.ToStream document
            use reader = new IO.StreamReader(stream)
            documents[key] <- (etag, reader.ReadToEnd())

            if next = LoseReplyOnce then
                Task.FromException<ItemResponse<'T>>(failure Net.HttpStatusCode.RequestTimeout)
            else
                Task.FromResult(StoredCosmosItem(document, etag) :> ItemResponse<'T>)

    override _.ReadContainerAsync(_options: ContainerRequestOptions, _token: CancellationToken) =
        Task.FromResult(ThreeLevelContainerResponse() :> ContainerResponse)

    override _.ReadItemAsync<'T>(id: string, partitionKey: PartitionKey, _options: ItemRequestOptions, _token: CancellationToken) =
        match documents.TryGetValue $"{partitionKey} {id}" with
        | true, (etag, json) ->
            let stream = new IO.MemoryStream(Text.Encoding.UTF8.GetBytes json)
            Task.FromResult(StoredCosmosItem(ActorTestHarness.cosmosSerializer.FromStream<'T> stream, etag) :> ItemResponse<'T>)
        | _ -> Task.FromException<ItemResponse<'T>>(failure Net.HttpStatusCode.NotFound)

    override this.CreateItemAsync<'T>(document: 'T, partitionKey: Nullable<PartitionKey>, _options: ItemRequestOptions, _token: CancellationToken) =
        this.Write(document, partitionKey, null)

    override this.ReplaceItemAsync<'T>
        (document: 'T, _id: string, partitionKey: Nullable<PartitionKey>, options: ItemRequestOptions, _token: CancellationToken)
        =
        this.Write(document, partitionKey, options.IfMatchEtag)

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
            with ex ->
                return Error ex.Message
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
                Seq.map (fun event -> event.GetProperty("Metadata").GetProperty("CorrelationId").GetString())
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
        | Ok() -> ()
        | Error message -> Assert.Fail $"{because} It failed with: {message}"

    /// The path permission commands a name stands for.
    let addPath name = RepositoryPermissionCommand.UpsertPathPermission { Path = name; Permissions = List() }
    let removePath name = RepositoryPermissionCommand.RemovePathPermission name

    /// The real RepositoryPermission actor for `id`, with `pathCommand` choosing what each named command does.
    let repositoryPermission (silo: InProcessSilo) (id: Guid) pathCommand =
        let grain = silo.GrainFactory.GetGrain<IRepositoryPermissionActor>(string id)
        let grainId = GrainExtensions.GetGrainId grain

        let paths (permissions: PathPermission list) = permissions |> List.map (fun permission -> string permission.Path) |> List.sort

        {
            GrainId = grainId
            Send = fun name -> outcome (fun () -> grain.Handle (pathCommand name) (metadata name))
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

    /// A new actor of this kind, whose named commands each add one change.
    let caseFor (silo: InProcessSilo) kind (id: Guid) =

        match kind with
        | "AccessControl" -> accessControl silo grant
        | "RepositoryPermission" -> repositoryPermission silo id addPath
        | "PromotionQueue" ->
            let grain = silo.GrainFactory.GetGrain<IPromotionQueueActor> id

            eventActor silo grain (fun name -> grain.Handle (PromotionQueueCommand.Initialize id) (metadata name)) (fun () ->
                task {
                    let! events = grain.GetEvents "read"

                    return [ for event in events -> event.Metadata.CorrelationId ]
                })
        | "ApprovalRequest" ->
            let grain = silo.GrainFactory.GetGrain<IApprovalRequestActor> id
            let policyId = Guid.NewGuid()

            let request (name: string) =
                { ApprovalRequest.Default with
                    ApprovalRequestId = id
                    ApprovalPolicyId = policyId
                    Subject = "subject"
                    RequiredResponder = "responder"
                    CreatedBy = UserId name
                }

            eventActor silo grain (fun name -> grain.Create (request name) (metadata name)) (fun () ->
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
                    Reviewer = UserId name
                    Timestamp = Constants.DefaultTimestamp
                }

            eventActor silo grain (fun name -> grain.Handle (ReviewCommand.AddCheckpoint(checkpoint name)) (metadata name)) (fun () ->
                task {
                    let! checkpoints = grain.GetCheckpoints "read"

                    return [ for checkpoint in checkpoints -> string checkpoint.Reviewer ]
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

                        return [ for event in events -> event.Metadata.CorrelationId ]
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

                        return [ for event in events -> event.Metadata.CorrelationId ]
                    })
        | other -> failwith $"Unknown actor {other}."

    /// Start with an unused actor ID.
    let createCase silo kind = caseFor silo kind (Guid.NewGuid())

    /// Use Grace Server's storage registration with an in-memory container shared by the silos.
    let configureStorage (container: StoringCosmosContainer) (silo: ISiloBuilder) =
        let client =
            { new CosmosClient() with
                override _.GetContainer(_, _) = container
            }

        silo.Services.AddSingleton<IPartitionKeyProvider, Grace.Server.Orleans.GracePartitionKeyProvider>()
        |> ignore

        silo.AddGraceActorStorage(fun options ->
            options.PartitionKeyLevelCount <- 3
            options.ContainerName <- "actors"
            options.DatabaseName <- "grace"
            options.IsResourceCreationEnabled <- false
            options.ConfigureCosmosClient(fun (_: IServiceProvider) -> ValueTask.FromResult client))
        |> ignore

    /// Runs `body` with a silo whose actors also call each other through it.
    let withSilo (body: InProcessSilo -> Task<unit>) : Task =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromMinutes 2.0)
            do! ActorTestHarness.withActorContext silo.GrainFactory (fun () -> body silo :> Task)
        }

    /// Refuses every save and clear by this actor while `refusing` is true.
    let refuseSaves (silo: InProcessSilo) (case: FailedSaveCase) =
        let refusing = ref true

        let refuse grainId =
            if grainId = case.GrainId && refusing.Value then
                failwith "Save refused"

        silo.Storage.BeforeWrite <- refuse
        silo.Storage.BeforeClear <- refuse
        refusing

    /// Asserts that the command failed.
    let assertFailed because (answer: Result<unit, string>) =
        match answer with
        | Error message -> TestContext.Out.WriteLine $"{because}: {message}"
        | Ok() -> Assert.Fail $"{because}: the command reported success."

    /// Stores `events` for `grain`, and returns its ID, how to deliver a reminder to it, and how many events are stored.
    let prepareForDelete (silo: InProcessSilo) (grain: IGraceReminderWithGuidKey) (events: 'Event list) =
        let grainId = GrainExtensions.GetGrainId grain
        silo.Storage.Seed(grainId, List<'Event> events)

        grainId, (fun reminder -> grain.ReceiveReminderAsync reminder), (fun () -> silo.Storage.Stored<List<'Event>> grainId |> Option.map Seq.length)

    /// Wait for membership and placement to agree before callers on both silos share actors.
    let waitForSilos (first: InProcessSilo) (second: InProcessSilo) (addresses: SiloAddress array) =
        task {
            use ready = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

            for silo in [ first; second ] do
                let cluster = silo.GrainFactory.GetGrain<IManagementGrain> 0L
                let mutable joined = false

                while not joined do
                    let! hosts = cluster.GetHosts true
                    joined <- HashSet(hosts.Keys).SetEquals addresses && silo.KnownSilos.SetEquals addresses

                    if not joined then
                        do! Task.Delay(50, ready.Token)
        }

    /// The caller on the second silo has no cached address for this actor. Check where both calls actually ran.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnotherSiloReloadsSavedEventsAfterAnUnacknowledgedWrite() =
        task {
            let container = StoringCosmosContainer()
            let configure = configureStorage container
            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            let previousIncoming = InProcessSilo.Incoming
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

            try
                let timeout = TimeSpan.FromMinutes 2.0
                use! first = InProcessSilo.Start(timeout, configure = configure)

                do!
                    ActorTestHarness.withActorContext first.GrainFactory (fun () ->
                        task {
                            // Raw grain factories keep the callers on separate silos. Supply the partition that ActorProxy normally sets.
                            RequestContext.Set(nameof RepositoryId, Guid.NewGuid())
                            let pending = ResizeArray<string * NextCosmosWrite * Guid * FailedSaveCase>()
                            let calls = ConcurrentDictionary<GrainId, ConcurrentQueue<SiloAddress>>()

                            InProcessSilo.Incoming <-
                                Func<_, _>(fun context ->
                                    match calls.TryGetValue context.TargetId with
                                    | true, received -> received.Enqueue context.TargetContext.Address.SiloAddress
                                    | _ -> ()

                                    previousIncoming.Invoke context)

                            for kind in [ "Review"; "ValidationResult"; "ValidationSet"; "ApprovalRequest" ] do
                                for failure in [ RefuseOnce; LoseReplyOnce ] do
                                    let id = Guid.NewGuid()
                                    let writer = caseFor first kind id
                                    calls[writer.GrainId] <- ConcurrentQueue()
                                    let label = $"{kind} {failure}"
                                    container.Next <- failure
                                    let! failed = writer.Send "first"
                                    assertFailed label failed
                                    assertSame Save container.Next $"{label} must reach storage."
                                    pending.Add((kind, failure, id, writer))

                            // Observe retirement without requesting it. A new caller must not inherit an old routing entry.
                            let management = first.GrainFactory.GetGrain<IManagementGrain> 0L
                            let elapsed = Diagnostics.Stopwatch.StartNew()
                            let mutable active = true

                            while active do
                                let! rows = management.GetDetailedGrainStatistics(null, [| first.Address |])
                                active <- rows |> Array.exists (fun row -> calls.ContainsKey row.GrainId)

                                if active then
                                    if elapsed.Elapsed > TimeSpan.FromSeconds 15. then
                                        Assert.Fail "The storage wrapper did not retire all failed activations."

                                    do! Task.Delay 50

                            use! second = InProcessSilo.Start(timeout, first, configure = configure)
                            let addresses = [| first.Address; second.Address |]
                            do! waitForSilos first second addresses

                            for kind, failure, id, writer in pending do
                                let label = $"{kind} {failure}"
                                let reader = caseFor second kind id
                                let! recovered = ColdGrainPlacement.onSilo second.Address reader.Read
                                assertSame (List.ofArray addresses) (List.ofSeq calls[writer.GrainId]) $"{label} must reload on the other silo."
                                let expected = if failure = RefuseOnce then [] else [ "first" ]
                                assertSame expected recovered $"{label} must reflect the saved events."

                                if failure = RefuseOnce then
                                    let before = container.Writes
                                    let! retry = writer.Send "first"
                                    assertSucceeded $"{label} must accept the same CorrelationId." retry
                                    assertSame (before + 1) container.Writes $"{label} must write once on retry."
                                    let! saved = reader.Read()
                                    assertSame [ "first" ] saved $"{label} must appear once after retry."
                                elif kind = "Review" then
                                    let! next = reader.Send "next"
                                    assertSucceeded $"{label} must save with the reloaded ETag." next
                                    let! saved = reader.Read()
                                    assertSame [ "first"; "next" ] (List.sort saved) $"{label} must preserve both checkpoints."
                        })
            finally
                InProcessSilo.Incoming <- previousIncoming
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
        }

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

                silo.Storage.BeforeRead <-
                    fun grainId ->
                        if grainId = case.GrainId then
                            reads <- reads + 1

                let mutable losing = true

                silo.Storage.AfterWrite <-
                    fun grainId ->
                        if grainId = case.GrainId && losing then
                            failwith "Reply lost"

                let! lost = case.Send "kept"
                assertFailed "lost reply" lost
                let readsBefore = reads
                let! answered = case.Read()
                assertSame [ "kept" ] (case.Saved()) "Storage kept the change."
                assertSame [ "kept" ] answered "The actor must answer with what storage kept."
                Assert.That(reads, Is.GreaterThan readsBefore, "The answer must come from storage, not from memory.")

                losing <- false

                match kind with
                | "AccessControl"
                | "RepositoryPermission"
                | "Review" ->
                    let! next = case.Send "next"
                    assertSucceeded "The next command must be saved over what storage kept." next
                    assertSame [ "kept"; "next" ] (List.sort (case.Saved())) "Both changes are saved."
                // The other actors hold one record each, so a second command here saves nothing.
                | _ -> ()
            })

    /// A storage error that passes doesn't fail a permission change.
    [<TestCase("AccessControl"); TestCase("RepositoryPermission"); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.APermissionChangeOutlastsAShortStorageError(kind: string) =
        withSilo (fun silo ->
            task {
                let case = createCase silo kind
                let mutable refusals = InProcessSilo.PermissionSaveTries - 1

                silo.Storage.BeforeWrite <-
                    fun grainId ->
                        if grainId = case.GrainId && refusals > 0 then
                            refusals <- refusals - 1
                            failwith "Save refused"

                let! saved = case.Send "first"
                assertSucceeded "The last try was accepted, so the command must succeed." saved
                let! answered = case.Read()
                assertSame [ "first" ] answered "The change must be answered."
                assertSame [ "first" ] (case.Saved()) "The change must be saved."
            })

    /// Callers on two silos check a fabricated reader and submit changes against shared in-memory storage.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PathReadFollowsSavedRolesAndRulesAfterFailedChanges() =
        withSilo (fun reader ->
            task {
                use! writer = InProcessSilo.Start(TimeSpan.FromSeconds 30., reader)
                do! waitForSilos reader writer [| reader.Address; writer.Address |]
                let organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid()
                let resource = Resource.Path(ownerId, organizationId, repositoryId, "/images")
                let repository = Scope.Repository(ownerId, organizationId, repositoryId)
                let principal = { PrincipalType = PrincipalType.User; PrincipalId = "test-reader" }

                let assignment =
                    {
                        Principal = principal
                        Scope = repository
                        RoleId = "RepositoryReader"
                        Source = "test"
                        SourceDetail = None
                        CreatedAt = Constants.DefaultTimestamp
                    }

                let rules = List<ClaimPermission>()
                rules.Add { Claim = "test-team"; DirectoryPermission = DirectoryPermission.NoAccess }
                let deny = RepositoryPermissionCommand.UpsertPathPermission { Path = "/images"; Permissions = rules }
                let roles = writer.GrainFactory.GetGrain<IAccessControlActor>(getScopeKey repository)
                let paths = writer.GrainFactory.GetGrain<IRepositoryPermissionActor>(string repositoryId)
                let evaluator = Grace.Server.Security.GracePermissionEvaluator() :> Grace.Server.Security.IGracePermissionEvaluator

                /// An evaluator error cannot count as a denial.
                let check step expected =
                    task {
                        let! decision = evaluator.CheckAsync([ principal ], Set.singleton "test-team", Operation.PathRead, resource)

                        match decision with
                        | Grace.Server.Security.CouldNotEvaluate ex -> Assert.Fail $"{step}: {ex.Message}"
                        | Grace.Server.Security.Decided(Allowed _) -> assertSame expected true step
                        | Grace.Server.Security.Decided(Denied _) -> assertSame expected false step
                    }

                /// Exhaust the storage retries, check the old answer, then repeat the identical command and check the new answer.
                let change (grain: IAddressable) label allowed (send: unit -> Task<Result<unit, string>>) =
                    task {
                        let id = GrainExtensions.GetGrainId grain
                        let mutable attempts = 0

                        let refuse key =
                            if key = id then
                                attempts <- attempts + 1
                                failwith "Test storage refused the change."

                        writer.Storage.BeforeWrite <- refuse
                        writer.Storage.BeforeClear <- refuse
                        let! failed = send ()
                        assertFailed label failed
                        assertSame InProcessSilo.PermissionSaveTries attempts $"{label} must exhaust storage retries."
                        writer.Storage.BeforeWrite <- ignore
                        writer.Storage.BeforeClear <- ignore
                        do! check $"After refused {label}" (not allowed)
                        let! saved = send ()
                        assertSucceeded label saved
                        do! check $"After saved {label}" allowed
                    }

                do! check "Before assignment" false
                do! change roles "grant" true (fun () -> outcome (fun () -> roles.Handle (AccessControlCommand.GrantRole assignment) (metadata "grant")))
                do! change paths "deny" false (fun () -> outcome (fun () -> paths.Handle deny (metadata "deny")))
                do! change paths "remove" true (fun () -> outcome (fun () -> paths.Handle (removePath "/images") (metadata "remove")))

                do!
                    change roles "revoke" false (fun () ->
                        outcome (fun () -> roles.Handle (AccessControlCommand.RevokeRole(principal, assignment.RoleId)) (metadata "revoke")))
            })

    /// A role or path permission stays when its removal could not be saved, both when others remain (a write) and when it is
    /// the last one (a clear). When storage did clear the last one and only the reply was lost, it is gone, and the actor can
    /// save again.
    [<TestCase("AccessControl"); TestCase("RepositoryPermission"); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.APermissionStaysWhenItsRemovalIsRefused(kind: string) =
        withSilo (fun silo ->
            task {
                let adding, removing =
                    if kind = "AccessControl" then
                        accessControl silo grant, accessControl silo revoke
                    else
                        let id = Guid.NewGuid()
                        repositoryPermission silo id addPath, repositoryPermission silo id removePath

                for name in [ "ada"; "bob" ] do
                    let! added = adding.Send name
                    assertSucceeded "The permission must be saved." added

                let refusing = refuseSaves silo removing
                let! refusedWrite = removing.Send "ada"
                assertFailed "refused write" refusedWrite
                let! afterWrite = removing.Read()
                assertSame [ "ada"; "bob" ] afterWrite "A refused write must leave both permissions."

                refusing.Value <- false
                let! removed = removing.Send "ada"
                assertSucceeded "The first removal must be saved." removed

                refusing.Value <- true
                let! refusedClear = removing.Send "bob"
                assertFailed "refused clear" refusedClear
                let! afterClear = removing.Read()
                assertSame [ "bob" ] afterClear "A refused clear must leave the last permission."

                refusing.Value <- false

                silo.Storage.AfterClear <-
                    fun grainId ->
                        if grainId = removing.GrainId then
                            failwith "Reply lost"

                let! lostClear = removing.Send "bob"
                assertFailed "lost reply" lostClear
                let! afterLostClear = removing.Read()
                assertSame [] afterLostClear "Storage removed the last permission."
                let! added = adding.Send "cy"
                assertSucceeded "The actor must be able to save after the lost reply." added
                assertSame [ "cy" ] (adding.Saved()) "Only the new permission is saved."
            })

    /// Reference stays active after a failed write, because it checks what storage holds. A failed clear retires it: when
    /// storage did erase the Reference and only the reply was lost, the actor must not go on answering with it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReferenceErasedWithALostReplyIsGone() =
        let relationships =
            ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore>(fun methodInfo _ ->
                match methodInfo.Name with
                | "EnsureAbsentAsync" -> box (Task.FromResult ManifestContributionAccounting.ExactRelationshipWriteOutcome.Changed)
                | "VerifyAsync" -> box (Task.FromResult ManifestContributionAccounting.ExactRelationshipPresence.Absent)
                | name -> failwith $"Unexpected relationship call {name}.")

        task {
            use! silo =
                InProcessSilo.Start(
                    TimeSpan.FromMinutes 2.0,
                    configure =
                        fun silo ->
                            silo.Services.AddSingleton<Grace.Actors.IExactRelationshipStore> relationships
                            |> ignore
                )

            do!
                ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                    task {
                        let referenceId = Guid.NewGuid()
                        let repositoryId = Guid.NewGuid()
                        let grain = silo.GrainFactory.GetGrain<IReferenceActor> referenceId
                        let grainId = GrainExtensions.GetGrainId grain

                        let created: Reference.ReferenceEvent =
                            {
                                Event =
                                    Reference.ReferenceEventType.Created(
                                        referenceId,
                                        ownerId,
                                        Guid.NewGuid(),
                                        repositoryId,
                                        Guid.NewGuid(),
                                        Guid.NewGuid(),
                                        Sha256Hash "sha",
                                        Blake3Hash "blake",
                                        ReferenceType.Commit,
                                        ReferenceText "text",
                                        Seq.empty,
                                        Text.Json.Serialization.Skippable.Skip
                                    )
                                Metadata = metadata "create"
                            }

                        silo.Storage.Seed(grainId, List [ created ])

                        silo.Storage.AfterClear <-
                            fun clearing ->
                                if clearing = grainId then
                                    failwith "Reply lost"

                        let! lost = outcome (fun () -> grain.Handle Reference.ReferenceCommand.DeletePhysical (metadata "erase"))
                        assertFailed "lost reply" lost
                        let! exists = grain.Exists "read"
                        Assert.That(exists, Is.False, "The erased Reference must not be answered from memory.")
                    }
                    :> Task)
        }

    /// Calls that were already waiting when a save failed are answered by the new activation, from storage. None of them is
    /// rejected.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CallsWaitingBehindAFailedSaveAreAnsweredFromStorage() =
        withSilo (fun silo ->
            task {
                let case = accessControl silo grant
                use saving = new ManualResetEventSlim()
                use release = new ManualResetEventSlim()
                let mutable refusals = InProcessSilo.PermissionSaveTries

                silo.Storage.BeforeWrite <-
                    fun grainId ->
                        if grainId = case.GrainId && refusals > 0 then
                            refusals <- refusals - 1
                            saving.Set()
                            release.Wait()
                            failwith "Save refused"

                let refused = case.Send "refused"
                Assert.That(saving.Wait(TimeSpan.FromSeconds 30.0), Is.True)
                let waitingRead = case.Read()
                let waitingGrant = case.Send "waiting"
                // Both calls need to be in the actor's queue before the save fails.
                do! Task.Delay 1000

                Assert.That(waitingRead.IsCompleted || waitingGrant.IsCompleted, Is.False)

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

                let waiting = [ for index in 2..5 -> case.Send $"grant-{index}" ]

                let waitingRead = case.Read()
                do! Task.Delay 1000
                release.Set()

                for index, grant in List.indexed (first :: waiting) do
                    let! refused = grant.WaitAsync(TimeSpan.FromSeconds 30.0)
                    assertFailed $"grant-{index + 1}" refused

                try
                    let! read = waitingRead.WaitAsync(TimeSpan.FromSeconds 30.0)
                    assertSame [] read "The waiting read must not see a refused grant."
                with :? OrleansMessageRejectionException ->
                    ()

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

                    silo.Storage.BeforeWrite <-
                        fun saving ->
                            if saving = grainId && refusing then
                                failwith "Save refused"

                    let! refused = outcome (fun () -> grain.Handle (AccessControlCommand.ListAssignments None) (metadata "first"))
                    assertFailed "refused first administrator" refused
                    refusing <- false
                    let! assignments = grain.GetAssignments None "second"
                    assertSame [ "ada" ] (holders assignments) "The next call must create the first administrator."

                    let stored = silo.Storage.Stored<AccessControlState> grainId

                    assertSame (Some [ "ada" ]) (stored |> Option.map (fun state -> holders state.Assignments)) "The first administrator must be saved."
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

                silo.Storage.AfterWrite <-
                    fun saving ->
                        if saving = grainId then
                            saved.TrySetResult() |> ignore

                do! grain.IndexBlock (String('a', 64)) [| chunk |] "hint"

                // The actor's own retry timer runs 30 s after the refusal. Nothing else sends the hint again.
                do! saved.Task.WaitAsync(TimeSpan.FromSeconds 60.0)
                Assert.That(refuseNext, Is.False, "The first save must have been refused.")
                let! windows = grain.Get "read"
                Assert.That(windows.ChunkAddresses.Length, Is.EqualTo 1, "The retried save must hold the hint.")
            })

    /// Grace Server's own registration, with its retry waits and Orleans' real Cosmos storage. A write that Cosmos refused once
    /// is saved. After a write whose reply was lost, the actor answers from the stored document and saves over it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CosmosStorageKeepsItsKeysBehindTheWrapper() =
        task {
            let container = StoringCosmosContainer()

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

            try
                use! silo = InProcessSilo.Start(TimeSpan.FromMinutes 2.0, configure = configureStorage container)

                do!
                    ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                        task {
                            let case = accessControl silo grant
                            let! first = case.Send "first"
                            assertSucceeded "The first grant must be saved." first

                            container.Next <- RefuseOnce
                            let! second = case.Send "second"
                            assertSucceeded "The second try must save the grant." second

                            container.Next <- LoseReplyOnce
                            let writes = container.Writes
                            let! lost = case.Send "third"
                            assertFailed "lost reply" lost
                            Assert.That(container.Writes - writes, Is.EqualTo 2, "The second try learns that the document changed, and no other try follows.")
                            let! answered = case.Read()
                            assertSame [ "first"; "second"; "third" ] answered "The actor must answer from the stored document."

                            let! fourth = case.Send "fourth"
                            assertSucceeded "The next grant must be saved with the new ETag." fourth
                            let! answered = case.Read()
                            assertSame [ "first"; "fourth"; "second"; "third" ] answered "All four grants are there."

                            // Removing the last grant clears the record. Cosmos then keeps an empty document with a new ETag.
                            let revoking = accessControl silo revoke

                            for name in [ "first"; "second"; "third" ] do
                                let! revoked = revoking.Send name
                                assertSucceeded "The removal must be saved." revoked

                            container.Next <- LoseReplyOnce
                            let writes = container.Writes
                            let! lostClear = revoking.Send "fourth"
                            assertFailed "lost clear reply" lostClear
                            Assert.That(container.Writes - writes, Is.EqualTo 2, "The second try learns that the document changed.")
                            let! answered = case.Read()
                            assertSame [] answered "The actor must answer from the empty document."
                            let! fifth = case.Send "fifth"
                            assertSucceeded "The next grant must replace the empty document." fifth
                            let! answered = case.Read()
                            assertSame [ "fifth" ] answered "Only the new grant is there."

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

                let (grainId, deliver, stored), delete =
                    match kind with
                    | "owner" ->
                        let grain = silo.GrainFactory.GetGrain<IOwnerActor> id

                        let created: Owner.OwnerEvent = { Event = Owner.OwnerEventType.Created(id, "owner"); Metadata = metadata "create" }

                        prepareForDelete silo grain [ created ], (fun () -> grain.Handle (Owner.OwnerCommand.DeleteLogical(true, "test")) (metadata "delete"))
                    | "organization" ->
                        let grain = silo.GrainFactory.GetGrain<IOrganizationActor> id

                        let created: Organization.OrganizationEvent =
                            { Event = Organization.OrganizationEventType.Created(id, "organization", ownerId); Metadata = metadata "create" }

                        prepareForDelete silo grain [ created ],
                        (fun () -> grain.Handle (Organization.OrganizationCommand.DeleteLogical(true, "test")) (metadata "delete"))
                    | _ ->
                        let grain = silo.GrainFactory.GetGrain<IRepositoryActor> id

                        let created: Repository.RepositoryEvent =
                            {
                                Event =
                                    Repository.RepositoryEventType.Initialized(
                                        "repository",
                                        id,
                                        ownerId,
                                        Guid.NewGuid(),
                                        ObjectStorageProvider.AzureBlobStorage
                                    )
                                Metadata = metadata "create"
                            }

                        // No recovery period, so the reminder is due at once and only the unsaved delete could make it erase.
                        let noWait: Repository.RepositoryEvent =
                            { Event = Repository.RepositoryEventType.LogicalDeleteDaysSet 0.0f; Metadata = metadata "days" }

                        prepareForDelete silo grain [ created; noWait ],
                        (fun () -> grain.Handle (Repository.RepositoryCommand.DeleteLogical(true, "test")) (metadata "delete"))

                let before = stored ()
                let mutable reminderId = Unchecked.defaultof<GrainId>

                silo.Storage.AfterWrite <-
                    fun saving ->
                        if saving <> grainId then
                            reminderId <- saving

                silo.Storage.BeforeWrite <-
                    fun saving ->
                        if saving = grainId then
                            failwith "Save refused"

                // The delete looks for child records in Cosmos. There are none.
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer (RecordingCosmosContainer(fun _ -> []))
                let! refused = outcome delete
                assertFailed "refused delete" refused

                match silo.Storage.Stored<Reminder.ReminderWrapper> reminderId with
                | None -> Assert.Fail "The delete must have stored its reminder first."
                | Some wrapper ->
                    match! deliver wrapper.Reminder with
                    | Ok() -> ()
                    | Error error -> Assert.Fail $"The reminder failed: {error.Error}"

                assertSame before (stored ()) "The reminder of an unsaved delete must erase nothing."
            })
