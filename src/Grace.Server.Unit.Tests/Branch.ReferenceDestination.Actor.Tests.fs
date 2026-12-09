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
