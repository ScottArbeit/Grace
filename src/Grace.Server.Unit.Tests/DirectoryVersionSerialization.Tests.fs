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
open System.Text.Json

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

        services.AddSerializer(fun builder ->
            builder.AddAssembly(typeof<DirectoryVersion>.Assembly) |> ignore

            builder.AddAssembly(codeGenerationAssembly) |> ignore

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
            | DirectoryVersionCommand.Create(value, _) -> value.Size
            | other -> failwith $"Unexpected command {other}."

        let recursiveDtos = (roundTrip (Orleans.Concurrency.Immutable [| directoryVersionDto |])).Value

        Assert.That(recursiveDtos[0].DirectoryVersion.Size, Is.EqualTo(size))

        Assert.That((roundTrip directoryVersionDto).DirectoryVersion.Size, Is.EqualTo(size))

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

/// Check the JSON representation of a standalone DirectoryVersion.Files list against the existing Grace readers.
/// These tests exercise only serialization. The actor still persists Files inline.
[<Parallelizable(ParallelScope.All)>]
type DirectoryVersionFileListTests() =
    let timestamp =
        NodaTime.Instant.FromUtc(2026, 12, 26, 9, 0, 0)
        + NodaTime.Duration.FromNanoseconds(123456789L)

    // CreatedAt defaults to the reader's clock when absent. Preserve the epoch without changing public JSON options.
    let listOptions =
        JsonSerializerOptions(Constants.JsonSerializerOptions, WriteIndented = false, DefaultIgnoreCondition = Serialization.JsonIgnoreCondition.Never)

    /// Supply every variable input, including the timestamp normally chosen by FileVersion.CreateWithHashes.
    let file index =
        let path = sprintf "images/雪-%05d.txt" index
        let value = FileVersion.CreateWithHashes path (sprintf "%064x" index) (sprintf "%064x" (index + 10000)) "" false (int64 index)
        value.CreatedAt <- timestamp
        value

    /// Exercise the public reader with compact UTF-8, preserving the caller's order even for large lists.
    [<TestCase(0)>]
    [<TestCase(100)>]
    [<TestCase(3750)>]
    [<TestCase(10000)>]
    member _.EquivalentListsProduceIdenticalBytesAndPreserveEveryFileInOrder(count: int) =
        let files () = List<FileVersion>(Seq.init count (fun i -> file (count - i)))
        let original = files ()
        let bytes = JsonSerializer.SerializeToUtf8Bytes(original, listOptions)
        let restored = JsonSerializer.Deserialize<List<FileVersion>>(bytes, Constants.JsonSerializerOptions)
        Assert.That(restored.Count, Is.EqualTo(count))
        Assert.That(Seq.forall2 (=) original restored, Is.True, "FileVersion values or order changed")
        let retry = JsonSerializer.SerializeToUtf8Bytes(files (), listOptions)
        Assert.That(bytes.AsSpan().SequenceEqual(retry), Is.True, "A retry changed the bytes")

    /// The two computed names are required in /branch/listContents even though FileVersion.Equals ignores them.
    [<Test>]
    member _.ZeroLengthTextFileKeepsTheUnixEpochAndItsPublicNames() =
        let original = file 0
        original.CreatedAt <- NodaTime.Instant.FromUnixTimeSeconds(0L)
        let bytes = JsonSerializer.SerializeToUtf8Bytes(List<FileVersion>([ original ]), listOptions)
        let restored = JsonSerializer.Deserialize<List<FileVersion>>(bytes, Constants.JsonSerializerOptions)
        Assert.That(restored[0].CreatedAt, Is.EqualTo(original.CreatedAt))
        Assert.That(restored[0], Is.EqualTo(original))
        use json = JsonDocument.Parse(bytes)
        let entry = json.RootElement[0]
        Assert.That(entry.GetProperty("RelativeDirectory").GetString(), Is.EqualTo("images"))
        Assert.That(entry.GetProperty("GetObjectFileName").GetString(), Is.EqualTo(original.GetObjectFileName))

    /// Compare the existing inline Created event with a standalone list, including nested blocks and omitted defaults.
    [<Test>]
    member _.InlineAndStandaloneListsAgreeForManifestAndWholeFileEntries() =
        let binary = file 12
        binary.IsBinary <- true
        binary.BlobUri <- "https://example.invalid/images/12"

        let blocks =
            [
                ContentBlock.Create(String.replicate 64 "a", 0L, 5L)
                ContentBlock.Create(String.replicate 64 "b", 5L, 7L)
            ]

        let manifest = FileManifest.Create(String.replicate 64 "c", "suite", binary.Blake3Hash, binary.Size, "pool", blocks)
        binary.ContentReference <- FileContentReference.FileManifest manifest
        let directory = DirectoryVersion()
        directory.Files.AddRange([| binary; file 0 |])

        let events: DirectoryVersionEvent array =
            [|
                { Event = Created directory; Metadata = EventMetadata.New "file-list" "GraceSystem" }
            |]

        let serializer = CosmosClientOptions(UseSystemTextJsonSerializerWithOptions = Constants.JsonSerializerOptions).Serializer
        use stream = serializer.ToStream(events)
        use json = JsonDocument.Parse(stream)
        let inlineFiles = json.RootElement[0].GetProperty("Event").GetProperty("created").GetProperty("Files")
        let fromInline = JsonSerializer.Deserialize<List<FileVersion>>(inlineFiles, listOptions)
        let bytes = JsonSerializer.SerializeToUtf8Bytes(fromInline, listOptions)
        use standalone = new System.IO.MemoryStream(bytes)
        let restored = serializer.FromStream<List<FileVersion>>(standalone)
        Assert.That(fromInline, Is.EqualTo(directory.Files))
        Assert.That(restored, Is.EqualTo(directory.Files))
