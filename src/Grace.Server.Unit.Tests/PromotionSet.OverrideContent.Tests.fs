namespace Grace.Server.Tests

open Grace.Actors
open Grace.Shared.Services
open Grace.Types.Common
open NUnit.Framework
open System
open System.Diagnostics
open System.IO
open System.Text

/// Checks that a PromotionSet stores override content exactly as it was supplied (Issue #2048).
///
/// Ways this can fail:
/// - Bytes that aren't valid UTF-8 are replaced while the content passes through a string.
/// - A binary file is marked as text, so readers try to decompress it.
/// - The stored payload uses the encoding for the other kind of file, so readers can't read it back.
/// - The hashes or Size describe different bytes than the ones supplied.
/// - A text file loses its byte order mark or has its line endings changed.
[<Parallelizable(ParallelScope.All)>]
type PromotionSetOverrideContentTests() =

    /// The PNG signature and IHDR chunk header, followed by every byte value.
    static let png =
        Array.concat [ [|
                           0x89uy
                           0x50uy
                           0x4Euy
                           0x47uy
                           0x0Duy
                           0x0Auy
                           0x1Auy
                           0x0Auy
                       |]
                       [|
                           0uy
                           0uy
                           0uy
                           0x0Duy
                           0x49uy
                           0x48uy
                           0x44uy
                           0x52uy
                       |]
                       [| 0uy .. 255uy |] ]

    /// "café" and a newline in Windows-1252, where the last letter is a byte that isn't valid UTF-8.
    static let windows1252Text =
        [|
            0x63uy
            0x61uy
            0x66uy
            0xE9uy
            0x0Duy
            0x0Auy
        |]

    /// UTF-8 text that starts with a byte order mark and mixes line endings.
    static let utf8TextWithByteOrderMark = Array.append [| 0xEFuy; 0xBBuy; 0xBFuy |] (Encoding.UTF8.GetBytes "first é\r\nsecond\n")

    /// The supplied bytes and the IsBinary value the saved FileVersion must have.
    static member Contents =
        [|
            TestCaseData("logo.png", png, true, TestName = "Override content keeps a PNG's bytes and IsBinary")
            TestCaseData("notes.txt", windows1252Text, false, TestName = "Override content keeps text that is not valid UTF-8")
            TestCaseData("readme.md", utf8TextWithByteOrderMark, false, TestName = "Override content keeps a UTF-8 byte order mark and line endings")
        |]

    /// Reads the payload back with the check Save uses, which decompresses only text files and compares both hashes and Size
    /// with the FileVersion. The supplied bytes are hashed separately so the FileVersion can't agree only with itself.
    [<TestCaseSource("Contents")>]
    member _.OverrideContentIsStoredExactlyAsSupplied(path: string, supplied: byte array, expectedIsBinary: bool) =
        task {
            let! fileVersion, payload = PromotionSet.prepareOverrideContent (RelativePath path) supplied

            use suppliedStream = new MemoryStream(supplied)
            let! suppliedSha256, suppliedBlake3 = computeHashesForFile suppliedStream (RelativePath path)

            Assert.That(fileVersion.RelativePath, Is.EqualTo(RelativePath path))
            Assert.That(fileVersion.IsBinary, Is.EqualTo expectedIsBinary)
            Assert.That(fileVersion.Size, Is.EqualTo supplied.LongLength)
            Assert.That(fileVersion.Sha256Hash, Is.EqualTo suppliedSha256)
            Assert.That(fileVersion.Blake3Hash, Is.EqualTo suppliedBlake3)

            use payloadStream = new MemoryStream(payload: byte array)
            let! validation = DirectoryVersion.validateWholeFileStream fileVersion payloadStream (Stopwatch.StartNew())

            match validation with
            | DirectoryVersion.Valid _ -> ()
            | other -> Assert.Fail($"The stored payload does not read back as the supplied bytes: %A{other}")
        }
