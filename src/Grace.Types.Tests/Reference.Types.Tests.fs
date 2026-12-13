namespace Grace.Types.Tests

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Visibility
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Text.Json.Serialization

/// Contains tests covering reference dto behavior.
[<Parallelizable(ParallelScope.All)>]
type ReferenceDtoTests() =

    let timestamp = Instant.FromUtc(2026, 6, 9, 10, 0)
    let referenceId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let ownerId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let organizationId = Guid.Parse("33333333-3333-3333-3333-333333333333")
    let repositoryId = Guid.Parse("44444444-4444-4444-4444-444444444444")
    let branchId = Guid.Parse("55555555-5555-5555-5555-555555555555")
    let directoryId = Guid.Parse("66666666-6666-6666-6666-666666666666")
    let promotionSetId = Guid.Parse("77777777-7777-7777-7777-777777777777")
    let rootSha256Hash = Sha256Hash "root-sha256"
    let rootBlake3Hash = Blake3Hash "root-blake3"

    /// Builds a deterministic metadata fixture for the types reference assertions.
    let createMetadata principal timestamp =
        {
            Timestamp = timestamp
            CorrelationId = "reference-created-by-tests"
            Principal = principal
            ClientType = Option.None
            Properties = Dictionary<string, string>()
        }

    /// Builds a deterministic created event fixture for the types reference assertions.
    let createdEvent principal =
        {
            Event =
                ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    directoryId,
                    rootSha256Hash,
                    rootBlake3Hash,
                    ReferenceType.Commit,
                    ReferenceText "commit reference",
                    Seq.empty,
                    Skip
                )
            Metadata = createMetadata principal timestamp
        }

    /// Verifies that created event with principal populates created by.
    [<Test>]
    member _.CreatedEventWithPrincipalPopulatesCreatedBy() =
        let updated = ReferenceDto.UpdateDto (createdEvent "alice@example.test") ReferenceDto.Default

        Assert.That(updated.Sha256Hash, Is.EqualTo(rootSha256Hash))
        Assert.That(updated.Blake3Hash, Is.EqualTo(rootBlake3Hash))
        Assert.That(updated.DirectoryId, Is.EqualTo(directoryId))
        Assert.That(updated.CreatedBy, Is.EqualTo(Some "alice@example.test"))
        Assert.That(updated.CreatedAt, Is.EqualTo(timestamp))

    /// Verifies that default reference dto uses explicit empty blake3 for legacy replay boundary.
    [<Test>]
    member _.DefaultReferenceDtoUsesExplicitEmptyBlake3ForLegacyReplayBoundary() =
        Assert.That(ReferenceDto.Default.Sha256Hash, Is.EqualTo(Sha256Hash String.Empty))
        Assert.That(ReferenceDto.Default.Blake3Hash, Is.EqualTo(Blake3Hash String.Empty))

    /// Verifies that default and blank created principal keep created by missing.
    [<Test>]
    member _.DefaultAndBlankCreatedPrincipalKeepCreatedByMissing() =
        let updated = ReferenceDto.UpdateDto (createdEvent " ") ReferenceDto.Default

        Assert.That(ReferenceDto.Default.CreatedBy, Is.EqualTo(Option.None))
        Assert.That(updated.CreatedBy, Is.EqualTo(Option.None))

    /// Verifies that json serialization writes nullable created by.
    [<Test>]
    member _.JsonSerializationWritesNullableCreatedBy() =
        let withCreator = ReferenceDto.UpdateDto (createdEvent "alice@example.test") ReferenceDto.Default
        let withoutCreator = { withCreator with CreatedBy = Option.None }

        let withCreatorJson = serialize withCreator
        let withoutCreatorJson = serialize withoutCreator

        Assert.That(withCreatorJson, Does.Contain("\"CreatedBy\": \"alice@example.test\""))
        Assert.That(withoutCreatorJson, Does.Contain("\"CreatedBy\": null"))

        let roundTripWithoutCreator = deserialize<ReferenceDto> withoutCreatorJson
        Assert.That(roundTripWithoutCreator.CreatedBy, Is.EqualTo(Option.None))

    /// Verifies that current-branch notification JSON carries lookup fields without transport details.
    [<Test>]
    member _.CurrentBranchReferenceNotificationJsonCarriesLookupFieldsOnly() =
        let payload =
            { CurrentBranchReferenceNotification.Default with
                ReferenceId = referenceId
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = branchId
                BranchName = BranchName "feature/current"
                DirectoryId = directoryId
                Sha256Hash = rootSha256Hash
                Blake3Hash = rootBlake3Hash
                ReferenceType = ReferenceType.Save
                ReferenceText = ReferenceText "watch save"
                CorrelationId = "corr-current-branch"
            }

        let json = serialize payload
        let roundTrip = deserialize<CurrentBranchReferenceNotification> json

        Assert.Multiple(
            System.Action (fun () ->
                Assert.That(roundTrip.ReferenceId, Is.EqualTo(referenceId))
                Assert.That(roundTrip.RepositoryId, Is.EqualTo(repositoryId))
                Assert.That(roundTrip.BranchId, Is.EqualTo(branchId))
                Assert.That(roundTrip.BranchName, Is.EqualTo(BranchName "feature/current"))
                Assert.That(roundTrip.DirectoryId, Is.EqualTo(directoryId))
                Assert.That(roundTrip.ReferenceType, Is.EqualTo(ReferenceType.Save))
                Assert.That(roundTrip.CorrelationId, Is.EqualTo("corr-current-branch"))
                Assert.That(json, Does.Not.Contain("Sas"))
                Assert.That(json, Does.Not.Contain("Download"))
                Assert.That(json, Does.Not.Contain("BlobUri")))
        )

    /// Verifies that current-branch notifications stay limited to Reference kinds Watch can materialize later.
    [<Test>]
    member _.CurrentBranchReferenceNotificationEligibilityExcludesPromotionAndMetadataReferences() =
        let eligible =
            [|
                ReferenceType.Commit
                ReferenceType.Checkpoint
                ReferenceType.Save
            |]

        let ineligible =
            [|
                ReferenceType.Promotion
                ReferenceType.Tag
                ReferenceType.External
                ReferenceType.Rebase
            |]

        Assert.Multiple(
            System.Action (fun () ->
                for referenceType in eligible do
                    Assert.That(CurrentBranchReferenceNotification.IsEligibleReferenceType referenceType, Is.True, $"Expected {referenceType} to be eligible.")

                for referenceType in ineligible do
                    Assert.That(
                        CurrentBranchReferenceNotification.IsEligibleReferenceType referenceType,
                        Is.False,
                        $"Expected {referenceType} to be ineligible."
                    ))
        )

    /// Verifies that update events do not overwrite created by.
    [<Test>]
    member _.UpdateEventsDoNotOverwriteCreatedBy() =
        let created = ReferenceDto.UpdateDto (createdEvent "alice@example.test") ReferenceDto.Default

        let linkAddedEvent =
            {
                Event = ReferenceEventType.LinkAdded(ReferenceLinkType.PromotionSetTerminal promotionSetId)
                Metadata = createMetadata "bob@example.test" (timestamp + Duration.FromMinutes(1.0))
            }

        let deletedEvent =
            {
                Event = ReferenceEventType.LogicalDeleted(false, "cleanup")
                Metadata = createMetadata "carol@example.test" (timestamp + Duration.FromMinutes(2.0))
            }

        let linked = ReferenceDto.UpdateDto linkAddedEvent created
        let deleted = ReferenceDto.UpdateDto deletedEvent linked

        Assert.That(linked.CreatedBy, Is.EqualTo(Some "alice@example.test"))
        Assert.That(deleted.CreatedBy, Is.EqualTo(Some "alice@example.test"))
        Assert.That(linked.UpdatedAt, Is.EqualTo(Some(timestamp + Duration.FromMinutes(1.0))))
        Assert.That(deleted.UpdatedAt, Is.EqualTo(Some(timestamp + Duration.FromMinutes(2.0))))

    /// Verifies that created event inherits durable visibility metadata.
    [<Test>]
    member _.CreatedEventInheritsVisibilityMetadata() =
        let referenceEvent = createdEvent "alice@example.test"
        referenceEvent.Metadata.Properties[ "InheritedVisibility" ] <- "Public"
        referenceEvent.Metadata.Properties[ "InheritedOwnership" ] <- "ContributorOwned"
        referenceEvent.Metadata.Properties[ "InheritedCreatorUserId" ] <- "creator-user-1"

        let updated = ReferenceDto.UpdateDto referenceEvent ReferenceDto.Default

        Assert.That(updated.Visibility, Is.EqualTo(ResourceVisibility.Public))
        Assert.That(updated.Ownership, Is.EqualTo(ResourceOwnership.ContributorOwned))
        Assert.That(updated.CreatorUserId, Is.EqualTo(Some(UserId "creator-user-1")))

    /// Verifies that legacy created references without visibility metadata remain public branch authority.
    [<Test>]
    member _.CreatedEventWithoutInheritedVisibilityDefaultsToPublicAuthority() =
        let updated = ReferenceDto.UpdateDto (createdEvent "alice@example.test") ReferenceDto.Default

        Assert.That(updated.Visibility, Is.EqualTo(ResourceVisibility.Public))
        Assert.That(updated.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))
        Assert.That(updated.CreatorUserId, Is.EqualTo(Option.None))

    /// Verifies that explicit private inherited visibility still hides contributor-owned reference authority.
    [<Test>]
    member _.CreatedEventWithPrivateInheritedVisibilityStaysPrivateAuthority() =
        let referenceEvent = createdEvent "alice@example.test"
        referenceEvent.Metadata.Properties[ "InheritedVisibility" ] <- "Private"
        referenceEvent.Metadata.Properties[ "InheritedOwnership" ] <- "ContributorOwned"
        referenceEvent.Metadata.Properties[ "InheritedCreatorUserId" ] <- "creator-user-2"

        let updated = ReferenceDto.UpdateDto referenceEvent ReferenceDto.Default

        Assert.That(updated.Visibility, Is.EqualTo(ResourceVisibility.Private))
        Assert.That(updated.Ownership, Is.EqualTo(ResourceOwnership.ContributorOwned))
        Assert.That(updated.CreatorUserId, Is.EqualTo(Some(UserId "creator-user-2")))

    /// Verifies that reveal events persist public visibility and operation id replay evidence.
    [<Test>]
    member _.RevealEventPersistsPublicVisibilityAndOperationEvidence() =
        let created = ReferenceDto.UpdateDto (createdEvent "alice@example.test") ReferenceDto.Default

        let revealTimestamp = timestamp + Duration.FromMinutes(5.0)

        let revealEvent =
            {
                Event =
                    ReferenceEventType.Revealed("reveal-op-1", "reviewer@example.test", "accepted work", ResourceVisibility.Private, ResourceVisibility.Public)
                Metadata = createMetadata "reviewer@example.test" revealTimestamp
            }

        let revealed = ReferenceDto.UpdateDto revealEvent created

        Assert.That(revealed.Visibility, Is.EqualTo(ResourceVisibility.Public))
        Assert.That(revealed.LastRevealOperationId, Is.EqualTo(Some "reveal-op-1"))
        Assert.That(revealed.RevealedBy, Is.EqualTo(Some "reviewer@example.test"))
        Assert.That(revealed.RevealedAt, Is.EqualTo(Some revealTimestamp))
        Assert.That(revealed.RevealReason, Is.EqualTo(Some "accepted work"))

/// #1114 compatibility. Reference and Branch JSON written before References recorded a Library anchor must still load
/// through Grace's real serializer options, with every field intact and no anchor. Each literal below is exactly what
/// was written for these values before anchors: a stored Reference event stream, a stored ReferenceDto, a stored Branch
/// event stream whose Saved event embeds a ReferenceDto, and the Service Bus body of a Reference Created event. The event
/// literals are what bf365043 wrote. The ReferenceDto literals are what the Visibility branch wrote before anchors
/// (#638 adds the visibility fields to ReferenceDto; #1246 accepts that ReferenceDto JSON from before #638 doesn't load).
[<Parallelizable(ParallelScope.All)>]
type ReferencePreChangeJsonTests() =

    let timestamp = Instant.FromUtc(2026, 6, 9, 10, 0)
    let referenceId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let ownerId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let organizationId = Guid.Parse("33333333-3333-3333-3333-333333333333")
    let repositoryId = Guid.Parse("44444444-4444-4444-4444-444444444444")
    let branchId = Guid.Parse("55555555-5555-5555-5555-555555555555")
    let directoryId = Guid.Parse("66666666-6666-6666-6666-666666666666")
    let basedOn = Guid.Parse("99999999-9999-4999-8999-999999999999")

    /// The anchor a Created event loads with when its JSON has none.
    let unanchored = Skippable<Grace.Types.Library.LibraryAnchor>.Skip

    /// The anchor a Created event carries when its creation path read the Library catalog.
    let anchoredWith (anchor: Grace.Types.Library.LibraryAnchor) = Include anchor

    /// The ReferenceDto fields written before anchors, in order. The public Reference shape must stay exactly this.
    let preChangeReferenceDtoFields =
        [
            "Class"
            "ReferenceId"
            "OwnerId"
            "OrganizationId"
            "RepositoryId"
            "BranchId"
            "DirectoryId"
            "Sha256Hash"
            "Blake3Hash"
            "ReferenceType"
            "ReferenceText"
            "Links"
            "Visibility"
            "Ownership"
            "CreatorUserId"
            "LastRevealOperationId"
            "RevealedBy"
            "RevealedAt"
            "RevealReason"
            "CreatedBy"
            "CreatedAt"
            "UpdatedAt"
            "DeletedAt"
            "DeleteReason"
        ]

    /// Exactly what bf365043 wrote for these values.
    let preChangeReferenceEvents =
        """[
  {
    "Event": {
      "created": {
        "ReferenceId": "11111111-1111-1111-1111-111111111111",
        "OwnerId": "22222222-2222-2222-2222-222222222222",
        "OrganizationId": "33333333-3333-3333-3333-333333333333",
        "RepositoryId": "44444444-4444-4444-4444-444444444444",
        "BranchId": "55555555-5555-5555-5555-555555555555",
        "DirectoryId": "66666666-6666-6666-6666-666666666666",
        "Sha256Hash": "root-sha256",
        "Blake3Hash": "root-blake3",
        "ReferenceType": "save",
        "ReferenceText": "pre-change save",
        "Links": [
          {
            "basedOn": "99999999-9999-4999-8999-999999999999"
          }
        ]
      }
    },
    "Metadata": {
      "Timestamp": "2026-06-09T10:00:00Z",
      "CorrelationId": "corr-pre-change",
      "Principal": "alice@example.test",
      "ClientType": null,
      "Properties": {
        "RepositoryId": "44444444-4444-4444-4444-444444444444"
      }
    }
  }
]"""

    /// Exactly what the Visibility branch wrote for these values before anchors.
    let preChangeReferenceDto =
        """{
  "Class": "ReferenceDto",
  "ReferenceId": "11111111-1111-1111-1111-111111111111",
  "OwnerId": "22222222-2222-2222-2222-222222222222",
  "OrganizationId": "33333333-3333-3333-3333-333333333333",
  "RepositoryId": "44444444-4444-4444-4444-444444444444",
  "BranchId": "55555555-5555-5555-5555-555555555555",
  "DirectoryId": "66666666-6666-6666-6666-666666666666",
  "Sha256Hash": "root-sha256",
  "Blake3Hash": "root-blake3",
  "ReferenceType": "save",
  "ReferenceText": "pre-change save",
  "Links": [
    {
      "basedOn": "99999999-9999-4999-8999-999999999999"
    }
  ],
  "Visibility": "public",
  "Ownership": "repositoryOwned",
  "CreatorUserId": null,
  "LastRevealOperationId": null,
  "RevealedBy": null,
  "RevealedAt": null,
  "RevealReason": null,
  "CreatedBy": "alice@example.test",
  "CreatedAt": "2026-06-09T10:00:00Z",
  "UpdatedAt": "2026-06-09T10:00:00Z",
  "DeletedAt": null,
  "DeleteReason": ""
}"""

    /// Exactly what the Visibility branch wrote for these values before anchors.
    let preChangeBranchEvents =
        """[
  {
    "Event": {
      "saved": {
        "referenceDto": {
          "Class": "ReferenceDto",
          "ReferenceId": "11111111-1111-1111-1111-111111111111",
          "OwnerId": "22222222-2222-2222-2222-222222222222",
          "OrganizationId": "33333333-3333-3333-3333-333333333333",
          "RepositoryId": "44444444-4444-4444-4444-444444444444",
          "BranchId": "55555555-5555-5555-5555-555555555555",
          "DirectoryId": "66666666-6666-6666-6666-666666666666",
          "Sha256Hash": "root-sha256",
          "Blake3Hash": "root-blake3",
          "ReferenceType": "save",
          "ReferenceText": "pre-change save",
          "Links": [
            {
              "basedOn": "99999999-9999-4999-8999-999999999999"
            }
          ],
          "Visibility": "public",
          "Ownership": "repositoryOwned",
          "CreatorUserId": null,
          "LastRevealOperationId": null,
          "RevealedBy": null,
          "RevealedAt": null,
          "RevealReason": null,
          "CreatedBy": "alice@example.test",
          "CreatedAt": "2026-06-09T10:00:00Z",
          "UpdatedAt": "2026-06-09T10:00:00Z",
          "DeletedAt": null,
          "DeleteReason": ""
        },
        "directoryVersionId": "66666666-6666-6666-6666-666666666666",
        "sha256Hash": "root-sha256",
        "blake3Hash": "root-blake3",
        "referenceText": "pre-change save"
      }
    },
    "Metadata": {
      "Timestamp": "2026-06-09T10:00:00Z",
      "CorrelationId": "corr-pre-change",
      "Principal": "alice@example.test",
      "ClientType": null,
      "Properties": {
        "RepositoryId": "44444444-4444-4444-4444-444444444444"
      }
    }
  }
]"""

    /// Exactly what bf365043 wrote for these values.
    let preChangeReferenceCreatedMessage =
        """{
  "referenceEvent": {
    "Event": {
      "created": {
        "ReferenceId": "11111111-1111-1111-1111-111111111111",
        "OwnerId": "22222222-2222-2222-2222-222222222222",
        "OrganizationId": "33333333-3333-3333-3333-333333333333",
        "RepositoryId": "44444444-4444-4444-4444-444444444444",
        "BranchId": "55555555-5555-5555-5555-555555555555",
        "DirectoryId": "66666666-6666-6666-6666-666666666666",
        "Sha256Hash": "root-sha256",
        "Blake3Hash": "root-blake3",
        "ReferenceType": "save",
        "ReferenceText": "pre-change save",
        "Links": [
          {
            "basedOn": "99999999-9999-4999-8999-999999999999"
          }
        ]
      }
    },
    "Metadata": {
      "Timestamp": "2026-06-09T10:00:00Z",
      "CorrelationId": "corr-pre-change",
      "Principal": "alice@example.test",
      "ClientType": null,
      "Properties": {
        "RepositoryId": "44444444-4444-4444-4444-444444444444"
      }
    }
  }
}"""

    /// The property names of a JSON object, in order.
    let propertyNames (element: System.Text.Json.JsonElement) =
        element.EnumerateObject()
        |> Seq.map (fun property -> property.Name)
        |> Seq.toList

    /// Checks every field of the pre-change Reference.
    let assertPreChangeReference (referenceDto: ReferenceDto) =
        Assert.That(referenceDto.Class, Is.EqualTo(nameof ReferenceDto))
        Assert.That(referenceDto.ReferenceId, Is.EqualTo(referenceId))
        Assert.That(referenceDto.OwnerId, Is.EqualTo(ownerId))
        Assert.That(referenceDto.OrganizationId, Is.EqualTo(organizationId))
        Assert.That(referenceDto.RepositoryId, Is.EqualTo(repositoryId))
        Assert.That(referenceDto.BranchId, Is.EqualTo(branchId))
        Assert.That(referenceDto.DirectoryId, Is.EqualTo(directoryId))
        Assert.That(referenceDto.Sha256Hash, Is.EqualTo(Sha256Hash "root-sha256"))
        Assert.That(referenceDto.Blake3Hash, Is.EqualTo(Blake3Hash "root-blake3"))
        Assert.That(referenceDto.ReferenceType, Is.EqualTo(ReferenceType.Save))
        Assert.That(referenceDto.ReferenceText, Is.EqualTo(ReferenceText "pre-change save"))
        Assert.That(referenceDto.Links |> Seq.toList, Is.EqualTo([ ReferenceLinkType.BasedOn basedOn ]))
        Assert.That(referenceDto.Visibility, Is.EqualTo(ResourceVisibility.Public))
        Assert.That(referenceDto.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))
        Assert.That(referenceDto.CreatorUserId, Is.EqualTo(Option<UserId>.None))
        Assert.That(referenceDto.LastRevealOperationId, Is.EqualTo(Option<string>.None))
        Assert.That(referenceDto.RevealedBy, Is.EqualTo(Option<string>.None))
        Assert.That(referenceDto.RevealedAt, Is.EqualTo(Option<Instant>.None))
        Assert.That(referenceDto.RevealReason, Is.EqualTo(Option<string>.None))
        Assert.That(referenceDto.CreatedBy, Is.EqualTo(Some "alice@example.test"))
        Assert.That(referenceDto.CreatedAt, Is.EqualTo(timestamp))
        Assert.That(referenceDto.UpdatedAt, Is.EqualTo(Some timestamp))
        Assert.That(referenceDto.DeletedAt, Is.EqualTo(Option<Instant>.None))
        Assert.That(referenceDto.DeleteReason, Is.EqualTo(String.Empty))

    /// Checks every field of the pre-change Created event, including that it loads with no anchor.
    let assertPreChangeCreated (referenceEvent: ReferenceEvent) =
        match referenceEvent.Event with
        | ReferenceEventType.Created (eventReferenceId,
                                      eventOwnerId,
                                      eventOrganizationId,
                                      eventRepositoryId,
                                      eventBranchId,
                                      eventDirectoryId,
                                      sha256Hash,
                                      blake3Hash,
                                      referenceType,
                                      referenceText,
                                      links,
                                      libraryAnchor) ->
            Assert.That(eventReferenceId, Is.EqualTo(referenceId))
            Assert.That(eventOwnerId, Is.EqualTo(ownerId))
            Assert.That(eventOrganizationId, Is.EqualTo(organizationId))
            Assert.That(eventRepositoryId, Is.EqualTo(repositoryId))
            Assert.That(eventBranchId, Is.EqualTo(branchId))
            Assert.That(eventDirectoryId, Is.EqualTo(directoryId))
            Assert.That(sha256Hash, Is.EqualTo(Sha256Hash "root-sha256"))
            Assert.That(blake3Hash, Is.EqualTo(Blake3Hash "root-blake3"))
            Assert.That(referenceType, Is.EqualTo(ReferenceType.Save))
            Assert.That(referenceText, Is.EqualTo(ReferenceText "pre-change save"))
            Assert.That(links |> Seq.toList, Is.EqualTo([ ReferenceLinkType.BasedOn basedOn ]))
            Assert.That(libraryAnchor, Is.EqualTo(unanchored))
        | other -> Assert.Fail($"Expected a Created event, got {other}.")

        Assert.That(referenceEvent.Metadata.Timestamp, Is.EqualTo(timestamp))
        Assert.That(referenceEvent.Metadata.CorrelationId, Is.EqualTo("corr-pre-change"))
        Assert.That(referenceEvent.Metadata.Principal, Is.EqualTo("alice@example.test"))
        Assert.That(referenceEvent.Metadata.ClientType, Is.EqualTo(Option<ClientType>.None))
        Assert.That(referenceEvent.Metadata.Properties["RepositoryId"], Is.EqualTo("44444444-4444-4444-4444-444444444444"))

    /// A Created event for the same Reference that read the Library catalog.
    let anchoredCreated (anchor: Grace.Types.Library.LibraryAnchor) =
        let metadata =
            {
                Timestamp = timestamp
                CorrelationId = "corr-anchored"
                Principal = "alice@example.test"
                ClientType = Option.None
                Properties = Dictionary<string, string>()
            }

        {
            Event =
                ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    directoryId,
                    Sha256Hash "root-sha256",
                    Blake3Hash "root-blake3",
                    ReferenceType.Save,
                    ReferenceText "pre-change save",
                    [ ReferenceLinkType.BasedOn basedOn ],
                    anchoredWith anchor
                )
            Metadata = metadata
        }

    /// (i) A stored Reference event stream from before anchors loads, and replays to the same Reference, unanchored.
    [<Test>]
    member _.PreChangeReferenceEventStreamLoadsAndReplaysUnanchored() =
        let events = deserialize<List<ReferenceEvent>> preChangeReferenceEvents

        let replayed =
            events
            |> Seq.fold (fun referenceDto referenceEvent -> ReferenceDto.UpdateDto referenceEvent referenceDto) ReferenceDto.Default

        Assert.Multiple(
            System.Action (fun () ->
                Assert.That(events.Count, Is.EqualTo(1))
                assertPreChangeCreated events[0]
                assertPreChangeReference replayed)
        )

    /// (i) A stored ReferenceDto from before anchors loads with every field.
    [<Test>]
    member _.PreChangeReferenceDtoLoads() =
        let referenceDto = deserialize<ReferenceDto> preChangeReferenceDto
        Assert.Multiple(System.Action(fun () -> assertPreChangeReference referenceDto))

    /// (i) A stored Branch event stream whose Saved event embeds a pre-change ReferenceDto loads, and replays to a Branch
    /// whose latest Save and latest Reference are that Reference.
    [<Test>]
    member _.PreChangeBranchEventStreamLoadsAndReplaysItsEmbeddedReference() =
        let events = deserialize<List<Grace.Types.Branch.BranchEvent>> preChangeBranchEvents

        let replayed =
            events
            |> Seq.fold
                (fun branchDto branchEvent ->
                    branchDto
                    |> Grace.Types.Branch.BranchDto.UpdateDto branchEvent)
                Grace.Types.Branch.BranchDto.Default

        Assert.Multiple(
            System.Action (fun () ->
                Assert.That(events.Count, Is.EqualTo(1))

                match events[0].Event with
                | Grace.Types.Branch.BranchEventType.Saved (referenceDto, directoryVersionId, sha256Hash, blake3Hash, referenceText) ->
                    assertPreChangeReference referenceDto
                    Assert.That(directoryVersionId, Is.EqualTo(directoryId))
                    Assert.That(sha256Hash, Is.EqualTo(Sha256Hash "root-sha256"))
                    Assert.That(blake3Hash, Is.EqualTo(Blake3Hash "root-blake3"))
                    Assert.That(referenceText, Is.EqualTo(ReferenceText "pre-change save"))
                | other -> Assert.Fail($"Expected a Saved event, got {other}.")

                assertPreChangeReference replayed.LatestSave
                assertPreChangeReference replayed.LatestReference)
        )

    /// (i) The Service Bus body of a pre-change Reference Created event still parses into the same event.
    [<Test>]
    member _.PreChangeReferenceCreatedMessageLoads() =
        match deserialize<Grace.Types.Events.GraceEvent> preChangeReferenceCreatedMessage with
        | Grace.Types.Events.GraceEvent.ReferenceEvent referenceEvent -> Assert.Multiple(System.Action(fun () -> assertPreChangeCreated referenceEvent))
        | other -> Assert.Fail($"Expected a Reference event, got {other}.")

    /// (iii) The public Reference shape is unchanged: a ReferenceDto, the `/branch/getReference` return value, and the
    /// ReferenceDto a Branch event embeds all have exactly the fields written before anchors, even for a Reference whose
    /// Created event carries an anchor.
    [<Test>]
    member _.ReferenceJsonKeepsItsPreChangeShape() =
        let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 7L; CatalogVersion = Guid.Parse("77777777-7777-4777-8777-777777777777") }
        let referenceDto = ReferenceDto.UpdateDto (anchoredCreated anchor) ReferenceDto.Default

        let recordFields =
            Microsoft.FSharp.Reflection.FSharpType.GetRecordFields(typeof<ReferenceDto>)
            |> Array.map (fun field -> field.Name)
            |> Array.toList

        use dtoJson = System.Text.Json.JsonDocument.Parse(serialize referenceDto)
        use returnValueJson = System.Text.Json.JsonDocument.Parse(serialize (GraceReturnValue.Create referenceDto "corr-get-reference"))

        let saved: Grace.Types.Branch.BranchEvent =
            {
                Event =
                    Grace.Types.Branch.BranchEventType.Saved(
                        referenceDto,
                        directoryId,
                        Sha256Hash "root-sha256",
                        Blake3Hash "root-blake3",
                        ReferenceText "pre-change save"
                    )
                Metadata = anchoredCreated(anchor).Metadata
            }

        use branchEventJson = System.Text.Json.JsonDocument.Parse(serialize saved)
        use preChangeJson = System.Text.Json.JsonDocument.Parse(preChangeReferenceDto)

        Assert.Multiple(
            System.Action (fun () ->
                Assert.That(propertyNames preChangeJson.RootElement, Is.EqualTo(preChangeReferenceDtoFields))
                Assert.That(recordFields, Is.EqualTo(preChangeReferenceDtoFields))
                Assert.That(propertyNames dtoJson.RootElement, Is.EqualTo(preChangeReferenceDtoFields))
                Assert.That(propertyNames (returnValueJson.RootElement.GetProperty("ReturnValue")), Is.EqualTo(preChangeReferenceDtoFields))

                Assert.That(
                    propertyNames (
                        branchEventJson
                            .RootElement
                            .GetProperty("Event")
                            .GetProperty("saved")
                            .GetProperty("referenceDto")
                    ),
                    Is.EqualTo(preChangeReferenceDtoFields)
                ))
        )
