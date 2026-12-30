namespace Grace.Shared

open Grace.Shared.Utilities
open Grace.Types.Annotation
open Grace.Types.Common
open System
open System.Collections.Generic
open System.Text

/// Contains annotation line core helpers.
module AnnotationLineCore =

    /// Represents annotation text error.
    type AnnotationTextError = InvalidUtf8 of Message: string

    /// Represents the visible text document contract.
    type VisibleTextDocument = { Text: string; Lines: string array }

    /// Represents the annotation history document contract.
    type AnnotationHistoryDocument = { SourceReference: AnnotationSourceReference; Path: RelativePath; Content: byte array }

    /// Represents effective history document.
    type EffectiveHistoryDocument =
        { Document: AnnotationHistoryDocument; BasedOnReferenceId: ReferenceId option; IsAuthorized: bool; BoundaryKind: string option }

    /// Represents the effective history traversal result contract.
    type EffectiveHistoryTraversalResult = { History: AnnotationHistoryDocument array; BoundaryKind: string option }

    /// Represents the annotation line source contract.
    type AnnotationLineSource = { SourceReferenceId: AnnotationSourceReferenceId; Path: RelativePath; LineNumber: int }

    /// Represents the annotation boundary state contract.
    type AnnotationBoundaryState = { BoundaryKind: string; SourceRows: AnnotationLineSource array }

    /// Represents annotation line state.
    type AnnotationLineState =
        | Resolved of AnnotationLineSource
        | Boundary of AnnotationBoundaryState

    /// Represents annotation line core result.
    type AnnotationLineCoreResult =
        { Lines: AnnotationLine array; Boundaries: AnnotationBoundary array; Spans: AnnotationSpan array; SourceRows: AnnotationSourceRow array }

    let private strictUtf8 = UTF8Encoding(false, true)

    /// Detects the UTF-8 byte-order mark so visible text can be normalized before line attribution.
    let private hasUtf8Bom (bytes: byte array) = bytes.Length >= 3 && bytes[0] = 0xEFuy && bytes[1] = 0xBBuy && bytes[2] = 0xBFuy

    /// Normalizes line endings.
    let private normalizeLineEndings (text: string) = text.Replace("\r\n", "\n").Replace('\r', '\n')

    /// Strictly decodes UTF-8 content, removes a leading BOM, and normalizes line endings for annotation tracing.
    let decodeVisibleText (content: byte array) =
        try
            let decoded = strictUtf8.GetString(content)

            let withoutBom =
                if hasUtf8Bom content && decoded.Length > 0 && decoded[0] = '\uFEFF' then
                    decoded.Substring(1)
                else
                    decoded

            let normalized = normalizeLineEndings withoutBom

            let lines =
                if normalized.Length = 0 then
                    Array.empty
                else
                    let split = normalized.Split('\n')

                    if normalized.EndsWith("\n", StringComparison.Ordinal) then
                        split[.. split.Length - 2]
                    else
                        split

            Ok { Text = normalized; Lines = lines }
        with :? DecoderFallbackException as ex ->
            Error(InvalidUtf8 ex.Message)

    /// Gets requested lines.
    let getRequestedLines (lineRange: AnnotationLineRange) (document: VisibleTextDocument) =
        let firstExistingLine = max lineRange.StartLine 1
        let lastExistingLine = min lineRange.EndLine document.Lines.Length

        [|
            for lineNumber in firstExistingLine..lastExistingLine do
                let index = lineNumber - 1

                { LineNumber = lineNumber; Text = document.Lines[index] }
        |]

    /// Walks effective branch history until a parent boundary, authorization boundary, loop, or traversal budget stops attribution.
    let traverseEffectiveBranchHistory targetReferenceId maxReferences (history: EffectiveHistoryDocument array) =
        let byReferenceId =
            history
            |> Array.map (fun entry -> entry.Document.SourceReference.ReferenceId, entry)
            |> Map.ofArray

        let chronological = ResizeArray<AnnotationHistoryDocument>()
        let mutable boundary = None
        let mutable currentReferenceId = Some targetReferenceId
        let mutable visited = Set.empty<ReferenceId>

        while Option.isNone boundary && currentReferenceId.IsSome do
            let referenceId = currentReferenceId.Value

            if visited.Contains referenceId then
                boundary <- Some "BasedOnLoopOrRepeatedLink"
            elif chronological.Count >= maxReferences then
                boundary <- Some "TraversalBudgetReached"
            else
                visited <- visited.Add referenceId

                match byReferenceId.TryFind referenceId with
                | None -> boundary <- Some "MissingParentReference"
                | Some entry when entry.BoundaryKind.IsSome -> boundary <- entry.BoundaryKind
                | Some entry when not entry.IsAuthorized -> boundary <- Some "UnauthorizedAncestor"
                | Some entry ->
                    chronological.Add entry.Document
                    currentReferenceId <- entry.BasedOnReferenceId

        { History = chronological.ToArray() |> Array.rev; BoundaryKind = boundary }

    /// Groups annotation line sources by source reference and path before checking contiguous spans.
    let private sourceKey (source: AnnotationLineSource) = source.SourceReferenceId, source.Path

    /// Groups boundary rows by boundary kind and source coordinates before checking contiguous spans.
    let private boundaryKey (boundary: AnnotationBoundaryState) =
        boundary.BoundaryKind,
        boundary.SourceRows
        |> Array.map (fun source -> source.SourceReferenceId, source.Path, source.LineNumber)
        |> Array.toList

    /// Determines whether two traced target lines can share one output span without losing source or boundary detail.
    let private canAppend previousState currentState previousTargetLine currentTargetLine =
        currentTargetLine = previousTargetLine + 1
        && match previousState, currentState with
           | Resolved previous, Resolved current ->
               sourceKey previous = sourceKey current
               && current.LineNumber = previous.LineNumber + 1
           | Boundary previous, Boundary current -> boundaryKey previous = boundaryKey current
           | _ -> false

    /// Creates the inclusive annotation line range used by lines, spans, and source rows.
    let private lineRange startLine endLine = { StartLine = startLine; EndLine = endLine }

    /// Creates the stable source-row identifier used inside one annotation response.
    let private sourceRowId index = $"source-row-{index}"

    /// Creates the stable span identifier used inside one annotation response.
    let private spanId index = $"span-{index}"

    /// Creates the stable boundary identifier used inside one annotation response.
    let private boundaryId index = $"boundary-{index}"

    /// Converts a reference type union case to the public filter name accepted by annotation requests.
    let private referenceTypeName (referenceType: ReferenceType) = getDiscriminatedUnionCaseName referenceType

    let private knownReferenceTypeNames = listCases<ReferenceType>() |> Set.ofArray

    /// Converts a reference type union case to the public filter name accepted by annotation requests.
    let private isKnownReferenceTypeName referenceTypeName = knownReferenceTypeNames.Contains referenceTypeName

    /// Applies the optional reference-type filter when selecting attribution sources.
    let private matchesReferenceTypeFilter (referenceTypeNames: Set<string>) (document: AnnotationHistoryDocument) =
        referenceTypeNames.Count = 0
        || (isKnownReferenceTypeName document.SourceReference.ReferenceType
            && referenceTypeNames.Contains document.SourceReference.ReferenceType)

    /// Validates source references.
    let private validateSourceReferences (history: AnnotationHistoryDocument array) =
        [
            for document in history do
                let sourceReference = document.SourceReference

                if String.IsNullOrWhiteSpace sourceReference.SourceReferenceId then
                    "SourceReference contains blank SourceReferenceId."

                if not (isKnownReferenceTypeName sourceReference.ReferenceType) then
                    $"SourceReference '{sourceReference.SourceReferenceId}' contains unknown ReferenceType '{sourceReference.ReferenceType}'."

            let duplicatedSourceReferenceIds =
                history
                |> Array.map (fun document -> document.SourceReference.SourceReferenceId)
                |> Array.filter (String.IsNullOrWhiteSpace >> not)
                |> Array.countBy id
                |> Array.choose (fun (sourceReferenceId, count) -> if count > 1 then Some sourceReferenceId else None)

            for sourceReferenceId in duplicatedSourceReferenceIds do
                $"SourceReferenceId '{sourceReferenceId}' appears more than once in annotation history."
        ]

    /// Adds a source row and returns the row identifier that spans or boundaries can reference.
    let private appendSourceRow (rows: ResizeArray<AnnotationSourceRow>) path sourceReferenceId sourceRange =
        let rowId = sourceRowId (rows.Count + 1)

        rows.Add({ SourceRowId = rowId; SourceReferenceId = sourceReferenceId; Path = path; LineRange = sourceRange })

        rowId

    /// Adds a source row and returns the row identifier that spans or boundaries can reference.
    let private appendSourceRowsForBoundary rows (boundary: AnnotationBoundaryState) =
        boundary.SourceRows
        |> Array.map (fun source -> appendSourceRow rows source.Path source.SourceReferenceId (lineRange source.LineNumber source.LineNumber))

    /// Coalesces per-line attribution states into contiguous target-line segments.
    let private segmentStates requestedLineRange states =
        let expectedLineCount = requestedLineRange.EndLine - requestedLineRange.StartLine + 1

        if expectedLineCount <> Array.length states then
            invalidArg (nameof states) "States must cover every requested line exactly once."

        if expectedLineCount = 0 then
            Array.empty
        else
            let segments = ResizeArray<int * int * AnnotationLineState>()
            let mutable segmentStart = requestedLineRange.StartLine
            let mutable segmentState = states[0]
            let mutable previousLine = requestedLineRange.StartLine
            let mutable previousState = states[0]

            for offset in 1 .. states.Length - 1 do
                let currentLine = requestedLineRange.StartLine + offset
                let currentState = states[offset]

                if canAppend previousState currentState previousLine currentLine then
                    previousLine <- currentLine
                    previousState <- currentState
                else
                    segments.Add(segmentStart, previousLine, segmentState)
                    segmentStart <- currentLine
                    segmentState <- currentState
                    previousLine <- currentLine
                    previousState <- currentState

            segments.Add(segmentStart, previousLine, segmentState)
            segments.ToArray()

    /// Builds components from segments.
    let private buildComponentsFromSegments lines segments =
        let sourceRows = ResizeArray<AnnotationSourceRow>()
        let boundaries = ResizeArray<AnnotationBoundary>()
        let spans = ResizeArray<AnnotationSpan>()

        for segmentStart, segmentEnd, state in segments do
            match state with
            | Resolved source ->
                let rowId =
                    appendSourceRow
                        sourceRows
                        source.Path
                        source.SourceReferenceId
                        (lineRange source.LineNumber (source.LineNumber + (segmentEnd - segmentStart)))

                spans.Add(
                    { SpanId = spanId (spans.Count + 1); BoundaryId = String.Empty; LineRange = lineRange segmentStart segmentEnd; SourceRowIds = [| rowId |] }
                )
            | Boundary boundary ->
                let rowIds = appendSourceRowsForBoundary sourceRows boundary
                let id = boundaryId (boundaries.Count + 1)

                boundaries.Add({ BoundaryId = id; LineRange = lineRange segmentStart segmentEnd; SourceRowIds = rowIds; BoundaryKind = boundary.BoundaryKind })

                spans.Add({ SpanId = spanId (spans.Count + 1); BoundaryId = id; LineRange = lineRange segmentStart segmentEnd; SourceRowIds = rowIds })

        { Lines = lines; Boundaries = boundaries.ToArray(); Spans = spans.ToArray(); SourceRows = sourceRows.ToArray() }

    /// Builds components.
    let buildComponents requestedLineRange lines states =
        let segments = segmentStates requestedLineRange states

        buildComponentsFromSegments lines segments

    let private missingTargetLine = { BoundaryKind = "TargetLineMissing"; SourceRows = Array.empty }

    let private shiftedAlignmentBudgetExceeded = { BoundaryKind = "ShiftedAlignmentBudgetExceeded"; SourceRows = Array.empty }

    /// Builds a boundary state that preserves the source row where history traversal stopped.
    let private traversalBoundaryReached boundaryKind source = { BoundaryKind = boundaryKind; SourceRows = [| source |] }

    /// Builds a boundary state for a line whose source is excluded by the reference-type filter.
    let private referenceTypeFiltered source = { BoundaryKind = "ReferenceTypeFiltered"; SourceRows = [| source |] }

    let private maxShiftedAlignmentPairScans = 16_384L

    let private maxFullAlignmentTargetLines = 20_000

    let private unknownAlignment = -1

    /// A run starts at a zero-based index. Positive previous line numbers advance by one, while new and unknown stay constant.
    [<Struct>]
    type private AlignmentRun = { Start: int; Value: int }

    /// Completed maps are shared across occurrences of the same ordered document pair.
    type private LineAlignment =
        | Dense of values: int array
        | Uniform of firstLineNumber: int * count: int * value: int
        | Runs of count: int * runs: AlignmentRun array

    /// Check whether the previous mapping continues at the next line.
    let inline private continuesRun previous current = if previous > 0 then current = previous + 1 else current = previous

    /// Keep the original array when two integers per run would not save space. Allocate only the final run array.
    let private compactAlignment (mapping: int array) =
        let length = mapping.Length
        let mutable count = 1
        let mutable i = 1

        while i < length && count * 2 < length do
            if not (continuesRun mapping[i - 1] mapping[i]) then
                count <- count + 1

            i <- i + 1

        if count * 2 >= length then
            Dense mapping
        elif count = 1 then
            Uniform(1, length, mapping[0])
        else
            let runs = Array.zeroCreate<AlignmentRun> count
            runs[0] <- { Start = 0; Value = mapping[0] }
            let mutable next = 1

            for index in 1 .. length - 1 do
                if not (continuesRun mapping[index - 1] mapping[index]) then
                    runs[next] <- { Start = index; Value = mapping[index] }
                    next <- next + 1

            Runs(length, runs)

    /// Represents common block search result.
    type private CommonBlockSearchResult =
        | SearchExceededBudget
        | NoCommonBlock
        | CommonBlock of OldStart: int * NewStart: int * Length: int

    /// Reads a one-based line from a normalized visible text document when it exists.
    let private lineAt lineNumber (document: VisibleTextDocument) =
        let index = lineNumber - 1

        if index >= 0 && index < document.Lines.Length then
            Some document.Lines[index]
        else
            None

    /// Checks whether pairwise shifted-line alignment can run without exceeding the configured scan budget.
    let private shiftedAlignmentScanFitsBudget oldStart oldEnd newStart newEnd =
        let oldLength = int64 (oldEnd - oldStart + 1)
        let newLength = int64 (newEnd - newStart + 1)

        oldLength > 0L
        && newLength > 0L
        && oldLength * newLength <= maxShiftedAlignmentPairScans

    /// Determines whether a common text block can anchor line attribution across an edit.
    let private canAnchorBlock oldStart oldEnd newStart newEnd oldBlockStart newBlockStart blockLength =
        let leftOldLength = oldBlockStart - oldStart
        let leftNewLength = newBlockStart - newStart
        let rightOldLength = oldEnd - (oldBlockStart + blockLength - 1)
        let rightNewLength = newEnd - (newBlockStart + blockLength - 1)

        let leftIsInsertionOrDeletion = leftOldLength = 0 || leftNewLength = 0
        let rightIsInsertionOrDeletion = rightOldLength = 0 || rightNewLength = 0

        let blockStayedInPlace = leftOldLength = leftNewLength && rightOldLength = rightNewLength

        let editsStayOnOneSide =
            (leftOldLength = 0 && rightOldLength = 0)
            || (leftNewLength = 0 && rightNewLength = 0)
            || leftOldLength = leftNewLength
            || rightOldLength = rightNewLength

        blockStayedInPlace
        || (leftIsInsertionOrDeletion && rightIsInsertionOrDeletion && editsStayOnOneSide)

    /// Finds an anchorable common line block between old and new ranges, or reports that the scan budget was exceeded.
    let private findLongestCommonBlock oldStart oldEnd newStart newEnd (oldLines: string array) (newLines: string array) =
        let mutable bestOldStart = 0
        let mutable bestNewStart = 0
        let mutable bestLength = 0
        let mutable bestAnchorOldStart = 0
        let mutable bestAnchorNewStart = 0
        let mutable bestAnchorLength = 0

        if shiftedAlignmentScanFitsBudget oldStart oldEnd newStart newEnd then
            for oldIndex in oldStart..oldEnd do
                for newIndex in newStart..newEnd do
                    let mutable length = 0

                    while oldIndex + length <= oldEnd
                          && newIndex + length <= newEnd
                          && String.Equals(oldLines[oldIndex + length], newLines[newIndex + length], StringComparison.Ordinal) do
                        length <- length + 1

                    let canAnchor =
                        length > 0
                        && canAnchorBlock oldStart oldEnd newStart newEnd oldIndex newIndex length

                    if length > bestLength then
                        bestOldStart <- oldIndex
                        bestNewStart <- newIndex
                        bestLength <- length

                    if canAnchor && length > bestAnchorLength then
                        bestAnchorOldStart <- oldIndex
                        bestAnchorNewStart <- newIndex
                        bestAnchorLength <- length

            if bestAnchorLength > 0 then
                CommonBlock(bestAnchorOldStart, bestAnchorNewStart, bestAnchorLength)
            elif bestLength = 0 then
                NoCommonBlock
            else
                CommonBlock(bestOldStart, bestNewStart, bestLength)
        else
            SearchExceededBudget

    /// Build the full mapping before choosing its retained representation.
    let private buildLineAlignment (oldDocument: VisibleTextDocument) (newDocument: VisibleTextDocument) =
        let mapping = Array.zeroCreate<int> newDocument.Lines.Length

        /// Recursively maps unchanged or anchorable new lines back to their previous line numbers.
        let rec alignRange oldStart oldEnd newStart newEnd =
            if oldStart <= oldEnd && newStart <= newEnd then
                let mutable oldFirst = oldStart
                let mutable newFirst = newStart

                while oldFirst <= oldEnd
                      && newFirst <= newEnd
                      && String.Equals(oldDocument.Lines[oldFirst], newDocument.Lines[newFirst], StringComparison.Ordinal) do
                    mapping[newFirst] <- oldFirst + 1
                    oldFirst <- oldFirst + 1
                    newFirst <- newFirst + 1

                let mutable oldLast = oldEnd
                let mutable newLast = newEnd

                while oldFirst <= oldLast
                      && newFirst <= newLast
                      && String.Equals(oldDocument.Lines[oldLast], newDocument.Lines[newLast], StringComparison.Ordinal) do
                    mapping[newLast] <- oldLast + 1
                    oldLast <- oldLast - 1
                    newLast <- newLast - 1

                if oldFirst <= oldLast && newFirst <= newLast then
                    match findLongestCommonBlock oldFirst oldLast newFirst newLast oldDocument.Lines newDocument.Lines with
                    | SearchExceededBudget ->
                        for newIndex in newFirst..newLast do
                            mapping[newIndex] <- unknownAlignment
                    | CommonBlock(oldBlockStart, newBlockStart, blockLength) when
                        canAnchorBlock oldFirst oldLast newFirst newLast oldBlockStart newBlockStart blockLength
                        ->
                        for offset in 0 .. blockLength - 1 do
                            mapping[newBlockStart + offset] <- oldBlockStart + offset + 1

                        alignRange oldFirst (oldBlockStart - 1) newFirst (newBlockStart - 1)
                        alignRange (oldBlockStart + blockLength) oldLast (newBlockStart + blockLength) newLast
                    | _ -> ()

        alignRange 0 (oldDocument.Lines.Length - 1) 0 (newDocument.Lines.Length - 1)
        compactAlignment mapping

    /// Builds line alignment for request.
    let private buildLineAlignmentForRequest requestedLineRange (oldDocument: VisibleTextDocument) (newDocument: VisibleTextDocument) =
        let firstExistingLine = max requestedLineRange.StartLine 1
        let lastExistingLine = min requestedLineRange.EndLine newDocument.Lines.Length

        if newDocument.Lines.Length > maxFullAlignmentTargetLines then
            let lineCount =
                if firstExistingLine <= lastExistingLine then
                    lastExistingLine - firstExistingLine + 1
                else
                    0

            Uniform(firstExistingLine, lineCount, unknownAlignment)
        else
            buildLineAlignment oldDocument newDocument

    /// Return the mapping at an offset within a run, preserving both nonpositive states.
    let inline private runValue value offset = if value > 0 then value + offset else value

    /// Find the last run starting at or before the requested line.
    let private tryGetPreviousLineNumber lineNumber alignment =
        let index = lineNumber - 1

        let value =
            match alignment with
            | Dense values when index >= 0 && index < values.Length -> values[index]
            | Uniform(first, count, value) when lineNumber >= first && lineNumber - first < count -> runValue value (lineNumber - first)
            | Runs(count, runs) when index >= 0 && index < count ->
                let mutable low = 0
                let mutable high = runs.Length

                while high - low > 1 do
                    let mid = (low + high) / 2
                    if runs[mid].Start <= index then low <- mid else high <- mid

                runValue runs[low].Value (index - runs[low].Start)
            | _ -> 0

        (if value > 0 then Some value else None), value = unknownAlignment

    /// Creates an annotation source coordinate from a history document and one-based line number.
    let private lineSourceFromDocument lineNumber document =
        { SourceReferenceId = document.SourceReference.SourceReferenceId; Path = document.Path; LineNumber = lineNumber }

    /// Traces one target line backward through aligned history until it resolves to a source or boundary.
    let private traceLineSource
        lineNumber
        (documents: (AnnotationHistoryDocument * VisibleTextDocument) array)
        (lineAlignments: LineAlignment array)
        (matchesFilter: bool array)
        traversalBoundaryKind
        =
        let targetDocument = documents[documents.Length - 1] |> snd

        match lineAt lineNumber targetDocument with
        | None -> Boundary missingTargetLine
        | Some targetText ->
            let mutable sourceIndex = documents.Length - 1
            let mutable sourceLineNumber = lineNumber
            let mutable keepSearching = true
            let mutable alignmentWasUnknown = false
            let mutable projected = ValueNone

            while keepSearching && sourceIndex > 0 do
                let previousLineNumber, wasUnknown = tryGetPreviousLineNumber sourceLineNumber lineAlignments[sourceIndex - 1]

                if wasUnknown then
                    alignmentWasUnknown <- true

                match previousLineNumber with
                | Some previousLine ->
                    let previousDocument = documents[sourceIndex - 1] |> snd

                    match lineAt previousLine previousDocument with
                    | Some previousText when String.Equals(previousText, targetText, StringComparison.Ordinal) ->
                        // Alignment maps each old line at most once. Remember the earliest matching Reference
                        // and its line number as we pass it, so we never have to search the alignments forward.
                        if matchesFilter[sourceIndex] then
                            projected <- ValueSome(struct (sourceIndex, sourceLineNumber))

                        sourceIndex <- sourceIndex - 1
                        sourceLineNumber <- previousLine
                    | _ -> keepSearching <- false
                | None -> keepSearching <- false

            if alignmentWasUnknown then
                Boundary shiftedAlignmentBudgetExceeded
            else
                let sourceDocument, _ = documents[sourceIndex]
                let sourceLine = lineSourceFromDocument sourceLineNumber sourceDocument

                match traversalBoundaryKind, projected with
                | Some boundaryKind, _ when sourceIndex = 0 -> Boundary(traversalBoundaryReached boundaryKind sourceLine)
                | _ when matchesFilter[sourceIndex] -> Resolved sourceLine
                | _, ValueSome(struct (projectedIndex, projectedLineNumber)) ->
                    let projectedDocument, _ = documents[projectedIndex]
                    Resolved(lineSourceFromDocument projectedLineNumber projectedDocument)
                | _, ValueNone -> Boundary(referenceTypeFiltered sourceLine)

    /// Traces the requested target range into contiguous resolved and boundary segments.
    let private traceRequestedSegments
        requestedLineRange
        (targetDocument: VisibleTextDocument)
        traceDocuments
        (lineAlignments: LineAlignment array)
        referenceTypeNames
        traversalBoundaryKind
        =
        let segments = ResizeArray<int * int * AnnotationLineState>()
        let firstExistingLine = max requestedLineRange.StartLine 1
        let lastExistingLine = min requestedLineRange.EndLine targetDocument.Lines.Length

        if requestedLineRange.StartLine < firstExistingLine then
            segments.Add(requestedLineRange.StartLine, firstExistingLine - 1, Boundary missingTargetLine)

        if firstExistingLine <= lastExistingLine then
            let matchesFilter =
                traceDocuments
                |> Array.map (fst >> matchesReferenceTypeFilter referenceTypeNames)

            let mutable segmentStart = firstExistingLine
            let mutable segmentState = traceLineSource firstExistingLine traceDocuments lineAlignments matchesFilter traversalBoundaryKind

            let mutable previousLine = firstExistingLine
            let mutable previousState = segmentState

            for lineNumber in firstExistingLine + 1 .. lastExistingLine do
                let currentState = traceLineSource lineNumber traceDocuments lineAlignments matchesFilter traversalBoundaryKind

                if canAppend previousState currentState previousLine lineNumber then
                    previousLine <- lineNumber
                    previousState <- currentState
                else
                    segments.Add(segmentStart, previousLine, segmentState)
                    segmentStart <- lineNumber
                    segmentState <- currentState
                    previousLine <- lineNumber
                    previousState <- currentState

            segments.Add(segmentStart, previousLine, segmentState)

        if lastExistingLine < requestedLineRange.EndLine then
            let missingStart = max requestedLineRange.StartLine (lastExistingLine + 1)

            segments.Add(missingStart, requestedLineRange.EndLine, Boundary missingTargetLine)

        segments.ToArray()

    /// Decode each shared array once. Only the text is shared, so every Reference keeps its position.
    let private decodeHistory (history: AnnotationHistoryDocument array) =
        let firstOccurrences = Dictionary<byte array, int>(HashIdentity.Reference)
        let documentIds = Array.zeroCreate<int> history.Length
        let documents = Array.zeroCreate<AnnotationHistoryDocument * VisibleTextDocument> history.Length
        let errors = ResizeArray<string>()

        for i = 0 to history.Length - 1 do
            let document = history[i]

            match firstOccurrences.TryGetValue document.Content with
            | true, first ->
                documentIds[i] <- first
                documents[i] <- document, snd documents[first]
            | false, _ ->
                match decodeVisibleText document.Content with
                | Ok visible ->
                    firstOccurrences.Add(document.Content, i)
                    documentIds[i] <- i
                    documents[i] <- document, visible
                | Error(InvalidUtf8 message) -> errors.Add $"SourceReference '{document.SourceReference.SourceReferenceId}' contains invalid UTF-8: {message}"

        if errors.Count > 0 then
            Error(List.ofSeq errors)
        else
            Ok(documents, documentIds, firstOccurrences.Count)

    /// The range is fixed for this request. Reversing a pair changes the direction of its line mapping.
    let private alignHistory requestedLineRange (documents: (AnnotationHistoryDocument * VisibleTextDocument) array) (documentIds: int array) distinctCount =
        /// Align the original adjacent occurrences, including equal texts that may exceed the alignment limit.
        let align i = buildLineAlignmentForRequest requestedLineRange (snd documents[i]) (snd documents[i + 1])

        if distinctCount = documents.Length then
            Array.init (documents.Length - 1) align
        else
            let alignments = Dictionary<struct (int * int), LineAlignment>()

            Array.init (documents.Length - 1) (fun i ->
                let pair = struct (documentIds[i], documentIds[i + 1])

                match alignments.TryGetValue pair with
                | true, alignment -> alignment
                | false, _ ->
                    let alignment = align i
                    alignments.Add(pair, alignment)
                    alignment)

    /// Builds annotation with traversal boundary.
    let private buildAnnotationWithTraversalBoundary
        (
            requestedLineRange: AnnotationLineRange,
            targetReferenceId: ReferenceId,
            path: RelativePath,
            referenceTypeFilter: ReferenceType array,
            maxReferences: int,
            includeLineText: bool,
            traversalBoundaryKind: string option,
            history: AnnotationHistoryDocument array
        )
        =
        let lineRangeErrors =
            match validateLineRange requestedLineRange with
            | Ok() -> []
            | Error errors -> errors

        let maxReferenceErrors =
            match validateMaxReferences maxReferences with
            | Ok() -> []
            | Error errors -> errors

        let referenceTypeNames = referenceTypeFilter |> Array.map referenceTypeName |> Set.ofArray

        let traversalWasBudgetBounded = maxReferences > 0 && history.Length > maxReferences

        let traceHistory =
            if traversalWasBudgetBounded then
                history[history.Length - maxReferences ..]
            else
                history

        let sourceReferenceErrors = validateSourceReferences traceHistory

        let historyErrors =
            [
                if history.Length = 0 then
                    "Annotation history must contain at least the target document."

                for document in traceHistory do
                    if not (String.Equals(document.Path, path, StringComparison.Ordinal)) then
                        $"Annotation history path '{document.Path}' must match annotation path '{path}'."

                if
                    history.Length > 0
                    && history[history.Length - 1].SourceReference.ReferenceId <> targetReferenceId
                then
                    $"Target SourceReference '{history[history.Length - 1].SourceReference.SourceReferenceId}' must match TargetReferenceId."
            ]

        match lineRangeErrors @ maxReferenceErrors @ historyErrors @ sourceReferenceErrors with
        | _ :: _ as errors -> Error errors
        | [] ->
            let effectiveTraversalBoundaryKind =
                if traversalWasBudgetBounded then
                    Some "TraversalBudgetReached"
                else
                    traversalBoundaryKind

            match decodeHistory traceHistory with
            | Error errors -> Error errors
            | Ok(traceDocuments, documentIds, distinctCount) ->
                let targetDocument = traceDocuments[traceDocuments.Length - 1] |> snd
                let lineAlignments = alignHistory requestedLineRange traceDocuments documentIds distinctCount

                let lines =
                    if includeLineText then
                        getRequestedLines requestedLineRange targetDocument
                    else
                        Array.empty

                let segments =
                    traceRequestedSegments requestedLineRange targetDocument traceDocuments lineAlignments referenceTypeNames effectiveTraversalBoundaryKind

                let components = buildComponentsFromSegments lines segments

                let usedSourceReferenceIds =
                    components.SourceRows
                    |> Array.map (fun row -> row.SourceReferenceId)
                    |> Set.ofArray

                let sourceReferences =
                    traceDocuments
                    |> Array.map (fun (document, _) -> document.SourceReference)
                    |> Array.filter (fun reference -> usedSourceReferenceIds.Contains reference.SourceReferenceId)

                if sourceReferences.Length > maxReferences then
                    Error
                        [
                            $"SourceReferences must contain no more than MaxReferences ({maxReferences}) entries."
                        ]
                else
                    Ok(
                        BranchAnnotationDto.Create(
                            requestedLineRange,
                            targetReferenceId,
                            path,
                            referenceTypeFilter,
                            maxReferences,
                            includeLineText,
                            lines,
                            components.Boundaries,
                            components.Spans,
                            components.SourceRows,
                            sourceReferences
                        )
                    )

    let buildAnnotation
        (
            requestedLineRange: AnnotationLineRange,
            targetReferenceId: ReferenceId,
            path: RelativePath,
            referenceTypeFilter: ReferenceType array,
            maxReferences: int,
            includeLineText: bool,
            history: AnnotationHistoryDocument array
        )
        =
        buildAnnotationWithTraversalBoundary (requestedLineRange, targetReferenceId, path, referenceTypeFilter, maxReferences, includeLineText, None, history)

    let buildAnnotationFromEffectiveHistoryTraversal
        (
            requestedLineRange: AnnotationLineRange,
            targetReferenceId: ReferenceId,
            path: RelativePath,
            referenceTypeFilter: ReferenceType array,
            maxReferences: int,
            includeLineText: bool,
            traversalResult: EffectiveHistoryTraversalResult
        )
        =
        buildAnnotationWithTraversalBoundary (
            requestedLineRange,
            targetReferenceId,
            path,
            referenceTypeFilter,
            maxReferences,
            includeLineText,
            traversalResult.BoundaryKind,
            traversalResult.History
        )
