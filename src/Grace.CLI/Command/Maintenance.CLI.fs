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

    /// Prints upload errors followed by the number of files that failed, and returns that number.
    /// `skippedFiles` counts files that were never sent because the server didn't provide their upload URLs.
    let private reportFailedFileUploads (uploadErrors: ConcurrentQueue<GraceError>) (uploadUrlErrors: ConcurrentQueue<GraceError>) skippedFiles =
        for error in Seq.append uploadUrlErrors uploadErrors do
            AnsiConsole.MarkupLine($"[{Colors.Error}]{error.Error.EscapeMarkup()}[/]")

        let failedFiles = uploadErrors.Count + skippedFiles

        if failedFiles > 0 then
            AnsiConsole.MarkupLine($"[{Colors.Error}]Files that failed to upload: {failedFiles}.[/]")

        failedFiles

    /// Routes the update index command from parsed options through validation, the SDK call, and result rendering.
    let private updateIndexHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then printParseResult parseResult
                let! graceIds = getDirectoryWriteIds parseResult

                if parseResult |> json then
                    let! previousGraceStatus = readGraceStatusFile ()
                    let! graceStatus = createNewGraceStatusFile previousGraceStatus parseResult
                    do! writeGraceStatusFile graceStatus
                    do! upsertObjectCache graceStatus.Index.Values
                    return renderLocalJson parseResult (toStatsDto graceStatus)
                elif parseResult |> hasOutput then
                    let fileUploadErrors = ConcurrentQueue<GraceError>()
                    let uploadUrlErrors = ConcurrentQueue<GraceError>()
                    let skippedFiles = ref 0
                    let directoryVersionErrors = ConcurrentQueue<GraceError>()

                    let! graceStatus =
                        progress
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
                                        progressContext.AddTask(
                                            $"[{Color.DodgerBlue1}]Ensure directory versions are uploaded to Grace Server.[/]",
                                            autoStart = false
                                        )

                                    // Read the existing Grace status file.
                                    t0.Increment(0.0)
                                    let! previousGraceStatus = readGraceStatusFile ()
                                    t0.Increment(100.0)

                                    // Compute the new Grace status file, based on the contents of the working directory.
                                    t1.StartTask()

                                    let! graceStatus = createNewGraceStatusFile previousGraceStatus parseResult

                                    t1.Value <- 100.0

                                    // Write the new Grace status file to disk.
                                    t2.StartTask()
                                    do! writeGraceStatusFile graceStatus
                                    t2.Value <- 100.0

                                    // Ensure all files are in the object cache.
                                    t3.StartTask()
                                    let fileVersions = ConcurrentDictionary<RelativePath, LocalFileVersion>()

                                    // Loop through the local directory versions, and populate fileVersions with all of the files in the repo.
                                    let plr =
                                        Parallel.ForEach(
                                            graceStatus.Index.Values,
                                            Constants.ParallelOptions,
                                            (fun (ldv: LocalDirectoryVersion) ->
                                                for fileVersion in ldv.Files do
                                                    fileVersions.TryAdd(fileVersion.RelativePath, fileVersion)
                                                    |> ignore)
                                        )

                                    let incrementAmount = 100.0 / double fileVersions.Count

                                    // Loop through the files, and copy them to the object cache if they don't already exist.
                                    let plr =
                                        Parallel.ForEach(
                                            fileVersions,
                                            Constants.ParallelOptions,
                                            (fun kvp _ ->
                                                let fileVersion = kvp.Value
                                                let fullObjectPath = fileVersion.FullObjectPath

                                                if not <| File.Exists(fullObjectPath) then
                                                    Directory.CreateDirectory(Path.GetDirectoryName(fullObjectPath))
                                                    |> ignore // If the directory already exists, this will do nothing.

                                                    File.Copy(Path.Combine(Current().RootDirectory, fileVersion.RelativePath), fullObjectPath)

                                                t3.Increment(incrementAmount))
                                        )

                                    t3.Value <- 100.0

                                    // Ensure the object cache index is up-to-date.
                                    t4.StartTask()
                                    do! upsertObjectCache graceStatus.Index.Values
                                    t4.Value <- 100.0

                                    // Ensure all files are uploaded to object storage.
                                    t5.StartTask()
                                    let incrementAmount = 100.0 / double fileVersions.Count

                                    match Current().ObjectStorageProvider with
                                    | ObjectStorageProvider.Unknown -> ()
                                    | AzureBlobStorage ->
                                        if parseResult |> verbose then
                                            logToAnsiConsole Colors.Verbose "Uploading files to Azure Blob Storage."

                                        // Breaking the uploads into chunks allows us to interleave checking to see if files are already uploaded with actually uploading them when they haven't been.
                                        let chunkSize = 32
                                        let fileVersionGroups = fileVersions.Chunk(chunkSize)

                                        // Loop through the groups of file versions, and upload files that aren't already in object storage.
                                        do!
                                            Parallel.ForEachAsync(
                                                fileVersionGroups,
                                                Constants.ParallelOptions,
                                                (fun fileVersions ct ->
                                                    ValueTask(
                                                        task {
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
                                                                        fileVersions
                                                                            .Select(fun kvp -> kvp.Value.ToFileVersion)
                                                                            .ToArray()
                                                                )

                                                            match! Storage.GetUploadMetadataForFiles getUploadMetadataForFilesParameters with
                                                            | Ok graceReturnValue ->
                                                                let uploadMetadata = graceReturnValue.ReturnValue
                                                                // Increment the counter for the files that we don't have to upload.
                                                                t5.Increment(
                                                                    incrementAmount
                                                                    * double (fileVersions.Count() - uploadMetadata.Count)
                                                                )

                                                                let filesIndexedByIdentity =
                                                                    Dictionary<RelativePath * Sha256Hash * Blake3Hash, LocalFileVersion>(
                                                                        fileVersions.Select (fun kvp ->
                                                                            KeyValuePair(localFileVersionIdentity kvp.Value, kvp.Value))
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

                                                                                    let! result =
                                                                                        Storage.SaveFileToObjectStorage
                                                                                            (Current().RepositoryId)
                                                                                            fileVersion
                                                                                            (upload.BlobUriWithSasToken)
                                                                                            (getCorrelationId parseResult)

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

                                                                Interlocked.Add(skippedFiles, fileVersions.Length)
                                                                |> ignore
                                                        }
                                                    ))
                                            )

                                        if parseResult |> verbose
                                           && fileUploadErrors.IsEmpty
                                           && uploadUrlErrors.IsEmpty then
                                            logToAnsiConsole Colors.Verbose "All files uploaded successfully."
                                    | AWSS3 -> ()
                                    | GoogleCloudStorage -> ()

                                    t5.Value <- 100.0

                                    // Ensure all directory versions are uploaded to Grace Server.
                                    t6.StartTask()

                                    if parseResult |> verbose then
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
                                                            let saveDirectoryVersionsParameters =
                                                                directoryWriteParameters graceIds (getCorrelationId parseResult)

                                                            saveDirectoryVersionsParameters.DirectoryVersions <-
                                                                directoryVersionGroup
                                                                    .Select(fun dv -> dv.ToDirectoryVersion)
                                                                    .ToList()

                                                            match! DirectoryVersion.SaveDirectoryVersions saveDirectoryVersionsParameters with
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

                                    AnsiConsole.MarkupLine($"[{Colors.Important}]succeeded: {succeeded.Count}; errors: {directoryVersionErrors.Count}.[/]")

                                    for error in directoryVersionErrors do
                                        if error.Error.Contains("TRetval") then logToConsole $"********* {error.Error}"

                                        AnsiConsole.MarkupLine($"[{Colors.Error}]{error.Error.EscapeMarkup()}[/]")

                                    return graceStatus
                                })

                    let fileCount =
                        graceStatus
                            .Index
                            .Values
                            .Select(fun directoryVersion -> directoryVersion.Files.Count)
                            .Sum()

                    let totalFileSize = graceStatus.Index.Values.Sum(fun directoryVersion -> directoryVersion.Files.Sum(fun f -> int64 f.Size))

                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of directories scanned: {graceStatus.Index.Count}.[/]")

                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of files scanned: {fileCount}; total file size: {totalFileSize:N0}.[/]")

                    writeRootHashSummary parseResult graceStatus

                    let failedFiles = reportFailedFileUploads fileUploadErrors uploadUrlErrors skippedFiles.Value

                    // A refused batch may have saved some of its directory versions, so only batches can be counted.
                    if not directoryVersionErrors.IsEmpty then
                        AnsiConsole.MarkupLine($"[{Colors.Error}]Directory version batches that failed to upload: {directoryVersionErrors.Count}.[/]")

                    if failedFiles = 0 && directoryVersionErrors.IsEmpty then
                        return 0
                    else
                        return -1
                else
                    let! previousGraceStatus = readGraceStatusFile ()
                    let! graceStatus = createNewGraceStatusFile previousGraceStatus parseResult
                    do! writeGraceStatusFile graceStatus

                    let fileVersions = ConcurrentDictionary<RelativePath, LocalFileVersion>()

                    let plr =
                        Parallel.ForEach(
                            graceStatus.Index.Values,
                            Constants.ParallelOptions,
                            (fun (ldv: LocalDirectoryVersion) ->
                                for fileVersion in ldv.Files do
                                    fileVersions.TryAdd(fileVersion.RelativePath, fileVersion)
                                    |> ignore)
                        )

                    let plr =
                        Parallel.ForEach(
                            fileVersions,
                            Constants.ParallelOptions,
                            (fun kvp _ ->
                                let fileVersion = kvp.Value
                                let fullObjectPath = fileVersion.FullObjectPath

                                if not <| File.Exists(fullObjectPath) then
                                    Directory.CreateDirectory(Path.GetDirectoryName(fullObjectPath))
                                    |> ignore

                                    File.Copy(Path.Combine(Current().RootDirectory, fileVersion.RelativePath), fullObjectPath))
                        )

                    match Current().ObjectStorageProvider with
                    | ObjectStorageProvider.Unknown -> return -1
                    | AzureBlobStorage ->
                        let chunkSize = 32
                        let fileVersionGroups = fileVersions.Chunk(chunkSize)
                        let fileUploadErrors = ConcurrentQueue<GraceError>()
                        let uploadUrlErrors = ConcurrentQueue<GraceError>()
                        let skippedFiles = ref 0

                        do!
                            Parallel.ForEachAsync(
                                fileVersionGroups,
                                Constants.ParallelOptions,
                                (fun fileVersions ct ->
                                    ValueTask(
                                        task {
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
                                                        (fileVersions
                                                         |> Seq.map (fun kvp -> kvp.Value.ToFileVersion)
                                                         |> Seq.toArray)
                                                )

                                            match! Storage.GetUploadMetadataForFiles getUploadMetadataForFilesParameters with
                                            | Ok graceReturnValue ->
                                                let uploadMetadata = graceReturnValue.ReturnValue

                                                let filesIndexedByIdentity =
                                                    Dictionary<RelativePath * Sha256Hash * Blake3Hash, LocalFileVersion>(
                                                        fileVersions.Select(fun kvp -> KeyValuePair(localFileVersionIdentity kvp.Value, kvp.Value))
                                                    )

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

                                                                    let! result =
                                                                        Storage.SaveFileToObjectStorage
                                                                            (Current().RepositoryId)
                                                                            fileVersion
                                                                            (upload.BlobUriWithSasToken)
                                                                            (getCorrelationId parseResult)

                                                                    match result with
                                                                    | Ok _ -> ()
                                                                    | Error error -> fileUploadErrors.Enqueue(error)
                                                                }
                                                            ))
                                                    )
                                            | Error error ->
                                                uploadUrlErrors.Enqueue(error)

                                                Interlocked.Add(skippedFiles, fileVersions.Length)
                                                |> ignore
                                        }
                                    ))
                            )

                        if reportFailedFileUploads fileUploadErrors uploadUrlErrors skippedFiles.Value = 0 then
                            return 0
                        else
                            return -1

                    | AWSS3 -> return 0
                    | GoogleCloudStorage -> return 0

            with
            | :? IOException as ex -> return renderMaintenanceError parseResult $"Exception in UpdateIndex: {ex.Message}"
            | ex ->
                let message = $"Exception in UpdateIndex: {ExceptionResponse.Create ex}"

                if parseResult |> json then
                    GraceError.Create message (getCorrelationId parseResult)
                    |> writeJsonErrorStdout
                else
                    logToAnsiConsole Colors.Error message

                return -1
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

        /// Report a failed read after progress closes, without printing counts from an incomplete scan.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    return! this.Run(parseResult)
                with
                | :? IOException as ex -> return renderMaintenanceError parseResult ex.Message
            }

        /// Compute all differences and DirectoryVersions before rendering the scan.
        member private _.Run(parseResult: ParseResult) : Tasks.Task<int> =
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
                        AnsiConsole.MarkupLine $"[{Colors.Important}]{Markup.Escape(x)}[/]"

                    AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Number of new DirectoryVersions: {newDirectoryVersions.Count}[/]"

                    for ldv in newDirectoryVersions do
                        AnsiConsole.MarkupLine
                            $"[{Colors.Important}]SHA-256: {ldv.Sha256Hash.Substring(0, 8)}; DirectoryId: {ldv.DirectoryVersionId}; RelativePath: {Markup.Escape(string ldv.RelativePath)}[/]"

                    return 0
                //AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Root SHA-256 hash: {rootDirectoryVersion.Sha256Hash.Substring(8)}[/]"
                else
                    let! previousGraceStatus = readGraceStatusFile ()
                    let! differences = scanForDifferences previousGraceStatus

                    let! (newGraceIndex, newDirectoryVersions) = getNewGraceStatusAndDirectoryVersions previousGraceStatus differences

                    AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Number of differences: {differences.Count}[/]"

                    for difference in differences do
                        let x = sprintf "%A" difference
                        AnsiConsole.MarkupLine $"[{Colors.Important}]{Markup.Escape(x)}[/]"

                    AnsiConsole.MarkupLine $"[{Colors.Highlighted}]newDirectoryVersions.Count: {newDirectoryVersions.Count}[/]"

                    for ldv in newDirectoryVersions do
                        AnsiConsole.MarkupLine
                            $"[{Colors.Important}]SHA-256: {ldv.Sha256Hash.Substring(0, 8)}; DirectoryId: {ldv.DirectoryVersionId}; RelativePath: {Markup.Escape(string ldv.RelativePath)}[/]"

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
                                    $"[{Colors.Highlighted}]{formatDateTimeAligned directoryVersion.LastWriteTimeUtc}   {directorySha256Display}  {directoryVersion.Size, 13:N0}  /{Markup.Escape(directoryVersion.RelativePath)}[/] [{Colors.Deemphasized}] {rightAlignedDirectoryVersionId}[/]"
                                )

                                if listFiles then
                                    let sortedFiles = directoryVersion.Files.OrderBy(fun f -> f.RelativePath)

                                    for file in sortedFiles do
                                        AnsiConsole.MarkupLine(
                                            $"[{Colors.Verbose}]{formatDateTimeAligned file.LastWriteTimeUtc}   {getShortSha256Hash file.Sha256Hash}  {file.Size, 13:N0}  |- {Markup.Escape(file.FileInfo.Name)}[/]"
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
                        AnsiConsole.MarkupLine($"[{Colors.Highlighted}]  {Markup.Escape(dir)}[/]")

                    AnsiConsole.WriteLine()
                    AnsiConsole.MarkupLine($"[{Colors.Important}]File ignore entries:[/]")

                    for file in dto.FileEntries do
                        AnsiConsole.MarkupLine($"[{Colors.Highlighted}]  {Markup.Escape(file)}[/]")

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
            new Command("update-index", Description = "Recreates the local Grace index file based on the current working directory contents.")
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
