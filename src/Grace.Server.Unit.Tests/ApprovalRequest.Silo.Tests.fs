namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Actors.PromotionSet
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Parameters
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.PromotionSet
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Security.Claims
open System.Text.Json.Serialization
open System.Threading.Tasks

/// Issue #1562: the ApprovalRequest types cross actor calls through the Orleans copier within one silo and through the
/// serializer between silos. This uses the same registrations as Grace.Server.
type ApprovalRequestSerializationTests() =

    /// Every value differs from both its CLR default and the type's Default, so a dropped field can't go unnoticed.
    let decision =
        {
            Decision = ApprovalDecision.Reject
            DecidedBy = UserId "alice"
            DecidedAt = Instant.FromUtc(2026, 12, 24, 10, 30, 5)
            Reason = Some "needs another look"
            ClientDecisionId = "decision-1562"
        }

    let request =
        {
            Class = "ApprovalRequest-1562"
            ApprovalRequestId = Guid.NewGuid()
            ApprovalPolicyId = Guid.NewGuid()
            ApprovalPolicyVersion = 3
            Subject = "promotion"
            Scope =
                {
                    OwnerId = Guid.NewGuid()
                    OrganizationId = Guid.NewGuid()
                    RepositoryId = Guid.NewGuid()
                    TargetBranchId = Guid.NewGuid()
                    PromotionSetId = Some(Guid.NewGuid())
                    StepsComputationAttempt = Some 4
                    ApprovalPolicyId = Some(Guid.NewGuid())
                    ApprovalPolicyVersion = Some 3
                }
            RequiredResponder = "user:alice"
            Status = ApprovalRequestStatus.Rejected
            Decision = Some decision
            CreatedBy = UserId "reviewer"
            CreatedAt = Instant.FromUtc(2026, 12, 24, 10, 0, 1)
            ExpiresAt = Some(Instant.FromUtc(2026, 12, 25, 10, 0, 2))
            UpdatedAt = Some(Instant.FromUtc(2026, 12, 24, 10, 30, 6))
        }

    /// Policies, requests, decisions and their commands survive both Orleans paths.
    [<Test>]
    member _.RequestDecisionAndCommandSurviveOrleansCopyAndRoundTrip() =
        let services = ServiceCollection()

        services.AddSerializer(fun builder ->
            builder.AddAssembly(Reflection.Assembly.Load "Grace.Orleans.CodeGen") |> ignore

            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun candidate ->
                        not (String.IsNullOrEmpty candidate.Namespace)
                        && candidate.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        use provider = services.BuildServiceProvider()
        let serializer = provider.GetRequiredService<Serializer>()
        let copier = provider.GetRequiredService<DeepCopier>()

        /// A path that throws loses the value too, and must not hide the other paths' results. Compare their %A text,
        /// because JSON and equality both throw on an emptied union.
        let check name (value: 'T) =
            for path, transfer in
                [
                    "copy", (fun () -> copier.Copy<'T> value)
                    "round trip", (fun () -> serializer.Deserialize<'T>(serializer.SerializeToArray<'T> value))
                ] do
                let received =
                    try
                        $"%A{transfer ()}"
                    with ex ->
                        $"{ex.GetType().Name}: {ex.Message}"

                Assert.That(received, Is.EqualTo $"%A{value}", $"{name} {path}")

        use _ = Assert.EnterMultipleScope()

        let policy =
            { ApprovalPolicy.Default with
                ApprovalPolicyId = request.ApprovalPolicyId
                Version = request.ApprovalPolicyVersion
                Scope = request.Scope
                Subject = request.Subject
                Name = "release"
                Status = ApprovalPolicyStatus.Enabled
                RequiredResponder = request.RequiredResponder
                TimeoutSeconds = Some 600
                CreatedBy = request.CreatedBy
                CreatedAt = request.CreatedAt
                UpdatedAt = request.UpdatedAt
            }

        check "ApprovalPolicy" policy
        check "ApprovalPolicyCommand.Create" (ApprovalPolicyCommand.Create policy)
        check "ApprovalPolicyCommand.Update" (ApprovalPolicyCommand.Update policy)
        check "ApprovalPolicyCommand.SetStatus" (ApprovalPolicyCommand.SetStatus(policy.ApprovalPolicyId, ApprovalPolicyStatus.Disabled, decision.DecidedAt))
        check "ApprovalRequest" request
        check "ApprovalRequestDecision" decision
        check "ApprovalRequestCommand.Create" (ApprovalRequestCommand.Create request)
        check "ApprovalRequestCommand.RecordDecision" (ApprovalRequestCommand.RecordDecision decision)

/// Issue #1562: Apply on a Branch with one matching approval policy saves a pending ApprovalRequest, the responder that the
/// policy names approves it, and the next Apply succeeds.
///
/// Real: the PromotionSet Apply and ApprovalRequest Approve handlers with Approve's permission check, the approval policy
/// lookup, and the PromotionSet, ApprovalRequest, Branch, Reference, PromotionQueue and AccessControl
/// grains in two Orleans silos over loopback with shared JSON storage.
/// Substituted: the Repository and DirectoryVersion grains, and Cosmos queries, which are answered from stored Reference
/// documents. There is no broker, so this shows nothing about publication.
[<NonParallelizable>]
type ApprovalRequestSiloTests() =
    let ownerId, organizationId = Guid.NewGuid(), Guid.NewGuid()

    /// Calls one handler as `caller` and returns the status and body. A personal access token carries no `callerName`.
    let post (services: IServiceProvider) repositoryId branchId (caller: string) (callerName: string option) (handler: HttpHandler) parameters =
        task {
            let context = DefaultHttpContext(RequestServices = services)

            context.User <-
                ClaimsPrincipal(
                    ClaimsIdentity(
                        [
                            Claim("grace_user_id", caller)
                            yield!
                                callerName
                                |> Option.map (fun name -> Claim(ClaimTypes.Name, name))
                                |> Option.toList
                        ],
                        "test"
                    )
                )

            context.Items[Constants.CorrelationId] <- generateCorrelationId ()

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new IO.MemoryStream(Text.Encoding.UTF8.GetBytes(serialize parameters))
            context.Response.Body <- new IO.MemoryStream()
            let! answer = Grace.Server.Unit.Tests.EntityNotFoundAnswers.run handler context
            return answer.Status, answer.Body
        }

    /// The Approve route's permission check and handler, composed as Startup composes them.
    let approveRoute: HttpHandler =
        AuthorizationMiddleware.requiresPermissionResolved ApprovalRequest.resolveStoredRequestForRespond<Approval.ApproveApprovalRequestParameters>
        >=> ApprovalRequest.Approve

    /// `applier` applies, Alice approves and `applier` applies again, with the PromotionSet on `home` and the
    /// ApprovalRequest on `destination`.
    let applyWithApproval (silos: InProcessSilo array) (home: InProcessSilo) (destination: InProcessSilo) (applier: string) (applierName: string option) =
        task {
            let repositoryId, branchId, promotionSetId, rootId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let grains, storage = home.GrainFactory, home.Storage

            let earlierEvents =
                (RecordedReferenceStorage.storedRow
                    { ReferenceDto.Default with
                        ReferenceId = Guid.NewGuid()
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        BranchId = branchId
                        DirectoryId = Guid.NewGuid()
                        Sha256Hash = Sha256Hash "earlier-sha256"
                        Blake3Hash = Blake3Hash "earlier-blake3"
                        ReferenceType = ReferenceType.Promotion
                        ReferenceText = ReferenceText "earlier"
                        CreatedAt = getCurrentInstant().Minus(Duration.FromHours 1)
                    })
                    .State

            let earlier =
                earlierEvents
                |> Array.fold (fun dto event -> ReferenceDto.UpdateDto event dto) ReferenceDto.Default

            let referenceGrainId (id: ReferenceId) = grains.GetGrain<IReferenceActor>(id).GetGrainId()
            storage.Seed(referenceGrainId earlier.ReferenceId, List<ReferenceEvent>(earlierEvents))

            let branchCreated: BranchEvent =
                let metadata = EventMetadata.New "branch-created" Constants.GraceSystemUser
                metadata.Properties["basedOnReferenceDto"] <- serialize earlier

                {
                    Event =
                        BranchEventType.Created(
                            branchId,
                            BranchName "main",
                            Constants.DefaultParentBranchId,
                            earlier.ReferenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            [| ReferenceType.Promotion |],
                            ResourceVisibility.Public,
                            ResourceOwnership.RepositoryOwned,
                            UserId String.Empty
                        )
                    Metadata = metadata
                }

            storage.Seed(grains.GetGrain<IBranchActor>(branchId).GetGrainId(), List<BranchEvent>([ branchCreated ]))

            // The Branch's publication record names the earlier Promotion as current (Decision 34R2A).
            storage.Seed(
                GrainId.Create(Grace.Actors.Constants.StateName.BranchPublication, Grace.Actors.Branch.publicationKey repositoryId branchId),
                ({ Current = earlier.ReferenceId; Base = ReferenceId.Empty }: Grace.Actors.Branch.PromotionPublication)
            )

            let step =
                {
                    StepId = Guid.NewGuid()
                    Order = 0
                    OriginalPromotion = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = rootId }
                    OriginalBasePromotionReferenceId = earlier.ReferenceId
                    OriginalBaseDirectoryVersionId = earlier.DirectoryId
                    ComputedAgainstBaseDirectoryVersionId = earlier.DirectoryId
                    AppliedDirectoryVersionId = rootId
                    ConflictSummaryArtifactId = Option.None
                    ConflictStatus = StepConflictStatus.NoConflicts
                }

            let terminalId = buildPromotionReferenceId promotionSetId earlier.ReferenceId step true
            let promotionSet = grains.GetGrain<IPromotionSetActor> promotionSetId

            let setEvent event : StoredPromotionSetEvent =
                {
                    Event = event
                    RecomputeIdentity = Skippable.Skip
                    BlockedDetails = Skippable.Skip
                    Metadata = EventMetadata.New (generateCorrelationId ()) "author"
                }

            storage.Seed(
                promotionSet.GetGrainId(),
                List<StoredPromotionSetEvent>(
                    [
                        setEvent (
                            PromotionSetEventType.Created(
                                promotionSetId,
                                ownerId,
                                organizationId,
                                repositoryId,
                                branchId,
                                ResourceVisibility.Public,
                                ResourceOwnership.RepositoryOwned,
                                Some(UserId "author")
                            )
                        )
                        setEvent (PromotionSetEventType.StepsUpdated([ step ], earlier.ReferenceId))
                    ]
                )
            )

            /// One user's role at one scope.
            let grant user role scope : RoleAssignment =
                {
                    Principal = { PrincipalType = PrincipalType.User; PrincipalId = user }
                    Scope = scope
                    RoleId = role
                    Source = "test"
                    SourceDetail = Option.None
                    CreatedAt = getCurrentInstant ()
                }

            let repositoryScope = Scope.Repository(ownerId, organizationId, repositoryId)
            let branchScope = Scope.Branch(ownerId, organizationId, repositoryId, branchId)

            // Bob may respond to requests on this Branch, but the policy names Alice.
            for scope, assignments in
                [
                    Scope.System, []
                    Scope.Owner ownerId, []
                    Scope.Organization(ownerId, organizationId), []
                    repositoryScope, [ grant applier "RepositoryAdmin" repositoryScope ]
                    branchScope,
                    [
                        grant "alice" "BranchApprovalResponder" branchScope
                        grant "bob" "BranchApprovalResponder" branchScope
                    ]
                ] do
                let state: Grace.Actors.AccessControl.AccessControlState = { Assignments = assignments }

                storage.Seed(grains.GetGrain<IAccessControlActor>(Grace.Actors.AccessControl.getScopeKey scope).GetGrainId(), state)

            let policyActor = destination.GrainFactory.GetGrain<IApprovalPoliciesActor>(repositoryId)
            let policyId = policyActor.GetGrainId()
            let mutable writing = false
            let policyReads = ConcurrentQueue<SiloAddress * GrainId>()
            let turns name = SimulatedGrainTurns(name, TimeSpan.FromSeconds 30.0)
            let grainId (grainType: string) (key: Guid) = GrainId.Create(GrainType.Create grainType, GrainIdKeyExtensions.CreateGuidKey key)

            let directoryGrain (id: DirectoryVersionId) =
                let root =
                    DirectoryVersion(
                        DirectoryVersionId = id,
                        RepositoryId = repositoryId,
                        RelativePath = Constants.RootDirectoryPath,
                        Sha256Hash = Sha256Hash $"sha256-{id}",
                        Blake3Hash = Blake3Hash $"blake3-{id}"
                    )

                let dto = { DirectoryVersionDto.Default with DirectoryVersion = root }

                ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult dto)
                    | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Orleans.Concurrency.Immutable [| dto |]))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let repositoryGrain =
                ActorTestHarness.dispatchProxy<IRepositoryActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        box (
                            Task.FromResult
                                { RepositoryDto.Default with
                                    RepositoryId = repositoryId
                                    OwnerId = ownerId
                                    OrganizationId = organizationId
                                    RepositoryType = RepositoryType.Public
                                }
                        )
                    | name -> failwith $"Unexpected Repository call {name}.")

            // Policy administration uses the other silo's grain factory. Apply runs on home.
            let factory =
                ActorTestHarness.grainFactory (fun grain key ->
                    if key :? string then
                        box (grains.GetGrain(grain, unbox<string> key))
                    elif grain = typeof<IApprovalPoliciesActor> && writing then
                        box policyActor
                    elif grain = typeof<IDirectoryVersionActor> then
                        let id = unbox<Guid> key
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> (turns "directory") (grainId "directoryversion" id) (directoryGrain id))
                    elif grain = typeof<IRepositoryActor> then
                        box (ActorTestHarness.turnGated<IGatedRepositoryActor> (turns "repository") (grainId "repository" repositoryId) repositoryGrain)
                    elif
                        [
                            typeof<IApprovalPoliciesActor>
                            typeof<IApprovalRequestActor>
                            typeof<IBranchActor>
                            typeof<IReferenceActor>
                            typeof<IPromotionSetActor>
                            typeof<IPromotionQueueActor>
                        ]
                        |> List.contains grain
                    then
                        box (grains.GetGrain(grain, unbox<Guid> key))
                    else
                        failwith $"Unexpected grain {grain.Name} {key}.")

            let storedReference id = storage.Stored<List<ReferenceEvent>>(referenceGrainId id)

            /// Answers the Branch's Promotion queries from committed documents, newest first.
            let container =
                Grace.Server.Unit.Tests.RecordingReferenceContainer(fun query _ ->
                    let types = RecordedReferenceStorage.queriedTypes query

                    if
                        query.QueryText.Contains("created.BranchId")
                        && (types.Length = 0
                            || Array.contains (getDiscriminatedUnionCaseName ReferenceType.Promotion) types)
                    then
                        [
                            [| terminalId; earlier.ReferenceId |]
                            |> Array.choose storedReference
                            |> Array.map (fun events -> box (Grace.Actors.Services.ReferenceEventValue(State = events.ToArray())))
                        ]
                    else
                        [ Array.empty ])

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(GracePermissionEvaluator())
                    .AddSingleton<IBranchScopeRoleReader>(BranchScopeRoleReader())
                    .AddSingleton<Grace.Actors.IApprovalPolicySnapshotResolver>(PromotionSet.ApprovalPolicySnapshotResolver())
                    .BuildServiceProvider()

            let post caller callerName handler parameters = post services repositoryId branchId caller callerName handler parameters

            let apply () = post applier applierName PromotionSet.Apply (PromotionSet.ApplyPromotionSetParameters(PromotionSetId = string promotionSetId))

            // Only CreatedBy names the Grace user. Events keep the name the server records for every other request.
            let eventPrincipal = applierName |> Option.defaultValue "http"

            let storedSetEvents () = storage.Stored<List<StoredPromotionSetEvent>>(promotionSet.GetGrainId()).Value

            let setEvents () = storedSetEvents () |> Seq.map (fun stored -> stored.Event) |> Seq.toArray

            let creates = ConcurrentQueue<SiloAddress * GrainId>()

            // Apply asks for broker acceptance of each Created event. Without a broker, take the actor's best-effort path.
            InProcessSilo.Incoming <-
                Func<_, _>(fun context ->
                    if context.Grain :? IReferenceActor && context.MethodName = "Handle" then
                        (context.Request.GetArgument(1) :?> EventMetadata)
                            .Properties.Remove(Grace.Actors.Reference.ReferenceCreatedRequiresBrokerAcceptanceProperty)
                        |> ignore

                    if
                        context.Grain :? IApprovalPoliciesActor
                        && context.MethodName = "GetAll"
                        && context.SourceId.HasValue
                    then
                        policyReads.Enqueue((context.TargetContext.Address.SiloAddress, context.SourceId.Value))

                    if context.Grain :? IApprovalRequestActor && context.MethodName = "Create" then
                        creates.Enqueue((context.TargetContext.Address.SiloAddress, context.SourceId.Value))

                    context.Invoke())

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            let previousServices = Grace.Actors.Context.hostServiceProvider
            let previousLogger = ApplicationContext.loggerFactory

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container
                Grace.Actors.Context.setHostServiceProvider services
                ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! warm = ColdGrainPlacement.onSilo home.Address (fun () -> promotionSet.Get "warm")
                            Assert.That(warm.PromotionSetId, Is.EqualTo promotionSetId)

                            // Refuse the first cold policy read before any Apply event or ApprovalRequest can be saved.
                            let before = setEvents ()

                            storage.BeforeRead <-
                                fun id ->
                                    if id = policyId then
                                        failwith "policy read unavailable"

                            // Orleans can cache the first address even after a failed activation. Place that first call too.
                            let! unavailable, failure = ColdGrainPlacement.onSilo destination.Address apply
                            storage.BeforeRead <- ignore
                            Assert.That(unavailable, Is.EqualTo 503, failure)
                            Assert.That((deserialize<GraceError> failure).Error, Does.Contain "retry")
                            Assert.That(setEvents (), Is.EqualTo before)
                            Assert.That(creates, Is.Empty)

                            writing <- true

                            let create =
                                Approval.CreateApprovalPolicyParameters(
                                    OwnerId = string ownerId,
                                    OrganizationId = string organizationId,
                                    RepositoryId = string repositoryId,
                                    TargetBranchId = string branchId,
                                    Name = "Alice approves main",
                                    Subject = "promotion",
                                    RequiredResponder = "user:alice",
                                    TimeoutSeconds = Nullable 3600
                                )

                            let! createdStatus, createdBody =
                                ColdGrainPlacement.onSilo destination.Address (fun () -> post "admin" Option.None ApprovalPolicy.Create create)

                            Assert.That(createdStatus, Is.EqualTo 200, createdBody)
                            let saved = (deserialize<GraceReturnValue<ApprovalPolicy>> createdBody).ReturnValue

                            let enable =
                                Approval.EnableApprovalPolicyParameters(
                                    OwnerId = string ownerId,
                                    OrganizationId = string organizationId,
                                    RepositoryId = string repositoryId,
                                    TargetBranchId = string branchId,
                                    ApprovalPolicyId = string saved.ApprovalPolicyId
                                )

                            let! enabledStatus, enabledBody = post "admin" Option.None ApprovalPolicy.Enable enable
                            Assert.That(enabledStatus, Is.EqualTo 200, enabledBody)
                            let policy = (deserialize<GraceReturnValue<ApprovalPolicy>> enabledBody).ReturnValue
                            Assert.That(policy.Status, Is.EqualTo ApprovalPolicyStatus.Enabled)
                            writing <- false
                            policyReads.Clear()

                            // The hint puts the new ApprovalRequest on `destination`. The PromotionSet is already active on `home`.
                            let! firstStatus, firstBody = ColdGrainPlacement.onSilo destination.Address apply

                            // Whatever Apply answers next, its Create call must have crossed the silos this case names.
                            let readSilo, readSource = Seq.exactlyOne policyReads
                            Assert.That(readSilo, Is.EqualTo destination.Address)
                            Assert.That(readSource, Is.EqualTo(promotionSet.GetGrainId()))
                            TestContext.Out.WriteLine($"Apply on {home.Address} read policy {policy.ApprovalPolicyId} on {readSilo}.")
                            let createSilo, createSource = Seq.exactlyOne creates
                            Assert.That(createSilo, Is.EqualTo destination.Address)
                            Assert.That(createSource, Is.EqualTo(promotionSet.GetGrainId()))

                            let! statistics =
                                grains.GetGrain<IManagementGrain>(0L).GetDetailedGrainStatistics(null, silos |> Array.map (fun silo -> silo.Address))

                            Assert.That(
                                statistics
                                |> Array.filter (fun row -> row.GrainId = promotionSet.GetGrainId())
                                |> Array.map (fun row -> row.SiloAddress),
                                Is.EqualTo [| home.Address |]
                            )

                            Assert.That(firstStatus, Is.EqualTo 400, firstBody)

                            Assert.That(
                                (deserialize<GraceError> firstBody).Error,
                                Is.EqualTo "Approval is required before apply can continue.",
                                "The first Apply must save an ApprovalRequest and ask for approval."
                            )

                            let expected =
                                { ApprovalRequest.Default with
                                    ApprovalPolicyId = policy.ApprovalPolicyId
                                    ApprovalPolicyVersion = policy.Version
                                    Subject = policy.Subject
                                    Scope =
                                        { policy.Scope with
                                            PromotionSetId = Some promotionSetId
                                            StepsComputationAttempt = Some warm.StepsComputationAttempt
                                            ApprovalPolicyId = Some policy.ApprovalPolicyId
                                            ApprovalPolicyVersion = Some policy.Version
                                        }
                                    RequiredResponder = policy.RequiredResponder
                                    CreatedBy = UserId applier
                                }

                            let expected = { expected with ApprovalRequestId = ApprovalStore.buildGeneratedApprovalRequestId expected }

                            let requestEvents () =
                                storage.Stored<List<ApprovalRequestEvent>>(grains.GetGrain<IApprovalRequestActor>(expected.ApprovalRequestId).GetGrainId())
                                |> Option.map Seq.toArray
                                |> Option.defaultValue Array.empty

                            let created = Seq.exactlyOne (requestEvents ())

                            match created.Event with
                            | ApprovalRequestEventType.Created saved ->
                                Assert.That(
                                    saved,
                                    Is.EqualTo
                                        { expected with
                                            CreatedAt = created.Metadata.Timestamp
                                            ExpiresAt = Some(created.Metadata.Timestamp.Plus(Duration.FromHours 1))
                                        }
                                )
                            | other -> Assert.Fail $"Expected Created, but found {other}."

                            Assert.That(created.Metadata.Principal, Is.EqualTo eventPrincipal)

                            Assert.That(firstBody, Does.Contain(string expected.ApprovalRequestId), "Apply must name the saved ApprovalRequest.")
                            Assert.That(setEvents().Length, Is.EqualTo 2, "Apply must not start before approval.")
                            Assert.That((storedReference terminalId).IsNone, Is.True)

                            let approve caller =
                                post
                                    caller
                                    Option.None
                                    approveRoute
                                    (Approval.ApproveApprovalRequestParameters(ApprovalRequestId = string expected.ApprovalRequestId, Reason = "looks good"))

                            let! bobStatus, bobBody = approve "bob"
                            Assert.That(bobStatus, Is.EqualTo 400, bobBody)
                            Assert.That(bobBody, Does.Contain "Caller does not match the stored approval responder selector.")
                            Assert.That(requestEvents().Length, Is.EqualTo 1)

                            let! aliceStatus, aliceBody = approve "alice"
                            Assert.That(aliceStatus, Is.EqualTo 200, aliceBody)

                            match (Array.last (requestEvents ())).Event with
                            | ApprovalRequestEventType.DecisionRecorded saved ->
                                Assert.That(saved.Decision, Is.EqualTo ApprovalDecision.Approve)
                                Assert.That(saved.DecidedBy, Is.EqualTo(UserId "alice"))
                                Assert.That(saved.Reason, Is.EqualTo(Some "looks good"))
                            | other -> Assert.Fail $"Expected DecisionRecorded, but found {other}."

                            let! secondStatus, secondBody = apply ()
                            Assert.That(secondStatus, Is.EqualTo 200, secondBody)
                            Assert.That(Array.last (setEvents ()), Is.EqualTo(PromotionSetEventType.Applied terminalId))
                            Assert.That((Seq.last (storedSetEvents ())).Metadata.Principal, Is.EqualTo eventPrincipal)
                            Assert.That((storedReference terminalId).IsSome, Is.True)
                            Assert.That(requestEvents().Length, Is.EqualTo 2, "The second Apply must reuse the approved request.")
                            Assert.That(creates.Count, Is.EqualTo 1)

                            TestContext.Out.WriteLine(
                                $"PromotionSet {promotionSetId} on {home.Address} created ApprovalRequest {expected.ApprovalRequestId} on {createSilo}; Alice approved it; Apply then stored Promotion {terminalId}."
                            )
                        }
                        :> Task)
            finally
                storage.BeforeRead <- ignore

                InProcessSilo.Incoming <- Func<_, _>(fun context -> context.Invoke())
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                Grace.Actors.Context.setHostServiceProvider previousServices
                ApplicationContext.loggerFactory <- previousLogger
        }

    /// Both permission checks must reject a missing Repository before asking about access or loading any actor.
    [<Test>]
    member _.PolicyManagementRefusesInvalidRepositoryBeforeLookup() =
        task {
            use services =
                ServiceCollection().AddGiraffe().AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions)).BuildServiceProvider()

            for resolve in
                [
                    ApprovalPolicy.resolvePolicyForManage
                    ApprovalPolicy.resolveStoredPolicyForManage<Approval.ShowApprovalPolicyParameters>
                ] do
                let handler = AuthorizationMiddleware.requiresPermissionResolved resolve

                for repository, name in [ null, ""; "", ""; "bad", ""; string Guid.Empty, ""; "", "known-repo" ] do
                    let body =
                        Approval.ShowApprovalPolicyParameters(RepositoryId = repository, RepositoryName = name, ApprovalPolicyId = string (Guid.NewGuid()))

                    let! status, text = post services (Guid.NewGuid()) (Guid.NewGuid()) "admin" Option.None handler body
                    Assert.That(status, Is.EqualTo 400, text)
                    Assert.That((deserialize<GraceError> text).Error, Does.Contain "RepositoryId")
        }

    /// After an ambiguous save, only another activation can say which settings committed.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PolicySaveReloadsAfterFailure(committed: bool) =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.)
            let repositoryId, id = Guid.NewGuid(), Guid.NewGuid()
            let actor = silo.GrainFactory.GetGrain<IApprovalPoliciesActor>(repositoryId)
            let grain = actor.GetGrainId()
            let storage = silo.Storage
            let send command = actor.Handle command "policy-save"

            let original =
                { ApprovalPolicy.Default with
                    ApprovalPolicyId = id
                    Name = "before"
                    Subject = "promotion"
                    RequiredResponder = "user:alice"
                    Status = ApprovalPolicyStatus.Enabled
                    Scope =
                        { ApprovalScope.Default with
                            OwnerId = ownerId
                            OrganizationId = organizationId
                            RepositoryId = repositoryId
                            TargetBranchId = Guid.NewGuid()
                            ApprovalPolicyId = Some id
                            ApprovalPolicyVersion = Some 1
                        }
                }

            let! created = send (ApprovalPolicyCommand.Create original)
            Assert.That(created, Is.EqualTo(Some original))
            let mutable reads = 0

            storage.BeforeRead <-
                fun key ->
                    if key = grain then
                        reads <- reads + 1

            let interrupt key =
                if key = grain then
                    failwith "interrupted policy save"

            if committed then
                storage.AfterWrite <- interrupt
            else
                storage.BeforeWrite <- interrupt

            let! failed =
                task {
                    try
                        let! _ = send (ApprovalPolicyCommand.SetStatus(id, ApprovalPolicyStatus.Disabled, getCurrentInstant ()))
                        return false
                    with _ ->
                        return true
                }

            storage.BeforeWrite <- ignore
            storage.AfterWrite <- ignore
            Assert.That(failed, Is.True)
            let! loaded = actor.GetAll "reload"
            Assert.That(reads, Is.Positive)

            let expected =
                if committed then
                    ApprovalPolicyStatus.Disabled
                else
                    ApprovalPolicyStatus.Enabled

            Assert.That((Array.exactlyOne loaded).Status, Is.EqualTo expected)
            let! updated = send (ApprovalPolicyCommand.Update { original with Name = "after" })
            Assert.That(updated.Value.Status, Is.EqualTo expected)
            Assert.That(updated.Value.Version, Is.EqualTo 2)
            Assert.That(updated.Value.Scope.ApprovalPolicyVersion, Is.EqualTo(Some 2))
            let! repeated = send (ApprovalPolicyCommand.Create original)
            Assert.That(repeated, Is.EqualTo updated)
            let! saved = actor.GetAll "read"
            Assert.That(Array.exactlyOne saved, Is.EqualTo updated.Value)
        }

    /// Within one silo the ApprovalRequest is copied. Between silos it is serialized. Two users apply. One has no name, as
    /// with a personal access token, and the other has a name that isn't their Grace user ID.
    [<TestCase(false, "reviewer", null);
      TestCase(true, "second-reviewer", "Second Reviewer");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplySavesTheApprovalRequestAndSucceedsOnceItsResponderApproves(acrossSilos: bool, applier: string, applierName: string) =
        task {
            let! ports =
                task {
                    use! first = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)
                    use! second = InProcessSilo.Start(TimeSpan.FromSeconds 30.0, first)
                    let silos = [| first; second |]
                    let addresses = silos |> Array.map (fun silo -> silo.Address)
                    let elapsed = Diagnostics.Stopwatch.StartNew()

                    // Orleans ignores a hint that names a silo the caller does not know yet.
                    while silos |> Array.exists (fun silo -> not (silo.KnownSilos.SetEquals addresses)) do
                        if elapsed.Elapsed > TimeSpan.FromSeconds 30.0 then
                            Assert.Fail "The silos did not see each other."

                        do! Task.Delay 50

                    do! applyWithApproval silos first (if acrossSilos then second else first) applier (Option.ofObj applierName)

                    return addresses |> Array.map (fun address -> address.Endpoint.Port)
                }

            let listening =
                Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                |> Array.map (fun endpoint -> endpoint.Port)

            Assert.That(ports |> Array.filter (fun port -> Array.contains port listening), Is.Empty, "Both silos must stop listening.")

            TestContext.Out.WriteLine($"Silo ports {ports[0]} and {ports[1]} stopped listening.")
        }
