namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.Common
open Grace.Types.PromotionSet
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Runtime
open Orleans.Serialization
open System
open System.Text.Json
open System.Threading

/// Exercises the PromotionSet Get response from event replay through Orleans and API serialization.
type PromotionSetSerializationTests() =

    /// A blocked recomputation retains the previous steps and adds a failure reason.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GetPreservesPromotionIdentitiesAndComputationResult(blocked: bool) =
        let factory = ActorTestHarness.grainFactory (fun _ _ -> failwith "Get should not call another grain.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let id = Guid.NewGuid()
                let terminal = Guid.NewGuid()
                let pointer = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }

                let step =
                    {
                        StepId = Guid.NewGuid()
                        Order = 0
                        OriginalPromotion = pointer
                        OriginalBasePromotionReferenceId = Guid.NewGuid()
                        OriginalBaseDirectoryVersionId = Guid.NewGuid()
                        ComputedAgainstBaseDirectoryVersionId = Guid.NewGuid()
                        AppliedDirectoryVersionId = Guid.NewGuid()
                        ConflictSummaryArtifactId = Option.None
                        ConflictStatus = NoConflicts
                    }

                let events = ResizeArray<PromotionSetEvent>()
                let append event = events.Add({ Event = event; Metadata = EventMetadata.New "get" "tester" })
                append (Created(id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()))
                append (InputPromotionsUpdated [ pointer ])
                append (StepsUpdated([ step ], terminal))

                if blocked then
                    append (RecomputeStarted(Guid.NewGuid()))
                    append (PromotionSetEventType.Blocked("Binary conflict", Some(Guid.NewGuid())))

                let document = ActorTestHarness.toCosmosGrainDocument events
                let state = ActorTestHarness.fromCosmosGrainDocument<ResizeArray<PromotionSetEvent>> document

                let storage =
                    ActorTestHarness.dispatchProxy<IPersistentState<ResizeArray<PromotionSetEvent>>> (fun methodInfo _ ->
                        match methodInfo.Name with
                        | "get_RecordExists" -> box true
                        | "get_State" -> box state
                        | name -> failwith $"Unexpected storage call {name}.")

                let actor = Grace.Actors.PromotionSet.PromotionSetActor(storage)
                ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string id)) factory ignore
                do! actor.OnActivateAsync CancellationToken.None
                let! dto = (actor :> IPromotionSetActor).Get "get"
                Assert.That(dto.PromotionSetId, Is.EqualTo(id))
                Assert.That(dto.Steps, Is.EqualTo([ step ]))
                Assert.That(dto.Status, Is.EqualTo(if blocked then PromotionSetStatus.Blocked else Ready))
                Assert.That(dto.StepsComputationStatus, Is.EqualTo(if blocked then ComputeFailed else Computed))

                use services = CounterOrleansSerialization.productionServices ()
                let copier = services.GetRequiredService<DeepCopier>()
                let wire = CounterOrleansSerialization.roundTrip services dto

                for path, result in
                    [
                        "copy", copier.Copy dto
                        "wire", wire
                    ] do
                    Assert.That(result, Is.EqualTo(dto), path)
                    let json = JsonSerializer.Serialize(GraceReturnValue.Create result "get", Constants.JsonSerializerOptions)
                    let response = JsonSerializer.Deserialize<GraceReturnValue<PromotionSetDto>>(json, Constants.JsonSerializerOptions)
                    Assert.That(response.ReturnValue, Is.EqualTo(dto), path)
            })
