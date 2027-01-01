namespace Grace.Server.Unit.Tests

open Azure.Messaging.ServiceBus
open Grace.Actors.Reference
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Reference
open Grace.Types.Visibility
open Grace.Types.Reminder
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Text.Json
open System.Threading.Tasks

/// Covers reference Actor Hash Validation behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ReferenceActorHashValidationTests() =

    let correlationId = "reference-root-hash-validation-tests"
    let ownerId = Guid.Parse("11111111-bbbb-4444-8888-111111111111")
    let organizationId = Guid.Parse("22222222-bbbb-4444-8888-222222222222")
    let repositoryId = Guid.Parse("33333333-bbbb-4444-8888-333333333333")
    let directoryVersionId = Guid.Parse("44444444-bbbb-4444-8888-444444444444")
    let sha256Hash = Sha256Hash "root-sha256"
    let blake3Hash = Blake3Hash "root-blake3"

    let branchId = Guid.Parse("55555555-bbbb-4444-8888-555555555555")
    let referenceId = Guid.Parse("66666666-bbbb-4444-8888-666666666666")
    let referenceText = ReferenceText "matching replay"

    /// Builds one automatic physical-deletion reminder with stable Reference target facts.
    let automaticPhysicalDeletionReminder reminderId correlationId reminderTime deleteReason =
        { ReminderDto.Default with
            ReminderId = reminderId
            ActorName = "ReferenceActor"
            ActorId = $"referenceactor/{referenceId:N}"
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            ReminderType = ReminderTypes.PhysicalDeletion
            CreatedAt = Instant.FromUtc(2026, 7, 26, 8, 0)
            ReminderTime = reminderTime
            CorrelationId = correlationId
            State =
                ReminderState.ReferencePhysicalDeletion
                    {
                        RepositoryId = repositoryId
                        BranchId = branchId
                        DirectoryVersionId = directoryVersionId
                        Sha256Hash = sha256Hash
                        Blake3Hash = blake3Hash
                        DeleteReason = deleteReason
                        CorrelationId = correlationId
                    }
        }

    /// Builds directory Version With Hashes test data for the server unit reference Actor scenarios in this file.
    let directoryVersionWithHashes sha blake3 =
        DirectoryVersion.CreateWithHashes
            directoryVersionId
            ownerId
            organizationId
            repositoryId
            (RelativePath ".")
            sha
            blake3
            (List<DirectoryVersionId>())
            (List<FileVersion>())
            0L

    /// Builds child Directory Version With Hashes test data for the server unit reference Actor scenarios in this file.
    let childDirectoryVersionWithHashes sha blake3 =
        DirectoryVersion.CreateWithHashes
            directoryVersionId
            ownerId
            organizationId
            repositoryId
            (RelativePath $"child/{Guid.NewGuid():N}")
            sha
            blake3
            (List<DirectoryVersionId>())
            (List<FileVersion>())
            0L

    /// Verifies that missing Root Blake3 Fails Before Reference Creation.
    [<Test>]
    member _.MissingRootBlake3FailsBeforeReferenceCreation() =
        let directoryVersion = directoryVersionWithHashes sha256Hash (Blake3Hash String.Empty)

        let result = validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryVersionId sha256Hash blake3Hash directoryVersion

        match result with
        | Ok _ -> Assert.Fail("Expected missing root Blake3Hash to fail.")
        | Error error ->
            Assert.That(error.Error, Does.Contain("must include Blake3Hash"))
            Assert.That(error.Properties[nameof DirectoryVersionId], Is.EqualTo(string directoryVersionId))

    /// Verifies that empty Command Blake3 Fails Before Reference Creation.
    [<Test>]
    member _.EmptyCommandBlake3FailsBeforeReferenceCreation() =
        let directoryVersion = directoryVersionWithHashes sha256Hash blake3Hash

        let result =
            validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryVersionId sha256Hash (Blake3Hash String.Empty) directoryVersion

        match result with
        | Ok _ -> Assert.Fail("Expected empty command Blake3Hash to fail.")
        | Error error -> Assert.That(error.Error, Does.Contain("command must include"))

    /// Verifies that missing BLAKE3 in both the root and command still fails closed.
    [<Test>]
    member _.MissingRootAndCommandBlake3FailsBeforeReferenceCreation() =
        let directoryVersion = directoryVersionWithHashes sha256Hash (Blake3Hash String.Empty)

        let result =
            validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryVersionId sha256Hash (Blake3Hash String.Empty) directoryVersion

        match result with
        | Ok _ -> Assert.Fail("Expected missing root and command Blake3Hash values to fail.")
        | Error error -> Assert.That(error.Error, Does.Contain("must include Blake3Hash"))

    /// Verifies that non Root Directory Version Fails Before Reference Creation.
    [<Test>]
    member _.NonRootDirectoryVersionFailsBeforeReferenceCreation() =
        let directoryVersion = childDirectoryVersionWithHashes sha256Hash blake3Hash

        let result = validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryVersionId sha256Hash blake3Hash directoryVersion

        match result with
        | Ok _ -> Assert.Fail("Expected non-root DirectoryVersion to fail.")
        | Error error -> Assert.That(error.Error, Does.Contain("repository root path"))

    /// Verifies that mismatched Root Hashes Fail Before Reference Creation.
    [<Test>]
    member _.MismatchedRootHashesFailBeforeReferenceCreation() =
        let directoryVersion = directoryVersionWithHashes sha256Hash blake3Hash

        let shaResult =
            validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryVersionId (Sha256Hash "wrong-sha") blake3Hash directoryVersion

        let blakeResult =
            validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryVersionId sha256Hash (Blake3Hash "wrong-blake3") directoryVersion

        match shaResult, blakeResult with
        | Error shaError, Error blakeError ->
            Assert.That(shaError.Error, Does.Contain("Sha256Hash does not match"))
            Assert.That(blakeError.Error, Does.Contain("Blake3Hash does not match"))
        | _ -> Assert.Fail("Expected both mismatched hash validations to fail.")

    /// Verifies that create Command Replay Matches Durable Created Reference.
    [<Test>]
    member _.CreateCommandReplayMatchesDurableCreatedReference() =
        let links =
            [
                ReferenceLinkType.BasedOn(Guid.Parse("77777777-bbbb-4444-8888-777777777777"))
            ]

        let referenceDto =
            { ReferenceDto.Default with
                ReferenceId = referenceId
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = branchId
                DirectoryId = directoryVersionId
                Sha256Hash = sha256Hash
                Blake3Hash = blake3Hash
                ReferenceType = ReferenceType.Commit
                ReferenceText = referenceText
                Links = links
                UpdatedAt = Some(getCurrentInstant ())
            }

        let matchingCommand =
            ReferenceCommand.Create(
                referenceId,
                ownerId,
                organizationId,
                repositoryId,
                branchId,
                directoryVersionId,
                sha256Hash,
                blake3Hash,
                ReferenceType.Commit,
                referenceText,
                links,
                None
            )

        let mismatchedCommand =
            ReferenceCommand.Create(
                referenceId,
                ownerId,
                organizationId,
                repositoryId,
                branchId,
                directoryVersionId,
                sha256Hash,
                Blake3Hash "different-blake3",
                ReferenceType.Commit,
                referenceText,
                links,
                None
            )

        Assert.That(createCommandMatchesReference referenceDto matchingCommand, Is.True)
        Assert.That(createCommandMatchesReference referenceDto mismatchedCommand, Is.False)
        Assert.That(createCommandMatchesReference ReferenceDto.Default matchingCommand, Is.False)

    /// Verifies that Reference creation persists durable state before strict publication begins.
    [<Test>]
    member _.ReferenceCreatedPersistencePrecedesStrictPublication() =
        task {
            let calls = ResizeArray<string>()

            do!
                persistReferenceCreatedThenPublish
                    (fun () ->
                        calls.Add("persist")
                        Task.CompletedTask)
                    (fun () ->
                        calls.Add("publish")
                        Task.CompletedTask)

            Assert.That(calls.Count, Is.EqualTo(2))
            Assert.That(calls[0], Is.EqualTo("persist"))
            Assert.That(calls[1], Is.EqualTo("publish"))
        }

    /// Verifies that an unknown publication outcome preserves the completed persistence step and propagates failure.
    [<Test>]
    member _.ReferenceCreatedPublicationFailureDoesNotRepeatPersistence() =
        task {
            let mutable persistenceCount = 0
            let mutable publicationCount = 0

            let action () =
                persistReferenceCreatedThenPublish
                    (fun () ->
                        persistenceCount <- persistenceCount + 1
                        Task.CompletedTask)
                    (fun () ->
                        publicationCount <- publicationCount + 1
                        Task.FromException(InvalidOperationException("broker outcome unknown")))

            let! error = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> action () :> Task))

            Assert.That(error.Message, Is.EqualTo("broker outcome unknown"))
            Assert.That(persistenceCount, Is.EqualTo(1))
            Assert.That(publicationCount, Is.EqualTo(1))
        }

    /// Verifies deterministic message identity and metadata preservation for every Reference Created envelope.
    [<Test>]
    member _.ReferenceCreatedEnvelopeUsesDeterministicMessageIdentity() =
        let referenceTypes =
            [
                ReferenceType.Promotion
                ReferenceType.Commit
                ReferenceType.Checkpoint
                ReferenceType.Save
                ReferenceType.Tag
                ReferenceType.External
                ReferenceType.Rebase
            ]

        let properties =
            dict
                [
                    nameof RepositoryId, string repositoryId
                    "InheritedVisibility", string ResourceVisibility.Private
                    "InheritedOwnership", string ResourceOwnership.ContributorOwned
                    "InheritedCreatorUserId", "reference-creator"
                ]

        for referenceType in referenceTypes do
            let metadata =
                { EventMetadata.New correlationId "reference-publisher-test" with
                    ClientType = Some(ClientType.CLI "1.0.0")
                    Properties = Dictionary<string, string>(properties)
                }

            let referenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            referenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            branchId,
                            directoryVersionId,
                            sha256Hash,
                            blake3Hash,
                            referenceType,
                            referenceText,
                            [],
                            System.Text.Json.Serialization.Skippable.Skip
                        )
                    Metadata = metadata
                }

            let message: ServiceBusMessage = createReferenceCreatedServiceBusMessage referenceEvent
            let body = JsonSerializer.Deserialize<GraceEvent>(message.Body.ToArray(), Grace.Shared.Constants.JsonSerializerOptions)

            Assert.That(message.MessageId, Is.EqualTo($"Reference/{referenceId}/Created"))
            Assert.That(message.CorrelationId, Is.EqualTo(correlationId))
            Assert.That(message.Subject, Is.EqualTo("GraceEvent"))
            Assert.That(message.ContentType, Is.EqualTo("application/json"))
            Assert.That(message.ApplicationProperties["graceEventType"], Is.EqualTo("GraceEvent.ReferenceEvent"))

            for KeyValue(key, value) in properties do
                Assert.That(message.ApplicationProperties.ContainsKey(key), Is.True, $"Missing {key} for {referenceType}.")
                Assert.That(message.ApplicationProperties[key], Is.EqualTo(value), $"Incorrect {key} for {referenceType}.")

            match body with
            | GraceEvent.ReferenceEvent bodyEvent ->
                Assert.That(bodyEvent.Event, Is.EqualTo(referenceEvent.Event), $"Expected {referenceType} to round-trip in the GraceEvent body.")
                Assert.That(bodyEvent.Metadata.CorrelationId, Is.EqualTo(message.CorrelationId))
                Assert.That(bodyEvent.Metadata.Timestamp, Is.EqualTo(metadata.Timestamp))
                Assert.That(bodyEvent.Metadata.Principal, Is.EqualTo(metadata.Principal))
                Assert.That(bodyEvent.Metadata.ClientType, Is.EqualTo(metadata.ClientType))
                Assert.That(bodyEvent.Metadata.Properties, Is.EqualTo(properties))
            | _ -> Assert.Fail("Expected a ReferenceEvent GraceEvent body.")

    /// #1114: a Created event that carries a Library anchor reaches GraceEvent subscribers with that anchor intact. The
    /// body comes from the real Reference Created message encoder and is decoded as the GraceEvent subscription does,
    /// with Grace's JSON options. The anchor's values are checked in the message body itself, then after decoding.
    [<Test>]
    member _.AnchoredReferenceCreatedMessageKeepsItsLibraryAnchor() =
        let anchor: Grace.Types.Library.LibraryAnchor =
            { CommittedCursor = 9007199254740993L; CatalogVersion = Guid.Parse("7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c0d") }

        let metadata = EventMetadata.New correlationId "reference-publisher-test"

        let referenceEvent =
            {
                Event =
                    ReferenceEventType.Created(
                        referenceId,
                        ownerId,
                        organizationId,
                        repositoryId,
                        branchId,
                        directoryVersionId,
                        sha256Hash,
                        blake3Hash,
                        ReferenceType.Save,
                        referenceText,
                        [],
                        System.Text.Json.Serialization.Include anchor
                    )
                Metadata = metadata
            }

        let message: ServiceBusMessage = createReferenceCreatedServiceBusMessage referenceEvent
        use json = JsonDocument.Parse(message.Body.ToMemory())

        let encodedAnchor =
            json.RootElement.EnumerateObject()
            |> Seq.map (fun caseProperty -> caseProperty.Value)
            |> Seq.choose (fun referenceEventJson ->
                match referenceEventJson.TryGetProperty "Event" with
                | true, eventJson -> Some eventJson
                | _ -> None)
            |> Seq.collect (fun eventJson -> eventJson.EnumerateObject())
            |> Seq.choose (fun caseProperty ->
                match caseProperty.Value.TryGetProperty "LibraryAnchor" with
                | true, anchorJson -> Some(anchorJson.GetProperty("CommittedCursor").GetInt64(), anchorJson.GetProperty("CatalogVersion").GetGuid())
                | _ -> None)
            |> Seq.toArray

        let decoded = JsonSerializer.Deserialize<GraceEvent>(message.Body.ToArray(), Grace.Shared.Constants.JsonSerializerOptions)

        let decodedAnchor =
            match decoded with
            | GraceEvent.ReferenceEvent bodyEvent ->
                match bodyEvent.Event with
                | ReferenceEventType.Created(_, _, _, _, _, _, _, _, _, _, _, libraryAnchor) -> box libraryAnchor
                | other -> box other
            | other -> box other

        Assert.Multiple(
            Action(fun () ->
                Assert.That(
                    encodedAnchor,
                    Is.EqualTo([| anchor.CommittedCursor, anchor.CatalogVersion |]),
                    "The message body carries the Created event's LibraryAnchor with its exact values."
                )

                Assert.That(
                    decodedAnchor,
                    Is.EqualTo(box (System.Text.Json.Serialization.Include anchor)),
                    "The decoded GraceEvent.ReferenceEvent keeps its LibraryAnchor."
                ))
        )

    /// Exercise the Branch.Get response with the original deletion deadline and a separately chosen current policy.
    [<TestCase("Save", 86399, 7, 7, true, 2)>]
    [<TestCase("Save", 86400, 7, 7, false, 0)>]
    [<TestCase("Save", -1, 7, 7, false, 0)>]
    [<TestCase("Save", 28800, 1, 7, false, 2)>]
    [<TestCase("Save", 28800, 7, 1, true, 2)>]
    [<TestCase("Checkpoint", 3600, 365, 7, true, 2)>]
    [<TestCase("Checkpoint", 3600, 1, 7, false, 2)>]
    [<TestCase("Checkpoint", 86400, 365, 7, false, 0)>]
    [<TestCase("Commit", 34560000, 0, 7, true, 0)>]
    [<TestCase("Promotion", 1, 7, 7, false, 0)>]
    [<TestCase("ordinary", 1, 7, 7, false, 0)>]
    [<TestCase("hidden", 1, 7, 7, false, 0)>]
    [<TestCase("wrong root", 1, 7, 7, false, 2)>]
    [<TestCase("wrong actor", 1, 7, 7, false, 2)>]
    [<TestCase("wrong scope", 1, 7, 7, false, 2)>]
    [<TestCase("wrong hash", 1, 7, 7, false, 2)>]
    [<TestCase("missing", 1, 7, 7, false, 2)>]
    [<TestCase("unconfirmed", 1, 7, 7, false, 2)>]
    [<TestCase("expired", 1, 0, 0, false, 2)>]
    member _.SwitchSaveProtection(scenario: string, age: int, originalDays: int, saveDays: int, expected: bool, readCount: int) =
        task {
            let created = Instant.FromUtc(2026, 7, 26, 8, 0)

            let reference =
                { ReferenceDto.Default with
                    ReferenceId = referenceId
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    DirectoryId = directoryVersionId
                    Sha256Hash = sha256Hash
                    Blake3Hash = blake3Hash
                    CreatedAt = created
                    ReferenceType =
                        match scenario with
                        | "Commit" -> ReferenceType.Commit
                        | "Checkpoint" -> ReferenceType.Checkpoint
                        | "Promotion" -> ReferenceType.Promotion
                        | _ -> ReferenceType.Save
                }

            let branch =
                { Grace.Types.Branch.BranchDto.Default with
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    LatestReference = reference
                    ShouldRecomputeLatestReferences = false
                    SaveEnabled = true
                }

            let repository =
                { Grace.Types.Repository.RepositoryDto.Default with
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    SaveDays = single saveDays
                }

            let reminderId = automaticPhysicalDeletionReminderId repositoryId referenceId
            let reminder = automaticPhysicalDeletionReminder reminderId correlationId (created + Duration.FromDays(originalDays)) "original"
            let parameters = Grace.Shared.Parameters.Branch.GetBranchParameters(IncludeSwitchSaveProtection = (scenario <> "ordinary"))
            let response = { GraceReturnValue.Create branch correlationId with EventTime = created + Duration.FromSeconds(int64 age) }
            let reads = ResizeArray<Guid>()
            let mutable visibilityChecks = 0

            let visible _ =
                visibilityChecks <- visibilityChecks + 1
                Task.FromResult(scenario <> "hidden")

            let readRepository id =
                reads.Add id
                Task.FromResult repository

            let readReminder id =
                reads.Add id

                match scenario with
                | "unconfirmed" -> Task.FromException<ReminderDto>(InvalidOperationException "read failed")
                | "missing" -> Task.FromResult ReminderDto.Default
                | "wrong actor" -> Task.FromResult { reminder with ActorId = $"referenceactor/{Guid.NewGuid():N}" }
                | "wrong scope" -> Task.FromResult { reminder with OwnerId = Guid.NewGuid() }
                | "wrong hash"
                | "wrong root" ->
                    match reminder.State with
                    | ReminderState.ReferencePhysicalDeletion state ->
                        let wrong =
                            if scenario = "wrong hash" then
                                { state with Blake3Hash = Blake3Hash "different" }
                            else
                                { state with DirectoryVersionId = Guid.NewGuid() }

                        Task.FromResult { reminder with State = ReminderState.ReferencePhysicalDeletion wrong }
                    | _ -> failwith "Expected Reference expiry"
                | _ -> Task.FromResult reminder

            do! Grace.Server.Branch.addSwitchSaveProtection parameters response visible readRepository readReminder
            Assert.That(visibilityChecks, Is.EqualTo(if scenario = "ordinary" then 0 else 1))
            Assert.That(reads.Count, Is.EqualTo(readCount))

            if readCount > 0 then
                Assert.That(reads, Is.EquivalentTo([| repositoryId; reminderId |]))

            Assert.That(response.Properties.Count, Is.EqualTo(if expected then 1 else 0))

            if expected then
                Assert.That(string response.Properties["SwitchSaveProtectedReferenceId"], Is.EqualTo(string referenceId))
        }

    /// Verifies automatic expiry identity depends only on Repository and Reference identity with pinned UUID bits.
    [<Test>]
    member _.AutomaticPhysicalDeletionReminderIdentityIsDeterministicAndScoped() =
        let same = automaticPhysicalDeletionReminderId repositoryId referenceId
        let sameAgain = automaticPhysicalDeletionReminderId repositoryId referenceId
        let otherRepository = automaticPhysicalDeletionReminderId (Guid.Parse("77777777-bbbb-4444-8888-777777777777")) referenceId
        let otherReference = automaticPhysicalDeletionReminderId repositoryId (Guid.Parse("88888888-bbbb-4444-8888-888888888888"))
        let formatted = same.ToString("D")

        Assert.That(sameAgain, Is.EqualTo(same))
        Assert.That(otherRepository, Is.Not.EqualTo(same))
        Assert.That(otherReference, Is.Not.EqualTo(same))
        Assert.That(same, Is.EqualTo(Guid.Parse("e8642c90-5cdc-5d8d-bf9d-c387e87ffaea")))
        Assert.That(formatted.Substring(14, 1), Is.EqualTo("5"))
        Assert.That("89ab", Does.Contain(formatted.Substring(19, 1)))

    /// Verifies retry validation ignores first-write metadata while rejecting changed stable Reference target facts.
    [<Test>]
    member _.AutomaticPhysicalDeletionReminderMatchUsesOnlyStableTargetFacts() =
        let reminderId = automaticPhysicalDeletionReminderId repositoryId referenceId

        let requested = automaticPhysicalDeletionReminder reminderId "corr-first" (Instant.FromUtc(2026, 8, 1, 8, 0)) "Save: automatic deletion after 7 days"

        let existing =
            { automaticPhysicalDeletionReminder reminderId "corr-existing" (Instant.FromUtc(2026, 8, 2, 8, 0)) "first durable delete reason" with
                CreatedAt = Instant.FromUtc(2026, 7, 27, 8, 0)
            }

        Assert.That(automaticPhysicalDeletionReminderMatches requested existing, Is.True)

        let existingState =
            match existing.State with
            | ReminderState.ReferencePhysicalDeletion state -> state
            | _ -> failwith "Expected Reference physical-deletion state."

        let conflicts =
            [
                "ReminderId", { existing with ReminderId = Guid.NewGuid() }
                "ActorName", { existing with ActorName = "BranchActor" }
                "ActorId", { existing with ActorId = "referenceactor/00000000000000000000000000000000" }
                "OwnerId", { existing with OwnerId = Guid.NewGuid() }
                "OrganizationId", { existing with OrganizationId = Guid.NewGuid() }
                "RepositoryId", { existing with RepositoryId = Guid.NewGuid() }
                "ReminderType", { existing with ReminderType = ReminderTypes.Maintenance }
                "StateCase", { existing with State = ReminderState.EmptyReminderState }
                "StateRepositoryId", { existing with State = ReminderState.ReferencePhysicalDeletion { existingState with RepositoryId = Guid.NewGuid() } }
                "BranchId", { existing with State = ReminderState.ReferencePhysicalDeletion { existingState with BranchId = Guid.NewGuid() } }
                "DirectoryVersionId",
                { existing with State = ReminderState.ReferencePhysicalDeletion { existingState with DirectoryVersionId = Guid.NewGuid() } }
                "Sha256Hash", { existing with State = ReminderState.ReferencePhysicalDeletion { existingState with Sha256Hash = Sha256Hash "conflicting-sha" } }
                "Blake3Hash",
                { existing with State = ReminderState.ReferencePhysicalDeletion { existingState with Blake3Hash = Blake3Hash "conflicting-blake3" } }
            ]

        for name, conflicting in conflicts do
            Assert.That(automaticPhysicalDeletionReminderMatches requested conflicting, Is.False, $"Expected {name} conflict to fail closed.")

    /// Verifies broker-acceptance staging depends on stable identity capability rather than ReferenceType.
    [<Test>]
    member _.BrokerAcceptanceCapabilityIsReferenceTypeNeutral() =
        let referenceTypes =
            [
                ReferenceType.Promotion
                ReferenceType.Commit
                ReferenceType.Checkpoint
                ReferenceType.Save
                ReferenceType.Tag
                ReferenceType.External
                ReferenceType.Rebase
            ]

        for referenceType in referenceTypes do
            let metadata = EventMetadata.New $"acceptance-{getDiscriminatedUnionCaseName referenceType}" "test"

            metadata.Properties[ReferenceCreatedRequiresBrokerAcceptanceProperty] <- "true"

            Assert.That(referenceCreatedRequiresBrokerAcceptance metadata, Is.True, $"Expected {referenceType} to use the same capability.")

            metadata.Properties[ReferenceCreatedRequiresBrokerAcceptanceProperty] <- "false"

            Assert.That(referenceCreatedRequiresBrokerAcceptance metadata, Is.False, $"Expected {referenceType} to use the same capability.")

    /// Verifies Reference physical deletion performs only lifecycle callbacks for every ReferenceType.
    [<Test>]
    member _.ReferencePhysicalDeletionNeverChangesDirectoryVersionManifestRetention() =
        task {
            let referenceTypes =
                [
                    ReferenceType.Promotion
                    ReferenceType.Commit
                    ReferenceType.Checkpoint
                    ReferenceType.Save
                    ReferenceType.Tag
                    ReferenceType.External
                    ReferenceType.Rebase
                ]

            for referenceType in referenceTypes do
                let calls = ResizeArray<string>()

                do!
                    completeReferencePhysicalDeletion
                        (fun () ->
                            calls.Add($"remove-root:{getDiscriminatedUnionCaseName referenceType}")
                            Task.CompletedTask)
                        (fun () ->
                            calls.Add($"mark:{getDiscriminatedUnionCaseName referenceType}")
                            Task.CompletedTask)
                        (fun () ->
                            calls.Add($"clear:{getDiscriminatedUnionCaseName referenceType}")
                            Task.CompletedTask)

                Assert.That(
                    calls,
                    Is.EqualTo<string array>(
                        [|
                            $"remove-root:{getDiscriminatedUnionCaseName referenceType}"
                            $"mark:{getDiscriminatedUnionCaseName referenceType}"
                            $"clear:{getDiscriminatedUnionCaseName referenceType}"
                        |]
                    )
                )
        }

    /// Verifies an unknown Reference-root removal prevents later physical-deletion effects.
    [<Test>]
    member _.ReferencePhysicalDeletionStopsWhenRootRemovalIsUnknown() =
        task {
            let calls = ResizeArray<string>()

            let deletion =
                completeReferencePhysicalDeletion
                    (fun () ->
                        calls.Add("remove-root")
                        Task.FromException(TimeoutException("exact removal response lost")))
                    (fun () ->
                        calls.Add("mark")
                        Task.CompletedTask)
                    (fun () ->
                        calls.Add("clear")
                        Task.CompletedTask)

            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> deletion :> Task))
            Assert.That(calls, Is.EqualTo<string array>([| "remove-root" |]))
        }

    /// Verifies that reference reveal idempotency uses durable operation id instead of correlation id.
    [<Test>]
    member _.RevealIdempotencyUsesOperationId() =
        let metadata =
            {
                Timestamp = getCurrentInstant ()
                CorrelationId = "reveal-correlation-1"
                Principal = "reviewer@example.test"
                ClientType = None
                Properties = Dictionary<string, string>()
            }

        let revealEvent =
            {
                Event =
                    ReferenceEventType.Revealed(
                        "reveal-operation-1",
                        "reviewer@example.test",
                        "accepted work",
                        ResourceVisibility.Private,
                        ResourceVisibility.Public
                    )
                Metadata = metadata
            }

        let events = [ revealEvent ]

        Assert.That(revealEventMatchesCommand "reveal-operation-1" "accepted work" "reviewer@example.test" ResourceVisibility.Public events, Is.True)

        Assert.That(revealEventMatchesCommand "reveal-operation-1" "different reason" "reviewer@example.test" ResourceVisibility.Public events, Is.False)

        Assert.That(tryFindRevealEventByOperationId "reveal-operation-1" events |> Option.isSome, Is.True)

        Assert.That(tryFindRevealEventByOperationId "other-operation" events |> Option.isNone, Is.True)
