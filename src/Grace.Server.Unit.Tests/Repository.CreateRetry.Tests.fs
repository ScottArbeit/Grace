namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Types.Authorization
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Events
open Grace.Types.Reference
open Grace.Types.Repository
open Microsoft.Extensions.Logging
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Makes one of the first saves of Repository creation fail, then sends the same create again (#1777).
/// The Repository, Branch, DirectoryVersion and Reference grains are real, over in-memory documents that enforce ETags.
/// The RepositoryName grain, Library catalog and Service Bus sender are test doubles.
[<NonParallelizable>]
type RepositoryCreateRetryTests() =

    /// Made-up text in the storage exception. It stands for private values that a real exception message could carry.
    let privateDetail = "AccountKey=synthetic-1777"

    /// An empty event document. Each activation reads a new copy of the last committed events.
    let document () =
        let store = StoredGrainDocument<List<'a>>((fun state -> box (List<'a>(state))), (fun saved -> List<'a>(unbox<List<'a>> saved)), (fun () -> List<'a>()))
        store.EnforceEtag <- true
        store

    /// The events a document holds now.
    let eventsOf (store: StoredGrainDocument<List<'a>>) =
        match store.Document with
        | Some saved -> List.ofSeq (unbox<List<'a>> saved)
        | None -> []

    /// Fails the document's first write, either before it's saved or after it's saved and only the reply is lost.
    let failFirstWrite replyLost (store: StoredGrainDocument<List<'a>>) =
        let failures = ref 1

        let failOnce _ =
            if Interlocked.Decrement(&failures.contents) = 0 then
                raise (TimeoutException $"The test's storage failed this write. {privateDetail}")

        if replyLost then
            store.AfterCommit <- failOnce
        else
            store.BeforeCommit <- failOnce

    /// Keeps every error the actors log.
    let recordingLoggers (errors: ConcurrentQueue<string>) =
        let logger =
            { new ILogger with
                member _.BeginScope _ = null
                member _.IsEnabled _ = true

                member _.Log(level, _, state, ex, format) =
                    if level = LogLevel.Error then
                        errors.Enqueue(format.Invoke(state, ex))
            }

        { new ILoggerFactory with
            member _.CreateLogger _ = logger
            member _.AddProvider _ = ()
            member _.Dispose() = ()
        }

    /// The first create reports the save that failed and stops there. The caller gets the typed error, and only the server's
    /// log gets the exception. The same create, sent again to new activations with
    /// the same or a new CorrelationId, completes the Repository with one Branch, one DirectoryVersion and one Promotion.
    [<TestCase("DirectoryVersion", false, "create")>]
    [<TestCase("DirectoryVersion", false, "create-again")>]
    [<TestCase("DirectoryVersion", true, "create")>]
    [<TestCase("DirectoryVersion", true, "create-again")>]
    [<TestCase("Promotion", false, "create")>]
    [<TestCase("Promotion", false, "create-again")>]
    [<TestCase("Promotion", true, "create")>]
    [<TestCase("Promotion", true, "create-again")>]
    [<TestCase("DirectoryVersion", false, "http")>]
    [<TestCase("DirectoryVersion", true, "http")>]
    [<TestCase("Promotion", false, "http")>]
    [<TestCase("Promotion", true, "http")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FailedFirstSaveIsReportedAndTheSameCreateCompletes(failingSave: string, replyLost: bool, retryCorrelationId: string) =
        task {
            let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let repository: StoredGrainDocument<List<RepositoryEvent>> = document ()
            let branch: StoredGrainDocument<List<BranchEvent>> = document ()
            let directoryVersion: StoredGrainDocument<List<DirectoryVersionEvent>> = document ()
            let reference: StoredGrainDocument<List<ReferenceEvent>> = document ()

            if failingSave = "DirectoryVersion" then
                failFirstWrite replyLost directoryVersion
            else
                failFirstWrite replyLost reference

            // Every Branch and DirectoryVersion command that Repository creation sent, and each one's answer.
            let throughHttp = retryCorrelationId = "http"
            let commands = ConcurrentQueue<string * GraceResult<string>>()
            let clearedNames = ConcurrentQueue<string>()
            let loggedErrors = ConcurrentQueue<string>()
            let grainId name (key: Guid) = GrainId.Create(GrainType.Create name, GrainIdKeyExtensions.CreateGuidKey key)

            let exactRelationships =
                ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore>(fun methodInfo _ ->
                    failwith $"Unexpected exact relationship call {methodInfo.Name}.")

            /// Starts a new activation of every grain over what is saved now, and sends it one create.
            let create correlationId =
                task {
                    let grains = ConcurrentDictionary<Type * Guid, Lazy<obj>>()
                    let factory = ref Unchecked.defaultof<IGrainFactory>

                    let activate name key (grain: Grain) =
                        ActorTestHarness.attachGrain grain (grainId name key) factory.Value ignore

                        (grain.OnActivateAsync CancellationToken.None).GetAwaiter().GetResult()

                        box grain

                    /// Records each Handle call on a grain with its answer.
                    let recording (target: obj) (methodInfo: Reflection.MethodInfo) (arguments: obj array) =
                        let answer = methodInfo.Invoke(target, arguments)

                        if methodInfo.Name = "Handle" then
                            box (
                                task {
                                    let! result = answer :?> Task<GraceResult<string>>

                                    let command =
                                        match arguments[0] with
                                        | :? BranchCommand as command -> $"Branch {Grace.Shared.Utilities.getDiscriminatedUnionCaseName command}"
                                        | command ->
                                            $"DirectoryVersion {Grace.Shared.Utilities.getDiscriminatedUnionCaseName (command :?> DirectoryVersionCommand)}"

                                    commands.Enqueue(command, result)
                                    return result
                                }
                                : Task<GraceResult<string>>
                            )
                        else
                            answer

                    let branchGrains = ConcurrentDictionary<Guid, obj>()
                    let branchFor key = branchGrains.GetOrAdd(key, (fun id -> activate "branch" id (Grace.Actors.Branch.BranchActor(branch.Activate()))))

                    let resolve (kind: Type) (key: Guid) =
                        if kind = typeof<IRepositoryActor> then
                            activate "repository" key (Grace.Actors.Repository.RepositoryActor(repository.Activate(), factory.Value))
                        elif kind = typeof<Grace.Actors.BranchRelationships.ICoordinator> then
                            let store = BranchTestStore.create (fun _ -> branch) []
                            activate "coordinator" key (Grace.Actors.BranchRelationships.Coordinator(store))
                        elif kind = typeof<Grace.Actors.BranchRelationships.IStep> then
                            branchFor key
                        elif kind = typeof<IBranchActor> then
                            let grain = branchFor key
                            box (ActorTestHarness.dispatchProxy<IBranchActor>(recording grain))
                        elif kind = typeof<IDirectoryVersionActor> then
                            let grain =
                                activate
                                    "directoryversion"
                                    key
                                    (Grace.Actors.DirectoryVersion.DirectoryVersionActor(directoryVersion.Activate(), exactRelationships))

                            box (ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(recording grain))
                        elif kind = typeof<IReferenceActor> then
                            activate "reference" key (Grace.Actors.Reference.ReferenceActor(reference.Activate(), exactRelationships))
                        elif kind = typeof<IRepositoryLibraryActor> then
                            ActorTestHarness.dispatchProxy<IRepositoryLibraryActor>(fun methodInfo _ ->
                                match methodInfo.Name with
                                | "InitializeCatalog" -> box Task.CompletedTask
                                | name -> failwith $"Unexpected Library call {name}.")
                            |> box
                        else
                            failwith $"Unexpected grain {kind.Name}."

                    factory.Value <-
                        ActorTestHarness.grainFactory (fun kind key ->
                            if kind = typeof<IRepositoryNameActor> then
                                ActorTestHarness.clearingNameGrain<IRepositoryNameActor> key "ClearRepositoryId" clearedNames.Enqueue
                            else
                                grains.GetOrAdd((kind, unbox<Guid> key), (fun (requested, id) -> lazy (resolve requested id))).Value)

                    let answer = ref (Error GraceError.Default: GraceResult<string>)

                    do!
                        ActorTestHarness.withActorContextLogging factory.Value (recordingLoggers loggedErrors) (fun () ->
                            task {
                                let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                                let restoreSender = ServiceBusPublishers.redirect (RecordingServiceBusSender 0)

                                try
                                    // With no storage provider, a DirectoryVersion's save looks up no earlier version to compare with.
                                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown

                                    // Exercise admission and the serialized response without starting a host.
                                    let postCreate () =
                                        task {
                                            let scope = Scope.Repository(ownerId, organizationId, repositoryId)
                                            let context = EntityNotFoundAnswers.createContext [ EntityNotFoundAnswers.assignment scope "RepositoryAdmin" ]
                                            use services = context.RequestServices :?> IDisposable
                                            use activity = (new System.Diagnostics.Activity("repository-create")).Start()

                                            let ids =
                                                { GraceIds.Default with
                                                    OwnerId = ownerId
                                                    OwnerIdString = string ownerId
                                                    OrganizationId = organizationId
                                                    OrganizationIdString = string organizationId
                                                    RepositoryId = repositoryId
                                                    RepositoryIdString = string repositoryId
                                                    HasOwner = true
                                                    HasOrganization = true
                                                    HasRepository = true
                                                }

                                            context.Items[nameof GraceIds] <- ids
                                            context.Items[Grace.Shared.Constants.CorrelationId] <- correlationId

                                            let parameters =
                                                Grace.Shared.Parameters.Repository.CreateRepositoryParameters(
                                                    RepositoryName = "create-retry",
                                                    RepositoryId = string repositoryId,
                                                    OwnerId = string ownerId,
                                                    OrganizationId = string organizationId,
                                                    ObjectStorageProvider = ObjectStorageProvider.AzureBlobStorage,
                                                    CorrelationId = correlationId
                                                )

                                            let bytes = System.Text.Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters)
                                            use body = new System.IO.MemoryStream(bytes)
                                            context.Request.Method <- "POST"
                                            context.Request.Path <- Microsoft.AspNetCore.Http.PathString("/repository/create")
                                            context.Request.ContentType <- "application/json"
                                            context.Request.ContentLength <- Nullable(int64 bytes.Length)
                                            context.Request.Body <- body
                                            let saved = eventsOf repository
                                            let priorContainer = Grace.Actors.Context.cosmosContainer
                                            let priorLogger = Grace.Server.ApplicationContext.loggerFactory

                                            let container =
                                                RecordingCosmosContainer(fun _ ->
                                                    // Only name validation needs a query. Child actors use the in-memory documents.
                                                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown

                                                    let rows =
                                                        if saved.IsEmpty then
                                                            [||]
                                                        else
                                                            [|
                                                                box (Grace.Actors.Services.RepositoryEventValue(State = Array.ofList saved))
                                                            |]

                                                    [ Ok rows ])

                                            try
                                                Grace.Server.ApplicationContext.loggerFactory <-
                                                    Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                                                Grace.Actors.Context.setCosmosContainer container
                                                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                                                let! _ = Grace.Server.Repository.Create (fun _ -> Task.FromResult None) context
                                                context.Response.Body.Position <- 0L
                                                use reader = new System.IO.StreamReader(context.Response.Body)
                                                let! json = reader.ReadToEndAsync()
                                                Assert.That(json, Does.Not.Contain privateDetail)
                                                Assert.That(context.Response.StatusCode, Is.EqualTo(if saved.IsEmpty then 400 else 200), json)

                                                if saved.IsEmpty then
                                                    return Error(Grace.Shared.Utilities.deserialize<GraceError> json)
                                                else
                                                    let reply = Grace.Shared.Utilities.deserialize<GraceReturnValue<CreateRepositoryResult>> json
                                                    Assert.That(reply.ReturnValue.RepositoryId, Is.EqualTo repositoryId)
                                                    Assert.That(reply.ReturnValue.RepositoryName, Is.EqualTo "create-retry")

                                                    return
                                                        Ok
                                                            {
                                                                ReturnValue = reply.ReturnValue.Message
                                                                EventTime = reply.EventTime
                                                                CorrelationId = reply.CorrelationId
                                                                Properties = reply.Properties
                                                            }
                                            finally
                                                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown
                                                Grace.Actors.Context.setCosmosContainer priorContainer
                                                Grace.Server.ApplicationContext.loggerFactory <- priorLogger
                                        }

                                    let! created =
                                        if throughHttp then
                                            postCreate ()
                                        else
                                            factory.Value.GetGrain<IRepositoryActor>(repositoryId).Handle
                                                (RepositoryCommand.Create(
                                                    "create-retry",
                                                    repositoryId,
                                                    ownerId,
                                                    organizationId,
                                                    ObjectStorageProvider.AzureBlobStorage
                                                ))
                                                (EventMetadata.New correlationId "owner")

                                    match created with
                                    | Error _ -> ()
                                    | Ok _ when throughHttp -> ()
                                    | Ok prepared ->
                                        Assert.That(string prepared.Properties["FirstAccessAttempt"], Is.EqualTo "True")
                                        let actor = factory.Value.GetGrain<IRepositoryActor>(repositoryId)

                                        let request =
                                            RepositoryCommand.Create(
                                                "create-retry",
                                                repositoryId,
                                                ownerId,
                                                organizationId,
                                                ObjectStorageProvider.AzureBlobStorage
                                            )

                                        let metadata = EventMetadata.New "resume" "owner"
                                        let! conflicting = actor.Handle request (EventMetadata.New "other" "different")
                                        Assert.That(Result.isError conflicting, Is.True)
                                        let! edited = actor.Handle (RepositoryCommand.SetDescription "kept") (EventMetadata.New "edit" "owner")
                                        Assert.That(Result.isOk edited, Is.True)
                                        let! interrupted = actor.Handle request metadata

                                        match interrupted with
                                        | Error error -> Assert.Fail error.Error
                                        | Ok resumed ->
                                            // Model a lost reply, removal, and unavailable evaluation without granting a role.
                                            let unexpected () = failwith "Retry attempted to assign access."
                                            let finish () = actor.CompleteCreation request metadata

                                            let retry decision =
                                                CreatorScopeAdminGrant.finishRepositoryCreation resumed unexpected (fun () -> Task.FromResult decision) finish

                                            let! denied = retry (Decided(Denied "removed"))

                                            match denied with
                                            | Error(CreatorScopeAdminGrant.GrantFailed _) -> ()
                                            | _ -> Assert.Fail "Expected explicit recovery."

                                            let! unavailable = retry (CouldNotEvaluate(TimeoutException()))

                                            match unavailable with
                                            | Error(CreatorScopeAdminGrant.ConfirmationUnavailable _) -> ()
                                            | _ -> Assert.Fail "Expected an unavailable confirmation."

                                            let! finished = retry (Decided(Allowed "existing"))
                                            Assert.That(Result.isOk finished, Is.True)
                                            let! dto = actor.Get "read"
                                            Assert.That(dto.Description, Is.EqualTo "kept")

                                        let! duplicate = actor.Handle request metadata
                                        Assert.That(Result.isError duplicate, Is.True)

                                    answer.Value <- created
                                finally
                                    restoreSender ()
                                    Grace.Actors.Context.setActorStateStorageProvider previousProvider
                            }
                            :> Task)

                    return answer.Value
                }

            let! first = create "create"
            Assert.That(clearedNames, Is.EqualTo [ $"{ownerId}|{organizationId}|create-retry" ])
            let sent = commands.ToArray()

            let failedStep, expectedCommands =
                if failingSave = "DirectoryVersion" then
                    RepositoryError.FailedCreatingEmptyDirectoryVersion, "Branch Create, DirectoryVersion Create"
                else
                    RepositoryError.FailedCreatingInitialPromotion, "Branch Create, DirectoryVersion Create, Branch Promote"

            // The last command sent is the one whose save failed, and its error reaches the caller unchanged.
            let sentCommands = sent |> Array.map fst |> String.concat ", "
            Assert.That(sentCommands, Is.EqualTo expectedCommands, $"%A{first}")

            match first, snd (Array.last sent) with
            | Error reported, Error cause ->
                Assert.That(cause.Exception.Message, Does.Contain privateDetail)
                Assert.That(reported.Error, Is.EqualTo $"{getErrorMessage failedStep}{Environment.NewLine}{cause.Error}")

                // The route writes this error as JSON with the same options.
                let response = Grace.Shared.Utilities.serialize reported
                Assert.That(response.Contains privateDetail, Is.False, "The response contains the exception message.")
                Assert.That(reported.Exception, Is.EqualTo ExceptionObject.Default)

                let diagnosis =
                    loggedErrors
                    |> Seq.filter (fun logged -> logged.Contains(string repositoryId) && logged.Contains(string failedStep))
                    |> Seq.toList

                Assert.That(diagnosis.Length, Is.EqualTo 1, "The server logs the failed creation step once.")
                Assert.That(diagnosis.Head, Does.Contain privateDetail)
                Assert.That(diagnosis.Head, Does.Contain "StackTrace")
                Assert.That(reported.CorrelationId, Is.EqualTo "create")
            | reported, cause -> Assert.Fail $"Expected the failed save's error, got %A{reported} from %A{cause}."

            let! second = create (if throughHttp then "create" else retryCorrelationId)

            match second with
            | Ok completed ->
                Assert.That(
                    string completed.Properties[nameof ReferenceId],
                    Is.EqualTo(string (Grace.Actors.Repository.initialPromotionReferenceId repositoryId))
                )
            | Error error -> Assert.Fail $"The same create did not complete the Repository: {error.Error}"

            Assert.Multiple(fun () ->
                Assert.That(clearedNames.Count, Is.EqualTo 1, "Replaying a saved creation leaves the name mapping alone.")

                match eventsOf repository |> Seq.map (fun e -> e.Event) |> Seq.toList with
                | [ Initialized _; AccessStarted; Created _ ] when throughHttp -> ()
                | [ Initialized _; AccessStarted; DescriptionSet "kept"; Created _ ] when not throughHttp -> ()
                | other -> Assert.Fail $"Unexpected Repository history %A{other}"

                Assert.That((eventsOf branch).Length, Is.EqualTo 1, "Branch events")
                Assert.That((eventsOf directoryVersion).Length, Is.EqualTo 1, "DirectoryVersion events")
                Assert.That((eventsOf reference).Length, Is.EqualTo 1, "Reference events"))

            let promotion =
                eventsOf reference
                |> Seq.fold (fun dto saved -> ReferenceDto.UpdateDto saved dto) ReferenceDto.Default

            let root =
                eventsOf directoryVersion
                |> Seq.fold (fun dto saved -> DirectoryVersionDto.UpdateDto saved dto) DirectoryVersionDto.Default

            Assert.That(promotion.ReferenceType, Is.EqualTo ReferenceType.Promotion)
            Assert.That(promotion.DirectoryId, Is.EqualTo root.DirectoryVersion.DirectoryVersionId)
        }
