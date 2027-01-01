namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Actors.PromotionSet
open Grace.Shared.Services
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.PromotionSet
open Grace.Types.Reference
open Grace.Types.Visibility
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks

/// Interrupts a PromotionSet's input replacement, restarts the actor and retries (Issue #1398). These tests cover what
/// the PromotionSet records. They don't show that Grace keeps the recorded DirectoryVersions, which it doesn't do yet.
type PromotionSetInputReplacementRetryTests() =

    /// Alice's PromotionSet has a computed first submission when main moves and she replaces her input. The replacement is
    /// interrupted at one write. The first submission's recorded roots must survive, and the retry must record the
    /// replacement once, computed against the moved main.
    ///
    /// - "input-rejected": InputPromotionsUpdated never reaches storage.
    /// - "input-reply-lost": InputPromotionsUpdated commits, but its reply is lost.
    /// - "start-rejected": InputPromotionsUpdated commits, and then RecomputeStarted never reaches storage.
    ///
    /// An interruption after RecomputeStarted commits is left out, because its recovery rule is undecided.
    [<TestCase("input-rejected")>]
    [<TestCase("input-reply-lost")>]
    [<TestCase("start-rejected")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InterruptedReplacementKeepsTheFirstSubmissionAndRecordsTheRetryOnce(interruption: string) =
        let id, repositoryId, targetBranchId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let directoryVersions = Dictionary<DirectoryVersionId, DirectoryVersion>()

        /// Stores a root DirectoryVersion holding one-byte text files, given as a path and the digit its hashes repeat.
        let root (files: (string * string) list) =
            let directory =
                DirectoryVersion(RepositoryId = repositoryId, DirectoryVersionId = Guid.NewGuid(), RelativePath = Grace.Shared.Constants.RootDirectoryPath)

            for path, digit in files do
                let hash = String.replicate 64 digit
                directory.Files.Add(FileVersion(RelativePath = path, Sha256Hash = hash, Blake3Hash = hash, Size = 1L))

            directoryVersions.Add(directory.DirectoryVersionId, directory)
            directory.DirectoryVersionId

        let promotion links files =
            { ReferenceDto.Default with
                RepositoryId = repositoryId
                ReferenceId = Guid.NewGuid()
                BranchId = Guid.NewGuid()
                DirectoryId = root files
                ReferenceType = ReferenceType.Promotion
                Links = links
            }

        let shared = "shared.txt", "a"
        let original = promotion [] [ shared ]
        let firstMain = promotion [] [ shared; "main.txt", "1" ]
        let movedMain = promotion [] [ shared; "main.txt", "2" ]

        let basedOnOriginal =
            [
                ReferenceLinkType.BasedOn original.ReferenceId
            ]

        let firstInput = promotion basedOnOriginal [ shared; "first-only.txt", "3" ]
        let revisedInput = promotion basedOnOriginal [ shared; "revised-only.txt", "4" ]
        let mutable main = firstMain

        let pointer (reference: ReferenceDto) : PromotionPointer =
            { BranchId = reference.BranchId; ReferenceId = reference.ReferenceId; DirectoryVersionId = reference.DirectoryId }

        /// The stand-in grains hold the trees and References. Only the PromotionSet under test is a real actor.
        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                let key = unbox<Guid> key
                let grainId = GrainId.Create(kind.Name, string key)
                let turns = SimulatedGrainTurns(string grainId, TimeSpan.FromSeconds 5.0)

                if kind = typeof<IBranchActor> then
                    ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo _ ->
                        if methodInfo.Name = "GetLatestPromotion" then
                            box (Task.FromResult ReferenceDto.Default)
                        else
                            box (Task.FromResult { Grace.Types.Branch.BranchDto.Default with BasedOn = main }))
                    |> ActorTestHarness.turnGated<IFirstBlockedBranchActor> turns grainId
                    |> box
                elif kind = typeof<IRepositoryActor> then
                    ActorTestHarness.dispatchProxy<IRepositoryActor> (fun _ _ -> box (Task.FromResult Grace.Types.Repository.RepositoryDto.Default))
                    |> ActorTestHarness.turnGated<IFirstBlockedRepositoryActor> turns grainId
                    |> box
                elif kind = typeof<IReferenceActor> then
                    ActorTestHarness.dispatchProxy<IReferenceActor> (fun _ _ ->
                        [ original; firstInput; revisedInput ]
                        |> List.find (fun reference -> reference.ReferenceId = key)
                        |> Task.FromResult
                        |> box)
                    |> ActorTestHarness.turnGated<IFirstBlockedReferenceActor> turns grainId
                    |> box
                elif kind = typeof<IDirectoryVersionActor> then
                    ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo arguments ->
                        let dto () = { DirectoryVersionDto.Default with DirectoryVersion = directoryVersions[key] }

                        match methodInfo.Name with
                        | "Get" -> box (Task.FromResult(dto ()))
                        | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Orleans.Concurrency.Immutable [| dto () |]))
                        | "Handle" ->
                            match unbox<DirectoryVersionCommand> arguments[0] with
                            | DirectoryVersionCommand.Create (directoryVersion, _) ->
                                directoryVersions.Add(key, directoryVersion)
                                box (Task.FromResult(Ok(GraceReturnValue.Create "Created." "create"): GraceResult<string>))
                            | command -> failwith $"Unexpected DirectoryVersion command {command}."
                        | name -> failwith $"Unexpected DirectoryVersion call {name}.")
                    |> ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns grainId
                    |> box
                else
                    failwith $"Unexpected grain {kind.Name}.")

        let files directoryVersionId =
            directoryVersions[directoryVersionId].Files
            |> Seq.map (fun file -> string file.RelativePath, string file.Sha256Hash |> Seq.head |> string)
            |> Seq.sort
            |> Seq.toList

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let previousProvider = Grace.Actors.Context.actorStateStorageProvider

                try
                    // With no Cosmos provider, the receiving Branch's BasedOn supplies main.
                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown

                    let document =
                        StoredGrainDocument<ResizeArray<StoredPromotionSetEvent>>(
                            (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
                            (fun json -> ActorTestHarness.fromCosmosGrainDocument (unbox<string> json)),
                            (fun () -> ResizeArray())
                        )

                    document.EnforceEtag <- true

                    let created: StoredPromotionSetEvent =
                        {
                            Event =
                                PromotionSetEventType.Created(
                                    id,
                                    Guid.NewGuid(),
                                    Guid.NewGuid(),
                                    repositoryId,
                                    targetBranchId,
                                    ResourceVisibility.Public,
                                    ResourceOwnership.RepositoryOwned,
                                    Option.None
                                )
                            Metadata = EventMetadata.New "create" "alice"
                            RecomputeIdentity = Skippable.Skip
                            BlockedDetails = Skippable.Skip
                        }

                    document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (ResizeArray [ created ])))
                    let mutable retired = false

                    /// Starts an activation from the stored events, as a restart does.
                    let activate () =
                        task {
                            retired <- false
                            let actor = PromotionSetActor(document.Activate())
                            ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string id)) factory (fun () -> retired <- true)
                            do! actor.OnActivateAsync CancellationToken.None
                            return actor :> IPromotionSetActor
                        }

                    /// The events in storage, read without the actor.
                    let stored () =
                        document.Activate().State
                        |> Seq.map (fun item -> item.Metadata.CorrelationId, item.Event)
                        |> Seq.toList

                    let replace input correlationId (actor: IPromotionSetActor) =
                        actor.Handle (PromotionSetCommand.UpdateInputPromotions [ pointer input ]) (EventMetadata.New correlationId "alice")

                    let assertOk (result: GraceResult<string>) =
                        match result with
                        | Ok _ -> ()
                        | Error error -> Assert.Fail $"{error}"

                    let errorOf (result: GraceResult<string>) =
                        match result with
                        | Ok _ -> failwith "The command unexpectedly succeeded."
                        | Error error -> error.Error

                    // The first submission is computed against the first main.
                    let! actor = activate ()
                    let! firstResult = replace firstInput "first" actor
                    assertOk firstResult
                    let firstHistory = stored ()
                    Assert.That(firstHistory.Length, Is.EqualTo(4))

                    let firstStep =
                        match snd firstHistory[3] with
                        | StepsUpdated ([ step ], _) -> step
                        | other -> failwith $"Expected one computed step, but found {other}."

                    // Main moves, and the replacement is interrupted.
                    main <- movedMain
                    let writesBefore = document.Writes
                    let mutable attempts = 0

                    document.BeforeCommit <-
                        fun _ ->
                            attempts <- attempts + 1

                            if interruption = "input-rejected"
                               || interruption = "start-rejected" && attempts = 2 then
                                raise (TimeoutException "The write never reached storage.")

                    if interruption = "input-reply-lost" then
                        document.AfterCommit <- fun _ -> raise (TimeoutException "The write's reply was lost.")

                    let! interrupted = replace revisedInput "replace" actor
                    Assert.That(errorOf interrupted, Is.EqualTo("Failed while applying PromotionSet event."))
                    Assert.That(retired, Is.True, "The activation must reload before it serves another command.")
                    document.BeforeCommit <- ignore
                    document.AfterCommit <- ignore

                    let inputWasSaved = interruption <> "input-rejected"
                    let replaced = "replace", InputPromotionsUpdated [ pointer revisedInput ]
                    let interruptedHistory = if inputWasSaved then firstHistory @ [ replaced ] else firstHistory
                    Assert.That(document.Writes - writesBefore, Is.EqualTo(if inputWasSaved then 1 else 0))
                    Assert.That((stored () = interruptedHistory), Is.True, "Storage holds the first submission and only the committed replacement.")

                    // A command already queued on this activation would save its in-memory list, so the failed event can't stay there.
                    let! live = actor.GetEvents "live"
                    let confirmed = if interruption = "start-rejected" then interruptedHistory else firstHistory

                    let inMemory =
                        live
                        |> Seq.map (fun item -> item.Metadata.CorrelationId, item.Event)
                        |> Seq.toList

                    Assert.That((inMemory = confirmed), Is.True, "The live activation keeps only events whose writes were confirmed.")

                    // After a restart, the caller retries with the same correlation ID.
                    let! restarted = activate ()
                    let! retry = replace revisedInput "replace" restarted

                    let computeCorrelation =
                        if inputWasSaved then
                            Assert.That(errorOf retry, Is.EqualTo("Duplicate correlation ID for PromotionSet command."))
                            Assert.That((stored () = interruptedHistory), Is.True, "A repeat of a saved replacement writes nothing.")
                            "recompute"
                        else
                            assertOk retry
                            "replace"

                    // A saved replacement still needs its computation, which an explicit recompute supplies.
                    if inputWasSaved then
                        let! recomputed =
                            restarted.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New computeCorrelation "alice")

                        assertOk recomputed

                    // Read the result on another activation, so it comes from storage.
                    let! reader = activate ()
                    let! dto = reader.Get "read"
                    let! history = reader.GetEvents "read"

                    let actual =
                        history
                        |> Seq.map (fun item -> item.Metadata.CorrelationId, item.Event)
                        |> Seq.toList

                    let revisedStep = List.exactlyOne dto.Steps

                    let expected =
                        firstHistory
                        @ [
                            replaced
                            computeCorrelation, RecomputeStarted Guid.Empty
                            computeCorrelation, StepsUpdated([ revisedStep ], Guid.Empty)
                        ]

                    Assert.That((actual = expected), Is.True, $"Expected {expected}, but found {actual}.")
                    Assert.That(document.Writes - writesBefore, Is.EqualTo(3), "The interruption and retry save three events in total.")
                    Assert.That(document.RejectedWrites, Is.Zero)

                    // Both submissions keep their own input, original base, computation base and result.
                    for step, input, computedAgainst, result in
                        [
                            firstStep,
                            firstInput,
                            firstMain,
                            [
                                "first-only.txt", "3"
                                "main.txt", "1"
                                shared
                            ]
                            revisedStep,
                            revisedInput,
                            movedMain,
                            [
                                "main.txt", "2"
                                "revised-only.txt", "4"
                                shared
                            ]
                        ] do
                        Assert.That(step.OriginalPromotion, Is.EqualTo(pointer input))
                        Assert.That(step.OriginalBasePromotionReferenceId, Is.EqualTo(original.ReferenceId))
                        Assert.That(step.OriginalBaseDirectoryVersionId, Is.EqualTo(original.DirectoryId))
                        Assert.That(step.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo(computedAgainst.DirectoryId))
                        Assert.That(files step.AppliedDirectoryVersionId, Is.EqualTo(result))

                    Assert.That(dto.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.Computed))
                finally
                    Grace.Actors.Context.setActorStateStorageProvider previousProvider
            })
