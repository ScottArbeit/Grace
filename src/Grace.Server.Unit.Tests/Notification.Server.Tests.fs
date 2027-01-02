namespace Grace.Server.Tests

open Grace.Server.Notification
open Grace.Server.Branch
open Grace.Server.Security
open Grace.Types
open Grace.Types.Events
open Grace.Types.Queue
open Grace.Types.Common
open Grace.Types.Authorization
open Grace.Types.Automation
open Grace.Types.Reference
open Grace.Types.Visibility
open Grace.Types.Library
open Microsoft.AspNetCore.SignalR
open Microsoft.AspNetCore.Http
open NodaTime
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Security.Claims
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

/// Covers notification Server behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type NotificationServerTests() =

    /// Constructs metadata fixtures used by the notification projection assertions.
    let metadata correlationId repositoryId =
        let properties = Dictionary<string, string>()
        properties[nameof RepositoryId] <- $"{repositoryId}"

        {
            Timestamp = Instant.FromUtc(2026, 7, 9, 10, 30)
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = properties
        }

    /// Marks an event fixture as private at creation time.
    let markPrivateContributorOwned (metadata: EventMetadata) =
        metadata.Properties["Visibility"] <- $"{ResourceVisibility.Private}"
        metadata.Properties["Ownership"] <- $"{ResourceOwnership.ContributorOwned}"
        metadata

    /// Creates a fake permission evaluator that records the requested authorization resource.
    let evaluatorReturning decision (observed: ResizeArray<Operation * Resource>) =
        { new IGracePermissionEvaluator with
            member _.CheckAsync(_, _, operation, resource) =
                observed.Add(operation, resource)
                Task.FromResult(Decided decision)

            member _.CheckForRouteAsync(_, _, _, _) = failwith "Notification subscriptions don't use route checks."
            member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Notification subscriptions don't use route checks."
            member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."
        }

    /// A service provider that answers only the given services, for subscription audience checks without a host.
    let servicesOf (services: (Type * obj) list) =
        { new IServiceProvider with
            member _.GetService serviceType =
                services
                |> List.tryFind (fun (registered, _) -> registered = serviceType)
                |> Option.map snd
                |> Option.defaultValue null
        }

    /// Creates a branch dto with stable identity for subscription authorization tests.
    let subscriptionBranch ownerId organizationId repositoryId branchId : Grace.Types.Branch.BranchDto =
        { Grace.Types.Branch.BranchDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; BranchId = branchId }

    /// Records selected connections and parent updates and lets tests complete or fail current Branch sends.
    let recordingHubContext
        (observedTargets: ResizeArray<string * string * string array>)
        (parentUpdates: ResizeArray<RepositoryId * BranchId>)
        (notify: CurrentBranchReferenceNotification -> Task)
        =
        let client =
            { new IGraceClientConnection with
                member _.RegisterRepository _ = Task.CompletedTask
                member _.RegisterParentBranch _ _ = Task.CompletedTask
                member _.RegisterCurrentBranch _ _ = Task.CompletedTask
                member _.RegisterLibraryContent _ = Task.CompletedTask
                member _.NotifyRepository(_, _) = Task.CompletedTask
                member _.NotifyLibraryContentAvailable _ = Task.CompletedTask
                member _.NotifyLibraryCatalogChanged _ = Task.CompletedTask

                member _.NotifyParentBranchUpdated(repositoryId, branchId) =
                    parentUpdates.Add(repositoryId, branchId)
                    Task.CompletedTask

                member _.NotifyCurrentBranchReference payload = notify payload

                member _.NotifyOnCommit(_, _, _, _) = Task.CompletedTask
                member _.NotifyOnCheckpoint(_, _, _, _) = Task.CompletedTask
                member _.NotifyOnSave(_, _, _, _) = Task.CompletedTask
                member _.NotifyAutomationEvent _ = Task.CompletedTask
                member _.ServerToClientMessage _ = Task.CompletedTask
            }

        let clients =
            { new IHubClients<IGraceClientConnection> with
                member _.All = client
                member _.AllExcept _ = client
                member _.Client _ = client

                member _.Clients connectionIds =
                    observedTargets.Add("Clients", String.Empty, connectionIds |> Seq.toArray)
                    client

                member _.Group groupName =
                    observedTargets.Add("Group", groupName, Array.empty)
                    client

                member _.GroupExcept(groupName, excludedConnectionIds) =
                    observedTargets.Add("GroupExcept", groupName, excludedConnectionIds |> Seq.toArray)
                    client

                member _.Groups _ = client
                member _.User _ = client
                member _.Users _ = client
            }

        let groups =
            { new IGroupManager with
                member _.AddToGroupAsync(_, _, _: CancellationToken) = Task.CompletedTask
                member _.RemoveFromGroupAsync(_, _, _: CancellationToken) = Task.CompletedTask
            }

        { new IHubContext<NotificationHub, IGraceClientConnection> with
            member _.Clients = clients
            member _.Groups = groups
        }

    /// A server-authenticated Watch identity for current-branch delivery tests.
    let watchPrincipal (userId: string) = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, userId) |], "test"))

    /// One role assignment naming a Watch user, as an AccessControl actor returns it.
    let assignmentFor (userId: string) (roleId: string) (scope: Scope) =
        {
            Principal = PrincipalMapper.getPrincipals (watchPrincipal userId) |> List.head
            Scope = scope
            RoleId = roleId
            Source = "test"
            SourceDetail = Option.None
            CreatedAt = Instant.MinValue
        }

    /// Grants `RepositoryReader`, and with it BranchRead, to each user at whatever Repository scope is read.
    let repositoryReaders (userIds: string list) (scope: Scope) =
        match scope with
        | Scope.Repository _ ->
            userIds
            |> List.map (fun userId -> assignmentFor userId "RepositoryReader" scope)
        | _ -> []

    /// The real permission evaluator over an in-memory assignment store. Each scope read is recorded, and `grants` is
    /// asked at the moment of the read, so a test can change a grant between deliveries.
    let countingEvaluator (grants: Scope -> RoleAssignment list) (reads: ConcurrentQueue<Scope>) =
        GracePermissionEvaluator(
            (fun (scope, _) ->
                reads.Enqueue scope
                Task.FromResult(grants scope)),
            (fun _ -> Task.FromResult [])
        )
        :> IGracePermissionEvaluator

    /// A Branch and live Save Reference with the given visibility facts, as delivery reads them.
    let deliverySource repositoryId branchId referenceId visibility ownership (creator: string) =
        let branchDto =
            { subscriptionBranch (Guid.NewGuid()) (Guid.NewGuid()) repositoryId branchId with Visibility = visibility; Ownership = ownership; UserId = creator }

        let referenceDto =
            { ReferenceDto.Default with
                ReferenceId = referenceId
                RepositoryId = repositoryId
                BranchId = branchId
                ReferenceType = ReferenceType.Save
                Visibility = visibility
                Ownership = ownership
                CreatorUserId = Some creator
            }

        branchDto, referenceDto

    /// Delivers one Save notification and returns the result with the connection ids the hub was asked to reach.
    let deliverSaveAsync services (branchDto: Grace.Types.Branch.BranchDto) (referenceDto: ReferenceDto) =
        task {
            let observedTargets = ResizeArray<string * string * string array>()

            let payload =
                { CurrentBranchReferenceNotification.Default with
                    RepositoryId = referenceDto.RepositoryId
                    BranchId = referenceDto.BranchId
                    ReferenceId = referenceDto.ReferenceId
                    ReferenceType = ReferenceType.Save
                }

            let publication = WatchPublicationAttempt()

            let! result =
                deliverCurrentBranchReference
                    publication
                    (recordingHubContext observedTargets (ResizeArray()) (fun _ -> Task.CompletedTask))
                    services
                    "delivery-test"
                    branchDto
                    referenceDto
                    payload

            publication.Complete()

            let reached =
                observedTargets
                |> Seq.collect (fun (selector, _, connectionIds) -> if selector = "Clients" then connectionIds else Array.empty)
                |> Seq.sort
                |> Seq.toArray

            let groupSends =
                observedTargets
                |> Seq.filter (fun (selector, _, _) -> selector <> "Clients")
                |> Seq.length

            return result, reached, groupSends
        }

    /// Creates a fake repository-group hub that records or fails library wake delivery.
    let libraryWakeHubContext failDelivery (observedGroups: ResizeArray<string>) (observedPayloads: ResizeArray<LibraryContentAvailable>) =
        let client =
            { new IGraceClientConnection with
                member _.RegisterRepository _ = Task.CompletedTask
                member _.RegisterParentBranch _ _ = Task.CompletedTask
                member _.RegisterCurrentBranch _ _ = Task.CompletedTask
                member _.RegisterLibraryContent _ = Task.CompletedTask
                member _.NotifyRepository(_, _) = Task.CompletedTask

                member _.NotifyLibraryContentAvailable payload =
                    if failDelivery then
                        Task.FromException(InvalidOperationException("Injected wake failure."))
                    else
                        observedPayloads.Add payload
                        Task.CompletedTask

                member _.NotifyLibraryCatalogChanged _ = Task.CompletedTask

                member _.NotifyCurrentBranchReference _ = Task.CompletedTask
                member _.NotifyParentBranchUpdated(_, _) = Task.CompletedTask
                member _.NotifyOnCommit(_, _, _, _) = Task.CompletedTask
                member _.NotifyOnCheckpoint(_, _, _, _) = Task.CompletedTask
                member _.NotifyOnSave(_, _, _, _) = Task.CompletedTask
                member _.NotifyAutomationEvent _ = Task.CompletedTask
                member _.ServerToClientMessage _ = Task.CompletedTask
            }

        let clients =
            { new IHubClients<IGraceClientConnection> with
                member _.All = client
                member _.AllExcept _ = client
                member _.Client _ = client
                member _.Clients _ = client

                member _.Group groupName =
                    observedGroups.Add groupName
                    client

                member _.GroupExcept(_, _) = client
                member _.Groups _ = client
                member _.User _ = client
                member _.Users _ = client
            }

        { new IHubContext<NotificationHub, IGraceClientConnection> with
            member _.Clients = clients
            member _.Groups = Unchecked.defaultof<IGroupManager>
        }

    /// Creates a fake SignalR group manager that records add/remove operations in order.
    let recordingGroupManager (operations: ResizeArray<string * string>) =
        { new IGroupManager with
            member _.AddToGroupAsync(_, groupName, _: CancellationToken) =
                operations.Add("add", groupName)
                Task.CompletedTask

            member _.RemoveFromGroupAsync(_, groupName, _: CancellationToken) =
                operations.Add("remove", groupName)
                Task.CompletedTask
        }

    let subscriberOwnerId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e01")
    let subscriberOrganizationId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e02")
    let subscriberRepositoryId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e03")
    let otherRepositoryId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e04")
    let subscriberBranchId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e05")
    let subscriberParentBranchId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e06")
    let subscriberScope = Scope.Repository(subscriberOwnerId, subscriberOrganizationId, subscriberRepositoryId)
    let otherRepositoryScope = Scope.Repository(subscriberOwnerId, subscriberOrganizationId, otherRepositoryId)

    /// A signed-in caller, as the hub sees it.
    let signedInSubscriber = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, "notification-subscriber") |], "test"))

    /// The real permission evaluator over an assignment loader that grants `RepositoryReader` at `readerScopes` and
    /// records each scope it is asked about. With `loaderFails`, every lookup times out.
    let subscriptionEvaluator (readerScopes: Scope list) (loaderFails: bool) (requestedScopes: ResizeArray<Scope>) =
        let loadAssignments (scope: Scope, _correlationId: string) =
            requestedScopes.Add scope

            if loaderFails then
                Task.FromException<RoleAssignment list>(TimeoutException "assignment lookup timed out")
            else
                Task.FromResult(
                    if List.contains scope readerScopes then
                        [
                            {
                                Principal = { PrincipalType = PrincipalType.User; PrincipalId = "notification-subscriber" }
                                Scope = scope
                                RoleId = "RepositoryReader"
                                Source = "test"
                                SourceDetail = None
                                CreatedAt = NodaTime.Instant.FromUnixTimeSeconds 0L
                            }
                        ]
                    else
                        []
                )

        GracePermissionEvaluator(loadAssignments, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

    /// A stored repository with the subscription tests' identity.
    let storedSubscriberRepository =
        { Grace.Types.Repository.RepositoryDto.Default with
            OwnerId = subscriberOwnerId
            OrganizationId = subscriberOrganizationId
            RepositoryId = subscriberRepositoryId
        }

    /// Connection state after the hub authorized `RegisterCurrentBranch` for `branchId` in `repositoryId`.
    let connectionWithCurrentBranch repositoryId branchId =
        task {
            let items = Dictionary<obj, obj>()
            do! replaceCurrentBranchGroupMembership (recordingGroupManager (ResizeArray())) "connection-1" items repositoryId branchId CancellationToken.None
            return items
        }

    /// Runs a hub registration and returns the message it was refused with, if any.
    let refusalOf (registration: unit -> Task) =
        task {
            try
                do! registration ()
                return None
            with :? HubException as ex ->
                return Some ex.Message
        }

    /// Records the group and callback selected by each server publisher.
    let recordingPublisherContext (observedGroups: ResizeArray<string>) (calls: ResizeArray<string * Guid * Guid>) =
        /// Watch displays the child name first and the parent name second.
        let recordBranch (kind: string) (branchName: BranchName) (parentName: BranchName) id referenceId =
            Assert.That(branchName, Is.EqualTo(BranchName "child"), kind)
            Assert.That(parentName, Is.EqualTo(BranchName "parent"), kind)
            calls.Add(kind, id, referenceId)
            Task.CompletedTask

        let record name id referenceId =
            calls.Add(name, id, referenceId)
            Task.CompletedTask

        let client =
            { new IGraceClientConnection with
                member _.RegisterRepository _ = Task.CompletedTask
                member _.RegisterParentBranch _ _ = Task.CompletedTask
                member _.RegisterCurrentBranch _ _ = Task.CompletedTask
                member _.RegisterLibraryContent _ = Task.CompletedTask
                member _.NotifyRepository(id, referenceId) = record "Repository" id referenceId
                member _.NotifyLibraryContentAvailable _ = Task.CompletedTask
                member _.NotifyLibraryCatalogChanged id = record "Catalog" id Guid.Empty
                member _.NotifyCurrentBranchReference _ = Task.CompletedTask
                member _.NotifyParentBranchUpdated(_, _) = Task.CompletedTask
                member _.NotifyOnCommit(branch, parent, id, referenceId) = recordBranch "Commit" branch parent id referenceId
                member _.NotifyOnCheckpoint(branch, parent, id, referenceId) = recordBranch "Checkpoint" branch parent id referenceId
                member _.NotifyOnSave(branch, parent, id, referenceId) = recordBranch "Save" branch parent id referenceId
                member _.NotifyAutomationEvent envelope = record "Automation" envelope.RepositoryId Guid.Empty
                member _.ServerToClientMessage _ = Task.CompletedTask
            }

        let clients =
            { new IHubClients<IGraceClientConnection> with
                member _.All = client
                member _.AllExcept _ = client
                member _.Client _ = client
                member _.Clients _ = client

                member _.Group groupName =
                    observedGroups.Add groupName
                    client

                member _.GroupExcept(_, _) = client
                member _.Groups _ = client
                member _.User _ = client
                member _.Users _ = client
            }

        { new IHubContext<NotificationHub, IGraceClientConnection> with
            member _.Clients = clients
            member _.Groups = Unchecked.defaultof<IGroupManager>
        }

    /// Finds SignalR group calls in F# source whose group name is written inline instead of coming from a group-key helper.
    let inlineGroupNames (source: string) =
        Regex.Matches(source, @"(?:\.Group|\.GroupExcept)\(\s*\$\x22|(?:AddToGroupAsync|RemoveFromGroupAsync)\([^,]*,\s*\$\x22")
        |> Seq.map (fun matched -> matched.Value)
        |> Seq.toList

    /// Replays an Apply after all its Promotions are visible. Each step adds one file and shares the same timestamp.
    [<TestCase(10)>]
    [<TestCase(50)>]
    member _.PromotionDiffUsesEachStepsOwnPredecessor(stepCount: int) =
        task {
            let promotionSetId = Guid.NewGuid()
            let createdAt = Instant.FromUtc(2026, 12, 26, 10, 0)

            // Step zero is the Branch's previous terminal Promotion. The ReferenceIds sort out of step order.
            let promotions =
                Array.init (stepCount + 1) (fun step ->
                    { ReferenceDto.Default with
                        ReferenceId = Guid((step * 17) % 53 + 1, 0s, 0s, Array.zeroCreate<byte> 8)
                        DirectoryId = Guid.NewGuid()
                        ReferenceType = ReferenceType.Promotion
                        CreatedAt = if step = 0 then createdAt.Minus(Duration.FromMinutes(1L)) else createdAt
                    })

            let byId = promotions |> Array.map (fun p -> p.ReferenceId, p) |> dict

            let files =
                promotions
                |> Array.mapi (fun step p -> p.DirectoryId, Set.ofList [ 1..step ])
                |> dict

            let reads = ResizeArray<ReferenceId>()
            let diffs = ResizeArray<DirectoryVersionId * DirectoryVersionId>()

            /// Records one Reference.Get per call, regardless of whether its actor would already be active.
            let readReference id =
                reads.Add id
                Task.FromResult byId[id]

            /// Records the ordered roots sent to the Diff actor.
            let compareVersions before after =
                diffs.Add(before, after)
                Task.FromResult()

            for step in stepCount .. -1 .. 1 do
                let links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        if step = stepCount then
                            ReferenceLinkType.PromotionSetTerminal promotionSetId
                        ReferenceLinkType.BasedOn promotions[step - 1].ReferenceId
                    ]

                do! Subscriber.preparePromotionDiff readReference compareVersions promotions[step].DirectoryId links

            TestContext.Out.WriteLine($"Steps {stepCount}, predecessor reads {reads.Count}, comparisons {diffs.Count}")
            Assert.That(diffs, Has.Count.EqualTo(stepCount))
            Assert.That(reads, Has.Count.EqualTo(stepCount))

            for index in 0 .. stepCount - 1 do
                let step = stepCount - index
                let before, after = diffs[index]
                Assert.That(diffs[index], Is.EqualTo((promotions[step - 1].DirectoryId, promotions[step].DirectoryId)))
                Assert.That(reads[index], Is.EqualTo(promotions[step - 1].ReferenceId))
                Assert.That(Set.difference files[after] files[before], Is.EqualTo(Set.singleton step))
        }

    /// A Branch's first Promotion needs neither a predecessor read nor a diff, even on delayed delivery.
    [<Test>]
    member _.PromotionDiffSkipsFirstPromotion() =
        task {
            /// Any lookup would spend a read without a linked Reference.
            let noRead _ = failwith "The first Promotion has no predecessor to read."

            /// A later Promotion must never supply a comparison for the first one.
            let noDiff _ _ = failwith "The first Promotion has no previous version to compare."

            do! Subscriber.preparePromotionDiff noRead noDiff (Guid.NewGuid()) []

            do! Subscriber.preparePromotionDiff noRead noDiff (Guid.NewGuid()) [ ReferenceLinkType.IncludedInPromotionSet(Guid.NewGuid()) ]

            do! Subscriber.preparePromotionDiff noRead noDiff (Guid.NewGuid()) [ ReferenceLinkType.BasedOn ReferenceId.Empty ]
        }

    /// Assign has an earlier Promotion but no BasedOn link. A later Promote can still name the assigned Promotion as its base.
    [<Test>]
    member _.PromotionDiffSkipsAssignButUsesItAsALinkedPredecessor() =
        task {
            let branchId = Guid.NewGuid()
            let history = Dictionary<ReferenceId, ReferenceDto>()
            let reads = ResizeArray<ReferenceId>()
            let diffs = ResizeArray<DirectoryVersionId * DirectoryVersionId>()

            /// Makes each Promotion available to the subscriber as soon as it is created.
            let recordPromotion links =
                let promotion =
                    { ReferenceDto.Default with
                        BranchId = branchId
                        ReferenceId = Guid.NewGuid()
                        ReferenceType = ReferenceType.Promotion
                        DirectoryId = Guid.NewGuid()
                        Links = links
                    }

                history.Add(promotion.ReferenceId, promotion)
                promotion

            /// Records lookups even if the requested Promotion is already in memory.
            let readReference id =
                reads.Add id
                Task.FromResult history[id]

            /// Records the ordered roots without starting a Diff actor.
            let compareVersions before after =
                diffs.Add(before, after)
                Task.FromResult()

            let initial = recordPromotion (Grace.Actors.Branch.promotionLinks ReferenceId.Empty)
            do! Subscriber.preparePromotionDiff readReference compareVersions initial.DirectoryId initial.Links
            Assert.That(reads, Is.Empty, "Initial Promotion")
            Assert.That(diffs, Is.Empty, "Initial Promotion")

            let assigned = recordPromotion List.empty
            do! Subscriber.preparePromotionDiff readReference compareVersions assigned.DirectoryId assigned.Links
            Assert.That(reads, Is.Empty, "Assign must not look up the earlier Promotion.")
            Assert.That(diffs, Is.Empty, "Assign must not prepare a diff against the earlier Promotion.")

            let next = recordPromotion (Grace.Actors.Branch.promotionLinks assigned.ReferenceId)
            do! Subscriber.preparePromotionDiff readReference compareVersions next.DirectoryId next.Links
            Assert.That(reads, Is.EqualTo([ assigned.ReferenceId ]))

            Assert.That(diffs, Has.Count.EqualTo(1))
            Assert.That(diffs[0], Is.EqualTo((assigned.DirectoryId, next.DirectoryId)))
        }

    /// The linked Reference must supply the previous Promotion's root before the server asks for a diff.
    [<Test>]
    member _.PromotionDiffSkipsUnavailablePredecessor() =
        task {
            let id = Guid.NewGuid()
            let previous = { ReferenceDto.Default with ReferenceId = id; ReferenceType = ReferenceType.Promotion; DirectoryId = Guid.NewGuid() }

            /// These reads supply no usable predecessor.
            let noDiff _ _ = failwith "Only the linked Promotion can supply the previous root."

            for result in
                [
                    ReferenceDto.Default
                    { previous with ReferenceId = Guid.NewGuid() }
                    { previous with ReferenceType = ReferenceType.Save }
                    { previous with DirectoryId = DirectoryVersionId.Empty }
                ] do
                do! Subscriber.preparePromotionDiff (fun _ -> Task.FromResult result) noDiff (Guid.NewGuid()) [ ReferenceLinkType.BasedOn id ]
        }

    /// Verifies that branch Name Glob Matching Is Case Insensitive And Supports Wildcard.
    [<TestCase("main", "main", true)>]
    [<TestCase("MAIN", "main", true)>]
    [<TestCase("release/2026.02", "release/*", true)>]
    [<TestCase("main", "*", true)>]
    [<TestCase("release", "main", false)>]
    [<TestCase("feature/promo", "release/*", false)>]
    member _.BranchNameGlobMatchingIsCaseInsensitiveAndSupportsWildcard(branchName: string, glob: string, expected: bool) =
        let actual = Subscriber.matchesBranchGlob (BranchName branchName) glob
        Assert.That(actual, Is.EqualTo(expected))

    /// Verifies that SignalR reference notification fanout is suppressed for currently hidden references.
    [<Test>]
    member _.ReferenceNotificationProjectionSuppressesCurrentHiddenReference() = Assert.That(Subscriber.shouldNotifyReferenceProjection (Some false), Is.False)

    /// Verifies that SignalR reference notification fanout is suppressed when the current reference cannot be established.
    [<Test>]
    member _.ReferenceNotificationProjectionSuppressesUnestablishedReference() = Assert.That(Subscriber.shouldNotifyReferenceProjection None, Is.False)

    /// Verifies that deleted references are treated as hidden for public projection fanout.
    [<Test>]
    member _.ReferenceProjectionSuppressesDeletedPublicReference() =
        let referenceDto =
            { ReferenceDto.Default with
                ReferenceId = System.Guid.NewGuid()
                Visibility = ResourceVisibility.Public
                Ownership = ResourceOwnership.RepositoryOwned
                DeletedAt = Some(Instant.FromUtc(2026, 7, 9, 10, 0))
            }

        Assert.That(Subscriber.referenceDtoAllowsPublicProjection referenceDto, Is.False)

    /// Verifies that private reference creation metadata stays suppressed even after the current reference is public.
    [<Test>]
    member _.PrivateReferenceCreatedProjectionStaysSuppressedAfterReveal() =
        let eventMetadata =
            metadata "corr-private-created-after-reveal" (Guid.NewGuid())
            |> markPrivateContributorOwned

        Assert.That(Subscriber.shouldNotifyReferenceCreatedProjection eventMetadata (Some true), Is.False)

    /// Verifies that public reference creation still publishes when the current reference is public.
    [<Test>]
    member _.PublicReferenceCreatedProjectionAllowsCurrentPublicReference() =
        let eventMetadata = metadata "corr-public-created" (Guid.NewGuid())

        Assert.That(Subscriber.shouldNotifyReferenceCreatedProjection eventMetadata (Some true), Is.True)

    /// Verifies that PromotionSet created events carry their own source id for projection rechecks.
    [<Test>]
    member _.PromotionSetCreatedProjectionIdUsesCreatedEventSource() =
        let repositoryId = Guid.NewGuid()
        let promotionSetId = Guid.NewGuid()

        let promotionSetEvent: PromotionSet.PromotionSetEvent =
            {
                Event =
                    PromotionSet.PromotionSetEventType.Created(
                        promotionSetId,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        repositoryId,
                        Guid.NewGuid(),
                        ResourceVisibility.Public,
                        ResourceOwnership.RepositoryOwned,
                        Some(UserId "creator@example.test")
                    )
                Metadata = metadata "corr-promotion-set-created" repositoryId
            }

        let projectionId = Subscriber.tryGetPromotionSetProjectionId (GraceEvent.PromotionSetEvent promotionSetEvent)
        Assert.That(projectionId, Is.EqualTo(Some promotionSetId))

    /// Verifies that non-create PromotionSet events derive source scope from actor identity metadata.
    [<Test>]
    member _.PromotionSetNonCreateProjectionIdUsesActorIdWhenScopeMetadataIsMissing() =
        let repositoryId = Guid.NewGuid()
        let promotionSetId = Guid.NewGuid()
        let eventMetadata = metadata "corr-promotion-set-applied" repositoryId
        eventMetadata.Properties["ActorId"] <- $"{promotionSetId}"

        let promotionSetEvent: PromotionSet.PromotionSetEvent = { Event = PromotionSet.PromotionSetEventType.Applied(Guid.NewGuid()); Metadata = eventMetadata }

        let projectionId = Subscriber.tryGetPromotionSetProjectionId (GraceEvent.PromotionSetEvent promotionSetEvent)
        Assert.That(projectionId, Is.EqualTo(Some promotionSetId))

    /// Verifies that non-create PromotionSet events without source scope remain unscoped for suppression.
    [<Test>]
    member _.PromotionSetNonCreateProjectionIdIsMissingWithoutScopeMetadata() =
        let repositoryId = Guid.NewGuid()
        let eventMetadata = metadata "corr-promotion-set-missing-scope" repositoryId

        let promotionSetEvent: PromotionSet.PromotionSetEvent = { Event = PromotionSet.PromotionSetEventType.ApplyStarted; Metadata = eventMetadata }

        let projectionId = Subscriber.tryGetPromotionSetProjectionId (GraceEvent.PromotionSetEvent promotionSetEvent)
        Assert.That(projectionId, Is.EqualTo(Option.None))

    /// Verifies that retry-like queue events carry PromotionSet scope directly from the event payload.
    [<Test>]
    member _.PromotionQueueProjectionIdUsesEventPromotionSetId() =
        let promotionSetId = Guid.NewGuid()

        let queueEvent: PromotionQueueEvent =
            { Event = PromotionQueueEventType.PromotionSetEnqueued promotionSetId; Metadata = metadata "corr-queue-scope" (Guid.NewGuid()) }

        let projectionId = Subscriber.tryGetPromotionSetProjectionId (GraceEvent.QueueEvent queueEvent)
        Assert.That(projectionId, Is.EqualTo(Some promotionSetId))

    /// Verifies that a logically deleted public PromotionSet counts as hidden for public fanout (Issue #638, decision 4).
    [<Test>]
    member _.PromotionSetProjectionSuppressesDeletedPublicPromotionSet() =
        let livePromotionSet =
            { PromotionSet.PromotionSetDto.Default with
                PromotionSetId = Guid.NewGuid()
                Visibility = ResourceVisibility.Public
                Ownership = ResourceOwnership.RepositoryOwned
            }

        let deletedPromotionSet = { livePromotionSet with DeletedAt = Some(Instant.FromUtc(2026, 12, 19, 10, 0)) }

        Assert.Multiple(fun () ->
            Assert.That(Subscriber.promotionSetDtoAllowsPublicProjection livePromotionSet, Is.True)
            Assert.That(Subscriber.promotionSetDtoAllowsPublicProjection deletedPromotionSet, Is.False))

    /// Verifies that finding-resolution events read their PromotionSet from the creation stamp and never from ActorId.
    [<Test>]
    member _.FindingResolvedProjectionIdUsesCreationStampOnly() =
        let repositoryId = Guid.NewGuid()
        let promotionSetId = Guid.NewGuid()

        let findingResolved (eventMetadata: EventMetadata) : Grace.Types.Review.ReviewEvent =
            {
                Event =
                    Grace.Types.Review.ReviewEventType.FindingResolved(
                        Guid.NewGuid(),
                        Grace.Types.Review.FindingResolutionState.Approved,
                        UserId "reviewer@example.test",
                        Option.None
                    )
                Metadata = eventMetadata
            }

        let stampedMetadata = metadata "corr-finding-stamped" repositoryId
        stampedMetadata.Properties[nameof PromotionSetId] <- $"{promotionSetId}"

        let actorOnlyMetadata = metadata "corr-finding-actor-only" repositoryId
        actorOnlyMetadata.Properties["ActorId"] <- $"{promotionSetId}"

        let stamped = GraceEvent.ReviewEvent(findingResolved stampedMetadata)
        let actorOnly = GraceEvent.ReviewEvent(findingResolved actorOnlyMetadata)

        Assert.Multiple(fun () ->
            Assert.That(Subscriber.tryGetPromotionSetProjectionId stamped, Is.EqualTo(Some promotionSetId))
            Assert.That(Subscriber.tryGetPromotionSetProjectionId actorOnly, Is.EqualTo(Option<PromotionSetId>.None))
            Assert.That(Subscriber.classifyPublicProjectionSource actorOnly, Is.EqualTo(Subscriber.UnestablishedPromotionSet)))

    /// A subscriber with a mapped Grace user ID but no name gets credit for their work.
    [<Test>]
    member _.RecordedActorUsesMappedUserIdWhenNameIsAbsent() =
        Assert.That(signedInSubscriber.Identity.Name, Is.Null)
        Assert.That(Grace.Server.Attribution.recordedActor signedInSubscriber, Is.EqualTo("notification-subscriber"))

    /// Verifies that a conflict report's PromotionSet comes only from its creation stamp. The ConflictReport type alone
    /// does not establish actor ownership, so an unstamped conflict report is an independently created artifact.
    [<Test>]
    member _.ConflictReportArtifactUsesCreationStampNotActorId() =
        let repositoryId = Guid.NewGuid()
        let promotionSetId = Guid.NewGuid()

        let artifactEvent artifactType (stamp: bool) : Grace.Types.Artifact.ArtifactEvent =
            let eventMetadata = metadata $"corr-artifact-{Guid.NewGuid():N}" repositoryId
            eventMetadata.Properties["ActorId"] <- $"{promotionSetId}"

            if stamp then
                eventMetadata.Properties[nameof PromotionSetId] <- $"{promotionSetId}"

            Grace.Types.Artifact.ArtifactEvent.FromMetadata(
                Grace.Types.Artifact.ArtifactEventNames.Created,
                { Grace.Types.Artifact.ArtifactMetadata.Default with ArtifactId = Guid.NewGuid(); RepositoryId = repositoryId; ArtifactType = artifactType },
                eventMetadata
            )

        let stampedConflictReport = GraceEvent.ArtifactEvent(artifactEvent Grace.Types.Artifact.ArtifactType.ConflictReport true)
        let unstampedConflictReport = GraceEvent.ArtifactEvent(artifactEvent Grace.Types.Artifact.ArtifactType.ConflictReport false)
        let unstampedAgentSummary = GraceEvent.ArtifactEvent(artifactEvent Grace.Types.Artifact.ArtifactType.AgentSummary false)

        Assert.Multiple(fun () ->
            Assert.That(Subscriber.classifyPublicProjectionSource stampedConflictReport, Is.EqualTo(Subscriber.OwningPromotionSet promotionSetId))

            Assert.That(Subscriber.tryGetPromotionSetProjectionId unstampedConflictReport, Is.EqualTo(Option<PromotionSetId>.None))
            Assert.That(Subscriber.classifyPublicProjectionSource unstampedConflictReport, Is.EqualTo(Subscriber.IndependentArtifact))
            Assert.That(Subscriber.classifyPublicProjectionSource unstampedAgentSummary, Is.EqualTo(Subscriber.IndependentArtifact)))

    /// Verifies that repository validation and standalone WorkItems are named producers, while a WorkItem linked to a
    /// PromotionSet rechecks that PromotionSet and a queue event outside membership has no public projection.
    [<Test>]
    member _.PublicProjectionSourceNamesEachProducerFamily() =
        let repositoryId = Guid.NewGuid()
        let promotionSetId = Guid.NewGuid()

        let validationResult promotionSet =
            GraceEvent.ValidationResultEvent
                {
                    Event =
                        Grace.Types.Validation.ValidationResultEventType.Recorded
                            { Grace.Types.Validation.ValidationResultDto.Default with RepositoryId = repositoryId; PromotionSetId = promotionSet }
                    Metadata = metadata "corr-validation-result" repositoryId
                }

        let workItem eventType : Grace.Types.WorkItem.WorkItemEvent = { Event = eventType; Metadata = metadata "corr-work-item" repositoryId }

        let standaloneWorkItem = GraceEvent.WorkItemEvent(workItem (Grace.Types.WorkItem.WorkItemEventType.TitleSet "Standalone title"))

        let linkedWorkItem = GraceEvent.WorkItemEvent(workItem (Grace.Types.WorkItem.WorkItemEventType.PromotionSetLinked promotionSetId))

        let pausedQueue = GraceEvent.QueueEvent { Event = PromotionQueueEventType.Paused; Metadata = metadata "corr-queue-paused" repositoryId }

        let enqueued =
            GraceEvent.QueueEvent
                { Event = PromotionQueueEventType.PromotionSetEnqueued promotionSetId; Metadata = metadata "corr-queue-enqueued" repositoryId }

        Assert.Multiple(fun () ->
            Assert.That(Subscriber.classifyPublicProjectionSource (validationResult None), Is.EqualTo(Subscriber.RepositoryValidation))

            Assert.That(
                Subscriber.classifyPublicProjectionSource (validationResult (Some promotionSetId)),
                Is.EqualTo(Subscriber.OwningPromotionSet promotionSetId)
            )

            Assert.That(Subscriber.classifyPublicProjectionSource standaloneWorkItem, Is.EqualTo(Subscriber.StandaloneWorkItem))
            Assert.That(Subscriber.classifyPublicProjectionSource linkedWorkItem, Is.EqualTo(Subscriber.OwningPromotionSet promotionSetId))
            Assert.That(Subscriber.classifyPublicProjectionSource pausedQueue, Is.EqualTo(Subscriber.NotPubliclyProjected))
            Assert.That(Subscriber.classifyPublicProjectionSource enqueued, Is.EqualTo(Subscriber.OwningPromotionSet promotionSetId)))

    /// Verifies that same-branch Watch stays silent for a deleted or missing Reference and keeps delivering a live one,
    /// private or public, to the Branch's registered watchers.
    [<Test>]
    member _.CurrentBranchWatchSkipsDeletedOrMissingReference() =
        let live =
            { ReferenceDto.Default with ReferenceId = Guid.NewGuid(); Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned }

        let deleted = { live with Visibility = ResourceVisibility.Public; DeletedAt = Some(Instant.FromUtc(2026, 12, 19, 10, 0)) }

        Assert.Multiple(fun () ->
            Assert.That(Subscriber.currentBranchReferenceIsLive live, Is.True)
            Assert.That(Subscriber.currentBranchReferenceIsLive deleted, Is.False)
            Assert.That(Subscriber.currentBranchReferenceIsLive ReferenceDto.Default, Is.False)
            Assert.That(Subscriber.referenceProjectionOf ReferenceDto.Default, Is.EqualTo(Option<bool>.None))
            Assert.That(Subscriber.referenceProjectionOf deleted, Is.EqualTo(Some false)))

    /// Verifies that every notification group name starts with its resource kind, so a repository and a branch that share
    /// an ID never share a group.
    [<Test>]
    member _.NotificationGroupKeysNameTheirResourceKind() =
        let sharedId = Guid.Parse("11111111-1111-1111-1111-111111111111")
        let branchId = Guid.Parse("22222222-2222-2222-2222-222222222222")

        let keys =
            [
                repositoryGroupKey sharedId
                parentBranchGroupKey sharedId
                libraryGroupKey sharedId
                currentBranchGroupKey sharedId sharedId
            ]

        Assert.Multiple(
            Action(fun () ->
                Assert.That(repositoryGroupKey sharedId, Is.EqualTo("repository:11111111111111111111111111111111"))
                Assert.That(parentBranchGroupKey sharedId, Is.EqualTo("parent-branch:11111111111111111111111111111111"))
                Assert.That(libraryGroupKey sharedId, Is.EqualTo("library:11111111111111111111111111111111"))

                Assert.That(
                    currentBranchGroupKey sharedId branchId,
                    Is.EqualTo("current-branch:11111111111111111111111111111111:22222222222222222222222222222222")
                )

                Assert.That(keys, Is.Unique))
        )

    /// Verifies the coarse wake targets only the authorized library group and preserves its content-free payload.
    [<Test>]
    member _.LibraryContentWakeTargetsRepositoryGroup() =
        task {
            let repositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let observedGroups = ResizeArray<string>()
            let observedPayloads = ResizeArray<LibraryContentAvailable>()

            let payload =
                LibraryContentAvailable.Create(
                    repositoryId,
                    "cursor-token",
                    Guid.Parse("22222222-2222-2222-2222-222222222222"),
                    NodaTime.Instant.FromUtc(2026, 8, 27, 20, 0),
                    "correlation-id"
                )

            let! delivered = notifyLibraryContentAvailableClients (libraryWakeHubContext false observedGroups observedPayloads) payload

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(delivered, Is.True)
                    Assert.That(observedGroups, Has.Count.EqualTo(1))
                    Assert.That(observedGroups[0], Is.EqualTo(libraryGroupKey repositoryId))
                    Assert.That(observedPayloads, Has.Count.EqualTo(1))
                    Assert.That(observedPayloads[0], Is.EqualTo(payload)))
            )
        }

    /// Verifies library wake subscriptions reuse the repository-scoped library read permission.
    [<Test>]
    member _.LibraryContentSubscriptionRequiresLibraryReadAuthorization() =
        task {
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let observed = ResizeArray<Operation * Resource>()
            let evaluator = evaluatorReturning (Allowed "allowed") observed

            let principal =
                System.Security.Claims.ClaimsPrincipal(
                    System.Security.Claims.ClaimsIdentity(
                        [
                            System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "caller")
                        ]
                    )
                )

            let repositoryDto =
                { Grace.Types.Repository.RepositoryDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }

            let! allowed = canRegisterLibraryContentSubscription evaluator principal repositoryId repositoryDto

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(allowed, Is.EqualTo SubscriptionPermission.Permitted)
                    Assert.That(observed, Has.Count.EqualTo(1))

                    let operation, resource = observed[0]
                    Assert.That(operation, Is.EqualTo(Operation.LibraryRead))
                    Assert.That(resource, Is.EqualTo(Resource.Repository(ownerId, organizationId, repositoryId))))
            )
        }

    /// Verifies denied library read permission blocks wake subscriptions without changing group state.
    [<Test>]
    member _.LibraryContentSubscriptionRejectsDeniedReadAuthorization() =
        task {
            let repositoryId = Guid.NewGuid()
            let observed = ResizeArray<Operation * Resource>()
            let evaluator = evaluatorReturning (Denied "denied") observed

            let repositoryDto =
                { Grace.Types.Repository.RepositoryDto.Default with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = repositoryId }

            let! allowed = canRegisterLibraryContentSubscription evaluator (System.Security.Claims.ClaimsPrincipal()) repositoryId repositoryDto

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(allowed, Is.EqualTo SubscriptionPermission.Refused)
                    Assert.That(observed, Has.Count.EqualTo(1))
                    let operation, _ = observed[0]
                    Assert.That(operation, Is.EqualTo(Operation.LibraryRead)))
            )
        }

    /// Verifies caller-supplied repository ids cannot authorize another stored repository identity.
    [<Test>]
    member _.LibraryContentSubscriptionRejectsMismatchedStoredRepositoryIdentity() =
        task {
            let repositoryId = Guid.NewGuid()
            let observed = ResizeArray<Operation * Resource>()
            let evaluator = evaluatorReturning (Allowed "allowed") observed

            let repositoryDto =
                { Grace.Types.Repository.RepositoryDto.Default with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = Guid.NewGuid() }

            let! allowed = canRegisterLibraryContentSubscription evaluator (System.Security.Claims.ClaimsPrincipal()) repositoryId repositoryDto

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(allowed, Is.EqualTo SubscriptionPermission.Refused)
                    Assert.That(observed, Is.Empty))
            )
        }

    /// Verifies live delivery failure remains a best-effort false result instead of escaping to the durable caller.
    [<Test>]
    member _.LibraryContentWakeFailureDoesNotEscape() =
        task {
            let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")

            let payload =
                LibraryContentAvailable.Create(
                    repositoryId,
                    "cursor-token",
                    Guid.Parse("44444444-4444-4444-4444-444444444444"),
                    NodaTime.Instant.FromUtc(2026, 8, 27, 20, 5),
                    "correlation-id"
                )

            let! delivered = notifyLibraryContentAvailableClients (libraryWakeHubContext true (ResizeArray()) (ResizeArray())) payload
            Assert.That(delivered, Is.False)
        }

    /// Verifies that current-branch registration replaces stale group membership for a reused connection.
    [<Test>]
    member _.CurrentBranchRegistrationReplacesPriorCurrentBranchGroup() =
        task {
            let repositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let oldBranchId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let newBranchId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let items = Dictionary<obj, obj>()
            let operations = ResizeArray<string * string>()
            let groups = recordingGroupManager operations

            do! replaceCurrentBranchGroupMembership groups "connection-1" items repositoryId oldBranchId CancellationToken.None
            do! replaceCurrentBranchGroupMembership groups "connection-1" items repositoryId newBranchId CancellationToken.None

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(operations, Has.Count.EqualTo(3))
                    Assert.That(operations[0], Is.EqualTo(("add", currentBranchGroupKey repositoryId oldBranchId)))
                    Assert.That(operations[1], Is.EqualTo(("remove", currentBranchGroupKey repositoryId oldBranchId)))
                    Assert.That(operations[2], Is.EqualTo(("add", currentBranchGroupKey repositoryId newBranchId))))
            )
        }

    /// Verifies that repeating current-branch registration for the same branch does not churn group membership.
    [<Test>]
    member _.CurrentBranchRegistrationDoesNotRemoveWhenBranchIsUnchanged() =
        task {
            let repositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let branchId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let items = Dictionary<obj, obj>()
            let operations = ResizeArray<string * string>()
            let groups = recordingGroupManager operations

            do! replaceCurrentBranchGroupMembership groups "connection-1" items repositoryId branchId CancellationToken.None
            do! replaceCurrentBranchGroupMembership groups "connection-1" items repositoryId branchId CancellationToken.None

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(operations, Has.Count.EqualTo(2))
                    Assert.That(operations[0], Is.EqualTo(("add", currentBranchGroupKey repositoryId branchId)))
                    Assert.That(operations[1], Is.EqualTo(("add", currentBranchGroupKey repositoryId branchId))))
            )
        }

    /// Verifies that disconnect cleanup removes only server-side current-branch bookkeeping for the connection.
    [<Test>]
    member _.CurrentBranchDisconnectClearsPerConnectionState() =
        task {
            let repositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let branchId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let items = Dictionary<obj, obj>()
            let operations = ResizeArray<string * string>()
            let groups = recordingGroupManager operations

            do! replaceCurrentBranchGroupMembership groups "connection-1" items repositoryId branchId CancellationToken.None

            let cleared = clearCurrentBranchGroupMembershipState items
            let clearedAgain = clearCurrentBranchGroupMembershipState items

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(cleared, Is.True)
                    Assert.That(clearedAgain, Is.False)
                    Assert.That(items, Is.Empty)
                    Assert.That(operations, Has.Count.EqualTo(1))
                    Assert.That(operations[0], Is.EqualTo(("add", currentBranchGroupKey repositoryId branchId))))
            )
        }

    /// Verifies that current-branch SignalR subscriptions require branch read authorization.
    [<Test>]
    member _.CurrentBranchSubscriptionRequiresBranchReadAuthorization() =
        task {
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let branchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let observed = ResizeArray<Operation * Resource>()
            let evaluator = evaluatorReturning (Allowed "allowed") observed

            let principal = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, "watch-user") |], "test"))

            let branchDto = subscriptionBranch ownerId organizationId repositoryId branchId

            let! allowed = canRegisterCurrentBranchSubscription evaluator principal repositoryId branchId branchDto

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(allowed, Is.EqualTo SubscriptionPermission.Permitted)
                    Assert.That(observed, Has.Count.EqualTo(1))

                    let operation, resource = observed[0]
                    Assert.That(operation, Is.EqualTo(Operation.BranchRead))
                    Assert.That(resource, Is.EqualTo(Resource.Branch(ownerId, organizationId, repositoryId, branchId))))
            )
        }

    /// Verifies that denied branch read permission blocks current-branch SignalR subscriptions.
    [<Test>]
    member _.CurrentBranchSubscriptionRejectsDeniedBranchRead() =
        task {
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let observed = ResizeArray<Operation * Resource>()
            let evaluator = evaluatorReturning (Denied "denied") observed

            let principal = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, "watch-user") |], "test"))

            let branchDto = subscriptionBranch (Guid.NewGuid()) (Guid.NewGuid()) repositoryId branchId

            let! allowed = canRegisterCurrentBranchSubscription evaluator principal repositoryId branchId branchDto

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(allowed, Is.EqualTo SubscriptionPermission.Refused)
                    Assert.That(observed, Has.Count.EqualTo(1)))
            )
        }

    /// Verifies that caller-supplied ids cannot authorize a different stored branch identity.
    [<Test>]
    member _.CurrentBranchSubscriptionRejectsMismatchedStoredBranchIdentity() =
        task {
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let observed = ResizeArray<Operation * Resource>()
            let evaluator = evaluatorReturning (Allowed "allowed") observed

            let principal = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, "watch-user") |], "test"))

            let branchDto = subscriptionBranch (Guid.NewGuid()) (Guid.NewGuid()) repositoryId (Guid.NewGuid())

            let! allowed = canRegisterCurrentBranchSubscription evaluator principal repositoryId branchId branchDto

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(allowed, Is.EqualTo SubscriptionPermission.Refused)
                    Assert.That(observed, Has.Count.EqualTo(0)))
            )
        }

    /// Verifies that each Branch audience that may observe a Branch keeps its current-branch Watch registration: anyone
    /// for a public or Repository-owned Branch without a read, and for a contributor-owned private Branch its creator,
    /// a RepositoryAdmin and a Branch-scope role holder, each found by the established Branch-audience order.
    [<Test>]
    member _.CurrentBranchSubscriptionKeepsEachBranchAudience() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()

            let principal = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, "watch-user") |], "test"))

            let callerPrincipal = PrincipalMapper.getPrincipals principal |> List.head

            let branch visibility ownership (creator: string) =
                { subscriptionBranch ownerId organizationId repositoryId branchId with Visibility = visibility; Ownership = ownership; UserId = creator }

            let decideAsync isAdmin (holdsRole: bool) branchDto =
                task {
                    let observed = ResizeArray<Operation * Resource>()

                    let evaluator =
                        { new IGracePermissionEvaluator with
                            member _.CheckAsync(_, _, operation, resource) =
                                observed.Add(operation, resource)
                                Task.FromResult(Decided(if isAdmin then Allowed "admin" else Denied "not admin"))

                            member _.CheckForRouteAsync(_, _, _, _) = failwith "Subscriptions don't use route checks."
                            member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Subscriptions don't use route checks."
                            member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."
                        }

                    let roleReads = ref 0

                    let roleReader =
                        { new IBranchScopeRoleReader with
                            member _.ReadCandidatesAsync(_, _, _) =
                                Interlocked.Increment(&roleReads.contents) |> ignore

                                Task.FromResult(if holdsRole then Set.singleton branchId else Set.empty)

                            member _.ReadAssignmentsAsync(scope, _) =
                                Interlocked.Increment(&roleReads.contents) |> ignore

                                Task.FromResult(
                                    if holdsRole then
                                        [
                                            {
                                                Principal = callerPrincipal
                                                Scope = scope
                                                RoleId = "BranchReader"
                                                Source = "test"
                                                SourceDetail = Option.None
                                                CreatedAt = Instant.MinValue
                                            }
                                        ]
                                    else
                                        []
                                )
                        }

                    let services =
                        servicesOf
                            [
                                typeof<IGracePermissionEvaluator>, box evaluator
                                typeof<IBranchScopeRoleReader>, box roleReader
                            ]

                    let! permission = canObserveCurrentBranchForSubscription services principal "watch-registration-test" branchDto
                    return permission, observed.Count, roleReads.Value
                }

            let! publicBranch = decideAsync false false (branch ResourceVisibility.Public ResourceOwnership.ContributorOwned "someone-else")
            let! repositoryOwned = decideAsync false false (branch ResourceVisibility.Private ResourceOwnership.RepositoryOwned "someone-else")
            let! creator = decideAsync false false (branch ResourceVisibility.Private ResourceOwnership.ContributorOwned "watch-user")
            let! admin = decideAsync true false (branch ResourceVisibility.Private ResourceOwnership.ContributorOwned "someone-else")
            let! roleHolder = decideAsync false true (branch ResourceVisibility.Private ResourceOwnership.ContributorOwned "someone-else")

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(publicBranch, Is.EqualTo((SubscriptionPermission.Permitted, 0, 0)))
                    Assert.That(repositoryOwned, Is.EqualTo((SubscriptionPermission.Permitted, 0, 0)))
                    Assert.That(creator, Is.EqualTo((SubscriptionPermission.Permitted, 0, 0)))
                    Assert.That(admin, Is.EqualTo((SubscriptionPermission.Permitted, 1, 0)))
                    Assert.That(roleHolder, Is.EqualTo((SubscriptionPermission.Permitted, 1, 2))))
            )
        }

    /// Verifies that a Branch-audience read that cannot run is reported as unavailable, not as a refusal, so the hub
    /// answers with its retryable message.
    [<Test>]
    member _.CurrentBranchSubscriptionAudienceReadThatCannotRunIsUnavailable() =
        task {
            let principal = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, "watch-user") |], "test"))

            let evaluator =
                { new IGracePermissionEvaluator with
                    member _.CheckAsync(_, _, _, _) = Task.FromResult(CouldNotEvaluate(InvalidOperationException "evaluator unavailable"))
                    member _.CheckForRouteAsync(_, _, _, _) = failwith "Subscriptions don't use route checks."
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Subscriptions don't use route checks."
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."
                }

            let services = servicesOf [ typeof<IGracePermissionEvaluator>, box evaluator ]

            let branchDto =
                { subscriptionBranch (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) with
                    Visibility = ResourceVisibility.Private
                    Ownership = ResourceOwnership.ContributorOwned
                    UserId = "someone-else"
                }

            let! permission = canObserveCurrentBranchForSubscription services principal "watch-registration-test" branchDto

            Assert.That(
                (match permission with
                 | SubscriptionPermission.PermissionUnavailable _ -> true
                 | _ -> false),
                Is.True
            )
        }

    /// Verifies that current-branch Reference notifications are restricted to materializable branch history events.
    [<Test>]
    member _.CurrentBranchReferenceEligibilityExcludesPromotionTagExternalAndRebase() =
        let eligible = [| ReferenceType.Commit; ReferenceType.Checkpoint; ReferenceType.Save |]

        let ineligible =
            [|
                ReferenceType.Promotion
                ReferenceType.Tag
                ReferenceType.External
                ReferenceType.Rebase
            |]

        Assert.Multiple(
            Action(fun () ->
                for referenceType in eligible do
                    Assert.That(Subscriber.shouldNotifyCurrentBranchReference referenceType, Is.True, $"Expected {referenceType} current-branch emission.")

                for referenceType in ineligible do
                    Assert.That(
                        Subscriber.shouldNotifyCurrentBranchReference referenceType,
                        Is.False,
                        $"Did not expect {referenceType} current-branch emission."
                    ))
        )

    /// Verifies that the current-branch payload preserves the lookup identity clients need after server recomputation.
    [<Test>]
    member _.CurrentBranchReferencePayloadCarriesBranchAndReferenceLookupIdentity() =
        let referenceId = Guid.Parse("11111111-1111-1111-1111-111111111111")
        let ownerId = Guid.Parse("22222222-2222-2222-2222-222222222222")
        let organizationId = Guid.Parse("33333333-3333-3333-3333-333333333333")
        let repositoryId = Guid.Parse("44444444-4444-4444-4444-444444444444")
        let branchId = Guid.Parse("55555555-5555-5555-5555-555555555555")
        let directoryId = Guid.Parse("66666666-6666-6666-6666-666666666666")

        let payload =
            Subscriber.createCurrentBranchReferenceNotification
                referenceId
                ownerId
                organizationId
                repositoryId
                branchId
                (BranchName "feature/watch")
                directoryId
                (Sha256Hash "sha")
                (Blake3Hash "blake3")
                ReferenceType.Checkpoint
                (ReferenceText "checkpoint")
                "corr-current"

        Assert.Multiple(
            Action(fun () ->
                Assert.That(payload.ReferenceId, Is.EqualTo(referenceId))
                Assert.That(payload.OwnerId, Is.EqualTo(ownerId))
                Assert.That(payload.OrganizationId, Is.EqualTo(organizationId))
                Assert.That(payload.RepositoryId, Is.EqualTo(repositoryId))
                Assert.That(payload.BranchId, Is.EqualTo(branchId))
                Assert.That(payload.BranchName, Is.EqualTo(BranchName "feature/watch"))
                Assert.That(payload.DirectoryId, Is.EqualTo(directoryId))
                Assert.That(payload.ReferenceType, Is.EqualTo(ReferenceType.Checkpoint))
                Assert.That(payload.ReferenceText, Is.EqualTo(ReferenceText "checkpoint"))
                Assert.That(payload.CorrelationId, Is.EqualTo("corr-current")))
        )

    /// Only the five registration methods are part of the client-to-server SignalR contract.
    [<Test>]
    member _.NotificationHubExposesOnlyRegistrationMethods() =
        let methods =
            typeof<NotificationHub>.GetMethods(Reflection.BindingFlags.Instance ||| Reflection.BindingFlags.Public)
            |> Array.filter (fun methodInfo ->
                let declaringType = methodInfo.GetBaseDefinition().DeclaringType

                not methodInfo.IsSpecialName
                && not (declaringType.IsAssignableFrom(typeof<Hub<IGraceClientConnection>>)))
            |> Array.map (fun methodInfo ->
                match Attribute.GetCustomAttribute(methodInfo, typeof<HubMethodNameAttribute>) with
                | :? HubMethodNameAttribute as alias -> alias.Name
                | _ -> methodInfo.Name)

        Assert.That(
            methods,
            Is.EquivalentTo(
                [
                    "RegisterRepository"
                    "RegisterLibraryContent"
                    "RegisterParentBranch"
                    "RegisterCurrentBranch"
                    "RegisterCurrentBranchSource"
                ]
            )
        )

    /// Only current subscribers who can still read C receive its identity. No parent identity is sent.
    [<Test>]
    member _.ParentBranchUpdatedNotifiesOnlyCurrentReadersOfTheChild() =
        task {
            let repositoryId, branchC, parentB = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let reader, revoked, moved = string (Guid.NewGuid()), string (Guid.NewGuid()), string (Guid.NewGuid())
            let evaluator = countingEvaluator (repositoryReaders [ "reader" ]) (ConcurrentQueue())
            let services = servicesOf [ typeof<IGracePermissionEvaluator>, box evaluator ]
            let branch, _ = deliverySource repositoryId branchC (Guid.NewGuid()) ResourceVisibility.Public ResourceOwnership.RepositoryOwned "reader"

            let change: Grace.Types.Branch.BranchEvent =
                { Event = Grace.Types.Branch.BranchEventType.ParentBranchUpdated parentB; Metadata = metadata "parent-change" repositoryId }

            change.Metadata.Properties[nameof BranchId] <- string branchC
            let sends = ResizeArray<string * string * string array>()
            let payloads = ResizeArray<RepositoryId * BranchId>()
            let hub = recordingHubContext sends payloads (fun _ -> Task.CompletedTask)
            let reads = ResizeArray<BranchId * RepositoryId>()

            /// One connection changes Branches while the subscriber awaits the Branch read.
            let load branchId repoId _ =
                reads.Add(branchId, repoId)
                registerCurrentBranchRecipient moved (watchPrincipal "reader") repositoryId parentB
                Task.FromResult { branch with ParentBranchId = parentB }

            try
                do! Subscriber.notifyParentBranchUpdated hub services load change
                Assert.That(reads, Is.Empty)
                registerCurrentBranchRecipient reader (watchPrincipal "reader") repositoryId branchC
                registerCurrentBranchRecipient revoked (watchPrincipal "revoked") repositoryId branchC
                registerCurrentBranchRecipient moved (watchPrincipal "reader") repositoryId branchC
                do! Subscriber.notifyParentBranchUpdated hub services load change
                Assert.That(payloads.ToArray(), Is.EqualTo([| repositoryId, branchC |]))

                Assert.That(sends.ToArray(), Is.EqualTo([| "Clients", String.Empty, [| reader |] |]))

                Assert.That(reads.ToArray(), Is.EqualTo([| branchC, repositoryId |]))
            finally
                for connection in [ reader; revoked; moved ] do
                    unregisterCurrentBranchRecipient connection
        }

    /// Verifies that each registered Watch connection is decided at delivery from its own identity against one read of
    /// each of the Branch's five scopes: the two readers are reached, the identity without a grant is withheld, and the
    /// hub is asked to reach exactly the permitted connections, never the whole group.
    [<Test>]
    member _.CurrentBranchDeliveryDecidesEachRegisteredConnectionAtDelivery() =
        task {
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let first = $"watch-a-{Guid.NewGuid():N}"
            let second = $"watch-b-{Guid.NewGuid():N}"
            let outsider = $"watch-c-{Guid.NewGuid():N}"
            registerCurrentBranchRecipient first (watchPrincipal "user-a") repositoryId branchId
            registerCurrentBranchRecipient second (watchPrincipal "user-b") repositoryId branchId
            registerCurrentBranchRecipient outsider (watchPrincipal "user-c") repositoryId branchId

            let reads = ConcurrentQueue<Scope>()
            let evaluator = countingEvaluator (repositoryReaders [ "user-a"; "user-b" ]) reads
            let services = servicesOf [ typeof<IGracePermissionEvaluator>, box evaluator ]

            let branchDto, referenceDto =
                deliverySource repositoryId branchId (Guid.NewGuid()) ResourceVisibility.Public ResourceOwnership.RepositoryOwned "user-a"

            let! result, reached, groupSends = deliverSaveAsync services branchDto referenceDto

            for connectionId in [ first; second; outsider ] do
                unregisterCurrentBranchRecipient connectionId

            let branchScopes =
                Grace.Shared.Authorization.scopesForResource (Resource.Branch(branchDto.OwnerId, branchDto.OrganizationId, repositoryId, branchId))
                |> List.sort

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(reached, Is.EqualTo(Array.sort [| first; second |]))
                    Assert.That(groupSends, Is.EqualTo(0))
                    Assert.That(result.Registered, Is.EqualTo(3))
                    Assert.That(result.Delivered, Is.EqualTo(2))
                    Assert.That(result.Withheld, Is.EqualTo(1))
                    Assert.That(result.Unavailable, Is.EqualTo(0))
                    Assert.That(reads |> Seq.sort |> Seq.toList, Is.EqualTo(branchScopes), "Each Branch scope is read once for the delivery."))
            )
        }

    /// Verifies that a private Branch's Watch reaches its creator, a RepositoryAdmin and a Branch-scope role holder but
    /// not a reader outside its audience, with the Branch's own assignments read directly and no Cosmos DB query for
    /// the caller's Branches. A grant changed between two deliveries shows in the second, because each delivery reads
    /// the assignments again.
    [<Test>]
    member _.CurrentBranchDeliveryReachesPrivateAudienceAndDecidesAgainEachTime() =
        task {
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let creator = $"creator-{Guid.NewGuid():N}"
            let admin = $"admin-{Guid.NewGuid():N}"
            let roleHolder = $"role-{Guid.NewGuid():N}"
            let outsider = $"outsider-{Guid.NewGuid():N}"
            registerCurrentBranchRecipient creator (watchPrincipal "creator-user") repositoryId branchId
            registerCurrentBranchRecipient admin (watchPrincipal "admin-user") repositoryId branchId
            registerCurrentBranchRecipient roleHolder (watchPrincipal "role-user") repositoryId branchId
            registerCurrentBranchRecipient outsider (watchPrincipal "outsider-user") repositoryId branchId

            // The Branch-scope role holder at the moment of each read; the test moves the grant between deliveries.
            let branchRoleUser = ref "role-user"

            let grants (scope: Scope) =
                match scope with
                | Scope.Repository _ ->
                    assignmentFor "admin-user" "RepositoryAdmin" scope
                    :: repositoryReaders [ "creator-user"; "outsider-user" ] scope
                | Scope.Branch(_, _, _, scopeBranchId) when scopeBranchId = branchId -> [ assignmentFor branchRoleUser.Value "BranchReader" scope ]
                | _ -> []

            let reads = ConcurrentQueue<Scope>()
            let evaluator = countingEvaluator grants reads
            let cosmosQueries = ref 0
            let branchScopeReads = ref 0

            // Stands in for the Cosmos DB query and the Branch actor read used by the Branch routes. It answers from the
            // same grants, so a query is never wrong here: the delivery must simply not run one.
            let roleReader =
                { new IBranchScopeRoleReader with
                    member _.ReadCandidatesAsync(_, principals, _) =
                        Interlocked.Increment(&cosmosQueries.contents) |> ignore

                        let holder = PrincipalMapper.getPrincipals (watchPrincipal branchRoleUser.Value) |> List.head

                        Task.FromResult(if List.contains holder principals then Set.singleton branchId else Set.empty)

                    member _.ReadAssignmentsAsync(scope, _) =
                        Interlocked.Increment(&branchScopeReads.contents) |> ignore

                        Task.FromResult(grants scope)
                }

            let services =
                servicesOf
                    [
                        typeof<IGracePermissionEvaluator>, box evaluator
                        typeof<IBranchScopeRoleReader>, box roleReader
                    ]

            let branchDto, referenceDto =
                deliverySource repositoryId branchId (Guid.NewGuid()) ResourceVisibility.Private ResourceOwnership.ContributorOwned "creator-user"

            let! first, firstReached, _ = deliverSaveAsync services branchDto referenceDto
            let readsAfterFirst = reads.Count + branchScopeReads.Value
            let queriesAfterFirst = cosmosQueries.Value

            // Revoke the role holder's Branch grant and give one to the outsider before the next delivery.
            branchRoleUser.Value <- "outsider-user"
            let! second, secondReached, _ = deliverSaveAsync services branchDto referenceDto

            let readsForSecond = reads.Count + branchScopeReads.Value - readsAfterFirst

            for connectionId in [ creator; admin; roleHolder; outsider ] do
                unregisterCurrentBranchRecipient connectionId

            TestContext.Out.WriteLine(
                $"Private-Branch delivery to 4 recipients: {readsAfterFirst} assignment reads and {queriesAfterFirst} Cosmos DB queries; next delivery {readsForSecond} assignment reads and {cosmosQueries.Value - queriesAfterFirst} Cosmos DB queries."
            )

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(firstReached, Is.EqualTo(Array.sort [| creator; admin; roleHolder |]))

                    Assert.That(first.Withheld, Is.EqualTo(1), "The reader outside the private Branch's audience is withheld.")

                    Assert.That(secondReached, Is.EqualTo(Array.sort [| creator; admin; outsider |]), "The next delivery reflects the moved Branch grant.")

                    Assert.That(second.Withheld, Is.EqualTo(1))
                    Assert.That(cosmosQueries.Value, Is.EqualTo(0), "Delivery runs no Cosmos DB query for the caller's Branches.")
                    Assert.That(readsAfterFirst, Is.EqualTo(5), "One read of each Branch scope serves every recipient.")
                    Assert.That(readsForSecond, Is.EqualTo(5), "The next delivery reads the assignments again."))
            )
        }

    /// Verifies that a delivery whose assignment read fails sends to no one and reports each candidate unavailable, and
    /// that the next delivery, with the read working again, reaches them.
    [<Test>]
    member _.CurrentBranchDeliveryWithholdsEveryoneWhenAssignmentReadFails() =
        task {
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let first = $"fail-a-{Guid.NewGuid():N}"
            let second = $"fail-b-{Guid.NewGuid():N}"
            registerCurrentBranchRecipient first (watchPrincipal "user-a") repositoryId branchId
            registerCurrentBranchRecipient second (watchPrincipal "user-b") repositoryId branchId

            let failing = ref true

            let evaluator =
                GracePermissionEvaluator(
                    (fun (scope, _) ->
                        match scope with
                        | Scope.Organization _ when failing.Value -> Task.FromException<RoleAssignment list>(TimeoutException "assignment read timed out")
                        | _ -> Task.FromResult(repositoryReaders [ "user-a"; "user-b" ] scope)),
                    (fun _ -> Task.FromResult [])
                )

            let services = servicesOf [ typeof<IGracePermissionEvaluator>, box evaluator ]

            let branchDto, referenceDto =
                deliverySource repositoryId branchId (Guid.NewGuid()) ResourceVisibility.Public ResourceOwnership.RepositoryOwned "user-a"

            let! failed, failedReached, _ = deliverSaveAsync services branchDto referenceDto
            failing.Value <- false
            let! recovered, recoveredReached, _ = deliverSaveAsync services branchDto referenceDto

            unregisterCurrentBranchRecipient first
            unregisterCurrentBranchRecipient second

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(failedReached, Is.Empty)
                    Assert.That(failed.Delivered, Is.EqualTo(0))
                    Assert.That(failed.Unavailable, Is.EqualTo(2))
                    Assert.That(failed.Withheld, Is.EqualTo(0))
                    Assert.That(recoveredReached, Is.EqualTo(Array.sort [| first; second |]))
                    Assert.That(recovered.Delivered, Is.EqualTo(2)))
            )
        }

    /// Proves a live publication excludes only the exact connected Watch subscription bound before publication, and that
    /// the binding is consumed, so a repeated delivery reaches the source connection again.
    [<Test>]
    member _.CurrentBranchDeliveryExcludesOnlyExactPublishingWatchConnectionOnce() =
        task {
            let sourceProcessId = Guid.NewGuid()
            let peerProcessId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let referenceId = Guid.NewGuid()
            let sourceConnectionId = $"source-{Guid.NewGuid():N}"
            let peerConnectionId = $"peer-same-machine-{Guid.NewGuid():N}"

            registerCurrentBranchRecipient sourceConnectionId (watchPrincipal "watch-user") repositoryId branchId
            registerCurrentBranchRecipient peerConnectionId (watchPrincipal "watch-user") repositoryId branchId
            registerWatchSourceSubscription sourceConnectionId sourceProcessId repositoryId branchId
            registerWatchSourceSubscription peerConnectionId peerProcessId repositoryId branchId

            prepareWatchPublicationSource sourceProcessId repositoryId branchId referenceId
            |> ignore

            let services =
                servicesOf
                    [
                        typeof<IGracePermissionEvaluator>, box (countingEvaluator (repositoryReaders [ "watch-user" ]) (ConcurrentQueue()))
                    ]

            let branchDto, referenceDto =
                deliverySource repositoryId branchId referenceId ResourceVisibility.Public ResourceOwnership.RepositoryOwned "watch-user"

            let! first, firstReached, _ = deliverSaveAsync services branchDto referenceDto
            let! second, secondReached, _ = deliverSaveAsync services branchDto referenceDto

            for connectionId in [ sourceConnectionId; peerConnectionId ] do
                unregisterCurrentBranchRecipient connectionId
                unregisterWatchSourceSubscription connectionId

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(firstReached, Is.EqualTo([| peerConnectionId |]))
                    Assert.That(first.SourceExcluded, Is.True)

                    Assert.That(secondReached, Is.EqualTo(Array.sort [| sourceConnectionId; peerConnectionId |]))

                    Assert.That(second.SourceExcluded, Is.False))
            )
        }

    /// A failed send, later handler failure or failed settlement must not let a retry echo the Save to its publisher.
    [<TestCase("send")>]
    [<TestCase("handler")>]
    [<TestCase("complete")>]
    member _.WatchPublisherStaysExcludedUntilSaveMessageCompletes(failure: string) =
        task {
            let repositoryId, branchId, referenceId, processId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let publisher, peer, other = $"publisher-{processId}", $"peer-{processId}", $"other-{processId}"
            let readers = ref [ "watch"; "other" ]
            let evaluator = countingEvaluator (fun scope -> repositoryReaders readers.Value scope) (ConcurrentQueue())
            let services = servicesOf [ typeof<IGracePermissionEvaluator>, box evaluator ]
            let branch, reference = deliverySource repositoryId branchId referenceId ResourceVisibility.Public ResourceOwnership.RepositoryOwned "watch"

            let payload =
                { CurrentBranchReferenceNotification.Default with
                    RepositoryId = repositoryId
                    BranchId = branchId
                    ReferenceId = referenceId
                    ReferenceType = ReferenceType.Save
                }

            let event =
                GraceEvent.ReferenceEvent
                    {
                        Event =
                            ReferenceEventType.Created(
                                referenceId,
                                branch.OwnerId,
                                branch.OrganizationId,
                                repositoryId,
                                branchId,
                                Guid.NewGuid(),
                                Sha256Hash "",
                                Blake3Hash "",
                                ReferenceType.Save,
                                "save",
                                [],
                                System.Text.Json.Serialization.Skippable.Skip
                            )
                        Metadata = metadata "retry" repositoryId
                    }

            let recipients = ResizeArray<string * string * string array>()
            let payloads = ResizeArray<CurrentBranchReferenceNotification>()

            let hub =
                recordingHubContext recipients (ResizeArray()) (fun notification ->
                    payloads.Add notification

                    if failure = "send" && payloads.Count = 1 then
                        Task.FromException(TimeoutException "notification")
                    else
                        Task.CompletedTask)

            let settlements = ResizeArray<string>()

            /// Run the subscriber's settlement logic with in-memory client and broker callbacks.
            let attempt count =
                let publication = WatchPublicationAttempt()

                let dependencies: Subscriber.GraceEventSettlementDependencies =
                    {
                        Parse = fun _ -> Ok event
                        Handle =
                            fun _ _ ->
                                task {
                                    let! _ = deliverCurrentBranchReference publication hub services "retry" branch reference payload

                                    if count = 1 && failure = "handler" then
                                        raise (TimeoutException "after notification")
                                }
                        Complete =
                            publication.CompleteAfter(fun _ ->
                                settlements.Add "complete"

                                if count = 1 && failure = "complete" then
                                    Task.FromException(TimeoutException "completion")
                                else
                                    Task.CompletedTask)
                        Abandon =
                            fun _ ->
                                settlements.Add "abandon"
                                Task.CompletedTask
                        DeadLetter = fun _ _ _ -> failwith "Unexpected dead letter."
                    }

                Subscriber.processGraceEventWith
                    dependencies
                    { MessageId = "save"; CorrelationId = "retry"; DeliveryCount = count }
                    (BinaryData.FromString("{}"))
                    CancellationToken.None

            try
                for connection, user in [ publisher, "watch"; peer, "watch"; other, "other" ] do
                    registerCurrentBranchRecipient connection (watchPrincipal user) repositoryId branchId

                registerWatchSourceSubscription publisher processId repositoryId branchId

                prepareWatchPublicationSource processId repositoryId branchId referenceId
                |> ignore

                try
                    do! attempt 1
                    Assert.That(failure, Is.Not.EqualTo("complete"))
                with :? Subscriber.GraceEventSettlementFailureException as ex ->
                    Assert.That(failure, Is.EqualTo("complete"))
                    Assert.That(ex.Operation, Is.EqualTo("complete"))

                readers.Value <- [ "watch" ]
                do! attempt 2
                do! attempt 3

                Assert.That(
                    settlements.ToArray(),
                    Is.EqualTo(
                        [|
                            (if failure = "complete" then "complete" else "abandon")
                            "complete"
                            "complete"
                        |]
                    )
                )

                Assert.That(payloads.ToArray(), Is.EqualTo(Array.create 3 payload))
                Assert.That(recipients.Count, Is.EqualTo(3))

                /// Verify each attempt used individual connections and return their ids.
                let connections index =
                    let selector, _, ids = recipients[index]
                    Assert.That(selector, Is.EqualTo("Clients"))
                    ids

                Assert.That(connections 0, Is.EquivalentTo([| peer; other |]))
                Assert.That(connections 1, Is.EqualTo([| peer |]), "Retry must exclude the publisher and recheck the peer that lost access.")
                Assert.That(connections 2, Is.EquivalentTo([| peer; publisher |]), "Completion consumes the binding once.")
            finally
                removeWatchPublicationSource { RepositoryId = repositoryId; BranchId = branchId; ReferenceId = referenceId }
                unregisterWatchSourceSubscription publisher

                for connection in [ publisher; peer; other ] do
                    unregisterCurrentBranchRecipient connection
        }

    /// Completing an older attempt cannot consume a Save prepared again with identical ids or renew its original lifetime.
    [<Test>]
    [<NonParallelizable>]
    member _.WatchPublicationCompletionLeavesReplacementAndOriginalExpiryIntact() =
        let now = DateTimeOffset.UtcNow
        let repositoryId, branchId, referenceId, processId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let connection = $"publisher-{processId}"

        /// Reuse the original timestamp so even the expiry matches the older binding.
        let prepare () =
            prepareWatchPublicationSourceAt now processId repositoryId branchId referenceId
            |> ignore

        /// Check the source at a simulated offset from publication.
        let read (attempt: WatchPublicationAttempt) seconds = attempt.SourceConnectionAt (now.AddSeconds seconds) repositoryId branchId referenceId

        try
            registerWatchSourceSubscription connection processId repositoryId branchId
            prepare ()
            let old = WatchPublicationAttempt()
            Assert.That(read old 0, Is.EqualTo(Some connection))
            prepare ()
            old.Complete()
            Assert.That(read (WatchPublicationAttempt()) 119, Is.EqualTo(Some connection))
            Assert.That(read (WatchPublicationAttempt()) 120, Is.EqualTo(None))
        finally
            unregisterWatchSourceSubscription connection
            removeWatchPublicationSource { RepositoryId = repositoryId; BranchId = branchId; ReferenceId = referenceId }

    /// Proves absent, unknown, cross-branch and cross-repository source bindings exclude no connection.
    [<Test>]
    member _.CurrentBranchDeliveryExcludesNothingWhenSourceBindingIsNotExactAndLive() =
        task {
            let sourceProcessId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let publishedRepositoryId = Guid.NewGuid()
            let subscribedBranchId = Guid.NewGuid()
            let publishedBranchId = Guid.NewGuid()
            let connectionId = $"source-{Guid.NewGuid():N}"
            registerWatchSourceSubscription connectionId sourceProcessId repositoryId subscribedBranchId

            let services =
                servicesOf
                    [
                        typeof<IGracePermissionEvaluator>, box (countingEvaluator (repositoryReaders [ "watch-user" ]) (ConcurrentQueue()))
                    ]

            let cases =
                [|
                    "absent", Guid.Empty, repositoryId, subscribedBranchId
                    "unknown-process", Guid.NewGuid(), repositoryId, subscribedBranchId
                    "cross-branch", sourceProcessId, repositoryId, publishedBranchId
                    "cross-repository", sourceProcessId, publishedRepositoryId, subscribedBranchId
                |]

            for caseName, processId, caseRepositoryId, caseBranchId in cases do
                let referenceId = Guid.NewGuid()
                registerCurrentBranchRecipient connectionId (watchPrincipal "watch-user") caseRepositoryId caseBranchId

                prepareWatchPublicationSource processId caseRepositoryId caseBranchId referenceId
                |> ignore

                let branchDto, referenceDto =
                    deliverySource caseRepositoryId caseBranchId referenceId ResourceVisibility.Public ResourceOwnership.RepositoryOwned "watch-user"

                let! result, reached, _ = deliverSaveAsync services branchDto referenceDto
                Assert.That(reached, Is.EqualTo([| connectionId |]), caseName)
                Assert.That(result.SourceExcluded, Is.False, caseName)

            unregisterCurrentBranchRecipient connectionId
            unregisterWatchSourceSubscription connectionId
        }

    /// Proves a Branch switch moves the connection's delivery to the new Branch, disconnect removes it, and a reconnect
    /// under a new connection id receives the next delivery.
    [<Test>]
    member _.CurrentBranchDeliveryFollowsBranchSwitchDisconnectAndReconnect() =
        task {
            let repositoryId = Guid.NewGuid()
            let previousBranchId = Guid.NewGuid()
            let currentBranchId = Guid.NewGuid()
            let original = $"original-{Guid.NewGuid():N}"
            let replacement = $"replacement-{Guid.NewGuid():N}"

            let services =
                servicesOf
                    [
                        typeof<IGracePermissionEvaluator>, box (countingEvaluator (repositoryReaders [ "watch-user" ]) (ConcurrentQueue()))
                    ]

            let deliverToAsync branchId =
                let branchDto, referenceDto =
                    deliverySource repositoryId branchId (Guid.NewGuid()) ResourceVisibility.Public ResourceOwnership.RepositoryOwned "watch-user"

                task {
                    let! _, reached, _ = deliverSaveAsync services branchDto referenceDto
                    return reached
                }

            registerCurrentBranchRecipient original (watchPrincipal "watch-user") repositoryId previousBranchId
            registerCurrentBranchRecipient original (watchPrincipal "watch-user") repositoryId currentBranchId
            let! previousAfterSwitch = deliverToAsync previousBranchId
            let! currentAfterSwitch = deliverToAsync currentBranchId

            unregisterCurrentBranchRecipient original
            let! afterDisconnect = deliverToAsync currentBranchId

            registerCurrentBranchRecipient replacement (watchPrincipal "watch-user") repositoryId currentBranchId
            let! afterReconnect = deliverToAsync currentBranchId
            unregisterCurrentBranchRecipient replacement

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(previousAfterSwitch, Is.Empty)
                    Assert.That(currentAfterSwitch, Is.EqualTo([| original |]))
                    Assert.That(afterDisconnect, Is.Empty)
                    Assert.That(afterReconnect, Is.EqualTo([| replacement |]))
                    Assert.That(currentBranchRecipients repositoryId currentBranchId, Is.Empty))
            )
        }

    /// Holds the delivery's first assignment read for the previous Branch until the test releases it, so a delivery can
    /// be paused while deciding its recipients as one Watch connection changes registration.
    member private _.HeldDeliveryAsync(change: string -> RepositoryId -> BranchId -> BranchId -> unit) =
        task {
            let repositoryId = Guid.NewGuid()
            let previousBranchId = Guid.NewGuid()
            let nextBranchId = Guid.NewGuid()
            let changing = $"changing-{Guid.NewGuid():N}"
            let staying = $"staying-{Guid.NewGuid():N}"

            let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let held = ref 0

            let evaluator =
                GracePermissionEvaluator(
                    (fun (scope, _) ->
                        task {
                            let isHeldRead =
                                scope = Scope.Branch(Guid.Empty, Guid.Empty, repositoryId, previousBranchId)
                                && Interlocked.Exchange(&held.contents, 1) = 0

                            if isHeldRead then
                                entered.SetResult()
                                do! release.Task

                            return repositoryReaders [ "changing-user"; "staying-user" ] scope
                        }),
                    (fun _ -> Task.FromResult [])
                )

            let services = servicesOf [ typeof<IGracePermissionEvaluator>, box evaluator ]

            let source branchId =
                let branchDto, referenceDto =
                    deliverySource repositoryId branchId (Guid.NewGuid()) ResourceVisibility.Public ResourceOwnership.RepositoryOwned "changing-user"

                { branchDto with OwnerId = Guid.Empty; OrganizationId = Guid.Empty }, referenceDto

            registerCurrentBranchRecipient changing (watchPrincipal "changing-user") repositoryId previousBranchId
            registerCurrentBranchRecipient staying (watchPrincipal "staying-user") repositoryId previousBranchId

            let previousBranchDto, previousReferenceDto = source previousBranchId
            let heldDelivery = deliverSaveAsync services previousBranchDto previousReferenceDto
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 10.)
            change changing repositoryId previousBranchId nextBranchId
            release.SetResult()
            let! heldResult, heldReached, _ = heldDelivery.WaitAsync(TimeSpan.FromSeconds 10.)

            let nextBranchDto, nextReferenceDto = source nextBranchId
            let! _, nextReached, _ = deliverSaveAsync services nextBranchDto nextReferenceDto
            let previousAgainBranchDto, previousAgainReferenceDto = source previousBranchId
            let! _, previousAgainReached, _ = deliverSaveAsync services previousAgainBranchDto previousAgainReferenceDto

            unregisterCurrentBranchRecipient changing
            unregisterCurrentBranchRecipient staying

            return changing, staying, heldResult, heldReached, nextReached, previousAgainReached
        }

    /// Proves that a Watch connection whose user finishes switching Branches while a delivery for the previous Branch is
    /// still deciding its recipients gets no notification for the previous Branch, while the other current recipient
    /// does, and that the next deliveries follow the switch.
    [<Test>]
    member this.CurrentBranchDeliverySkipsConnectionThatSwitchedBranchesDuringEvaluation() =
        task {
            let! changing, staying, heldResult, heldReached, nextReached, previousAgainReached =
                this.HeldDeliveryAsync(fun connectionId repositoryId _ nextBranchId ->
                    registerCurrentBranchRecipient connectionId (watchPrincipal "changing-user") repositoryId nextBranchId)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(heldReached, Is.EqualTo([| staying |]), "The previous Branch notification must not reach the switched connection.")
                    Assert.That(heldResult.Delivered, Is.EqualTo(1))
                    Assert.That(heldResult.Superseded, Is.EqualTo(1))
                    Assert.That(nextReached, Is.EqualTo([| changing |]))
                    Assert.That(previousAgainReached, Is.EqualTo([| staying |])))
            )
        }

    /// Proves that a Watch connection that disconnects while a delivery is deciding its recipients is not sent to, while
    /// the other current recipient is.
    [<Test>]
    member this.CurrentBranchDeliverySkipsConnectionThatDisconnectedDuringEvaluation() =
        task {
            let! _, staying, heldResult, heldReached, nextReached, previousAgainReached =
                this.HeldDeliveryAsync(fun connectionId _ _ _ -> unregisterCurrentBranchRecipient connectionId)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(heldReached, Is.EqualTo([| staying |]), "A disconnected connection must not be sent to.")
                    Assert.That(heldResult.Delivered, Is.EqualTo(1))
                    Assert.That(heldResult.Superseded, Is.EqualTo(1))
                    Assert.That(nextReached, Is.Empty)
                    Assert.That(previousAgainReached, Is.EqualTo([| staying |])))
            )
        }

    /// Proves that a Watch connection registering again on the same Branch while a delivery is deciding its recipients is
    /// superseded for that one delivery, since its decided registration is no longer current, while the other current
    /// recipient is reached; the next delivery on that Branch reaches both.
    [<Test>]
    member this.CurrentBranchDeliverySupersedesSameBranchRegistrationDuringEvaluation() =
        task {
            let! changing, staying, heldResult, heldReached, nextReached, previousAgainReached =
                this.HeldDeliveryAsync(fun connectionId repositoryId previousBranchId _ ->
                    registerCurrentBranchRecipient connectionId (watchPrincipal "changing-user") repositoryId previousBranchId)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(heldReached, Is.EqualTo([| staying |]))
                    Assert.That(heldResult.Delivered, Is.EqualTo(1))
                    Assert.That(heldResult.Superseded, Is.EqualTo(1))
                    Assert.That(nextReached, Is.Empty)
                    Assert.That(previousAgainReached, Is.EqualTo(Array.sort [| changing; staying |])))
            )
        }

    /// Measures one public-Branch delivery with the real permission evaluator and distinct Watch identities: the
    /// Branch's five scopes are read once whether 1 or 100 connections are registered, none are read with no
    /// candidate, and every reader is still reached.
    [<Test>]
    member _.CurrentBranchDeliveryReadsEachScopeOnceForAnyNumberOfConnections() =
        task {
            let reads = ConcurrentQueue<Scope>()
            let users = List.init 100 (fun index -> $"watch-user-{index}")
            let evaluator = countingEvaluator (repositoryReaders users) reads
            let services = servicesOf [ typeof<IGracePermissionEvaluator>, box evaluator ]

            let measureAsync recipientCount =
                task {
                    let repositoryId = Guid.NewGuid()
                    let branchId = Guid.NewGuid()

                    let connectionIds = Array.init recipientCount (fun index -> $"cost-{index}-{Guid.NewGuid():N}")

                    connectionIds
                    |> Array.iteri (fun index connectionId ->
                        registerCurrentBranchRecipient connectionId (watchPrincipal $"watch-user-{index}") repositoryId branchId)

                    let branchDto, referenceDto =
                        deliverySource repositoryId branchId (Guid.NewGuid()) ResourceVisibility.Public ResourceOwnership.RepositoryOwned "watch-user-0"

                    reads.Clear()
                    let timer = Diagnostics.Stopwatch.StartNew()
                    let! result, reached, _ = deliverSaveAsync services branchDto referenceDto
                    timer.Stop()

                    for connectionId in connectionIds do
                        unregisterCurrentBranchRecipient connectionId

                    return result, reached.Length, reads.Count, timer.Elapsed
                }

            let! none, reachedNone, readsForNone, _ = measureAsync 0
            let! one, reachedOne, readsForOne, _ = measureAsync 1
            let! many, reachedMany, readsForMany, elapsedForMany = measureAsync 100

            TestContext.Out.WriteLine(
                $"Current-branch delivery: {readsForNone} role-assignment reads for 0 recipients; {readsForOne} for 1; {readsForMany} for 100 in {elapsedForMany.TotalMilliseconds:F1} ms (in-memory reads)."
            )

            Assert.Multiple(
                Action(fun () ->
                    Assert.That((none.Registered, reachedNone, readsForNone), Is.EqualTo((0, 0, 0)))
                    Assert.That((one.Registered, one.Delivered, reachedOne), Is.EqualTo((1, 1, 1)))
                    Assert.That((many.Registered, many.Delivered, reachedMany), Is.EqualTo((100, 100, 100)))
                    Assert.That(readsForOne, Is.EqualTo(5), "One read of each Branch scope for one recipient.")
                    Assert.That(readsForMany, Is.EqualTo(5), "One read of each Branch scope for 100 recipients."))
            )
        }

    /// Counts the final public-fanout source reads over one stored PromotionSet and one stored Reference. An id that
    /// names neither comes back as the actors answer a missing one, with an empty id.
    member private _.CountingSourceReads(promotionSet: PromotionSet.PromotionSetDto, reference: ReferenceDto, calls: ConcurrentQueue<string>) =
        {
            Grace.Server.WebhookDispatch.CurrentSourceReads.ReadPromotionSet =
                fun _ promotionSetId _ ->
                    calls.Enqueue "PromotionSet.Get"

                    Task.FromResult(
                        if promotionSet.PromotionSetId = promotionSetId then
                            promotionSet
                        else
                            PromotionSet.PromotionSetDto.Default
                    )
            Grace.Server.WebhookDispatch.CurrentSourceReads.ReadReference =
                fun _ referenceId _ ->
                    calls.Enqueue "Reference.Get"
                    Task.FromResult(if reference.ReferenceId = referenceId then reference else ReferenceDto.Default)
        }

    /// Verifies that the final public-fanout source check makes no Reference read for a Save, Checkpoint or Commit,
    /// which can't produce an automation envelope, and keeps the read for a terminal Promotion, which can.
    [<Test>]
    member this.FinalSourceCheckSkipsReferenceReadForSaveCheckpointAndCommit() =
        task {
            let repositoryId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let created referenceType links =
                let referenceId = Guid.NewGuid()

                let referenceEvent: ReferenceEvent =
                    {
                        Event =
                            ReferenceEventType.Created(
                                referenceId,
                                Guid.NewGuid(),
                                Guid.NewGuid(),
                                repositoryId,
                                Guid.NewGuid(),
                                Guid.NewGuid(),
                                Sha256Hash "sha256",
                                Blake3Hash "blake3",
                                referenceType,
                                ReferenceText "final source check",
                                links,
                                System.Text.Json.Serialization.Skippable.Skip
                            )
                        Metadata = metadata $"corr-final-{referenceType}" repositoryId
                    }

                let referenceDto =
                    { ReferenceDto.Default with
                        ReferenceId = referenceId
                        RepositoryId = repositoryId
                        ReferenceType = referenceType
                        Visibility = ResourceVisibility.Public
                        Ownership = ResourceOwnership.RepositoryOwned
                        Links = links
                    }

                GraceEvent.ReferenceEvent referenceEvent, referenceDto

            let checkAsync referenceType links =
                task {
                    let graceEvent, referenceDto = created referenceType links
                    let calls = ConcurrentQueue<string>()
                    let reads = this.CountingSourceReads(PromotionSet.PromotionSetDto.Default, referenceDto, calls)
                    let! allows = Subscriber.currentSourceAllowsPublicProjectionWith reads graceEvent "final-source-check"
                    let envelope = Grace.Server.EventingPublisher.tryCreateEnvelopeWithCurrentVisibility allows graceEvent
                    return calls.Count, envelope.IsSome
                }

            let! save = checkAsync ReferenceType.Save []
            let! checkpoint = checkAsync ReferenceType.Checkpoint []
            let! commit = checkAsync ReferenceType.Commit []

            let! promotion = checkAsync ReferenceType.Promotion [ ReferenceLinkType.PromotionSetTerminal promotionSetId ]

            TestContext.Out.WriteLine(
                $"Final source check Reference reads: Save {fst save}, Checkpoint {fst checkpoint}, Commit {fst commit}, terminal Promotion {fst promotion}."
            )

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(save, Is.EqualTo((0, false)), "Save")
                    Assert.That(checkpoint, Is.EqualTo((0, false)), "Checkpoint")
                    Assert.That(commit, Is.EqualTo((0, false)), "Commit")
                    Assert.That(promotion, Is.EqualTo((1, true)), "A terminal Promotion keeps its read and its envelope."))
            )
        }

    /// Verifies that the public-fanout check of a PromotionSet-owned event reads the PromotionSet once and decides from
    /// its identity and deletion state: public and live allows, deleted or private suppresses, and missing is unknown.
    [<Test>]
    member this.PromotionSetSourceCheckReadsThePromotionSetOnce() =
        task {
            let repositoryId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let graceEvent =
                let eventMetadata = metadata "corr-promotion-set-source" repositoryId
                eventMetadata.Properties["ActorId"] <- $"{promotionSetId}"
                GraceEvent.PromotionSetEvent { Event = PromotionSet.PromotionSetEventType.Applied(Guid.NewGuid()); Metadata = eventMetadata }

            let live =
                { PromotionSet.PromotionSetDto.Default with
                    PromotionSetId = promotionSetId
                    RepositoryId = repositoryId
                    Visibility = ResourceVisibility.Public
                    Ownership = ResourceOwnership.RepositoryOwned
                }

            let checkAsync promotionSet =
                task {
                    let calls = ConcurrentQueue<string>()
                    let reads = this.CountingSourceReads(promotionSet, ReferenceDto.Default, calls)
                    let! allows = Subscriber.currentSourceAllowsPublicProjectionWith reads graceEvent "promotion-set-source-check"
                    return allows, calls.ToArray()
                }

            let! publicLive = checkAsync live
            let! deleted = checkAsync { live with DeletedAt = Some(Instant.FromUtc(2026, 12, 19, 10, 0)) }
            let! hidden = checkAsync { live with Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned }
            let! missing = checkAsync PromotionSet.PromotionSetDto.Default

            TestContext.Out.WriteLine($"PromotionSet source check actor calls: live {(snd publicLive).Length}, missing {(snd missing).Length}.")

            let oneGet = [| "PromotionSet.Get" |]

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(publicLive, Is.EqualTo((Some true, oneGet)), "public and live")
                    Assert.That(deleted, Is.EqualTo((Some false, oneGet)), "deleted")
                    Assert.That(hidden, Is.EqualTo((Some false, oneGet)), "private")
                    Assert.That(missing, Is.EqualTo((Option<bool>.None, oneGet)), "missing"))
            )
        }

    /// Proves malformed or absent HTTP delivery metadata is ignored while a canonical process ID remains usable.
    [<Test>]
    member _.WatchProcessHeaderParsingFailsSafe() =
        let processId = Guid.NewGuid()
        let validContext = DefaultHttpContext()

        validContext.Request.Headers[Grace.Shared.Constants.WatchProcessIdHeaderKey] <- processId.ToString("N")

        let malformedContext = DefaultHttpContext()

        malformedContext.Request.Headers[Grace.Shared.Constants.WatchProcessIdHeaderKey] <- "not-a-process-id"

        let absentContext = DefaultHttpContext()

        Assert.Multiple(
            Action(fun () ->
                Assert.That(tryGetWatchProcessId validContext, Is.EqualTo(Some processId))
                Assert.That(tryGetWatchProcessId malformedContext, Is.EqualTo(None))
                Assert.That(tryGetWatchProcessId absentContext, Is.EqualTo(None)))
        )

    /// Proves failed changes and expiry both remove suppression without advancing any replay or client cursor state.
    [<Test>]
    member _.WatchPublicationBindingsAreRemovableAndExpiring() =
        let sourceProcessId = Guid.NewGuid()
        let repositoryId = Guid.NewGuid()
        let branchId = Guid.NewGuid()
        let connectionId = $"source-{Guid.NewGuid():N}"
        let failedReferenceId = Guid.NewGuid()
        let expiredReferenceId = Guid.NewGuid()
        let replacedByMissingReferenceId = Guid.NewGuid()
        let now = DateTimeOffset.Parse("2026-08-07T08:00:00Z")
        registerWatchSourceSubscription connectionId sourceProcessId repositoryId branchId

        let failedBinding = prepareWatchPublicationSourceAt now sourceProcessId repositoryId branchId failedReferenceId

        failedBinding |> Option.iter removeWatchPublicationSource

        prepareWatchPublicationSourceAt now sourceProcessId repositoryId branchId expiredReferenceId
        |> ignore

        prepareWatchPublicationSourceAt now sourceProcessId repositoryId branchId replacedByMissingReferenceId
        |> ignore

        prepareWatchPublicationSourceAt now Guid.Empty repositoryId branchId replacedByMissingReferenceId
        |> ignore

        Assert.Multiple(
            Action(fun () ->
                Assert.That(WatchPublicationAttempt().SourceConnectionAt now repositoryId branchId failedReferenceId, Is.EqualTo(None))
                Assert.That(WatchPublicationAttempt().SourceConnectionAt now repositoryId branchId replacedByMissingReferenceId, Is.EqualTo(None))

                Assert.That(
                    WatchPublicationAttempt().SourceConnectionAt (now + TimeSpan.FromMinutes(3.0)) repositoryId branchId expiredReferenceId,
                    Is.EqualTo(None)
                ))
        )

    /// Checks that current Branch watchers hear about a Commit before ZIP and diff work, and the parent Branch hears about it afterward.
    [<Test>]
    member _.CommitCurrentBranchNotificationPrecedesZipAndDiffsWhileParentNotificationFollowsThem() =
        let notificationServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Notification.Server.fs"))
        let notificationSource = File.ReadAllText notificationServerPath
        let commitStart = notificationSource.IndexOf("| ReferenceType.Commit ->", StringComparison.Ordinal)
        Assert.That(commitStart, Is.GreaterThanOrEqualTo(0), "Notification subscriber must handle Commit references.")
        let checkpointStart = notificationSource.IndexOf("| ReferenceType.Checkpoint ->", commitStart, StringComparison.Ordinal)
        Assert.That(checkpointStart, Is.GreaterThan(commitStart), "Commit branch must be bounded by the Checkpoint branch.")

        let commitBranch = notificationSource.Substring(commitStart, checkpointStart - commitStart)
        let currentBranchNotificationIndex = commitBranch.IndexOf("do! emitCurrentBranchReference branchDto", StringComparison.Ordinal)
        let zipIndex = commitBranch.IndexOf("directoryVersionActorProxy.GetZipFileUri correlationId", StringComparison.Ordinal)
        let commitLookupIndex = commitBranch.IndexOf("getCommits repositoryId branchId 2 correlationId", StringComparison.Ordinal)
        let commitDiffIndex = commitBranch.IndexOf("diffTwoDirectoryVersions", StringComparison.Ordinal)
        let promotionLookupIndex = commitBranch.IndexOf("getLatestPromotion branchDto.RepositoryId branchDto.ParentBranchId", StringComparison.Ordinal)
        let parentPromotionDiffIndex = commitBranch.IndexOf("diffTwoDirectoryVersions directoryId latestPromotion.DirectoryId", StringComparison.Ordinal)

        let parentLookupIndex =
            commitBranch.IndexOf("let! parentBranchDto = getBranchDto branchDto.ParentBranchId repositoryId correlationId", StringComparison.Ordinal)

        let parentNotificationIndex = commitBranch.IndexOf("notifyOnCommit ", StringComparison.Ordinal)

        Assert.Multiple(
            Action(fun () ->
                Assert.That(currentBranchNotificationIndex, Is.GreaterThanOrEqualTo(0), "Notify current Branch watchers of the Commit.")
                Assert.That(zipIndex, Is.GreaterThan(currentBranchNotificationIndex), "Notify current Branch watchers before requesting the ZIP.")
                Assert.That(commitLookupIndex, Is.GreaterThan(zipIndex), "Look up the latest Commits after requesting the ZIP.")
                Assert.That(commitDiffIndex, Is.GreaterThan(commitLookupIndex), "Compare the latest Commits after looking them up.")
                Assert.That(promotionLookupIndex, Is.GreaterThan(commitDiffIndex), "Look up the parent Promotion after the Commit diff.")
                Assert.That(parentPromotionDiffIndex, Is.GreaterThan(promotionLookupIndex), "Compare the Commit with the parent Promotion when present.")
                Assert.That(parentLookupIndex, Is.GreaterThan(parentPromotionDiffIndex), "Look up the parent Branch after both diffs.")
                Assert.That(parentNotificationIndex, Is.GreaterThan(parentLookupIndex), "Notify the parent Branch after its lookup."))
        )

    /// Verifies that checkpoint current-branch broadcasts are ordered after branch-specific diff readiness.
    [<Test>]
    member _.CheckpointCurrentBranchNotificationRunsAfterDiffReadiness() =
        let notificationServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Notification.Server.fs"))
        let notificationSource = File.ReadAllText notificationServerPath
        let checkpointStart = notificationSource.IndexOf("| ReferenceType.Checkpoint ->", StringComparison.Ordinal)
        let saveStart = notificationSource.IndexOf("| ReferenceType.Save ->", checkpointStart, StringComparison.Ordinal)

        Assert.That(checkpointStart, Is.GreaterThanOrEqualTo(0), "Notification subscriber must handle Checkpoint references.")
        Assert.That(saveStart, Is.GreaterThan(checkpointStart), "Checkpoint branch must be bounded by the Save branch.")

        let checkpointBranch = notificationSource.Substring(checkpointStart, saveStart - checkpointStart)
        let parentNotificationIndex = checkpointBranch.IndexOf("notifyOnCheckpoint ", StringComparison.Ordinal)
        let checkpointDiffIndex = checkpointBranch.IndexOf("let! checkpoints = getCheckpoints repositoryId branchId 2 correlationId", StringComparison.Ordinal)
        let commitDiffIndex = checkpointBranch.IndexOf("match! getLatestCommit repositoryId branchId", StringComparison.Ordinal)
        let currentBranchNotificationIndex = checkpointBranch.IndexOf("do! emitCurrentBranchReference branchDto", StringComparison.Ordinal)

        let parentLookupIndex =
            checkpointBranch.IndexOf("let! parentBranchDto = getBranchDto branchDto.ParentBranchId repositoryId correlationId", StringComparison.Ordinal)

        Assert.Multiple(
            Action(fun () ->
                Assert.That(parentNotificationIndex, Is.GreaterThanOrEqualTo(0), "Checkpoint handling must preserve parent notification.")
                Assert.That(checkpointDiffIndex, Is.GreaterThanOrEqualTo(0), "Checkpoint diff work should remain in the checkpoint branch.")
                Assert.That(commitDiffIndex, Is.GreaterThan(checkpointDiffIndex), "Commit comparison work should remain after checkpoint diff setup.")

                Assert.That(
                    currentBranchNotificationIndex,
                    Is.GreaterThan(commitDiffIndex),
                    "Current-branch checkpoint payloads must follow checkpoint diff readiness."
                )

                Assert.That(
                    parentLookupIndex,
                    Is.GreaterThan(currentBranchNotificationIndex),
                    "Parent lookup must not suppress same-branch checkpoint delivery."
                )

                Assert.That(parentNotificationIndex, Is.GreaterThan(parentLookupIndex), "Parent checkpoint notification must remain after parent lookup."))
        )

    /// A first Save has no predecessor. Later Saves compare only the two newest roots in query order.
    [<TestCase(0)>]
    [<TestCase(1)>]
    [<TestCase(2)>]
    member _.SavePreparesOnlyTheLatestSavePair(count: int) =
        task {
            let newest, previous = Guid.NewGuid(), Guid.NewGuid()

            let saves =
                [| newest; previous |]
                |> Array.take count
                |> Array.map (fun id -> { ReferenceDto.Default with DirectoryId = id; ReferenceType = ReferenceType.Save })

            let comparisons = ResizeArray<DirectoryVersionId * DirectoryVersionId>()

            /// Record each requested comparison without reading file content.
            let compareVersions first second =
                comparisons.Add(first, second)
                Task.FromResult()

            do! Subscriber.prepareSaveDiff compareVersions saves

            if count = 2 then
                Assert.That(comparisons, Has.Count.EqualTo(1))
                Assert.That(comparisons[0], Is.EqualTo((newest, previous)))
            else
                Assert.That(comparisons, Is.Empty)
        }

    /// A failed comparison must still reach the subscriber's retry handling.
    [<Test>]
    member _.SavePropagatesComparisonFailure() =
        task {
            let failure = InvalidOperationException("Comparison failed")
            let saves = [| ReferenceDto.Default; ReferenceDto.Default |]
            let comparison = Subscriber.prepareSaveDiff (fun _ _ -> Task.FromException<unit>(failure)) saves
            let! actual = Assert.ThrowsAsync<InvalidOperationException>(fun () -> comparison :> Task)
            Assert.That(actual, Is.SameAs(failure))
        }

    /// Only the Save pair may be prepared before delivery. Commit and Checkpoint comparisons belong to GetDiff.
    [<Test>]
    member _.SaveCurrentBranchNotificationRunsAfterSaveDiff() =
        let notificationServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Notification.Server.fs"))
        let notificationSource = File.ReadAllText notificationServerPath
        let saveStart = notificationSource.IndexOf("| ReferenceType.Save ->", StringComparison.Ordinal)
        let tagStart = notificationSource.IndexOf("| ReferenceType.Tag", saveStart, StringComparison.Ordinal)

        Assert.That(saveStart, Is.GreaterThanOrEqualTo(0), "Notification subscriber must handle Save references.")
        Assert.That(tagStart, Is.GreaterThan(saveStart), "Save branch must be bounded by non-materialized reference handling.")

        let saveBranch = notificationSource.Substring(saveStart, tagStart - saveStart)
        let parentNotificationIndex = saveBranch.IndexOf("notifyOnSave ", StringComparison.Ordinal)
        let saveDiffIndex = saveBranch.IndexOf("let! latestTwoSaves = getSaves branchDto.RepositoryId branchId 2 correlationId", StringComparison.Ordinal)
        let preparationIndex = saveBranch.IndexOf("prepareSaveDiff", StringComparison.Ordinal)
        let currentBranchNotificationIndex = saveBranch.IndexOf("do! emitCurrentBranchReference branchDto", StringComparison.Ordinal)

        let parentLookupIndex =
            saveBranch.IndexOf("let! parentBranchDto = getBranchDto branchDto.ParentBranchId repositoryId correlationId", StringComparison.Ordinal)

        Assert.Multiple(
            Action(fun () ->
                Assert.That(saveBranch, Does.Not.Contain("getLatestCommit"), "A Save must leave the Commit comparison to GetDiff.")
                Assert.That(saveBranch, Does.Not.Contain("getLatestCheckpoint"), "A Save must leave the Checkpoint comparison to GetDiff.")

                Assert.That(
                    Regex.Matches(saveBranch, @"\bdiffTwoDirectoryVersions\b").Count,
                    Is.EqualTo(1),
                    "Only the consecutive Save comparison should reach the Diff actor."
                )

                Assert.That(parentNotificationIndex, Is.GreaterThanOrEqualTo(0), "Save handling must preserve parent notification.")
                Assert.That(saveDiffIndex, Is.GreaterThanOrEqualTo(0), "Save-to-save diff work should remain in the Save branch.")
                Assert.That(preparationIndex, Is.GreaterThan(saveDiffIndex), "Prepare the diff after reading the latest Saves.")

                Assert.That(currentBranchNotificationIndex, Is.GreaterThan(preparationIndex), "Current-branch save payloads must follow save diff readiness.")

                Assert.That(parentLookupIndex, Is.GreaterThan(currentBranchNotificationIndex), "Parent lookup must not suppress same-branch save delivery.")
                Assert.That(parentNotificationIndex, Is.GreaterThan(parentLookupIndex), "Parent save notification must remain after parent lookup."))
        )

    /// Verifies that all parent notifications guard the default parent sentinel after same-branch delivery.
    [<Test>]
    member _.ReferenceNotificationsSkipDefaultParentLookups() =
        let notificationServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Notification.Server.fs"))
        let notificationSource = File.ReadAllText notificationServerPath
        let parentGuardPattern = "if\\s+branchDto\\.ParentBranchId\\s*<>\\s*Constants\\.DefaultParentBranchId\\s+then"

        Assert.That(
            Text.RegularExpressions.Regex.Matches(notificationSource, parentGuardPattern).Count,
            Is.EqualTo(3),
            "Commit, Checkpoint, and Save notification paths must each skip default-parent lookup and parent delivery."
        )

    /// A subscription check that cannot run is reported as unavailable, not refused, so the hub answers with a
    /// retryable message instead of a permission error.
    [<Test>]
    member _.SubscriptionChecksThatCannotRunAreUnavailableNotRefused() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let failure = TimeoutException "assignment lookup timed out"

            let evaluator =
                { new IGracePermissionEvaluator with
                    member _.CheckAsync(_, _, _, _) = Task.FromResult(CouldNotEvaluate failure)

                    member _.CheckForRouteAsync(_, _, _, _) = failwith "Notification subscriptions don't use route checks."
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Notification subscriptions don't use route checks."
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."
                }

            let principal = ClaimsPrincipal(ClaimsIdentity([| Claim(PrincipalMapper.GraceUserIdClaim, "watch-user") |], "test"))

            let repositoryDto =
                { Grace.Types.Repository.RepositoryDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }

            let! library = canRegisterLibraryContentSubscription evaluator principal repositoryId repositoryDto

            let! branch =
                canRegisterCurrentBranchSubscription evaluator principal repositoryId branchId (subscriptionBranch ownerId organizationId repositoryId branchId)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(library, Is.EqualTo(SubscriptionPermission.PermissionUnavailable failure))
                    Assert.That(branch, Is.EqualTo(SubscriptionPermission.PermissionUnavailable failure))
                    Assert.That(subscriptionPermissionUnavailableMessage, Does.Contain(PermissionEvaluation.UnavailableMessage))
                    Assert.That(subscriptionPermissionUnavailableMessage, Does.Not.Contain("requires"))
                    Assert.That(subscriptionPermissionUnavailableMessage, Does.Not.Contain(failure.Message)))
            )
        }

    /// #1244: a signed-in caller with no grant cannot join a stored repository's notification group.
    [<Test>]
    member _.RepositorySubscriptionRefusesSignedInCallerWithoutGrant() =
        task {
            let operations = ResizeArray<string * string>()
            let evaluator = subscriptionEvaluator [] false (ResizeArray())

            let! refusal =
                refusalOf (fun () ->
                    registerRepositorySubscription
                        evaluator
                        signedInSubscriber
                        (recordingGroupManager operations)
                        "connection-1"
                        subscriberRepositoryId
                        storedSubscriberRepository)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(refusal, Is.EqualTo(Some repositorySubscriptionRefusedMessage))
                    Assert.That(operations, Is.Empty))
            )
        }

    /// #1244: a caller with repository read joins the repository group, and the grant checked is on the stored repository.
    [<Test>]
    member _.RepositorySubscriptionJoinsForRepositoryReader() =
        task {
            let operations = ResizeArray<string * string>()
            let requestedScopes = ResizeArray<Scope>()
            let evaluator = subscriptionEvaluator [ subscriberScope ] false requestedScopes

            let! refusal =
                refusalOf (fun () ->
                    registerRepositorySubscription
                        evaluator
                        signedInSubscriber
                        (recordingGroupManager operations)
                        "connection-1"
                        subscriberRepositoryId
                        storedSubscriberRepository)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(refusal, Is.EqualTo(None))

                    Assert.That(operations, Is.EqualTo([ ("add", $"repository:{subscriberRepositoryId:N}") ]))

                    Assert.That(requestedScopes, Does.Contain subscriberScope))
            )
        }

    /// #1244: an ID in the call that differs from the stored repository is refused, even for a reader of every repository
    /// involved, and a missing repository is refused with the same message as a hidden one.
    [<Test>]
    member _.RepositorySubscriptionRefusesIdThatDiffersFromStoredRepository() =
        task {
            let operations = ResizeArray<string * string>()
            let requestedScopes = ResizeArray<Scope>()

            let evaluator = subscriptionEvaluator [ subscriberScope; otherRepositoryScope ] false requestedScopes

            let groups = recordingGroupManager operations

            let! mismatched =
                refusalOf (fun () ->
                    registerRepositorySubscription evaluator signedInSubscriber groups "connection-1" otherRepositoryId storedSubscriberRepository)

            let! missing =
                refusalOf (fun () ->
                    registerRepositorySubscription
                        evaluator
                        signedInSubscriber
                        groups
                        "connection-1"
                        otherRepositoryId
                        Grace.Types.Repository.RepositoryDto.Default)

            let! hidden =
                refusalOf (fun () ->
                    registerRepositorySubscription
                        (subscriptionEvaluator [] false (ResizeArray()))
                        signedInSubscriber
                        groups
                        "connection-1"
                        subscriberRepositoryId
                        storedSubscriberRepository)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(mismatched, Is.EqualTo(Some repositorySubscriptionRefusedMessage))
                    Assert.That(missing, Is.EqualTo(Some repositorySubscriptionRefusedMessage))
                    Assert.That(missing, Is.EqualTo hidden)
                    Assert.That(operations, Is.Empty)
                    Assert.That(requestedScopes, Is.Empty))
            )
        }

    /// #1244: a signed-in caller with no grant cannot join a stored parent branch's notification group.
    [<Test>]
    member _.ParentBranchSubscriptionRefusesSignedInCallerWithoutGrant() =
        task {
            let operations = ResizeArray<string * string>()
            let evaluator = subscriptionEvaluator [] false (ResizeArray())
            let! items = connectionWithCurrentBranch subscriberRepositoryId subscriberBranchId

            let storedParent = subscriptionBranch subscriberOwnerId subscriberOrganizationId subscriberRepositoryId subscriberParentBranchId

            let! refusal =
                refusalOf (fun () ->
                    registerParentBranchSubscription
                        evaluator
                        signedInSubscriber
                        (recordingGroupManager operations)
                        "connection-1"
                        items
                        subscriberBranchId
                        subscriberParentBranchId
                        (fun _ -> Task.FromResult storedParent))

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(refusal, Is.EqualTo(Some parentBranchSubscriptionRefusedMessage))
                    Assert.That(operations, Is.Empty))
            )
        }

    /// #1244: a caller with repository read joins the parent branch group. The parent branch is loaded from the repository
    /// of the connection's current branch, and the grant checked is on the repository the stored parent branch names.
    [<Test>]
    member _.ParentBranchSubscriptionJoinsForRepositoryReader() =
        task {
            let operations = ResizeArray<string * string>()
            let requestedScopes = ResizeArray<Scope>()
            let loadedFrom = ResizeArray<RepositoryId>()
            let evaluator = subscriptionEvaluator [ subscriberScope ] false requestedScopes
            let! items = connectionWithCurrentBranch subscriberRepositoryId subscriberBranchId

            let storedParent = subscriptionBranch subscriberOwnerId subscriberOrganizationId subscriberRepositoryId subscriberParentBranchId

            let! refusal =
                refusalOf (fun () ->
                    registerParentBranchSubscription
                        evaluator
                        signedInSubscriber
                        (recordingGroupManager operations)
                        "connection-1"
                        items
                        subscriberBranchId
                        subscriberParentBranchId
                        (fun repositoryId ->
                            loadedFrom.Add repositoryId
                            Task.FromResult storedParent))

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(refusal, Is.EqualTo(None))

                    Assert.That(operations, Is.EqualTo([ ("add", $"parent-branch:{subscriberParentBranchId:N}") ]))

                    Assert.That(loadedFrom, Is.EqualTo([ subscriberRepositoryId ]))
                    Assert.That(requestedScopes, Does.Contain subscriberScope))
            )
        }

    /// Changing C's parent replaces its old SignalR group on the same authorized connection.
    [<Test>]
    member _.ParentBranchSubscriptionReplacesThePreviousGroup() =
        task {
            let operations = ResizeArray<string * string>()
            let evaluator = subscriptionEvaluator [ subscriberScope ] false (ResizeArray())
            let! items = connectionWithCurrentBranch subscriberRepositoryId subscriberBranchId
            let parentA, parentB = Guid.NewGuid(), Guid.NewGuid()

            /// Run the hub's normal parent registration with a stored parent in the same Repository.
            let register parentId =
                registerParentBranchSubscription
                    evaluator
                    signedInSubscriber
                    (recordingGroupManager operations)
                    "connection-1"
                    items
                    subscriberBranchId
                    parentId
                    (fun repo -> Task.FromResult(subscriptionBranch subscriberOwnerId subscriberOrganizationId repo parentId))

            do! register parentA
            do! register parentB

            Assert.That(
                operations.ToArray(),
                Is.EqualTo(
                    [|
                        "add", parentBranchGroupKey parentA
                        "remove", parentBranchGroupKey parentA
                        "add", parentBranchGroupKey parentB
                    |]
                )
            )
        }

    /// #1244: a parent branch whose stored identity differs from the call is refused, even for a reader of every
    /// repository involved: one stored in another repository, a missing one, and a parent requested for a branch that is
    /// not the connection's authorized current branch.
    [<Test>]
    member _.ParentBranchSubscriptionRefusesParentWhoseStoredIdentityDiffersFromTheCall() =
        task {
            let operations = ResizeArray<string * string>()
            let requestedScopes = ResizeArray<Scope>()
            let loadedFrom = ResizeArray<RepositoryId>()

            let evaluator = subscriptionEvaluator [ subscriberScope; otherRepositoryScope ] false requestedScopes

            let groups = recordingGroupManager operations
            let! items = connectionWithCurrentBranch subscriberRepositoryId subscriberBranchId

            let register items branchId (storedParent: Grace.Types.Branch.BranchDto) =
                refusalOf (fun () ->
                    registerParentBranchSubscription
                        evaluator
                        signedInSubscriber
                        groups
                        "connection-1"
                        items
                        branchId
                        subscriberParentBranchId
                        (fun repositoryId ->
                            loadedFrom.Add repositoryId
                            Task.FromResult storedParent))

            let storedParent = subscriptionBranch subscriberOwnerId subscriberOrganizationId subscriberRepositoryId subscriberParentBranchId
            let parentInOtherRepository = subscriptionBranch subscriberOwnerId subscriberOrganizationId otherRepositoryId subscriberParentBranchId

            let! otherRepository = register items subscriberBranchId parentInOtherRepository
            let! missingParent = register items subscriberBranchId Grace.Types.Branch.BranchDto.Default
            let! notCurrentBranch = register items (Guid.NewGuid()) storedParent
            let! noCurrentBranch = register (Dictionary<obj, obj>()) subscriberBranchId storedParent

            Assert.Multiple(
                Action(fun () ->
                    for refusal in [ otherRepository; missingParent; notCurrentBranch; noCurrentBranch ] do
                        Assert.That(refusal, Is.EqualTo(Some parentBranchSubscriptionRefusedMessage))

                    Assert.That(operations, Is.Empty)

                    Assert.That(loadedFrom, Is.EqualTo([ subscriberRepositoryId; subscriberRepositoryId ]))

                    Assert.That(requestedScopes, Is.Empty))
            )
        }

    /// #1244: when the permission check cannot run, both registrations join nothing and answer with the same refusal a
    /// missing repository or parent branch gets, so an evaluator outage does not tell a hidden resource from a missing one.
    [<Test>]
    member _.RepositoryAndParentBranchSubscriptionsGiveTheMissingResourceRefusalWhenTheCheckCannotRun() =
        task {
            let operations = ResizeArray<string * string>()
            let groups = recordingGroupManager operations
            let evaluator = subscriptionEvaluator [ subscriberScope ] true (ResizeArray())
            let! items = connectionWithCurrentBranch subscriberRepositoryId subscriberBranchId

            let storedParent = subscriptionBranch subscriberOwnerId subscriberOrganizationId subscriberRepositoryId subscriberParentBranchId

            let! repositoryPermission = canRegisterRepositorySubscription evaluator signedInSubscriber subscriberRepositoryId storedSubscriberRepository

            let! parentPermission =
                canRegisterParentBranchSubscription evaluator signedInSubscriber subscriberRepositoryId subscriberParentBranchId storedParent

            let! repository =
                refusalOf (fun () ->
                    registerRepositorySubscription evaluator signedInSubscriber groups "connection-1" subscriberRepositoryId storedSubscriberRepository)

            let! parent =
                refusalOf (fun () ->
                    registerParentBranchSubscription
                        evaluator
                        signedInSubscriber
                        groups
                        "connection-1"
                        items
                        subscriberBranchId
                        subscriberParentBranchId
                        (fun _ -> Task.FromResult storedParent))

            let! missingRepository =
                refusalOf (fun () ->
                    registerRepositorySubscription
                        evaluator
                        signedInSubscriber
                        groups
                        "connection-1"
                        subscriberRepositoryId
                        Grace.Types.Repository.RepositoryDto.Default)

            let! missingParent =
                refusalOf (fun () ->
                    registerParentBranchSubscription
                        evaluator
                        signedInSubscriber
                        groups
                        "connection-1"
                        items
                        subscriberBranchId
                        subscriberParentBranchId
                        (fun _ -> Task.FromResult Grace.Types.Branch.BranchDto.Default))

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(repositoryPermission.IsPermissionUnavailable, Is.True, $"{repositoryPermission}")
                    Assert.That(parentPermission.IsPermissionUnavailable, Is.True, $"{parentPermission}")
                    Assert.That(repository, Is.EqualTo(Some repositorySubscriptionRefusedMessage))
                    Assert.That(parent, Is.EqualTo(Some parentBranchSubscriptionRefusedMessage))
                    Assert.That(repository, Is.EqualTo(missingRepository), "An unavailable check reads like a missing repository.")
                    Assert.That(parent, Is.EqualTo(missingParent), "An unavailable check reads like a missing parent branch.")
                    Assert.That(operations, Is.Empty))
            )
        }

    /// #1244: server callbacks use the registered group and identify the immediate parent, even with three generations.
    [<Test>]
    member _.ServerPublishersSendToKindNamedGroups() =
        task {
            let sharedId = Guid.Parse("5b2c1d0e-1244-4a54-9f33-1a2b3c4d5e07")
            let observedGroups = ResizeArray<string>()
            let calls = ResizeArray<string * Guid * Guid>()
            let hub = recordingPublisherContext observedGroups calls
            let referenceId = Guid.NewGuid()
            let child = { Grace.Types.Branch.BranchDto.Default with BranchName = BranchName "child"; ParentBranchId = sharedId }
            let parent = { Grace.Types.Branch.BranchDto.Default with BranchName = BranchName "parent"; BranchId = sharedId; ParentBranchId = Guid.NewGuid() }

            let envelope =
                AutomationEventEnvelope.Create
                    AutomationEventType.PromotionSetCreated
                    (NodaTime.Instant.FromUnixTimeSeconds 0L)
                    "correlation"
                    subscriberOwnerId
                    subscriberOrganizationId
                    sharedId
                    "actor"
                    "{}"

            do! Subscriber.notifyRepository hub sharedId referenceId
            do! Subscriber.notifyOnSave hub child parent referenceId
            do! Subscriber.notifyOnCheckpoint hub child parent referenceId
            do! Subscriber.notifyOnCommit hub child parent referenceId
            do! Subscriber.emitAutomationEvent hub envelope

            Assert.That(
                calls,
                Is.EqualTo(
                    [
                        "Repository", sharedId, referenceId
                        "Save", sharedId, referenceId
                        "Checkpoint", sharedId, referenceId
                        "Commit", sharedId, referenceId
                        "Automation", sharedId, Guid.Empty
                    ]
                )
            )

            let repositoryGroup = $"repository:{sharedId:N}"
            let parentBranchGroup = $"parent-branch:{sharedId:N}"

            Assert.That(
                observedGroups,
                Is.EqualTo(
                    [
                        repositoryGroup
                        parentBranchGroup
                        parentBranchGroup
                        parentBranchGroup
                        repositoryGroup
                    ]
                )
            )
        }

    /// A peer still decides Watch delivery from its own current registrations and source binding.
    [<Test>]
    member _.RelayedWatchUsesLocalReadersAndPublisher() =
        task {
            let repo, branchId, referenceId, processId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let source, reader, revoked, moved = string processId, string (Guid.NewGuid()), string (Guid.NewGuid()), string (Guid.NewGuid())

            let services =
                servicesOf
                    [
                        typeof<IGracePermissionEvaluator>, box (countingEvaluator (repositoryReaders [ "reader" ]) (ConcurrentQueue()))
                    ]

            let branch, reference = deliverySource repo branchId referenceId ResourceVisibility.Public ResourceOwnership.RepositoryOwned "reader"
            let sends, parents, received = ResizeArray(), ResizeArray(), ResizeArray()

            let hub =
                recordingHubContext sends parents (fun p ->
                    received.Add p
                    Task.CompletedTask)

            let payload =
                { CurrentBranchReferenceNotification.Default with
                    RepositoryId = repo
                    BranchId = branchId
                    ReferenceId = referenceId
                    CorrelationId = "remote"
                }

            let load _ _ _ =
                registerCurrentBranchRecipient moved (watchPrincipal "reader") repo (Guid.NewGuid())
                Task.FromResult branch

            let receive = Subscriber.receiveNotification services hub load (fun _ _ _ -> Task.FromResult reference)

            try
                for connection in [ source; reader; moved ] do
                    registerCurrentBranchRecipient connection (watchPrincipal "reader") repo branchId

                registerCurrentBranchRecipient revoked (watchPrincipal "revoked") repo branchId
                registerWatchSourceSubscription source processId repo branchId
                prepareWatchPublicationSource processId repo branchId referenceId |> ignore
                do! receive (LiveNotification.Current payload)
                Assert.That(received.ToArray(), Is.EqualTo([| payload |]))
                Assert.That(sends.ToArray(), Is.EqualTo([| "Clients", "", [| reader |] |]))
                unregisterCurrentBranchRecipient source
                do! receive (LiveNotification.Parent(repo, branchId, "remote"))
                Assert.That(parents.ToArray(), Is.EqualTo([| repo, branchId |]))
                Assert.That(sends.ToArray(), Is.EqualTo(Array.replicate 2 ("Clients", "", [| reader |])))
            finally
                unregisterWatchSourceSubscription source

                for connection in [ source; reader; revoked; moved ] do
                    unregisterCurrentBranchRecipient connection
        }

    /// Check the client arguments and groups used on the receiving server, including both Branch names.
    [<Test>]
    member _.RelayedGroupsPreserveTheClientCalls() =
        task {
            let id, reference = Guid.NewGuid(), Guid.NewGuid()
            let groups, calls = ResizeArray(), ResizeArray()
            let hub = recordingPublisherContext groups calls
            let unused _ _ _ = failwith "Group sends do not read Watch registrations"
            let receive = Subscriber.receiveNotification null hub unused unused
            do! receive (LiveNotification.Repository(id, reference))

            for kind in [ ReferenceType.Commit; ReferenceType.Save; ReferenceType.Checkpoint ] do
                do! receive (LiveNotification.Child(kind, BranchName "child", BranchName "parent", id, reference))

            do! receive (LiveNotification.Catalog id)

            let envelope =
                AutomationEventEnvelope.Create
                    AutomationEventType.PromotionSetCreated
                    Instant.MinValue
                    "remote"
                    subscriberOwnerId
                    subscriberOrganizationId
                    id
                    "actor"
                    "{}"

            do! receive (LiveNotification.Automation envelope)

            Assert.That(
                calls.ToArray(),
                Is.EqualTo(
                    [|
                        "Repository", id, reference
                        "Commit", id, reference
                        "Save", id, reference
                        "Checkpoint", id, reference
                        "Catalog", id, Guid.Empty
                        "Automation", id, Guid.Empty
                    |]
                )
            )

            let repo, parent = repositoryGroupKey id, parentBranchGroupKey id
            Assert.That(groups.ToArray(), Is.EqualTo([| repo; parent; parent; parent; repo; repo |]))
            let libraryGroups, payloads = ResizeArray(), ResizeArray()
            let library = libraryWakeHubContext false libraryGroups payloads
            let content = LibraryContentAvailable.Create(id, "cursor", Guid.NewGuid(), Instant.FromUnixTimeSeconds 1L, "remote")
            do! Subscriber.receiveNotification null library unused unused (LiveNotification.Content content)
            Assert.That(libraryGroups.ToArray(), Is.EqualTo([| libraryGroupKey id |]))
            Assert.That(payloads.ToArray(), Is.EqualTo([| content |]))
        }

    /// #1244: no SignalR group name in the notification server is written inline; each comes from a group-key helper,
    /// including the event publishers that run outside the hub.
    [<Test>]
    member _.NotificationGroupNamesComeFromGroupKeyHelpers() =
        let notificationServerPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Notification.Server.fs"))
        let notificationSource = File.ReadAllText notificationServerPath

        Assert.Multiple(
            Action(fun () ->
                Assert.That(inlineGroupNames """hubContext.Clients.Group($"{repositoryId}")""", Has.Length.EqualTo(1))
                Assert.That(inlineGroupNames """groups.AddToGroupAsync(connectionId, $"{parentBranchId}")""", Has.Length.EqualTo(1))
                Assert.That(inlineGroupNames "hubContext.Clients.Group(repositoryGroupKey repositoryId)", Is.Empty)
                Assert.That(inlineGroupNames notificationSource, Is.Empty))
        )
