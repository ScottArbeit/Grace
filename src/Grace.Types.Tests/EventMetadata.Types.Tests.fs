namespace Grace.Types.Tests

open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic

/// Contains tests covering event metadata types behavior.
[<TestFixture>]
type EventMetadataTypesTests() =

    /// Verifies that client type round trips through grace json serialization.
    [<Test>]
    member _.ClientTypeRoundTripsThroughGraceJsonSerialization() =
        let metadata =
            {
                Timestamp = Instant.FromUtc(2026, 5, 21, 12, 0)
                CorrelationId = "corr-cli"
                Principal = "tester"
                ClientType = Some(ClientType.CLI "0.1.2.3")
                Properties = Dictionary<string, string>()
            }

        let roundTrip = metadata |> serialize |> deserialize<EventMetadata>

        match roundTrip.ClientType with
        | Some(ClientType.CLI version) -> Assert.That(version, Is.EqualTo("0.1.2.3"))
        | other -> Assert.Fail($"Expected CLI client type, got {other}.")

/// Contains tests covering the deletion and initialization fields that each UpdateDto function sets from an event.
[<TestFixture>]
type EventTimestampUpdateDtoTests() =

    /// The synthetic event time. It is far in the past, so a value read from the clock can't match it.
    let eventTime = Instant.FromUtc(2001, 2, 3, 4, 5)

    /// The reason given to every synthetic deletion.
    let reason: DeleteReason = "no longer needed"

    /// Builds event metadata recorded at the synthetic event time.
    let metadata = { EventMetadata.New "corr-event-time" "tester" with Timestamp = eventTime }

    /// Checks that a deleted item shows the deletion event's time and reason.
    let assertDeleted (deletedAt: Instant option) (deleteReason: DeleteReason) =
        Assert.Multiple(
            System.Action(fun () ->
                Assert.That(deletedAt, Is.EqualTo(Some eventTime), "DeletedAt")
                Assert.That(deleteReason, Is.EqualTo(reason), "DeleteReason"))
        )

    /// Checks that an undeleted item shows no deletion time or reason.
    let assertCleared (deletedAt: Instant option) (deleteReason: DeleteReason) =
        Assert.Multiple(
            System.Action(fun () ->
                Assert.That(deletedAt.IsNone, Is.True, "DeletedAt")
                Assert.That(deleteReason, Is.EqualTo(String.Empty), "DeleteReason"))
        )

    /// Verifies that a deleted Owner shows the deletion event's time and reason.
    [<Test>]
    member _.OwnerDeletionUsesEventTime() =
        let event: Owner.OwnerEvent = { Event = Owner.OwnerEventType.LogicalDeleted(false, reason); Metadata = metadata }
        let updated = Owner.OwnerDto.UpdateDto event Owner.OwnerDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that undeleting an Owner clears its deletion time and reason.
    [<Test>]
    member _.OwnerUndeletionClearsDeletion() =
        let event: Owner.OwnerEvent = { Event = Owner.OwnerEventType.Undeleted; Metadata = metadata }
        let deleted = { Owner.OwnerDto.Default with DeletedAt = Some eventTime; DeleteReason = reason }
        let updated = Owner.OwnerDto.UpdateDto event deleted
        assertCleared updated.DeletedAt updated.DeleteReason

    /// Verifies that a deleted Organization shows the deletion event's time and reason.
    [<Test>]
    member _.OrganizationDeletionUsesEventTime() =
        let event: Organization.OrganizationEvent = { Event = Organization.OrganizationEventType.LogicalDeleted(false, reason); Metadata = metadata }
        let updated = Organization.OrganizationDto.UpdateDto event Organization.OrganizationDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that undeleting an Organization clears its deletion time and reason.
    [<Test>]
    member _.OrganizationUndeletionClearsDeletion() =
        let event: Organization.OrganizationEvent = { Event = Organization.OrganizationEventType.Undeleted; Metadata = metadata }
        let deleted = { Organization.OrganizationDto.Default with DeletedAt = Some eventTime; DeleteReason = reason }
        let updated = Organization.OrganizationDto.UpdateDto event deleted
        assertCleared updated.DeletedAt updated.DeleteReason

    /// Verifies that a deleted Repository shows the deletion event's time and reason.
    [<Test>]
    member _.RepositoryDeletionUsesEventTime() =
        let event: Repository.RepositoryEvent = { Event = Repository.RepositoryEventType.LogicalDeleted(false, reason); Metadata = metadata }
        let updated = Repository.RepositoryDto.UpdateDto event Repository.RepositoryDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that undeleting a Repository clears its deletion time and reason.
    [<Test>]
    member _.RepositoryUndeletionClearsDeletion() =
        let event: Repository.RepositoryEvent = { Event = Repository.RepositoryEventType.Undeleted; Metadata = metadata }
        let deleted = { Repository.RepositoryDto.Default with DeletedAt = Some eventTime; DeleteReason = reason }
        let updated = Repository.RepositoryDto.UpdateDto event deleted
        assertCleared updated.DeletedAt updated.DeleteReason

    /// Verifies that a deleted Branch shows the deletion event's time and reason.
    [<Test>]
    member _.BranchDeletionUsesEventTime() =
        let event: Branch.BranchEvent = { Event = Branch.BranchEventType.LogicalDeleted(false, reason, false, Option.None); Metadata = metadata }
        let updated = Branch.BranchDto.UpdateDto event Branch.BranchDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that undeleting a Branch clears its deletion time and reason.
    [<Test>]
    member _.BranchUndeletionClearsDeletion() =
        let event: Branch.BranchEvent = { Event = Branch.BranchEventType.Undeleted; Metadata = metadata }
        let deleted = { Branch.BranchDto.Default with DeletedAt = Some eventTime; DeleteReason = reason }
        let updated = Branch.BranchDto.UpdateDto event deleted
        assertCleared updated.DeletedAt updated.DeleteReason

    /// Verifies that a deleted Reference shows the deletion event's time and reason.
    [<Test>]
    member _.ReferenceDeletionUsesEventTime() =
        let event: Reference.ReferenceEvent = { Event = Reference.ReferenceEventType.LogicalDeleted(false, reason); Metadata = metadata }
        let updated = Reference.ReferenceDto.UpdateDto event Reference.ReferenceDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that undeleting a Reference clears its deletion time and reason.
    [<Test>]
    member _.ReferenceUndeletionClearsDeletion() =
        let event: Reference.ReferenceEvent = { Event = Reference.ReferenceEventType.Undeleted; Metadata = metadata }
        let deleted = { Reference.ReferenceDto.Default with DeletedAt = Some eventTime; DeleteReason = reason }
        let updated = Reference.ReferenceDto.UpdateDto event deleted
        assertCleared updated.DeletedAt updated.DeleteReason

    /// Verifies that a deleted DirectoryVersion shows the deletion event's time and reason.
    [<Test>]
    member _.DirectoryVersionDeletionUsesEventTime() =
        let eventType = Grace.Types.DirectoryVersion.DirectoryVersionEventType.LogicalDeleted reason
        let event: Grace.Types.DirectoryVersion.DirectoryVersionEvent = { Event = eventType; Metadata = metadata }
        let updated = Grace.Types.DirectoryVersion.DirectoryVersionDto.UpdateDto event Grace.Types.DirectoryVersion.DirectoryVersionDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that undeleting a DirectoryVersion clears its deletion time and reason.
    [<Test>]
    member _.DirectoryVersionUndeletionClearsDeletion() =
        let eventType = Grace.Types.DirectoryVersion.DirectoryVersionEventType.Undeleted
        let event: Grace.Types.DirectoryVersion.DirectoryVersionEvent = { Event = eventType; Metadata = metadata }
        let deleted = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DeletedAt = Some eventTime; DeleteReason = reason }
        let updated = Grace.Types.DirectoryVersion.DirectoryVersionDto.UpdateDto event deleted
        assertCleared updated.DeletedAt updated.DeleteReason

    /// Verifies that a deleted PromotionSet shows the deletion event's time and reason.
    [<Test>]
    member _.PromotionSetDeletionUsesEventTime() =
        let event: PromotionSet.PromotionSetEvent = { Event = PromotionSet.PromotionSetEventType.LogicalDeleted(false, reason); Metadata = metadata }
        let updated = PromotionSet.PromotionSetDto.UpdateDto event PromotionSet.PromotionSetDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that a deleted ValidationSet shows the deletion event's time and reason.
    [<Test>]
    member _.ValidationSetDeletionUsesEventTime() =
        let event: Validation.ValidationSetEvent = { Event = Validation.ValidationSetEventType.LogicalDeleted(false, reason); Metadata = metadata }
        let updated = Validation.ValidationSetDto.UpdateDto event Validation.ValidationSetDto.Default
        assertDeleted updated.DeletedAt updated.DeleteReason

    /// Verifies that a Repository's InitializedAt is the time of its initialization event.
    [<Test>]
    member _.RepositoryInitializationUsesEventTime() =
        let event: Repository.RepositoryEvent =
            {
                Event =
                    Repository.RepositoryEventType.Initialized("sample", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ObjectStorageProvider.AzureBlobStorage)
                Metadata = metadata
            }

        let updated = Repository.RepositoryDto.UpdateDto event Repository.RepositoryDto.Default
        Assert.That(updated.InitializedAt, Is.EqualTo(Some eventTime))
        Assert.That(updated.CreatedAt, Is.EqualTo Repository.RepositoryDto.Default.CreatedAt)
        let apply kind dto = Repository.RepositoryDto.UpdateDto { event with Event = kind } dto

        let completed =
            updated
            |> apply (Repository.NameSet "changed")
            |> apply Repository.AccessStarted
            |> apply (Repository.Created("sample", updated.RepositoryId, updated.OwnerId, updated.OrganizationId, updated.ObjectStorageProvider))

        Assert.That(completed.RepositoryName, Is.EqualTo "changed")
        Assert.That(completed.CreatedAt, Is.EqualTo eventTime)
