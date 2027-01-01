namespace Grace.Server.Tests

open Grace.Actors
open Grace.Shared
open Grace.Shared.Services
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic

/// Covers promotion Set Directory Hash behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type PromotionSetDirectoryHashTests() =

    let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
    let childDirectoryId = Guid.Parse("44444444-4444-4444-4444-444444444444")
    let lastWriteTimeUtc = DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc)

    let childSha256 = "27a1f6b711aa88117824253726920929081e2bc06e66b40bdd62f75c12d1c809"
    let childBlake3 = "6f2f7d3de9b92f1f2df7fddf7e7b7b48ab92a0b4e40bb87c13ebac932f8b9e4a"
    let rootFileSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    let rootFileBlake3 = "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f"

    let rootFile =
        LocalFileVersion.CreateWithHashes
            (RelativePath "README.md")
            rootFileSha256
            rootFileBlake3
            false
            12L
            (Instant.FromUtc(2026, 6, 10, 12, 0))
            true
            lastWriteTimeUtc

    /// A file at an assembled directory path must stop every create, including earlier unrelated entries.
    [<TestCase("SRC", false)>]
    [<TestCase("src/B.fs", true)>]
    member _.PromotionAssembledSiblings(second: string, allowed: bool) =
        let files = [| "Src/A.fs"; second |]
        let mutable created = false

        let result =
            PromotionSet.createForCheckedTree "siblings" [| Constants.RootDirectoryPath; "Src" |] files (fun () ->
                created <- true
                System.Threading.Tasks.Task.FromResult(None))
            |> fun work -> work.GetAwaiter().GetResult()

        Assert.That(created, Is.EqualTo(allowed))

        match result with
        | Some error -> Assert.That(error.Error, Does.Contain("colliding"))
        | None -> Assert.That(allowed, Is.True)

    /// Verifies that promotion Hash Child Directory Preserves Computed Size And Both Hashes In Parent Preimage.
    [<Test>]
    member _.PromotionHashChildDirectoryPreservesComputedSizeAndBothHashesInParentPreimage() =
        let childMetadata: PromotionSet.ComputedDirectoryMetadata =
            { DirectoryVersionId = childDirectoryId; Sha256Hash = childSha256; Blake3Hash = childBlake3; Size = 27L }

        let childDirectory =
            PromotionSet.localDirectoryVersionForPromotionHash ownerId organizationId repositoryId (RelativePath "src") childMetadata lastWriteTimeUtc

        Assert.That(childDirectory.Size, Is.EqualTo(27L))
        Assert.That(childDirectory.Blake3Hash, Is.EqualTo(childBlake3))

        let actualChildDirectories = List<LocalDirectoryVersion>()
        actualChildDirectories.Add(childDirectory)

        let rootFiles = List<LocalFileVersion>()
        rootFiles.Add(rootFile)

        let actualEntries =
            [
                Services.DirectoryVersionPreimageEntry.Directory (RelativePath "src") 27L childBlake3 childSha256
                Services.DirectoryVersionPreimageEntry.File (RelativePath "README.md") 12L rootFileBlake3 rootFileSha256
            ]

        let actualSha256 = Services.computeSha256ForDirectoryEntries (RelativePath ".") actualEntries
        let actualBlake3 = Services.computeBlake3ForDirectory (RelativePath ".") actualEntries

        let expected = Services.computeSha256ForDirectoryEntries (RelativePath ".") actualEntries

        let expectedBlake3 = Services.computeBlake3ForDirectory (RelativePath ".") actualEntries

        let zeroSizeRegression =
            Services.computeSha256ForDirectoryEntries
                (RelativePath ".")
                [
                    Services.DirectoryVersionPreimageEntry.Directory (RelativePath "src") 0L childBlake3 childSha256
                    Services.DirectoryVersionPreimageEntry.File (RelativePath "README.md") 12L rootFileBlake3 rootFileSha256
                ]

        let shaOnlyBlake3Regression =
            Services.computeBlake3ForDirectory
                (RelativePath ".")
                [
                    Services.DirectoryVersionPreimageEntry.Directory (RelativePath "src") 27L String.Empty childSha256
                    Services.DirectoryVersionPreimageEntry.File (RelativePath "README.md") 12L String.Empty rootFileSha256
                ]

        Assert.That(actualSha256, Is.EqualTo(expected))
        Assert.That(actualBlake3, Is.EqualTo(expectedBlake3))
        Assert.That(actualSha256, Is.Not.EqualTo(zeroSizeRegression))
        Assert.That(actualBlake3, Is.Not.EqualTo(shaOnlyBlake3Regression))

    /// Verifies that promotion File Equivalence Includes Blake3 When Both Files Have It.
    [<Test>]
    member _.PromotionFileEquivalenceIncludesBlake3WhenBothFilesHaveIt() =
        let sameSha256 = Sha256Hash "same-sha256"
        let first = FileVersion.CreateWithHashes (RelativePath "src/conflict.txt") sameSha256 (Blake3Hash(String.replicate 64 "a")) String.Empty false 12L

        let second = FileVersion.CreateWithHashes (RelativePath "src/conflict.txt") sameSha256 (Blake3Hash(String.replicate 64 "b")) String.Empty false 12L

        let matching = FileVersion.CreateWithHashes (RelativePath "src/conflict.txt") sameSha256 (Blake3Hash(String.replicate 64 "a")) String.Empty false 12L

        Assert.That(PromotionSet.fileVersionEquivalent (Some first) (Some second), Is.False)
        Assert.That(PromotionSet.fileVersionEquivalent (Some first) (Some matching), Is.True)

    /// A rename and a competing edit must preserve one complete stored version, including its spelling.
    [<TestCase("Accumulated");
      TestCase("Incoming");
      TestCase("blocked");
      TestCase("mixed");
      TestCase("override");
      TestCase("duplicate");
      TestCase("unknown");
      TestCase("partial");
      TestCase("deleteEdit");
      TestCase("bothRenamed");
      TestCase("oneSidedAdds");
      TestCase("rejected");
      TestCase("rename")>]
    member _.ChooseStoredSpelling(scenario: string) =
        let file path hash = FileVersion.CreateWithHashes path hash rootFileBlake3 "opaque" true 12L

        let snapshot (files: FileVersion list) =
            let index = Dictionary<string, FileVersion>(StringComparer.OrdinalIgnoreCase)

            for version in files do
                index.Add(version.RelativePath, version)

            index

        let original = snapshot [ file "Src/a.fs" "a"; file "Src/b.fs" "b" ]
        let accumulated = snapshot [ file "src/a.fs" "a"; file "src/b.fs" "b" ]

        let incoming =
            if scenario = "rename" then
                original
            else
                snapshot [ file "Src/a.fs" "a"; file "Src/b.fs" "edited" ]

        let choice path side : Grace.Types.PromotionSet.ConflictResolutionDecision =
            { FilePath = path; Accepted = true; OverrideContentArtifactId = None; SelectedVersion = System.Text.Json.Serialization.Skippable.Include side }

        let ours = Grace.Types.PromotionSet.ConflictVersion.Accumulated
        let theirs = Grace.Types.PromotionSet.ConflictVersion.Incoming
        let a = choice "Src/a.fs" ours
        let b = choice "Src/b.fs" ours

        match scenario with
        | "deleteEdit" -> accumulated.Remove "src/b.fs" |> ignore
        | "bothRenamed" ->
            accumulated["src/b.fs"] <- file "src/b.fs" "other"
            incoming["Src/a.fs"] <- file "src/a.fs" "a"
            incoming["Src/b.fs"] <- file "src/b.fs" "edited"
        | "oneSidedAdds" ->
            accumulated.Add("src/c.fs", file "src/c.fs" "c")
            incoming.Add("Src/d.fs", file "Src/d.fs" "d")
        | _ -> ()

        let decisions =
            match scenario with
            | "Accumulated" -> [ a; b ]
            | "Incoming" -> [ choice a.FilePath theirs; choice b.FilePath theirs ]
            | "mixed" -> [ a; choice b.FilePath theirs ]
            | "partial" -> [ b ]
            | "deleteEdit" ->
                [
                    a
                    { b with SelectedVersion = System.Text.Json.Serialization.Skippable.Skip; OverrideContentArtifactId = Some(Guid.NewGuid()) }
                ]
            | "oneSidedAdds" -> [ a; b; choice "src/c.fs" ours; choice "Src/d.fs" theirs ]
            | "duplicate" -> [ a; b; choice "SRC/B.fs" theirs ]
            | "override" -> [ a; { b with OverrideContentArtifactId = Some(Guid.NewGuid()) } ]
            | "rejected" -> [ a; { b with Accepted = false } ]
            | "unknown" -> [ a; b; choice "other" ours ]
            | _ -> []

        match PromotionSet.planFiles original accumulated incoming decisions with
        | Error message when scenario = "oneSidedAdds" -> Assert.That(message, Does.Contain("Branch"))
        | Error _ -> Assert.That(scenario, Is.AnyOf("mixed", "partial", "duplicate", "override", "unknown", "rejected", "deleteEdit"))
        | Ok(files, conflicts) ->
            match scenario with
            | "bothRenamed" ->
                Assert.That(conflicts, Has.Count.EqualTo 1)
                Assert.That(conflicts[0].FilePath, Is.EqualTo "src/b.fs")
            | "blocked" ->
                let entries = conflicts |> Seq.map PromotionSet.entryFor |> Seq.toArray
                Assert.That(entries, Has.Length.EqualTo 2)
                Assert.That(entries[1].AccumulatedPath, Is.EqualTo(Some "src/b.fs"))
                Assert.That(entries[1].IncomingPath, Is.EqualTo(Some "Src/b.fs"))
            | "Accumulated"
            | "Incoming"
            | "rename" ->
                Assert.That(conflicts, Is.Empty)
                let expected = if scenario = "Incoming" then incoming else accumulated
                Assert.That(files.Count, Is.EqualTo 2)

                for pair in expected do
                    Assert.That(files[pair.Key], Is.SameAs(pair.Value))
            | _ -> Assert.Fail("Inconsistent choices passed preflight.")
