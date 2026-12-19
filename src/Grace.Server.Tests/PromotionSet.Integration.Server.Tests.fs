namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.PromotionSet
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.PromotionSet
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks

/// Groups shared helpers for promotion set integration helpers.
module private PromotionSetIntegrationHelpers =
    /// Defines scoped behavior for the surrounding tests used by the server integration promotion Set Integration scenario.
    let private scoped<'T when 'T :> PromotionSetParameters> (parameters: 'T) repositoryId promotionSetId : 'T =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.PromotionSetId <- promotionSetId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Posts Async to the running test server.
    let postAsync (route: string) (content: HttpContent) =
        let request = new HttpRequestMessage(HttpMethod.Post, route)
        request.Headers.Add(Constants.CorrelationIdHeaderKey, generateCorrelationId ())
        request.Content <- content
        Client.SendAsync(request)

    /// Posts ok to the running test server.
    let postOkAsync route parameters =
        task {
            let! response = postAsync route (createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Posts bad request contains to the running test server.
    let postBadRequestContainsAsync route parameters expectedText =
        task {
            let! response = postAsync route (createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain(expectedText))
            return body
        }

    /// Requires property and fails the test when missing.
    let private requireProperty (name: string) (element: JsonElement) =
        let mutable property = Unchecked.defaultof<JsonElement>

        if element.TryGetProperty(name, &property) then
            property
        elif element.TryGetProperty($"{Char.ToLowerInvariant(name[0])}{name.Substring(1)}", &property) then
            property
        else
            Assert.Fail($"Expected JSON property '{name}' in {element.GetRawText()}.")
            Unchecked.defaultof<JsonElement>

    /// Asserts event sequence for integration responses.
    let assertEventSequence (body: string) (promotionSetId: string) (expectedNames: string array) =
        use document = JsonDocument.Parse(body)

        let returnValue =
            document.RootElement
            |> requireProperty "ReturnValue"

        let eventNames =
            returnValue.EnumerateArray()
            |> Seq.map (fun eventEnvelope ->
                let eventElement = eventEnvelope |> requireProperty "Event"
                let eventProperty = eventElement.EnumerateObject() |> Seq.exactlyOne
                eventProperty.Name)
            |> Seq.toArray

        let actorIds =
            returnValue.EnumerateArray()
            |> Seq.map (fun eventEnvelope ->
                let metadata = eventEnvelope |> requireProperty "Metadata"
                let properties = metadata |> requireProperty "Properties"

                (properties |> requireProperty "ActorId")
                    .GetString())
            |> Seq.toArray

        Assert.That(eventNames, Is.EqualTo<string array>(expectedNames))
        Assert.That(actorIds |> Array.forall ((=) promotionSetId), Is.True)

    /// Gets promotion set from the running test server.
    let getPromotionSetAsync repositoryId promotionSetId =
        task {
            let parameters = scoped (GetPromotionSetParameters()) repositoryId promotionSetId
            let! body = postOkAsync "/promotion-set/get" parameters

            let dto =
                (deserialize<GraceReturnValue<PromotionSetDto>> body)
                    .ReturnValue

            Assert.That(dto.PromotionSetId, Is.EqualTo(Guid.Parse promotionSetId))
            Assert.That(dto.RepositoryId, Is.EqualTo(Guid.Parse repositoryId))
            return dto
        }

    /// Gets events from the running test server.
    let getEventsAsync repositoryId promotionSetId =
        task {
            let parameters = scoped (GetPromotionSetEventsParameters()) repositoryId promotionSetId
            let! response = postAsync "/promotion-set/get-events" (createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Builds a deterministic async for integration setup fixture for the server integration promotion Set Integration assertions.
    let createAsync repositoryId targetBranchId =
        task {
            let promotionSetId = Guid.NewGuid().ToString()
            let parameters = scoped (CreatePromotionSetParameters()) repositoryId promotionSetId
            parameters.TargetBranchId <- targetBranchId
            let! _ = postOkAsync "/promotion-set/create" parameters
            return promotionSetId
        }

    /// Defines update input promotions behavior for the surrounding tests used by the server integration promotion Set Integration scenario.
    let updateInputPromotionsAsync repositoryId promotionSetId promotionPointers =
        task {
            let parameters = scoped (UpdatePromotionSetInputPromotionsParameters()) repositoryId promotionSetId
            parameters.PromotionPointers <- promotionPointers

            let! _ =
                postBadRequestContainsAsync
                    "/promotion-set/update-input-promotions"
                    parameters
                    "DirectoryVersion was not found while recomputing PromotionSet step."

            return ()
        }

    /// Defines recompute behavior for the surrounding tests used by the server integration promotion Set Integration scenario.
    let recomputeAsync repositoryId promotionSetId reason =
        let parameters = scoped (RecomputePromotionSetParameters()) repositoryId promotionSetId
        parameters.Reason <- reason
        postOkAsync "/promotion-set/recompute" parameters

    /// Defines apply bad request behavior for the surrounding tests used by the server integration promotion Set Integration scenario.
    let applyBadRequestAsync repositoryId promotionSetId expectedText =
        let parameters = scoped (ApplyPromotionSetParameters()) repositoryId promotionSetId
        postBadRequestContainsAsync "/promotion-set/apply" parameters expectedText

    /// Requires conflict resolution to reject a failed set before processing any decisions.
    let resolveConflictsBadRequestAsync repositoryId promotionSetId stepId =
        let parameters = scoped (ResolvePromotionSetConflictsParameters()) repositoryId promotionSetId
        parameters.StepId <- stepId
        parameters.StepsComputationAttempt <- 1

        parameters.Decisions <-
            [
                { FilePath = "src/app.fs"; Accepted = true; OverrideContentArtifactId = Option.None }
            ]

        postBadRequestContainsAsync $"/promotion-set/{promotionSetId}/resolve-conflicts" parameters "PromotionSet is not blocked for conflict resolution."

    /// Defines delete behavior for the surrounding tests used by the server integration promotion Set Integration scenario.
    let deleteAsync repositoryId promotionSetId =
        task {
            let parameters = scoped (DeletePromotionSetParameters()) repositoryId promotionSetId
            parameters.Force <- true
            parameters.DeleteReason <- "integration lifecycle cleanup"
            let! _ = postOkAsync "/promotion-set/delete" parameters
            return ()
        }

    /// Compute a single-step set and return the state recorded before any competing writer runs.
    let computeAsync repositoryId targetId input =
        task {
            let! id = createAsync repositoryId targetId
            let update = scoped (UpdatePromotionSetInputPromotionsParameters()) repositoryId id
            update.PromotionPointers <- [ input ]
            let! _ = postOkAsync "/promotion-set/update-input-promotions" update
            return! getPromotionSetAsync repositoryId id
        }

    /// Apply through the normal server route and read back the durable attempt and its chosen base.
    let applyAsync repositoryId (computed: PromotionSetDto) =
        task {
            let id = string computed.PromotionSetId
            let! _ = postOkAsync "/promotion-set/apply" (scoped (ApplyPromotionSetParameters()) repositoryId id)
            return! getPromotionSetAsync repositoryId id
        }


/// Covers promotion set route scenarios.
[<NonParallelizable>]
type PromotionSetRouteIntegrationTests() =

    /// A completed writer must survive Apply, even when it advanced the target without a PromotionSet terminal link.
    [<TestCase("Assign")>]
    [<TestCase("Promote")>]
    [<TestCase("PromotionSet")>]
    [<TestCase("Unchanged")>]
    member _.ApplyUsesReceivingPromotionAtStart(writer: string) =
        task {
            let repositoryId = repositoryIds[0]
            let! parent = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! target = BranchServerTestHelpers.createBranchAsync repositoryId parent $"ApplyTarget{Guid.NewGuid():N}"
            let targetId = string target.BranchId
            do! BranchServerTestHelpers.enableAssignAsync repositoryId target
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId target

            // Start with an ordinary Promotion. Use a no-change input so only the intervening writer changes the tree.
            let! initial, _, _ =
                BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync repositoryId target "initial.txt" $"initial {Guid.NewGuid():N}"

            use! assigned =
                BranchServerTestHelpers.assignReferenceResponseAsync repositoryId target initial.LatestSave.DirectoryId initial.LatestSave.Sha256Hash

            do! DirectoryVersionServerTestHelpers.assertOk assigned
            let! before = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let start = before.LatestPromotion
            Assert.That(start.DirectoryId, Is.EqualTo(initial.LatestSave.DirectoryId))
            let input = { BranchId = target.BranchId; ReferenceId = start.ReferenceId; DirectoryVersionId = start.DirectoryId }
            let! computed = PromotionSetIntegrationHelpers.computeAsync repositoryId targetId input

            match writer with
            | "Assign"
            | "Promote" ->
                let! later, _, _ =
                    BranchServerTestHelpers.createAnnotatableReferenceWithContentAsync repositoryId target "target-later.txt" $"later {Guid.NewGuid():N}"

                use! response =
                    if writer = "Assign" then
                        BranchServerTestHelpers.assignReferenceResponseAsync repositoryId target later.LatestSave.DirectoryId later.LatestSave.Sha256Hash
                    else
                        BranchServerTestHelpers.createReferenceByBlake3ResponseAsync "/branch/promote" repositoryId target later.LatestSave.Blake3Hash

                do! DirectoryVersionServerTestHelpers.assertOk response
                let! moved = BranchServerTestHelpers.getBranchAsync repositoryId targetId
                Assert.That(moved.LatestPromotion.DirectoryId, Is.EqualTo(later.LatestSave.DirectoryId))
            | "PromotionSet" ->
                let! other = PromotionSetIntegrationHelpers.computeAsync repositoryId targetId input
                let! _ = PromotionSetIntegrationHelpers.applyAsync repositoryId other
                ()
            | _ -> ()

            let! receiving = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let current = receiving.LatestPromotion
            let moved = writer <> "Unchanged"
            Assert.That(current.ReferenceId <> start.ReferenceId, Is.EqualTo(moved))
            let! applied = PromotionSetIntegrationHelpers.applyAsync repositoryId computed
            let! after = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let terminal = after.LatestPromotion
            let! result = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId terminal.DirectoryId

            let expectedPath =
                if writer = "Assign" || writer = "Promote" then
                    "target-later.txt"
                else
                    "initial.txt"

            let paths =
                result.DirectoryVersion.Files
                |> Seq.map (fun file -> string file.RelativePath)
                |> Seq.toArray

            TestContext.Out.WriteLine(
                $"writer={writer} initial={start.ReferenceId} receiving={current.ReferenceId} terminal={terminal.ReferenceId} attempts={computed.StepsComputationAttempt}/{applied.StepsComputationAttempt}"
            )

            Assert.Multiple (fun () ->
                Assert.That(applied.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                Assert.That(terminal.ReferenceId, Is.Not.EqualTo(current.ReferenceId))
                Assert.That(paths, Is.EqualTo([| expectedPath |]))

                Assert.That(
                    applied.StepsComputationAttempt,
                    Is.EqualTo(
                        computed.StepsComputationAttempt
                        + (if moved then 1 else 0)
                    )
                )

                Assert.That(applied.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some current.ReferenceId))
                Assert.That(applied.Steps.Head.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo(current.DirectoryId))
                Assert.That(computed.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some start.ReferenceId)))
        }


    /// Verifies the promotion set lifecycle preserves state events projection order and guarded mutations scenario.
    [<Test>]
    member _.PromotionSetLifecyclePreservesStateEventsProjectionOrderAndGuardedMutations() =
        task {
            let repositoryId = repositoryIds[0]
            let targetBranchId = repositoryDefaultBranchIds[0]
            let! promotionSetId = PromotionSetIntegrationHelpers.createAsync repositoryId targetBranchId

            let! created = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId
            Assert.That(created.TargetBranchId, Is.EqualTo(Guid.Parse targetBranchId))
            Assert.That(created.Status, Is.EqualTo(PromotionSetStatus.Ready))
            Assert.That(created.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.NotComputed))
            Assert.That(created.Steps, Is.Empty)
            Assert.That(created.DeletedAt.IsNone, Is.True)

            let! recomputeBody = PromotionSetIntegrationHelpers.recomputeAsync repositoryId promotionSetId "hosted proof empty set"

            Assert.That(
                recomputeBody,
                Does
                    .Contain("PromotionSet steps are already computed")
                    .Or.Contain("PromotionSet command processed")
                    .Or.Contain("Promotion set command succeeded")
            )

            let firstPointer = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }

            let secondPointer = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }

            do! PromotionSetIntegrationHelpers.updateInputPromotionsAsync repositoryId promotionSetId [ firstPointer; secondPointer ]

            let! updated = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId
            Assert.That(updated.Status, Is.EqualTo(PromotionSetStatus.Failed))
            Assert.That(updated.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.ComputeFailed))

            Assert.That(
                updated.Steps
                |> List.map (fun step -> step.OriginalPromotion),
                Is.EqualTo([ firstPointer; secondPointer ])
            )

            Assert.That(updated.DeletedAt.IsNone, Is.True)

            let! eventsBeforeDelete = PromotionSetIntegrationHelpers.getEventsAsync repositoryId promotionSetId

            PromotionSetIntegrationHelpers.assertEventSequence
                eventsBeforeDelete
                promotionSetId
                [|
                    "created"
                    "recomputeStarted"
                    "stepsUpdated"
                    "inputPromotionsUpdated"
                    "recomputeStarted"
                    "recomputeFailed"
                |]

            let! _ = PromotionSetIntegrationHelpers.resolveConflictsBadRequestAsync repositoryId promotionSetId (string updated.Steps[0].StepId)

            let! _ = PromotionSetIntegrationHelpers.applyBadRequestAsync repositoryId promotionSetId "DirectoryVersion was not found"

            do! PromotionSetIntegrationHelpers.deleteAsync repositoryId promotionSetId
            let! deleted = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId
            Assert.That(deleted.Status, Is.EqualTo(PromotionSetStatus.Failed))
            Assert.That(deleted.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.ComputeFailed))
            Assert.That(deleted.Steps, Is.EqualTo(updated.Steps))
            Assert.That(deleted.DeletedAt.IsSome, Is.True)
            Assert.That(deleted.DeleteReason, Is.EqualTo("integration lifecycle cleanup"))

            let! eventsAfterDelete = PromotionSetIntegrationHelpers.getEventsAsync repositoryId promotionSetId

            PromotionSetIntegrationHelpers.assertEventSequence
                eventsAfterDelete
                promotionSetId
                [|
                    "created"
                    "recomputeStarted"
                    "stepsUpdated"
                    "inputPromotionsUpdated"
                    "recomputeStarted"
                    "recomputeFailed"
                    "recomputeStarted"
                    "recomputeFailed"
                    "logicalDeleted"
                |]
        }
