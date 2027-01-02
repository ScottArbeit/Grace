namespace Grace.Server.Tests

open Grace.Shared
open Grace.Types.Common
open Grace.Types.PromotionSet
open Grace.Types.Visibility
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Serialization
open Orleans.Serialization.Invocation
open Orleans.Serialization.NodaTime
open System

/// Exercises the same proposal selection before and after a report round trip without a silo.
type SavedConflictProposalTests() =
    /// The saved proposal is independent of both input blobs and of the disposable diff cache.
    [<Test>]
    member _.CompressedProposalRoundTrip() =
        for text in [ ""; "λ\r\n  \n\u0000\uFEFF"; String.replicate 2000 "repeated text " ] do
            let packed = Grace.Actors.PromotionSet.packProposal (ConflictProposal.Text text)
            let json = Grace.Shared.Utilities.serialize packed

            if text.Length > 1000 then
                Assert.That(json.Length, Is.LessThan text.Length)

            let read = Grace.Shared.Utilities.deserialize<Grace.Actors.PromotionSet.PackedProposal> json
            Assert.That(Grace.Actors.PromotionSet.unpackProposal read, Is.EqualTo(ConflictProposal.Text text))

        let deleted = Grace.Actors.PromotionSet.packProposal ConflictProposal.Delete
        Assert.That(Grace.Actors.PromotionSet.unpackProposal deleted, Is.EqualTo ConflictProposal.Delete)

    /// Reports without a proposal still carry the original analysis and explanation.
    [<Test>]
    member _.MissingProposalDoesNotHideExplanation() =
        let json = """{"ModelResolution":"why","Confidence":0.4,"Accepted":false}"""
        let restored = Grace.Shared.Utilities.deserialize<ConflictResolutionOutcome> json
        Assert.That(restored.ModelResolution, Is.EqualTo "why")

        Assert.That(
            System.Text.Json.Serialization.Skippable.toOption restored.Proposal
            |> Option.isNone,
            Is.True
        )

    /// A second suggestion would delete the reviewed text or replace the reviewed deletion.
    [<Test>]
    member _.ReviewUsesSavedAnswerOnly() =
        for proposal in
            [
                ConflictProposal.Text "λ\r\n[green]\n"
                ConflictProposal.Text ""
                ConflictProposal.Delete
            ] do
            let mutable calls = 0

            let suggest () =
                calls <- calls + 1

                let answer =
                    if calls = 1 then proposal
                    elif proposal = ConflictProposal.Delete then ConflictProposal.Text "changed"
                    else ConflictProposal.Delete

                System.Threading.Tasks.Task.FromResult(
                    Ok
                        {
                            ModelResolution = "reason"
                            Confidence = 0.1
                            Accepted = Option.None
                            Proposal = System.Text.Json.Serialization.Skippable.Include answer
                        }
                )

            let files = Collections.Generic.Dictionary<string, string>()
            let reviewed = Collections.Generic.HashSet<string>()
            let outcomes = Collections.Generic.Dictionary<string, ConflictResolutionOutcome>()

            let resolve () =
                Grace.Actors.PromotionSet.resolveProposal Guid.Empty "a" reviewed outcomes files suggest (fun bytes ->
                    System.Threading.Tasks.Task.FromResult(Ok(Text.Encoding.UTF8.GetString(bytes: byte array))))
                |> Async.AwaitTask
                |> Async.RunSynchronously

            let first =
                resolve ()
                |> function
                    | Ok(value, _) -> value
                    | Error reason -> failwith reason.Message

            let entry path =
                {
                    RelativePath = path
                    Kind = "modify/modify"
                    IsBinary = Some false
                    BaseSha256 = Option.None
                    AccumulatedPath = Option.None
                    IncomingPath = Option.None
                    AccumulatedSha256 = Option.None
                    IncomingSha256 = Option.None
                    Proposed = Some true
                    Accepted = Option.None
                    Analysis =
                        Some
                            { FilePath = path; OriginalHunks = []; ProposedResolution = Some first; ResolutionMethod = ConflictResolutionMethod.ModelSuggested }
                }

            let saved = [ entry "a"; entry "b" ] |> Grace.Shared.Utilities.serialize
            reviewed.Add "a" |> ignore
            files["a"] <- "previous"

            for _ in 1..2 do
                outcomes.Clear()
                Grace.Actors.PromotionSet.restoreProposals outcomes (Grace.Shared.Utilities.deserialize<ConflictEntry list> saved)

                match resolve () with
                | Error reason -> failwith reason.Message
                | Ok(answer, _) -> Assert.That(answer, Is.EqualTo { first with Accepted = Some true })

                Assert.That(outcomes["b"], Is.EqualTo first)

                match proposal with
                | ConflictProposal.Text text -> Assert.That(files["a"], Is.EqualTo text)
                | ConflictProposal.Delete -> Assert.That(files.ContainsKey "a", Is.False)

            for missing in
                [
                    Option.None
                    Some { first with Proposal = System.Text.Json.Serialization.Skippable.Skip }
                    Some { first with Proposal = System.Text.Json.Serialization.Skippable.Include(ConflictProposal.Text null) }
                ] do
                outcomes.Clear()
                missing |> Option.iter (fun value -> outcomes["a"] <- value)

                match resolve () with
                | Error(SavedProposalUnavailable _) -> ()
                | _ -> Assert.Fail("Missing proposal did not block.")

            match proposal with
            | ConflictProposal.Delete -> ()
            | ConflictProposal.Text _ ->
                Grace.Actors.PromotionSet.restoreProposals outcomes (Grace.Shared.Utilities.deserialize<ConflictEntry list> saved)

                let result =
                    Grace.Actors.PromotionSet.resolveProposal Guid.Empty "a" reviewed outcomes files suggest (fun _ ->
                        System.Threading.Tasks.Task.FromResult(Error()))
                    |> Async.AwaitTask
                    |> Async.RunSynchronously

                match result with
                | Error(SavedProposalWriteFailed _) -> ()
                | _ -> Assert.Fail("The save callback declined the write.")

                Assert.That(outcomes["a"].Proposal, Is.EqualTo first.Proposal)
                Assert.That(outcomes["b"], Is.EqualTo first)

            Assert.That(calls, Is.EqualTo 1)

/// Checks both directions of the PromotionSet actor call without starting a silo.
type PromotionSetVisibilitySerializationTests() =
    let assembly = Reflection.Assembly.Load("Grace.Orleans.CodeGen")

    /// Find the generated request by actor method without depending on Orleans' generated method hash.
    let createRequest () =
        assembly.GetTypes()
        |> Array.filter (fun t -> t.Name.StartsWith("Invokable_IPromotionSetActor_", StringComparison.Ordinal))
        |> Array.map (fun t -> Activator.CreateInstance(t) :?> IInvokable)
        |> Array.find (fun request -> request.GetMethodName() = "CreatePromotionSet")

    /// Use the same JSON fallback as the server for both actor message tests.
    let buildProvider () =
        let services = ServiceCollection()

        services.AddSerializer(fun builder ->
            builder.AddAssembly(assembly) |> ignore
            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun t ->
                        not (String.IsNullOrEmpty t.Namespace)
                        && t.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        services.BuildServiceProvider()

    /// Check the whole inspection reply, including the nested proposal and the resolution method.
    [<Test>]
    member _.InspectionPreservesProposedFile() =
        use provider = buildProvider ()
        let serializer = provider.GetRequiredService<Serializer>()
        let copier = provider.GetRequiredService<DeepCopier>()

        for proposal in
            [
                Some(ConflictProposal.Text "λ\r\n")
                Some(ConflictProposal.Text "")
                Some ConflictProposal.Delete
                Option.None
            ] do
            let outcome =
                { ModelResolution = "reason"; Confidence = 0.1; Accepted = Option.None; Proposal = System.Text.Json.Serialization.Skippable.ofOption proposal }

            let analysis = { FilePath = "a"; OriginalHunks = []; ProposedResolution = Some outcome; ResolutionMethod = ConflictResolutionMethod.ModelSuggested }

            let entry =
                {
                    RelativePath = "a"
                    Kind = "modify/modify"
                    IsBinary = Some false
                    BaseSha256 = Option.None
                    AccumulatedPath = Option.None
                    IncomingPath = Option.None
                    AccumulatedSha256 = Option.None
                    IncomingSha256 = Option.None
                    Proposed = Some proposal.IsSome
                    Accepted = Option.None
                    Analysis = Some analysis
                }

            let reply =
                Some
                    {
                        PromotionSetId = Guid.NewGuid()
                        StepId = Guid.NewGuid()
                        Order = 1
                        BlockedCorrelationId = "blocked"
                        Reason = "review"
                        ReportStatus = "Available"
                        TotalCount = 1
                        AvailableCount = 1
                        ReturnedCount = 1
                        Complete = true
                        NextOffset = Option.None
                        Recovery = Option.None
                        Entries = [ entry ]
                    }

            Assert.That(copier.Copy reply, Is.EqualTo reply)
            Assert.That(serializer.Deserialize<ConflictInspection option>(serializer.SerializeToArray(reply)), Is.EqualTo reply)

    /// A default case can survive even when Orleans loses the union tag. Exercise each case independently.
    [<Test>]
    member _.CreatePromotionSetAndDtoPreserveVisibilityAndOwnership() =
        use provider = buildProvider ()
        let serializer = provider.GetRequiredService<Serializer>()
        let copier = provider.GetRequiredService<DeepCopier>()

        /// Exercise the binary path separately from the in-process copy.
        let roundTrip (value: 'T) = serializer.Deserialize<'T>(serializer.SerializeToArray<'T>(value))

        use scope = Assert.EnterMultipleScope()

        for visibility in [ ResourceVisibility.Private; ResourceVisibility.Public ] do
            for ownership in [ ResourceOwnership.RepositoryOwned; ResourceOwnership.ContributorOwned ] do
                use request = createRequest ()
                request.SetArgument(5, visibility)
                request.SetArgument(6, ownership)
                request.SetArgument(8, EventMetadata.New "offline" "contributor")
                let dto = { PromotionSetDto.Default with Visibility = visibility; Ownership = ownership }

                for path, result in [ "copy", copier.Copy request; "binary", roundTrip request ] do
                    Assert.That(result.GetArgument(5), Is.EqualTo(visibility), $"CreatePromotionSet {path} visibility")
                    Assert.That(result.GetArgument(6), Is.EqualTo(ownership), $"CreatePromotionSet {path} ownership")

                for path, result in [ "copy", copier.Copy dto; "binary", roundTrip dto ] do
                    Assert.That(result.Visibility, Is.EqualTo(visibility), $"PromotionSetDto {path} visibility")
                    Assert.That(result.Ownership, Is.EqualTo(ownership), $"PromotionSetDto {path} ownership")

namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Server.Security
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Builder
open Grace.Shared.Services
open Grace.Types.Reference
open Grace.Types.Visibility
open Orleans
open Grace.Shared
open Grace.Types.Common
open Grace.Types.PromotionSet
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Runtime
open Orleans.Serialization
open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Supplies the Orleans identity required by the Branch proxy.
type IFirstBlockedBranchActor =
    inherit IBranchActor
    inherit IGrainBase

/// Supplies the Orleans identity required by the Reference proxy.
type IFirstBlockedReferenceActor =
    inherit IReferenceActor
    inherit IGrainBase

/// Supplies the Orleans identity required by the Artifact proxy.
type IFirstBlockedArtifactActor =
    inherit IArtifactActor
    inherit IGrainBase

/// Supplies the Orleans identity required by the Repository proxy.
type IFirstBlockedRepositoryActor =
    inherit IRepositoryActor
    inherit IGrainBase

/// Supplies Orleans identity for the synthetic notification recipient.
type IStoppingPromotionSet =
    inherit IPromotionSetActor
    inherit IGrainBase

/// Exercises the PromotionSet Get response from event replay through Orleans and API serialization.
type PromotionSetSerializationTests() =

    /// Capture permitted writes at the actor interface. No command runs and the reply exists only in this test.
    let checkWriteDispatch manualApply =
        let owner, organization, repo, receiving, id = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let pointer = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }

        let stored =
            { PromotionSetDto.Default with
                OwnerId = owner
                OrganizationId = organization
                RepositoryId = repo
                TargetBranchId = receiving
                PromotionSetId = id
                Status = if manualApply then PromotionSetStatus.Ready else PromotionSetStatus.Blocked
            }

        let promotion =
            { ReferenceDto.Default with
                RepositoryId = repo
                BranchId = pointer.BranchId
                ReferenceId = pointer.ReferenceId
                DirectoryId = pointer.DirectoryVersionId
                ReferenceType = ReferenceType.Promotion
                Visibility = ResourceVisibility.Public
            }

        let source = { Grace.Types.Branch.BranchDto.Default with RepositoryId = repo; BranchId = pointer.BranchId; Visibility = ResourceVisibility.Public }
        let calls = ResizeArray<string>()
        let dispatched = ResizeArray<PromotionSetCommand * EventMetadata>()
        let reply = Guid.NewGuid().ToString()

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                let key = unbox<Guid> key
                let grainId = GrainId.Create(kind.Name, string key)
                let turns = SimulatedGrainTurns(string grainId, TimeSpan.FromSeconds 5.)

                if kind = typeof<IPromotionSetActor> && key = id then
                    box (
                        ActorTestHarness.turnGated<IStoppingPromotionSet> turns grainId
                        <| ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo args ->
                            calls.Add methodInfo.Name

                            match methodInfo.Name with
                            | "Get"
                            | "GetForOperation" -> box (Task.FromResult stored)
                            | "Handle"
                            | "Apply"
                            | "Recompute" ->
                                let command =
                                    match methodInfo.Name with
                                    | "Apply" -> PromotionSetCommand.Apply([], unbox<UserId option> args[0])
                                    | "Recompute" -> PromotionSetCommand.RecomputeStepsIfStale(unbox args[0])
                                    | _ -> unbox args[0]

                                let metadata = unbox<EventMetadata> args[1]
                                dispatched.Add((command, metadata))
                                box (Task.FromResult<GraceResult<string>>(Ok(GraceReturnValue.Create reply metadata.CorrelationId)))
                            | name -> failwith name)
                    )
                elif kind = typeof<IReferenceActor> && key = pointer.ReferenceId then
                    box (
                        ActorTestHarness.turnGated<IFirstBlockedReferenceActor> turns grainId
                        <| ActorTestHarness.dispatchProxy<IReferenceActor>(fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then
                                failwith methodInfo.Name

                            calls.Add "Promotion"
                            box (Task.FromResult promotion))
                    )
                elif kind = typeof<IBranchActor> && key = pointer.BranchId then
                    box (
                        ActorTestHarness.turnGated<IFirstBlockedBranchActor> turns grainId
                        <| ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then
                                failwith methodInfo.Name

                            calls.Add "Source"
                            box (Task.FromResult source))
                    )
                else
                    failwith $"Unexpected grain {kind.Name} {key}")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let branch = Grace.Types.Authorization.Resource.Branch(owner, organization, repo, receiving)

                let evaluator =
                    ActorTestHarness.dispatchProxy<IGracePermissionEvaluator>(fun methodInfo args ->
                        if methodInfo.Name <> "CheckAsync" then
                            failwith methodInfo.Name

                        let decision =
                            match unbox<Grace.Types.Authorization.Operation> args[2], unbox<Grace.Types.Authorization.Resource> args[3] with
                            | Grace.Types.Authorization.Operation.BranchWrite, resource when resource = branch ->
                                calls.Add "BranchWrite"
                                Grace.Types.Authorization.Allowed "receiving Branch"
                            | _ -> Grace.Types.Authorization.Denied "no other permission"

                        box (Task.FromResult(Decided decision)))

                use services =
                    ServiceCollection()
                        .AddGiraffe()
                        .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                        .AddSingleton<IGracePermissionEvaluator>(evaluator)
                        .BuildServiceProvider()

                let step = Guid.NewGuid()
                let decision = { FilePath = "file"; Accepted = true; OverrideContentArtifactId = Option.None; SelectedVersion = Serialization.Skippable.Skip }

                let cases: (string * HttpHandler * Parameters.PromotionSet.PromotionSetParameters * PromotionSetCommand * string list) list =
                    [
                        "update-input-promotions",
                        Grace.Server.PromotionSet.UpdateInputPromotions,
                        Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters(PromotionPointers = [ pointer ]),
                        PromotionSetCommand.UpdateInputPromotions [ pointer ],
                        [ "Get"; "BranchWrite"; "Promotion"; "Source"; "Handle" ]
                        "recompute",
                        Grace.Server.PromotionSet.Recompute,
                        Parameters.PromotionSet.RecomputePromotionSetParameters(Reason = "review"),
                        PromotionSetCommand.RecomputeStepsIfStale(Some "review"),
                        [ "GetForOperation"; "BranchWrite"; "Recompute" ]
                        $"{id}/resolve-conflicts",
                        Grace.Server.PromotionSet.ResolveConflicts id,
                        Parameters.PromotionSet.ResolvePromotionSetConflictsParameters(
                            StepId = string step,
                            BlockedCorrelationId = "blocked",
                            Decisions = [ decision ]
                        ),
                        PromotionSetCommand.ResolveConflicts(step, "blocked", [ decision ]),
                        [ "Get"; "BranchWrite"; "Handle" ]
                        "delete",
                        Grace.Server.PromotionSet.Delete,
                        Parameters.PromotionSet.DeletePromotionSetParameters(DeleteReason = "obsolete"),
                        PromotionSetCommand.DeleteLogical(false, DeleteReason "obsolete"),
                        [ "Get"; "BranchWrite"; "Handle" ]
                    ]

                let selected =
                    if manualApply then
                        [
                            "apply",
                            Grace.Server.PromotionSet.Apply,
                            (Parameters.PromotionSet.ApplyPromotionSetParameters() :> Parameters.PromotionSet.PromotionSetParameters),
                            PromotionSetCommand.Apply([], Some(UserId "reviewer")),
                            [ "GetForOperation"; "BranchWrite"; "Apply" ]
                        ]
                    else
                        cases

                for path, handler, parameters, expected, order in selected do
                    calls.Clear()
                    dispatched.Clear()
                    use activity = new Diagnostics.Activity("write")
                    activity.Start() |> ignore
                    let context = DefaultHttpContext()
                    context.RequestServices <- services

                    context.User <-
                        Security.Claims.ClaimsPrincipal(Security.Claims.ClaimsIdentity([ Security.Claims.Claim("grace_user_id", "reviewer") ], "test"))

                    context.Request.Method <- "POST"
                    context.Request.Path <- PathString("/promotion-set/" + path)
                    context.Request.ContentType <- "application/json"
                    let correlation = if manualApply then Guid.NewGuid().ToString("N") else path
                    context.Items[Constants.CorrelationId] <- correlation

                    context.Items[nameof GraceIds] <-
                        { GraceIds.Default with
                            OwnerId = owner
                            OrganizationId = organization
                            RepositoryId = repo
                            BranchId = pointer.BranchId
                            OwnerIdString = string owner
                            OrganizationIdString = string organization
                            RepositoryIdString = string repo
                            BranchIdString = string pointer.BranchId
                            CorrelationId = correlation
                        }

                    parameters.PromotionSetId <- string id
                    use input = new IO.MemoryStream(JsonSerializer.SerializeToUtf8Bytes(parameters, parameters.GetType(), Constants.JsonSerializerOptions))
                    use output = new IO.MemoryStream()
                    context.Request.Body <- input
                    context.Response.Body <- output
                    let! _ = handler earlyReturn context
                    Assert.That(context.Response.StatusCode, Is.EqualTo 200, path)
                    Assert.That(List.ofSeq calls, Is.EqualTo order, $"{path} called {List.ofSeq calls}, expected {order}")
                    let command, metadata = Seq.exactlyOne dispatched
                    Assert.That(command, Is.EqualTo expected, path)
                    Assert.That(metadata.CorrelationId, Is.EqualTo correlation)
                    let result = JsonSerializer.Deserialize<GraceReturnValue<string>>(output.ToArray(), Constants.JsonSerializerOptions)
                    Assert.That(result.ReturnValue, Is.EqualTo reply, path)
                    Assert.That(result.CorrelationId, Is.EqualTo correlation)
            })

    /// Check input updates, recomputation, conflict resolution and deletion.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReceivingBranchWriterDispatchesPromotionSetCommands() = checkWriteDispatch false

    /// Manual Apply must forward the caller to the dedicated actor method exactly once.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReceivingBranchWriterDispatchesManualApply() = checkWriteDispatch true

    /// Exercise the HTTP handlers against a replayed creation event. The actor double has no command implementation.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PromotionSetHandlersCheckStoredScopeAfterVisibility() =
        let owner, organization, repo, receiving, id = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let otherRepo, otherBranch = Guid.NewGuid(), Guid.NewGuid()

        let created: PromotionSetEvent =
            {
                Event = Created(id, owner, organization, repo, receiving, ResourceVisibility.Public, ResourceOwnership.RepositoryOwned, Option.None)
                Metadata = EventMetadata.New "stored" "author"
            }

        let stored = PromotionSetDto.UpdateDto created PromotionSetDto.Default

        let hidden =
            { stored with Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned; CreatorUserId = Some(UserId "author") }

        let mutable current = stored
        let calls = ResizeArray<string>()

        let actor =
            ActorTestHarness.turnGated<IStoppingPromotionSet>
                (SimulatedGrainTurns("permissions", TimeSpan.FromSeconds 5.))
                (GrainId.Create("promotionset", string id))
            <| ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo _ ->
                calls.Add methodInfo.Name

                match methodInfo.Name with
                | "Get"
                | "GetForOperation" -> box (Task.FromResult current)
                | "GetEvents" -> box (Task.FromResult([| created |] :> Collections.Generic.IReadOnlyList<PromotionSetEvent>))
                | name -> failwith $"Unexpected command or inspection: {name}")

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IApprovalPoliciesActor> && unbox<Guid> key = repo then
                    box (
                        ActorTestHarness.dispatchProxy<IApprovalPoliciesActor>(fun methodInfo _ ->
                            calls.Add methodInfo.Name

                            if methodInfo.Name <> "GetAll" then
                                failwith methodInfo.Name

                            box (Task.FromResult Array.empty<Grace.Types.Webhooks.ApprovalPolicy>))
                    )
                elif kind = typeof<IPromotionSetActor> && unbox<Guid> key = id then
                    box actor
                else
                    failwith $"Unexpected grain {kind.Name} {key}")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let repository = Grace.Types.Authorization.Resource.Repository(owner, organization, repo)
                let branch = Grace.Types.Authorization.Resource.Branch(owner, organization, repo, receiving)
                let read = Grace.Types.Authorization.Operation.RepositoryRead, repository
                let write = Grace.Types.Authorization.Operation.BranchWrite, branch
                let admin = Grace.Types.Authorization.Operation.RepositoryAdmin, repository
                let checks = ResizeArray<Grace.Types.Authorization.Operation * Grace.Types.Authorization.Resource>()
                let mutable reader = false

                let evaluator =
                    ActorTestHarness.dispatchProxy<IGracePermissionEvaluator>(fun methodInfo args ->
                        if methodInfo.Name <> "CheckAsync" then
                            failwith methodInfo.Name

                        let check = unbox args[2], unbox args[3]
                        checks.Add check

                        let decision =
                            if reader && check = read then
                                Grace.Types.Authorization.Allowed "reader"
                            else
                                Grace.Types.Authorization.Denied "no grant"

                        box (Task.FromResult(Decided decision)))

                use services =
                    ServiceCollection()
                        .AddGiraffe()
                        .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                        .AddSingleton<IGracePermissionEvaluator>(evaluator)
                        .BuildServiceProvider()

                /// Supply different request identifiers so a permission check on request data cannot pass unnoticed.
                let invoke path (handler: HttpHandler) (parameters: Parameters.PromotionSet.PromotionSetParameters) requestedRepo expected =
                    task {
                        calls.Clear()
                        checks.Clear()
                        use activity = new Diagnostics.Activity("permissions")
                        activity.Start() |> ignore
                        let context = DefaultHttpContext()
                        context.RequestServices <- services

                        context.User <-
                            Security.Claims.ClaimsPrincipal(Security.Claims.ClaimsIdentity([ Security.Claims.Claim("grace_user_id", "reviewer") ], "test"))

                        context.Request.Method <- "POST"
                        context.Request.Path <- PathString("/promotion-set/" + path)
                        context.Request.ContentType <- "application/json"
                        context.Items[Constants.CorrelationId] <- "permissions"

                        context.Items[nameof GraceIds] <-
                            { GraceIds.Default with
                                OwnerId = owner
                                OrganizationId = organization
                                RepositoryId = requestedRepo
                                BranchId = otherBranch
                                OwnerIdString = string owner
                                OrganizationIdString = string organization
                                RepositoryIdString = string requestedRepo
                                BranchIdString = string otherBranch
                                CorrelationId = "permissions"
                            }

                        parameters.PromotionSetId <- string id
                        parameters.RepositoryId <- string otherRepo
                        use input = new IO.MemoryStream(JsonSerializer.SerializeToUtf8Bytes(parameters, parameters.GetType(), Constants.JsonSerializerOptions))
                        use output = new IO.MemoryStream()
                        context.Request.Body <- input
                        context.Response.Body <- output
                        let! _ = handler earlyReturn context
                        Assert.That(context.Response.StatusCode, Is.EqualTo(expected: int), path)
                        return Text.Encoding.UTF8.GetString(output.ToArray())
                    }

                /// Compare the whole response except for the time each request completed.
                let stableBody (body: string) =
                    let json = Nodes.JsonNode.Parse(body).AsObject()
                    json.Remove("EventTime") |> ignore
                    json.ToJsonString()

                let pointer = { BranchId = otherBranch; ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
                let decision = { FilePath = "file"; Accepted = true; OverrideContentArtifactId = Option.None; SelectedVersion = Serialization.Skippable.Skip }

                let routes: (string * HttpHandler * Parameters.PromotionSet.PromotionSetParameters) list =
                    [
                        "get", Grace.Server.PromotionSet.Get, Parameters.PromotionSet.GetPromotionSetParameters()
                        "get-events", Grace.Server.PromotionSet.GetEvents, Parameters.PromotionSet.GetPromotionSetEventsParameters()
                        "update-input-promotions",
                        Grace.Server.PromotionSet.UpdateInputPromotions,
                        Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters(PromotionPointers = [ pointer ])
                        "recompute", Grace.Server.PromotionSet.Recompute, Parameters.PromotionSet.RecomputePromotionSetParameters()
                        "apply", Grace.Server.PromotionSet.Apply, Parameters.PromotionSet.ApplyPromotionSetParameters()
                        $"{id}/resolve-conflicts",
                        Grace.Server.PromotionSet.ResolveConflicts id,
                        Parameters.PromotionSet.ResolvePromotionSetConflictsParameters(
                            StepId = string (Guid.NewGuid()),
                            BlockedCorrelationId = "blocked",
                            Decisions = [ decision ]
                        )
                        "delete", Grace.Server.PromotionSet.Delete, Parameters.PromotionSet.DeletePromotionSetParameters()
                    ]

                for path, handler, parameters in routes do
                    let isRead = path = "get" || path = "get-events"
                    let lookup = if path = "apply" || path = "recompute" then "GetForOperation" else "Get"
                    let missingStatus = if isRead then 200 else 400
                    let request = invoke path handler parameters
                    current <- stored
                    reader <- false
                    let! refused = request repo 403
                    Assert.That(JsonSerializer.Deserialize<string>(refused), Is.EqualTo "Forbidden.", path)
                    Assert.That(checks.ToArray(), Is.EqualTo [| admin; (if isRead then read else write) |], path)
                    Assert.That(calls.ToArray(), Is.EqualTo [| lookup |], path)

                    reader <- true
                    current <- PromotionSetDto.Default
                    let! missing = request repo missingStatus
                    Assert.That(checks, Is.Empty, path)
                    let! missingElsewhere = request otherRepo missingStatus
                    current <- hidden
                    let! invisible = request repo missingStatus
                    Assert.That(stableBody invisible, Is.EqualTo(stableBody missing), path)
                    Assert.That(checks.ToArray(), Is.EqualTo [| admin |], path)
                    Assert.That(calls.ToArray(), Is.EqualTo [| lookup |], path)
                    current <- stored
                    let! mismatch = request otherRepo missingStatus
                    Assert.That(stableBody mismatch, Is.EqualTo(stableBody missingElsewhere), path)
                    Assert.That(checks, Is.Empty, path)
                    Assert.That(calls.ToArray(), Is.EqualTo [| lookup |], path)

                    if isRead then
                        let! body = request repo 200
                        Assert.That(checks.ToArray(), Is.EqualTo [| admin; read |], path)

                        if path = "get" then
                            let result = JsonSerializer.Deserialize<GraceReturnValue<PromotionSetDto>>(body, Constants.JsonSerializerOptions)
                            Assert.That(result.ReturnValue.PromotionSetId, Is.EqualTo id)
                            Assert.That(result.ReturnValue.TargetBranchId, Is.EqualTo receiving)
                            Assert.That(calls.ToArray(), Is.EqualTo [| "Get"; "GetAll" |])
                        else
                            let result = JsonSerializer.Deserialize<GraceReturnValue<PromotionSetEvent array>>(body, Constants.JsonSerializerOptions)
                            Assert.That(result.ReturnValue |> Array.map _.Event, Is.EqualTo [| created.Event |])
                            Assert.That(calls.ToArray(), Is.EqualTo [| "Get"; "GetEvents" |])
            })

    /// A remote silo can stop accepting work while this subscriber still processes deliveries.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.StoppingRecomputeLeavesDeliveryUnsettled() =
        let id, repo = Guid.NewGuid(), Guid.NewGuid()
        let mutable calls = 0

        let actor =
            ActorTestHarness.turnGated<IStoppingPromotionSet>
                (SimulatedGrainTurns("stopping", TimeSpan.FromSeconds 5.))
                (GrainId.Create("promotionset", string id))
            <| ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo _ ->
                match methodInfo.Name with
                | "Exists" -> box (Task.FromResult true)
                | "Recompute" ->
                    calls <- calls + 1
                    box (Task.FromResult<GraceResult<string>>(Error(GraceError.Create "Grace Server is stopping." "delivery")))
                | name -> failwith name)

        let factory = ActorTestHarness.grainFactory (fun _ _ -> box actor)

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let settlements = ResizeArray<string>()

                let record name _ =
                    settlements.Add name
                    Task.CompletedTask

                let dependencies: Grace.Server.Notification.Subscriber.GraceEventSettlementDependencies =
                    {
                        Parse =
                            fun _ ->
                                Ok(
                                    Grace.Types.Events.GraceEvent.PromotionSetEvent
                                        { Event = RecomputeStarted Guid.Empty; Metadata = EventMetadata.New "delivery" "tester" }
                                )
                        Handle = fun _ _ -> Grace.Server.Notification.Subscriber.triggerPromotionSetRecompute repo id "PromotionSet enqueued." "delivery"
                        Complete = record "complete"
                        Abandon = record "abandon"
                        DeadLetter = fun _ _ -> record "dead letter"
                    }

                do!
                    Grace.Server.Notification.Subscriber.processGraceEventWith
                        dependencies
                        { MessageId = "message"; CorrelationId = "delivery"; DeliveryCount = 1 }
                        (BinaryData.FromString("{}"))
                        CancellationToken.None

                Assert.That(calls, Is.EqualTo 1)
                Assert.That(settlements, Is.Empty, "A shutdown refusal must not consume the queued request.")
            }
            :> Task)

    /// A blocked event must identify the reviewed step and file after JSON serialization.
    [<Test>]
    member _.RejectedProposalRoundTripsInBlockedEvent() =
        let stepId = Guid.NewGuid()
        let path = "src/Grüße.fs"
        let blocked = PromotionSetEventType.Blocked(ProposalRejected(stepId, path), Option.None)
        let json = System.Text.Json.JsonSerializer.Serialize(blocked, Constants.JsonSerializerOptions)
        let restored = System.Text.Json.JsonSerializer.Deserialize<PromotionSetEventType>(json, Constants.JsonSerializerOptions)
        Assert.That(restored, Is.EqualTo(blocked))

    /// Serialize fabricated command and query responses without dispatching a request or starting a server.
    [<Test>]
    member _.RejectedProposalInHttpErrorAndBlockedDto() =
        task {
            use activity = new System.Diagnostics.Activity("presentation")
            activity.Start() |> ignore

            use services =
                ServiceCollection().AddSingleton<Giraffe.Json.ISerializer>(Giraffe.Json.Serializer(Constants.JsonSerializerOptions)).BuildServiceProvider()

            let stepId = Guid.NewGuid()
            let path = "src/[review] 100%25/Grüße.fs"
            let reason = ProposalRejected(stepId, path)
            let correlation = "review-response"

            /// Capture the Giraffe result in memory with the same JSON options as Grace.Server.
            let capture status body =
                task {
                    use stream = new System.IO.MemoryStream()
                    let context = Microsoft.AspNetCore.Http.DefaultHttpContext()
                    context.RequestServices <- services
                    context.Items[Constants.CorrelationId] <- correlation
                    context.Response.Body <- stream
                    let! _ = Grace.Server.Services.returnResult status body context
                    Assert.That(context.Response.StatusCode, Is.EqualTo status)
                    return System.Text.Encoding.UTF8.GetString(stream.ToArray())
                }

            let! failure = capture 400 (GraceError.Create reason.Message correlation)
            let error = JsonSerializer.Deserialize<GraceError>(failure, Constants.JsonSerializerOptions)
            Assert.That(error.CorrelationId, Is.EqualTo correlation)
            Assert.That(error.Error, Does.Contain(path).And.Contain(string stepId).And.Contain("rejected"))

            let dto =
                { PromotionSetDto.Default with
                    Status = PromotionSetStatus.Blocked
                    StepsComputationStatus = StepsComputationStatus.ComputeFailed
                    StepsComputationError = Some reason.Message
                }

            let! success = capture 200 (GraceReturnValue.Create dto correlation)
            let result = JsonSerializer.Deserialize<GraceReturnValue<PromotionSetDto>>(success, Constants.JsonSerializerOptions)
            Assert.That(result.ReturnValue.Status, Is.EqualTo PromotionSetStatus.Blocked)
            Assert.That(result.ReturnValue.StepsComputationError, Is.EqualTo(Some error.Error))
        }

    /// Replacing the inputs clears computed roots from Get while GetEvents keeps the previous computation.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReplayKeepsSupersededRootsInHistoryAndProjectsOnlyReplacementSteps() =
        let factory = ActorTestHarness.grainFactory (fun _ _ -> failwith "Replay should not call another grain.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let id = Guid.NewGuid()
                let p = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
                let q = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
                let events = ResizeArray<PromotionSetEvent>()

                /// Each command has its own correlation ID.
                let append correlationId event = events.Add({ Event = event; Metadata = EventMetadata.New correlationId "tester" })

                /// Reload a separate copy of the saved history for each activation.
                let activate () =
                    task {
                        let state =
                            ActorTestHarness.toCosmosGrainDocument events
                            |> ActorTestHarness.fromCosmosGrainDocument<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>

                        let storage =
                            ActorTestHarness.dispatchProxy<IPersistentState<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>>
                                (fun methodInfo _ ->
                                    match methodInfo.Name with
                                    | "get_RecordExists" -> box true
                                    | "get_State" -> box state
                                    | name -> failwith $"Unexpected storage call {name}.")

                        let actor = Grace.Actors.PromotionSet.PromotionSetActor(storage)
                        ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string id)) factory ignore
                        do! actor.OnActivateAsync CancellationToken.None
                        return actor :> IPromotionSetActor
                    }

                append
                    "create"
                    (Created(
                        id,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        ResourceVisibility.Private,
                        ResourceOwnership.ContributorOwned,
                        Option.None
                    ))

                append "first" (InputPromotionsUpdated [ p ])
                let! original = activate ()
                let! initial = original.Get "initial"

                let computed =
                    { List.exactlyOne initial.Steps with
                        OriginalBasePromotionReferenceId = Guid.NewGuid()
                        OriginalBaseDirectoryVersionId = Guid.NewGuid()
                        ComputedAgainstBaseDirectoryVersionId = Guid.NewGuid()
                        AppliedDirectoryVersionId = Guid.NewGuid()
                    }

                append "compute" (StepsUpdated([ computed ], Guid.NewGuid()))
                append "replace" (InputPromotionsUpdated [ p; q ])

                /// Check the history and the current projection independently on each restart.
                let replay () =
                    task {
                        let! actor = activate ()
                        let! current = actor.Get "current"
                        let! history = actor.GetEvents "history"
                        Assert.That(history.Count, Is.EqualTo(events.Count))

                        for index in 0 .. events.Count - 1 do
                            Assert.That(history[index].Event, Is.EqualTo(events[index].Event), $"Event {index}")
                            Assert.That(history[index].Metadata.CorrelationId, Is.EqualTo(events[index].Metadata.CorrelationId))

                        Assert.That(current.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.NotComputed))
                        Assert.That(current.ComputedAgainstParentTerminalPromotionReferenceId.IsNone, Is.True)

                        Assert.That(current.Steps |> List.map (fun step -> step.Order, step.OriginalPromotion), Is.EqualTo([ 0, p; 1, q ]))

                        for step in current.Steps do
                            Assert.That(step.StepId, Is.Not.EqualTo(Guid.Empty))
                            Assert.That(step.StepId, Is.Not.EqualTo(computed.StepId))
                            Assert.That(step.OriginalBasePromotionReferenceId, Is.EqualTo(Guid.Empty))
                            Assert.That(step.OriginalBaseDirectoryVersionId, Is.EqualTo(Guid.Empty))
                            Assert.That(step.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo(Guid.Empty))
                            Assert.That(step.AppliedDirectoryVersionId, Is.EqualTo(Guid.Empty))

                        return current.Steps |> List.map (fun step -> step.StepId)
                    }

                let! first = replay ()
                let! second = replay ()
                Assert.That(first, Is.Unique)
                Assert.That(second, Is.EqualTo(first))
            })

    /// A blocked recomputation retains the previous steps and adds a failure reason.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GetPreservesPromotionIdentitiesAndComputationResult(blocked: bool) =
        let factory = ActorTestHarness.grainFactory (fun _ _ -> failwith "Get should not call another grain.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let id = Guid.NewGuid()
                let terminal = Guid.NewGuid()
                let pointer = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }

                let step =
                    {
                        StepId = Guid.NewGuid()
                        Order = 0
                        OriginalPromotion = pointer
                        OriginalBasePromotionReferenceId = Guid.NewGuid()
                        OriginalBaseDirectoryVersionId = Guid.NewGuid()
                        ComputedAgainstBaseDirectoryVersionId = Guid.NewGuid()
                        AppliedDirectoryVersionId = Guid.NewGuid()
                        ConflictSummaryArtifactId = Option.None
                        ConflictStatus = NoConflicts
                    }

                let events = ResizeArray<PromotionSetEvent>()
                let append event = events.Add({ Event = event; Metadata = EventMetadata.New "get" "tester" })

                append (
                    Created(
                        id,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Grace.Types.Visibility.ResourceVisibility.Private,
                        Grace.Types.Visibility.ResourceOwnership.ContributorOwned,
                        Option.None
                    )
                )

                append (InputPromotionsUpdated [ pointer ])
                append (StepsUpdated([ step ], terminal))

                let report = Guid.NewGuid()

                // Every case, so a reason that loses its step or numbers in the stored grain document fails here.
                let reasons =
                    [
                        BinaryConflictRequiresOverrideContent
                        BinaryConflictRequiresManualOverride
                        ConflictsNotAllowedByPolicy step.StepId
                        ModelResolutionFailed step.StepId
                        ModelApiKeyEnvVarMissing step.StepId
                        ModelInputTooLong(step.StepId, 2)
                        StoredVersionRequired step.StepId
                        ModelResolutionReturnedNoContent step.StepId
                        ModelResolutionReturnedNoProposal step.StepId
                        SavedProposalUnavailable step.StepId
                        SavedProposalWriteFailed step.StepId
                        ProposalRejected(step.StepId, "src/reviewed.fs")
                        ConfidenceBelowThreshold(step.StepId, 0.25, 0.9)
                    ]

                if blocked then
                    append (RecomputeStarted(Guid.NewGuid()))

                    for reason in reasons do
                        let artifact =
                            if reason = BinaryConflictRequiresManualOverride then
                                Option.None
                            else
                                Some report

                        append (PromotionSetEventType.Blocked(reason, artifact))

                // Load a history written before Blocked details were stored.
                let stored =
                    ActorTestHarness.toCosmosGrainDocument events
                    |> ActorTestHarness.fromCosmosGrainDocument<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>

                // A binary failure can occur on a different step from the last successful computation.
                let failedStep = Guid.NewGuid()

                let paths = [ "images/private.png"; "src/private.fs" ]

                if blocked then
                    stored[5] <-
                        { stored[5] with
                            BlockedDetails =
                                System.Text.Json.Serialization.Skippable.ofOption (
                                    Some
                                        {
                                            StepId = failedStep
                                            Paths = paths
                                            TotalCount = paths.Length
                                            Inputs = System.Text.Json.Serialization.Skippable.Skip
                                        }
                                )
                        }

                let state =
                    ActorTestHarness.toCosmosGrainDocument stored
                    |> ActorTestHarness.fromCosmosGrainDocument<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>

                let storage =
                    ActorTestHarness.dispatchProxy<IPersistentState<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>>(fun methodInfo _ ->
                        match methodInfo.Name with
                        | "get_RecordExists" -> box true
                        | "get_State" -> box state
                        | name -> failwith $"Unexpected storage call {name}.")

                let actor = Grace.Actors.PromotionSet.PromotionSetActor(storage)
                ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string id)) factory ignore
                do! actor.OnActivateAsync CancellationToken.None
                let! dto = (actor :> IPromotionSetActor).Get "get"
                Assert.That(dto.PromotionSetId, Is.EqualTo(id))
                Assert.That(dto.Steps, Is.EqualTo([ step ]))
                Assert.That(dto.Status, Is.EqualTo(if blocked then PromotionSetStatus.Blocked else Ready))
                Assert.That(dto.StepsComputationStatus, Is.EqualTo(if blocked then ComputeFailed else Computed))

                if blocked then
                    let! history = (actor :> IPromotionSetActor).GetEvents "get"
                    Assert.That(history.Count, Is.EqualTo(events.Count))

                    for index in 0 .. events.Count - 1 do
                        Assert.That(history[index].Event, Is.EqualTo(events[index].Event))

                    let published = Grace.Types.Events.GraceEvent.PromotionSetEvent history[5]

                    let envelope =
                        Grace.Server.EventingPublisher.tryCreateEnvelopeWithCurrentVisibility (Some true) published
                        |> Option.get

                    Assert.That(envelope.DataJson, Is.EqualTo(Grace.Shared.Utilities.serialize events[5]))

                    Assert.That(
                        Grace.Server.EventingPublisher.tryCreateEnvelopeWithCurrentVisibility (Some false) published,
                        Is.EqualTo(Option.None: Grace.Types.Automation.AutomationEventEnvelope option)
                    )

                    let details =
                        state[5].BlockedDetails
                        |> System.Text.Json.Serialization.Skippable.toOption
                        |> Option.get

                    Assert.That(details.StepId, Is.EqualTo(failedStep))
                    Assert.That(details.Paths, Is.EqualTo(paths))

                    // The DTO shows the last Blocked reason as its sentence, with no file path or provider text to carry.
                    Assert.That(dto.StepsComputationError, Is.EqualTo(Some $"Conflict confidence 0.25 is below threshold 0.90 at step {step.StepId}."))

                use services = CounterOrleansSerialization.productionServices ()
                let copier = services.GetRequiredService<DeepCopier>()
                let wire = CounterOrleansSerialization.roundTrip services dto

                for path, result in [ "copy", copier.Copy dto; "wire", wire ] do
                    Assert.That(result, Is.EqualTo(dto), path)
                    let json = JsonSerializer.Serialize(GraceReturnValue.Create result "get", Constants.JsonSerializerOptions)
                    let response = JsonSerializer.Deserialize<GraceReturnValue<PromotionSetDto>>(json, Constants.JsonSerializerOptions)
                    Assert.That(response.ReturnValue, Is.EqualTo(dto), path)
            })

    /// Start with only Created. The actor must write its first failed computation before any StepsUpdated.
    [<TestCase("binary");
      TestCase("moved");
      TestCase("clean");
      TestCase("same-content");
      TestCase("new-reference");
      TestCase("changed-content");
      TestCase("three");
      TestCase("nested");
      TestCase("metadata-error");
      TestCase("upload-error");
      TestCase("mixed");
      TestCase("count");
      TestCase("escaped");
      TestCase("oversized");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FirstBlockedCalculation(scenario: string) =
        let paths =
            match scenario with
            | "three"
            | "count" -> [ for i in 1..107 -> sprintf "private.%03d" i ]
            | "escaped" -> [ for i in 1..40 -> sprintf "private.%03d-%s" i (String.replicate 80 "文&") ]
            | "oversized" -> [ "private." + String.replicate 17000 "x" ]
            | "mixed" -> [ "private.bin"; "private.txt" ]
            | "nested" -> [ "nested/private.bin" ]
            | _ -> [ "private.bin" ]

        let id, repo, target = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let promotion () =
            { ReferenceDto.Default with
                RepositoryId = repo
                ReferenceId = Guid.NewGuid()
                DirectoryId = Guid.NewGuid()
                BranchId = Guid.NewGuid()
                ReferenceType = ReferenceType.Promotion
            }

        let original, receiving = promotion (), promotion ()
        let mutable failRepository = false
        let mutable failStep = false
        let mutable terminal = receiving
        let equivalentRoot = Guid.NewGuid()

        let input = { promotion () with Links = [ ReferenceLinkType.BasedOn original.ReferenceId ] }

        let pointer: PromotionPointer = { BranchId = input.BranchId; ReferenceId = input.ReferenceId; DirectoryVersionId = input.DirectoryId }

        let basedOn (parent: ReferenceDto) = { promotion () with Links = [ ReferenceLinkType.BasedOn parent.ReferenceId ] }

        let first = basedOn receiving
        let second = basedOn first
        let toPointer (r: ReferenceDto) : PromotionPointer = { BranchId = r.BranchId; ReferenceId = r.ReferenceId; DirectoryVersionId = r.DirectoryId }

        let pointers =
            if scenario = "three" then
                [ toPointer first; toPointer second; pointer ]
            else
                [ pointer ]

        let mutable reads = 0
        let mutable unavailable = false
        let mutable inspectOnly = false
        let mutable recursiveReads = 0
        // Both read paths must see the same nested snapshot, including the later collision.
        let mutable nestedPaths = paths

        let childIds =
            [ original; receiving; input ]
            |> List.map (fun r -> r.DirectoryId, Guid.NewGuid())
            |> Map.ofList

        let mutable reportMetadata: Grace.Types.Artifact.ArtifactMetadata option = Option.None
        let mutable active = Unchecked.defaultof<IPromotionSetActor>
        let mutable reports = 0

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                let key = unbox<Guid> key
                let grainId = GrainId.Create(kind.Name, string key)
                let turns = SimulatedGrainTurns(string grainId, TimeSpan.FromSeconds 5.)

                if kind = typeof<IApprovalPoliciesActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IApprovalPoliciesActor>(fun methodInfo _ ->
                            if methodInfo.Name <> "GetAll" then
                                failwith methodInfo.Name

                            box (Task.FromResult Array.empty<Grace.Types.Webhooks.ApprovalPolicy>))
                    )
                elif kind = typeof<IPromotionSetActor> && key = id then
                    box active
                elif kind = typeof<IBranchActor> then
                    box (
                        ActorTestHarness.turnGated<IFirstBlockedBranchActor> turns grainId
                        <| ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                            if methodInfo.Name = "GetLatestPromotion" then
                                box (Task.FromResult ReferenceDto.Default)
                            else
                                box (Task.FromResult { Grace.Types.Branch.BranchDto.Default with BasedOn = terminal }))
                    )
                elif kind = typeof<IRepositoryActor> then
                    box (
                        ActorTestHarness.turnGated<IFirstBlockedRepositoryActor> turns grainId
                        <| ActorTestHarness.dispatchProxy<IRepositoryActor>(fun _ _ ->
                            if failRepository then
                                failwith "private repository detail"

                            box (Task.FromResult { Grace.Types.Repository.RepositoryDto.Default with ObjectStorageProvider = ObjectStorageProvider.Unknown }))
                    )
                elif kind = typeof<IReferenceActor> then
                    box (
                        ActorTestHarness.turnGated<IFirstBlockedReferenceActor> turns grainId
                        <| ActorTestHarness.dispatchProxy<IReferenceActor>(fun _ _ ->
                            if failStep && key = input.ReferenceId then
                                failwith "private step detail"

                            box (
                                Task.FromResult(
                                    [ input; original; first; second; receiving ]
                                    |> List.find (fun r -> r.ReferenceId = key)
                                )
                            ))
                    )
                elif kind = typeof<IDirectoryVersionActor> then
                    let directory = DirectoryVersion(RepositoryId = repo, DirectoryVersionId = key, RelativePath = Grace.Shared.Constants.RootDirectoryPath)

                    let parent =
                        childIds
                        |> Map.tryPick (fun parent child -> if child = key then Some parent else Option.None)

                    let root = defaultArg parent key

                    let hash =
                        String.replicate
                            64
                            (if root = original.DirectoryId then "a"
                             elif key = first.DirectoryId then "d"
                             elif key = second.DirectoryId then "e"
                             elif root = receiving.DirectoryId || root = equivalentRoot then "b"
                             else "c")

                    let add path binary =
                        directory.Files.Add(FileVersion(RelativePath = path, IsBinary = binary, Sha256Hash = hash, Blake3Hash = hash, Size = 1L))

                    for path in List.rev paths do
                        add path (path <> "private.txt")

                    if scenario = "nested" then
                        if parent.IsNone then
                            directory.Files.Clear()
                            directory.Directories.Add childIds[key]
                        else
                            directory.RelativePath <- "nested"
                            directory.Files.Clear()

                            for path in nestedPaths do
                                add path true

                    let entries =
                        directory.Files
                        |> Seq.map (fun f -> DirectoryVersionPreimageEntry.File f.RelativePath f.Size f.Blake3Hash f.Sha256Hash)

                    directory.Sha256Hash <- computeSha256ForDirectoryEntries directory.RelativePath entries
                    directory.Blake3Hash <- computeBlake3ForDirectory directory.RelativePath entries
                    let dto = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directory }

                    box (
                        ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns grainId
                        <| ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun methodInfo _ ->
                            match methodInfo.Name with
                            | "Get" ->
                                reads <- reads + 1

                                box (
                                    Task.FromResult(
                                        if unavailable && key = second.DirectoryId then
                                            Grace.Types.DirectoryVersion.DirectoryVersionDto.Default
                                        else
                                            dto
                                    )
                                )
                            | "GetRecursiveDirectoryVersions" ->
                                recursiveReads <- recursiveReads + 1

                                if inspectOnly then
                                    failwith "Inspection called a cache-writing traversal"

                                if scenario = "nested" then
                                    let child = DirectoryVersion(RepositoryId = repo, DirectoryVersionId = childIds[key], RelativePath = "nested")

                                    for path in nestedPaths do
                                        child.Files.Add(FileVersion(RelativePath = path, IsBinary = true, Sha256Hash = hash, Blake3Hash = hash, Size = 1L))

                                    box (Task.FromResult(Orleans.Concurrency.Immutable [| dto; { dto with DirectoryVersion = child } |]))
                                else
                                    box (Task.FromResult(Orleans.Concurrency.Immutable [| dto |]))
                            | other -> failwith other)
                    )
                elif kind = typeof<IArtifactActor> then
                    box (
                        ActorTestHarness.turnGated<IFirstBlockedArtifactActor> turns grainId
                        <| ActorTestHarness.dispatchProxy<IArtifactActor>(fun methodInfo _ ->
                            if methodInfo.Name = "Get" then
                                box (Task.FromResult reportMetadata)
                            elif methodInfo.Name = "Handle" then
                                reports <- reports + 1

                                match scenario with
                                | "metadata-error" -> box (Task.FromResult<GraceResult<string>>(Error(GraceError.Create "Metadata rejected" "first")))
                                // Unknown storage gives the real upload helper an empty URI before any network access.
                                | "upload-error" -> box (Task.FromResult<GraceResult<string>>(Ok(GraceReturnValue.Create "Created" "first")))
                                | _ -> failwith "Report unavailable"
                            else
                                failwith methodInfo.Name)
                    )
                else
                    failwith kind.Name)

        let warnings = ResizeArray<string>()

        let logger =
            ActorTestHarness.dispatchProxy<Microsoft.Extensions.Logging.ILogger>(fun methodInfo args ->
                match methodInfo.Name with
                | "IsEnabled" -> box true
                | "Log" when unbox<Microsoft.Extensions.Logging.LogLevel> args[0] = Microsoft.Extensions.Logging.LogLevel.Warning ->
                    warnings.Add(string args[2])
                    null
                | _ -> null)

        let logs = ActorTestHarness.dispatchProxy<Microsoft.Extensions.Logging.ILoggerFactory>(fun _ _ -> box logger)

        ActorTestHarness.withActorContextLogging factory logs (fun () ->
            task {
                let previous = Grace.Actors.Context.actorStateStorageProvider

                try
                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown

                    let document =
                        StoredGrainDocument<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(
                            (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
                            (fun json -> ActorTestHarness.fromCosmosGrainDocument (unbox<string> json)),
                            (fun () -> ResizeArray())
                        )

                    let created: PromotionSetEvent =
                        {
                            Event =
                                Created(
                                    id,
                                    Guid.NewGuid(),
                                    Guid.NewGuid(),
                                    repo,
                                    target,
                                    ResourceVisibility.Public,
                                    ResourceOwnership.RepositoryOwned,
                                    Option.None
                                )
                            Metadata = EventMetadata.New "create" "tester"
                        }

                    document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (ResizeArray([ created ]))))

                    let activate () =
                        task {
                            let actor = Grace.Actors.PromotionSet.PromotionSetActor(document.Activate())
                            ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string id)) factory ignore
                            do! actor.OnActivateAsync CancellationToken.None
                            return actor :> IPromotionSetActor
                        }

                    let! actor = activate ()
                    let! result = actor.Handle (PromotionSetCommand.UpdateInputPromotions pointers) (EventMetadata.New "first" "tester")
                    let! prior = actor.Get "before"
                    Assert.That(prior.Status, Is.EqualTo(PromotionSetStatus.Blocked), sprintf "%A" result)
                    let state = document.Activate().State
                    Assert.That(state.Count, Is.EqualTo(4))
                    Assert.That(state[3].Event, Is.EqualTo(PromotionSetEventType.Blocked(BinaryConflictRequiresManualOverride, Option.None)))
                    // Saving a report no longer needs to download the input files.
                    Assert.That(reports, Is.EqualTo 1)

                    for warning in warnings do
                        Assert.That(warning, Does.Not.Contain("private."))

                    let details =
                        state[3].BlockedDetails
                        |> System.Text.Json.Serialization.Skippable.toOption
                        |> Option.get

                    // Fail during step hydration for ResolveConflicts and during policy lookup for the other commands.
                    if scenario = "binary" then
                        let baseline = document.Document
                        let retry = PromotionSetCommand.RecomputeStepsIfStale Option.None

                        let decision: ConflictResolutionDecision =
                            {
                                FilePath = paths.Head
                                Accepted = false
                                OverrideContentArtifactId = Option.None
                                SelectedVersion = System.Text.Json.Serialization.Skippable.Skip
                            }

                        let commands =
                            [
                                "recompute", retry
                                "inputs", PromotionSetCommand.UpdateInputPromotions pointers
                                "apply", PromotionSetCommand.Apply([], Option.None)
                                "resolve", PromotionSetCommand.ResolveConflicts(details.StepId, "first", [ decision ])
                            ]

                        // A lost reply can follow either committed write. Never append another outcome in response.
                        for lostAt in [ 5; 6 ] do
                            document.Document <- baseline
                            let! subject = activate ()
                            let mutable attempts = 0
                            let mutable activeAtSave = 0
                            document.BeforeCommit <- fun _ -> attempts <- attempts + 1

                            document.AfterCommit <-
                                fun events ->
                                    if events.Count = lostAt then
                                        activeAtSave <- Grace.Actors.RecomputeCompletion.registry.ActiveCount
                                        raise (TimeoutException("lost reply"))

                            let! answer = subject.Handle retry (EventMetadata.New "uncertain" "tester")
                            document.BeforeCommit <- ignore
                            document.AfterCommit <- ignore
                            Assert.That(Result.isError answer, Is.True)
                            Assert.That(attempts, Is.EqualTo(lostAt - 4))
                            Assert.That(activeAtSave, Is.EqualTo 1, "The coordinator must stay registered through the save.")
                            Assert.That(Grace.Actors.RecomputeCompletion.registry.ActiveCount, Is.Zero)
                            let saved = document.Activate().State
                            Assert.That(saved.Count, Is.EqualTo lostAt)
                            Assert.That(saved[lostAt - 1].Event, Is.EqualTo state[lostAt - 3].Event)

                            // A new activation sees the committed start even when the first caller lost its reply.
                            if lostAt = 5 then
                                let! reloaded = activate ()
                                let before = document.Document
                                let writes = document.Writes

                                let! replacement =
                                    reloaded.Handle
                                        (PromotionSetCommand.UpdateInputPromotions [ toPointer first ])
                                        (EventMetadata.New "replace-while-computing" "tester")

                                Assert.That(document.Writes, Is.EqualTo writes, "Replacing inputs must not clear a saved RecomputeStarted.")
                                Assert.That(document.Document, Is.EqualTo before)

                                match replacement with
                                | Error error -> Assert.That(error.Error, Does.Contain("already computing"))
                                | Ok _ -> Assert.Fail("Accepted replacement inputs while computing.")

                                // Inspect the saved start, then change the evidence before the explicit command.
                                let identity =
                                    saved[4].RecomputeIdentity
                                    |> System.Text.Json.Serialization.Skippable.toOption
                                    |> Option.get

                                let previous = Grace.Actors.RecomputeCompletion.confirmed
                                let mutable available = true
                                let mutable lookups = 0

                                let restart token correlation =
                                    reloaded.Handle (PromotionSetCommand.RestartRecompute token) (EventMetadata.New correlation "tester")

                                try
                                    Grace.Actors.RecomputeCompletion.confirmed <-
                                        fun processId ->
                                            lookups <- lookups + 1
                                            Task.FromResult(available && processId = identity.ProcessId)

                                    let! competing = activate ()
                                    let! inspected = reloaded.RecomputeStatus()

                                    Assert.That(
                                        System.Text.Json.Serialization.Skippable.toOption inspected.RestartAttemptId,
                                        Is.EqualTo(Some identity.AttemptId)
                                    )

                                    let! stale = restart (Guid.NewGuid()) "stale"
                                    Assert.That(Result.isError stale, Is.True)
                                    Assert.That(lookups, Is.EqualTo(1))
                                    available <- false
                                    let! denied = restart identity.AttemptId "unconfirmed"
                                    Assert.That(Result.isError denied, Is.True)
                                    Assert.That(document.Writes, Is.EqualTo(writes))
                                    available <- true
                                    let! _ = restart identity.AttemptId "confirmed"
                                    let history = document.Activate().State
                                    Assert.That(lookups, Is.EqualTo(3))
                                    Assert.That(history.Count, Is.EqualTo(8))

                                    match history[5].Event, history[6].Event with
                                    | RecomputeFailed(_, oldBase), RecomputeStarted newBase -> Assert.That(newBase, Is.EqualTo(oldBase))
                                    | _ -> Assert.Fail("Expected the interrupted outcome before a new start.")

                                    Assert.That(history[7].Event, Is.EqualTo(state[3].Event))
                                    let! repeated = restart identity.AttemptId "repeated"
                                    Assert.That(Result.isError repeated, Is.True)
                                    Assert.That(document.Writes, Is.EqualTo(writes + 3))

                                    let nextId =
                                        history[6].RecomputeIdentity
                                        |> System.Text.Json.Serialization.Skippable.toOption
                                        |> Option.get

                                    Assert.That(nextId.AttemptId, Is.Not.EqualTo(identity.AttemptId))

                                    // The competing snapshot had the same start, but its conditional append must lose.
                                    document.EnforceEtag <- true

                                    let! lost =
                                        competing.Handle (PromotionSetCommand.RestartRecompute identity.AttemptId) (EventMetadata.New "competing" "tester")

                                    Assert.That(Result.isError lost, Is.True)
                                    Assert.That(document.RejectedWrites, Is.EqualTo(1))
                                    Assert.That(document.Writes, Is.EqualTo(writes + 3))

                                    // Restore the interrupted fixture. Losing the failure reply must not start work.
                                    document.Document <- before
                                    let! uncertain = activate ()
                                    document.AfterCommit <- fun _ -> raise (TimeoutException("lost failure reply"))

                                    let! unknown =
                                        uncertain.Handle (PromotionSetCommand.RestartRecompute identity.AttemptId) (EventMetadata.New "lost-failure" "tester")

                                    Assert.That(Result.isError unknown, Is.True)
                                    Assert.That(document.Writes, Is.EqualTo(writes + 4))
                                    Assert.That(document.Activate().State.Count, Is.EqualTo(6))
                                finally
                                    document.AfterCommit <- ignore
                                    document.EnforceEtag <- false
                                    Grace.Actors.RecomputeCompletion.confirmed <- previous

                        for label, command in commands do
                            document.Document <- baseline
                            let! subject = activate ()
                            failStep <- label = "resolve"
                            failRepository <- not failStep
                            let! answer = subject.Handle command (EventMetadata.New label "tester")
                            failRepository <- false
                            failStep <- false
                            let history = document.Activate().State
                            let offset = if label = "inputs" then 5 else 4
                            Assert.That(history.Count, Is.EqualTo(offset + 2), label)
                            Assert.That(history[offset].Event, Is.EqualTo(RecomputeStarted Guid.Empty), label)

                            let identity =
                                history[offset].RecomputeIdentity
                                |> System.Text.Json.Serialization.Skippable.toOption
                                |> Option.get

                            Assert.That(identity.ProcessId, Is.Not.EqualTo Guid.Empty)
                            Assert.That(identity.AttemptId, Is.Not.EqualTo Guid.Empty)

                            Assert.That(
                                JsonSerializer.Serialize(history[offset].ToEvent(), Constants.JsonSerializerOptions),
                                Does.Not.Contain(string identity.ProcessId)
                            )

                            Assert.That(
                                (history[offset + 1].RecomputeIdentity
                                 |> System.Text.Json.Serialization.Skippable.toOption)
                                    .IsNone,
                                Is.True
                            )

                            match history[offset + 1].Event, answer with
                            | RecomputeFailed(reason, terminalId), Error error ->
                                Assert.That(terminalId, Is.EqualTo Guid.Empty)
                                Assert.That(reason, Is.EqualTo error.Error)
                                Assert.That(reason, Does.Contain("unexpected").And.Not.Contain("private"))

                                if label = "resolve" then
                                    Assert.That(reason, Does.Contain("Recompute the PromotionSet"))
                            | _ -> Assert.Fail($"Expected a saved computation failure for {label}.")

                            let! _ = subject.Handle retry (EventMetadata.New ("retry-" + label) "tester")
                            let saved = document.Activate().State
                            Assert.That(saved.Count, Is.EqualTo(history.Count + 2), label)
                            Assert.That(saved[saved.Count - 1].Event, Is.EqualTo state[3].Event, label)

                        document.Document <- baseline

                    let readDetails index =
                        use json = JsonDocument.Parse(unbox<string> document.Document.Value)

                        let state = json.RootElement.GetProperty("State")
                        let blockedEvent = state[index]
                        blockedEvent.GetProperty("BlockedDetails").Clone()

                    let saved = readDetails 3

                    let bytes =
                        saved.GetProperty("Paths").GetRawText()
                        |> System.Text.Encoding.UTF8.GetByteCount

                    Assert.That(bytes, Is.LessThanOrEqualTo(16384))
                    Assert.That(details.Paths.Length, Is.LessThanOrEqualTo(100))

                    let expected =
                        match scenario with
                        | "oversized" -> []
                        | "escaped" -> paths |> List.take 16
                        | _ -> paths |> List.truncate 100

                    Assert.That(details.Paths, Is.EqualTo(expected))
                    Assert.That(saved.GetProperty("TotalCount").GetInt32(), Is.EqualTo(paths.Length))

                    let roots =
                        details.Inputs
                        |> System.Text.Json.Serialization.Skippable.toOption
                        |> Option.get

                    Assert.That(roots.Base, Is.EqualTo(original.DirectoryId))
                    Assert.That(roots.Accumulated, Is.EqualTo(if scenario = "three" then second.DirectoryId else receiving.DirectoryId))
                    Assert.That(roots.Incoming, Is.EqualTo(input.DirectoryId))
                    Assert.That(details.StepId, Is.EqualTo((List.last prior.Steps).StepId))
                    let! restarted = activate ()
                    let! history = restarted.GetEvents "events"
                    let notification = Grace.Types.Events.GraceEvent.PromotionSetEvent history[3]

                    let envelope =
                        Grace.Server.EventingPublisher.tryCreateEnvelopeWithCurrentVisibility (Some true) notification
                        |> Option.get

                    Assert.That(envelope.DataJson, Is.EqualTo(Grace.Shared.Utilities.serialize (state[3].ToEvent())))
                    Assert.That(envelope.DataJson, Does.Not.Contain("TotalCount"))
                    Assert.That(envelope.DataJson, Does.Not.Contain("private."))
                    Assert.That(envelope.DataJson, Does.Not.Contain(string details.StepId))
                    let! current = restarted.Get "after"
                    Assert.That(envelope.DataJson, Does.Not.Contain(string roots.Accumulated))
                    Assert.That((List.last current.Steps).StepId, Is.EqualTo(details.StepId), "First blocked step was orphaned by replay")
                    let request = { BlockedCorrelationId = "first"; Offset = 0; PageSize = 100; Path = "" }

                    if scenario = "nested" then
                        let previousRecursive = recursiveReads
                        inspectOnly <- true
                        reads <- 0
                        let! nested = restarted.InspectConflicts request "nested"
                        Assert.That(nested.Value.Complete, Is.True)
                        Assert.That(nested.Value.Entries.Head.RelativePath, Is.EqualTo "nested/private.bin")
                        Assert.That(reads, Is.EqualTo 6)
                        Assert.That(recursiveReads, Is.EqualTo previousRecursive)
                        let reportId = Guid.NewGuid()

                        let metadata =
                            { Grace.Types.Artifact.ArtifactMetadata.Default with
                                ArtifactId = reportId
                                OwnerId = current.OwnerId
                                OrganizationId = current.OrganizationId
                                RepositoryId = repo
                                ArtifactType = Grace.Types.Artifact.ArtifactType.ConflictReport
                            }

                        reportMetadata <- Some metadata
                        let mutable downloads = 0
                        let mutable readable = true
                        let mutable reportBlock = "first"

                        let download (_: Grace.Types.Artifact.ArtifactMetadata) (_: CancellationToken) =
                            downloads <- downloads + 1

                            if not readable then
                                Task.FromException<string>(IO.IOException("unavailable"))
                            else
                                let analysis =
                                    {
                                        FilePath = "nested/private.bin"
                                        OriginalHunks =
                                            [
                                                { StartLine = 1; EndLine = 1; OursContent = "ours"; TheirsContent = "theirs" }
                                            ]
                                        ProposedResolution =
                                            Some
                                                {
                                                    ModelResolution = "proposal"
                                                    Proposal = System.Text.Json.Serialization.Skippable.Include(ConflictProposal.Text "reviewed")
                                                    Confidence = 0.5
                                                    Accepted = Some false
                                                }
                                        ResolutionMethod = ConflictResolutionMethod.ModelSuggested
                                    }

                                Task.FromResult(
                                    Grace.Shared.Utilities.serialize
                                        {|
                                            promotionSetId = id
                                            stepId = details.StepId
                                            blockedCorrelationId = Some reportBlock
                                            inventory = Some nested.Value.Entries
                                            conflicts = [ Grace.Actors.PromotionSet.storeAnalysis analysis Option.None Option.None ]
                                        |}
                                )

                        let read path token =
                            (restarted :?> Grace.Actors.PromotionSet.PromotionSetActor)
                                .ReadInventory({ request with Path = path }, details, "first", Some reportId, download, token)

                        let! inventory, status, _ = read "" CancellationToken.None
                        Assert.That(status, Is.EqualTo "Available")
                        Assert.That(inventory.Head.Analysis.IsNone, Is.True)
                        Assert.That(inventory.Head.Proposed, Is.EqualTo(Some true))
                        Assert.That({ inventory.Head with Proposed = Option.None; Accepted = Option.None }, Is.EqualTo nested.Value.Entries.Head)
                        let! selected, _, _ = read @"NESTED\PRIVATE.BIN" CancellationToken.None
                        Assert.That(selected.Head.Analysis.Value.OriginalHunks, Is.Empty)
                        Assert.That(selected.Head.Analysis.Value.ProposedResolution.Value.ModelResolution, Is.EqualTo "proposal")

                        Assert.That(
                            System.Text.Json.Serialization.Skippable.toOption selected.Head.Analysis.Value.ProposedResolution.Value.Proposal,
                            Is.EqualTo(Some(ConflictProposal.Text "reviewed"))
                        )

                        Assert.That(reads, Is.EqualTo 6)
                        reportMetadata <- Some { metadata with RepositoryId = Guid.NewGuid() }
                        let! foreign, foreignStatus, _ = read "" CancellationToken.None
                        Assert.That(foreignStatus, Is.EqualTo "Unavailable")
                        Assert.That(foreign, Is.EqualTo nested.Value.Entries)
                        Assert.That(downloads, Is.EqualTo 2)
                        reportMetadata <- Some metadata
                        reportBlock <- "older"
                        let! stale, staleStatus, _ = read "" CancellationToken.None
                        Assert.That(staleStatus, Is.EqualTo "Unavailable")
                        Assert.That(stale, Is.EqualTo nested.Value.Entries)
                        readable <- false

                        // The summary records the link. Only a detail read checks the payload.
                        let downloadsBeforeSummary = downloads

                        let! _, summaryStatus, _ =
                            (restarted :?> Grace.Actors.PromotionSet.PromotionSetActor)
                                .ReadInventory({ request with PageSize = 0 }, details, "first", Some reportId, download, CancellationToken.None)

                        Assert.That(summaryStatus, Is.EqualTo "Saved")
                        Assert.That(downloads, Is.EqualTo downloadsBeforeSummary)
                        let! recovered, recoveredStatus, _ = read "" CancellationToken.None
                        Assert.That(downloads, Is.EqualTo(downloadsBeforeSummary + 1))
                        Assert.That(recoveredStatus, Is.EqualTo "Unavailable")
                        Assert.That(recovered, Is.EqualTo nested.Value.Entries)
                        Assert.That(reads, Is.EqualTo 24)
                        let! _, _, recovery = read "" (CancellationToken true)
                        Assert.That(recovery.Value, Does.Contain("time"))
                        Assert.That(reads, Is.EqualTo 24)
                        Assert.That(recursiveReads, Is.EqualTo previousRecursive)
                        inspectOnly <- false

                    /// Run the Get handler against the active in-memory actor.
                    let invoke (expectedStatus: int) allowed inspection =
                        task {
                            use activity = new Diagnostics.Activity("inspect")
                            activity.Start() |> ignore

                            let evaluator =
                                { new IGracePermissionEvaluator with
                                    member _.CheckForRouteAsync(_, _, _, _) = failwith "route"
                                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "visibility"
                                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "assignment"

                                    member _.CheckAsync(_, _, op, resource) =
                                        Assert.That(
                                            resource,
                                            Is.EqualTo(Grace.Types.Authorization.Resource.Repository(current.OwnerId, current.OrganizationId, repo))
                                        )

                                        let decision =
                                            if allowed && op = Grace.Types.Authorization.Operation.RepositoryRead then
                                                Grace.Types.Authorization.Allowed "read"
                                            else
                                                Grace.Types.Authorization.Denied "no access"

                                        Task.FromResult(Decided decision)
                                }

                            use services =
                                ServiceCollection()
                                    .AddGiraffe()
                                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                                    .BuildServiceProvider()

                            let context = DefaultHttpContext()
                            context.RequestServices <- services
                            context.Request.Method <- "POST"
                            context.Request.Path <- PathString "/promotion-set/get"
                            context.Request.ContentType <- "application/json"
                            context.Items[Constants.CorrelationId] <- "inspect"

                            context.Items[nameof GraceIds] <-
                                { GraceIds.Default with
                                    OwnerId = current.OwnerId
                                    OrganizationId = current.OrganizationId
                                    RepositoryId = repo
                                    RepositoryIdString = string repo
                                    OwnerIdString = string current.OwnerId
                                    OrganizationIdString = string current.OrganizationId
                                    CorrelationId = "inspect"
                                }

                            let parameters = Parameters.PromotionSet.GetPromotionSetParameters(PromotionSetId = string id, ConflictInspection = inspection)
                            context.Request.Body <- new IO.MemoryStream(JsonSerializer.SerializeToUtf8Bytes(parameters, Constants.JsonSerializerOptions))
                            use output = new IO.MemoryStream()
                            context.Response.Body <- output
                            let! _ = Grace.Server.PromotionSet.Get earlyReturn context
                            let body = Text.Encoding.UTF8.GetString(output.ToArray())
                            Assert.That(context.Response.StatusCode, Is.EqualTo expectedStatus, body)
                            return body
                        }


                    /// Read the saved block through the handler, including its reconstructed paths.
                    let inspect block =
                        task {
                            let! body = invoke 200 true (Some { request with BlockedCorrelationId = block })
                            use response = JsonDocument.Parse body
                            let report = response.RootElement.GetProperty("Properties").GetProperty("ConflictInspection")
                            let page = report.Deserialize<ConflictInspection>(Constants.JsonSerializerOptions)
                            Assert.That(page.PromotionSetId, Is.EqualTo id)
                            Assert.That(page.BlockedCorrelationId, Is.EqualTo block)
                            Assert.That(page.StepId, Is.EqualTo details.StepId)
                            Assert.That(page.ReportStatus, Is.EqualTo "Not saved")
                            Assert.That(page.Complete, Is.True)
                            Assert.That(page.Entries |> List.map (fun entry -> string entry.RelativePath), Is.EqualTo paths)
                        }

                    if scenario = "metadata-error" || scenario = "upload-error" then
                        let operation =
                            if scenario = "metadata-error" then
                                "Failed to persist conflict artifact metadata"
                            else
                                "Conflict artifact metadata was created but payload upload failed"

                        let failures =
                            warnings
                            |> Seq.filter (fun message -> message.Contains(operation))
                            |> Seq.toArray

                        Assert.That(failures.Length, Is.EqualTo(1), operation)
                        Assert.That(failures[0], Does.Contain(string id))
                        active <- restarted

                        do! inspect "first"

                    if scenario = "three" then
                        active <- restarted
                        let before = document.Document.Value

                        reads <- 0
                        let! ordinary = invoke 403 false Option.None
                        Assert.That(ordinary, Does.Not.Contain(string id))
                        Assert.That(ordinary, Does.Not.Contain("ConflictInspection"))
                        let! denied = invoke 403 false (Some request)
                        Assert.That(denied, Does.Not.Contain(string id))
                        Assert.That(denied, Does.Not.Contain("private."))
                        Assert.That(reads, Is.Zero)
                        let summaryRequest = { request with BlockedCorrelationId = ""; PageSize = 0 }
                        let! limited = invoke 403 false (Some summaryRequest)
                        Assert.That(limited, Does.Not.Contain(string id))
                        Assert.That(limited, Does.Not.Contain("ConflictInspection"))
                        Assert.That(limited, Does.Not.Contain("private."))
                        Assert.That(reads, Is.Zero)
                        Assert.That(document.Document.Value, Is.EqualTo before)
                        let! _ = invoke 400 true (Some { request with BlockedCorrelationId = "stale" })
                        let! _ = invoke 400 true (Some { request with PageSize = 1001 })
                        let! _ = invoke 400 true (Some { request with BlockedCorrelationId = ""; Offset = 1 })
                        let raw = unbox<string> before
                        let oldDetails = sprintf """{"StepId":"%O","Paths":["private.001"],"TotalCount":107}""" details.StepId
                        document.Document <- Some(box (raw.Replace(saved.GetRawText(), oldDetails)))
                        let! historical = activate ()
                        let! oldPage = historical.InspectConflicts request "historical"
                        Assert.That(oldPage.Value.AvailableCount, Is.EqualTo 1)
                        Assert.That(oldPage.Value.Recovery.Value, Does.Not.Contain("Retry"))
                        let json = System.Text.Json.Nodes.JsonNode.Parse raw

                        (json["State"][3]).AsObject().Remove("BlockedDetails") |> ignore

                        document.Document <- Some(box (json.ToJsonString()))
                        let! legacy = activate ()
                        active <- legacy
                        let! fallback = invoke 200 true (Some summaryRequest)
                        Assert.That(fallback, Does.Contain(string id))
                        Assert.That(fallback, Does.Not.Contain("ConflictInspection"))
                        let! _ = invoke 400 true (Some request)
                        document.Document <- Some before
                        active <- restarted
                        Assert.That(reads, Is.Zero)
                        let! accepted = invoke 200 true (Some request)
                        Assert.That(accepted, Does.Contain("private.001"))
                        Assert.That(accepted, Does.Not.Contain("private.107"))
                        Assert.That(reads, Is.EqualTo 3)
                        reads <- 0
                        let! summary = restarted.InspectConflicts { request with PageSize = 0 } "summary"
                        Assert.That(summary.Value.ReportStatus, Is.EqualTo "Not saved")
                        Assert.That(summary.Value.ReturnedCount, Is.EqualTo 100)
                        Assert.That(reads, Is.Zero)
                        let! page = restarted.InspectConflicts request "inspect"
                        Assert.That(page.Value.ReportStatus, Is.EqualTo "Not saved")
                        Assert.That(reads, Is.EqualTo 3)
                        let! tail = restarted.InspectConflicts { request with Offset = page.Value.NextOffset.Value } "next"

                        Assert.That((page.Value.Entries @ tail.Value.Entries) |> List.map (fun e -> e.RelativePath), Is.EqualTo paths)

                        let! detail = restarted.InspectConflicts { request with Path = paths[105].ToUpperInvariant() } "path"
                        Assert.That(detail.Value.Entries.Head.AccumulatedSha256.Value, Is.EqualTo(String.replicate 64 "e"))
                        unavailable <- true
                        let! partial = restarted.InspectConflicts request "missing"
                        Assert.That(partial.Value.ReportStatus, Is.EqualTo "Not saved")
                        Assert.That(partial.Value.Complete, Is.False)
                        Assert.That(partial.Value.AvailableCount, Is.EqualTo 100)
                        Assert.That(partial.Value.Recovery.Value, Does.Contain("accumulated"))
                        Assert.That(document.Document.Value, Is.EqualTo before)
                        unavailable <- false

                    let! _ = restarted.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New "retry" "tester")
                    let! stale = restarted.InspectConflicts request "stale"
                    Assert.That(stale.IsNone, Is.True)
                    Assert.That((readDetails 5).GetRawText(), Is.EqualTo(saved.GetRawText()))

                    if scenario = "metadata-error" || scenario = "upload-error" then
                        Assert.That(reports, Is.EqualTo 2)
                        do! inspect "retry"

                    if scenario = "nested" then
                        // Neither inspection nor recomputation may pick a winner from colliding siblings.
                        nestedPaths <- "nested/PRIVATE.BIN" :: paths
                        let before = document.Document.Value
                        let priorReports = reports
                        let! partial = restarted.InspectConflicts { request with BlockedCorrelationId = "retry" } "ambiguous"
                        Assert.That(partial.Value.Complete, Is.False)
                        Assert.That(partial.Value.Recovery.Value, Does.Contain("colliding"))
                        Assert.That(document.Document.Value, Is.EqualTo before)
                        let! refused = restarted.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New "collision" "tester")
                        let! failed = restarted.Get "after-collision"
                        Assert.That(Result.isError refused, Is.True)
                        Assert.That(failed.Status, Is.EqualTo PromotionSetStatus.Failed)
                        Assert.That(reports, Is.EqualTo priorReports)

                    if
                        List.contains
                            scenario
                            [
                                "binary"
                                "moved"
                                "clean"
                                "same-content"
                                "new-reference"
                                "changed-content"
                            ]
                    then
                        terminal <-
                            match scenario with
                            | "clean" -> { receiving with ReferenceId = Guid.NewGuid(); DirectoryId = input.DirectoryId }
                            | "moved" -> { receiving with ReferenceId = Guid.NewGuid(); DirectoryId = first.DirectoryId }
                            | "new-reference" -> { receiving with ReferenceId = Guid.NewGuid() }
                            | "same-content" -> { receiving with DirectoryId = equivalentRoot }
                            | "changed-content" -> { receiving with DirectoryId = first.DirectoryId }
                            | _ -> receiving

                        // The local Branch fallback has no terminal Promotion. Replay a prior terminal
                        // Reference to isolate a change of terminal identity with identical roots.
                        if scenario = "new-reference" then
                            let history = document.Activate().State
                            history[4] <- { history[4] with Event = RecomputeStarted receiving.ReferenceId }
                            document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument history))

                        let! resolver = activate ()
                        // Only an accepted decision can trigger the missing override reason.
                        let decision =
                            {
                                FilePath = paths.Head
                                Accepted = true
                                OverrideContentArtifactId = Option.None
                                SelectedVersion = System.Text.Json.Serialization.Skippable.Skip
                            }

                        let! response =
                            resolver.Handle
                                (PromotionSetCommand.ResolveConflicts(details.StepId, "retry", [ decision ]))
                                (EventMetadata.New "resolve" "tester")

                        let latest = document.Activate().State |> Seq.last

                        let! reloaded = activate ()
                        let! savedSet = reloaded.Get "verify"
                        TestContext.Out.WriteLine(sprintf "%A %A %A" response savedSet.Status savedSet.StepsComputationStatus)

                        if scenario = "clean" then
                            Assert.That(savedSet.Status, Is.EqualTo Ready)
                            Assert.That(savedSet.StepsComputationStatus, Is.EqualTo Computed)
                            Assert.That(savedSet.Steps.Head.AppliedDirectoryVersionId, Is.EqualTo input.DirectoryId)
                            let! unchanged = reloaded.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New "unchanged" "tester")
                            Assert.That(Result.isOk unchanged, Is.True)
                        else
                            let expectedReason =
                                if scenario = "binary" || scenario = "same-content" then
                                    BinaryConflictRequiresOverrideContent
                                else
                                    BinaryConflictRequiresManualOverride

                            Assert.That(latest.Metadata.CorrelationId, Is.EqualTo "resolve")
                            Assert.That(latest.Event, Is.EqualTo(PromotionSetEventType.Blocked(expectedReason, Option.None)))

                            let refreshed =
                                latest.BlockedDetails
                                |> System.Text.Json.Serialization.Skippable.toOption
                                |> Option.get

                            let actual =
                                refreshed.Inputs
                                |> System.Text.Json.Serialization.Skippable.toOption
                                |> Option.get

                            Assert.That(actual.Accumulated, Is.EqualTo terminal.DirectoryId)

                        match response with
                        | Ok _ -> Assert.Fail("Reported success for discarded decisions.")
                        | Error error when scenario = "binary" || scenario = "same-content" ->
                            Assert.That(error.Error, Is.EqualTo BinaryConflictRequiresOverrideContent.Message)
                        | Error error ->
                            Assert.That(error.Error, Does.Contain("were not applied"))
                            Assert.That(error.Error, Does.Contain("changed"))

                            if scenario = "clean" then
                                Assert.That(error.Error, Does.Contain("No conflicts remain"))
                            else
                                Assert.That(error.Error, Does.Contain($"grace promotion-set conflicts show --promotion-set {id}"))

                    if scenario = "three" then
                        let! retried = restarted.Get "after-retry"
                        Assert.That(retried.StepsComputationAttempt, Is.Zero)

                        let decisions =
                            [
                                {
                                    FilePath = paths.Head
                                    Accepted = false
                                    OverrideContentArtifactId = Option.None
                                    SelectedVersion = System.Text.Json.Serialization.Skippable.Skip
                                }
                            ]

                        let submit step blockedId commandId =
                            restarted.Handle (PromotionSetCommand.ResolveConflicts(step, blockedId, decisions)) (EventMetadata.New commandId "tester")

                        let before = document.Document.Value
                        reads <- 0

                        for step, blockedId in
                            [
                                details.StepId, "first"
                                prior.Steps.Head.StepId, "retry"
                                details.StepId, ""
                            ] do
                            match! submit step blockedId (string (Guid.NewGuid())) with
                            | Ok _ -> Assert.Fail("Accepted a resolution for another block.")
                            | Error error -> Assert.That(error.Error, Does.Contain("current blocked step"))

                        Assert.That(document.Document.Value, Is.EqualTo before)
                        Assert.That(reads, Is.Zero)
                        let! _ = submit details.StepId "retry" "resolve-current"
                        let! next = restarted.InspectConflicts { request with BlockedCorrelationId = "resolve-current"; PageSize = 0 } "verify"
                        Assert.That(next.IsSome, Is.True, "A current decision at attempt zero should reach computation and block again on unresolved files.")
                finally
                    Grace.Actors.Context.setActorStateStorageProvider previous
            }
            :> Task)

open Grace.Types.Queue

/// Supplies Orleans identity for the terminal lookup control.
type IPromotionLookupBranch =
    inherit IBranchActor
    inherit Orleans.IGrainBase

/// Replays both persisted histories at the boundary between Applied and dequeue.
type PromotionSetQueueRecoveryTests() =
    /// Each activation reads the last committed Cosmos document.
    let stored (events: 'T list) =
        let document =
            StoredGrainDocument<ResizeArray<'T>>(
                (ActorTestHarness.toCosmosGrainDocument >> box),
                (unbox<string> >> ActorTestHarness.fromCosmosGrainDocument),
                fun () -> ResizeArray()
            )

        document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (ResizeArray events)))
        document.EnforceEtag <- true
        document

    /// With no Promotion on the receiving Branch, the first step must match the root that the Branch inherits.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.WithoutAPromotionStepsAreComparedWithTheInheritedRoot(hasBase: bool) =
        let branch, oldRoot, newRoot = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let mutable inherited = oldRoot

        let lookup =
            ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                Assert.That(methodInfo.Name, Is.EqualTo "Get")
                let reference = { Grace.Types.Reference.ReferenceDto.Default with ReferenceId = Guid.NewGuid(); DirectoryId = inherited }

                box (
                    System.Threading.Tasks.Task.FromResult(
                        if hasBase then
                            { Grace.Types.Branch.BranchDto.Default with BasedOn = reference }
                        else
                            { Grace.Types.Branch.BranchDto.Default with LatestReference = reference }
                    )
                ))

        /// Reports a set that was never applied.
        let promotionSet =
            ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo _ ->
                Assert.That(methodInfo.Name, Is.EqualTo "GetOutcome")

                box (
                    System.Threading.Tasks.Task.FromResult(
                        Some { CommittedStatus = PromotionSetStatus.Ready; AppliedReferenceId = Option.None; CommitPending = false; EverApplied = false }
                    )
                ))

        let factory =
            ActorTestHarness.grainFactory (fun grainInterface _ ->
                if grainInterface = typeof<IPromotionSetActor> then
                    box promotionSet
                else
                    box (
                        ActorTestHarness.turnGated<IPromotionLookupBranch>
                            (SimulatedGrainTurns("branch", TimeSpan.FromSeconds 5.0))
                            (GrainId.Create("branch", string branch))
                            lookup
                    ))

        let step order root =
            {
                StepId = Guid.NewGuid()
                Order = order
                OriginalPromotion = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
                OriginalBasePromotionReferenceId = Guid.Empty
                OriginalBaseDirectoryVersionId = Guid.Empty
                ComputedAgainstBaseDirectoryVersionId = root
                AppliedDirectoryVersionId = Guid.NewGuid()
                ConflictSummaryArtifactId = Option.None
                ConflictStatus = StepConflictStatus.NoConflicts
            }

        let dto =
            { PromotionSetDto.Default with
                PromotionSetId = Guid.NewGuid()
                RepositoryId = Guid.NewGuid()
                TargetBranchId = branch
                Visibility = ResourceVisibility.Public
                // Stored order must not matter.
                Steps = [ step 1 (Guid.NewGuid()); step 0 oldRoot ]
                ComputedAgainstParentTerminalPromotionReferenceId = Some Guid.Empty
                StepsComputationStatus = StepsComputationStatus.Computed
            }

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let! current = Grace.Actors.PromotionSet.readStepsOutOfDate dto "root"
                Assert.That(current, Is.EqualTo(Some false))
                inherited <- newRoot
                let! moved = Grace.Actors.PromotionSet.readStepsOutOfDate dto "root"
                Assert.That(moved, Is.EqualTo(Some true))
            })

    /// Only a request from the queue itself can retire its activation between dispatches.
    [<TestCase("Rejected", "Succeeded")>]
    [<TestCase("LostReply", "Succeeded")>]
    [<TestCase("Acknowledged", "Succeeded")>]
    [<TestCase("Acknowledged", "Running")>]
    [<TestCase("Acknowledged", "Ready")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AutomaticRetryPreservesAppliedHistory(outcome: string, status: string) =
        let a, b, c, branch, terminal, repository = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let mutable queue = Unchecked.defaultof<IPromotionQueueActor>
        let actors = Collections.Generic.Dictionary<Guid, IPromotionSetActor>()
        let dispatched = ResizeArray<Guid>()
        let mutable reads = 0

        let lookup =
            ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
                if methodInfo.Name = "GetLatestPromotion" then
                    box (System.Threading.Tasks.Task.FromResult Grace.Types.Reference.ReferenceDto.Default)
                else
                    Assert.That(methodInfo.Name, Is.EqualTo("Get"))
                    reads <- reads + 1
                    box (System.Threading.Tasks.Task.FromResult Grace.Types.Branch.BranchDto.Default))

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IPromotionQueueActor> && key.Equals branch then
                    box queue
                elif kind = typeof<IPromotionSetActor> then
                    box actors[unbox<Guid> key]
                elif kind = typeof<IBranchActor> && key.Equals branch then
                    box (
                        ActorTestHarness.turnGated<IPromotionLookupBranch>
                            (SimulatedGrainTurns("branch", TimeSpan.FromSeconds 5.0))
                            (GrainId.Create("branch", string branch))
                            lookup
                    )
                else
                    failwith $"Unexpected lookup {kind} {key}")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 10.)

                InProcessSilo.Incoming <-
                    Func<_, _>(fun context ->
                        if context.MethodName = "Recompute" then
                            dispatched.Add(context.TargetId.GetGuidKey())

                        context.Invoke())

                let metadata id = EventMetadata.New id "tester"
                let q id event : PromotionQueueEvent = { Event = event; Metadata = metadata id }

                let queues =
                    stored
                        [
                            q "init" (Initialized branch)
                            q "enqueue" (PromotionSetEnqueued a)
                            q "apply" (PromotionSetEnqueued b)
                            q "last" (PromotionSetEnqueued c)
                        ]

                let mutable retired = false

                let activateQueue () =
                    task {
                        let qa = Grace.Actors.PromotionQueue.PromotionQueueActor(queues.Activate())
                        ActorTestHarness.attachGrain qa (GrainId.Create("promotionqueue", string branch)) factory ignore
                        do! qa.OnActivateAsync CancellationToken.None
                        queue <- qa
                    }

                do! activateQueue ()

                let e id event : Grace.Actors.PromotionSet.StoredPromotionSetEvent =
                    {
                        Event = event
                        Metadata = metadata id
                        RecomputeIdentity = System.Text.Json.Serialization.Skippable.Skip
                        BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                    }

                let documents =
                    [
                        for id in [ a; b; c ] ->
                            id,
                            stored
                                [
                                    e
                                        "create"
                                        (Created(
                                            id,
                                            Guid.NewGuid(),
                                            Guid.NewGuid(),
                                            repository,
                                            branch,
                                            ResourceVisibility.Public,
                                            ResourceOwnership.RepositoryOwned,
                                            Option.None
                                        ))
                                    e "input" (StepsUpdated([], Guid.Empty))
                                    if id = a then
                                        e "apply" ApplyStarted
                                        e "apply" (Applied terminal)

                                        if status <> "Succeeded" then
                                            e "old" (RecomputeStarted terminal)

                                        if status = "Ready" then
                                            e "old" (StepsUpdated([], terminal))
                                ]
                    ]

                // Recompute schedules RunAdmitted through the activation's Orleans self-reference.
                for id, document in documents do
                    let actor = silo.GrainFactory.GetGrain<IPromotionSetActor> id

                    let events =
                        ActorTestHarness.fromCosmosGrainDocument<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(
                            unbox<string> document.Document.Value
                        )

                    silo.Storage.Seed(actor.GetGrainId(), events)
                    actors.Add(id, actor)

                let writes = Collections.Concurrent.ConcurrentQueue<GrainId>()
                silo.Storage.BeforeWrite <- writes.Enqueue

                let actor = actors[a]
                let! rejected = queue.Handle (PromotionQueueCommand.Dequeue a) (metadata "apply")
                Assert.That(Result.isError rejected, Is.True)
                let! before = queue.Get "before"
                Assert.That(before.PromotionSetIds, Is.EqualTo([ a; b; c ]))

                for command in
                    [
                        PromotionSetCommand.Apply([], Option.None)
                        PromotionSetCommand.RecomputeStepsIfStale Option.None
                    ] do
                    let! repeat = actor.Handle command (metadata "apply")

                    match repeat with
                    | Error error -> Assert.Fail(error.Error)
                    | Ok result ->
                        Assert.That(result.ReturnValue, Does.Contain("already applied"))
                        Assert.That(string result.Properties["Status"], Is.EqualTo("Succeeded"))

                        match command with
                        | PromotionSetCommand.Apply _ -> Assert.That(string result.Properties[nameof ReferenceId], Is.EqualTo(string terminal))
                        | _ -> ()

                Assert.That(queues.Writes, Is.Zero)

                let dispatch correlation =
                    Grace.Server.Notification.Subscriber.triggerQueuedPromotionSetRecompute
                        repository
                        branch
                        $"Target branch advanced to terminal promotion {terminal}."
                        correlation

                /// Fails a save and retires the actor, as RetireOnFailedSaveStorage does in a silo.
                let failSave message =
                    retired <- true
                    failwith message

                if outcome = "Rejected" then
                    queues.BeforeCommit <- fun _ -> failSave "Rejected dequeue"

                if outcome = "LostReply" then
                    queues.AfterCommit <- fun _ -> failSave "Lost dequeue acknowledgement"

                do! dispatch "notify"
                Assert.That(dispatched, Is.EqualTo([ a; b ]), "Dispatch must continue after A and stop at B, the first waiting set.")
                Assert.That(reads, Is.EqualTo(1), "Only B should check the terminal.")
                Assert.That(queues.Writes, Is.EqualTo(if outcome = "Rejected" then 0 else 1))
                queues.BeforeCommit <- ignore
                queues.AfterCommit <- ignore
                dispatched.Clear()

                if retired then
                    do! activateQueue ()

                // Redeliver a rejected command with its original correlation. A later notification
                // with a new correlation exposes an activation still holding a stale ETag.
                do! dispatch (if outcome = "Rejected" then "notify" else "fresh")
                let! after = queue.Get "after"
                Assert.That(queues.RejectedWrites, Is.Zero, "Live notification retried with a stale ETag.")
                Assert.That(after.PromotionSetIds, Is.EqualTo([ b; c ]), "Live retry must remove A and preserve B/C order.")
                Assert.That(dispatched, Is.EqualTo(if outcome = "Rejected" then [ a; b ] else [ b ]))
                Assert.That(reads, Is.EqualTo(2))
                Assert.That(queues.Writes, Is.EqualTo(1))
                let! history = queue.GetEvents "history"
                Assert.That(history.Count, Is.EqualTo(5), "A rejected event must not leak into the next write.")

                Assert.That(writes, Is.Empty, "Retry must not rewrite any PromotionSet history.")

                let! dto = actor.Get "after"
                Assert.That(string dto.Status, Is.EqualTo(status))

                // Keep the retiring activation available for inspection after a lost reply. Orleans would
                // otherwise replace it before GetOutcome could observe the uncertain write.
                let _, document = documents |> List.find (fun (id, _) -> id = b)
                let retiring = Grace.Actors.PromotionSet.PromotionSetActor(document.Activate())
                ActorTestHarness.attachGrain retiring (actors[b].GetGrainId()) factory ignore
                do! retiring.OnActivateAsync CancellationToken.None
                actors[b] <- retiring
                document.AfterCommit <- fun _ -> failwith "Lost PromotionSet acknowledgement"
                let! failed = actors[b].Handle (PromotionSetCommand.DeleteLogical(true, "uncertain")) (metadata "uncertain")
                Assert.That(Result.isError failed, Is.True)
                Assert.That(document.Writes, Is.EqualTo(1))
                let! unknown = actors[b].GetOutcome "uncertain"
                Assert.That(unknown.IsNone, Is.True)

                let! stopped =
                    task {
                        try
                            let! _ = Grace.Actors.Branch.readPromotionSetOutcome repository "unknown" b
                            return false
                        with :? InvalidOperationException ->
                            return true
                    }

                Assert.That(stopped, Is.True)
            })
