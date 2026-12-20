namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.PromotionSet
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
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

/// Builds run-owned Branches and synthetic content for the PromotionSet input and base tests. Every Branch is new, so
/// the fixture's shared `main` never changes.
module private PromotionBaseHelpers =
    /// Reads one file's bytes through `/storage/getDownloadUri`. The fixture stores files gzipped, as the CLI does.
    let downloadFileAsync (repositoryId: string) (file: FileVersion) =
        task {
            let parameters = Parameters.Storage.GetDownloadUriParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.FileVersion <- file
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/storage/getDownloadUri", createJsonContent parameters)
            let! downloadUri = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), downloadUri)

            let! content =
                Azure
                    .Storage
                    .Blobs
                    .BlobClient(Uri(downloadUri))
                    .DownloadContentAsync()

            use compressed = content.Value.Content.ToStream()
            use gzip = new IO.Compression.GZipStream(compressed, IO.Compression.CompressionMode.Decompress)
            use plain = new IO.MemoryStream()
            do! gzip.CopyToAsync(plain)
            return plain.ToArray()
        }

    /// Applies one PromotionSet and requires success.
    let applyOkAsync (repositoryId: string) (promotionSetId: string) =
        task {
            let parameters = ApplyPromotionSetParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PromotionSetId <- promotionSetId
            parameters.CorrelationId <- generateCorrelationId ()
            let! _ = PromotionSetIntegrationHelpers.postOkAsync "/promotion-set/apply" parameters
            return ()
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

    /// Writes a Reference of `route` (`/branch/save` or `/branch/assign`) for `root` on `branch`.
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

    /// A completed writer must survive Apply, even when it advanced the target without a PromotionSet terminal link.
    [<TestCase("Assign")>]
    [<TestCase("Promote")>]
    [<TestCase("PromotionSet")>]
    [<TestCase("Unchanged")>]
    member _.ApplyUsesReceivingPromotionAtStart(writer: string) =
        task {
            let repositoryId = repositoryIds[0]
            let! target = PromotionBaseHelpers.createBranchAsync repositoryId "ApplyTarget"
            let targetId = string target.BranchId
            let! initialFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "initial.txt" $"initial {Guid.NewGuid():N}"
            let! initialRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ initialFile ]
            let! initialId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" target initialRoot
            let! before = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let start = before.LatestPromotion
            Assert.That(start.ReferenceId, Is.EqualTo(initialId))
            Assert.That(start.DirectoryId, Is.EqualTo(initialRoot.DirectoryVersionId))

            /// Each set carries an independent, verified addition to the original tree.
            let computeAddition label addedFile =
                task {
                    let! promotion = BranchServerTestHelpers.createBasedPromotionAsync repositoryId label [ initialFile ] [ addedFile ]

                    let input =
                        {
                            BranchId = promotion.Receiving.BranchId
                            ReferenceId = promotion.PromotionReferenceId
                            DirectoryVersionId = promotion.PromotedRoot.DirectoryVersionId
                        }

                    let! computed = PromotionSetIntegrationHelpers.computeAsync repositoryId targetId input
                    Assert.That(computed.Steps.Head.OriginalBasePromotionReferenceId, Is.EqualTo(promotion.BaseReferenceId))
                    return computed
                }

            let! inputFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "input.txt" $"input {Guid.NewGuid():N}"
            let! computed = computeAddition "Input" inputFile
            let expected = ResizeArray<FileVersion>([ initialFile; inputFile ])

            if writer <> "Unchanged" then
                let! laterFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "target-later.txt" $"later {Guid.NewGuid():N}"
                expected.Add laterFile

                if writer = "PromotionSet" then
                    let! other = computeAddition "Other" laterFile
                    let! _ = PromotionSetIntegrationHelpers.applyAsync repositoryId other
                    ()
                else
                    let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ initialFile; laterFile ]

                    if writer = "Assign" then
                        let! _ = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" target root
                        ()
                    else
                        let! source = BranchServerTestHelpers.createBranchAsync repositoryId before $"Direct{Guid.NewGuid():N}"
                        let! _ = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" source root
                        let parameters = BranchServerTestHelpers.promoteParameters repositoryId before source start.ReferenceId (Guid.NewGuid()) root
                        let! status, body = BranchServerTestHelpers.promoteAsync parameters
                        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)

                    let! advanced = BranchServerTestHelpers.getBranchAsync repositoryId targetId
                    Assert.That(advanced.LatestPromotion.DirectoryId, Is.EqualTo(root.DirectoryVersionId))

            let! receiving = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let current = receiving.LatestPromotion
            let moved = writer <> "Unchanged"
            Assert.That(current.ReferenceId <> start.ReferenceId, Is.EqualTo(moved))
            let! applied = PromotionSetIntegrationHelpers.applyAsync repositoryId computed
            let! after = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let terminal = after.LatestPromotion
            let! result = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId terminal.DirectoryId

            let files =
                result.DirectoryVersion.Files
                |> Seq.map (fun file -> string file.RelativePath, file.Sha256Hash)
                |> Map.ofSeq

            let paths = files.Keys |> String.concat ","

            let expectedAttempt =
                computed.StepsComputationAttempt
                + (if moved then 1 else 0)

            TestContext.Out.WriteLine(
                $"writer={writer} initial={start.ReferenceId} receiving={current.ReferenceId} root={current.DirectoryId} terminal={terminal.ReferenceId} files={paths} attempts={computed.StepsComputationAttempt}/{applied.StepsComputationAttempt}"
            )

            Assert.Multiple (fun () ->
                Assert.That(applied.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                Assert.That(terminal.ReferenceId, Is.Not.EqualTo(current.ReferenceId))
                Assert.That(files.Count, Is.EqualTo(expected.Count))

                for file in expected do
                    Assert.That(files[string file.RelativePath], Is.EqualTo(file.Sha256Hash))

                Assert.That(
                    terminal.Links
                    |> Seq.contains (ReferenceLinkType.BasedOn current.ReferenceId),
                    Is.True
                )

                Assert.That(applied.StepsComputationAttempt, Is.EqualTo(expectedAttempt))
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

            let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId "expected-1249.txt" $"synthetic {Guid.NewGuid():N}\n"
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ file ]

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

    /// Promote records the base the source's work started from, and a PromotionSet applies exactly that work. The new
    /// file's bytes land on the target next to the target's own content, after the receiving Branch and the target
    /// have both moved on. The run-owned Branches and synthetic files are cleaned up with the fixture's Repository.
    [<Test>]
    member _.PromoteRecordsVerifiedBaseAndApplyKeepsNewFileAndExistingContent() =
        task {
            let repositoryId = repositoryIds[0]
            let expectedContent = $"synthetic 1249 {Guid.NewGuid():N}\n"
            let! receivingFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "receiving.txt" $"receiving {Guid.NewGuid():N}\n"
            let! newFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "expected-1249.txt" expectedContent

            let! promotion = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "Base" [ receivingFile ] [ newFile ]

            // The Promotion names the Promotion its work started from, and that base holds the receiving Branch's root
            // from before the work.
            let! promoted = BranchServerTestHelpers.getReferenceAsync repositoryId promotion.Receiving.BranchId promotion.PromotionReferenceId
            let! baseReference = BranchServerTestHelpers.getReferenceAsync repositoryId promotion.Receiving.BranchId promotion.BaseReferenceId

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(promoted.ReferenceType, Is.EqualTo(ReferenceType.Promotion))
                    Assert.That(promoted.DirectoryId, Is.EqualTo(promotion.PromotedRoot.DirectoryVersionId))

                    Assert.That(
                        promoted.Links |> Seq.toList,
                        Is.EqualTo(
                            [
                                ReferenceLinkType.BasedOn promotion.BaseReferenceId
                            ]
                        )
                    )

                    Assert.That(baseReference.DirectoryId, Is.EqualTo(promotion.BaseRoot.DirectoryVersionId))
                    Assert.That(promotion.Receiving.LatestPromotion.ReferenceId, Is.EqualTo(promotion.PromotionReferenceId)))
            )

            // The receiving Branch moves on. The Promotion's base stays the one its work started from.
            let! receivingLaterFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "receiving-later.txt" $"later {Guid.NewGuid():N}\n"

            let! receivingLaterRoot =
                BranchServerTestHelpers.saveRootWithFilesAsync
                    repositoryId
                    [
                        receivingFile
                        newFile
                        receivingLaterFile
                    ]

            let! receivingLaterId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" promotion.Receiving receivingLaterRoot
            let! receivingAfter = BranchServerTestHelpers.getBranchAsync repositoryId $"{promotion.Receiving.BranchId}"
            let! promotedAfterAdvance = BranchServerTestHelpers.getReferenceAsync repositoryId promotion.Receiving.BranchId promotion.PromotionReferenceId
            Assert.That(receivingAfter.LatestPromotion.ReferenceId, Is.EqualTo(receivingLaterId))

            Assert.That(
                promotedAfterAdvance.Links |> Seq.toList,
                Is.EqualTo(
                    [
                        ReferenceLinkType.BasedOn promotion.BaseReferenceId
                    ]
                )
            )

            // A target with its own content takes the Promotion.
            let! target = PromotionBaseHelpers.createBranchAsync repositoryId "BaseTarget"
            let! targetFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "target.txt" $"target {Guid.NewGuid():N}\n"
            let! targetRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ targetFile ]
            let! targetBaseId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" target targetRoot

            let! promotionSetId, status, body =
                PromotionBaseHelpers.submitInputsAsync
                    repositoryId
                    target
                    [
                        {
                            BranchId = promotion.Receiving.BranchId
                            ReferenceId = promotion.PromotionReferenceId
                            DirectoryVersionId = promotion.PromotedRoot.DirectoryVersionId
                        }
                    ]

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
            let! computed = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId
            Assert.That(computed.Steps[0].OriginalBasePromotionReferenceId, Is.EqualTo(promotion.BaseReferenceId))
            Assert.That(computed.Steps[0].OriginalBaseDirectoryVersionId, Is.EqualTo(promotion.BaseRoot.DirectoryVersionId))

            // Before that set applies, another PromotionSet moves the target on with a second file.
            let! laterBaseFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "later-base.txt" $"later base {Guid.NewGuid():N}\n"
            let! targetLaterFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "target-later.txt" $"target later {Guid.NewGuid():N}\n"
            let! laterPromotion = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "BaseLater" [ laterBaseFile ] [ targetLaterFile ]

            let! laterSetId, laterStatus, laterBody =
                PromotionBaseHelpers.submitInputsAsync
                    repositoryId
                    target
                    [
                        {
                            BranchId = laterPromotion.Receiving.BranchId
                            ReferenceId = laterPromotion.PromotionReferenceId
                            DirectoryVersionId = laterPromotion.PromotedRoot.DirectoryVersionId
                        }
                    ]

            Assert.That(laterStatus, Is.EqualTo(HttpStatusCode.OK), laterBody)
            do! PromotionBaseHelpers.applyOkAsync repositoryId laterSetId
            let! targetMoved = BranchServerTestHelpers.getBranchAsync repositoryId $"{target.BranchId}"
            let targetLaterId = targetMoved.LatestPromotion.ReferenceId
            Assert.That(targetLaterId, Is.Not.EqualTo(targetBaseId))

            // Apply recomputes the first set against the target's newer Promotion.
            do! PromotionBaseHelpers.applyOkAsync repositoryId promotionSetId

            let! applied = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId
            let! targetAfter = BranchServerTestHelpers.getBranchAsync repositoryId $"{target.BranchId}"
            let terminal = targetAfter.LatestPromotion
            let! terminalRoot = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId terminal.DirectoryId

            let filesByPath =
                terminalRoot.DirectoryVersion.Files
                |> Seq.map (fun file -> string file.RelativePath, file)
                |> Map.ofSeq

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(applied.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                    Assert.That(applied.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some targetLaterId))
                    Assert.That(applied.Steps[0].OriginalBasePromotionReferenceId, Is.EqualTo(promotion.BaseReferenceId))

                    Assert.That(
                        terminal.Links
                        |> Seq.contains (ReferenceLinkType.BasedOn targetLaterId),
                        Is.True,
                        $"{terminal.Links}"
                    )

                    Assert.That(
                        filesByPath.Keys |> Seq.sort |> Seq.toList,
                        Is.EqualTo(
                            [
                                "expected-1249.txt"
                                "target-later.txt"
                                "target.txt"
                            ]
                        )
                    )

                    Assert.That(filesByPath["target.txt"].Sha256Hash, Is.EqualTo(targetFile.Sha256Hash))
                    Assert.That(filesByPath["target-later.txt"].Sha256Hash, Is.EqualTo(targetLaterFile.Sha256Hash)))
            )

            let! appliedBytes = PromotionBaseHelpers.downloadFileAsync repositoryId filesByPath["expected-1249.txt"]
            Assert.That(Text.Encoding.UTF8.GetString(appliedBytes), Is.EqualTo(expectedContent))
        }

    /// Promote checks its source and base when it publishes. A missing source or base, a source that isn't a child, a
    /// source no longer based on the supplied Promotion, work older than the source's base, a receiving Branch that has
    /// moved past the base, and a different request under an existing ReferenceId are each refused and write nothing.
    /// The same request again returns the Promotion it already made.
    [<Test>]
    member _.PromoteRefusesUnprovenBasesAndKeepsSameRequestRetries() =
        task {
            let repositoryId = repositoryIds[0]
            let! baseFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "receiving.txt" $"receiving {Guid.NewGuid():N}\n"
            let! addedFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "expected-1249.txt" $"synthetic {Guid.NewGuid():N}\n"
            let! promotion = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "Refuse" [ baseFile ] [ addedFile ]
            let receiving = promotion.Receiving
            let source = promotion.Source

            /// Promotes `root` from `from` into the receiving Branch and requires a 400 with `expected`.
            let assertRefused (from: Branch.BranchDto) basedOn referenceId root (expected: BranchError) =
                task {
                    let! status, body =
                        BranchServerTestHelpers.promoteAsync (BranchServerTestHelpers.promoteParameters repositoryId receiving from basedOn referenceId root)

                    Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), body)
                    Assert.That((deserialize<GraceError> body).Error, Is.EqualTo(BranchError.getErrorMessage expected), body)
                }

            // The same request again returns the Promotion it already made.
            let! retryStatus, retryBody =
                BranchServerTestHelpers.promoteAsync (
                    BranchServerTestHelpers.promoteParameters
                        repositoryId
                        receiving
                        source
                        promotion.BaseReferenceId
                        promotion.PromotionReferenceId
                        promotion.PromotedRoot
                )

            Assert.That(retryStatus, Is.EqualTo(HttpStatusCode.OK), retryBody)

            // A request without the source or the base.
            do!
                assertRefused
                    { source with BranchId = BranchId.Empty }
                    promotion.BaseReferenceId
                    (Guid.NewGuid())
                    promotion.PromotedRoot
                    PromoteSourceAndBaseAreRequired

            do! assertRefused source ReferenceId.Empty (Guid.NewGuid()) promotion.PromotedRoot PromoteSourceAndBaseAreRequired

            // A source that isn't a child of the receiving Branch.
            let! stranger = PromotionBaseHelpers.createBranchAsync repositoryId "RefuseStranger"
            do! assertRefused stranger promotion.PromotionReferenceId (Guid.NewGuid()) promotion.PromotedRoot PromoteSourceIsNotAChild

            // After the source rebases onto the new Promotion, its earlier commit is older than its base.
            let! rebased = BranchServerTestHelpers.rebaseBranchAsync repositoryId source promotion.PromotionReferenceId
            Assert.That(rebased.BasedOn.ReferenceId, Is.EqualTo(promotion.PromotionReferenceId))
            do! assertRefused rebased promotion.PromotionReferenceId (Guid.NewGuid()) promotion.PromotedRoot PromotedWorkIsNotFromSuppliedBase

            // The source is no longer based on the Promotion it started from.
            do! assertRefused rebased promotion.BaseReferenceId (Guid.NewGuid()) promotion.PromotedRoot PromoteSourceIsNotBasedOnSuppliedPromotion

            // New work on the source, then the receiving Branch moves past the source's base.
            let! nextFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "next.txt" $"next {Guid.NewGuid():N}\n"
            let! nextRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ baseFile; addedFile; nextFile ]
            let! _ = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" rebased nextRoot
            let! advancedId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" receiving promotion.BaseRoot

            // A different request under the existing Promotion's ReferenceId.
            do! assertRefused rebased promotion.PromotionReferenceId promotion.PromotionReferenceId nextRoot PromotionAlreadyExistsWithDifferentContent

            // The source's base is no longer the receiving Branch's latest Promotion.
            do! assertRefused rebased promotion.PromotionReferenceId (Guid.NewGuid()) nextRoot BranchIsNotBasedOnLatestPromotion

            let! receivingAfter = BranchServerTestHelpers.getBranchAsync repositoryId $"{receiving.BranchId}"
            Assert.That(receivingAfter.LatestPromotion.ReferenceId, Is.EqualTo(advancedId))
        }
