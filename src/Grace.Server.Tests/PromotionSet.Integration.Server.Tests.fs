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
    let scoped<'T when 'T :> PromotionSetParameters> (parameters: 'T) repositoryId promotionSetId : 'T =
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

        let returnValue = document.RootElement |> requireProperty "ReturnValue"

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

                (properties |> requireProperty "ActorId").GetString())
            |> Seq.toArray

        Assert.That(eventNames, Is.EqualTo<string array>(expectedNames))
        Assert.That(actorIds |> Array.forall ((=) promotionSetId), Is.True)

    /// Asserts a PromotionSet DTO response serialized successfully with authoritative route identity and visibility metadata.
    let assertPromotionSetDtoPayload
        (body: string)
        (promotionSetId: string)
        (ownerId: string)
        (organizationId: string)
        (repositoryId: string)
        (targetBranchId: string)
        =
        use document = JsonDocument.Parse(body)

        let returnValue = document.RootElement |> requireProperty "ReturnValue"

        let className = (returnValue |> requireProperty "Class").GetString()

        Assert.That(className, Is.EqualTo("PromotionSetDto"))

        Assert.That((returnValue |> requireProperty "PromotionSetId").GetString(), Is.EqualTo(promotionSetId), body)

        Assert.That((returnValue |> requireProperty "OwnerId").GetString(), Is.EqualTo(ownerId), body)

        Assert.That((returnValue |> requireProperty "OrganizationId").GetString(), Is.EqualTo(organizationId), body)

        Assert.That((returnValue |> requireProperty "RepositoryId").GetString(), Is.EqualTo(repositoryId), body)

        Assert.That((returnValue |> requireProperty "TargetBranchId").GetString(), Is.EqualTo(targetBranchId), body)

        returnValue |> requireProperty "Visibility" |> ignore

        returnValue |> requireProperty "Ownership" |> ignore

        returnValue |> requireProperty "Status" |> ignore

    /// Gets promotion set from the running test server.
    let getPromotionSetAsync repositoryId promotionSetId targetBranchId =
        task {
            let parameters = scoped (GetPromotionSetParameters()) repositoryId promotionSetId
            let! body = postOkAsync "/promotion-set/get" parameters

            let dto = (deserialize<GraceReturnValue<PromotionSetDto>> body).ReturnValue

            assertPromotionSetDtoPayload body promotionSetId ownerId organizationId repositoryId targetBranchId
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

    /// Requires conflict resolution to reject a set that is not blocked.
    let resolveConflictsBadRequestAsync repositoryId promotionSetId stepId =
        let parameters = scoped (ResolvePromotionSetConflictsParameters()) repositoryId promotionSetId
        parameters.StepId <- stepId
        parameters.BlockedCorrelationId <- "previous-block"

        parameters.Decisions <-
            [
                {
                    FilePath = "src/app.fs"
                    Accepted = true
                    OverrideContentArtifactId = Option.None
                    SelectedVersion = System.Text.Json.Serialization.Skippable.Skip
                }
            ]

        postBadRequestContainsAsync $"/promotion-set/{promotionSetId}/resolve-conflicts" parameters "PromotionSet is not blocked for conflict resolution."

    /// Read the complete conflict and require the block reported by the failed command.
    let readBlock (body: string) (expectedCorrelationId: string) =
        use document = JsonDocument.Parse body
        let report = document.RootElement.GetProperty("Properties").GetProperty("ConflictInspection").GetRawText()
        let inspection = deserialize<ConflictInspection> report
        let dto = (deserialize<GraceReturnValue<PromotionSetDto>> body).ReturnValue
        Assert.That(dto.Status, Is.EqualTo PromotionSetStatus.Blocked)
        Assert.That(dto.StepsComputationStatus, Is.EqualTo StepsComputationStatus.ComputeFailed)
        Assert.That(inspection.PromotionSetId, Is.EqualTo dto.PromotionSetId)
        Assert.That(inspection.StepId, Is.EqualTo (List.exactlyOne dto.Steps).StepId)
        Assert.That(inspection.BlockedCorrelationId, Is.Not.Empty)
        Assert.That(inspection.BlockedCorrelationId, Is.EqualTo expectedCorrelationId)
        Assert.That(inspection.Complete, Is.True)
        Assert.That(string (List.exactlyOne inspection.Entries).RelativePath, Is.EqualTo "conflict.txt")
        inspection

    /// Record just the events, excluding the correlation ID of each read.
    let eventHistory (body: string) =
        use document = JsonDocument.Parse body
        document.RootElement.GetProperty("ReturnValue").GetRawText()

    /// Upload the exact replacement bytes through the Artifact's write URI.
    let uploadOverrideAsync repositoryId (payload: byte array) =
        task {
            let parameters =
                Parameters.Artifact.CreateArtifactParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    ArtifactType = "ValidationOutput",
                    MimeType = "text/plain",
                    Size = int64 payload.Length,
                    Sha256 = "",
                    CorrelationId = generateCorrelationId ()
                )

            let! body = postOkAsync "/artifact/create" parameters
            let artifact = (deserialize<GraceReturnValue<Artifact.ArtifactCreateResult>> body).ReturnValue
            use stream = new IO.MemoryStream(payload, writable = false)
            let! _ = Azure.Storage.Blobs.Specialized.BlockBlobClient(artifact.UploadUri).UploadAsync(stream)
            return artifact.ArtifactId
        }

    /// Build the decision from the inspection the caller actually saw.
    let decision repositoryId setId (inspection: ConflictInspection) artifactId =
        let parameters = scoped (ResolvePromotionSetConflictsParameters()) repositoryId setId
        parameters.StepId <- string inspection.StepId
        parameters.BlockedCorrelationId <- inspection.BlockedCorrelationId

        parameters.Decisions <-
            [
                {
                    FilePath = string (List.exactlyOne inspection.Entries).RelativePath
                    Accepted = true
                    OverrideContentArtifactId = Some artifactId
                    SelectedVersion = System.Text.Json.Serialization.Skippable.Skip
                }
            ]

        parameters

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
    /// Reads one file's bytes in `referenceId` through `/storage/getDownloadUri`. The fixture stores files gzipped, as the CLI does.
    let downloadFileAsync (repositoryId: string) (referenceId: ReferenceId) (file: FileVersion) =
        task {
            let parameters = Parameters.Storage.GetDownloadUriParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ReferenceId <- referenceId
            parameters.RelativePath <- file.RelativePath
            parameters.Sha256Hash <- file.Sha256Hash
            parameters.Blake3Hash <- file.Blake3Hash
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/storage/getDownloadUri", createJsonContent parameters)
            let! downloadUri = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), downloadUri)

            let! content = Azure.Storage.Blobs.BlobClient(Uri(downloadUri)).DownloadContentAsync()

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

    /// Only an eligible, visible Promotion can reach base verification and leave a failed computation.
    let assertRefusedAsync
        (repositoryId: string)
        (targetBranch: Branch.BranchDto)
        (promotionSetId: string)
        (status: HttpStatusCode)
        (body: string)
        (expectedMessage: string)
        =
        task {
            Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That((deserialize<GraceError> body).Error, Is.EqualTo(expectedMessage), body)

            let! promotionSet = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId $"{targetBranch.BranchId}"
            Assert.That(promotionSet.Status, Is.Not.EqualTo(PromotionSetStatus.Succeeded))

            if expectedMessage = Grace.Actors.PromotionSet.InputPromotionNotFoundMessage then
                let! events = PromotionSetIntegrationHelpers.getEventsAsync repositoryId promotionSetId
                PromotionSetIntegrationHelpers.assertEventSequence events promotionSetId [| "created" |]
                Assert.That(promotionSet.Steps, Is.Empty)
                Assert.That(promotionSet.Status, Is.EqualTo(PromotionSetStatus.Ready))
                Assert.That(promotionSet.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.NotComputed))
            else
                Assert.That(promotionSet.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.ComputeFailed))
                let! _ = PromotionSetIntegrationHelpers.applyBadRequestAsync repositoryId promotionSetId expectedMessage
                return ()
        }

/// Covers promotion set route scenarios.
[<NonParallelizable>]
type PromotionSetRouteIntegrationTests() =

    /// A recompute invalidates the first decision. Only the refreshed decision may supply the published bytes.
    [<Test>]
    member _.ResolveConflictsPublishesOnlyTheCurrentOverride() =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "Override"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId testUserId "RepositoryAdmin"
            let! branch, pointer, assignedId, assignedRoot = BranchServerTestHelpers.conflictingPromotionAsync repositoryId Threading.CancellationToken.None
            let branchId = string branch.BranchId

            /// The receiving Branch must keep its assigned Promotion until Apply.
            let assertUnchangedAsync () =
                task {
                    let! receiving = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                    Assert.That(receiving.LatestPromotion.ReferenceId, Is.EqualTo assignedId)
                    Assert.That(receiving.LatestPromotion.DirectoryId, Is.EqualTo assignedRoot)
                }

            let! setId, status, body = PromotionBaseHelpers.submitInputsAsync repositoryId branch [ pointer ]
            Assert.That(status, Is.EqualTo HttpStatusCode.BadRequest, body)
            let firstId = (deserialize<GraceError> body).CorrelationId

            /// Ask for the current block without supplying a previous page's ID.
            let inspect expectedId =
                task {
                    let parameters = PromotionSetIntegrationHelpers.scoped (GetPromotionSetParameters()) repositoryId setId
                    parameters.ConflictInspection <- Some { BlockedCorrelationId = ""; Offset = 0; PageSize = 10; Path = "" }
                    let! response = PromotionSetIntegrationHelpers.postOkAsync "/promotion-set/get" parameters
                    let block = PromotionSetIntegrationHelpers.readBlock response expectedId
                    Assert.That(string block.PromotionSetId, Is.EqualTo setId)
                    return block
                }

            let! first = inspect firstId
            do! assertUnchangedAsync ()
            let bytes = Text.Encoding.UTF8.GetBytes($"resolved café {setId}\r\nlast line")
            let! artifactId = PromotionSetIntegrationHelpers.uploadOverrideAsync repositoryId bytes
            /// Keep the Artifact fixed across both attempts.
            let decide inspection = PromotionSetIntegrationHelpers.decision repositoryId setId inspection artifactId
            let obsolete = decide first
            let recompute = PromotionSetIntegrationHelpers.scoped (RecomputePromotionSetParameters()) repositoryId setId
            recompute.Reason <- "Recheck the same conflict"
            use! response = PromotionSetIntegrationHelpers.postAsync "/promotion-set/recompute" (createJsonContent recompute)
            let! error = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.BadRequest, error)
            let currentId = (deserialize<GraceError> error).CorrelationId
            Assert.That(currentId, Is.Not.EqualTo firstId)
            do! assertUnchangedAsync ()
            let route = $"/promotion-set/{setId}/resolve-conflicts"
            /// Read the saved events on each side of the rejected request.
            let events () = PromotionSetIntegrationHelpers.getEventsAsync repositoryId setId
            let! before = events ()

            let! _ =
                PromotionSetIntegrationHelpers.postBadRequestContainsAsync
                    route
                    obsolete
                    "Decisions do not match the current blocked step. Inspect conflicts again."

            let! after = events ()
            Assert.That(PromotionSetIntegrationHelpers.eventHistory after, Is.EqualTo(PromotionSetIntegrationHelpers.eventHistory before))
            let! current = inspect currentId
            Assert.That(current.StepId, Is.EqualTo first.StepId)
            do! assertUnchangedAsync ()
            let! _ = PromotionSetIntegrationHelpers.postOkAsync route (decide current)
            let! resolved = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
            Assert.That(resolved.Status, Is.EqualTo PromotionSetStatus.Ready)
            Assert.That(resolved.StepsComputationStatus, Is.EqualTo StepsComputationStatus.Computed)
            let step = List.exactlyOne resolved.Steps
            Assert.That(step.StepId, Is.EqualTo current.StepId)
            do! assertUnchangedAsync ()

            // The download route needs a Reference. Apply and verify it publishes the root we inspected.
            do! PromotionBaseHelpers.applyOkAsync repositoryId setId
            let! applied = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
            Assert.That(applied.Status, Is.EqualTo PromotionSetStatus.Succeeded)
            let! published = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let terminal = published.LatestPromotion
            Assert.That(terminal.DirectoryId, Is.EqualTo step.AppliedDirectoryVersionId)
            let! root = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId terminal.DirectoryId

            // The incoming Promotion left receiving.txt unchanged, so it stays absent here.
            let file = root.DirectoryVersion.Files |> Seq.exactlyOne
            Assert.That(string file.RelativePath, Is.EqualTo "conflict.txt")

            let! actual = PromotionBaseHelpers.downloadFileAsync repositoryId terminal.ReferenceId file
            Assert.That(actual, Is.EqualTo bytes)
        }

    /// Verifies the promotion set lifecycle preserves state events projection order and guarded mutations scenario.
    [<Test>]
    member _.PromotionSetLifecyclePreservesStateEventsProjectionOrderAndGuardedMutations() =
        task {
            let repositoryId = repositoryIds[0]
            let targetBranchId = repositoryDefaultBranchIds[0]
            let! promotionSetId = PromotionSetIntegrationHelpers.createAsync repositoryId targetBranchId

            let! created = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId targetBranchId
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

            let! updated = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId targetBranchId
            Assert.That(updated.Status, Is.EqualTo(PromotionSetStatus.Ready))
            Assert.That(updated.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.Computed))
            Assert.That(updated.Steps, Is.Empty)
            Assert.That(updated.DeletedAt.IsNone, Is.True)

            let! eventsBeforeDelete = PromotionSetIntegrationHelpers.getEventsAsync repositoryId promotionSetId

            PromotionSetIntegrationHelpers.assertEventSequence eventsBeforeDelete promotionSetId [| "created"; "recomputeStarted"; "stepsUpdated" |]

            let! _ = PromotionSetIntegrationHelpers.resolveConflictsBadRequestAsync repositoryId promotionSetId (string (Guid.NewGuid()))
            let! _ = PromotionSetIntegrationHelpers.applyBadRequestAsync repositoryId promotionSetId "PromotionSet does not have any steps to apply."

            do! PromotionSetIntegrationHelpers.deleteAsync repositoryId promotionSetId
            let! deleted = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId targetBranchId
            Assert.That(deleted.Status, Is.EqualTo(updated.Status))
            Assert.That(deleted.StepsComputationStatus, Is.EqualTo(updated.StepsComputationStatus))
            Assert.That(deleted.Steps, Is.EqualTo(updated.Steps))
            Assert.That(deleted.DeletedAt.IsSome, Is.True)
            Assert.That(deleted.DeleteReason, Is.EqualTo("integration lifecycle cleanup"))

            let! eventsAfterDelete = PromotionSetIntegrationHelpers.getEventsAsync repositoryId promotionSetId

            PromotionSetIntegrationHelpers.assertEventSequence
                eventsAfterDelete
                promotionSetId
                [| "created"; "recomputeStarted"; "stepsUpdated"; "logicalDeleted" |]
        }

    /// Issue #1562: the first Apply on a Branch with an approval policy saves the whole ApprovalRequest and promotes
    /// nothing. Once the required responder approves that request, the same Apply succeeds. The policy lives in
    /// Grace.Server's memory and covers only the Branch made here, so it needs no cleanup.
    [<Test>]
    member _.ApplyAsksForApprovalAndSucceedsOnceTheRequiredResponderApproves() =
        task {
            let repositoryId = repositoryIds[0]
            let! receiving, promotionSetId = EventingIntegrationHelpers.createVisiblePromotionSetAsync ()
            let receivingId = $"{receiving.BranchId}"
            let! before = BranchServerTestHelpers.getBranchAsync repositoryId receivingId

            // Alice holds only the responder role. The test user, who applies, isn't the required responder.
            let aliceId = $"{Guid.NewGuid()}"
            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId receivingId aliceId "BranchApprovalResponder"
            use alice = BranchServerTestHelpers.createClientWithUserId aliceId

            let create = ApprovalTestHelpers.createPolicyParameters repositoryId receivingId
            create.RequiredResponder <- $"user:{aliceId}"
            create.TimeoutSeconds <- Nullable 3600
            let! createBody = PromotionSetIntegrationHelpers.postOkAsync "/approval/policy/create" create

            let policy = (deserialize<GraceReturnValue<Webhooks.ApprovalPolicy>> createBody).ReturnValue

            let! _ =
                PromotionSetIntegrationHelpers.postOkAsync
                    "/approval/policy/enable"
                    (ApprovalTestHelpers.showPolicyParameters repositoryId receivingId $"{policy.ApprovalPolicyId}")

            let apply = ApplyPromotionSetParameters()
            apply.OwnerId <- ownerId
            apply.OrganizationId <- organizationId
            apply.RepositoryId <- repositoryId
            apply.PromotionSetId <- $"{promotionSetId}"
            apply.CorrelationId <- generateCorrelationId ()
            use! firstResponse = PromotionSetIntegrationHelpers.postAsync "/promotion-set/apply" (createJsonContent apply)
            let! firstBody = firstResponse.Content.ReadAsStringAsync()
            let firstError = deserialize<GraceError> firstBody

            // Whatever the first Apply answers, it must not promote.
            Assert.That(firstResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), firstBody)
            let! promotionSet = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId $"{promotionSetId}" receivingId
            Assert.That(promotionSet.Status, Is.EqualTo(PromotionSetStatus.Ready), firstBody)
            let! afterFirst = BranchServerTestHelpers.getBranchAsync repositoryId receivingId
            Assert.That(afterFirst.LatestPromotion.ReferenceId, Is.EqualTo(before.LatestPromotion.ReferenceId), firstBody)

            Assert.That(
                firstError.Error,
                Is.EqualTo("Approval is required before apply can continue."),
                $"The first Apply must save an ApprovalRequest and ask for approval. {firstBody}"
            )

            let expected =
                { Webhooks.ApprovalRequest.Default with
                    ApprovalPolicyId = policy.ApprovalPolicyId
                    ApprovalPolicyVersion = policy.Version
                    Subject = "promotion"
                    Scope =
                        { Webhooks.ApprovalScope.Default with
                            OwnerId = Guid.Parse ownerId
                            OrganizationId = Guid.Parse organizationId
                            RepositoryId = Guid.Parse repositoryId
                            TargetBranchId = receiving.BranchId
                            PromotionSetId = Option.Some promotionSetId
                            StepsComputationAttempt = Option.Some promotionSet.StepsComputationAttempt
                            ApprovalPolicyId = Option.Some policy.ApprovalPolicyId
                            ApprovalPolicyVersion = Option.Some policy.Version
                        }
                    RequiredResponder = $"user:{aliceId}"
                    CreatedBy = UserId testUserId
                }

            let requestId = $"{Grace.Server.ApprovalStore.buildGeneratedApprovalRequestId expected}"
            let value = firstError.Properties["ApprovalSummary"] :?> JsonElement
            Assert.That(value.ValueKind, Is.EqualTo(JsonValueKind.Object))
            let summary = deserialize<Webhooks.PromotionSetApprovalSummary>(value.GetRawText())
            Assert.That(summary.State, Is.EqualTo(Webhooks.PromotionSetApprovalState.Pending))
            Assert.That(summary.ApprovalRequestId, Is.EqualTo(Some(Guid.Parse requestId)))
            Assert.That(summary.RequiredResponder, Is.EqualTo(Some create.RequiredResponder))

            /// Posts one ApprovalRequest route as Alice and requires success.
            let postAsAlice (route: string) parameters =
                task {
                    use! response = alice.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
                    return body
                }

            let! shownBody =
                postAsAlice
                    "/approval/request/show"
                    (ApprovalTestHelpers.requestParameters<Parameters.Approval.ShowApprovalRequestParameters> repositoryId receivingId requestId)

            let saved = (deserialize<GraceReturnValue<Webhooks.ApprovalRequest>> shownBody).ReturnValue

            Assert.That(
                saved,
                Is.EqualTo
                    { expected with
                        ApprovalRequestId = Guid.Parse requestId
                        CreatedAt = saved.CreatedAt
                        ExpiresAt = Option.Some(saved.CreatedAt.Plus(NodaTime.Duration.FromSeconds 3600.0))
                    }
            )

            let approve = ApprovalTestHelpers.requestParameters<Parameters.Approval.ApproveApprovalRequestParameters> repositoryId receivingId requestId
            approve.Reason <- "looks good"
            let! approvedBody = postAsAlice "/approval/request/approve" approve

            let approved = (deserialize<GraceReturnValue<Webhooks.ApprovalRequest>> approvedBody).ReturnValue

            Assert.That(approved.ApprovalRequestId, Is.EqualTo(saved.ApprovalRequestId), approvedBody)
            Assert.That(approved.Status, Is.EqualTo(Webhooks.ApprovalRequestStatus.Approved), approvedBody)
            Assert.That(approved.Decision.IsSome, Is.True, approvedBody)
            Assert.That(approved.Decision.Value.Decision, Is.EqualTo(Webhooks.ApprovalDecision.Approve), approvedBody)
            Assert.That(approved.Decision.Value.DecidedBy, Is.EqualTo(UserId aliceId), approvedBody)

            // This requires 200, a Succeeded PromotionSet and exactly one Applied event.
            let! terminalReferenceId = EventingIntegrationHelpers.applyVisiblePromotionSetAsync promotionSetId
            let! afterSecond = BranchServerTestHelpers.getBranchAsync repositoryId receivingId
            Assert.That(afterSecond.LatestPromotion.ReferenceId, Is.EqualTo(terminalReferenceId))

            let! historyBody =
                postAsAlice
                    "/approval/request/history"
                    (ApprovalTestHelpers.requestParameters<Parameters.Approval.ApprovalRequestHistoryParameters> repositoryId receivingId requestId)

            let history = (deserialize<GraceReturnValue<Webhooks.ApprovalRequest array>> historyBody).ReturnValue

            Assert.That(
                history |> Array.map (fun request -> request.Status),
                Is.EqualTo(
                    [|
                        Webhooks.ApprovalRequestStatus.Pending
                        Webhooks.ApprovalRequestStatus.Approved
                    |]
                ),
                "The second Apply must reuse the approved request."
            )

            let decision = history[1].Decision.Value
            Assert.That(decision.Decision, Is.EqualTo(Webhooks.ApprovalDecision.Approve))
            Assert.That(decision.DecidedBy, Is.EqualTo(UserId aliceId))
            Assert.That(decision.Reason, Is.EqualTo(Option.Some "looks good"))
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

            do!
                PromotionBaseHelpers.assertRefusedAsync
                    repositoryId
                    target
                    saveSetId
                    saveStatus
                    saveBody
                    Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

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
                    target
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
                    target
                    mismatchedSetId
                    mismatchedStatus
                    mismatchedBody
                    Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

            do!
                PromotionBaseHelpers.assertRefusedAsync
                    repositoryId
                    target
                    unknownSetId
                    unknownStatus
                    unknownBody
                    Grace.Actors.PromotionSet.InputPromotionNotFoundMessage

            Assert.That(mismatchedBody, Does.Not.Contain($"{receiving.BranchId}"))
            Assert.That(mismatchedBody, Does.Not.Contain($"{root.DirectoryVersionId}"))
        }

    /// A contributor can submit a visible Promotion. A private Promotion must look missing and leave the set unchanged.
    [<Test>]
    member _.HiddenPromotionInputsAnswerAsMissingAndStoreNothing() =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "PromotionInput"
            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            let writerId = string (Guid.NewGuid())
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId writerId "RepositoryContributor"
            use writer = BranchServerTestHelpers.createClientWithUserId writerId
            let! mainId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId mainId

            let! privateId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync Client repositoryId main $"PrivateInput{Guid.NewGuid():N}" "Private" "ContributorOwned"

            let! receiving = BranchServerTestHelpers.waitForBranchAsync repositoryId privateId
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId receiving
            do! BranchServerTestHelpers.enableAssignAsync repositoryId receiving
            let! original = BranchServerTestHelpers.uploadTextFileAsync repositoryId "original.txt" $"original {Guid.NewGuid():N}"
            let! addition = BranchServerTestHelpers.uploadTextFileAsync repositoryId "added.txt" $"added {Guid.NewGuid():N}"
            let! baseRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ original ]
            let! assignedId = PromotionBaseHelpers.createReferenceAsync repositoryId "/branch/assign" receiving baseRoot
            let! withBase = BranchServerTestHelpers.getBranchAsync repositoryId privateId

            let! childId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync Client repositoryId withBase $"Child{Guid.NewGuid():N}" "Private" "ContributorOwned"

            let! child = BranchServerTestHelpers.waitForBranchAsync repositoryId childId
            Assert.That(child.BasedOn.ReferenceId, Is.EqualTo(assignedId))
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ original; addition ]
            let! _ = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" child root
            let promotedId = Guid.NewGuid()

            let! status, body =
                BranchServerTestHelpers.promoteAsync (BranchServerTestHelpers.promoteParameters repositoryId withBase child assignedId promotedId root)

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
            let! stored = BranchServerTestHelpers.getBranchAsync repositoryId privateId
            Assert.That(stored.LatestPromotion.ReferenceId, Is.EqualTo(promotedId))

            for promotion in [ withBase.LatestPromotion; stored.LatestPromotion ] do
                Assert.That(promotion.Visibility, Is.EqualTo(Grace.Types.Visibility.ResourceVisibility.Private))
                Assert.That(promotion.Ownership, Is.EqualTo(Grace.Types.Visibility.ResourceOwnership.ContributorOwned))

            use! outside = BranchServerTestHelpers.getBranchResponseAsync writer repositoryId privateId
            do! BranchServerTestHelpers.assertBadRequestGraceError (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) outside

            let! branch = PromotionBaseHelpers.createBranchAsync repositoryId "InputDestination"
            let! _ = PromotionBaseHelpers.createReferenceAsync repositoryId "/branch/assign" branch baseRoot
            let branchId = string branch.BranchId
            let hidden = { BranchId = receiving.BranchId; ReferenceId = promotedId; DirectoryVersionId = root.DirectoryVersionId }
            let baseless = { hidden with ReferenceId = assignedId; DirectoryVersionId = baseRoot.DirectoryVersionId }

            let! visible = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "VisibleInput" [ original ] [ addition ]

            let publicPointer =
                {
                    BranchId = visible.Receiving.BranchId
                    ReferenceId = visible.PromotionReferenceId
                    DirectoryVersionId = visible.PromotedRoot.DirectoryVersionId
                }

            Assert.That(visible.Receiving.LatestPromotion.Visibility, Is.EqualTo(Grace.Types.Visibility.ResourceVisibility.Public))
            let missing = { publicPointer with ReferenceId = Guid.NewGuid() }

            /// Submit the whole replacement and read back the state and event history.
            let submit (client: HttpClient) label setId pointers =
                task {
                    let parameters = UpdatePromotionSetInputPromotionsParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.PromotionSetId <- setId
                    parameters.PromotionPointers <- pointers
                    parameters.CorrelationId <- generateCorrelationId ()
                    use! response = client.PostAsync("/promotion-set/update-input-promotions", createJsonContent parameters)
                    let! responseBody = response.Content.ReadAsStringAsync()
                    let! events = PromotionSetIntegrationHelpers.getEventsAsync repositoryId setId
                    let! dto = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId

                    TestContext.Out.WriteLine(
                        $"{label} set={setId} status={int response.StatusCode} computation={dto.StepsComputationStatus} steps={dto.Steps.Length}"
                    )

                    return setId, response.StatusCode, responseBody, events, dto
                }

            /// Use a separate set for each initial submission.
            let fresh client label pointer =
                task {
                    let! setId = PromotionSetIntegrationHelpers.createAsync repositoryId branchId
                    return! submit client label setId [ pointer ]
                }

            let! unknown = fresh writer "unknown" missing
            let! privateInput = fresh writer "private" hidden
            let! privateAssign = fresh writer "private assign" baseless
            let! publicInput = fresh writer "visible" publicPointer
            let! ownerInput = fresh Client "same private input as creator" hidden

            /// An unrelated validation error or a successful no-op cannot satisfy the control.
            let assertComputed (pointer: PromotionPointer) (_, status: HttpStatusCode, body: string, _, dto: PromotionSetDto) =
                Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
                Assert.That(dto.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.Computed))

                Assert.That(dto.Steps |> List.map (fun step -> step.OriginalPromotion), Is.EqualTo([ pointer ]))

            assertComputed publicPointer publicInput
            assertComputed hidden ownerInput
            let _, missingStatus, missingBody, _, _ = unknown
            Assert.That(missingStatus, Is.EqualTo(HttpStatusCode.BadRequest), missingBody)
            let expected = (deserialize<GraceError> missingBody).Error
            Assert.That(expected, Is.EqualTo(Grace.Actors.PromotionSet.InputPromotionNotFoundMessage))

            let existingId, _, _, _, computed = publicInput

            for unavailable in [ hidden; missing ] do
                let! _, status, body, events, dto = submit writer "replacement" existingId [ publicPointer; unavailable ]
                Assert.That(status, Is.EqualTo(missingStatus), body)
                Assert.That((deserialize<GraceError> body).Error, Is.EqualTo(expected), body)

                PromotionSetIntegrationHelpers.assertEventSequence
                    events
                    existingId
                    [| "created"; "inputPromotionsUpdated"; "recomputeStarted"; "stepsUpdated" |]

                Assert.That(dto.Steps, Is.EqualTo(computed.Steps))
                Assert.That(dto.Status, Is.EqualTo(computed.Status))
                Assert.That(dto.StepsComputationStatus, Is.EqualTo(computed.StepsComputationStatus))

            for setId, status, body, events, dto in [ unknown; privateInput; privateAssign ] do
                Assert.That(status, Is.EqualTo(missingStatus), body)
                Assert.That((deserialize<GraceError> body).Error, Is.EqualTo(expected), body)
                PromotionSetIntegrationHelpers.assertEventSequence events setId [| "created" |]
                Assert.That(dto.Status, Is.EqualTo(PromotionSetStatus.Ready))
                Assert.That(dto.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.NotComputed))
                Assert.That(dto.Steps, Is.Empty)
        }

    /// Computes three additions in submission order and checks the recorded Applied event against the receiving Branch and terminal Reference.
    [<Test>]
    member _.ThreeInputApplyPublishesTheComputedTree() =
        task {
            let repositoryId = repositoryIds[0]
            // Give this fixture its own public Branch and content absent from every input base.
            let! mainId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId mainId

            let! branchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync Client repositoryId main $"ThreeInput{Guid.NewGuid():N}" "Public" "RepositoryOwned"

            let! branch = BranchServerTestHelpers.waitForBranchAsync repositoryId branchId
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId branch
            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch
            let! original = BranchServerTestHelpers.uploadTextFileAsync repositoryId "original.txt" $"original {Guid.NewGuid():N}"
            let! targetFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "target.txt" $"target {Guid.NewGuid():N}"
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ targetFile ]
            let! initialId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" branch root
            let! assigned = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            let initial = assigned.LatestPromotion

            TestContext.Out.WriteLine(
                $"initial={initial.ReferenceId} repository={initial.RepositoryId} branch={initial.BranchId} visibility={initial.Visibility} ownership={initial.Ownership}"
            )

            Assert.That(initial.ReferenceId, Is.EqualTo(initialId))
            Assert.That(initial.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
            Assert.That(initial.BranchId, Is.EqualTo(Guid.Parse(branchId)))
            Assert.That(initial.Visibility, Is.EqualTo(Grace.Types.Visibility.ResourceVisibility.Public))
            Assert.That(initial.Ownership, Is.EqualTo(Grace.Types.Visibility.ResourceOwnership.RepositoryOwned))

            /// Creates a verified Promotion that adds one distinct file to the shared content.
            let input label =
                task {
                    let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId $"{label}.txt" $"{label} {Guid.NewGuid():N}"
                    let! promotion = BranchServerTestHelpers.createBasedPromotionAsync repositoryId label [ original ] [ file ]

                    TestContext.Out.WriteLine(
                        JsonSerializer.Serialize(
                            {|
                                Input = label
                                Branch = promotion.Receiving.BranchId
                                Reference = promotion.PromotionReferenceId
                                Root = promotion.PromotedRoot.DirectoryVersionId
                            |}
                        )
                    )

                    return
                        {
                            BranchId = promotion.Receiving.BranchId
                            ReferenceId = promotion.PromotionReferenceId
                            DirectoryVersionId = promotion.PromotedRoot.DirectoryVersionId
                        },
                        file
                }

            let! first, z = input "Zulu"
            let! second, a = input "Alpha"
            let! third, m = input "Mike"
            let pointers = [ first; second; third ]
            let files = [ targetFile; z; a; m ]

            let sourceRoots = pointers |> List.map (fun pointer -> pointer.DirectoryVersionId)

            let! setId, status, body = PromotionBaseHelpers.submitInputsAsync repositoryId branch pointers
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
            let! computed = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
            Assert.That(computed.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.Computed))
            Assert.That(computed.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some initialId))
            Assert.That(computed.Steps.Length, Is.EqualTo(3))

            /// Checks the entire flat tree against the uploaded files expected through this step.
            let checkTree label rootId count =
                task {
                    let! result = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rootId
                    let tree = result.DirectoryVersion
                    Assert.That(tree.DirectoryVersionId, Is.EqualTo(rootId))
                    Assert.That(tree.Directories, Is.Empty)
                    /// Compares paths and both content hashes independently of file enumeration order.
                    let identity (file: FileVersion) = string file.RelativePath, file.Sha256Hash, file.Blake3Hash
                    let actual = tree.Files |> Seq.map identity |> Seq.toList

                    let entries =
                        actual
                        |> List.map (fun (path, sha, blake) -> {| Path = path; Sha256 = string sha; Blake3 = string blake |})

                    TestContext.Out.WriteLine(JsonSerializer.Serialize({| Tree = label; Root = rootId; Files = entries |}))
                    Assert.That(actual, Is.EquivalentTo(files |> List.take count |> List.map identity))
                }

            let mutable previous = root.DirectoryVersionId

            for index, step in List.indexed computed.Steps do
                TestContext.Out.WriteLine(
                    $"computed order={step.Order} input={step.OriginalPromotion.ReferenceId} base={step.ComputedAgainstBaseDirectoryVersionId} root={step.AppliedDirectoryVersionId}"
                )

                Assert.That(step.Order, Is.EqualTo(index))
                Assert.That(step.OriginalPromotion, Is.EqualTo(pointers[index]))
                Assert.That(step.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo(previous))
                Assert.That(sourceRoots, Does.Not.Contain(step.AppliedDirectoryVersionId))
                previous <- step.AppliedDirectoryVersionId

            let! before = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            TestContext.Out.WriteLine($"set={setId} branch={branchId} before={before.LatestPromotion.ReferenceId}")
            Assert.That(before.LatestPromotion.ReferenceId, Is.EqualTo(initialId))
            Assert.That(before.LatestPromotion.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            do! checkTree "before" before.LatestPromotion.DirectoryId 1
            do! PromotionBaseHelpers.applyOkAsync repositoryId setId
            let! applied = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
            TestContext.Out.WriteLine($"set={setId} status={applied.Status}")
            Assert.That(applied.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
            Assert.That(applied.Steps, Is.EqualTo(computed.Steps))
            let! after = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            TestContext.Out.WriteLine($"after={after.LatestPromotion.ReferenceId}")
            Assert.That(after.LatestPromotion.ReferenceId, Is.Not.EqualTo(initialId))

            Assert.That(
                after.LatestPromotion.Links
                |> Seq.contains (ReferenceLinkType.PromotionSetTerminal applied.PromotionSetId),
                Is.True
            )

            Assert.That(after.LatestPromotion.DirectoryId, Is.EqualTo(previous))
            do! checkTree "after" after.LatestPromotion.DirectoryId 4

            let! events = PromotionSetIntegrationHelpers.getEventsAsync repositoryId setId
            use log = JsonDocument.Parse events

            let recordedId =
                log.RootElement.GetProperty("ReturnValue").EnumerateArray()
                |> Seq.choose (fun e ->
                    match e.GetProperty("Event").Deserialize<PromotionSetEventType>(Constants.JsonSerializerOptions) with
                    | PromotionSetEventType.Applied id -> Some id
                    | _ -> Option.None)
                |> Seq.exactlyOne

            Assert.That(recordedId, Is.EqualTo(after.LatestPromotion.ReferenceId))
            let! terminal = BranchServerTestHelpers.getReferenceAsync repositoryId branch.BranchId recordedId
            Assert.That(terminal.ReferenceId, Is.EqualTo(recordedId))
            Assert.That(terminal.BranchId, Is.EqualTo(branch.BranchId))
            Assert.That(terminal.DirectoryId, Is.EqualTo(previous))
            TestContext.Out.WriteLine($"set={setId} Applied={recordedId} terminalRoot={terminal.DirectoryId}")

            // Read this fixture's cumulative roots through /directory/get after Apply.
            for index, step in List.indexed computed.Steps do
                do! checkTree $"step {index + 1}" step.AppliedDirectoryVersionId (index + 2)
        }

    /// A PromotionSet builds on whatever Promotion its receiving Branch has, including the Private, RepositoryOwned ones
    /// that Assign and Promote create on a Private Branch. When one lands after a set is computed, Apply recomputes on
    /// it, so the direct work and the set's work both survive.
    [<Test>]
    member _.ApplyBuildsOnPrivateRepositoryOwnedPromotions() =
        task {
            // Other tests make the shared repositories Public. This one needs its Branches to stay Private.
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "RepositoryOwnedBase"
            let upload name = BranchServerTestHelpers.uploadTextFileAsync repositoryId name $"{name} {Guid.NewGuid():N}"

            /// Fails unless the Reference has the label that PromotionSets used to skip.
            let assertPrivateRepositoryOwned (reference: Reference.ReferenceDto) =
                Assert.That(reference.Visibility, Is.EqualTo(Grace.Types.Visibility.ResourceVisibility.Private))
                Assert.That(reference.Ownership, Is.EqualTo(Grace.Types.Visibility.ResourceOwnership.RepositoryOwned))

            let! target = PromotionBaseHelpers.createBranchAsync repositoryId "RepositoryOwnedBase"
            let targetId = $"{target.BranchId}"

            /// Submits a set that adds `file` and checks the Promotion it was computed on.
            let submitAsync label file expectedBase =
                task {
                    let! seed = upload $"seed-{label}.txt"
                    let! promotion = BranchServerTestHelpers.createBasedPromotionAsync repositoryId label [ seed ] [ file ]

                    let! setId, status, body =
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
                    let! computed = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId targetId
                    Assert.That(computed.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some expectedBase), label)
                    return setId, computed
                }

            // The Branch's only Promotion is an Assign.
            let! existing = upload "existing.txt"
            let! existingRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ existing ]
            let! assignedId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" target existingRoot
            let! assigned = BranchServerTestHelpers.getReferenceAsync repositoryId target.BranchId assignedId
            assertPrivateRepositoryOwned assigned

            let! first = upload "first.txt"
            let! firstSetId, _ = submitAsync "FirstSet" first assignedId
            do! PromotionBaseHelpers.applyOkAsync repositoryId firstSetId
            let! afterFirst = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let firstTerminal = afterFirst.LatestPromotion

            // Alice's set is computed on the first set's terminal, then Bob promotes newer.txt directly.
            let! incoming = upload "incoming.txt"
            let! aliceSetId, beforeBob = submitAsync "AliceSet" incoming firstTerminal.ReferenceId
            let! bobSource = BranchServerTestHelpers.createBranchAsync repositoryId afterFirst $"BobSource{Guid.NewGuid():N}"
            let! newer = upload "newer.txt"
            let! bobRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ existing; first; newer ]
            let! _ = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" bobSource bobRoot
            let bobId = Guid.NewGuid()

            let! promoteStatus, promoteBody =
                BranchServerTestHelpers.promoteAsync (
                    BranchServerTestHelpers.promoteParameters repositoryId afterFirst bobSource firstTerminal.ReferenceId bobId bobRoot
                )

            Assert.That(promoteStatus, Is.EqualTo(HttpStatusCode.OK), promoteBody)
            let! bobPromotion = BranchServerTestHelpers.getReferenceAsync repositoryId target.BranchId bobId
            assertPrivateRepositoryOwned bobPromotion

            // Nobody asks for a recompute. Apply notices the Branch moved.
            do! PromotionBaseHelpers.applyOkAsync repositoryId aliceSetId
            let! applied = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId aliceSetId targetId
            let! final = BranchServerTestHelpers.getBranchAsync repositoryId targetId
            let! finalRoot = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId final.LatestPromotion.DirectoryId

            /// Compares paths and content independently of enumeration order.
            let identity (file: FileVersion) = $"{file.RelativePath} {file.Sha256Hash}"

            TestContext.Out.WriteLine(
                JsonSerializer.Serialize(
                    {|
                        Assigned = assignedId
                        FirstTerminal = firstTerminal.ReferenceId
                        BobPromotion = bobId
                        SetComputedOn = beforeBob.ComputedAgainstParentTerminalPromotionReferenceId
                        SetAppliedOn = applied.ComputedAgainstParentTerminalPromotionReferenceId
                        AttemptBefore = beforeBob.StepsComputationAttempt
                        AttemptAfter = applied.StepsComputationAttempt
                        FinalTerminal = final.LatestPromotion.ReferenceId
                        FinalFiles =
                            finalRoot.DirectoryVersion.Files
                            |> Seq.map (fun file -> string file.RelativePath)
                            |> Seq.sort
                            |> Seq.toArray
                    |}
                )
            )

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(
                        finalRoot.DirectoryVersion.Files |> Seq.map identity |> Seq.toList,
                        Is.EquivalentTo([ existing; first; newer; incoming ] |> List.map identity)
                    )

                    Assert.That(applied.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                    Assert.That(applied.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some bobId))
                    // The attempt scopes validations and approvals, so results for the old tree can't approve the new one.
                    Assert.That(applied.StepsComputationAttempt, Is.EqualTo(beforeBob.StepsComputationAttempt + 1))

                    Assert.That(
                        final.LatestPromotion.Links
                        |> Seq.contains (ReferenceLinkType.PromotionSetTerminal applied.PromotionSetId),
                        Is.True
                    )

                    Assert.That(final.LatestPromotion.Links |> Seq.contains (ReferenceLinkType.BasedOn bobId), Is.True, $"{final.LatestPromotion.Links}"))
            )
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
                Action(fun () ->
                    Assert.That(promoted.ReferenceType, Is.EqualTo(ReferenceType.Promotion))
                    Assert.That(promoted.DirectoryId, Is.EqualTo(promotion.PromotedRoot.DirectoryVersionId))

                    Assert.That(promoted.Links |> Seq.toList, Is.EqualTo([ ReferenceLinkType.BasedOn promotion.BaseReferenceId ]))

                    Assert.That(baseReference.DirectoryId, Is.EqualTo(promotion.BaseRoot.DirectoryVersionId))
                    Assert.That(promotion.Receiving.LatestPromotion.ReferenceId, Is.EqualTo(promotion.PromotionReferenceId)))
            )

            // The receiving Branch moves on. The Promotion's base stays the one its work started from.
            let! receivingLaterFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "receiving-later.txt" $"later {Guid.NewGuid():N}\n"

            let! receivingLaterRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ receivingFile; newFile; receivingLaterFile ]

            let! receivingLaterId = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" promotion.Receiving receivingLaterRoot
            let! receivingAfter = BranchServerTestHelpers.getBranchAsync repositoryId $"{promotion.Receiving.BranchId}"
            let! promotedAfterAdvance = BranchServerTestHelpers.getReferenceAsync repositoryId promotion.Receiving.BranchId promotion.PromotionReferenceId
            Assert.That(receivingAfter.LatestPromotion.ReferenceId, Is.EqualTo(receivingLaterId))

            Assert.That(promotedAfterAdvance.Links |> Seq.toList, Is.EqualTo([ ReferenceLinkType.BasedOn promotion.BaseReferenceId ]))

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
            let! computed = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId $"{target.BranchId}"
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

            let! applied = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionSetId $"{target.BranchId}"
            let! targetAfter = BranchServerTestHelpers.getBranchAsync repositoryId $"{target.BranchId}"
            let terminal = targetAfter.LatestPromotion
            let! terminalRoot = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId terminal.DirectoryId

            let filesByPath =
                terminalRoot.DirectoryVersion.Files
                |> Seq.map (fun file -> string file.RelativePath, file)
                |> Map.ofSeq

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(applied.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                    Assert.That(applied.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some targetLaterId))
                    Assert.That(applied.Steps[0].OriginalBasePromotionReferenceId, Is.EqualTo(promotion.BaseReferenceId))

                    Assert.That(terminal.Links |> Seq.contains (ReferenceLinkType.BasedOn targetLaterId), Is.True, $"{terminal.Links}")

                    Assert.That(filesByPath.Keys |> Seq.sort |> Seq.toList, Is.EqualTo([ "expected-1249.txt"; "target-later.txt"; "target.txt" ]))

                    Assert.That(filesByPath["target.txt"].Sha256Hash, Is.EqualTo(targetFile.Sha256Hash))
                    Assert.That(filesByPath["target-later.txt"].Sha256Hash, Is.EqualTo(targetLaterFile.Sha256Hash)))
            )

            let! appliedBytes = PromotionBaseHelpers.downloadFileAsync repositoryId terminal.ReferenceId filesByPath["expected-1249.txt"]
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
