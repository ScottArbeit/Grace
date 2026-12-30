namespace Grace.Server.Tests

open Grace.Actors.Services
open Grace.Actors.Extensions
open Grace.Server
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic

module DiffActor = ActorProxy.Diff

module DiffActorImplementation = Grace.Actors.Diff

/// Covers diff Actor behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type DiffActorTests() =

    let first = Guid.Parse("15b50c95-7306-4ecb-9850-a0a5dc7419cf")
    let second = Guid.Parse("1e7b6f83-4715-42f8-ba0b-9b0262356f08")

    /// Builds one synthetic snapshot with identical file bytes at each supplied spelling.
    let snapshot id paths =
        let files = List<FileVersion>()

        for path in paths do
            files.Add(FileVersion.CreateWithHashes path (String.replicate 64 "a") (String.replicate 64 "b") String.Empty true 3L)

        let root = DirectoryVersion.CreateWithHashes id Guid.Empty Guid.Empty Guid.Empty "." "root" "tree" (List()) files (3L * int64 files.Count)
        let index = ServerGraceIndex()
        index.Add(root.RelativePath, root)
        index

    /// Neither input may contain competing spellings, even when the files have identical content.
    [<TestCase("Foo.fs", "foo.fs", true)>]
    [<TestCase("foo.fs", "Foo.fs", false)>]
    [<TestCase("Src\\É.fs", "src/é.fs", true)>]
    [<TestCase("same.fs", "same.fs", false)>]
    member _.DiffRejectsAmbiguousSnapshot(left: string, right: string, newer: bool) =
        let ambiguous = snapshot first [ left; right ]
        let valid = snapshot second [ left ]
        let before, after = if newer then valid, ambiguous else ambiguous, valid

        task {
            let! error =
                Assert.ThrowsAsync<InvalidOperationException>(fun () -> DiffActorImplementation.scanForDifferences after before :> System.Threading.Tasks.Task)

            Assert.That(error.Message, Does.Contain("colliding"))
        }

    /// A directory competes with both file and directory siblings, including an empty directory.
    [<TestCase(true); TestCase(false)>]
    member _.DiffRejectsDirectoryCollision(fileSibling: bool) =
        let after = snapshot second (if fileSibling then [ "src" ] else [])

        for name in (if fileSibling then [ "Src" ] else [ "Src"; "src" ]) do
            let child = DirectoryVersion.CreateWithHashes (Guid.NewGuid()) Guid.Empty Guid.Empty Guid.Empty name "child" "tree" (List()) (List()) 0L
            after["."].Directories.Add(child.DirectoryVersionId)
            after.Add(name, child)

        task {
            let! error =
                Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                    DiffActorImplementation.scanForDifferences after (snapshot first []) :> System.Threading.Tasks.Task)

            Assert.That(error.Message, Does.Contain("colliding"))
        }

    /// Model a caller applying Diff results. This exercises the plan, without using actor storage or a real filesystem.
    [<TestCase(true); TestCase(false)>]
    member _.DiffModelRefusesCollisionBeforeApplyingChanges(caseSensitive: bool) =
        task {
            let disk =
                Dictionary<string, byte array>(
                    if caseSensitive then
                        StringComparer.Ordinal
                    else
                        StringComparer.OrdinalIgnoreCase
                )

            disk.Add("Foo.fs", [| 1uy |])
            let before = snapshot first [ "Foo.fs" ]
            let after = snapshot second [ "other.fs"; "Foo.fs"; "foo.fs" ]
            let mutable stored = before

            try
                let! changes = DiffActorImplementation.scanForDifferences after before
                stored <- after

                for change in changes do
                    disk[change.RelativePath] <- [| 2uy |]
            with :? InvalidOperationException as error ->
                Assert.That(error.Message, Does.Contain("colliding"))

            Assert.That(stored, Is.SameAs(before))
            Assert.That(disk.Keys, Is.EquivalentTo([ "Foo.fs" ]))
            Assert.That(disk["Foo.fs"], Is.EqualTo([| 1uy |]))
        }

    /// Ordinal comparison does not combine composed and decomposed Unicode or expand sharp s.
    [<TestCase("é.fs", "e\u0301.fs"); TestCase("straße.fs", "STRASSE.fs")>]
    member _.DiffKeepsDistinctUnicodePaths(left: string, right: string) =
        task {
            let! changes = DiffActorImplementation.scanForDifferences (snapshot second [ left; right ]) (snapshot first [])
            Assert.That(changes |> Seq.map (fun change -> change.RelativePath), Is.EquivalentTo([ left; right ]))
        }

    /// Apply Diff's exact removals before additions on two in-memory filesystems. A late delete would erase the new name on Windows.
    [<TestCase(true); TestCase(false)>]
    member _.DiffPreservesRenameSpellingAndBytes(caseSensitive: bool) =
        task {
            let disk =
                Dictionary<string, byte array>(
                    if caseSensitive then
                        StringComparer.Ordinal
                    else
                        StringComparer.OrdinalIgnoreCase
                )

            disk.Add("Foo.fs", [| 0uy; 255uy; 1uy |])
            disk.Add("other.fs", [| 42uy |])
            let before = snapshot first [ "Foo.fs"; "other.fs" ]
            let after = snapshot second [ "foo.fs"; "other.fs" ]
            let! changes = DiffActorImplementation.scanForDifferences after before

            let removed =
                changes
                |> Seq.find (fun change -> change.DifferenceType = DifferenceType.Delete)

            let added = changes |> Seq.find (fun change -> change.DifferenceType = DifferenceType.Add)
            Assert.That(changes, Has.Count.EqualTo(2))
            Assert.That(removed.RelativePath, Is.EqualTo("Foo.fs"))
            Assert.That(added.RelativePath, Is.EqualTo("foo.fs"))
            let bytes = disk[removed.RelativePath]
            disk.Remove(removed.RelativePath) |> ignore
            disk.Add(added.RelativePath, bytes)
            Assert.That(disk.Keys, Is.EquivalentTo([ "foo.fs"; "other.fs" ]))
            Assert.That(disk["foo.fs"], Is.EqualTo([| 0uy; 255uy; 1uy |]))
            Assert.That(disk["other.fs"], Is.EqualTo([| 42uy |]))
        }

    /// Verifies that get Primary Key Uses Blob Safe Compact Sorted Directory Version Ids.
    [<Test>]
    member _.GetPrimaryKeyUsesBlobSafeCompactSortedDirectoryVersionIds() =
        let primaryKey = DiffActor.GetPrimaryKey second first

        Assert.That(primaryKey, Is.EqualTo($"{first:N}{second:N}"))
        Assert.That(primaryKey, Does.Not.Contain("*"))
        Assert.That(primaryKey, Does.Not.Contain("-"))

    /// Verifies that parse Primary Key Accepts Compact Directory Version Ids.
    [<Test>]
    member _.ParsePrimaryKeyAcceptsCompactDirectoryVersionIds() =
        let directoryVersionId1, directoryVersionId2 = DiffActor.ParsePrimaryKey $"{first:N}{second:N}"

        Assert.That(directoryVersionId1, Is.EqualTo(first))
        Assert.That(directoryVersionId2, Is.EqualTo(second))

    /// Verifies that parse Primary Key Accepts Legacy Reminder Directory Version Ids.
    [<Test>]
    member _.ParsePrimaryKeyAcceptsLegacyReminderDirectoryVersionIds() =
        let directoryVersionId1, directoryVersionId2 = DiffActor.ParsePrimaryKey $"{first:D}*{second:D}"

        Assert.That(directoryVersionId1, Is.EqualTo(first))
        Assert.That(directoryVersionId2, Is.EqualTo(second))

    /// Verifies that try Parse Primary Key Rejects Malformed Diff Reminder Keys.
    [<Test>]
    member _.TryParsePrimaryKeyRejectsMalformedDiffReminderKeys() =
        Assert.That(DiffActor.TryParsePrimaryKey $"{first:N}*{second:N}", Is.EqualTo(None))
        Assert.That(DiffActor.TryParsePrimaryKey $"{first:D}{second:D}", Is.EqualTo(None))
        Assert.That(DiffActor.TryParsePrimaryKey "not-a-diff-key", Is.EqualTo(None))

    /// Verifies that diff Blob Storage Uses Blob Safe Name And Retains Legacy Cleanup Candidate.
    [<Test>]
    member _.DiffBlobStorageUsesBlobSafeNameAndRetainsLegacyCleanupCandidate() =
        let grainId = GrainId.Parse($"diffactor/{first:N}{second:N}")

        let candidates = DiffBlobGrainStorage.candidateBlobNames "Diff" grainId

        Assert.That(candidates[0], Does.StartWith("Diff-"))
        Assert.That(candidates[0], Does.EndWith(".json"))
        Assert.That(candidates[0], Does.Not.Contain("/"))
        Assert.That(candidates[1], Is.EqualTo($"Diff-diffactor/{first:N}{second:N}.json"))

    /// Verifies that diff Blob Storage Keeps Hashed Read Etag Only For Hashed Writes.
    [<Test>]
    member _.DiffBlobStorageKeepsHashedReadEtagOnlyForHashedWrites() =
        let grainId = GrainId.Parse($"diffactor/{first:N}{second:N}")
        let hashedName = DiffBlobGrainStorage.safeBlobName "Diff" grainId
        let legacyName = DiffBlobGrainStorage.legacyBlobName "Diff" grainId

        Assert.That(DiffBlobGrainStorage.etagForWriteTarget hashedName hashedName "\"hashed-etag\"", Is.EqualTo("\"hashed-etag\""))

        Assert.That(DiffBlobGrainStorage.etagForWriteTarget legacyName hashedName "\"legacy-etag\"", Is.Null)

    /// Verifies that scan For Differences Treats Same Sha256 Different Blake3 File As Change.
    [<Test>]
    member _.ScanForDifferencesTreatsSameSha256DifferentBlake3FileAsChange() =
        task {
            let repositoryId = Guid.Parse("62a0b8ef-f3a8-4a99-acb9-9c24c5a2c202")
            let relativePath = RelativePath "/src/same-sha.txt"
            let sharedSha256 = Sha256Hash "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            let olderBlake3 = Blake3Hash "1111111111111111111111111111111111111111111111111111111111111111"
            let newerBlake3 = Blake3Hash "2222222222222222222222222222222222222222222222222222222222222222"

            let olderFile = FileVersion.CreateWithHashes relativePath sharedSha256 olderBlake3 String.Empty false 12L
            let newerFile = FileVersion.CreateWithHashes relativePath sharedSha256 newerBlake3 String.Empty false 12L

            let olderDirectory =
                DirectoryVersion.CreateWithHashes
                    first
                    Guid.Empty
                    Guid.Empty
                    repositoryId
                    "/src/"
                    (Sha256Hash "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")
                    (Blake3Hash "3333333333333333333333333333333333333333333333333333333333333333")
                    (List<DirectoryVersionId>())
                    (List<FileVersion>([ olderFile ]))
                    olderFile.Size

            let newerDirectory =
                DirectoryVersion.CreateWithHashes
                    second
                    Guid.Empty
                    Guid.Empty
                    repositoryId
                    "/src/"
                    (Sha256Hash "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")
                    (Blake3Hash "4444444444444444444444444444444444444444444444444444444444444444")
                    (List<DirectoryVersionId>())
                    (List<FileVersion>([ newerFile ]))
                    newerFile.Size

            let olderIndex = ServerGraceIndex()
            olderIndex.Add(olderDirectory.RelativePath, olderDirectory)

            let newerIndex = ServerGraceIndex()
            newerIndex.Add(newerDirectory.RelativePath, newerDirectory)

            let! differences = DiffActorImplementation.scanForDifferences newerIndex olderIndex

            Assert.That(differences, Has.Count.EqualTo(2))

            Assert.That(
                differences,
                Has
                    .Exactly(1)
                    .Matches<FileSystemDifference>(fun difference ->
                        difference.FileSystemEntryType = FileSystemEntryType.File
                        && difference.DifferenceType = DifferenceType.Change
                        && difference.RelativePath = relativePath)
            )
        }

    /// Verifies that each hash keeps its own file's date, older version first, whichever version is passed first.
    [<TestCase(false); TestCase(true)>]
    member _.FileDiffPairsEachHashWithItsOwnDateInEitherOrder(newerFirst: bool) =
        /// Creates one version of the same file with its own hash and date.
        let createFile (sha256Hash: string) createdAt =
            let file =
                FileVersion.CreateWithHashes
                    (RelativePath "readme.txt")
                    (Sha256Hash sha256Hash)
                    (Grace.Shared.ContentAddress.computeBlake3Hex (Text.Encoding.UTF8.GetBytes sha256Hash))
                    String.Empty
                    false
                    12L

            file.CreatedAt <- createdAt
            file

        // The files' dates differ from the DirectoryVersions' dates, so using the wrong kind of date fails too.
        let olderFileDate = Instant.FromUtc(2026, 1, 1, 0, 0)
        let olderRootDate = Instant.FromUtc(2026, 1, 2, 0, 0)
        let newerFileDate = Instant.FromUtc(2026, 1, 3, 0, 0)
        let newerRootDate = Instant.FromUtc(2026, 1, 4, 0, 0)
        let olderFile = createFile "older-hash" olderFileDate
        let newerFile = createFile "newer-hash" newerFileDate

        /// Use ordinary text so the comparison exercises the same ordering as the actor.
        let create root1 file1 root2 file2 =
            let read _ = Threading.Tasks.Task.FromResult(new IO.MemoryStream() :> IO.Stream)
            (Grace.Shared.Diff.compareFileVersions read root1 file1 root2 file2).GetAwaiter().GetResult()

        let fileDiff =
            if newerFirst then
                create newerRootDate newerFile olderRootDate olderFile
            else
                create olderRootDate olderFile newerRootDate newerFile

        Assert.That(
            [|
                struct (fileDiff.FileSha1, fileDiff.CreatedAt1)
                struct (fileDiff.FileSha2, fileDiff.CreatedAt2)
            |],
            Is.EqualTo(
                [|
                    struct (Sha256Hash "older-hash", olderFileDate)
                    struct (Sha256Hash "newer-hash", newerFileDate)
                |]
            )
        )
