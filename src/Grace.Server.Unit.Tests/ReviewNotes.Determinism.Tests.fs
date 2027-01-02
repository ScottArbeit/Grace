namespace Grace.Server.Tests

open Grace.Shared
open Grace.Shared.ReviewNotes
open Grace.Types.Review
open Grace.Types.Common
open NUnit.Framework
open System

/// Covers review Notes Determinism behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ReviewNotesDeterminism() =
    let evidenceSummary path = { RelativePath = path; StartLine = 1; EndLine = 2; Score = 1.0; Reasons = [] }

    /// Verifies that chaptering Is Deterministic Across Ordering.
    [<Test>]
    member _.ChapteringIsDeterministicAcrossOrdering() =
        let paths = [ "src/App.fs"; "docs/readme.md"; "src/Utils.fs"; "docs/guide.md" ]

        let shuffled = [ "docs/guide.md"; "src/Utils.fs"; "docs/readme.md"; "src/App.fs" ]

        let evidence = paths |> List.map evidenceSummary

        let first = buildChapters paths evidence
        let second = buildChapters shuffled evidence

        let matches = first = second
        Assert.That(matches, Is.True)

    /// Verifies that chapters Use Top Level Path Segment.
    [<Test>]
    member _.ChaptersUseTopLevelPathSegment() =
        let paths = [ "README.md"; "src/App.fs"; "src/Utils.fs"; "docs/guide.md" ]

        let evidence = paths |> List.map evidenceSummary

        let chapters = buildChapters paths evidence

        let readmeChapter = chapters |> List.find (fun chapter -> chapter.Title = "README.md")

        let srcChapter = chapters |> List.find (fun chapter -> chapter.Title = "src")

        let docsChapter = chapters |> List.find (fun chapter -> chapter.Title = "docs")

        let readmeMatch = readmeChapter.Paths = [ "README.md" ]
        let srcMatch = srcChapter.Paths = [ "src/App.fs"; "src/Utils.fs" ]
        let docsMatch = docsChapter.Paths = [ "docs/guide.md" ]

        Assert.That(readmeMatch, Is.True)
        Assert.That(srcMatch, Is.True)
        Assert.That(docsMatch, Is.True)

    /// Verifies that chapter Ids Stay Stable When Evidence Ordering Changes.
    [<Test>]
    member _.ChapterIdsStayStableWhenEvidenceOrderingChanges() =
        let paths = [ "src/App.fs"; "docs/readme.md" ]
        let evidenceOne = paths |> List.map evidenceSummary

        let evidenceTwo = [ "docs/readme.md"; "src/App.fs" ] |> List.map evidenceSummary

        let chapterIdsFirst = buildChapters paths evidenceOne |> List.map (fun chapter -> chapter.ChapterId)

        let chapterIdsSecond = buildChapters paths evidenceTwo |> List.map (fun chapter -> chapter.ChapterId)

        let idsMatch = chapterIdsFirst = chapterIdsSecond
        Assert.That(idsMatch, Is.True)
