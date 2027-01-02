namespace Grace.Types.Tests

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Repository
open MessagePack
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Text.Json
open System.Text.Json.Nodes

/// Contains tests covering legacy file version behavior.
[<MessagePackObject>]
type LegacyFileVersion =
    {
        /// Stores the  value.
        [<Key(0)>]
        Class: string
        /// Stores the  value.
        [<Key(1)>]
        RelativePath: RelativePath
        /// Stores the  value.
        [<Key(2)>]
        Sha256Hash: Sha256Hash
        /// Stores the  value.
        [<Key(3)>]
        IsBinary: bool
        /// Stores the  value.
        [<Key(4)>]
        Size: int64
        /// Stores the  value.
        [<Key(5)>]
        CreatedAt: NodaTime.Instant
        /// Stores the  value.
        [<Key(6)>]
        BlobUri: string
    }

/// Contains manifest eligibility test data helpers.
module ManifestEligibilityTestData =
    let thresholdBytes = 1024 * 1024

    /// Exercises gzip size coverage for the types common contract.
    let private gzipSize (content: byte array) =
        use compressed = new MemoryStream()

        use gzipStream = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen = true)

        gzipStream.Write(content, 0, content.Length)
        gzipStream.Dispose()
        compressed.Length

    /// Exercises pseudo random text bytes coverage for the types common contract.
    let private pseudoRandomTextBytes length =
        /// Tracks state changes so this scenario can assert the resulting side effect explicitly.
        let mutable state = 0x6C8E9CF5u

        Array.init length (fun _ ->
            state <- (state * 1664525u) + 1013904223u
            byte ((state >>> 16) % 255u + 1u))

    let binaryBelowThreshold =
        let bytes = Array.create (thresholdBytes - 1) 0xFFuy
        bytes[0] <- 0uy
        bytes

    let binaryAtThreshold =
        let bytes = Array.create thresholdBytes 0xFFuy
        bytes[0] <- 0uy
        bytes

    let textCompressesBelowThreshold = Array.create thresholdBytes (byte 'a')

    let textCompressesAtOrAboveThreshold =
        let bytes = pseudoRandomTextBytes thresholdBytes
        Assert.That(gzipSize bytes, Is.GreaterThanOrEqualTo(int64 thresholdBytes))
        bytes

    /// Text one byte shorter than the threshold that gzip expands to at least the threshold.
    let textExpandsToThreshold =
        let bytes = pseudoRandomTextBytes (thresholdBytes - 1)
        Assert.That(gzipSize bytes, Is.GreaterThanOrEqualTo(int64 thresholdBytes))
        bytes

    let nulAtLastScannedByte =
        let bytes = Array.create (thresholdBytes - 1) 0xFFuy
        bytes[8191] <- 0uy
        bytes

    let nulAfterScanWindow =
        let bytes = Array.create thresholdBytes (byte 'a')
        bytes[8192] <- 0uy
        bytes

    let eligibilityCases =
        [|
            "binary below threshold stays whole-file", binaryBelowThreshold, FileContentReferenceType.WholeFileContent
            "binary at threshold becomes manifest-backed", binaryAtThreshold, FileContentReferenceType.FileManifest
            "text at uncompressed threshold stays whole-file when Grace gzip size is below threshold",
            textCompressesBelowThreshold,
            FileContentReferenceType.WholeFileContent
            "text becomes manifest-backed when Grace gzip size reaches threshold", textCompressesAtOrAboveThreshold, FileContentReferenceType.FileManifest
            "text below threshold becomes manifest-backed when gzip expands it to the threshold", textExpandsToThreshold, FileContentReferenceType.FileManifest
        |]

    let binaryDetectionCases =
        [|
            "NUL at byte 8191 is binary", nulAtLastScannedByte, true
            "NUL at byte 8192 is outside the scan window", nulAfterScanWindow, false
        |]

/// Contains tests covering common types behavior.
[<Parallelizable(ParallelScope.All)>]
type CommonTypesTests() =
    /// Exercises message pack key for coverage for the types common contract.
    let messagePackKeyFor (targetType: Type) propertyName =
        let property = targetType.GetProperty(propertyName)
        let keyAttribute = Attribute.GetCustomAttribute(property, typeof<KeyAttribute>) :?> KeyAttribute
        keyAttribute.IntKey

    /// Verifies that version hash fields use distinct message pack keys.
    [<Test>]
    member _.VersionHashFieldsUseDistinctMessagePackKeys() =
        Assert.That(messagePackKeyFor typeof<FileVersion> "Sha256Hash", Is.EqualTo(2))
        Assert.That(messagePackKeyFor typeof<FileVersion> "Blake3Hash", Is.EqualTo(8))
        Assert.That(messagePackKeyFor typeof<LocalFileVersion> "Sha256Hash", Is.EqualTo(2))
        Assert.That(messagePackKeyFor typeof<LocalFileVersion> "Blake3Hash", Is.EqualTo(8))
        Assert.That(messagePackKeyFor typeof<DirectoryVersion> "Sha256Hash", Is.EqualTo(6))
        Assert.That(messagePackKeyFor typeof<DirectoryVersion> "Blake3Hash", Is.EqualTo(12))
        Assert.That(messagePackKeyFor typeof<LocalDirectoryVersion> "Sha256Hash", Is.EqualTo(6))
        Assert.That(messagePackKeyFor typeof<LocalDirectoryVersion> "Blake3Hash", Is.EqualTo(12))

    /// Verifies that manifest eligibility evaluator uses threshold and compression policy table.
    [<Test>]
    member _.ManifestEligibilityEvaluatorUsesThresholdAndCompressionPolicyTable() =
        let policy = ManifestEligibilityPolicy.Default

        for caseName, content, expectedReferenceType in ManifestEligibilityTestData.eligibilityCases do
            let actualReferenceType = ManifestEligibility.evaluateContentReferenceType policy content

            Assert.That(actualReferenceType, Is.EqualTo(expectedReferenceType), caseName)

    /// Verifies that manifest eligibility binary detector scans only the first eight ki b for nul.
    [<Test>]
    member _.ManifestEligibilityBinaryDetectorScansOnlyTheFirstEightKiBForNul() =
        let policy = ManifestEligibilityPolicy.Default

        for caseName, content, expectedIsBinary in ManifestEligibilityTestData.binaryDetectionCases do
            let actualIsBinary = ManifestEligibility.detectBinaryContent policy content

            Assert.That(actualIsBinary, Is.EqualTo(expectedIsBinary), caseName)

    /// Both factories require a recorded full lowercase digest, even when SHA-256 is present.
    [<Test>]
    member _.FileVersionFactoriesRejectInvalidBlake3() =
        let sha = String.replicate 64 "1"
        let valid = String.replicate 64 "a"

        for hash in
            [
                null
                ""
                " "
                valid[..62]
                valid + "0"
                valid.ToUpperInvariant()
                valid[..62] + "g"
                valid + "\n"
            ] do
            Assert.Throws<ArgumentException>(fun () -> FileVersion.CreateWithHashes "a" sha hash "" false 1L |> ignore)
            |> ignore

            Assert.Throws<ArgumentException>(fun () ->
                LocalFileVersion.CreateWithHashes "a" sha hash false 1L NodaTime.Instant.MinValue true DateTime.UnixEpoch
                |> ignore)
            |> ignore

    /// Mutable and deserialized values can bypass construction. Refuse them before conversion or storage lookup.
    [<Test>]
    member _.FileVersionRejectsInvalidRecordedBlake3BeforeUse() =
        let file = FileVersion.CreateWithHashes "a" (String.replicate 64 "1") (String.replicate 64 "a") "" false 1L
        let local = file.ToLocalFileVersion DateTime.UnixEpoch
        let invalid = { local with Blake3Hash = null }
        file.Blake3Hash <- "bad"

        Assert.Throws<ArgumentException>(fun () -> StorageKeys.wholeFileContentObjectKey file |> ignore)
        |> ignore

        Assert.Throws<ArgumentException>(fun () -> file.ToLocalFileVersion DateTime.UnixEpoch |> ignore)
        |> ignore

        Assert.Throws<ArgumentException>(fun () -> invalid.ToFileVersion |> ignore)
        |> ignore

    /// Verifies that file version create defaults content reference to whole file content.
    [<Test>]
    member _.FileVersionCreateDefaultsContentReferenceToWholeFileContent() =
        let fileVersion = FileVersion.CreateWithHashes "src/app.fs" "abc123" (String.replicate 64 "d") "https://example.test/blob" false 123L

        Assert.That(fileVersion.ContentReference, Is.EqualTo(FileContentReference.WholeFileContent))
        Assert.That(fileVersion.Sha256Hash, Is.EqualTo(Sha256Hash "abc123"))
        Assert.That(fileVersion.Blake3Hash, Is.EqualTo(Blake3Hash(String.replicate 64 "d")))

    /// Verifies that file version json without content reference defaults to whole file content.
    [<Test>]
    member _.FileVersionJsonWithoutContentReferenceDefaultsToWholeFileContent() =
        let legacyJson =
            """
{
  "Class": "FileVersion",
  "RelativePath": "src/app.fs",
  "Sha256Hash": "abc123",
  "IsBinary": false,
  "Size": 123,
  "CreatedAt": "2025-01-01T00:00:00Z",
  "BlobUri": "https://example.test/blob"
}
"""

        let fileVersion = deserialize<FileVersion> legacyJson

        Assert.That(fileVersion.ContentReference, Is.EqualTo(FileContentReference.WholeFileContent))
        Assert.That(fileVersion.Sha256Hash, Is.EqualTo(Sha256Hash "abc123"))
        Assert.That(fileVersion.Blake3Hash, Is.EqualTo(Blake3Hash String.Empty))

    /// Verifies that file version message pack without content reference defaults to whole file content.
    [<Test>]
    member _.FileVersionMessagePackWithoutContentReferenceDefaultsToWholeFileContent() =
        let legacyFileVersion =
            {
                Class = "FileVersion"
                RelativePath = "src/app.fs"
                Sha256Hash = "abc123"
                IsBinary = false
                Size = 123L
                CreatedAt = NodaTime.Instant.FromUtc(2025, 1, 1, 0, 0)
                BlobUri = "https://example.test/blob"
            }

        let bytes = MessagePackSerializer.Serialize(legacyFileVersion, Constants.messagePackSerializerOptions)
        let fileVersion = MessagePackSerializer.Deserialize<FileVersion>(bytes, Constants.messagePackSerializerOptions)

        Assert.That(fileVersion.ContentReference, Is.EqualTo(FileContentReference.WholeFileContent))
        Assert.That(fileVersion.Sha256Hash, Is.EqualTo(Sha256Hash "abc123"))
        Assert.That(fileVersion.Blake3Hash, Is.EqualTo(Blake3Hash String.Empty))

    /// Verifies that directory version json without blake3 hash defaults to empty scaffold value.
    [<Test>]
    member _.DirectoryVersionJsonWithoutBlake3HashDefaultsToEmptyScaffoldValue() =
        let legacyJson =
            """
{
  "Class": "DirectoryVersion",
  "DirectoryVersionId": "11111111-1111-1111-1111-111111111111",
  "OwnerId": "22222222-2222-2222-2222-222222222222",
  "OrganizationId": "33333333-3333-3333-3333-333333333333",
  "RepositoryId": "44444444-4444-4444-4444-444444444444",
  "RelativePath": "src",
  "Sha256Hash": "sha256-directory",
  "Directories": [],
  "Files": [],
  "Size": 123,
  "CreatedAt": "2025-01-01T00:00:00Z",
  "HashesValidated": false
}
"""

        let directoryVersion = deserialize<DirectoryVersion> legacyJson

        Assert.That(directoryVersion.Sha256Hash, Is.EqualTo(Sha256Hash "sha256-directory"))
        Assert.That(directoryVersion.Blake3Hash, Is.EqualTo(Blake3Hash String.Empty))
        Assert.That(directoryVersion.Directories.Count, Is.EqualTo(0))
        Assert.That(directoryVersion.Files.Count, Is.EqualTo(0))

    /// Verifies that local directory version json without blake3 hash defaults to empty scaffold value.
    [<Test>]
    member _.LocalDirectoryVersionJsonWithoutBlake3HashDefaultsToEmptyScaffoldValue() =
        let legacyJson =
            """
{
  "Class": "LocalDirectoryVersion",
  "DirectoryVersionId": "11111111-1111-1111-1111-111111111111",
  "OwnerId": "22222222-2222-2222-2222-222222222222",
  "OrganizationId": "33333333-3333-3333-3333-333333333333",
  "RepositoryId": "44444444-4444-4444-4444-444444444444",
  "RelativePath": "src",
  "Sha256Hash": "sha256-directory",
  "Directories": [],
  "Files": [],
  "Size": 123,
  "CreatedAt": "2025-01-01T00:00:00Z",
  "LastWriteTimeUtc": "2025-01-01T00:00:00Z"
}
"""

        let directoryVersion = deserialize<LocalDirectoryVersion> legacyJson

        Assert.That(directoryVersion.Sha256Hash, Is.EqualTo(Sha256Hash "sha256-directory"))
        Assert.That(directoryVersion.Blake3Hash, Is.EqualTo(Blake3Hash String.Empty))
        Assert.That(directoryVersion.Directories.Count, Is.EqualTo(0))
        Assert.That(directoryVersion.Files.Count, Is.EqualTo(0))

    /// Verifies that a directory whose own files total 0 bytes keeps Size = 0 across the shared JSON options, while a
    /// positive size and the -1 "not computed" value also survive. Size feeds the parent's directory hash preimage.
    [<TestCase(0L)>]
    [<TestCase(42L)>]
    [<TestCase(-1L)>]
    member _.DirectoryVersionSizeSurvivesSharedJsonRoundTrip(size: int64) =
        let directoryVersion = DirectoryVersion()
        directoryVersion.RelativePath <- RelativePath "assets"
        directoryVersion.Size <- size

        let json = serialize directoryVersion
        let roundTripped = deserialize<DirectoryVersion> json

        Assert.That(json, Does.Contain("\"Size\""))
        Assert.That(roundTripped.Size, Is.EqualTo(size))

    /// Verifies that the local-index shape keeps Size = 0, a positive size, and -1 across the shared JSON options.
    [<TestCase(0L)>]
    [<TestCase(42L)>]
    [<TestCase(-1L)>]
    member _.LocalDirectoryVersionSizeSurvivesSharedJsonRoundTrip(size: int64) =
        let directoryVersion = LocalDirectoryVersion()
        directoryVersion.RelativePath <- RelativePath "assets"
        directoryVersion.Size <- size

        let json = serialize directoryVersion
        let roundTripped = deserialize<LocalDirectoryVersion> json

        Assert.That(json, Does.Contain("\"Size\""))
        Assert.That(roundTripped.Size, Is.EqualTo(size))

    /// Verifies that the always-written Size leaves the global default-ignore policy alone for sibling fields.
    [<Test>]
    member _.DirectoryVersionSiblingDefaultsStillFollowTheSharedIgnorePolicy() =
        let directoryVersion = DirectoryVersion()
        directoryVersion.Size <- 0L
        directoryVersion.HashesValidated <- false

        let json = serialize directoryVersion

        Assert.That(json, Does.Contain("\"Size\": 0"))
        Assert.That(json, Does.Not.Contain("\"HashesValidated\""))

    /// Pins the compatibility limit for JSON written before Size was always present: the old writer left out only
    /// Size = 0, but a payload without Size still reads as the -1 "not computed" value.
    [<Test>]
    member _.DirectoryVersionJsonWrittenWithoutSizeStillReadsAsNotComputed() =
        let preFixJson =
            """
{
  "Class": "DirectoryVersion",
  "RelativePath": "assets",
  "Directories": [],
  "Files": []
}
"""

        let directoryVersion = deserialize<DirectoryVersion> preFixJson

        Assert.That(directoryVersion.Size, Is.EqualTo(Constants.InitialDirectorySize))

    /// Verifies that MessagePack, which writes every keyed member, keeps Size = 0 for both directory shapes.
    [<Test>]
    member _.DirectoryVersionZeroSizeSurvivesMessagePackRoundTrip() =
        let directoryVersion = DirectoryVersion()
        directoryVersion.Size <- 0L
        let localDirectoryVersion = LocalDirectoryVersion()
        localDirectoryVersion.Size <- 0L

        let directoryBytes = MessagePackSerializer.Serialize(directoryVersion, Constants.messagePackSerializerOptions)
        let localBytes = MessagePackSerializer.Serialize(localDirectoryVersion, Constants.messagePackSerializerOptions)

        Assert.That(MessagePackSerializer.Deserialize<DirectoryVersion>(directoryBytes, Constants.messagePackSerializerOptions).Size, Is.EqualTo(0L))

        Assert.That(MessagePackSerializer.Deserialize<LocalDirectoryVersion>(localBytes, Constants.messagePackSerializerOptions).Size, Is.EqualTo(0L))

    /// Verifies that DirectoryVersionDto.RecursiveSize keeps 0 and the -1 "not computed" value across the shared JSON
    /// options. The shared serializer writes an F# record's fields even when they hold 0, so RecursiveSize is always
    /// present, and a payload without it fails to deserialize instead of reading back a guessed value.
    [<TestCase(0L)>]
    [<TestCase(-1L)>]
    member _.DirectoryVersionDtoRecursiveSizeSurvivesSharedJsonRoundTrip(recursiveSize: int64) =
        let directoryVersionDto = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with RecursiveSize = recursiveSize }

        let json = serialize directoryVersionDto
        let roundTripped = deserialize<Grace.Types.DirectoryVersion.DirectoryVersionDto> json

        Assert.That(roundTripped.RecursiveSize, Is.EqualTo(recursiveSize))

        let node = JsonNode.Parse(json).AsObject()

        Assert.That(node["RecursiveSize"].GetValue<int64>(), Is.EqualTo(recursiveSize), json)
        node.Remove("RecursiveSize") |> ignore

        Assert.Throws<JsonException>(fun () ->
            deserialize<Grace.Types.DirectoryVersion.DirectoryVersionDto>(node.ToJsonString())
            |> ignore)
        |> ignore

    /// Verifies that file version manifest content reference round trips through json and message pack.
    [<Test>]
    member _.FileVersionManifestContentReferenceRoundTripsThroughJsonAndMessagePack() =
        let manifest =
            FileManifest.Create(ManifestAddress "manifest-blake3-abc123", 4096L, [ ContentBlock.Create(ContentBlockAddress "block-blake3-def456", 0L, 4096L) ])

        let fileVersion =
            FileVersion.CreateWithHashes
                "src/large.bin"
                (Sha256Hash "sha256-abc123")
                (Blake3Hash(String.replicate 64 "d"))
                "https://example.test/blob"
                true
                4096L

        fileVersion.CreatedAt <- NodaTime.Instant.FromUtc(2025, 1, 1, 0, 0)
        fileVersion.ContentReference <- FileContentReference.FileManifest manifest

        let jsonRoundTrip = deserialize<FileVersion>(serialize fileVersion)
        let messagePackBytes = MessagePackSerializer.Serialize(fileVersion, Constants.messagePackSerializerOptions)
        let messagePackRoundTrip = MessagePackSerializer.Deserialize<FileVersion>(messagePackBytes, Constants.messagePackSerializerOptions)

        Assert.That(jsonRoundTrip.ContentReference, Is.EqualTo(FileContentReference.FileManifest manifest))
        Assert.That(messagePackRoundTrip.ContentReference, Is.EqualTo(FileContentReference.FileManifest manifest))
        Assert.That(jsonRoundTrip.ContentReference, Is.EqualTo(fileVersion.ContentReference))
        Assert.That(jsonRoundTrip.ContentReference = fileVersion.ContentReference, Is.True)
        Assert.That(jsonRoundTrip.Class, Is.EqualTo(fileVersion.Class))
        Assert.That(jsonRoundTrip.RelativePath, Is.EqualTo(fileVersion.RelativePath))
        Assert.That(jsonRoundTrip.Sha256Hash, Is.EqualTo(fileVersion.Sha256Hash))
        Assert.That(jsonRoundTrip.Blake3Hash, Is.EqualTo(fileVersion.Blake3Hash))
        Assert.That(jsonRoundTrip.IsBinary, Is.EqualTo(fileVersion.IsBinary))
        Assert.That(jsonRoundTrip.Size, Is.EqualTo(fileVersion.Size))
        Assert.That(jsonRoundTrip.CreatedAt, Is.EqualTo(fileVersion.CreatedAt))
        Assert.That(jsonRoundTrip.BlobUri, Is.EqualTo(fileVersion.BlobUri))
        Assert.That(jsonRoundTrip.Equals(fileVersion), Is.True)
        Assert.That(messagePackRoundTrip.Equals(fileVersion), Is.True)
        Assert.That(jsonRoundTrip.GetHashCode(), Is.EqualTo(fileVersion.GetHashCode()))
        Assert.That(messagePackRoundTrip.GetHashCode(), Is.EqualTo(fileVersion.GetHashCode()))

    /// Verifies that file version equality and hash code include blake3 hash.
    [<Test>]
    member _.FileVersionEqualityAndHashCodeIncludeBlake3Hash() =
        let left = FileVersion.CreateWithHashes "src/app.fs" (Sha256Hash "sha256") (Blake3Hash(String.replicate 64 "a")) "blob" false 123L

        let right = FileVersion.CreateWithHashes "src/app.fs" (Sha256Hash "sha256") (Blake3Hash(String.replicate 64 "b")) "blob" false 123L
        let createdAt = NodaTime.Instant.FromUtc(2025, 1, 1, 0, 0)

        left.CreatedAt <- createdAt
        right.CreatedAt <- createdAt

        Assert.That(left.Equals(right), Is.False)
        Assert.That(left.GetHashCode(), Is.Not.EqualTo(right.GetHashCode()))

    /// Verifies that local file version conversions preserve both hash fields.
    [<Test>]
    member _.LocalFileVersionConversionsPreserveBothHashFields() =
        let createdAt = NodaTime.Instant.FromUtc(2025, 1, 1, 0, 0)
        let lastWriteTimeUtc = DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)

        let localFileVersion =
            LocalFileVersion.CreateWithHashes
                "src/app.fs"
                (Sha256Hash "sha256-abc123")
                (Blake3Hash(String.replicate 64 "d"))
                false
                123L
                createdAt
                true
                lastWriteTimeUtc

        let fileVersion = localFileVersion.ToFileVersion
        let localRoundTrip = fileVersion.ToLocalFileVersion lastWriteTimeUtc

        Assert.That(localFileVersion.Sha256Hash, Is.EqualTo(Sha256Hash "sha256-abc123"))
        Assert.That(localFileVersion.Blake3Hash, Is.EqualTo(Blake3Hash(String.replicate 64 "d")))
        Assert.That(fileVersion.Sha256Hash, Is.EqualTo(localFileVersion.Sha256Hash))
        Assert.That(fileVersion.Blake3Hash, Is.EqualTo(localFileVersion.Blake3Hash))
        Assert.That(localRoundTrip.Sha256Hash, Is.EqualTo(localFileVersion.Sha256Hash))
        Assert.That(localRoundTrip.Blake3Hash, Is.EqualTo(localFileVersion.Blake3Hash))

    /// Verifies that directory version conversions preserve both hash fields.
    [<Test>]
    member _.DirectoryVersionConversionsPreserveBothHashFields() =
        let directories = List<DirectoryVersionId>()
        let files = List<FileVersion>()
        let lastWriteTimeUtc = DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)

        let directoryVersion =
            DirectoryVersion.CreateWithHashes
                (Guid.Parse("11111111-1111-1111-1111-111111111111"))
                (Guid.Parse("22222222-2222-2222-2222-222222222222"))
                (Guid.Parse("33333333-3333-3333-3333-333333333333"))
                (Guid.Parse("44444444-4444-4444-4444-444444444444"))
                (RelativePath "src")
                (Sha256Hash "sha256-directory")
                (Blake3Hash "blake3-directory")
                directories
                files
                123L

        let localDirectoryVersion = directoryVersion.ToLocalDirectoryVersion lastWriteTimeUtc
        let directoryRoundTrip = localDirectoryVersion.ToDirectoryVersion

        Assert.That(directoryVersion.Sha256Hash, Is.EqualTo(Sha256Hash "sha256-directory"))
        Assert.That(directoryVersion.Blake3Hash, Is.EqualTo(Blake3Hash "blake3-directory"))
        Assert.That(localDirectoryVersion.Sha256Hash, Is.EqualTo(directoryVersion.Sha256Hash))
        Assert.That(localDirectoryVersion.Blake3Hash, Is.EqualTo(directoryVersion.Blake3Hash))
        Assert.That(directoryRoundTrip.Sha256Hash, Is.EqualTo(directoryVersion.Sha256Hash))
        Assert.That(directoryRoundTrip.Blake3Hash, Is.EqualTo(directoryVersion.Blake3Hash))

/// Checks the error text shown before the event metadata.
[<Parallelizable(ParallelScope.All)>]
module GraceErrorDisplayTests =
    /// Keeps the operation and the exception, including its cause.
    [<Test>]
    let ``Error text includes the operation and both exception messages`` () =
        let ex = Exception("Read failed", Exception("File missing"))
        let error = GraceError.CreateWithException ex "Loading manifest" "example"
        let text = error.ToString()
        Assert.That(text, Does.StartWith("Error: Loading manifest"))
        Assert.That(text, Does.Contain("Read failed"))
        Assert.That(text, Does.Contain("File missing"))

    /// An empty operation leaves the exception next to the error label.
    [<Test>]
    let ``An empty operation adds no blank line`` () =
        let error = GraceError.CreateWithException (Exception("Read failed")) String.Empty "example"
        Assert.That(error.ToString(), Does.StartWith($"Error: {serialize error.Exception}{Environment.NewLine}EventTime:"))

    /// A plain error goes straight from the operation to the event metadata.
    [<Test>]
    let ``An error without an exception keeps its original message`` () =
        let error = GraceError.Create "Loading manifest" "example"
        Assert.That(error.ToString(), Does.StartWith($"Error: Loading manifest{Environment.NewLine}EventTime:"))

/// Checks how an exception and its cause appear together.
module ExceptionResponseDisplayTests =
    /// Both representations of absence keep the outer text and the original line endings.
    [<Test>]
    let ``Absent inner exceptions have no label and retain the stored value`` () =
        let response = ExceptionResponse.Create(Exception("Read failed"))
        let expected = $"Exception: {response.``exception``}{Environment.NewLine}{Environment.NewLine}"
        Assert.That(response.ToString(), Is.EqualTo expected)
        Assert.That(({ response with innerException = null }).ToString(), Is.EqualTo expected)
        use json = JsonDocument.Parse(serialize response)
        Assert.That(json.RootElement.GetProperty("innerException").GetString(), Is.EqualTo "null")

    /// A real exception whose message is the word null still has a cause to display.
    [<Test>]
    let ``Present inner exceptions keep their complete text`` () =
        let response = ExceptionResponse.Create(Exception("Read failed", Exception("null")))

        let expected =
            $"Exception: {response.``exception``}{Environment.NewLine}{Environment.NewLine}Inner exception: {response.innerException}{Environment.NewLine}"

        Assert.That(response.ToString(), Is.EqualTo expected)
        Assert.That(response.innerException, Does.StartWith "Message: null")

    /// The inner exception belongs under its own label, after the outer message.
    [<Test>]
    let ``Exception text identifies the inner exception`` () =
        let response = ExceptionResponse.Create(Exception("Read failed", Exception("File missing")))
        let text = response.ToString()
        Assert.That(text, Does.StartWith("Exception: Message: Read failed"))
        Assert.That(text, Does.Contain("Inner exception: Message: File missing"))

/// Checks the case names used for CLI option validation and the names formatted from union values.
[<Parallelizable(ParallelScope.All)>]
module UnionCaseNamesTests =
    open Microsoft.FSharp.Reflection

    /// Reads a union's case names by reflection, the source of truth `Names` must match.
    let private reflectedCaseNames (unionType: Type) = FSharpType.GetUnionCases unionType |> Array.map (fun case -> case.Name)

    let private unions: obj array list =
        [
            [|
                typeof<Grace.Types.Authorization.PrincipalType>
                Grace.Types.Authorization.PrincipalType.Names
            |]
            [|
                typeof<Grace.Types.Authorization.Operation>
                Grace.Types.Authorization.Operation.Names
            |]
            [| typeof<OwnerType>; OwnerType.Names |]
            [| typeof<OrganizationType>; OrganizationType.Names |]
            [| typeof<SearchVisibility>; SearchVisibility.Names |]
            [| typeof<ReferenceType>; ReferenceType.Names |]
            [| typeof<RepositoryType>; RepositoryType.Names |]
            [| typeof<RepositoryStatus>; RepositoryStatus.Names |]
            [| typeof<BranchPromotionMode>; BranchPromotionMode.Names |]
            [| typeof<ConflictResolutionPolicy>; ConflictResolutionPolicy.Names |]
            [| typeof<ReminderTypes>; ReminderTypes.Names |]
            [| typeof<ServerApiVersions>; ServerApiVersions.Names |]
            [|
                typeof<Grace.Types.WorkItem.WorkItemStatus>
                Grace.Types.WorkItem.WorkItemStatus.Names
            |]
        ]

    /// Verifies a union's `Names` lists every case, in declaration order, with no extras.
    [<TestCaseSource(nameof unions)>]
    let ``union Names match reflected case names`` (unionType: Type) (names: string array) =
        Assert.That(names, Is.EqualTo(reflectedCaseNames unionType), unionType.FullName)

    /// None is represented by null, but Some can also carry a null field. Result is a struct union.
    [<Test>]
    let ``union names distinguish missing and null values and keep generic arity`` () =
        Assert.That(getDiscriminatedUnionFullName (None: string option), Is.EqualTo "FSharpOption`1.None")
        Assert.That(getDiscriminatedUnionCaseName (Some(null: string)), Is.EqualTo "Some")
        Assert.That(getDiscriminatedUnionFullName (Error "missing": Result<int, string>), Is.EqualTo "FSharpResult`2.Error")

    /// The helpers reflect on the declared type. Boxing a union hides that type, and a null ReferenceType has no case.
    [<Test>]
    let ``boxed unions and null references keep their reflection errors`` () =
        Assert.Throws<ArgumentException>(fun () -> getDiscriminatedUnionCaseName (box ReferenceType.Commit) |> ignore)
        |> ignore

        Assert.Throws<Reflection.TargetException>(fun () -> getDiscriminatedUnionFullName Unchecked.defaultof<ReferenceType> |> ignore)
        |> ignore

/// Covers turning a `/repository/setConflictResolutionPolicy` request into the policy a Repository stores (Issue #1694).
///
/// Ways it could fail: the threshold is dropped or replaced by 0; an omitted threshold doesn't get the documented 0.8;
/// an end of the range is refused; a value outside the range, infinity, or NaN is accepted; NoConflicts starts to depend
/// on a threshold it doesn't use; or an unknown policy name is accepted.
[<Parallelizable(ParallelScope.All)>]
module ConflictResolutionPolicyRequestTests =

    /// Reads a request body as Grace Server does and converts it to a policy.
    let private policyFromRequest (json: string) =
        let parameters = deserialize<Grace.Shared.Parameters.Repository.SetConflictResolutionPolicyParameters> json
        Grace.Shared.Validation.Repository.toConflictResolutionPolicy parameters.ConflictResolutionPolicy parameters.ConfidenceThreshold

    /// Applies the policy to a new Repository, then reads the Repository back from its JSON.
    let private storeAndReadBack policy =
        let repositoryEvent = { Event = ConflictResolutionPolicySet policy; Metadata = EventMetadata.New "corr-1694" Constants.GraceSystemUser }

        let stored =
            RepositoryDto.Default
            |> RepositoryDto.UpdateDto repositoryEvent
            |> serialize
            |> deserialize<RepositoryDto>

        stored.ConflictResolutionPolicy

    /// Requires that the request converts, and that the Repository then reads back `expected`.
    let private assertStored (expected: ConflictResolutionPolicy) (json: string) =
        match policyFromRequest json with
        | Ok policy -> Assert.That(serialize (storeAndReadBack policy), Is.EqualTo(serialize expected))
        | Error error -> Assert.Fail($"Expected {expected}, but the request was refused with {error}.")

    /// Verifies the Repository keeps the threshold it was sent, including both ends of the range.
    [<TestCase("0.9", 0.9f)>]
    [<TestCase("0.0", 0.0f)>]
    [<TestCase("1.0", 1.0f)>]
    let ``ConflictsAllowed keeps the requested threshold`` (threshold: string) (expected: float32) =
        $"""{{"ConflictResolutionPolicy":"ConflictsAllowed","ConfidenceThreshold":{threshold}}}"""
        |> assertStored (ConflictsAllowed expected)

    /// Verifies a request without a threshold gets the default of 0.8.
    [<Test>]
    let ``ConflictsAllowed without a threshold uses the default`` () =
        """{"ConflictResolutionPolicy":"ConflictsAllowed"}"""
        |> assertStored (ConflictsAllowed 0.8f)

    /// Verifies thresholds outside 0.0 to 1.0 are refused. Grace's JSON options read "NaN" and "Infinity" from strings.
    [<TestCase("-0.01")>]
    [<TestCase("1.01")>]
    [<TestCase("\"NaN\"")>]
    [<TestCase("\"Infinity\"")>]
    [<TestCase("\"-Infinity\"")>]
    let ``ConflictsAllowed refuses a threshold outside the range`` (threshold: string) =
        match policyFromRequest $"""{{"ConflictResolutionPolicy":"ConflictsAllowed","ConfidenceThreshold":{threshold}}}""" with
        | Error error -> Assert.That(error, Is.EqualTo Grace.Shared.Validation.Errors.InvalidConflictResolutionPolicy)
        | Ok policy -> Assert.Fail($"The threshold {threshold} was accepted as {serialize policy}.")

    /// Verifies NoConflicts is stored whatever threshold comes with it, because it doesn't use one.
    [<TestCase("0.8")>]
    [<TestCase("5.0")>]
    [<TestCase("\"NaN\"")>]
    let ``NoConflicts ignores the threshold`` (threshold: string) =
        $"""{{"ConflictResolutionPolicy":"NoConflicts","ConfidenceThreshold":{threshold}}}"""
        |> assertStored (NoConflicts())

    /// Verifies a policy name that doesn't exist is refused.
    [<Test>]
    let ``an unknown policy name is refused`` () =
        match policyFromRequest """{"ConflictResolutionPolicy":"ConflictsAllowedWithConfidence","ConfidenceThreshold":0.9}""" with
        | Error error -> Assert.That(error, Is.EqualTo Grace.Shared.Validation.Errors.InvalidConflictResolutionPolicy)
        | Ok policy -> Assert.Fail($"An unknown policy name was accepted as {serialize policy}.")
