namespace Grace.Server.Tests

open Grace.Server
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Reminder
open Grace.Types.WorkItem
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Orleans.Serialization

/// Covers work Item Attachment Unit behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type WorkItemAttachmentUnitTests() =
    let artifactId (value: string) = Guid.Parse(value)

    let defaultArtifactId = artifactId "7d535f96-e634-4313-b5ff-d9293ee9db57"

    /// Constructs metadata fixtures used by the server unit work Item Attachments assertions.
    let metadata artifactId artifactType mimeType size createdAt =
        { ArtifactMetadata.Default with ArtifactId = artifactId; ArtifactType = artifactType; MimeType = mimeType; Size = size; CreatedAt = createdAt }

    /// Builds attachment test data for the server unit work Item Attachments scenarios in this file.
    let attachment artifactId artifactType createdAt =
        let metadata = metadata artifactId artifactType "text/markdown" 1024L createdAt

        let attachment: WorkItemAttachments.WorkItemAttachment =
            { ArtifactId = artifactId; Metadata = metadata; AttachmentType = WorkItemAttachments.getAttachmentTypeName artifactType }

        attachment

    /// Hold the first reads open, then finish them backwards. Each link must keep its own result, including missing metadata.
    [<Test>]
    member _.ReadsEightArtifactsAtOnceAndProcessesResultsInLinkOrder() =
        task {
            let ids = List.init 200 (fun _ -> Guid.NewGuid())

            let pending =
                ids
                |> List.map (fun id -> id, TaskCompletionSource<ArtifactMetadata option>())
                |> dict

            let started = ResizeArray<ArtifactId>()
            let received = ResizeArray<ArtifactId * ArtifactId option>()

            /// Leave each read pending until the test supplies its result.
            let read id =
                started.Add(id)
                pending[id].Task

            /// Record both the requested ID and the ID returned by the read.
            let collect id (result: ArtifactMetadata option) = received.Add((id, result |> Option.map (fun item -> item.ArtifactId)))

            let operation = WorkItemAttachments.iterLinkedArtifactMetadata read ids collect
            let outstanding = started.Count

            for id in List.rev ids do
                pending[id]
                    .SetResult(
                        if id = ids[3] then
                            None
                        else
                            Some { ArtifactMetadata.Default with ArtifactId = id }
                    )

            do! operation
            Assert.That(outstanding, Is.EqualTo(8), "Reads in flight before the first completion")

            let expected =
                ids
                |> List.map (fun id -> id, (if id = ids[3] then None else Some id))

            Assert.That(started, Is.EqualTo<ArtifactId>(ids))
            Assert.That(received, Is.EqualTo<ArtifactId * ArtifactId option>(expected))
        }

    /// A later failure can arrive first. Report the original exception in link order and stop before another batch.
    [<Test>]
    member _.ReportsFirstFailedArtifactInLinkOrder() =
        task {
            let ids = List.init 9 (fun _ -> Guid.NewGuid())
            let first = TaskCompletionSource<ArtifactMetadata option>()
            let failure = InvalidOperationException("First read failed")
            let started = ResizeArray<ArtifactId>()

            /// Fail the second read synchronously while the first is still pending.
            let read id =
                started.Add(id)

                if id = ids.Head then first.Task
                elif id = ids[1] then failwith "Second read failed"
                else Task.FromResult(None)

            let operation = WorkItemAttachments.iterLinkedArtifactMetadata read ids (fun _ _ -> Assert.Fail("Unexpected result"))
            first.SetException(failure)

            try
                do! operation
                Assert.Fail("Expected a failed read")
            with
            | ex -> Assert.That(ex, Is.SameAs(failure))

            Assert.That(started, Does.Not.Contain(ids[8]))
        }

    /// Verifies that reviewer Attachment Classification Maps Supported Artifact Types And Aliases.
    [<Test>]
    member _.ReviewerAttachmentClassificationMapsSupportedArtifactTypesAndAliases() =
        let cases =
            [
                Unchecked.defaultof<ArtifactType>, "summary"
                ArtifactType.AgentSummary, "summary"
                ArtifactType.Prompt, "prompt"
                ArtifactType.ReviewNotes, "notes"
                ArtifactType.Other "summary", "summary"
                ArtifactType.Other "agentsummary", "summary"
                ArtifactType.Other "prompt", "prompt"
                ArtifactType.Other "notes", "notes"
                ArtifactType.Other "reviewnotes", "notes"
                ArtifactType.Other "AgEnTsUmMaRy", "summary"
                ArtifactType.Other "ReViEwNoTeS", "notes"
            ]

        for artifactType, expectedAttachmentType in cases do
            Assert.That(
                WorkItemAttachments.tryGetReviewerAttachmentTypeName artifactType,
                Is.EqualTo(Some expectedAttachmentType),
                $"Expected {artifactType} to classify as {expectedAttachmentType}."
            )

            Assert.That(
                WorkItemAttachments.getAttachmentTypeName artifactType,
                Is.EqualTo(expectedAttachmentType),
                $"Expected {artifactType} display type to be {expectedAttachmentType}."
            )

    /// Verifies that reviewer Attachment Classification Excludes Unsupported Other Artifact Types.
    [<Test>]
    member _.ReviewerAttachmentClassificationExcludesUnsupportedOtherArtifactTypes() =
        let unsupportedTypes =
            [
                ArtifactType.Other "unknown"
                ArtifactType.Other "summary-report"
                ArtifactType.Other "binary"
                ArtifactType.ConflictReport
                ArtifactType.ValidationOutput
            ]

        for artifactType in unsupportedTypes do
            Assert.That(
                WorkItemAttachments.tryGetReviewerAttachmentTypeName artifactType,
                Is.EqualTo(None),
                $"Expected {artifactType} to be excluded from reviewer attachments."
            )

            Assert.That(
                WorkItemAttachments.getAttachmentTypeName artifactType,
                Is.EqualTo("other"),
                $"Expected {artifactType} display type to fall back to other."
            )

    /// Verifies that text Mime Detection Accepts Text Json Xml Yaml Toml And Javascript.
    [<Test>]
    member _.TextMimeDetectionAcceptsTextJsonXmlYamlTomlAndJavascript() =
        let textMimeTypes =
            [
                "text/plain"
                " text/markdown "
                "TEXT/HTML"
                "application/json"
                "application/problem+json"
                "application/xml"
                "application/atom+xml"
                "application/yaml"
                "application/x-yaml"
                "application/toml"
                "application/javascript"
                "application/x-javascript"
            ]

        for mimeType in textMimeTypes do
            Assert.That(WorkItemAttachments.isTextMimeType mimeType, Is.True, $"Expected '{mimeType}' to be text-readable.")

    /// Verifies that text Mime Detection Rejects Binary And Blank Mime Values.
    [<Test>]
    member _.TextMimeDetectionRejectsBinaryAndBlankMimeValues() =
        let binaryMimeTypes =
            [
                null
                String.Empty
                "   "
                "application/octet-stream"
                "image/png"
                "application/pdf"
                "application/zip"
                "application/x-protobuf"
            ]

        for mimeType in binaryMimeTypes do
            Assert.That(WorkItemAttachments.isTextMimeType mimeType, Is.False, $"Expected '{mimeType}' to be non-text.")

    /// Verifies that attachment Descriptor Preserves Identity Type Mime Size And Timestamp.
    [<Test>]
    member _.AttachmentDescriptorPreservesIdentityTypeMimeSizeAndTimestamp() =
        let createdAt = Instant.FromUtc(2026, 6, 3, 12, 34, 56)

        let attachment: WorkItemAttachments.WorkItemAttachment =
            {
                ArtifactId = defaultArtifactId
                Metadata = metadata defaultArtifactId ArtifactType.Prompt "application/json" 4096L createdAt
                AttachmentType = "prompt"
            }

        let descriptor = WorkItemAttachments.toAttachmentDescriptor attachment

        Assert.That(descriptor.ArtifactId, Is.EqualTo(defaultArtifactId.ToString()))
        Assert.That(descriptor.AttachmentType, Is.EqualTo("prompt"))
        Assert.That(descriptor.MimeType, Is.EqualTo("application/json"))
        Assert.That(descriptor.Size, Is.EqualTo(4096L))
        Assert.That(descriptor.CreatedAt, Is.EqualTo(createdAt.ToString()))

    /// Verifies that attachment Selection Returns None When No Attachments Exist.
    [<Test>]
    member _.AttachmentSelectionReturnsNoneWhenNoAttachmentsExist() =
        let selected = WorkItemAttachments.selectAttachmentDeterministically [] false

        Assert.That(selected, Is.EqualTo(None))

    /// Verifies that attachment Selection Returns Oldest And Latest By Timestamp.
    [<Test>]
    member _.AttachmentSelectionReturnsOldestAndLatestByTimestamp() =
        let olderId = artifactId "10000000-0000-0000-0000-000000000001"
        let newerId = artifactId "10000000-0000-0000-0000-000000000002"
        let older = attachment olderId ArtifactType.AgentSummary (Instant.FromUtc(2026, 6, 3, 8, 0))
        let newer = attachment newerId ArtifactType.AgentSummary (Instant.FromUtc(2026, 6, 3, 9, 0))
        let attachments = [ newer; older ]

        let oldest = WorkItemAttachments.selectAttachmentDeterministically attachments false
        let latest = WorkItemAttachments.selectAttachmentDeterministically attachments true

        Assert.That(
            oldest
            |> Option.map (fun selected -> selected.ArtifactId),
            Is.EqualTo(Some olderId)
        )

        Assert.That(
            latest
            |> Option.map (fun selected -> selected.ArtifactId),
            Is.EqualTo(Some newerId)
        )

    /// Verifies that attachment Selection Breaks Timestamp Ties By Artifact Id.
    [<Test>]
    member _.AttachmentSelectionBreaksTimestampTiesByArtifactId() =
        let lowerId = artifactId "10000000-0000-0000-0000-000000000001"
        let upperId = artifactId "10000000-0000-0000-0000-000000000002"
        let sameTimestamp = Instant.FromUtc(2026, 6, 3, 8, 0)
        let lower = attachment lowerId ArtifactType.ReviewNotes sameTimestamp
        let upper = attachment upperId ArtifactType.ReviewNotes sameTimestamp
        let attachments = [ upper; lower ]

        let oldest = WorkItemAttachments.selectAttachmentDeterministically attachments false
        let latest = WorkItemAttachments.selectAttachmentDeterministically attachments true

        Assert.That(
            oldest
            |> Option.map (fun selected -> selected.ArtifactId),
            Is.EqualTo(Some lowerId)
        )

        Assert.That(
            latest
            |> Option.map (fun selected -> selected.ArtifactId),
            Is.EqualTo(Some upperId)
        )

    /// Verifies that build Links Dto Groups Known Unknown And Missing Metadata While Preserving Artifact Ids.
    [<Test>]
    member _.BuildLinksDtoGroupsKnownUnknownAndMissingMetadataWhilePreservingArtifactIds() =
        let summaryId = artifactId "10000000-0000-0000-0000-000000000001"
        let promptId = artifactId "10000000-0000-0000-0000-000000000002"
        let notesId = artifactId "10000000-0000-0000-0000-000000000003"
        let unknownId = artifactId "10000000-0000-0000-0000-000000000004"
        let missingMetadataId = artifactId "10000000-0000-0000-0000-000000000005"

        let artifactIds =
            [
                unknownId
                notesId
                missingMetadataId
                summaryId
                promptId
            ]

        let workItemDto =
            { WorkItemDto.Default with WorkItemId = artifactId "20000000-0000-0000-0000-000000000001"; WorkItemNumber = 194L; ArtifactIds = artifactIds }

        let metadataById =
            Dictionary<ArtifactId, ArtifactMetadata option>(
                [
                    KeyValuePair(
                        summaryId,
                        Some { metadata summaryId ArtifactType.AgentSummary "text/markdown" 10L Instant.MinValue with WorkItemId = Some workItemDto.WorkItemId }
                    )
                    KeyValuePair(
                        promptId,
                        Some { metadata promptId ArtifactType.Prompt "text/markdown" 11L Instant.MinValue with WorkItemId = Some workItemDto.WorkItemId }
                    )
                    KeyValuePair(
                        notesId,
                        Some { metadata notesId ArtifactType.ReviewNotes "text/markdown" 12L Instant.MinValue with WorkItemId = Some workItemDto.WorkItemId }
                    )
                    KeyValuePair(unknownId, Some(metadata unknownId (ArtifactType.Other "mystery") "application/octet-stream" 13L Instant.MinValue))
                    KeyValuePair(missingMetadataId, None)
                ]
            )

        let links = WorkItemAttachments.buildLinksDto workItemDto metadataById

        Assert.That(links.ArtifactIds = artifactIds, Is.True)
        Assert.That(links.AgentSummaryArtifactIds = [ summaryId ], Is.True)
        Assert.That(links.PromptArtifactIds = [ promptId ], Is.True)
        Assert.That(links.ReviewNotesArtifactIds = [ notesId ], Is.True)
        Assert.That(links.OtherArtifactIds = [ unknownId; missingMetadataId ], Is.True)

    /// Verifies that owned summary and notes aliases are grouped by attachment type in link order, while unknown types stay in other.
    [<Test>]
    member _.BuildLinksDtoGroupsAttachmentAliasesByAttachmentType() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"

        let linked =
            [
                ArtifactType.Other "summary"
                ArtifactType.Other "mystery"
                ArtifactType.Other "notes"
                ArtifactType.AgentSummary
                ArtifactType.Other "NoTeS"
                ArtifactType.ReviewNotes
                ArtifactType.Other "SuMmArY"
                ArtifactType.Other "summary-report"
                ArtifactType.ValidationOutput
            ]
            |> List.mapi (fun index artifactType -> artifactId $"10000000-0000-0000-0000-{index + 1:D12}", artifactType)

        let ids = linked |> List.map fst
        let workItemDto = { WorkItemDto.Default with WorkItemId = workItemId; ArtifactIds = ids }
        let metadataById = Dictionary<ArtifactId, ArtifactMetadata option>()

        for linkedId, artifactType in linked do
            metadataById[linkedId] <- Some { metadata linkedId artifactType "text/markdown" 10L Instant.MinValue with WorkItemId = Some workItemId }

        let links = WorkItemAttachments.buildLinksDto workItemDto metadataById

        Assert.That(links.ArtifactIds, Is.EqualTo ids)
        Assert.That(links.AgentSummaryArtifactIds, Is.EqualTo [ ids[0]; ids[3]; ids[6] ])
        Assert.That(links.PromptArtifactIds, Is.Empty)
        Assert.That(links.ReviewNotesArtifactIds, Is.EqualTo [ ids[2]; ids[4]; ids[5] ])
        Assert.That(links.OtherArtifactIds, Is.EqualTo [ ids[1]; ids[7]; ids[8] ])

    /// Verifies that logically deleted attachments remain linked durably but disappear from normal link projections.
    [<Test>]
    member _.BuildLinksDtoHidesLogicallyDeletedAttachments() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"
        let visibleId = artifactId "10000000-0000-0000-0000-000000000001"
        let deletedId = artifactId "10000000-0000-0000-0000-000000000002"
        let deletedAt = Instant.FromUtc(2026, 8, 7, 12, 0)

        let workItemDto = { WorkItemDto.Default with WorkItemId = workItemId; ArtifactIds = [ visibleId; deletedId ] }

        let deletedMetadata =
            { metadata deletedId ArtifactType.Prompt "text/plain" 12L Instant.MinValue with WorkItemId = Some workItemId; DeletedAt = Some deletedAt }

        let metadataById =
            Dictionary<ArtifactId, ArtifactMetadata option>(
                [
                    KeyValuePair(
                        visibleId,
                        Some { metadata visibleId ArtifactType.AgentSummary "text/plain" 11L Instant.MinValue with WorkItemId = Some workItemId }
                    )
                    KeyValuePair(deletedId, Some deletedMetadata)
                ]
            )

        let links = WorkItemAttachments.buildLinksDto workItemDto metadataById

        Assert.That(links.ArtifactIds = [ visibleId ], Is.True)
        Assert.That(links.AgentSummaryArtifactIds = [ visibleId ], Is.True)
        Assert.That(links.PromptArtifactIds, Is.Empty)

    /// Verifies that reviewer attachment projections hide metadata owned by another work item.
    [<Test>]
    member _.BuildLinksDtoHidesMismatchedAttachmentOwnership() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"
        let otherWorkItemId = artifactId "20000000-0000-0000-0000-000000000002"
        let attachmentId = artifactId "10000000-0000-0000-0000-000000000001"
        let workItemDto = { WorkItemDto.Default with WorkItemId = workItemId; ArtifactIds = [ attachmentId ] }

        let mismatchedMetadata = { metadata attachmentId ArtifactType.AgentSummary "text/plain" 11L Instant.MinValue with WorkItemId = Some otherWorkItemId }

        let metadataById =
            Dictionary<ArtifactId, ArtifactMetadata option>(
                [
                    KeyValuePair(attachmentId, Some mismatchedMetadata)
                ]
            )

        let links = WorkItemAttachments.buildLinksDto workItemDto metadataById

        Assert.That(links.ArtifactIds, Is.Empty)
        Assert.That(links.AgentSummaryArtifactIds, Is.Empty)

    /// Verifies that event replay preserves the exact ownership, deletion generation, deadline, and cleanup progress.
    [<Test>]
    member _.ArtifactEventReplayPreservesDeletionIdentityAndProgress() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"
        let deletionGeneration = artifactId "30000000-0000-0000-0000-000000000001"
        let deletedAt = Instant.FromUtc(2026, 8, 7, 12, 0)
        let physicalDeletionAt = deletedAt + Duration.FromDays(14.0)
        let eventMetadata = EventMetadata.New "artifact-delete" "test"

        let deletedMetadata =
            { metadata defaultArtifactId ArtifactType.ReviewNotes "text/plain" 42L Instant.MinValue with
                WorkItemId = Some workItemId
                DeletedAt = Some deletedAt
                DeleteReason = "obsolete notes"
                DeletionGeneration = deletionGeneration
                PhysicalDeletionAt = Some physicalDeletionAt
                BlobDeleted = true
                WorkItemLinkRemoved = true
            }

        let replayed =
            ArtifactEvent.FromMetadata(ArtifactEventNames.WorkItemLinkRemoved, deletedMetadata, eventMetadata)
            |> fun artifactEvent -> ArtifactMetadata.UpdateDto artifactEvent ArtifactMetadata.Default

        Assert.That(replayed, Is.EqualTo(deletedMetadata))
        Assert.That(replayed.IsDeleted, Is.True)

    /// Verifies that reminder retries ignore diagnostic timestamps and correlations but preserve deletion identity.
    [<Test>]
    member _.PhysicalDeletionReminderReplayUsesSemanticIdentity() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"
        let deletionGeneration = artifactId "30000000-0000-0000-0000-000000000001"
        let deletedAt = Instant.FromUtc(2026, 8, 7, 12, 0)
        let physicalDeletionAt = deletedAt + Duration.FromDays(14.0)

        let reminderState correlationId : PhysicalDeletionReminderState =
            {
                ArtifactId = defaultArtifactId
                RepositoryId = artifactId "40000000-0000-0000-0000-000000000001"
                WorkItemId = workItemId
                DeletionGeneration = deletionGeneration
                DeletedAt = deletedAt
                PhysicalDeletionAt = physicalDeletionAt
                CorrelationId = correlationId
            }

        let createReminder correlationId =
            { ReminderDto.Default with
                ReminderId = deletionGeneration
                ActorName = "Artifact"
                ActorId = defaultArtifactId.ToString()
                RepositoryId = (reminderState correlationId).RepositoryId
                ReminderType = ReminderTypes.PhysicalDeletion
                CreatedAt =
                    if correlationId = "first-delete" then
                        Instant.FromUtc(2026, 8, 7, 12, 1)
                    else
                        Instant.FromUtc(2026, 8, 7, 12, 2)
                ReminderTime = physicalDeletionAt
                CorrelationId = correlationId
                State = ReminderState.ArtifactPhysicalDeletion(reminderState correlationId)
            }

        let existing = createReminder "first-delete"
        let retry = createReminder "retry-delete"

        Assert.That(Grace.Actors.Artifact.isSamePhysicalDeletionReminder existing retry, Is.True)

    /// Verifies that an old reminder generation cannot match a newer durable attachment tombstone.
    [<Test>]
    member _.PhysicalDeletionReminderRejectsStaleGeneration() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"
        let repositoryId = artifactId "40000000-0000-0000-0000-000000000001"
        let currentGeneration = artifactId "30000000-0000-0000-0000-000000000002"
        let staleGeneration = artifactId "30000000-0000-0000-0000-000000000001"
        let deletedAt = Instant.FromUtc(2026, 8, 7, 12, 0)
        let physicalDeletionAt = deletedAt + Duration.FromDays(14.0)

        let currentArtifact =
            { ArtifactMetadata.Default with
                ArtifactId = defaultArtifactId
                RepositoryId = repositoryId
                WorkItemId = Some workItemId
                DeletedAt = Some deletedAt
                DeletionGeneration = currentGeneration
                PhysicalDeletionAt = Some physicalDeletionAt
            }

        let staleReminderState: PhysicalDeletionReminderState =
            {
                ArtifactId = defaultArtifactId
                RepositoryId = repositoryId
                WorkItemId = workItemId
                DeletionGeneration = staleGeneration
                DeletedAt = deletedAt
                PhysicalDeletionAt = physicalDeletionAt
                CorrelationId = "stale-delete"
            }

        Assert.That(Grace.Actors.Artifact.matchesPhysicalDeletionState currentArtifact staleReminderState, Is.False)

    /// Verifies that an earlier linked snapshot cannot authorize an Artifact mutation after the current link disappears.
    [<Test>]
    member _.AttachmentMutationRejectsStaleLinkedSnapshot() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"
        let linkedArtifact = { ArtifactMetadata.Default with ArtifactId = defaultArtifactId; WorkItemId = Some workItemId }
        let earlierSnapshot = { WorkItemDto.Default with WorkItemId = workItemId; ArtifactIds = [ defaultArtifactId ] }
        let currentSnapshot = { earlierSnapshot with ArtifactIds = [] }

        Assert.That(Grace.Actors.Artifact.hasCurrentWorkItemLink linkedArtifact workItemId earlierSnapshot, Is.True)
        Assert.That(Grace.Actors.Artifact.hasCurrentWorkItemLink linkedArtifact workItemId currentSnapshot, Is.False)

    /// Checks which owned attachments require logical deletion after replaying the original type and spelling.
    [<Test>]
    member _.OwnedAttachmentAliasesKeepTheirStoredKindAndMatchTheRemovalType() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"

        let cases =
            [
                "summary", Some ArtifactType.AgentSummary
                "SuMmArY", Some ArtifactType.AgentSummary
                "notes", Some ArtifactType.ReviewNotes
                "NoTeS", Some ArtifactType.ReviewNotes
                "summary-report", None
                "mystery", None
            ]

        for rawType, expected in cases do
            let artifact =
                { ArtifactMetadata.Default with
                    ArtifactId = defaultArtifactId
                    WorkItemId = Some workItemId
                    ArtifactType = Artifact.parseArtifactType rawType
                }

            let created = ArtifactCreated.FromMetadata artifact
            let replayed = created.ToMetadata()
            Assert.That(replayed.ArtifactType, Is.EqualTo(ArtifactType.Other rawType))
            Assert.That(Grace.Actors.Artifact.tryGetOwnedReviewerAttachmentType replayed, Is.EqualTo(expected), rawType)
            Assert.That(Grace.Actors.Artifact.tryGetOwnedReviewerAttachmentType { replayed with WorkItemId = None }, Is.EqualTo(None: ArtifactType option))

    /// Verifies that both canonical and accepted alias reviewer types remain protected from generic unlink.
    [<Test>]
    member _.OwnedReviewerAttachmentDetectionIncludesCanonicalAndAliases() =
        let workItemId = artifactId "20000000-0000-0000-0000-000000000001"

        let artifactTypes =
            [
                ArtifactType.AgentSummary
                ArtifactType.Prompt
                ArtifactType.ReviewNotes
                ArtifactType.Other "summary"
                ArtifactType.Other "AgentSummary"
                ArtifactType.Other "prompt"
                ArtifactType.Other "notes"
                ArtifactType.Other "ReviewNotes"
            ]

        for artifactType in artifactTypes do
            let owned = { ArtifactMetadata.Default with WorkItemId = Some workItemId; ArtifactType = artifactType }
            Assert.That(Grace.Actors.Artifact.isOwnedReviewerAttachment owned, Is.True, $"Expected {artifactType} to be protected.")

        let unowned = { ArtifactMetadata.Default with ArtifactType = ArtifactType.AgentSummary }
        let ownedOther = { ArtifactMetadata.Default with WorkItemId = Some workItemId; ArtifactType = ArtifactType.ValidationOutput }
        Assert.That(Grace.Actors.Artifact.isOwnedReviewerAttachment unowned, Is.False)
        Assert.That(Grace.Actors.Artifact.isOwnedReviewerAttachment ownedOther, Is.False)

    /// The Artifact actor returns optional metadata. Both local copies and remote reads must retain the union case and custom kind.
    [<Test>]
    member _.ArtifactTransportPreservesGetResultTypes() =
        use services = CounterOrleansSerialization.productionServices ()
        let copier = services.GetRequiredService<DeepCopier<ArtifactMetadata option>>()

        for kind in
            [
                ArtifactType.Other "Other"
                ArtifactType.Other "custom-output"
                ArtifactMetadata.Default.ArtifactType
                ArtifactType.AgentSummary
                ArtifactType.ConflictReport
                ArtifactType.Prompt
                ArtifactType.ValidationOutput
                ArtifactType.ReviewNotes
            ] do
            let result = Some(metadata defaultArtifactId kind "text/plain" 16L (Instant.FromUtc(2026, 1, 1, 0, 0)))
            let copied = copier.Copy(result)
            let received = CounterOrleansSerialization.roundTrip services result
            Assert.That(copied.Value.ArtifactType, Is.EqualTo(kind), "Artifact.Get deep copy")
            Assert.That(received.Value.ArtifactType, Is.EqualTo(kind), "Artifact.Get wire round trip")
