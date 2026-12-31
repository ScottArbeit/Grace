namespace Grace.CLI.Command

open DiffPlex
open DiffPlex.DiffBuilder.Model
open FSharpPlus
open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.Diff
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Diff
open Grace.Types.Reference
open Grace.Types.Common
open Grace.Shared.Validation.Errors
open Spectre.Console
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Linq
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Spectre.Console
open Spectre.Console
open Grace.Shared.Parameters.Storage

/// Groups the diff command parser, handlers, and output helpers.
module Diff =

    /// Project both result collections before display or JSON. A directory hash alone can reflect an excluded child.
    let private workingTreeResult libraries (diff: DiffDto) =
        if Array.isEmpty libraries then
            diff
        else
            let comparison =
                if OperatingSystem.IsWindows() then
                    StringComparison.OrdinalIgnoreCase
                else
                    StringComparison.Ordinal

            let owned = libraryOwnsRelativePath comparison libraries

            let parents =
                HashSet<string>(
                    if OperatingSystem.IsWindows() then
                        StringComparer.OrdinalIgnoreCase
                    else
                        StringComparer.Ordinal
                )

            let directoryChange (change: FileSystemDifference) =
                change.FileSystemEntryType = FileSystemEntryType.Directory
                && change.DifferenceType = DifferenceType.Change

            let visible = diff.Differences.FindAll(fun change -> not (owned change.RelativePath))

            for change in visible do
                if not (directoryChange change) then
                    let mutable path = (string change.RelativePath).Replace('\\', '/')
                    parents.Add "." |> ignore

                    while path.Contains "/" do
                        path <- path.Substring(0, path.LastIndexOf '/')
                        parents.Add path |> ignore

            let changes = visible.FindAll(fun change -> not (directoryChange change) || parents.Contains(string change.RelativePath))
            let files = diff.FileDiffs.FindAll(fun file -> not (owned file.RelativePath))
            { diff with Differences = changes; FileDiffs = files; HasDifferences = changes.Count > 0 || files.Count > 0 }

    /// Defines the options parsed by the diff command handlers.
    module private Options =
        let ownerId =
            new Option<OwnerId>(
                OptionName.OwnerId,
                Required = false,
                Description = "The repository's owner ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> OwnerId.Empty)
            )

        let ownerName =
            new Option<string>(
                OptionName.OwnerName,
                Required = false,
                Description = "The repository's owner name. [default: current owner]",
                Arity = ArgumentArity.ExactlyOne
            )

        let organizationId =
            new Option<OrganizationId>(
                OptionName.OrganizationId,
                Required = false,
                Description = "The repository's organization ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> OrganizationId.Empty)
            )

        let organizationName =
            new Option<string>(
                OptionName.OrganizationName,
                Required = false,
                Description = "The repository's organization name. [default: current organization]",
                Arity = ArgumentArity.ZeroOrOne
            )

        let repositoryId =
            new Option<RepositoryId>(
                OptionName.RepositoryId,
                [| "-r" |],
                Required = false,
                Description = "The repository's Id <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> RepositoryId.Empty)
            )

        let repositoryName =
            new Option<string>(
                OptionName.RepositoryName,
                [| "-n" |],
                Required = false,
                Description = "The name of the repository. [default: current repository]",
                Arity = ArgumentArity.ExactlyOne
            )

        let branchId =
            new Option<BranchId>(
                OptionName.BranchId,
                [| "-i" |],
                Required = false,
                Description = "The branch's ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> BranchId.Empty)
            )

        let branchName =
            new Option<string>(
                OptionName.BranchName,
                [| "-b" |],
                Required = false,
                Description = "The name of the branch. [default: current branch]",
                Arity = ArgumentArity.ExactlyOne
            )

        let directoryVersionId1 =
            new Option<DirectoryVersionId>(
                OptionName.DirectoryVersionId1,
                [| OptionName.D1 |],
                Required = true,
                Description = "The first DirectoryId to compare in the diff.",
                Arity = ArgumentArity.ExactlyOne
            )

        let directoryVersionId2 =
            new Option<DirectoryVersionId>(
                OptionName.DirectoryVersionId2,
                [| OptionName.D2 |],
                Required = false,
                Description = "The second DirectoryId to compare in the diff.",
                Arity = ArgumentArity.ExactlyOne
            )

        let sha256Hash1 =
            new Option<Sha256Hash>(
                OptionName.Sha256Hash1,
                [| OptionName.S1 |],
                Required = true,
                Description = "The first partial or full SHA-256 hash to compare in the diff.",
                Arity = ArgumentArity.ExactlyOne
            )
            |> HashOptions.addVersionHashValidator HashOptions.Sha256Compatibility OptionName.Sha256Hash1

        let sha256Hash2 =
            new Option<Sha256Hash>(
                OptionName.Sha256Hash2,
                [| OptionName.S2 |],
                Required = false,
                Description = "The second partial or full SHA-256 hash to compare in the diff.",
                Arity = ArgumentArity.ExactlyOne
            )
            |> HashOptions.addVersionHashValidator HashOptions.Sha256Compatibility OptionName.Sha256Hash2

        let blake3Hash1 =
            new Option<Blake3Hash>(
                OptionName.Blake3Hash1,
                [| OptionName.B1 |],
                Required = true,
                Description = "The first partial or full BLAKE3 hash to compare in the diff.",
                Arity = ArgumentArity.ExactlyOne
            )
            |> HashOptions.addVersionHashValidator HashOptions.Blake3 OptionName.Blake3Hash1

        let blake3Hash2 =
            new Option<Blake3Hash>(
                OptionName.Blake3Hash2,
                [| OptionName.B2 |],
                Required = true,
                Description = "The second partial or full BLAKE3 hash to compare in the diff.",
                Arity = ArgumentArity.ExactlyOne
            )
            |> HashOptions.addVersionHashValidator HashOptions.Blake3 OptionName.Blake3Hash2

        let tag =
            new Option<string>(OptionName.Tag, Required = true, Description = "The tag to compare the current version to.", Arity = ArgumentArity.ExactlyOne)

    /// Shows control characters as visible text, so a file or path written by someone else cannot send commands to the reader's terminal. Tabs are kept.
    let private showControlCharacters (text: string) =
        /// Tests whether a terminal could act on the character instead of drawing it.
        let isUnsafe character = Char.IsControl character && character <> '\t'

        if isNull text then
            String.Empty
        elif String.exists isUnsafe text then
            text
            |> String.collect (fun character ->
                if not <| isUnsafe character then string character
                elif character <= '\u007f' then $"^{char (int character ^^^ 0x40)}"
                else $"<U+{int character:X4}>")
        else
            text

    /// Waits for this many characters before writing diff text to the console.
    [<Literal>]
    let private FlushThreshold = 16384

    /// Prints a diff. Lines are written as plain text with colour codes into one buffer, because rendering each line through Spectre.Console asks the terminal for its size several times per line.
    let printDiffResults (diffDto: DiffDto) =
        let buffer = stringBuilderPool.Get()

        try
            // This console renders headings into the buffer with the real console's settings and a width that is read once.
            let profile = AnsiConsole.Profile
            use bufferWriter = new StringWriter(buffer)
            let bufferConsole = AnsiConsole.Create(AnsiConsoleSettings(Out = AnsiConsoleOutput(bufferWriter)))
            bufferConsole.Profile.Width <- profile.Width
            bufferConsole.Profile.Capabilities <- profile.Capabilities

            // Console.Out sends 256 characters at a time, and a terminal does work for each piece. Send it larger pieces.
            let output =
                if profile.Out.IsTerminal then
                    new StreamWriter(Console.OpenStandardOutput(), profile.Out.Writer.Encoding, FlushThreshold) :> TextWriter
                else
                    profile.Out.Writer

            /// Writes the buffered text to the real console.
            let flush () =
                output.Write(buffer.ToString())
                output.Flush()
                buffer.Clear() |> ignore

            /// Gets the codes Spectre writes before and after text in a colour. Both are empty when colour is off.
            let getColorCodes (color: string) =
                bufferConsole.Write(Markup($"[{color}]|[/]"))
                let codes = buffer.ToString().Split('|')
                buffer.Clear() |> ignore
                struct (codes[0], codes[1])

            let deleted = getColorCodes Colors.Deleted
            let added = getColorCodes Colors.Added
            let changed = getColorCodes Colors.Changed
            let deemphasized = getColorCodes Colors.Deemphasized
            let important = getColorCodes Colors.Important
            let highlighted = getColorCodes Colors.Highlighted

            /// Adds coloured text to the buffer.
            let append struct (before: string, after: string) (text: string) = buffer.Append(before).Append(text).Append(after) |> ignore

            /// Ends the current line, and writes the buffer once it is large enough.
            let endLine () =
                buffer.AppendLine() |> ignore

                if buffer.Length >= FlushThreshold then
                    flush ()

            /// Adds one diff line with its change marker and line number.
            let appendDiffLine (diffLine: DiffPiece) =
                let struct (color, marker) =
                    match diffLine.Type with
                    | ChangeType.Deleted -> struct (deleted, '-')
                    | ChangeType.Inserted -> struct (added, '+')
                    | ChangeType.Modified -> struct (changed, '~')
                    | ChangeType.Imaginary -> struct (deemphasized, ' ')
                    | _ -> struct (important, ' ')

                let lineNumber = if diffLine.Position.HasValue then $"{diffLine.Position, 6:D}: " else "        "
                append color $"{marker}{lineNumber}{showControlCharacters diffLine.Text}"
                endLine ()

            if diffDto.HasDifferences then
                append important "Differences found."
                endLine ()

                for diff in diffDto.Differences do
                    if
                        diff.FileSystemEntryType = FileSystemEntryType.File
                        || diff.DifferenceType <> DifferenceType.Change
                    then
                        append important (getDiscriminatedUnionCaseName diff.DifferenceType)
                        buffer.Append(' ') |> ignore
                        append highlighted (showControlCharacters diff.RelativePath)
                        endLine ()

                for fileDiff in diffDto.FileDiffs.OrderBy(fun fileDiff -> fileDiff.RelativePath) do
                    let version1 = $"{getShortSha256Hash fileDiff.FileSha1} - {fileDiff.CreatedAt1 |> ago}"
                    let version2 = $"{getShortSha256Hash fileDiff.FileSha2} - {fileDiff.CreatedAt2 |> ago}"

                    let versions =
                        if fileDiff.CreatedAt1 > fileDiff.CreatedAt2 then
                            $"{version1} | {version2}"
                        else
                            $"{version2} | {version1}"

                    let heading = Markup.Escape($"{showControlCharacters fileDiff.RelativePath} | {versions}")

                    bufferConsole.Write(Rule($"[{Colors.Important}]{heading}[/]").LeftJustified())

                    endLine ()

                    if fileDiff.IsBinary then
                        append important "Binary file."
                        endLine ()
                    else
                        for i = 0 to fileDiff.InlineDiff.Count - 1 do
                            for diffLine in fileDiff.InlineDiff[i] do
                                appendDiffLine diffLine

                            if i < fileDiff.InlineDiff.Count - 1 then
                                append deemphasized "-------"

                            endLine ()
            else
                append highlighted "No differences found."
                endLine ()

            flush ()
        finally
            stringBuilderPool.Return buffer

    /// Formats the diff summary against the latest reference of the requested type.
    type GetDiffByReferenceTypeParameters() =
        /// Stores a parsed command value for handler execution.
        member val public BranchId = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public BranchName = BranchName String.Empty with get, set

    /// Reference, SHA and single-ID comparisons can scan the working tree and create an implicit Save.
    let internal runWorkingTreeDiff correlationId (run: unit -> Task<'a>) =
        WorkingDirectoryUpdateCoordination.Lease.withCapture correlationId (fun () ->
            task {
                let! result = run ()
                return Ok result
            })

    /// Keep JSON projections on their existing path even when an output mode was also supplied.
    let private quietComparison parseResult = (minimal parseResult || silent parseResult) && not (json parseResult)

    /// Minimal prints the cause without the diagnostic prefix. Silent reports only the exit code.
    let private reportComparisonError parseResult (message: string) =
        if minimal parseResult then
            AnsiConsole.WriteLine message
        elif not (silent parseResult) then
            logToAnsiConsole Colors.Error message

    /// Stop capture if a failed read would leave a file out.
    let private stopOnFileErrors (fileErrors: ConcurrentQueue<string>) =
        if not fileErrors.IsEmpty then
            let details = String.Join(Environment.NewLine, fileErrors |> Seq.distinct)
            raise (InvalidOperationException($"The working directory could not be compared. {details}"))

    /// Builds the new DirectoryVersions, which reads each changed file again. A run collecting errors stops here, before anything is uploaded
    /// or saved, if one of those reads reported an error. Takes the build step so a test can make a read fail there.
    let internal buildDirectoryVersions (fileErrors: ConcurrentQueue<string>) (build: unit -> Task<'T>) =
        task {
            let! built = build ()
            stopOnFileErrors fileErrors
            return built
        }

    /// Operations used to prepare a Save and compare it with a Checkpoint without requiring a server in tests.
    type internal ReferenceDiffOperations =
        {
            UploadFiles: GetUploadMetadataForFilesParameters -> Task<GraceResult<FileVersion array>>
            ReadSavedTree: GraceStatus -> seq<LocalDirectoryVersion> -> FileVersion array -> CorrelationId -> Task<Result<DirectoryVersion array, GraceError>>
            SaveDirectories: SaveDirectoryVersionsParameters -> Task<GraceResult<string>>
            CreateSave: LocalDirectoryVersion -> string -> CorrelationId -> Task<GraceResult<string>>
            GetCheckpoints: GetReferencesParameters -> Task<GraceResult<ReferenceDto array>>
            GetDiff: GetDiffParameters -> Task<GraceResult<DiffDto>>
        }

    /// Uses the same SDK operations for every production invocation.
    let private referenceDiffOperations =
        {
            UploadFiles = uploadFilesToObjectStorage
            ReadSavedTree = getSavedDirectoryVersionsForSave
            SaveDirectories = DirectoryVersion.SaveDirectoryVersions
            CreateSave = createSaveReference
            GetCheckpoints = Branch.GetCheckpoints
            GetDiff = Diff.GetDiff
        }

    /// Builds and runs the diff request for a specific reference type. JSON output runs the same steps as Normal and prints one
    /// document, either the server's DiffDto envelope or the first error.
    let internal runDiffToReferenceTypeWith (operations: ReferenceDiffOperations) (parseResult: ParseResult) (referenceType: ReferenceType) =
        task {
            if parseResult |> verbose then
                printParseResult parseResult

            let validateIncomingParameters = parseResult |> Validations.CommonValidations

            match validateIncomingParameters with
            | Ok _ ->
                let! graceIds = getDirectoryWriteIds parseResult

                let jsonOutput = parseResult |> json

                let quietTag = referenceType = Tag && quietComparison parseResult

                if parseResult |> hasOutput || jsonOutput || quietTag then
                    // The diff is printed after the progress display closes.
                    let fetchedDiff = ref None

                    // A failed lookup leaves nothing to compare. JSON returns the first error after progress closes.
                    let firstError = ref None

                    /// Record the failure for the exit code and print human-readable errors as they happen.
                    let reportError (error: GraceError) message =
                        if firstError.Value.IsNone then
                            firstError.Value <- Some error

                        if quietTag then
                            reportComparisonError parseResult error.Error
                        elif not jsonOutput then
                            logToAnsiConsole Colors.Error message

                    let fileErrors = ConcurrentQueue<string>()
                    use _fileErrors = if jsonOutput || quietTag then collectFileErrors fileErrors else null

                    let compareWorkingTree () =
                        (progressForOutput parseResult)
                            .Columns(progressColumns)
                            .StartAsync(fun progressContext ->
                                task {
                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading Grace index file.[/]", autoStart = false)

                                    let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Scanning working directory for changes.[/]", autoStart = false)

                                    let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating new directory verions.[/]", autoStart = false)

                                    let t3 = progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading changed files to object storage.[/]", autoStart = false)

                                    let t4 = progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading new directory versions.[/]", autoStart = false)

                                    let t5 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating a save reference.[/]", autoStart = false)

                                    let t6 =
                                        progressContext.AddTask(
                                            $"[{Color.DodgerBlue1}]Getting {(getDiscriminatedUnionCaseName referenceType).ToLowerInvariant()}.[/]",
                                            autoStart = false
                                        )

                                    let t7 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending diff request to server.[/]", autoStart = false)

                                    let mutable rootDirectoryId = DirectoryVersionId.Empty

                                    /// Preparing the working tree can create a Save. Compare with the Save that preceded it.
                                    let prepareWorkingTree () =
                                        task {
                                            t0.StartTask()

                                            match! watchStatusForPublication () with
                                            | Some graceWatchStatus ->
                                                t0.Value <- 100.0
                                                t1.Value <- 100.0
                                                t2.Value <- 100.0
                                                t3.Value <- 100.0
                                                t4.Value <- 100.0
                                                t5.Value <- 100.0
                                                rootDirectoryId <- graceWatchStatus.RootDirectoryId
                                            | None ->
                                                let! previousGraceStatus = readGraceStatusFile ()
                                                t0.Value <- 100.0
                                                t1.StartTask()
                                                let! differences = scanForStatusUpdate previousGraceStatus
                                                stopOnFileErrors fileErrors
                                                let! newFileVersions = copyUpdatedFilesToObjectCache t1 previousGraceStatus differences
                                                stopOnFileErrors fileErrors
                                                t1.Value <- 100.0

                                                t2.StartTask()

                                                let! (updatedGraceStatus, newDirectoryVersions) =
                                                    buildDirectoryVersions fileErrors (fun () ->
                                                        getNewGraceStatusAndDirectoryVersions previousGraceStatus differences)

                                                rootDirectoryId <- updatedGraceStatus.RootDirectoryId
                                                t2.Value <- 100.0

                                                t3.StartTask()

                                                let getUploadMetadataForFilesParameters =
                                                    GetUploadMetadataForFilesParameters(
                                                        BranchId = graceIds.BranchIdString,
                                                        OwnerId = graceIds.OwnerIdString,
                                                        OwnerName = graceIds.OwnerName,
                                                        OrganizationId = graceIds.OrganizationIdString,
                                                        OrganizationName = graceIds.OrganizationName,
                                                        RepositoryId = graceIds.RepositoryIdString,
                                                        RepositoryName = graceIds.RepositoryName,
                                                        CorrelationId = getCorrelationId parseResult,
                                                        FileVersions =
                                                            (newFileVersions
                                                             |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                                                             |> Seq.toArray)
                                                    )

                                                let! uploadResult = operations.UploadFiles getUploadMetadataForFilesParameters

                                                let uploadedFileVersions =
                                                    match uploadResult with
                                                    | Ok returnValue -> returnValue.ReturnValue
                                                    | Error error ->
                                                        stopOnFileErrors fileErrors
                                                        raise (InvalidOperationException($"Failed to upload changed files to object storage. {error.Error}"))

                                                t3.Value <- 100.0

                                                t4.StartTask()

                                                if (newDirectoryVersions.Count > 0) then
                                                    (task {
                                                        let saveParameters = directoryWriteParameters graceIds (getCorrelationId parseResult)

                                                        let! savedDirectoryVersionsResult =
                                                            operations.ReadSavedTree
                                                                previousGraceStatus
                                                                newDirectoryVersions
                                                                uploadedFileVersions
                                                                (getCorrelationId parseResult)

                                                        let savedDirectoryVersions =
                                                            match savedDirectoryVersionsResult with
                                                            | Ok returnValue -> returnValue
                                                            | Error error ->
                                                                raise (
                                                                    InvalidOperationException($"Failed to retrieve saved directory versions. {error.Error}")
                                                                )

                                                        saveParameters.DirectoryVersions <-
                                                            applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                                                                uploadedFileVersions
                                                                savedDirectoryVersions
                                                                newDirectoryVersions

                                                        match! operations.SaveDirectories saveParameters with
                                                        | Ok returnValue -> retainSavedReferences newDirectoryVersions saveParameters.DirectoryVersions
                                                        | Error error ->
                                                            raise (InvalidOperationException($"Failed to upload new directory versions. {error.Error}"))
                                                    })
                                                        .Wait()

                                                t4.Value <- 100.0

                                                t5.StartTask()

                                                if newDirectoryVersions.Count > 0 then
                                                    let updatedGraceStatus = syncGraceStatusRootDirectoryHash updatedGraceStatus

                                                    (task {
                                                        match!
                                                            operations.CreateSave
                                                                (getRootDirectoryVersion updatedGraceStatus)
                                                                $"Created during `grace diff {(getDiscriminatedUnionCaseName referenceType).ToLowerInvariant()}` operation."
                                                                (getCorrelationId parseResult)
                                                        with
                                                        | Ok saveReference -> ()
                                                        | Error error -> raise (InvalidOperationException($"Failed to create a save reference. {error.Error}"))
                                                    })
                                                        .Wait()

                                                    do! applyGraceStatusIncremental updatedGraceStatus newDirectoryVersions differences

                                                t5.Value <- 100.0
                                        }

                                    if referenceType <> Save then
                                        do! prepareWorkingTree ()

                                    t6.StartTask()

                                    let getReferencesParameters =
                                        GetReferencesParameters(
                                            OwnerId = graceIds.OwnerIdString,
                                            OwnerName = graceIds.OwnerName,
                                            OrganizationId = graceIds.OrganizationIdString,
                                            OrganizationName = graceIds.OrganizationName,
                                            RepositoryId = graceIds.RepositoryIdString,
                                            RepositoryName = graceIds.RepositoryName,
                                            BranchId = graceIds.BranchIdString,
                                            BranchName = graceIds.BranchName,
                                            MaxCount = 1,
                                            CorrelationId = graceIds.CorrelationId
                                        )

                                    let! getAReferenceResult =
                                        task {
                                            match referenceType with
                                            | Commit -> return! Branch.GetCommits getReferencesParameters
                                            | Checkpoint -> return! operations.GetCheckpoints getReferencesParameters
                                            | Save -> return! Branch.GetSaves getReferencesParameters
                                            | Tag ->
                                                getReferencesParameters.TagName <- parseResult.GetValue(Options.tag)
                                                return! Branch.GetTags getReferencesParameters
                                            | External -> return! Branch.GetExternals getReferencesParameters
                                            | Rebase -> return! Branch.GetRebases getReferencesParameters

                                            // Promotions are different, because we actually want the promotion from the parent branch that this branch is based on.
                                            | Promotion ->
                                                let promotions = List<ReferenceDto>()

                                                let branchParameters =
                                                    Parameters.Branch.GetBranchParameters(
                                                        OwnerId = graceIds.OwnerIdString,
                                                        OwnerName = graceIds.OwnerName,
                                                        OrganizationId = graceIds.OrganizationIdString,
                                                        OrganizationName = graceIds.OrganizationName,
                                                        RepositoryId = graceIds.RepositoryIdString,
                                                        RepositoryName = graceIds.RepositoryName,
                                                        BranchId = graceIds.BranchIdString,
                                                        BranchName = graceIds.BranchName,
                                                        CorrelationId = graceIds.CorrelationId
                                                    )

                                                match! Branch.Get(branchParameters) with
                                                | Ok returnValue ->
                                                    let branchDto = returnValue.ReturnValue
                                                    promotions.Add(branchDto.BasedOn)
                                                | Error error ->
                                                    reportError error (Markup.Escape($"Error in Branch.Get: {error}"))

                                                    if parseResult |> verbose then
                                                        logToAnsiConsole Colors.Verbose (serialize error)

                                                return Ok(GraceReturnValue.Create (promotions.ToArray()) graceIds.CorrelationId)
                                        }

                                    let selectedReference =
                                        match getAReferenceResult with
                                        | Ok returnValue ->
                                            let selected =
                                                returnValue.ReturnValue
                                                |> Array.tryHead
                                                |> Option.filter (fun reference ->
                                                    referenceType <> Tag
                                                    || String.Equals(
                                                        reference.ReferenceText,
                                                        getReferencesParameters.TagName,
                                                        StringComparison.OrdinalIgnoreCase
                                                    ))

                                            if selected.IsNone && firstError.Value.IsNone then
                                                let message =
                                                    if referenceType = Tag then
                                                        $"No Tag named '{parseResult.GetValue(Options.tag)}' was found."
                                                    else
                                                        "Error getting latest reference. No matching references were found."

                                                reportError (GraceError.Create message graceIds.CorrelationId) message

                                            selected
                                        | Error error ->
                                            reportError error $"Error getting latest reference: {Markup.Escape(error.Error)}."
                                            None

                                    t6.Value <- 100.0

                                    match selectedReference with
                                    | None -> ()
                                    | Some reference ->
                                        if referenceType = Save then
                                            do! prepareWorkingTree ()

                                        t7.StartTask()

                                        let! comparisonId, _, libraries = workingTreeDiffSource rootDirectoryId String.Empty

                                        let getDiffParameters =
                                            GetDiffParameters(
                                                OwnerId = graceIds.OwnerIdString,
                                                OwnerName = graceIds.OwnerName,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                OrganizationName = graceIds.OrganizationName,
                                                RepositoryId = graceIds.RepositoryIdString,
                                                RepositoryName = graceIds.RepositoryName,
                                                DirectoryVersionId1 = reference.DirectoryId,
                                                DirectoryVersionId2 = comparisonId,
                                                CorrelationId = graceIds.CorrelationId
                                            )

                                        let! getDiffResult = operations.GetDiff getDiffParameters

                                        match getDiffResult with
                                        | Ok returnValue ->
                                            fetchedDiff.Value <- Some { returnValue with ReturnValue = workingTreeResult libraries returnValue.ReturnValue }
                                        | Error error ->
                                            let s = StringExtensions.EscapeMarkup($"{error.Error}")
                                            reportError error $"Error submitting diff: {s}"

                                            if parseResult |> verbose then
                                                logToAnsiConsole Colors.Verbose (serialize error)

                                        t7.Increment(100.0)
                                //AnsiConsole.MarkupLine($"[{Colors.Important}]Differences: {differences.Count}.[/]")
                                //AnsiConsole.MarkupLine($"[{Colors.Error}]{error.Error.EscapeMarkup()}[/]")
                                })

                    match! runWorkingTreeDiff (getCorrelationId parseResult) compareWorkingTree with
                    | Error error when quietTag ->
                        reportComparisonError parseResult error.Error
                        return 1
                    | Error error -> return (Error error) |> renderOutput parseResult
                    | Ok() ->
                        match firstError.Value, fetchedDiff.Value with
                        | Some error, _ when jsonOutput -> return (Error error: GraceResult<DiffDto>) |> renderOutput parseResult
                        | Some _, _ -> return 1
                        | None, Some returnValue when jsonOutput -> return Ok returnValue |> renderOutput parseResult
                        | None, _ when silent parseResult -> return 0
                        | None, returnValue ->
                            returnValue
                            |> Option.iter (fun returnValue -> printDiffResults returnValue.ReturnValue)

                            return 0
                else
                    // Other Reference commands retain their existing output behavior.
                    return 0
            | Error error -> return (Error error) |> renderOutput parseResult
        }

    /// Compares the working directory with the named Tag or latest Reference. System.CommandLine would send an exception to stderr
    /// and leave stdout empty, so JSON output returns it as the command's error.
    let private diffToReferenceType (parseResult: ParseResult) (referenceType: ReferenceType) =
        task {
            try
                return! runDiffToReferenceTypeWith referenceDiffOperations parseResult referenceType
            with
            | ex when referenceType = Tag && quietComparison parseResult ->
                reportComparisonError parseResult (ex.GetBaseException().Message)
                return 1
            | ex when parseResult |> json ->
                // A step that was waited on wraps its exception in an AggregateException.
                let cause = ex.GetBaseException()

                return
                    (Error(GraceError.CreateWithException cause cause.Message (getCorrelationId parseResult)): GraceResult<DiffDto>)
                    |> renderOutput parseResult
        }

    /// Executes the promotion handler command by binding ParseResult values to the SDK request and CLI output contract.
    type PromotionHandler() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous promotion handler action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task { return! diffToReferenceType parseResult ReferenceType.Promotion }

    /// Executes the commit handler command by binding ParseResult values to the SDK request and CLI output contract.
    type CommitHandler() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous commit handler action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task { return! diffToReferenceType parseResult ReferenceType.Commit }

    /// Executes the checkpoint handler command by binding ParseResult values to the SDK request and CLI output contract.
    type CheckpointHandler() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous checkpoint handler action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task { return! diffToReferenceType parseResult ReferenceType.Checkpoint }


    /// Executes the save handler command by binding ParseResult values to the SDK request and CLI output contract.
    type SaveHandler() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous save handler action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task { return! diffToReferenceType parseResult ReferenceType.Save }

    /// Executes the tag handler command by binding ParseResult values to the SDK request and CLI output contract.
    type TagHandler() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous tag handler action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task { return! diffToReferenceType parseResult ReferenceType.Tag }

    /// Preserve the existing JSON behavior for SHA-256 and DirectoryVersion comparisons.
    let private runsWorkingTreeDiff parseResult = hasOutput parseResult || quietComparison parseResult

    /// The filtered working copy check and the handler must agree about which comparisons can create a Save.
    let internal directoryIdUsesWorkingTree (parseResult: ParseResult) =
        runsWorkingTreeDiff parseResult
        && isNull (parseResult.GetResult(Options.directoryVersionId2))

    /// A second hash makes the comparison read-only even while Rebase blocks capture.
    let internal shaUsesWorkingTree (parseResult: ParseResult) =
        runsWorkingTreeDiff parseResult
        && isNull (parseResult.GetResult(Options.sha256Hash2))

    /// A single DirectoryVersionId and a single SHA-256 hash use the same working copy.
    module private WorkingTreeDiff =
        /// Select the SDK request after the working copy is ready.
        type Comparison =
            | ById
            | BySha

        /// Keep the caller's first ID whether the second ID is explicit or comes from the working copy.
        let private compareIds (parseResult: ParseResult) (graceIds: GraceIds) secondId =
            Diff.GetDiff(
                GetDiffParameters(
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    DirectoryVersionId1 = parseResult.GetValue(Options.directoryVersionId1),
                    DirectoryVersionId2 = secondId,
                    CorrelationId = graceIds.CorrelationId
                )
            )

        /// Compare the requested hash with another explicit hash or the captured root.
        let private compareHashes (parseResult: ParseResult) (graceIds: GraceIds) secondHash =
            Diff.GetDiffBySha256Hash(
                GetDiffBySha256HashParameters(
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    Sha256Hash1 = parseResult.GetValue(Options.sha256Hash1),
                    Sha256Hash2 = secondHash,
                    CorrelationId = graceIds.CorrelationId
                )
            )

        /// Explicit pairs bypass write Branch resolution and capture.
        let run (parseResult: ParseResult) comparison =
            task {
                if parseResult |> verbose then
                    printParseResult parseResult

                match Validations.CommonValidations parseResult with
                | Error error -> return (Error error) |> renderOutput parseResult
                | Ok _ when not (runsWorkingTreeDiff parseResult) -> return 0
                | Ok _ when
                    (comparison = ById && not (directoryIdUsesWorkingTree parseResult))
                    || (comparison = BySha && not (shaUsesWorkingTree parseResult))
                    ->
                    let graceIds = getNormalizedIdsAndNames parseResult

                    let! result =
                        match comparison with
                        | ById -> compareIds parseResult graceIds (parseResult.GetValue(Options.directoryVersionId2))
                        | BySha -> compareHashes parseResult graceIds (parseResult.GetValue(Options.sha256Hash2))

                    match result with
                    | Ok value ->
                        if not (silent parseResult) then
                            printDiffResults value.ReturnValue

                        return 0
                    | Error error when quietComparison parseResult ->
                        reportComparisonError parseResult error.Error
                        return 1
                    | Error error when comparison = BySha ->
                        logToAnsiConsole Colors.Error $"Failed to get diff by sha256 hash. {error}"
                        return 1
                    | Error error ->
                        logToAnsiConsole Colors.Error $"Error submitting diff: {error.Error}"

                        return 1
                | Ok _ ->
                    let! graceIds = getDirectoryWriteIds parseResult

                    if runsWorkingTreeDiff parseResult then
                        let command = if comparison = ById then "directoryid" else "sha"
                        let fileErrors = ConcurrentQueue<string>()

                        use _fileErrors =
                            if comparison = ById || quietComparison parseResult then
                                collectFileErrors fileErrors
                            else
                                null

                        // The diff is printed after the progress display closes.
                        let fetchedDiff = ref None

                        let compareWorkingTree () =
                            (progressForOutput parseResult)
                                .Columns(progressColumns)
                                .StartAsync(fun progressContext ->
                                    task {
                                        let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading Grace index file.[/]")

                                        let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Scanning working directory for changes.[/]", autoStart = false)

                                        let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating new directory verions.[/]", autoStart = false)

                                        let t3 =
                                            progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading changed files to object storage.[/]", autoStart = false)

                                        let t4 = progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading new directory versions.[/]", autoStart = false)

                                        let t5 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating a save reference.[/]", autoStart = false)

                                        let t6 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending diff request to server.[/]", autoStart = false)

                                        let mutable rootDirectoryId = DirectoryVersionId.Empty
                                        let mutable rootDirectorySha256Hash = Sha256Hash String.Empty

                                        // Watch supplies the current root. Otherwise scan the working copy before comparing.
                                        match! watchStatusForPublication () with
                                        | Some graceWatchStatus ->
                                            t0.Value <- 100.0
                                            t1.Value <- 100.0
                                            t2.Value <- 100.0
                                            t3.Value <- 100.0
                                            t4.Value <- 100.0
                                            t5.Value <- 100.0
                                            rootDirectoryId <- graceWatchStatus.RootDirectoryId
                                            rootDirectorySha256Hash <- graceWatchStatus.RootDirectorySha256Hash
                                        | None ->
                                            let! previousGraceStatus = readGraceStatusFile ()
                                            t0.Value <- 100.0
                                            t1.StartTask()
                                            let! differences = scanForStatusUpdate previousGraceStatus
                                            stopOnFileErrors fileErrors
                                            let! newFileVersions = copyUpdatedFilesToObjectCache t1 previousGraceStatus differences
                                            stopOnFileErrors fileErrors
                                            t1.Value <- 100.0

                                            t2.StartTask()

                                            let! (updatedGraceStatus, newDirectoryVersions) =
                                                getNewGraceStatusAndDirectoryVersions previousGraceStatus differences

                                            stopOnFileErrors fileErrors
                                            rootDirectoryId <- updatedGraceStatus.RootDirectoryId
                                            rootDirectorySha256Hash <- updatedGraceStatus.RootDirectorySha256Hash
                                            t2.Value <- 100.0

                                            t3.StartTask()

                                            let getUploadMetadataForFilesParameters =
                                                GetUploadMetadataForFilesParameters(
                                                    BranchId = graceIds.BranchIdString,
                                                    OwnerId = graceIds.OwnerIdString,
                                                    OwnerName = graceIds.OwnerName,
                                                    OrganizationId = graceIds.OrganizationIdString,
                                                    OrganizationName = graceIds.OrganizationName,
                                                    RepositoryId = graceIds.RepositoryIdString,
                                                    RepositoryName = graceIds.RepositoryName,
                                                    CorrelationId = getCorrelationId parseResult,
                                                    FileVersions =
                                                        (newFileVersions
                                                         |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                                                         |> Seq.toArray)
                                                )

                                            let! uploadResult = uploadFilesToObjectStorage getUploadMetadataForFilesParameters
                                            stopOnFileErrors fileErrors

                                            let uploadedFileVersions =
                                                match uploadResult with
                                                | Ok returnValue -> returnValue.ReturnValue
                                                | Error error ->
                                                    raise (InvalidOperationException($"Failed to upload changed files to object storage. {error.Error}"))

                                            t3.Value <- 100.0

                                            t4.StartTask()

                                            if (newDirectoryVersions.Count > 0) then
                                                (task {
                                                    let saveParameters = directoryWriteParameters graceIds (getCorrelationId parseResult)

                                                    let! savedDirectoryVersionsResult =
                                                        getSavedDirectoryVersionsForSave
                                                            previousGraceStatus
                                                            newDirectoryVersions
                                                            uploadedFileVersions
                                                            (getCorrelationId parseResult)

                                                    let savedDirectoryVersions =
                                                        match savedDirectoryVersionsResult with
                                                        | Ok returnValue -> returnValue
                                                        | Error error ->
                                                            raise (InvalidOperationException($"Failed to retrieve saved directory versions. {error.Error}"))

                                                    saveParameters.DirectoryVersions <-
                                                        applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                                                            uploadedFileVersions
                                                            savedDirectoryVersions
                                                            newDirectoryVersions

                                                    match! DirectoryVersion.SaveDirectoryVersions saveParameters with
                                                    | Ok returnValue -> retainSavedReferences newDirectoryVersions saveParameters.DirectoryVersions
                                                    | Error error ->
                                                        raise (InvalidOperationException($"Failed to upload new directory versions. {error.Error}"))
                                                })
                                                    .Wait()

                                            t4.Value <- 100.0

                                            t5.StartTask()

                                            if newDirectoryVersions.Count > 0 then
                                                let updatedGraceStatus = syncGraceStatusRootDirectoryHash updatedGraceStatus

                                                (task {
                                                    match!
                                                        createSaveReference
                                                            (getRootDirectoryVersion updatedGraceStatus)
                                                            $"Created during `grace diff {command}` operation."
                                                            (getCorrelationId parseResult)
                                                    with
                                                    | Ok saveReference -> ()
                                                    | Error error -> raise (InvalidOperationException($"Failed to create a save reference. {error.Error}"))
                                                })
                                                    .Wait()

                                                do! applyGraceStatusIncremental updatedGraceStatus newDirectoryVersions differences

                                            t5.Value <- 100.0

                                        t6.StartTask()

                                        let! id, sha, libraries = workingTreeDiffSource rootDirectoryId rootDirectorySha256Hash

                                        let! result =
                                            match comparison with
                                            | ById -> compareIds parseResult graceIds id
                                            | BySha -> compareHashes parseResult graceIds sha

                                        match result with
                                        | Ok returnValue -> fetchedDiff.Value <- Some(workingTreeResult libraries returnValue.ReturnValue)
                                        | Error error when quietComparison parseResult -> reportComparisonError parseResult error.Error
                                        | Error error when comparison = ById -> logToAnsiConsole Colors.Error $"Error submitting diff: {error.Error}"
                                        | Error error -> logToAnsiConsole Colors.Error $"Failed to get diff by sha256 hash. {error}"

                                        t6.Value <- 100.0
                                    })

                        match! runWorkingTreeDiff (getCorrelationId parseResult) compareWorkingTree with
                        | Error error when quietComparison parseResult ->
                            reportComparisonError parseResult error.Error
                            return 1
                        | Error error -> return (Error error) |> renderOutput parseResult
                        | Ok() ->
                            match fetchedDiff.Value with
                            | Some diff ->
                                if not (silent parseResult) then
                                    printDiffResults diff

                                return 0
                            | None -> return 1
                    else
                        return 0
            }

    /// Compare two explicit DirectoryVersions or compare one with the current working copy.
    type DirectoryIdHandler() =
        inherit AsynchronousCommandLineAction()

        /// Report capture failures after progress closes and never compare against a stale root.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    return! WorkingTreeDiff.run parseResult WorkingTreeDiff.ById
                with ex when directoryIdUsesWorkingTree parseResult || quietComparison parseResult ->
                    reportComparisonError parseResult (ex.GetBaseException().Message)
                    return 1
            }

    /// Compare SHA-256 hashes using the existing working copy preparation.
    type ShaHandler() =
        inherit AsynchronousCommandLineAction()

        /// Use the working copy hash when the caller omits the second hash.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    return! WorkingTreeDiff.run parseResult WorkingTreeDiff.BySha
                with ex when quietComparison parseResult ->
                    reportComparisonError parseResult (ex.GetBaseException().Message)
                    return 1
            }

    /// Compare both explicit BLAKE3 hashes even when the caller suppresses output.
    type Blake3Handler() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous blake3 handler action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                if parseResult |> verbose then
                    printParseResult parseResult

                let validateIncomingParameters = parseResult |> Validations.CommonValidations

                match validateIncomingParameters with
                | Ok _ ->
                    let graceIds = getNormalizedIdsAndNames parseResult

                    if hasOutput parseResult || json parseResult || quietComparison parseResult then
                        let blake3Hash1 = parseResult.GetValue(Options.blake3Hash1)
                        let blake3Hash2 = parseResult.GetValue(Options.blake3Hash2)

                        let getDiffByBlake3HashParameters =
                            GetDiffByBlake3HashParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                Blake3Hash1 = blake3Hash1,
                                Blake3Hash2 = blake3Hash2,
                                CorrelationId = graceIds.CorrelationId
                            )

                        match! Diff.GetDiffByBlake3Hash(getDiffByBlake3HashParameters) with
                        | Ok returnValue ->
                            if parseResult |> json then
                                return Ok returnValue |> renderOutput parseResult
                            else
                                if not (silent parseResult) then
                                    printDiffResults returnValue.ReturnValue

                                return 0
                        | Error error ->
                            if parseResult |> json then
                                return Error error |> renderOutput parseResult
                            elif quietComparison parseResult then
                                reportComparisonError parseResult error.Error
                                return 1
                            else
                                logToAnsiConsole Colors.Error $"Failed to get diff by BLAKE3 hash. {Markup.Escape(error.Error)}"

                                if parseResult |> verbose then
                                    logToAnsiConsole Colors.Verbose (serialize error)

                                return 1
                    else
                        return 0
                | Error error -> return (Error error) |> renderOutput parseResult
            }

    let Build =
        /// Adds options or child commands to a command definition.
        let addCommonOptions (command: Command) =
            command
            |> addOption Options.ownerName
            |> addOption Options.ownerId
            |> addOption Options.organizationName
            |> addOption Options.organizationId
            |> addOption Options.repositoryName
            |> addOption Options.repositoryId

        /// Adds options or child commands to a command definition.
        let addBranchOptions (command: Command) = command |> addOption Options.branchName |> addOption Options.branchId

        let diffCommand = new Command("diff", Description = "Displays the difference between two versions of your repository.")

        let promotionCommand =
            new Command("promotion", Description = "Displays the difference between the promotion that this branch is based on and your current version.")
            |> addCommonOptions
            |> addBranchOptions

        promotionCommand.Action <- PromotionHandler()
        diffCommand.Subcommands.Add(promotionCommand)

        let commitCommand =
            new Command("commit", Description = "Displays the difference between the most recent commit and your current version.")
            |> addCommonOptions
            |> addBranchOptions

        commitCommand.Action <- CommitHandler()
        diffCommand.Subcommands.Add(commitCommand)

        let checkpointCommand =
            new Command("checkpoint", Description = "Displays the difference between the most recent checkpoint and your current version.")
            |> addCommonOptions
            |> addBranchOptions

        checkpointCommand.Action <- CheckpointHandler()
        diffCommand.Subcommands.Add(checkpointCommand)

        let saveCommand =
            new Command("save", Description = "Displays the difference between the most recent save and your current version.")
            |> addCommonOptions
            |> addBranchOptions

        saveCommand.Action <- SaveHandler()
        diffCommand.Subcommands.Add(saveCommand)

        let tagCommand =
            new Command("tag", Description = "Displays the difference between the specified tag and your current version.")
            |> addCommonOptions
            |> addBranchOptions
            |> addOption Options.tag

        tagCommand.Action <- TagHandler()
        diffCommand.Subcommands.Add(tagCommand)

        let directoryIdCommand =
            new Command(
                "directoryid",
                Description = "Compares two DirectoryVersions. With one ID, compares against the working copy and creates a Save if needed."
            )
            |> addCommonOptions
            |> addOption Options.directoryVersionId1
            |> addOption Options.directoryVersionId2

        directoryIdCommand.Action <- DirectoryIdHandler()
        diffCommand.Subcommands.Add(directoryIdCommand)

        let shaCommand =
            new Command(
                "sha",
                Description =
                    "Displays the difference between two versions, specified by partial or full SHA-256 hash. If a second SHA-256 value is not supplied, the current branch's root SHA-256 hash will be used."
            )
            |> addCommonOptions
            |> addOption Options.sha256Hash1
            |> addOption Options.sha256Hash2

        shaCommand.Action <- ShaHandler()
        diffCommand.Subcommands.Add(shaCommand)

        let blake3Command =
            new Command("blake3", Description = "Displays the difference between two versions, specified by partial or full BLAKE3 hash.")
            |> addCommonOptions
            |> addOption Options.blake3Hash1
            |> addOption Options.blake3Hash2

        blake3Command.Action <- Blake3Handler()
        diffCommand.Subcommands.Add(blake3Command)

        diffCommand
