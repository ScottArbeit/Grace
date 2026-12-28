namespace Grace.Shared

open DiffPlex
open DiffPlex.Chunkers
open DiffPlex.DiffBuilder.Model
open Grace.Shared
open Grace.Types
open Grace.Types.Common
open Grace.Shared.Utilities
open NodaTime
open System
open System.Collections.Generic
open System.IO
open System.Linq
open System.Text
open System.Threading.Tasks
open System.IO.Compression

/// Contains diff helpers.
module Diff =

    let lineChunker = Chunkers.LineChunker()
    let wordChunker = Chunkers.WordChunker()

    /// Keep up to two unchanged lines on each side of a section. A single unchanged line joins two changes.
    let processDiffModel (diffLines: List<DiffPiece>) (includeImaginary: bool) =
        let mutable unchangedCount = 0
        let diffList = List<DiffPiece>()
        let diffSections = List<DiffPiece []>()

        for i = 0 to diffLines.Count - 1 do
            let diffLine = diffLines[i]

            if diffLine.Type = ChangeType.Unchanged then
                unchangedCount <- unchangedCount + 1

                if diffList.Count > 0 then
                    diffList.Add(diffLine)

                    if unchangedCount = 2 then
                        diffSections.Add(diffList.ToArray())
                        diffList.Clear()
            elif diffLine.Type = ChangeType.Deleted
                 || diffLine.Type = ChangeType.Inserted
                 || diffLine.Type = ChangeType.Modified
                 || (diffLine.Type = ChangeType.Imaginary
                     && includeImaginary) then
                if diffList.Count = 0 then
                    // The previous section's trailing lines can also introduce this section.
                    for j = i - min 2 unchangedCount to i - 1 do
                        diffList.Add(diffLines[j])

                unchangedCount <- 0
                diffList.Add(diffLine)
            else
                unchangedCount <- 0

        if diffList.Count > 0 then diffSections.Add(diffList.ToArray())

        diffSections

    /// Generates the inline and side-by-side diffs for two files.
    ///
    /// NOTE: The input streams are expected to be uncompressed.
    let diffTwoFiles (fileStream1: Stream) (fileStream2: Stream) =
        task {
            use textReader1 = new StreamReader(fileStream1)
            let! fileContents1 = textReader1.ReadToEndAsync()
            do! fileStream1.DisposeAsync()

            use textReader2 = new StreamReader(fileStream2)
            let! fileContents2 = textReader2.ReadToEndAsync()
            do! fileStream2.DisposeAsync()

            let inlineDiff = DiffPlex.DiffBuilder.InlineDiffBuilder(Differ.Instance)

            let inlineDiffPaneModel =
                inlineDiff.BuildDiffModel(fileContents1, fileContents2, ignoreWhitespace = true, ignoreCase = false, chunker = lineChunker)

            let sideBySideDiff = DiffBuilder.SideBySideDiffBuilder(Differ.Instance, lineChunker, wordChunker)

            let sideBySideDiffModel = sideBySideDiff.BuildDiffModel(fileContents1, fileContents2, ignoreWhitespace = true, ignoreCase = false)

            let inlineDiffSections =
                if inlineDiffPaneModel.HasDifferences then
                    let diffLines = inlineDiffPaneModel.Lines
                    processDiffModel diffLines false
                else
                    List<DiffPiece []>()

            let sideBySideOldSections =
                if sideBySideDiffModel.OldText.HasDifferences then
                    let diffLines = sideBySideDiffModel.OldText.Lines
                    processDiffModel diffLines true
                else
                    List<DiffPiece []>()

            let sideBySideNewSections =
                if sideBySideDiffModel.NewText.HasDifferences then
                    let diffLines = sideBySideDiffModel.NewText.Lines
                    processDiffModel diffLines true
                else
                    List<DiffPiece []>()

            return {| InlineDiff = inlineDiffSections; SideBySideOld = sideBySideOldSections; SideBySideNew = sideBySideNewSections |}
        }
