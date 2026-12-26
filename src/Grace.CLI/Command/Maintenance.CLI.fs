namespace Grace.CLI.Command

open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Services
open Grace.Shared.Parameters.Storage
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Spectre.Console
open System
open System.Collections.Concurrent
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Linq
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open System.Collections.Generic
open NodaTime

/// Groups the maintenance command parser, handlers, and output helpers.
module Maintenance =

    /// Defines the options parsed by the maintenance command handlers.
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
            new Option<String>(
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
            new Option<String>(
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
                Description = "The repository's ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> RepositoryId.Empty)
            )

        let repositoryName =
            new Option<String>(
                OptionName.RepositoryName,
                [| "-n" |],
                Required = false,
                Description = "The name of the repository. [default: current repository]",
                Arity = ArgumentArity.ExactlyOne
            )

        let listDirectories =
            new Option<bool>(
                OptionName.ListDirectories,
                Required = false,
                Description = "Show a list of directories in the Grace Index. [default: true]",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> true)
            )

        let listFiles =
            new Option<bool>(
                OptionName.ListFiles,
                Required = false,
                Description = $"Show a list of files in the Grace Index. Implies {OptionName.ListDirectories}. [default: true]",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> true)
            )

        let path =
            new Option<string>(
                "path",
                Required = false,
                Description = "The relative path to list. Wildcards ? and * are permitted. [default: *.*]",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> "*.*")
            )

        let journalState =
            new Option<string>(
                "--state",
                Required = false,
                Description = "Filter Watch journal rows by derived state: all, applied, or pending. [default: all]",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> "all")
            )

        let journalPath =
            new Option<string>(
                "--path",
                Required = false,
                Description = "Filter Watch journal rows by repository-relative path when row path metadata is available.",
                Arity = ArgumentArity.ZeroOrOne
            )

        let journalLimit =
            new Option<int>(
                "--limit",
                Required = false,
                Description = "Maximum number of Watch journal rows to inspect. [default: 100]",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> 100)
            )

    /// Tries to map get root sha256 hash and returns a GraceError instead of throwing on unsupported input.
    let private tryGetRootSha256Hash (graceStatus: GraceStatus) =
        let rootHashFromIndex =
            graceStatus.Index.Values
            |> Seq.tryFind (fun directoryVersion -> directoryVersion.RelativePath = Constants.RootDirectoryPath)
            |> Option.map (fun directoryVersion -> directoryVersion.Sha256Hash)

        let rootHashFromStatusMeta =
            if String.IsNullOrWhiteSpace(graceStatus.RootDirectorySha256Hash) then
                None
            else
                Some graceStatus.RootDirectorySha256Hash

        rootHashFromIndex
        |> Option.orElse rootHashFromStatusMeta

    /// Tries to map get root blake3 hash and returns a GraceError instead of throwing on unsupported input.
    let private tryGetRootBlake3Hash (graceStatus: GraceStatus) =
        let rootHashFromIndex =
            graceStatus.Index.Values
            |> Seq.tryFind (fun directoryVersion -> directoryVersion.RelativePath = Constants.RootDirectoryPath)
            |> Option.map (fun directoryVersion -> directoryVersion.Blake3Hash)

        let rootHashFromStatusMeta =
            if String.IsNullOrWhiteSpace(string graceStatus.RootDirectoryBlake3Hash) then
                None
            else
                Some graceStatus.RootDirectoryBlake3Hash

        rootHashFromIndex
        |> Option.orElse rootHashFromStatusMeta

    /// Writes the root version hash summary: BLAKE3 by default, SHA-256 only with --show-sha256.
    /// When the BLAKE3 root hash is missing, the line says so; SHA-256 never stands in for it.
    let private writeRootHashSummary (parseResult: ParseResult) (graceStatus: GraceStatus) =
        let rootBlake3Hash =
            tryGetRootBlake3Hash graceStatus
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let rootSha256Hash =
            tryGetRootSha256Hash graceStatus
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let summary = HashOptions.formatRootVersionHashSummary (HashOptions.bindVersionHashDisplayMode parseResult) rootBlake3Hash rootSha256Hash

        match rootBlake3Hash, rootSha256Hash with
        | Some _, _ -> AnsiConsole.MarkupLine($"[{Colors.Highlighted}]{summary}[/]")
        | None, Some _ -> AnsiConsole.MarkupLine($"[{Colors.Error}]{summary}[/]")
        | None, None -> AnsiConsole.MarkupLine($"[{Colors.Error}]Root BLAKE3 version hash: unavailable (root directory entry missing).[/]")

    /// Converts command data into the required shape.
    let private toStatsDto (graceStatus: GraceStatus) : LocalOutputDto.MaintenanceStatsDto =
        let directoryCount = graceStatus.Index.Count

        let fileCount =
            graceStatus
                .Index
                .Values
                .Select(fun directoryVersion -> directoryVersion.Files.Count)
                .Sum()

        let totalFileSize = graceStatus.Index.Values.Sum(fun directoryVersion -> directoryVersion.Files.Sum(fun f -> int64 f.Size))

        {
            DirectoryCount = directoryCount
            FileCount = fileCount
            TotalFileSize = totalFileSize
            RootSha256Hash =
                tryGetRootSha256Hash graceStatus
                |> Option.map string
            RootBlake3Hash =
                tryGetRootBlake3Hash graceStatus
                |> Option.map string
        }

    /// Converts command data into the required shape.
    let private toListContentsDto listDirectories listFiles (graceStatus: GraceStatus) : LocalOutputDto.MaintenanceListContentsDto =
        let directories =
            if listDirectories then
                graceStatus.Index.Values
                |> Seq.sortBy (fun directoryVersion -> directoryVersion.RelativePath)
                |> Seq.map (fun directoryVersion ->
                    let files =
                        if listFiles then
                            directoryVersion.Files
                            |> Seq.sortBy (fun file -> file.RelativePath)
                            |> Seq.map (fun file ->
                                {
                                    LocalOutputDto.MaintenanceListContentsFileDto.RelativePath = string file.RelativePath
                                    FileName = file.FileInfo.Name
                                    Sha256Hash = string file.Sha256Hash
                                    Blake3Hash = string file.Blake3Hash
                                    Size = int64 file.Size
                                    LastWriteTimeUtc = file.LastWriteTimeUtc
                                }: LocalOutputDto.MaintenanceListContentsFileDto)
                            |> Seq.toArray
                        else
                            Array.empty

                    ({
                         LocalOutputDto.MaintenanceListContentsDirectoryDto.RelativePath = string directoryVersion.RelativePath
                         DirectoryVersionId = directoryVersion.DirectoryVersionId
                         Sha256Hash = string directoryVersion.Sha256Hash
                         Blake3Hash = string directoryVersion.Blake3Hash
                         Size = int64 directoryVersion.Size
                         LastWriteTimeUtc = directoryVersion.LastWriteTimeUtc
                         Files = files
                     }: LocalOutputDto.MaintenanceListContentsDirectoryDto))
                |> Seq.toArray
            else
                Array.empty

        { Summary = toStatsDto graceStatus; Directories = directories }

    /// Converts command data into the required shape.
    let private toScanDto (differences: List<FileSystemDifference>) (newDirectoryVersions: List<LocalDirectoryVersion>) : LocalOutputDto.MaintenanceScanDto =
        {
            DifferenceCount = differences.Count
            Differences =
                differences
                |> Seq.map (fun difference ->
                    ({
                         LocalOutputDto.MaintenanceScanDifferenceDto.DifferenceType = getDiscriminatedUnionCaseName difference.DifferenceType
                         FileSystemEntryType = getDiscriminatedUnionCaseName difference.FileSystemEntryType
                         RelativePath = string difference.RelativePath
                     }: LocalOutputDto.MaintenanceScanDifferenceDto))
                |> Seq.toArray
            NewDirectoryVersionCount = newDirectoryVersions.Count
            NewDirectoryVersions =
                newDirectoryVersions
                |> Seq.map (fun directoryVersion ->
                    ({
                         LocalOutputDto.MaintenanceScanDirectoryVersionDto.DirectoryVersionId = directoryVersion.DirectoryVersionId
                         RelativePath = string directoryVersion.RelativePath
                         Sha256Hash = string directoryVersion.Sha256Hash
                         Blake3Hash = string directoryVersion.Blake3Hash
                     }: LocalOutputDto.MaintenanceScanDirectoryVersionDto))
                |> Seq.toArray
        }

    /// Converts one durable Watch journal row into the maintenance command output contract.
    let private toJournalRowDto (row: Grace.CLI.LocalStateDb.WatchJournalRow) : LocalOutputDto.MaintenanceJournalRowDto =
        {
            Sequence = row.Sequence
            CreatedAtUnixTicks = row.CreatedAtUnixTicks
            State = $"{row.State}".ToLowerInvariant()
            DifferenceType = row.DifferenceType
            FileSystemEntryType = row.EntryType
            RelativePath = row.RelativePath
            QuarantineReason = row.QuarantineReason
        }

    /// Converts a Watch journal diagnostic snapshot into the maintenance command output contract.
    let private toShowJournalDto (snapshot: Grace.CLI.LocalStateDb.WatchJournalSnapshot) : LocalOutputDto.MaintenanceShowJournalDto =
        {
            DbPath = snapshot.DbPath
            AppliedThroughSequence = snapshot.AppliedThroughSequence
            AllocatedSequence = snapshot.AllocatedSequence
            TotalRows = snapshot.TotalRows
            RowCount = snapshot.RowCount
            StateFilter = snapshot.StateFilter
            PathFilter = snapshot.PathFilter
            Limit = snapshot.Limit
            Rows = snapshot.Rows |> Array.map toJournalRowDto
        }

    /// Converts a scoped Watch journal reset result into the maintenance command output contract.
    let private toClearJournalDto (result: Grace.CLI.LocalStateDb.ClearWatchJournalResult) : LocalOutputDto.MaintenanceClearJournalDto =
        {
            DbPath = result.DbPath
            RowsDeleted = result.RowsDeleted
            AppliedThroughSequenceBefore = result.AppliedThroughSequenceBefore
            AppliedThroughSequenceAfter = result.AppliedThroughSequenceAfter
            AllocatedSequenceBefore = result.AllocatedSequenceBefore
            AllocatedSequenceAfter = result.AllocatedSequenceAfter
        }

    /// Renders local json results only when the selected output mode includes human-readable console text.
    let private renderLocalJson parseResult dto =
        Ok(GraceReturnValue.Create dto (getCorrelationId parseResult))
        |> renderOutput parseResult

    /// Emits a maintenance command failure through the selected output mode.
    let private renderMaintenanceError parseResult message =
        if parseResult |> json then
            GraceError.Create message (getCorrelationId parseResult)
            |> writeJsonErrorStdout
        else
            logToAnsiConsole Colors.Error message

        -1

    /// Prints upload errors followed by the number of files that failed.
    let private reportFailedFileUploads (uploadErrors: ConcurrentQueue<GraceError>) (uploadUrlErrors: ConcurrentQueue<GraceError>) failedFiles =
        for error in Seq.append uploadUrlErrors uploadErrors do
            AnsiConsole.MarkupLine($"[{Colors.Error}]{error.Error.EscapeMarkup()}[/]")

        if failedFiles > 0 then
            AnsiConsole.MarkupLine($"[{Colors.Error}]Files that failed to upload: {failedFiles}.[/]")

    /// Follows every upload failure. Local status is saved before uploading, so scan can't show that the server is missing content.
    [<Literal>]
    let private UploadRetryGuidance =
        "Local status is already saved, so 'grace maintenance scan' may show no changes. Run 'grace maintenance update-index' again to upload what is missing."

    /// The reads, writes, and uploads that update-index makes outside its own memory. Tests replace them with in-memory ones.
    type internal UpdateIndexOperations =
        {
            ObjectStorageProvider: ObjectStorageProvider
            ReadStatus: unit -> Task<GraceStatus>
            /// Scans the working directory, and reuses entries from the previous status that haven't changed.
            ComputeStatus: GraceStatus -> Task<GraceStatus>
            WriteStatus: GraceStatus -> Task<unit>
            /// Copies one file into the object cache unless it's already there.
            CacheFile: LocalFileVersion -> unit
            WriteObjectCacheIndex: IEnumerable<LocalDirectoryVersion> -> Task<unit>
            /// Returns upload addresses for the files that object storage doesn't have yet.
            GetUploadMetadata: FileVersion array -> Task<GraceResult<List<Grace.Shared.Parameters.Storage.UploadMetadata>>>
            UploadFile: FileVersion -> Uri -> Task<GraceResult<string>>
            SaveDirectoryVersions: List<DirectoryVersion> -> Task<GraceResult<string>>
        }

    /// Connects update-index to the current repository's local state, object storage, and Grace Server.
    let private updateIndexOperations (parseResult: ParseResult) (graceIds: GraceIds) : UpdateIndexOperations =
        let correlationId = getCorrelationId parseResult

        {
            ObjectStorageProvider = Current().ObjectStorageProvider
            ReadStatus = readGraceStatusFile
            ComputeStatus = fun previousGraceStatus -> createNewGraceStatusFile previousGraceStatus parseResult
            WriteStatus = writeGraceStatusFile
            CacheFile =
                fun fileVersion ->
                    let fullObjectPath = fileVersion.FullObjectPath

                    if not <| File.Exists(fullObjectPath) then
                        Directory.CreateDirectory(Path.GetDirectoryName(fullObjectPath))
                        |> ignore // If the directory already exists, this will do nothing.

                        File.Copy(Path.Combine(Current().RootDirectory, fileVersion.RelativePath), fullObjectPath)
            WriteObjectCacheIndex = upsertObjectCache
            GetUploadMetadata =
                fun fileVersions ->
                    Storage.GetUploadMetadataForFiles(
                        GetUploadMetadataForFilesParameters(
                            BranchId = graceIds.BranchIdString,
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = correlationId,
                            FileVersions = fileVersions
                        )
                    )
            UploadFile =
                fun fileVersion blobUriWithSasToken -> Storage.SaveFileToObjectStorage (Current().RepositoryId) fileVersion blobUriWithSasToken correlationId
            SaveDirectoryVersions =
                fun directoryVersions ->
                    let parameters = directoryWriteParameters graceIds correlationId
                    parameters.DirectoryVersions <- directoryVersions
                    DirectoryVersion.SaveDirectoryVersions parameters
        }

    /// Runs the same update-index steps in every output mode. The mode decides only what is printed.
    let internal runUpdateIndex (operations: UpdateIndexOperations) (parseResult: ParseResult) =
        task {
            // `--select` prints JSON even when the output format is Normal or Verbose.
            let isJson = parseResult |> json
            let showOutput = parseResult |> hasOutput && not isJson
            let showVerbose = parseResult |> verbose && not isJson

            let progressDisplay =
                if showOutput then
                    progress
                else
                    AnsiConsole
                        .Create(AnsiConsoleSettings(Out = AnsiConsoleOutput(TextWriter.Null)))
                        .Progress(AutoRefresh = false)

            let fileUploadErrors = ConcurrentQueue<GraceError>()
            let uploadUrlErrors = ConcurrentQueue<GraceError>()
            let skippedFiles = ref 0
            let directoryVersionErrors = ConcurrentQueue<GraceError>()

            let! graceStatus =
                progressDisplay
                    .Columns(progressColumns)
                    .StartAsync(fun progressContext ->
                        task {
                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading existing Grace index file.[/]")

                            let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Computing new Grace index file.[/]", autoStart = false)

                            let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Writing new Grace index file.[/]", autoStart = false)

                            let t3 = progressContext.AddTask($"[{Color.DodgerBlue1}]Ensure files are in the object cache.[/]", autoStart = false)

                            let t4 = progressContext.AddTask($"[{Color.DodgerBlue1}]Ensure object cache index is up-to-date.[/]", autoStart = false)

                            let t5 = progressContext.AddTask($"[{Color.DodgerBlue1}]Ensure files are uploaded to object storage.[/]", autoStart = false)

                            let t6 =
                                progressContext.AddTask($"[{Color.DodgerBlue1}]Ensure directory versions are uploaded to Grace Server.[/]", autoStart = false)

                            // Read the existing Grace status file.
                            t0.Increment(0.0)
                            let! previousGraceStatus = operations.ReadStatus()
                            t0.Increment(100.0)

                            // Compute the new Grace status file, based on the contents of the working directory.
                            t1.StartTask()
                            let! graceStatus = operations.ComputeStatus previousGraceStatus
                            t1.Value <- 100.0

                            // Write the new Grace status file to disk before uploading anything. If an upload fails or the run is
                            //   interrupted, the next run checks every file and directory version again and uploads what is missing.
                            t2.StartTask()
                            do! operations.WriteStatus graceStatus
                            t2.Value <- 100.0

                            // Ensure all files are in the object cache.
                            t3.StartTask()
                            let fileVersions = ConcurrentDictionary<RelativePath, LocalFileVersion>()

                            // Loop through the local directory versions, and populate fileVersions with all of the files in the repo.
                            Parallel.ForEach(
                                graceStatus.Index.Values,
                                Constants.ParallelOptions,
                                (fun (ldv: LocalDirectoryVersion) ->
                                    for fileVersion in ldv.Files do
                                        fileVersions.TryAdd(fileVersion.RelativePath, fileVersion)
                                        |> ignore)
                            )
                            |> ignore

                            let incrementAmount = 100.0 / double fileVersions.Count

                            // Loop through the files, and copy them to the object cache if they don't already exist.
                            Parallel.ForEach(
                                fileVersions.Values,
                                Constants.ParallelOptions,
                                (fun (fileVersion: LocalFileVersion) ->
                                    operations.CacheFile fileVersion
                                    t3.Increment(incrementAmount))
                            )
                            |> ignore

                            t3.Value <- 100.0

                            // Ensure the object cache index is up-to-date.
                            t4.StartTask()
                            do! operations.WriteObjectCacheIndex graceStatus.Index.Values
                            t4.Value <- 100.0

                            // Ensure all files are uploaded to object storage.
                            t5.StartTask()

                            match operations.ObjectStorageProvider with
                            | ObjectStorageProvider.Unknown -> ()
                            | AzureBlobStorage ->
                                if showVerbose then
                                    logToAnsiConsole Colors.Verbose "Uploading files to Azure Blob Storage."

                                // Breaking the uploads into chunks allows us to interleave checking to see if files are already uploaded with actually uploading them when they haven't been.
                                let chunkSize = 32
                                let fileVersionGroups = fileVersions.Values.Chunk(chunkSize)

                                // Loop through the groups of file versions, and upload files that aren't already in object storage.
                                do!
                                    Parallel.ForEachAsync(
                                        fileVersionGroups,
                                        Constants.ParallelOptions,
                                        (fun (fileVersions: LocalFileVersion array) ct ->
                                            ValueTask(
                                                task {
                                                    match!
                                                        operations.GetUploadMetadata
                                                            (
                                                                fileVersions
                                                                |> Array.map (fun fileVersion -> fileVersion.ToFileVersion)
                                                            )
                                                        with
                                                    | Ok graceReturnValue ->
                                                        let uploadMetadata = graceReturnValue.ReturnValue
                                                        // Increment the counter for the files that we don't have to upload.
                                                        t5.Increment(
                                                            incrementAmount
                                                            * double (fileVersions.Length - uploadMetadata.Count)
                                                        )

                                                        let filesIndexedByIdentity =
                                                            Dictionary<RelativePath * Sha256Hash * Blake3Hash, LocalFileVersion>(
                                                                fileVersions.Select (fun fileVersion ->
                                                                    KeyValuePair(localFileVersionIdentity fileVersion, fileVersion))
                                                            )

                                                        // Upload the files in this chunk to object storage.
                                                        do!
                                                            Parallel.ForEachAsync(
                                                                uploadMetadata,
                                                                Constants.ParallelOptions,
                                                                (fun upload ct ->
                                                                    ValueTask(
                                                                        task {
                                                                            let fileVersion =
                                                                                filesIndexedByIdentity[uploadMetadataIdentity upload]
                                                                                    .ToFileVersion

                                                                            let! result = operations.UploadFile fileVersion upload.BlobUriWithSasToken

                                                                            // Increment the counter for each file that we do upload.
                                                                            t5.Increment(incrementAmount)

                                                                            match result with
                                                                            | Ok _ -> ()
                                                                            | Error error -> fileUploadErrors.Enqueue(error)
                                                                        }
                                                                    ))
                                                            )

                                                    | Error error ->
                                                        uploadUrlErrors.Enqueue(error)

                                                        // These files are never sent, because the server didn't provide their upload URLs.
                                                        Interlocked.Add(skippedFiles, fileVersions.Length)
                                                        |> ignore
                                                }
                                            ))
                                    )

                                if showVerbose
                                   && fileUploadErrors.IsEmpty
                                   && uploadUrlErrors.IsEmpty then
                                    logToAnsiConsole Colors.Verbose "All files uploaded successfully."
                            | AWSS3 -> ()
                            | GoogleCloudStorage -> ()

                            t5.Value <- 100.0

                            // Ensure all directory versions are uploaded to Grace Server.
                            t6.StartTask()

                            if showVerbose then
                                logToAnsiConsole Colors.Verbose "Uploading new directory versions to the server."

                            let chunkSize = 16
                            let succeeded = ConcurrentQueue<GraceReturnValue<string>>()
                            let incrementAmount = 100.0 / double graceStatus.Index.Count

                            // We'll segment the uploads by the number of segments in the path,
                            //   so we process the deepest paths first, and the new children exist before the parent is created.
                            //   Within each segment group, we'll parallelize the processing for performance.
                            let segmentGroups =
                                graceStatus
                                    .Index
                                    .Values
                                    .GroupBy(fun dv -> countSegments dv.RelativePath)
                                    .OrderByDescending(fun group -> group.Key)

                            for group in segmentGroups do
                                let directoryVersionGroups = group.Chunk(chunkSize)
                                let parallelOptions = System.Threading.Tasks.ParallelOptions(MaxDegreeOfParallelism = 3)

                                do!
                                    Parallel.ForEachAsync(
                                        directoryVersionGroups,
                                        parallelOptions,
                                        (fun (directoryVersionGroup: LocalDirectoryVersion array) (ct: CancellationToken) ->
                                            ValueTask(
                                                task {
                                                    match!
                                                        operations.SaveDirectoryVersions
                                                            (
                                                                directoryVersionGroup
                                                                    .Select(fun dv -> dv.ToDirectoryVersion)
                                                                    .ToList()
                                                            )
                                                        with
                                                    | Ok result -> succeeded.Enqueue(result)
                                                    | Error error -> directoryVersionErrors.Enqueue(error)

                                                    t6.Increment(
                                                        incrementAmount
                                                        * double directoryVersionGroup.Length
                                                    )
                                                }
                                            ))
                                    )

                            t6.Value <- 100.0

                            if showOutput then
                                AnsiConsole.MarkupLine($"[{Colors.Important}]succeeded: {succeeded.Count}; errors: {directoryVersionErrors.Count}.[/]")

                            return graceStatus
                        })

            let failedFiles = fileUploadErrors.Count + skippedFiles.Value

            let succeeded = failedFiles = 0 && directoryVersionErrors.IsEmpty

            if isJson then
                if succeeded then
                    return renderLocalJson parseResult (toStatsDto graceStatus)
                else
                    // One JSON error has to cover every failure, so it gives the counts and the first cause of each kind.
                    let message =
                        [
                            if failedFiles > 0 then
                                let firstError =
                                    Seq.append uploadUrlErrors fileUploadErrors
                                    |> Seq.head

                                $"Files that failed to upload: {failedFiles}. First error: {firstError.Error}"

                            if not directoryVersionErrors.IsEmpty then
                                let firstError = directoryVersionErrors |> Seq.head
                                $"Directory version batches that failed to upload: {directoryVersionErrors.Count}. First error: {firstError.Error}"

                            UploadRetryGuidance
                        ]
                        |> String.concat Environment.NewLine

                    return renderMaintenanceError parseResult message
            else
                for error in directoryVersionErrors do
                    if showOutput && error.Error.Contains("TRetval") then
                        logToConsole $"********* {error.Error}"

                    AnsiConsole.MarkupLine($"[{Colors.Error}]{error.Error.EscapeMarkup()}[/]")

                if showOutput then
                    let stats = toStatsDto graceStatus

                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of directories scanned: {stats.DirectoryCount}.[/]")

                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of files scanned: {stats.FileCount}; total file size: {stats.TotalFileSize:N0}.[/]")

                    writeRootHashSummary parseResult graceStatus

                reportFailedFileUploads fileUploadErrors uploadUrlErrors failedFiles

                // A refused batch may have saved some of its directory versions, so only batches can be counted.
                if not directoryVersionErrors.IsEmpty then
                    AnsiConsole.MarkupLine($"[{Colors.Error}]Directory version batches that failed to upload: {directoryVersionErrors.Count}.[/]")

                if not succeeded then
                    AnsiConsole.MarkupLine($"[{Colors.Error}]{UploadRetryGuidance}[/]")

                // Minimal and Silent have always failed when the repository has no storage provider. Normal and Verbose haven't.
                let missingProviderFails =
                    not showOutput
                    && operations.ObjectStorageProvider = ObjectStorageProvider.Unknown

                return if succeeded && not missingProviderFails then 0 else -1
        }

    /// Routes the update index command from parsed options through validation, the SDK call, and result rendering.
    let private updateIndexHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then printParseResult parseResult
                let! graceIds = getDirectoryWriteIds parseResult
                return! runUpdateIndex (updateIndexOperations parseResult graceIds) parseResult
            with
            | ex -> return renderMaintenanceError parseResult $"Exception in UpdateIndex: {ExceptionResponse.Create ex}"
        }

    /// Executes the update index command by binding ParseResult values to the SDK request and CLI output contract.
    type UpdateIndex() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous update index action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task { return! updateIndexHandler parseResult }

    /// Executes the scan command by binding ParseResult values to the SDK request and CLI output contract.
    type Scan() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous scan action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                if parseResult |> verbose then printParseResult parseResult

                if parseResult |> json then
                    let! previousGraceStatus = readGraceStatusFile ()
                    let! differences = scanForDifferences previousGraceStatus
                    let! (_, newDirectoryVersions) = getNewGraceStatusAndDirectoryVersions previousGraceStatus differences
                    return renderLocalJson parseResult (toScanDto differences newDirectoryVersions)
                elif parseResult |> hasOutput then
                    let! (differences, newDirectoryVersions) =
                        progress
                            .Columns(progressColumns)
                            .StartAsync(fun progressContext ->
                                task {
                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading Grace index file.[/]")

                                    let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Scanning working directory for changes.[/]", autoStart = false)

                                    let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Computing root directory SHA-256 value.[/]", autoStart = false)

                                    t0.Increment(0.0)
                                    let! previousGraceStatus = readGraceStatusFile ()
                                    t0.Increment(100.0)
                                    t1.StartTask()
                                    t1.Increment(0.0)
                                    let! differences = scanForDifferences previousGraceStatus
                                    t1.Increment(100.0)
                                    t2.StartTask()
                                    t2.Increment(0.0)

                                    let! (newGraceIndex, newDirectoryVersions) = getNewGraceStatusAndDirectoryVersions previousGraceStatus differences

                                    t2.Increment(100.0)
                                    return (differences, newDirectoryVersions)
                                })

                    AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Number of differences: {differences.Count}[/]"

                    for difference in differences do
                        let x = sprintf "%A" difference
                        AnsiConsole.MarkupLine $"[{Colors.Important}]{x}[/]"

                    AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Number of new DirectoryVersions: {newDirectoryVersions.Count}[/]"

                    for ldv in newDirectoryVersions do
                        AnsiConsole.MarkupLine
                            $"[{Colors.Important}]SHA-256: {ldv.Sha256Hash.Substring(0, 8)}; DirectoryId: {ldv.DirectoryVersionId}; RelativePath: {ldv.RelativePath}[/]"

                    return 0
                //AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Root SHA-256 hash: {rootDirectoryVersion.Sha256Hash.Substring(8)}[/]"
                else
                    let! previousGraceStatus = readGraceStatusFile ()
                    let! differences = scanForDifferences previousGraceStatus

                    let! (newGraceIndex, newDirectoryVersions) = getNewGraceStatusAndDirectoryVersions previousGraceStatus differences

                    AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Number of differences: {differences.Count}[/]"

                    for difference in differences do
                        let x = sprintf "%A" difference
                        AnsiConsole.MarkupLine $"[{Colors.Important}]{x}[/]"

                    AnsiConsole.MarkupLine $"[{Colors.Highlighted}]newDirectoryVersions.Count: {newDirectoryVersions.Count}[/]"

                    for ldv in newDirectoryVersions do
                        AnsiConsole.MarkupLine
                            $"[{Colors.Important}]SHA-256: {ldv.Sha256Hash.Substring(0, 8)}; DirectoryId: {ldv.DirectoryVersionId}; RelativePath: {ldv.RelativePath}[/]"

                    return 0
            }

    /// Executes the stats command by binding ParseResult values to the SDK request and CLI output contract.
    type Stats() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous stats action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                if parseResult |> verbose then printParseResult parseResult

                let! graceStatus = readGraceStatusFile ()
                let dto = toStatsDto graceStatus

                if parseResult |> json then
                    return renderLocalJson parseResult dto
                else
                    AnsiConsole.MarkupLine($"[{Colors.Important}]All values taken from the local Grace status file.[/]")
                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of directories: {dto.DirectoryCount}.[/]")

                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of files: {dto.FileCount}; total file size: {dto.TotalFileSize:N0}.[/]")

                    writeRootHashSummary parseResult graceStatus

                    return 0
            }

    /// Executes the list contents command by binding ParseResult values to the SDK request and CLI output contract.
    type ListContents() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous list contents action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                if parseResult |> verbose then printParseResult parseResult

                let listDirectories = parseResult.GetValue(Options.listDirectories)
                let listFiles = parseResult.GetValue(Options.listFiles)

                let! graceStatus = readGraceStatusFile ()
                let dto = toListContentsDto listDirectories listFiles graceStatus

                if parseResult |> json then
                    return renderLocalJson parseResult dto
                else
                    let directoryCount = dto.Summary.DirectoryCount

                    AnsiConsole.MarkupLine($"[{Colors.Important}]All values taken from the local Grace status file.[/]")
                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of directories: {directoryCount}.[/]")

                    AnsiConsole.MarkupLine(
                        $"[{Colors.Highlighted}]Number of files: {dto.Summary.FileCount}; total file size: {dto.Summary.TotalFileSize:N0}.[/]"
                    )

                    writeRootHashSummary parseResult graceStatus

                    if listDirectories then
                        let showSha256 =
                            (HashOptions.bindVersionHashDisplayMode parseResult)
                                .ShowSha256

                        if directoryCount = 0 then
                            AnsiConsole.MarkupLine($"[{Colors.Verbose}]No directory entries found in the local Grace status file.[/]")
                        else
                            let longestRelativePath = getLongestRelativePath graceStatus.Index.Values
                            let additionalSpaces = String.replicate (longestRelativePath - 2) " "
                            let additionalImportantDashes = String.replicate (longestRelativePath + 3) "-"
                            let additionalDeemphasizedDashes = String.replicate 38 "-"

                            let sortedDirectoryVersions = graceStatus.Index.Values.OrderBy(fun dv -> dv.RelativePath)

                            sortedDirectoryVersions
                            |> Seq.iteri (fun i directoryVersion ->
                                AnsiConsole.WriteLine()

                                if i = 0 then
                                    AnsiConsole.MarkupLine(
                                        $"[{Colors.Important}]Last Write Time (UTC)        SHA-256            Size  Path{additionalSpaces}[/][{Colors.Deemphasized}] (DirectoryVersionId)[/]"
                                    )

                                    AnsiConsole.MarkupLine(
                                        $"[{Colors.Important}]-----------------------------------------------------{additionalImportantDashes}[/][{Colors.Deemphasized}] {additionalDeemphasizedDashes}[/]"
                                    )

                                let rightAlignedDirectoryVersionId =
                                    (String.replicate
                                        (longestRelativePath
                                         - directoryVersion.RelativePath.Length)
                                        " ")
                                    + $"({directoryVersion.DirectoryVersionId})"

                                // The root row's SHA-256 is the root version hash, so it follows the same --show-sha256 opt-in as the summary line.
                                let directorySha256Display =
                                    if directoryVersion.RelativePath = Constants.RootDirectoryPath
                                       && not showSha256 then
                                        String.replicate 8 " "
                                    else
                                        getShortSha256Hash directoryVersion.Sha256Hash

                                AnsiConsole.MarkupLine(
                                    $"[{Colors.Highlighted}]{formatDateTimeAligned directoryVersion.LastWriteTimeUtc}   {directorySha256Display}  {directoryVersion.Size, 13:N0}  /{directoryVersion.RelativePath}[/] [{Colors.Deemphasized}] {rightAlignedDirectoryVersionId}[/]"
                                )

                                if listFiles then
                                    let sortedFiles = directoryVersion.Files.OrderBy(fun f -> f.RelativePath)

                                    for file in sortedFiles do
                                        AnsiConsole.MarkupLine(
                                            $"[{Colors.Verbose}]{formatDateTimeAligned file.LastWriteTimeUtc}   {getShortSha256Hash file.Sha256Hash}  {file.Size, 13:N0}  |- {file.FileInfo.Name}[/]"
                                        ))

                    return 0
            }

    /// Executes the show journal command by reading durable Watch journal diagnostics from local state.
    type ShowJournal() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous show journal action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let stateFilter = parseResult.GetValue(Options.journalState)
                    let pathFilter = parseResult.GetValue(Options.journalPath)
                    let limit = parseResult.GetValue(Options.journalLimit)

                    let! snapshot =
                        Grace.CLI.LocalStateDb.readWatchJournalSnapshot
                            (Current().GraceStatusFile)
                            stateFilter
                            (if String.IsNullOrWhiteSpace(pathFilter) then None else Some pathFilter)
                            limit

                    let dto = toShowJournalDto snapshot

                    if parseResult |> json then
                        return renderLocalJson parseResult dto
                    else
                        AnsiConsole.MarkupLine($"[{Colors.Important}]Watch journal database: {Markup.Escape(dto.DbPath)}[/]")
                        AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Rows shown: {dto.RowCount}; total rows: {dto.TotalRows}; limit: {dto.Limit}.[/]")

                        AnsiConsole.MarkupLine(
                            $"[{Colors.Highlighted}]Applied through sequence: {dto.AppliedThroughSequence}; allocated sequence: {dto.AllocatedSequence}.[/]"
                        )

                        for row in dto.Rows do
                            AnsiConsole.MarkupLine($"[{Colors.Verbose}]#{row.Sequence} {row.State} created_at_unix_ticks={row.CreatedAtUnixTicks}[/]")

                            match row.QuarantineReason with
                            | Some reason -> AnsiConsole.MarkupLine($"[{Colors.Verbose}]  quarantine_reason={Markup.Escape(reason)}[/]")
                            | None -> ()

                        return 0
                with
                | ex -> return renderMaintenanceError parseResult $"Exception in ShowJournal: {ExceptionResponse.Create ex}"
            }

    /// Executes the clear journal command while refusing to race a live Watch process.
    type ClearJournal() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous clear journal action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let! inspection = inspectGraceWatchStatus ()

                    if inspection.IsLiveProcess then
                        return renderMaintenanceError parseResult "Grace Watch is running; stop grace watch before clearing the durable Watch journal."
                    elif inspection.Exists && inspection.ReadError.IsSome then
                        return
                            renderMaintenanceError
                                parseResult
                                "Grace Watch status exists but could not be read; stop grace watch or remove stale Watch IPC before clearing the durable Watch journal."
                    else
                        let! result = Grace.CLI.LocalStateDb.clearWatchJournal (Current().GraceStatusFile)
                        let dto = toClearJournalDto result

                        if parseResult |> json then
                            return renderLocalJson parseResult dto
                        else
                            AnsiConsole.MarkupLine($"[{Colors.Important}]Cleared durable Watch journal rows from local state.[/]")
                            AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Rows deleted: {dto.RowsDeleted}.[/]")

                            AnsiConsole.MarkupLine(
                                $"[{Colors.Highlighted}]Applied-through sequence reset from {dto.AppliedThroughSequenceBefore} to {dto.AppliedThroughSequenceAfter}; allocation reset from {dto.AllocatedSequenceBefore} to {dto.AllocatedSequenceAfter}.[/]"
                            )

                            return 0
                with
                | ex -> return renderMaintenanceError parseResult $"Exception in ClearJournal: {ExceptionResponse.Create ex}"
            }

    /// Executes the check ignore entries command by binding ParseResult values to the SDK request and CLI output contract.
    type CheckIgnoreEntries() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous check ignore entries action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                if parseResult |> verbose then printParseResult parseResult

                let dto =
                    ({
                         LocalOutputDto.MaintenanceIgnoreEntriesDto.DirectoryEntries =
                             Current().GraceDirectoryIgnoreEntries
                             |> Seq.toArray
                         FileEntries = Current().GraceFileIgnoreEntries |> Seq.toArray
                     }: LocalOutputDto.MaintenanceIgnoreEntriesDto)

                if parseResult |> json then
                    return renderLocalJson parseResult dto
                else
                    AnsiConsole.MarkupLine($"[{Colors.Important}]Directory ignore entries:[/]")

                    for dir in dto.DirectoryEntries do
                        AnsiConsole.MarkupLine($"[{Colors.Highlighted}]  {dir}[/]")

                    AnsiConsole.WriteLine()
                    AnsiConsole.MarkupLine($"[{Colors.Important}]File ignore entries:[/]")

                    for file in dto.FileEntries do
                        AnsiConsole.MarkupLine($"[{Colors.Highlighted}]  {file}[/]")

                    return 0
            }

    let Build =
        /// Adds options or child commands to a command definition.
        let addCommonOptions (command: Command) =
            command
            |> addOption Options.ownerName
            |> addOption Options.ownerId
            |> addOption Options.organizationName
            |> addOption Options.organizationId
            |> addOption Options.repositoryId
            |> addOption Options.repositoryName

        let maintenanceCommand = new Command("maintenance", Description = "Performs various maintenance tasks.")

        maintenanceCommand.Aliases.Add("maint")

        let updateIndexCommand =
            new Command(
                "update-index",
                Description =
                    "Recreates the local Grace index file from the working directory, and uploads files and directory versions that the server is missing."
            )
            |> addCommonOptions
            |> addOption HashOptions.fullHashes
            |> addOption HashOptions.showSha256

        updateIndexCommand.Action <- new UpdateIndex()
        maintenanceCommand.Subcommands.Add(updateIndexCommand)

        let scanCommand =
            new Command("scan", Description = "Scans the working directory contents for changes.")
            |> addCommonOptions

        scanCommand.Action <- new Scan()
        maintenanceCommand.Subcommands.Add(scanCommand)

        let statsCommand =
            new Command("stats", Description = "Displays statistics about the current working directory.")
            |> addCommonOptions
            |> addOption HashOptions.fullHashes
            |> addOption HashOptions.showSha256

        statsCommand.Action <- new Stats()
        maintenanceCommand.Subcommands.Add(statsCommand)

        let listContentsCommand =
            new Command("list-contents", Description = "List directories and files from the Grace Status file.")
            |> addCommonOptions
            |> addOption Options.listDirectories
            |> addOption Options.listFiles
            |> addOption HashOptions.fullHashes
            |> addOption HashOptions.showSha256

        listContentsCommand.Action <- new ListContents()
        maintenanceCommand.Subcommands.Add(listContentsCommand)

        let showJournalCommand =
            new Command("show-journal", Description = "Show durable local Watch journal diagnostics.")
            |> addOption Options.journalState
            |> addOption Options.journalPath
            |> addOption Options.journalLimit

        showJournalCommand.Action <- new ShowJournal()
        maintenanceCommand.Subcommands.Add(showJournalCommand)

        let clearJournalCommand = new Command("clear-journal", Description = "Clear only durable local Watch journal rows and metadata.")

        clearJournalCommand.Action <- new ClearJournal()
        maintenanceCommand.Subcommands.Add(clearJournalCommand)

        let checkIgnoreEntriesCommand =
            new Command("check-ignore-entries", Description = "Check the .graceignore entries for validity.")
            |> addCommonOptions

        checkIgnoreEntriesCommand.Action <- new CheckIgnoreEntries()
        maintenanceCommand.Subcommands.Add(checkIgnoreEntriesCommand)

        maintenanceCommand
