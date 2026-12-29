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

/// Invalid bytes can reach the model as replacement characters or be silently decoded as UTF-16.
/// A reader can discard the BOM before comparing Branches, or a proposal can undo its removal.
[<Parallelizable(ParallelScope.All)>]
type PromotionSetModelEncodingTests() =

    /// Reject invalid input even after a UTF-8 BOM or when a reader could recognize another encoding.
    [<TestCase("636166E9")>]
    [<TestCase("EFBBBF61C3")>]
    [<TestCase("FFFE6100")>]
    [<TestCase("0000FEFF00000061")>]
    member _.UnsupportedInputRequiresOverride(hex: string) =
        task {
            use stream = new MemoryStream(Convert.FromHexString hex)
            let! result = PromotionSet.readModelText stream

            match result with
            | Error reason -> Assert.That(reason.Message, Does.Contain("override content"))
            | Ok _ -> Assert.Fail("The model would receive unsupported text.")
        }

    /// A missing version has no vote. For two additions keep either BOM, otherwise follow the change from base.
    [<TestCase(-1, 0, 1, true)>]
    [<TestCase(-1, 1, 0, true)>]
    [<TestCase(-1, 0, 0, false)>]
    [<TestCase(0, 0, 1, true)>]
    [<TestCase(0, 1, 0, true)>]
    [<TestCase(1, 1, 0, false)>]
    [<TestCase(1, 0, 1, false)>]
    [<TestCase(1, 0, 0, false)>]
    [<TestCase(1, 1, 1, true)>]
    [<TestCase(1, -1, 1, true)>]
    [<TestCase(0, 1, -1, true)>]
    member _.ProposalFollowsBomChange(original: int, ours: int, theirs: int, expected: bool) =
        task {
            let text = "café\r\n"
            let bytes = Encoding.UTF8.GetBytes text
            let marked = Array.append [| 0xEFuy; 0xBBuy; 0xBFuy |] bytes

            /// Check the exact text passed to the model before encoding its answer.
            let read flag =
                task {
                    if flag < 0 then
                        return Option.None
                    else
                        use stream = new MemoryStream(if flag = 1 then marked else bytes)
                        let! result = PromotionSet.readModelText stream

                        match result with
                        | Ok (content, bom) ->
                            Assert.That(content, Is.EqualTo text)
                            return Some bom
                        | Error reason -> return failwith reason.Message
                }

            let! baseBom = read original
            let! oursBom = read ours
            let! theirsBom = read theirs
            let expectedBytes = if expected then marked else bytes

            for proposal in [ text; "\uFEFF" + text ] do
                let actual = PromotionSet.encodeModelText baseBom oursBom theirsBom proposal
                Assert.That(actual, Is.EqualTo<byte> expectedBytes)
        }
