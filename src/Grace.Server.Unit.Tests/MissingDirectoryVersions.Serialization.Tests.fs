namespace Grace.Server.Tests

open Grace.Shared
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Reference
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open System

/// Proves the typed MissingDirectoryVersionIds answer crosses the actor boundary: the DirectoryVersion and Reference
/// actors return it inside a GraceResult, which Orleans serializes between silos and deep-copies within one.
[<Parallelizable(ParallelScope.All)>]
type MissingDirectoryVersionsSerializationTests() =

    /// Builds Orleans serialization with the registration Grace.Server uses.
    let buildServiceProvider () =
        let services = ServiceCollection()
        let codeGenerationAssembly = Reflection.Assembly.Load("Grace.Orleans.CodeGen")

        services.AddSerializer (fun builder ->
            builder.AddAssembly(typeof<DirectoryVersionDto>.Assembly)
            |> ignore

            builder.AddAssembly(codeGenerationAssembly)
            |> ignore

            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun candidateType ->
                        not (String.IsNullOrEmpty(candidateType.Namespace))
                        && candidateType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        services.BuildServiceProvider()

    let missingIds =
        [|
            Guid.Parse("5a1d0c3e-7b2f-4e8a-9c6d-1f2e3a4b5c01")
            Guid.Parse("5a1d0c3e-7b2f-4e8a-9c6d-1f2e3a4b5c02")
        |]

    let missingError () =
        GraceError.Create "DirectoryVersion 'src' references missing child DirectoryVersionIds." "corr-serialization"
        |> MissingDirectoryVersions.addTo missingIds

    /// Reads the ids back from a GraceResult that should be an Error.
    let idsFrom (result: GraceResult<'T>) =
        match result with
        | Ok _ -> Array.empty
        | Error error -> MissingDirectoryVersions.get error

    /// The DirectoryVersion actor's answer keeps its ids through Orleans serialization and deep copy.
    [<Test>]
    member _.DirectoryVersionActorAnswerKeepsMissingIdsAcrossOrleans() =
        use serviceProvider = buildServiceProvider ()
        let result: GraceResult<string> = Error(missingError ())

        let serializer = serviceProvider.GetRequiredService<Serializer<GraceResult<string>>>()
        let copier = serviceProvider.GetRequiredService<DeepCopier<GraceResult<string>>>()

        Assert.That(idsFrom (serializer.Deserialize(serializer.SerializeToArray(result))), Is.EqualTo(missingIds))
        Assert.That(idsFrom (copier.Copy(result)), Is.EqualTo(missingIds))

    /// The Reference actor's answer keeps its ids through Orleans serialization and deep copy.
    [<Test>]
    member _.ReferenceActorAnswerKeepsMissingIdsAcrossOrleans() =
        use serviceProvider = buildServiceProvider ()
        let result: GraceResult<ReferenceDto> = Error(missingError ())

        let serializer = serviceProvider.GetRequiredService<Serializer<GraceResult<ReferenceDto>>>()
        let copier = serviceProvider.GetRequiredService<DeepCopier<GraceResult<ReferenceDto>>>()

        Assert.That(idsFrom (serializer.Deserialize(serializer.SerializeToArray(result))), Is.EqualTo(missingIds))
        Assert.That(idsFrom (copier.Copy(result)), Is.EqualTo(missingIds))
