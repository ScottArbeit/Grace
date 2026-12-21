namespace Grace.Server.Tests

open Grace.Shared
open Grace.Types.Common
open Grace.Types.PromotionSet
open Grace.Types.Visibility
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Serialization
open Orleans.Serialization.Invocation
open Orleans.Serialization.NodaTime
open System

/// Checks both directions of the PromotionSet actor call without starting a silo.
type PromotionSetVisibilitySerializationTests() =
    let assembly = Reflection.Assembly.Load("Grace.Orleans.CodeGen")

    /// Find the generated request by actor method without depending on Orleans' generated method hash.
    let createRequest () =
        assembly.GetTypes()
        |> Array.filter (fun t -> t.Name.StartsWith("Invokable_IPromotionSetActor_", StringComparison.Ordinal))
        |> Array.map (fun t -> Activator.CreateInstance(t) :?> IInvokable)
        |> Array.find (fun request -> request.GetMethodName() = "CreatePromotionSet")

    /// A default case can survive even when Orleans loses the union tag. Exercise each case independently.
    [<Test>]
    member _.CreatePromotionSetAndDtoPreserveVisibilityAndOwnership() =
        let services = ServiceCollection()

        services.AddSerializer (fun builder ->
            builder.AddAssembly(assembly) |> ignore
            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun t ->
                        not (String.IsNullOrEmpty t.Namespace)
                        && t.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        use provider = services.BuildServiceProvider()
        let serializer = provider.GetRequiredService<Serializer>()
        let copier = provider.GetRequiredService<DeepCopier>()

        /// Exercise the binary path separately from the in-process copy.
        let roundTrip (value: 'T) = serializer.Deserialize<'T>(serializer.SerializeToArray<'T>(value))

        use scope = Assert.EnterMultipleScope()

        for visibility in
            [
                ResourceVisibility.Private
                ResourceVisibility.Public
            ] do
            for ownership in
                [
                    ResourceOwnership.RepositoryOwned
                    ResourceOwnership.ContributorOwned
                ] do
                use request = createRequest ()
                request.SetArgument(5, visibility)
                request.SetArgument(6, ownership)
                request.SetArgument(8, EventMetadata.New "offline" "contributor")
                let dto = { PromotionSetDto.Default with Visibility = visibility; Ownership = ownership }

                for path, result in
                    [
                        "copy", copier.Copy request
                        "binary", roundTrip request
                    ] do
                    Assert.That(result.GetArgument(5), Is.EqualTo(visibility), $"CreatePromotionSet {path} visibility")
                    Assert.That(result.GetArgument(6), Is.EqualTo(ownership), $"CreatePromotionSet {path} ownership")

                for path, result in
                    [
                        "copy", copier.Copy dto
                        "binary", roundTrip dto
                    ] do
                    Assert.That(result.Visibility, Is.EqualTo(visibility), $"PromotionSetDto {path} visibility")
                    Assert.That(result.Ownership, Is.EqualTo(ownership), $"PromotionSetDto {path} ownership")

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

                append (
                    Created(
                        id,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Grace.Types.Visibility.ResourceVisibility.Private,
                        Grace.Types.Visibility.ResourceOwnership.ContributorOwned,
                        Option.None
                    )
                )

                append (InputPromotionsUpdated [ pointer ])
                append (StepsUpdated([ step ], terminal))

                let report = Guid.NewGuid()

                let safe =
                    [
                        "Binary file conflicts require manual override content."
                        "Binary file conflicts require manual override and cannot be auto-merged."
                        $"Conflict detected at step {step.StepId}, and repository policy is NoConflicts."
                        $"Conflict confidence 0.25 is below threshold 0.90 at step {step.StepId}."
                        $"Model resolution failed at step {step.StepId}."
                        $"Model resolution did not return content at step {step.StepId}."
                        $"Model resolution did not return a proposal at step {step.StepId}."
                    ]

                let historical =
                    [
                        $"Model resolution did not return content for conflicted file 'sample.txt' at step {step.StepId}."
                        $"Model resolution did not return a proposal for conflicted file 'sample.txt' at step {step.StepId}."
                        "Unrecognized reason"
                        $"Model resolution failed at step {step.StepId} for file 'sample.txt': Model resolution failed for file 'sample.txt' using provider 'example': diagnostic"
                    ]

                if blocked then
                    append (RecomputeStarted(Guid.NewGuid()))

                    for reason in safe @ historical do
                        append (PromotionSetEventType.Blocked(reason, Some report))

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

                if blocked then
                    let generic = "Conflict resolution was blocked."
                    let! history = (actor :> IPromotionSetActor).GetEvents "get"
                    let expected = safe @ List.replicate historical.Length generic
                    Assert.That(history.Count, Is.EqualTo(events.Count))
                    Assert.That(ActorTestHarness.toCosmosGrainDocument state, Is.EqualTo(document))
                    Assert.That(dto.StepsComputationError, Is.EqualTo(Some generic))

                    for index, reason in List.indexed expected do
                        Assert.That(history[index + 4].Event, Is.EqualTo(PromotionSetEventType.Blocked(reason, Some report)))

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
