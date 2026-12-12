namespace Grace.Types.Tests

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Parameters.Branch
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Visibility
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Text.Json

/// Contains tests covering branch dto hash behavior.
[<Parallelizable(ParallelScope.All)>]
type BranchDtoHashTests() =

    let timestamp = Instant.FromUtc(2026, 6, 11, 9, 0)
    let branchId = Guid.Parse("11111111-aaaa-4444-8888-111111111111")
    let directoryVersionId = Guid.Parse("22222222-aaaa-4444-8888-222222222222")
    let referenceId = Guid.Parse("33333333-aaaa-4444-8888-333333333333")
    let sha256Hash = Sha256Hash "root-sha256"
    let blake3Hash = Blake3Hash "root-blake3"
    let referenceText = ReferenceText "root reference"
    let ownerId = Guid.Parse("44444444-aaaa-4444-8888-444444444444")
    let organizationId = Guid.Parse("55555555-aaaa-4444-8888-555555555555")
    let repositoryId = Guid.Parse("66666666-aaaa-4444-8888-666666666666")

    let metadata =
        {
            Timestamp = timestamp
            CorrelationId = "branch-root-hash-tests"
            Principal = "alice@example.test"
            ClientType = Option.None
            Properties = Dictionary<string, string>()
        }

    /// Exercises reference dto coverage for the types branch contract.
    let referenceDto referenceType =
        { ReferenceDto.Default with
            ReferenceId = referenceId
            BranchId = branchId
            DirectoryId = directoryVersionId
            Sha256Hash = sha256Hash
            Blake3Hash = blake3Hash
            ReferenceType = referenceType
            ReferenceText = referenceText
            CreatedAt = timestamp
        }

    /// Exercises branch event coverage for the types branch contract.
    let branchEvent (eventType: Grace.Types.Branch.BranchEventType) : Grace.Types.Branch.BranchEvent = { Event = eventType; Metadata = metadata }

    /// Exercises created branch event coverage with based-on reference projection metadata.
    let createdBranchEvent visibility ownership creatorUserId : Grace.Types.Branch.BranchEvent =
        let createdMetadata = { metadata with Properties = Dictionary<string, string>() }

        createdMetadata.Properties[ "basedOnReferenceDto" ] <- serialize ReferenceDto.Default

        {
            Event =
                BranchEventType.Created(
                    branchId,
                    BranchName "private-contributor",
                    Guid.Parse("77777777-aaaa-4444-8888-777777777777"),
                    ReferenceId.Empty,
                    ownerId,
                    organizationId,
                    repositoryId,
                    [ ReferenceType.Commit ],
                    visibility,
                    ownership,
                    creatorUserId
                )
            Metadata = createdMetadata
        }

    /// Builds isolated branch-event metadata carrying the Reference used by creation replay.
    let branchEventWithBasedOn (eventType: BranchEventType) (basedOnReference: ReferenceDto) : BranchEvent =
        let properties = Dictionary<string, string>()
        properties["basedOnReferenceDto"] <- Utilities.serialize basedOnReference
        { Event = eventType; Metadata = { metadata with Properties = properties } }

    /// Verifies that branch creation keeps only required References real and leaves typed slots at the canonical sentinel.
    [<Test>]
    member _.CreatedProjectionPreservesTypedReferenceSentinels() =
        let initialReference = referenceDto ReferenceType.Rebase

        let created =
            BranchDto.UpdateDto
                (branchEventWithBasedOn
                    (BranchEventType.Created(
                        branchId,
                        BranchName "feature",
                        BranchId.Empty,
                        initialReference.ReferenceId,
                        OwnerId.NewGuid(),
                        OrganizationId.NewGuid(),
                        RepositoryId.NewGuid(),
                        [| ReferenceType.Promotion |],
                        ResourceVisibility.Public,
                        ResourceOwnership.RepositoryOwned,
                        UserId String.Empty
                    ))
                    initialReference)
                BranchDto.Default

        [|
            created.BasedOn
            created.LatestReference
        |]
        |> Array.iter (fun reference ->
            Assert.That(reference.ReferenceId, Is.EqualTo(initialReference.ReferenceId))
            Assert.That(reference.Sha256Hash, Is.EqualTo(sha256Hash))
            Assert.That(reference.Blake3Hash, Is.EqualTo(blake3Hash)))

        [|
            created.LatestPromotion
            created.LatestCommit
            created.LatestCheckpoint
            created.LatestSave
        |]
        |> Array.iter (fun reference -> Assert.That(reference, Is.EqualTo(ReferenceDto.Default)))

    /// Verifies that an initial promotion updates only promotion and required latest slots.
    [<Test>]
    member _.InitialBranchPromotionReplayKeepsUnseenTypedSlotsDefault() =
        let created =
            BranchDto.UpdateDto
                (branchEventWithBasedOn
                    (BranchEventType.Created(
                        branchId,
                        BranchName Constants.InitialBranchName,
                        BranchId.Empty,
                        ReferenceId.Empty,
                        OwnerId.NewGuid(),
                        OrganizationId.NewGuid(),
                        RepositoryId.NewGuid(),
                        [| ReferenceType.Promotion |],
                        ResourceVisibility.Public,
                        ResourceOwnership.RepositoryOwned,
                        UserId String.Empty
                    ))
                    ReferenceDto.Default)
                BranchDto.Default

        let initialReference = referenceDto ReferenceType.Promotion

        let promoted =
            BranchDto.UpdateDto (branchEvent (BranchEventType.Promoted(initialReference, directoryVersionId, sha256Hash, blake3Hash, referenceText))) created

        [|
            promoted.BasedOn
            promoted.LatestReference
            promoted.LatestPromotion
        |]
        |> Array.iter (fun reference ->
            Assert.That(reference.ReferenceId, Is.EqualTo(initialReference.ReferenceId))
            Assert.That(reference.Sha256Hash, Is.EqualTo(sha256Hash))
            Assert.That(reference.Blake3Hash, Is.EqualTo(blake3Hash)))

        [|
            promoted.LatestCommit
            promoted.LatestCheckpoint
            promoted.LatestSave
        |]
        |> Array.iter (fun reference -> Assert.That(reference, Is.EqualTo(ReferenceDto.Default)))

        Assert.That(BranchDto.IsValidPublicProjection promoted, Is.True)

    /// Verifies that every typed latest slot accepts only its exact real type or the canonical default sentinel.
    [<Test>]
    member _.PublicProjectionRejectsWrongTypesAndPartialSentinels() =
        let real referenceType = referenceDto referenceType

        let valid =
            { BranchDto.Default with
                BasedOn = real ReferenceType.Rebase
                LatestReference = real ReferenceType.Save
                LatestPromotion = real ReferenceType.Promotion
                LatestCommit = real ReferenceType.Commit
                LatestCheckpoint = real ReferenceType.Checkpoint
                LatestSave = real ReferenceType.Save
            }

        Assert.That(BranchDto.IsValidPublicProjection valid, Is.True)

        let typedSlots =
            [|
                (fun value -> { valid with LatestPromotion = value })
                (fun value -> { valid with LatestCommit = value })
                (fun value -> { valid with LatestCheckpoint = value })
                (fun value -> { valid with LatestSave = value })
            |]

        for setSlot in typedSlots do
            Assert.That(BranchDto.IsValidPublicProjection(setSlot ReferenceDto.Default), Is.True)
            Assert.That(BranchDto.IsValidPublicProjection(setSlot (real ReferenceType.Tag)), Is.False)

            let partialSentinel = { ReferenceDto.Default with Sha256Hash = sha256Hash }
            Assert.That(BranchDto.IsValidPublicProjection(setSlot partialSentinel), Is.False)

    /// Verifies canonical sentinel recognition survives serialization with a newly allocated empty Links sequence.
    [<Test>]
    member _.PublicProjectionRecognizesDeserializedCanonicalSentinels() =
        let deserializedDefault = Utilities.deserialize<ReferenceDto> (Utilities.serialize ReferenceDto.Default)
        let realReference = referenceDto ReferenceType.Promotion

        let branch =
            { BranchDto.Default with
                BasedOn = realReference
                LatestReference = realReference
                LatestPromotion = realReference
                LatestCommit = deserializedDefault
                LatestCheckpoint = deserializedDefault
                LatestSave = deserializedDefault
            }

        Assert.That(BranchDto.IsCanonicalReferenceDefault deserializedDefault, Is.True)
        Assert.That(BranchDto.IsValidPublicProjection branch, Is.True)

    /// Verifies that BasedOn and LatestReference never accept the typed-slot sentinel or partial real References.
    [<Test>]
    member _.PublicProjectionKeepsRequiredReferencesStrict() =
        let realReference = referenceDto ReferenceType.Save

        let valid = { BranchDto.Default with BasedOn = realReference; LatestReference = realReference }

        Assert.That(BranchDto.IsValidPublicProjection valid, Is.True)
        Assert.That(BranchDto.IsValidPublicProjection { valid with BasedOn = ReferenceDto.Default }, Is.False)
        Assert.That(BranchDto.IsValidPublicProjection { valid with LatestReference = ReferenceDto.Default }, Is.False)
        Assert.That(BranchDto.IsValidPublicProjection { valid with LatestReference = { realReference with Blake3Hash = Blake3Hash String.Empty } }, Is.False)

    /// Verifies that reference producing commands carry both root hashes.
    [<Test>]
    member _.ReferenceProducingCommandsCarryStableIdentityAndBothRootHashes() =
        let commands =
            [
                BranchCommand.Assign(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText)
                BranchCommand.Promote(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
                BranchCommand.Commit(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
                BranchCommand.Checkpoint(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
                BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
                BranchCommand.Tag(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
                BranchCommand.CreateExternal(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
            ]

        for command in commands do
            match command with
            | BranchCommand.Assign (commandReferenceId, directoryId, sha, blake3, text)
            | BranchCommand.Promote (commandReferenceId, directoryId, sha, blake3, text, _)
            | BranchCommand.Commit (commandReferenceId, directoryId, sha, blake3, text, _)
            | BranchCommand.Checkpoint (commandReferenceId, directoryId, sha, blake3, text, _)
            | BranchCommand.Save (commandReferenceId, directoryId, sha, blake3, text, _)
            | BranchCommand.Tag (commandReferenceId, directoryId, sha, blake3, text, _)
            | BranchCommand.CreateExternal (commandReferenceId, directoryId, sha, blake3, text, _) ->
                Assert.That(commandReferenceId, Is.EqualTo(referenceId))
                Assert.That(directoryId, Is.EqualTo(directoryVersionId))
                Assert.That(sha, Is.EqualTo(sha256Hash))
                Assert.That(blake3, Is.EqualTo(blake3Hash))
                Assert.That(text, Is.EqualTo(referenceText))
            | _ -> Assert.Fail($"Unexpected command case: {command}")

    /// Verifies stable Reference identity is present on the serialized public request wire shapes.
    [<Test>]
    member _.ReferenceProducerParametersSerializeStableIdentityOnThePublicWire() =
        let producerParameters: obj array =
            [|
                CreateBranchParameters(ReferenceId = referenceId)
                AssignParameters(ReferenceId = referenceId)
                RebaseParameters(ReferenceId = referenceId, BasedOn = Guid.NewGuid())
                CreateReferenceParameters(ReferenceId = referenceId)
                CommitReferenceParameters(ReferenceId = referenceId)
            |]

        for parameters in producerParameters do
            use json = JsonDocument.Parse(Utilities.serialize parameters)
            let mutable serializedReferenceId = Unchecked.defaultof<JsonElement>

            Assert.That(
                json.RootElement.TryGetProperty(nameof ReferenceId, &serializedReferenceId),
                Is.True,
                $"Expected {parameters.GetType().Name} to expose ReferenceId on its serialized request shape."
            )

            Assert.That(serializedReferenceId.GetGuid(), Is.EqualTo(referenceId))

    /// Verifies that reference producing events carry both root hashes.
    [<Test>]
    member _.ReferenceProducingEventsCarryBothRootHashes() =
        let promotionReference = referenceDto ReferenceType.Promotion
        let commitReference = referenceDto ReferenceType.Commit
        let checkpointReference = referenceDto ReferenceType.Checkpoint
        let saveReference = referenceDto ReferenceType.Save
        let tagReference = referenceDto ReferenceType.Tag
        let externalReference = referenceDto ReferenceType.External

        let events =
            [
                BranchEventType.Assigned(promotionReference, directoryVersionId, sha256Hash, blake3Hash, referenceText)
                BranchEventType.Promoted(promotionReference, directoryVersionId, sha256Hash, blake3Hash, referenceText)
                BranchEventType.Committed(commitReference, directoryVersionId, sha256Hash, blake3Hash, referenceText)
                BranchEventType.Checkpointed(checkpointReference, directoryVersionId, sha256Hash, blake3Hash, referenceText)
                BranchEventType.Saved(saveReference, directoryVersionId, sha256Hash, blake3Hash, referenceText)
                BranchEventType.Tagged(tagReference, directoryVersionId, sha256Hash, blake3Hash, referenceText)
                BranchEventType.ExternalCreated(externalReference, directoryVersionId, sha256Hash, blake3Hash, referenceText)
            ]

        for event in events do
            match event with
            | BranchEventType.Assigned (reference, directoryId, sha, blake3, text)
            | BranchEventType.Promoted (reference, directoryId, sha, blake3, text)
            | BranchEventType.Committed (reference, directoryId, sha, blake3, text)
            | BranchEventType.Checkpointed (reference, directoryId, sha, blake3, text)
            | BranchEventType.Saved (reference, directoryId, sha, blake3, text)
            | BranchEventType.Tagged (reference, directoryId, sha, blake3, text)
            | BranchEventType.ExternalCreated (reference, directoryId, sha, blake3, text) ->
                Assert.That(reference.Sha256Hash, Is.EqualTo(sha256Hash))
                Assert.That(reference.Blake3Hash, Is.EqualTo(blake3Hash))
                Assert.That(directoryId, Is.EqualTo(directoryVersionId))
                Assert.That(sha, Is.EqualTo(sha256Hash))
                Assert.That(blake3, Is.EqualTo(blake3Hash))
                Assert.That(text, Is.EqualTo(referenceText))
            | _ -> Assert.Fail($"Unexpected event case: {event}")

    /// Verifies that replay projection keeps latest references with both root hashes.
    [<Test>]
    member _.ReplayProjectionKeepsLatestReferencesWithBothRootHashes() =
        let committed =
            BranchDto.UpdateDto
                (branchEvent (BranchEventType.Committed(referenceDto ReferenceType.Commit, directoryVersionId, sha256Hash, blake3Hash, referenceText)))
                BranchDto.Default

        let saved =
            BranchDto.UpdateDto
                (branchEvent (BranchEventType.Saved(referenceDto ReferenceType.Save, directoryVersionId, sha256Hash, blake3Hash, referenceText)))
                committed

        Assert.That(committed.LatestCommit.Sha256Hash, Is.EqualTo(sha256Hash))
        Assert.That(committed.LatestCommit.Blake3Hash, Is.EqualTo(blake3Hash))
        Assert.That(saved.LatestSave.Sha256Hash, Is.EqualTo(sha256Hash))
        Assert.That(saved.LatestSave.Blake3Hash, Is.EqualTo(blake3Hash))
        Assert.That(saved.LatestCommit.Blake3Hash, Is.EqualTo(blake3Hash))

    /// Verifies that branch creation replay reconstructs visibility ownership and creator state.
    [<Test>]
    member _.ReplayProjectionKeepsVisibilityOwnershipAndCreatorState() =
        let creatorUserId = UserId "creator-user"

        let branch = BranchDto.UpdateDto (createdBranchEvent ResourceVisibility.Private ResourceOwnership.ContributorOwned creatorUserId) BranchDto.Default

        Assert.That(branch.Visibility, Is.EqualTo(ResourceVisibility.Private))
        Assert.That(branch.Ownership, Is.EqualTo(ResourceOwnership.ContributorOwned))
        Assert.That(branch.UserId, Is.EqualTo(creatorUserId))

    /// Verifies that the branch DTO default fails closed before repository policy is applied.
    [<Test>]
    member _.BranchDtoDefaultVisibilityFailsClosed() =
        Assert.That(BranchDto.Default.Visibility, Is.EqualTo(ResourceVisibility.Private))
        Assert.That(BranchDto.Default.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))
    /// #1198: each Reference-creating Branch command keeps its Branch event case, built here with the real constructors
    /// and named by literal, and each event still round-trips as a `BranchEvent` through Grace's serializer.
    [<Test>]
    member _.ReferenceCreatingCommandsKeepTheirBranchEventCases() =
        let basedOn = Guid.Parse("44444444-aaaa-4444-8888-444444444444")
        let promotion = referenceDto ReferenceType.Promotion

        let pairs: (BranchCommand * string * BranchEventType * string) list =
            [
                BranchCommand.Assign(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "Assign",
                BranchEventType.Assigned(promotion, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "Assigned"
                BranchCommand.Promote(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None),
                "Promote",
                BranchEventType.Promoted(promotion, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "Promoted"
                BranchCommand.Commit(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None),
                "Commit",
                BranchEventType.Committed(referenceDto ReferenceType.Commit, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "Committed"
                BranchCommand.Checkpoint(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None),
                "Checkpoint",
                BranchEventType.Checkpointed(referenceDto ReferenceType.Checkpoint, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "Checkpointed"
                BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None),
                "Save",
                BranchEventType.Saved(referenceDto ReferenceType.Save, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "Saved"
                BranchCommand.Tag(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None),
                "Tag",
                BranchEventType.Tagged(referenceDto ReferenceType.Tag, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "Tagged"
                BranchCommand.CreateExternal(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None),
                "CreateExternal",
                BranchEventType.ExternalCreated(referenceDto ReferenceType.External, directoryVersionId, sha256Hash, blake3Hash, referenceText),
                "ExternalCreated"
                BranchCommand.Rebase(referenceId, basedOn), "Rebase", BranchEventType.Rebased basedOn, "Rebased"
            ]

        Assert.Multiple(
            Action (fun () ->
                for command, commandName, event, eventName in pairs do
                    Assert.That(Utilities.getDiscriminatedUnionCaseName command, Is.EqualTo(commandName))
                    Assert.That(Utilities.getDiscriminatedUnionCaseName event, Is.EqualTo(eventName))

                    let roundTripped = Utilities.deserialize<BranchEvent> (Utilities.serialize ({ Event = event; Metadata = metadata }: BranchEvent))

                    let carried =
                        match roundTripped.Event with
                        | BranchEventType.Assigned (reference, _, _, _, _) -> Some("Assigned", reference.ReferenceId)
                        | BranchEventType.Promoted (reference, _, _, _, _) -> Some("Promoted", reference.ReferenceId)
                        | BranchEventType.Committed (reference, _, _, _, _) -> Some("Committed", reference.ReferenceId)
                        | BranchEventType.Checkpointed (reference, _, _, _, _) -> Some("Checkpointed", reference.ReferenceId)
                        | BranchEventType.Saved (reference, _, _, _, _) -> Some("Saved", reference.ReferenceId)
                        | BranchEventType.Tagged (reference, _, _, _, _) -> Some("Tagged", reference.ReferenceId)
                        | BranchEventType.ExternalCreated (reference, _, _, _, _) -> Some("ExternalCreated", reference.ReferenceId)
                        | BranchEventType.Rebased rebasedOn -> Some("Rebased", rebasedOn)
                        | _ -> None

                    let expectedId = if eventName = "Rebased" then basedOn else referenceId
                    Assert.That(carried, Is.EqualTo(Some(eventName, expectedId)), $"{eventName} after a serializer round trip"))
        )

    /// #1198: each Reference-creating Branch event, applied to the in-memory projection, sets exactly the slots it sets
    /// today. Assign and Promote move BasedOn, LatestReference and LatestPromotion; Commit, Checkpoint and Save move
    /// LatestReference and their own slot; Tag and CreateExternal move no slot. Those seven mark the Branch for recompute.
    /// Rebase moves only BasedOn, to the based-on Reference recorded on the event, and leaves the recompute flag alone.
    [<Test>]
    member _.ReferenceCreatingEventsUpdateTheProjectionAndMarkRecomputeAsToday() =
        let reference (n: int) referenceType = { referenceDto referenceType with ReferenceId = Guid.Parse($"11980000-aaaa-4444-8888-0000000000{n:D2}") }

        let current =
            { BranchDto.Default with
                BranchId = branchId
                BasedOn = reference 1 ReferenceType.Rebase
                LatestReference = reference 6 ReferenceType.Tag
                LatestPromotion = reference 3 ReferenceType.Promotion
                LatestCommit = reference 4 ReferenceType.Commit
                LatestCheckpoint = reference 5 ReferenceType.Checkpoint
                LatestSave = reference 2 ReferenceType.Save
                ShouldRecomputeLatestReferences = false
            }

        // A Commit and then a Rebase before the next Get: the Rebase finds a recompute already pending.
        let pending = { current with ShouldRecomputeLatestReferences = true }
        let applied = { current with UpdatedAt = Some timestamp }
        let assigned = reference 11 ReferenceType.Promotion
        let promoted = reference 12 ReferenceType.Promotion
        let committed = reference 13 ReferenceType.Commit
        let checkpointed = reference 14 ReferenceType.Checkpoint
        let saved = reference 15 ReferenceType.Save
        let tagged = reference 16 ReferenceType.Tag
        let external = reference 17 ReferenceType.External
        let rebasedOnto = reference 18 ReferenceType.Promotion

        let cases: (string * BranchEvent * BranchDto) list =
            [
                "Assigned",
                branchEvent (BranchEventType.Assigned(assigned, directoryVersionId, sha256Hash, blake3Hash, referenceText)),
                { applied with BasedOn = assigned; LatestReference = assigned; LatestPromotion = assigned; ShouldRecomputeLatestReferences = true }
                "Promoted",
                branchEvent (BranchEventType.Promoted(promoted, directoryVersionId, sha256Hash, blake3Hash, referenceText)),
                { applied with BasedOn = promoted; LatestReference = promoted; LatestPromotion = promoted; ShouldRecomputeLatestReferences = true }
                "Committed",
                branchEvent (BranchEventType.Committed(committed, directoryVersionId, sha256Hash, blake3Hash, referenceText)),
                { applied with LatestReference = committed; LatestCommit = committed; ShouldRecomputeLatestReferences = true }
                "Checkpointed",
                branchEvent (BranchEventType.Checkpointed(checkpointed, directoryVersionId, sha256Hash, blake3Hash, referenceText)),
                { applied with LatestReference = checkpointed; LatestCheckpoint = checkpointed; ShouldRecomputeLatestReferences = true }
                "Saved",
                branchEvent (BranchEventType.Saved(saved, directoryVersionId, sha256Hash, blake3Hash, referenceText)),
                { applied with LatestReference = saved; LatestSave = saved; ShouldRecomputeLatestReferences = true }
                "Tagged",
                branchEvent (BranchEventType.Tagged(tagged, directoryVersionId, sha256Hash, blake3Hash, referenceText)),
                { applied with ShouldRecomputeLatestReferences = true }
                "ExternalCreated",
                branchEvent (BranchEventType.ExternalCreated(external, directoryVersionId, sha256Hash, blake3Hash, referenceText)),
                { applied with ShouldRecomputeLatestReferences = true }
                "Rebased", branchEventWithBasedOn (BranchEventType.Rebased rebasedOnto.ReferenceId) rebasedOnto, { applied with BasedOn = rebasedOnto }
            ]

        let rebasedEvent = branchEventWithBasedOn (BranchEventType.Rebased rebasedOnto.ReferenceId) rebasedOnto

        Assert.Multiple(
            Action (fun () ->
                for name, event, expected in cases do
                    Assert.That(BranchDto.UpdateDto event current, Is.EqualTo(expected), name)

                Assert.That(
                    BranchDto.UpdateDto rebasedEvent pending,
                    Is.EqualTo({ pending with BasedOn = rebasedOnto; UpdatedAt = Some timestamp }),
                    "Rebased with a recompute pending"
                ))
        )
