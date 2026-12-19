namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.PromotionSet
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Types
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

            let! _ = postBadRequestContainsAsync "/promotion-set/update-input-promotions" parameters Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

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

/// Builds run-owned Branches and synthetic content for the PromotionSet input and base tests. Every Branch is new, so
/// the fixture's shared `main` never changes.
module private PromotionBaseHelpers =
    /// Uploads one synthetic text file and returns its FileVersion.
    let uploadFileAsync (repositoryId: string) (relativePath: string) (content: string) =
        task {
            let contentBytes = Text.Encoding.UTF8.GetBytes(content)

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath relativePath)
                    (BranchServerTestHelpers.sha256Hex contentBytes)
                    (BranchServerTestHelpers.blake3Hex contentBytes)
                    String.Empty
                    false
                    (int64 contentBytes.Length)

            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId contentBytes fileVersion
            return fileVersion
        }

    /// Saves a root DirectoryVersion holding exactly `files` and returns it.
    let saveRootAsync (repositoryId: string) (files: FileVersion list) =
        task {
            let entries =
                files
                |> List.map (fun file -> DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)
                |> List.toArray

            let root =
                Common.DirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    (Guid.Parse ownerId)
                    (Guid.Parse organizationId)
                    (Guid.Parse repositoryId)
                    Constants.RootDirectoryPath
                    (computeSha256ForDirectoryEntries Constants.RootDirectoryPath entries)
                    (computeBlake3ForDirectory Constants.RootDirectoryPath entries)
                    (Collections.Generic.List<DirectoryVersionId>())
                    (Collections.Generic.List<FileVersion>(files))
                    (files |> List.sumBy (fun file -> file.Size))

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]
            return root
        }

    /// Creates a run-owned child of the fixture's `main` with Promotion and Assign enabled.
    let createBranchAsync (repositoryId: string) (label: string) =
        task {
            let! mainId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId mainId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId main $"{label}{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId branch
            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch
            return branch
        }

    /// Writes a Reference of `route` (`/branch/save`, `/branch/promote` or `/branch/assign`) for `root` on `branch`.
    let createReferenceAsync (repositoryId: string) (route: string) (branch: Branch.BranchDto) (root: Common.DirectoryVersion) =
        task {
            let referenceId = Guid.NewGuid()

            /// Scopes one Branch request to the fixture and `branch`.
            let scope (parameters: Parameters.Branch.BranchParameters) =
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- $"{branch.BranchId}"
                parameters.CorrelationId <- generateCorrelationId ()

            if route = "/branch/assign" then
                let parameters =
                    Parameters.Branch.AssignParameters(
                        ReferenceId = referenceId,
                        DirectoryVersionId = root.DirectoryVersionId,
                        Sha256Hash = root.Sha256Hash,
                        Message = "PromotionSet base test assign"
                    )

                scope parameters
                let! _ = PromotionSetIntegrationHelpers.postOkAsync route parameters
                ()
            else
                let parameters =
                    Parameters.Branch.CreateReferenceParameters(
                        ReferenceId = referenceId,
                        DirectoryVersionId = root.DirectoryVersionId,
                        Sha256Hash = root.Sha256Hash,
                        Message = "PromotionSet base test reference"
                    )

                scope parameters
                let! _ = PromotionSetIntegrationHelpers.postOkAsync route parameters
                ()

            return referenceId
        }

    /// Submits `pointers` to a new PromotionSet on `targetBranch` and returns the set's ID, the HTTP status, and the body.
    let submitInputsAsync (repositoryId: string) (targetBranch: Branch.BranchDto) (pointers: PromotionPointer list) =
        task {
            let! promotionSetId = PromotionSetIntegrationHelpers.createAsync repositoryId $"{targetBranch.BranchId}"
            let parameters = UpdatePromotionSetInputPromotionsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PromotionSetId <- promotionSetId
            parameters.PromotionPointers <- pointers
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = PromotionSetIntegrationHelpers.postAsync "/promotion-set/update-input-promotions" (createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            return promotionSetId, response.StatusCode, body
        }

    /// Asserts a refused input: 400 with `expectedMessage`, the set not applied, and Apply refused with the same message.
    let assertRefusedAsync (repositoryId: string) (promotionSetId: string) (status: HttpStatusCode) (body: string) (expectedMessage: string) =
        task {
            Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That((deserialize<GraceError> body).Error, Is.EqualTo(expectedMessage), body)

            let! promotionSet = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId
            Assert.That(promotionSet.Status, Is.Not.EqualTo(PromotionSetStatus.Succeeded))

            let! _ = PromotionSetIntegrationHelpers.applyBadRequestAsync repositoryId promotionSetId expectedMessage
            return ()
        }

/// Covers promotion set route scenarios.
[<NonParallelizable>]
type PromotionSetRouteIntegrationTests() =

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

            let! _ = PromotionSetIntegrationHelpers.applyBadRequestAsync repositoryId promotionSetId Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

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

    /// A PromotionSet takes only a genuine Promotion whose base it can verify. A Save, a mismatched or unknown pointer,
    /// and a Promotion with no BasedOn are refused with an error instead of applying as a no-op.
    [<Test>]
    member _.PromotionSetRefusesNonPromotionsMismatchedPointersAndBaselessPromotions() =
        task {
            let repositoryId = repositoryIds[0]
            let! receiving = PromotionBaseHelpers.createBranchAsync repositoryId "BaseReceiving"
            let! target = PromotionBaseHelpers.createBranchAsync repositoryId "BaseTarget"

            let! file = PromotionBaseHelpers.uploadFileAsync repositoryId "expected-1249.txt" $"synthetic {Guid.NewGuid():N}\n"
            let! root = PromotionBaseHelpers.saveRootAsync repositoryId [ file ]

            // A Save is not a Promotion.
            let! saveId = PromotionBaseHelpers.createReferenceAsync repositoryId "/branch/save" receiving root

            let! saveSetId, saveStatus, saveBody =
                PromotionBaseHelpers.submitInputsAsync
                    repositoryId
                    target
                    [
                        { BranchId = receiving.BranchId; ReferenceId = saveId; DirectoryVersionId = root.DirectoryVersionId }
                    ]

            do! PromotionBaseHelpers.assertRefusedAsync repositoryId saveSetId saveStatus saveBody Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

            // An Assign Promotion records no base, so its change can't be computed.
            let! assignedId = PromotionBaseHelpers.createReferenceAsync repositoryId "/branch/assign" receiving root

            let! baselessSetId, baselessStatus, baselessBody =
                PromotionBaseHelpers.submitInputsAsync
                    repositoryId
                    target
                    [
                        { BranchId = receiving.BranchId; ReferenceId = assignedId; DirectoryVersionId = root.DirectoryVersionId }
                    ]

            do!
                PromotionBaseHelpers.assertRefusedAsync
                    repositoryId
                    baselessSetId
                    baselessStatus
                    baselessBody
                    Grace.Actors.PromotionSet.InputPromotionBaseUnverifiableMessage

            // A pointer whose Branch and root don't match the Promotion gets the answer an unknown Reference gets, and
            // names neither the Promotion's Branch nor its root.
            let! mismatchedSetId, mismatchedStatus, mismatchedBody =
                PromotionBaseHelpers.submitInputsAsync
                    repositoryId
                    target
                    [
                        { BranchId = target.BranchId; ReferenceId = assignedId; DirectoryVersionId = Guid.NewGuid() }
                    ]

            let! unknownSetId, unknownStatus, unknownBody =
                PromotionBaseHelpers.submitInputsAsync
                    repositoryId
                    target
                    [
                        { BranchId = target.BranchId; ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
                    ]

            do!
                PromotionBaseHelpers.assertRefusedAsync
                    repositoryId
                    mismatchedSetId
                    mismatchedStatus
                    mismatchedBody
                    Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

            do!
                PromotionBaseHelpers.assertRefusedAsync
                    repositoryId
                    unknownSetId
                    unknownStatus
                    unknownBody
                    Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

            Assert.That(mismatchedBody, Does.Not.Contain($"{receiving.BranchId}"))
            Assert.That(mismatchedBody, Does.Not.Contain($"{root.DirectoryVersionId}"))
        }
