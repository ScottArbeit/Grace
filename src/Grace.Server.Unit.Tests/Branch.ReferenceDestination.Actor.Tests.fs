namespace Grace.Server.Tests

open Grace.Actors.Extensions.MemoryCache
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Visibility
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// A Reference grain reference that Orleans can identify, for the recording double in this file.
type IRecordingReferenceActor =
    inherit Grace.Actors.Interfaces.IReferenceActor
    inherit IGrainBase

/// Covers which Branch the real Branch grain names when it creates a Reference.
[<NonParallelizable>]
type BranchReferenceDestinationActorTests() =

    let ownerId = Guid.Parse("12600000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("12600000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("12600000-0000-4000-8000-000000000003")
    let branchA = Guid.Parse("12600000-0000-4000-8000-00000000000a")
    let parentBranchId = Guid.Parse("12600000-0000-4000-8000-00000000000b")
    let referenceId = Guid.Parse("12600000-0000-4000-8000-000000000005")
    let directoryVersionId = Guid.Parse("12600000-0000-4000-8000-000000000006")
    let sha256Hash = "1260000000000000000000000000000000000000000000000000000000001260"
    let blake3Hash = "1260000000000000000000000000000000000000000000000000000000001261"

    /// Branch A's stored stream: created with the given visibility and Save enabled.
    let createdBranchAWith visibility =
        let metadata = EventMetadata.New "branch-a-created" Grace.Shared.Constants.GraceSystemUser
        metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize ReferenceDto.Default

        let created =
            BranchEventType.Created(
                branchA,
                BranchName "branch-a",
                parentBranchId,
                ReferenceId.Empty,
                ownerId,
                organizationId,
                repositoryId,
                [ ReferenceType.Save ],
                visibility,
                ResourceOwnership.RepositoryOwned,
                UserId String.Empty
            )

        List<BranchEvent>(
            [
                ({ Event = created; Metadata = metadata }: BranchEvent)
            ]
        )

    /// Branch A's stored stream when it is Public.
    let createdBranchA () = createdBranchAWith ResourceVisibility.Public

    /// A Save on Branch A goes through the real Branch grain, and the Reference Create it sends names Branch A.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SaveOnBranchCreatesItsReferenceOnThatBranch() =
        task {
            let recordedCreates = List<Guid * ReferenceCommand>()

            /// The Reference grain double for one grain key; Handle records that key with the command it received.
            let reference (referenceKey: Guid) =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult false)
                    | "Handle" ->
                        let command = arguments[0] :?> ReferenceCommand
                        recordedCreates.Add((referenceKey, command))

                        let referenceDto =
                            match command with
                            | ReferenceCommand.Create (referenceId,
                                                       ownerId,
                                                       organizationId,
                                                       repositoryId,
                                                       branchId,
                                                       directoryId,
                                                       sha256,
                                                       blake3,
                                                       referenceType,
                                                       text,
                                                       _,
                                                       _) ->
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    OwnerId = ownerId
                                    OrganizationId = organizationId
                                    RepositoryId = repositoryId
                                    BranchId = branchId
                                    DirectoryId = directoryId
                                    Sha256Hash = sha256
                                    Blake3Hash = blake3
                                    ReferenceType = referenceType
                                    ReferenceText = text
                                }
                            | _ -> ReferenceDto.Default

                        box (Task.FromResult(Ok(GraceReturnValue.Create referenceDto "branch-a-save"): GraceResult<ReferenceDto>))
                    | name -> failwith $"Unexpected Reference call {name}.")

            let referenceTurns = SimulatedGrainTurns("reference", TimeSpan.FromSeconds 30.0)

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        let referenceKey = unbox<Guid> key
                        let grainId = GrainId.Create(GrainType.Create("referenceactor"), GrainIdKeyExtensions.CreateGuidKey(referenceKey))
                        box (ActorTestHarness.turnGated<IRecordingReferenceActor> referenceTurns grainId (reference referenceKey))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let document =
                StoredGrainDocument<List<BranchEvent>>(
                    (fun events -> box (List<BranchEvent>(events))),
                    (fun stored -> List<BranchEvent>(unbox<List<BranchEvent>> stored)),
                    (fun () -> List<BranchEvent>())
                )

            document.Document <- Some(box (createdBranchA ()))

            let mutable result = Unchecked.defaultof<GraceResult<string>>

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let grain = Grace.Actors.Branch.BranchActor(document.Activate())

                        ActorTestHarness.attachGrain
                            grain
                            (GrainId.Create(GrainType.Create("branchactor"), GrainIdKeyExtensions.CreateGuidKey(branchA)))
                            factory
                            ignore

                        do! grain.OnActivateAsync CancellationToken.None

                        let save = BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "branch a save", None)

                        let! handled =
                            (grain :> Grace.Actors.Interfaces.IBranchActor)
                                .Handle
                                save
                                (EventMetadata.New "branch-a-save" "user:branch-a-writer")

                        result <- handled
                    }
                    :> Task)

            match result with
            | Ok _ -> ()
            | Error error -> Assert.Fail($"Expected the Save on Branch A to succeed, got {error}.")

            Assert.That(recordedCreates.Count, Is.EqualTo(1), "The Save must send exactly one Reference command.")
            let handledReferenceKey, recordedCreate = recordedCreates[0]
            Assert.That(handledReferenceKey, Is.EqualTo(referenceId), "The Reference command must go to the Reference grain for the saved ReferenceId.")

            match recordedCreate with
            | ReferenceCommand.Create (createdReferenceId,
                                       createdOwnerId,
                                       createdOrganizationId,
                                       createdRepositoryId,
                                       createdBranchId,
                                       _,
                                       _,
                                       _,
                                       referenceType,
                                       _,
                                       _,
                                       _) ->
                Assert.That(createdBranchId, Is.EqualTo(branchA), "The Save's Reference must be created on Branch A.")
                Assert.That(createdReferenceId, Is.EqualTo(referenceId))
                Assert.That(createdOwnerId, Is.EqualTo(ownerId))
                Assert.That(createdOrganizationId, Is.EqualTo(organizationId))
                Assert.That(createdRepositoryId, Is.EqualTo(repositoryId))
                Assert.That(referenceType, Is.EqualTo(ReferenceType.Save))
            | other -> Assert.Fail($"Expected ReferenceCommand.Create, got {other}.")
        }

    /// #1198: each of the eight Reference-creating commands goes through the real Branch grain one at a time. Each sends
    /// its Reference Create, naming this Branch, to the Reference grain for its ReferenceId, and none of them stores a
    /// Branch event. A Branch-only command handled afterwards is stored, and the activation's in-memory projection still
    /// follows the References.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferenceCreatingCommandsStoreNoBranchEventAndBranchOnlyCommandsDo() =
        task {
            let referenceIdFor (n: int) = Guid.Parse($"11980000-0000-4000-8000-0000000000{n:D2}")
            let basedOn = Guid.Parse("11980000-0000-4000-8000-0000000000b0")

            let basedOnReference =
                { ReferenceDto.Default with
                    ReferenceId = basedOn
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = parentBranchId
                    DirectoryId = directoryVersionId
                    Sha256Hash = sha256Hash
                    Blake3Hash = blake3Hash
                    ReferenceType = ReferenceType.Promotion
                    ReferenceText = ReferenceText "based on"
                }

            let references = Dictionary<Guid, ReferenceDto>()
            references[basedOn] <- basedOnReference
            let recordedCreates = List<Guid * ReferenceCommand>()

            /// The Reference grain double for one grain key: Create stores what it was sent and records the key.
            let reference (referenceKey: Guid) =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult(references.ContainsKey referenceKey))
                    | "Get" ->
                        match references.TryGetValue referenceKey with
                        | true, referenceDto -> box (Task.FromResult referenceDto)
                        | _ -> box (Task.FromResult ReferenceDto.Default)
                    | "Handle" ->
                        let command = arguments[0] :?> ReferenceCommand
                        recordedCreates.Add((referenceKey, command))

                        match command with
                        | ReferenceCommand.Create (createdId,
                                                   createdOwnerId,
                                                   createdOrganizationId,
                                                   createdRepositoryId,
                                                   createdBranchId,
                                                   directoryId,
                                                   sha256,
                                                   blake3,
                                                   referenceType,
                                                   text,
                                                   links,
                                                   _) ->
                            references[createdId] <- { ReferenceDto.Default with
                                                         ReferenceId = createdId
                                                         OwnerId = createdOwnerId
                                                         OrganizationId = createdOrganizationId
                                                         RepositoryId = createdRepositoryId
                                                         BranchId = createdBranchId
                                                         DirectoryId = directoryId
                                                         Sha256Hash = sha256
                                                         Blake3Hash = blake3
                                                         ReferenceType = referenceType
                                                         ReferenceText = text
                                                         Links = links
                                                     }

                            box (Task.FromResult(Ok(GraceReturnValue.Create references[createdId] "branch-a-reference"): GraceResult<ReferenceDto>))
                        | other -> failwith $"Unexpected Reference command {other}."
                    | name -> failwith $"Unexpected Reference call {name}.")

            let referenceTurns = SimulatedGrainTurns("reference", TimeSpan.FromSeconds 30.0)

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        let referenceKey = unbox<Guid> key
                        let grainId = GrainId.Create(GrainType.Create("referenceactor"), GrainIdKeyExtensions.CreateGuidKey(referenceKey))
                        box (ActorTestHarness.turnGated<IRecordingReferenceActor> referenceTurns grainId (reference referenceKey))
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchNameActor> then
                        box (Grace.Actors.BranchName.BranchNameActor())
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor>
                         && unbox<Guid> key = repositoryId then
                        box (ActorTestHarness.readOnlyRepository repositoryId (fun () -> "main"))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // The Branch's stored document is serialized as grain storage writes it, so what is stored is what a reload reads.
            let document =
                StoredGrainDocument<List<BranchEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> stored)),
                    (fun () -> List<BranchEvent>())
                )

            document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (createdBranchA ())))

            let text = ReferenceText "branch a reference"

            let referenceCommands =
                [
                    BranchCommand.Assign(referenceIdFor 1, directoryVersionId, sha256Hash, blake3Hash, text), ReferenceType.Promotion
                    BranchCommand.Promote(referenceIdFor 2, directoryVersionId, sha256Hash, blake3Hash, text, None, ReferenceId.Empty), ReferenceType.Promotion
                    BranchCommand.Commit(referenceIdFor 3, directoryVersionId, sha256Hash, blake3Hash, text, None), ReferenceType.Commit
                    BranchCommand.Checkpoint(referenceIdFor 4, directoryVersionId, sha256Hash, blake3Hash, text, None), ReferenceType.Checkpoint
                    BranchCommand.Save(referenceIdFor 5, directoryVersionId, sha256Hash, blake3Hash, text, None), ReferenceType.Save
                    BranchCommand.Tag(referenceIdFor 6, directoryVersionId, sha256Hash, blake3Hash, text, None), ReferenceType.Tag
                    BranchCommand.CreateExternal(referenceIdFor 7, directoryVersionId, sha256Hash, blake3Hash, text, None), ReferenceType.External
                    BranchCommand.Rebase(referenceIdFor 8, basedOn), ReferenceType.Rebase
                ]

            let results = List<string * GraceResult<string>>()
            let mutable writesAfterReferenceCommands = -1
            let mutable latestPromotion = ReferenceDto.Default
            let mutable latestCommit = ReferenceDto.Default
            let mutable branchControl = Unchecked.defaultof<GraceResult<string>>
            let mutable eventsAfterControl = Array.empty<BranchEvent>

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let grain = Grace.Actors.Branch.BranchActor(document.Activate())

                        ActorTestHarness.attachGrain
                            grain
                            (GrainId.Create(GrainType.Create("branchactor"), GrainIdKeyExtensions.CreateGuidKey(branchA)))
                            factory
                            ignore

                        do! grain.OnActivateAsync CancellationToken.None
                        let branch = grain :> Grace.Actors.Interfaces.IBranchActor

                        for command, _ in referenceCommands do
                            let name = Grace.Shared.Utilities.getDiscriminatedUnionCaseName command
                            let! handled = branch.Handle command (EventMetadata.New $"branch-a-{name}" "user:branch-a-writer")
                            results.Add((name, handled))

                        writesAfterReferenceCommands <- document.Writes
                        let! promotion = branch.GetLatestPromotion "branch-a-read"
                        let! commit = branch.GetLatestCommit "branch-a-read"
                        latestPromotion <- promotion
                        latestCommit <- commit

                        // No other Branch holds the name used by the Branch-only command.
                        let previous = Grace.Actors.Context.cosmosContainer

                        try
                            Grace.Actors.Context.setCosmosContainer (Grace.Server.Unit.Tests.RecordingCosmosContainer(fun _ -> [ Ok [||] ]))

                            let! handled =
                                branch.Handle
                                    (BranchCommand.SetName(BranchName "branch-a-renamed"))
                                    (EventMetadata.New "branch-a-rename" "user:branch-a-writer")

                            branchControl <- handled
                        finally
                            Grace.Shared.Utilities.memoryCache.RemoveBranchNameEntry(repositoryId, "branch-a-renamed")
                            Grace.Actors.Context.setCosmosContainer previous

                        let! events = branch.GetEvents "branch-a-read"
                        eventsAfterControl <- events |> Seq.toArray
                    }
                    :> Task)

            let storedCases () =
                ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> document.Document.Value)
                |> Seq.map (fun branchEvent -> Grace.Shared.Utilities.getDiscriminatedUnionCaseName branchEvent.Event)
                |> Seq.toArray

            Assert.Multiple(
                Action (fun () ->
                    for name, result in results do
                        Assert.That(result |> Result.isOk, Is.True, $"{name}: {result}")

                    Assert.That(
                        writesAfterReferenceCommands,
                        Is.EqualTo(0),
                        "None of the eight Reference-creating commands writes the Branch's stored history."
                    )

                    Assert.That(
                        recordedCreates
                        |> Seq.map (fun (key, command) ->
                            match command with
                            | ReferenceCommand.Create (createdId, _, _, createdRepositoryId, createdBranchId, _, _, _, referenceType, _, _, _) ->
                                key, createdId, createdRepositoryId, createdBranchId, referenceType
                            | _ -> key, Guid.Empty, Guid.Empty, Guid.Empty, ReferenceType.Tag)
                        |> Seq.toArray,
                        Is.EqualTo(
                            referenceCommands
                            |> List.mapi (fun index (_, referenceType) ->
                                let expectedId = referenceIdFor (index + 1)
                                expectedId, expectedId, repositoryId, branchA, referenceType)
                            |> List.toArray
                        ),
                        "Each command sends one Reference Create, in order, to the grain for its ReferenceId, naming Branch A."
                    )

                    Assert.That(latestPromotion.ReferenceId, Is.EqualTo(referenceIdFor 2), "The Promote's Reference is the activation's latest Promotion.")
                    Assert.That(latestCommit.ReferenceId, Is.EqualTo(referenceIdFor 3), "The Commit's Reference is the activation's latest Commit.")

                    Assert.That(branchControl |> Result.isOk, Is.True, $"SetName: {branchControl}")
                    Assert.That(document.Writes, Is.EqualTo(1), "The Branch-only SetName is the one stored write.")
                    Assert.That(storedCases (), Is.EqualTo([| "Created"; "NameSet" |]))

                    Assert.That(
                        eventsAfterControl
                        |> Array.map (fun branchEvent -> Grace.Shared.Utilities.getDiscriminatedUnionCaseName branchEvent.Event),
                        Is.EqualTo([| "Created"; "NameSet" |])
                    ))
            )
        }

    /// Issue #1521: Branch Reveal will compare each Reference's stored Created timestamp with the stored Branch event's
    /// timestamp, and exclude References a PromotionSet created. PublishDefault is the only command that makes a Branch
    /// Public today. The real Branch and Reference grains store both sides here, and every fact is read back from the
    /// stored documents, so a rounded timestamp, or a CreatedAt that a later event moved, fails.
    /// PrivateBranchAndPromotionSetPersistReferenceOriginsBeforePublicationFails covers the origin a real Apply stores.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.StoredReferencesKeepTheirCreatedTimestampAndOriginWhenTheBranchBecomesPublic() =
        task {
            let publishedAt = NodaTime.Instant.FromUtc(2026, 12, 24, 9, 0, 5)
            let before = publishedAt.PlusNanoseconds(-1L)
            let after = publishedAt.PlusNanoseconds(1L)
            let revealedAt = publishedAt.Plus(NodaTime.Duration.FromMinutes 1L)
            let promotionSetId = Guid.Parse("15210000-0000-4000-8000-0000000000a0")
            let referenceIdFor (n: int) = Guid.Parse($"15210000-0000-4000-8000-0000000000{n:D2}")
            let saveBefore, saveEqual, saveAfter = referenceIdFor 1, referenceIdFor 2, referenceIdFor 3
            let assignBefore, promotionSetBefore, saveOnPublicBranch = referenceIdFor 4, referenceIdFor 5, referenceIdFor 6

            let metadataAt timestamp correlationId = { EventMetadata.New correlationId "user:branch-a-writer" with Timestamp = timestamp }

            /// A grain document stored and loaded through the serializer Cosmos grain storage uses.
            let storedEvents () =
                StoredGrainDocument<List<'Event>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<'Event>> (unbox<string> stored)),
                    (fun () -> List<'Event>())
                )

            let branchDocument: StoredGrainDocument<List<BranchEvent>> = storedEvents ()
            branchDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (createdBranchAWith ResourceVisibility.Private)))
            let referenceDocuments = Dictionary<Guid, StoredGrainDocument<List<ReferenceEvent>>>()
            let referenceGrains = Dictionary<Guid, IRecordingReferenceActor>()

            let directoryVersion =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        let root =
                            DirectoryVersion.CreateWithHashes
                                directoryVersionId
                                ownerId
                                organizationId
                                repositoryId
                                Grace.Shared.Constants.RootDirectoryPath
                                sha256Hash
                                blake3Hash
                                (List<DirectoryVersionId>())
                                (List<FileVersion>())
                                0L

                        box (Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root })
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let exactRelationships =
                ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore> (fun methodInfo _ ->
                    failwith $"Unexpected exact relationship call {methodInfo.Name}.")

            let turns = SimulatedGrainTurns("branch-a-publication", TimeSpan.FromSeconds 30.0)
            let directoryTurns = SimulatedGrainTurns("directoryversion", TimeSpan.FromSeconds 30.0)
            let grainId (grainType: string) (key: Guid) = GrainId.Create(GrainType.Create grainType, GrainIdKeyExtensions.CreateGuidKey key)

            let unusedFactory = ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Unexpected grain {grainInterface.Name}.")

            /// Activates the real Reference grain for a key once, over its own stored document. It finds other grains through
            /// the process-wide factory that withActorContext sets, not through the one attached here.
            let reference (key: Guid) : IRecordingReferenceActor =
                match referenceGrains.TryGetValue key with
                | true, existing -> existing
                | _ ->
                    let document = storedEvents ()
                    let grain = Grace.Actors.Reference.ReferenceActor(document.Activate(), exactRelationships)
                    ActorTestHarness.attachGrain grain (grainId "referenceactor" key) unusedFactory ignore

                    (grain.OnActivateAsync CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()

                    referenceDocuments[key] <- document
                    referenceGrains[key] <- ActorTestHarness.turnGated<IRecordingReferenceActor> turns (grainId "referenceactor" key) grain
                    referenceGrains[key]

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        box (reference (unbox<Guid> key))
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        box (
                            ActorTestHarness.turnGated<IGatedDirectoryVersionActor>
                                directoryTurns
                                (grainId "directoryversion" directoryVersionId)
                                directoryVersion
                        )
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let mutable published = Unchecked.defaultof<GraceResult<string>>
            let mutable revealed = Unchecked.defaultof<GraceResult<ReferenceDto>>

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let grain = Grace.Actors.Branch.BranchActor(branchDocument.Activate())
                        ActorTestHarness.attachGrain grain (grainId "branchactor" branchA) factory ignore
                        do! grain.OnActivateAsync CancellationToken.None
                        let branch = grain :> Grace.Actors.Interfaces.IBranchActor

                        /// The Reference is stored before its Created event is sent to Service Bus, which has no settings here.
                        let expectOnlyPublicationToFail name (result: Result<'T, GraceError>) =
                            match result with
                            | Ok _ -> Assert.Fail($"{name} was expected to fail at Service Bus publication.")
                            | Error error ->
                                Assert.That(
                                    error.Exception.Message,
                                    Does.Contain("Reference Created publication requires Azure Service Bus"),
                                    $"{name}: {error}"
                                )

                        let save referenceId timestamp =
                            task {
                                let command = BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "save", None)
                                let! result = branch.Handle command (metadataAt timestamp $"save-{referenceId}")
                                expectOnlyPublicationToFail $"Save {referenceId}" result
                            }

                        // The Branch grain handles every one of these while the Branch is still Private.
                        do! save saveBefore before
                        do! save saveEqual publishedAt
                        do! save saveAfter after

                        let assign = BranchCommand.Assign(assignBefore, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "assign")
                        let! assigned = branch.Handle assign (metadataAt before "assign")
                        expectOnlyPublicationToFail "Assign" assigned

                        // A PromotionSet sends Create straight to the Reference grain, with these links and its own visibility.
                        let promotionSetMetadata = metadataAt before "promotion-set-apply"
                        promotionSetMetadata.Properties[ "InheritedVisibility" ] <- $"{ResourceVisibility.Private}"

                        let! created =
                            (reference promotionSetBefore).Handle
                                (ReferenceCommand.Create(
                                    promotionSetBefore,
                                    ownerId,
                                    organizationId,
                                    repositoryId,
                                    branchA,
                                    directoryVersionId,
                                    sha256Hash,
                                    blake3Hash,
                                    ReferenceType.Promotion,
                                    ReferenceText "promotion set step",
                                    [
                                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                                        ReferenceLinkType.PromotionSetTerminal promotionSetId
                                    ],
                                    None
                                ))
                                promotionSetMetadata

                        Assert.That(created |> Result.isOk, Is.True, $"{created}")

                        let publish = BranchCommand.PublishDefault(ownerId, organizationId, repositoryId, branchA, BranchName "branch-a")
                        let! publishResult = branch.Handle publish (metadataAt publishedAt "publish")
                        published <- publishResult

                        do! save saveOnPublicBranch after

                        let! revealResult = (reference saveBefore).Handle (ReferenceCommand.Reveal("reveal", "test")) (metadataAt revealedAt "reveal")
                        revealed <- revealResult
                    }
                    :> Task)

            let load (document: StoredGrainDocument<List<'Event>>) =
                ActorTestHarness.fromCosmosGrainDocument<List<'Event>> (unbox<string> document.Document.Value)

            let storedPublication =
                load branchDocument
                |> Seq.filter (fun branchEvent -> branchEvent.Event = BranchEventType.VisibilitySet ResourceVisibility.Public)
                |> Seq.exactlyOne

            /// Reads one Reference from storage: its original Created event, then its projection from every event.
            let stored referenceId =
                let events = load referenceDocuments[referenceId]

                let created =
                    events
                    |> Seq.filter (fun referenceEvent ->
                        match referenceEvent.Event with
                        | ReferenceEventType.Created (createdId, _, _, _, _, _, _, _, _, _, _, _) -> createdId = referenceId
                        | _ -> false)
                    |> Seq.exactlyOne

                created,
                events
                |> Seq.fold (fun dto referenceEvent -> ReferenceDto.UpdateDto referenceEvent dto) ReferenceDto.Default

            let assertStored
                referenceId
                (suppliedCreatedAt: NodaTime.Instant)
                (expectedVisibility: ResourceVisibility)
                (expectedPromotionSet: PromotionSetId option)
                =
                let created, projected = stored referenceId
                Assert.That(created.Metadata.Timestamp, Is.EqualTo suppliedCreatedAt, $"Created event timestamp of {referenceId}")
                Assert.That(projected.CreatedAt, Is.EqualTo suppliedCreatedAt, $"CreatedAt of {referenceId}")
                Assert.That(projected.Visibility, Is.EqualTo expectedVisibility, $"Visibility of {referenceId}")
                Assert.That(Grace.Actors.Branch.tryGetPromotionSetId projected, Is.EqualTo expectedPromotionSet, $"PromotionSet of {referenceId}")

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(published |> Result.isOk, Is.True, $"{published}")
                    Assert.That(revealed |> Result.isOk, Is.True, $"{revealed}")
                    Assert.That(storedPublication.Metadata.Timestamp, Is.EqualTo publishedAt)

                    assertStored saveEqual publishedAt ResourceVisibility.Private None
                    assertStored saveAfter after ResourceVisibility.Private None
                    assertStored assignBefore before ResourceVisibility.Private None
                    assertStored promotionSetBefore before ResourceVisibility.Private (Some promotionSetId)
                    assertStored saveOnPublicBranch after ResourceVisibility.Public None

                    // A later Reveal changes visibility and UpdatedAt, never the Created time.
                    assertStored saveBefore before ResourceVisibility.Public None
                    Assert.That((snd (stored saveBefore)).UpdatedAt, Is.EqualTo(Some revealedAt)))
            )
        }

    /// #1198: the Branch grain's one persist-and-publish decision refuses all eight Reference-derived events and admits
    /// Branch-only events. The grain test above observes the storage half; this covers publication, which the grain test
    /// process can't observe.
    [<Test>]
    member _.OnlyBranchOnlyEventsArePersistedAndPublished() =
        let text = ReferenceText "branch a reference"
        let referenceDto = { ReferenceDto.Default with ReferenceId = referenceId; BranchId = branchA }

        let referenceDerived =
            [
                BranchEventType.Assigned(referenceDto, directoryVersionId, sha256Hash, blake3Hash, text)
                BranchEventType.Promoted(referenceDto, directoryVersionId, sha256Hash, blake3Hash, text)
                BranchEventType.Committed(referenceDto, directoryVersionId, sha256Hash, blake3Hash, text)
                BranchEventType.Checkpointed(referenceDto, directoryVersionId, sha256Hash, blake3Hash, text)
                BranchEventType.Saved(referenceDto, directoryVersionId, sha256Hash, blake3Hash, text)
                BranchEventType.Tagged(referenceDto, directoryVersionId, sha256Hash, blake3Hash, text)
                BranchEventType.ExternalCreated(referenceDto, directoryVersionId, sha256Hash, blake3Hash, text)
                BranchEventType.Rebased referenceId
            ]

        let branchOnly =
            [
                BranchEventType.NameSet(BranchName "branch-a-renamed")
                BranchEventType.EnabledSave true
                BranchEventType.EnabledPromotion false
                BranchEventType.ParentBranchUpdated parentBranchId
            ]

        Assert.Multiple(
            Action (fun () ->
                for branchEventType in referenceDerived do
                    Assert.That(Grace.Actors.Branch.shouldPersistAndPublishBranchEvent branchEventType, Is.False, $"{branchEventType}")

                for branchEventType in branchOnly do
                    Assert.That(Grace.Actors.Branch.shouldPersistAndPublishBranchEvent branchEventType, Is.True, $"{branchEventType}"))
        )
