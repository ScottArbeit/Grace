namespace Grace.Server.Tests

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

    /// Branch A's durable stream: created with Save enabled.
    let createdBranchA () =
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
                ResourceVisibility.Public,
                ResourceOwnership.RepositoryOwned,
                UserId String.Empty
            )

        List<BranchEvent>(
            [
                ({ Event = created; Metadata = metadata }: BranchEvent)
            ]
        )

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

                        let! handled =
                            branch.Handle (BranchCommand.SetName(BranchName "branch-a-renamed")) (EventMetadata.New "branch-a-rename" "user:branch-a-writer")

                        branchControl <- handled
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
