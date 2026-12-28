namespace Grace.Server.Tests

open Grace.Shared
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open System
open System.Collections.Generic

/// Verifies that DirectoryVersion.Size keeps 0, a positive size, and the -1 "not computed" value through the
/// serializers Grace.Server configures for Orleans messages and Cosmos grain storage.
[<Parallelizable(ParallelScope.All)>]
type DirectoryVersionSerializationTests() =

    /// Builds the persisted DirectoryVersion actor state: one Created event carrying a directory with the given size.
    let createdEvents (size: int64) =
        let directoryVersion = DirectoryVersion()
        directoryVersion.DirectoryVersionId <- Guid.Parse("5b0c2f1e-3a5d-4f43-9c39-0d9e5a0e7c11")
        directoryVersion.RelativePath <- RelativePath "assets"
        directoryVersion.Size <- size

        let events = List<DirectoryVersionEvent>()
        events.Add({ Event = Created directoryVersion; Metadata = EventMetadata.New "correlation-1215" "GraceSystem" })
        events

    /// Reads the directory size back out of the persisted event list.
    let sizeOf (events: List<DirectoryVersionEvent>) =
        match events[0].Event with
        | Created directoryVersion -> directoryVersion.Size
        | other -> failwith $"Unexpected event {other}."

    /// Builds the Orleans serializer exactly as Program.Server.fs registers it: generated codecs plus the Grace JSON codec.
    let createOrleansServiceProvider () =
        let services = ServiceCollection()
        let codeGenerationAssembly = Reflection.Assembly.Load("Grace.Orleans.CodeGen")

        services.AddSerializer (fun builder ->
            builder.AddAssembly(typeof<DirectoryVersion>.Assembly)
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

    /// Verifies the Orleans message shapes that carry a DirectoryVersion across IDirectoryVersionActor calls: the
    /// DirectoryVersionDto returned by Get and GetRecursiveDirectoryVersions, the Create command sent to Handle, and the
    /// event list. Each is a Grace record or union, so the Grace JSON codec writes the nested DirectoryVersion.
    [<TestCase(0L)>]
    [<TestCase(42L)>]
    [<TestCase(-1L)>]
    member _.DirectoryVersionSizeSurvivesProductionOrleansSerialization(size: int64) =
        use serviceProvider = createOrleansServiceProvider ()

        let roundTrip (value: 'T) =
            let serializer = serviceProvider.GetRequiredService<Serializer<'T>>()
            serializer.Deserialize(serializer.SerializeToArray(value))

        let events = createdEvents size

        let directoryVersion =
            match events[0].Event with
            | Created value -> value
            | _ -> failwith "Expected Created."

        let directoryVersionDto = { DirectoryVersionDto.Default with DirectoryVersion = directoryVersion }

        let createCommand = DirectoryVersionCommand.Create(directoryVersion, Grace.Types.Repository.RepositoryDto.Default)

        let commandSize =
            match roundTrip createCommand with
            | DirectoryVersionCommand.Create (value, _) -> value.Size
            | other -> failwith $"Unexpected command {other}."

        let recursiveDtos =
            (roundTrip (Orleans.Concurrency.Immutable [| directoryVersionDto |]))
                .Value

        Assert.That(recursiveDtos[0].DirectoryVersion.Size, Is.EqualTo(size))

        Assert.That(
            (roundTrip directoryVersionDto)
                .DirectoryVersion
                .Size,
            Is.EqualTo(size)
        )

        Assert.That(commandSize, Is.EqualTo(size))
        Assert.That(sizeOf (roundTrip events), Is.EqualTo(size))

    /// Verifies the Cosmos grain storage path. The Cosmos provider has no grain storage serializer of its own; it writes
    /// the actor's event list through the CosmosClient serializer that Program.Server.fs sets from the Grace JSON options.
    [<TestCase(0L)>]
    [<TestCase(42L)>]
    [<TestCase(-1L)>]
    member _.DirectoryVersionSizeSurvivesCosmosClientSerializer(size: int64) =
        let cosmosClientOptions = CosmosClientOptions(UseSystemTextJsonSerializerWithOptions = Constants.JsonSerializerOptions)
        let cosmosSerializer = cosmosClientOptions.Serializer

        Assert.That(cosmosSerializer, Is.Not.Null)

        use stream = cosmosSerializer.ToStream(createdEvents size)
        let roundTripped = cosmosSerializer.FromStream<List<DirectoryVersionEvent>>(stream)

        Assert.That(sizeOf roundTripped, Is.EqualTo(size))
