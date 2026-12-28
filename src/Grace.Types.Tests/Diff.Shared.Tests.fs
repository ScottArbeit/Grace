namespace Grace.Types.Tests

open DiffPlex.DiffBuilder.Model
open Grace.Shared
open NUnit.Framework
open System
open System.IO
open System.Text
open System.Text.Json

/// Checks the JSON Grace reads and writes for DiffPlex rows and their individual words.
type DiffPieceJsonTests() =
    /// An omitted Type means Unchanged, while an explicit imaginary row represents a gap in a pane.
    [<Test>]
    member _.ReadsOmittedAndExplicitTypesInRowsAndSubPieces() =
        let json =
            """[
                {"Text":"context","Position":4,"SubPieces":[]},
                {"Type":"imaginary","SubPieces":[]},
                {"Type":"modified","Text":"old word","Position":5,"SubPieces":[
                    {"Text":"old "},{"Type":"deleted","Text":"word"},{"Type":"imaginary"}
                ]}
            ]"""

        let rows = Utilities.deserialize<DiffPiece []> json
        Assert.That(rows[0].Type, Is.EqualTo(ChangeType.Unchanged))
        Assert.That(rows[0].Text, Is.EqualTo("context"))
        Assert.That(rows[0].Position.Value, Is.EqualTo(4))
        Assert.That(rows[1].Type, Is.EqualTo(ChangeType.Imaginary))
        Assert.That(rows[1].Text, Is.Null)
        Assert.That(rows[1].Position.HasValue, Is.False)
        Assert.That(rows[2].Type, Is.EqualTo(ChangeType.Modified))
        let words = rows[2].SubPieces
        Assert.That(words.Count, Is.EqualTo(3))
        Assert.That(words[0].Type, Is.EqualTo(ChangeType.Unchanged))
        Assert.That(words[0].Text, Is.EqualTo("old "))
        Assert.That(words[1].Type, Is.EqualTo(ChangeType.Deleted))
        Assert.That(words[2].Type, Is.EqualTo(ChangeType.Imaginary))

        use written = JsonDocument.Parse(JsonSerializer.Serialize(rows, Constants.JsonSerializerOptions))
        let root = written.RootElement
        Assert.That(fst (root[ 0 ].TryGetProperty("Type")), Is.False)
        Assert.That(root[ 1 ].GetProperty("Type").GetString(), Is.EqualTo("imaginary"))
        let writtenWords = root[ 2 ].GetProperty("SubPieces")
        Assert.That(fst (writtenWords[ 0 ].TryGetProperty("Type")), Is.False)

/// Checks the sections Grace builds for the inline diff and both side-by-side panes.
type DiffContextTests() =
    /// Compare two 15-line files with no trailing newline. Each example specifies every visible line in each section.
    let checkSections changedLines expectedSections =
        /// Give each line a unique label so a missing, repeated or misplaced line is visible.
        let original number = $"line {number}"

        /// Replace only the numbered lines in this example.
        let revised number =
            if List.contains number changedLines then
                $"edited {number}"
            else
                original number

        /// Build the text in memory without reading any files.
        let fileText label =
            let text = [ 1..15 ] |> List.map label |> String.concat "\n"
            new MemoryStream(Encoding.UTF8.GetBytes(text))

        let diff =
            (Diff.diffTwoFiles (fileText original) (fileText revised))
                .GetAwaiter()
                .GetResult()

        /// Show the full rows in failure messages so a missing line can be identified in each pane.
        let checkPane name (sections: seq<DiffPiece []>) (expected: (ChangeType * string) list list) =
            let actual =
                sections
                |> Seq.map (fun section ->
                    [
                        for line in section -> line.Type, line.Text
                    ])
                |> Seq.toList

            Assert.That(actual, Is.EqualTo(expected), $"%s{name} expected %A{expected} but got %A{actual}")

        /// A replacement occupies two inline rows and one row in each side-by-side pane.
        let inlineRows number =
            if List.contains number changedLines then
                [
                    ChangeType.Deleted, original number
                    ChangeType.Inserted, revised number
                ]
            else
                [
                    ChangeType.Unchanged, original number
                ]

        /// Both panes mark replacements as modified and show their own version of the text.
        let paneRows label =
            expectedSections
            |> List.map (
                List.map (fun number ->
                    let kind =
                        if List.contains number changedLines then
                            ChangeType.Modified
                        else
                            ChangeType.Unchanged

                    kind, label number)
            )

        let expectedInline =
            expectedSections
            |> List.map (List.collect inlineRows)

        Assert.Multiple(
            Action (fun () ->
                checkPane "Inline" diff.InlineDiff expectedInline
                checkPane "Old" diff.SideBySideOld (paneRows original)
                checkPane "New" diff.SideBySideNew (paneRows revised))
        )

    /// Line 11 belongs between the two replacements in one section.
    [<Test>]
    member _.KeepsOneUnchangedLineBetweenChanges() = checkSections [ 10; 12 ] [ [ 8..14 ] ]

    /// The first few lines have at most two preceding lines available for context.
    [<TestCase(1, 1); TestCase(2, 1); TestCase(3, 1); TestCase(4, 2)>]
    member _.KeepsAvailableContextNearStartOfFile(changedLine: int, firstLine: int) =
        checkSections [ changedLine ] [
            [ firstLine .. changedLine + 2 ]
        ]

    /// Exactly two unchanged lines end one section and introduce the next.
    [<Test>]
    member _.TwoUnchangedLinesSeparateSections() =
        checkSections [ 4; 7 ] [
            [ 2..6 ]
            [ 5..9 ]
        ]

    /// A longer gap omits lines beyond the context of either section.
    [<Test>]
    member _.DistantChangesShowOnlyNearbyContext() =
        checkSections [ 4; 12 ] [
            [ 2..6 ]
            [ 10..14 ]
        ]

    /// A final replacement has no following line to close the section.
    [<Test>]
    member _.KeepsChangeOnLastLine() = checkSections [ 15 ] [ [ 13..15 ] ]
