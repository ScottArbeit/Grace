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
type PromotionSetSerializationTests() =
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
