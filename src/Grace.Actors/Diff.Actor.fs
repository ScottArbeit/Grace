namespace Grace.Actors

open Azure.Storage.Blobs
open Azure.Storage.Blobs.Specialized
open DiffPlex
open DiffPlex.DiffBuilder.Model
open FSharpPlus
open Grace.Actors
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Diff
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.Diff
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Linq
open System.IO
open System.IO.Compression
open System.Threading.Tasks
open Grace.Actors.Extensions

/// Groups Orleans actor helpers for diff keys, proxies, state, or workflow transitions.
module Diff =

    type private VersionHashIdentity = { Sha256Hash: Sha256Hash; Blake3Hash: Blake3Hash }

    /// Gets a Dictionary for indexed lookups by relative path.
    let private getLookupCache (graceIndex: ServerGraceIndex) =
        let lookupCache = Dictionary<FileSystemEntryType * RelativePath, VersionHashIdentity>()

        for directoryVersion in graceIndex.Values do
            // Add the directory to the lookup cache.
            lookupCache.TryAdd(
                (FileSystemEntryType.Directory, directoryVersion.RelativePath),
                { Sha256Hash = directoryVersion.Sha256Hash; Blake3Hash = directoryVersion.Blake3Hash }
            )
            |> ignore
            // Add each file to the lookup cache.
            for file in directoryVersion.Files do
                lookupCache.TryAdd((FileSystemEntryType.File, file.RelativePath), { Sha256Hash = file.Sha256Hash; Blake3Hash = file.Blake3Hash })
                |> ignore

        lookupCache

    /// Scans two ServerGraceIndex instances for differences.
    let internal scanForDifferences (newerGraceIndex: ServerGraceIndex) (olderGraceIndex: ServerGraceIndex) =
        task {
            let differences = List<FileSystemDifference>()

            // Create indexed lookup tables of entry path -> paired version-hash identity.
            let olderLookupCache = getLookupCache olderGraceIndex
            let newerLookupCache = getLookupCache newerGraceIndex

            // Compare them for differences.
            for kvp in olderLookupCache do
                let ((fileSystemEntryType, relativePath), versionIdentity) = kvp.Deconstruct()
                // Find the entries that changed
                if
                    newerLookupCache.ContainsKey((fileSystemEntryType, relativePath))
                    && versionIdentity
                       <> newerLookupCache.Item((fileSystemEntryType, relativePath))
                then
                    differences.Add(FileSystemDifference.Create Change fileSystemEntryType relativePath)

                // Find the entries that were deleted
                elif
                    not
                    <| newerLookupCache.ContainsKey((fileSystemEntryType, relativePath))
                then
                    differences.Add(FileSystemDifference.Create Delete fileSystemEntryType relativePath)

            // Find the entries that were added
            for kvp in newerLookupCache do
                let ((fileSystemEntryType, relativePath), _) = kvp.Deconstruct()

                if
                    not
                    <| olderLookupCache.ContainsKey((fileSystemEntryType, relativePath))
                then
                    differences.Add(FileSystemDifference.Create Add fileSystemEntryType relativePath)

            return differences
        }

    /// Implements the Orleans grain for diff actor.
    type DiffActor([<PersistentState(StateName.Diff, Constants.GraceDiffStorage)>] state: IPersistentState<DiffDto>) =
        inherit Grain()

        static let actorName = ActorName.Diff

        let log = loggerFactory.CreateLogger("Diff.Actor")

        let mutable diffDto: DiffDto = DiffDto.Default

        /// Deconstructs a Diff actor primary key from the current compact format or the legacy D-format key.
        let deconstructActorId (primaryKey: string) = ActorProxy.Diff.ParsePrimaryKey primaryKey

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Reuse the recursive read to check the root and every directory before comparing files.
        member private this.buildGraceIndex (directoryId: DirectoryVersionId) repositoryId correlationId =
            task {
                this.correlationId <- correlationId
                let graceIndex = ServerGraceIndex()

                let directoryVersionActorProxy = ActorProxy.DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId

                let! recursiveResult = directoryVersionActorProxy.GetRecursiveDirectoryVersions false correlationId
                let directories = recursiveResult.Value
                let mutable createdAt = None
                let mutable belongsToRepository = true

                for dto in directories do
                    let directory = dto.DirectoryVersion
                    if directory.RepositoryId <> repositoryId then belongsToRepository <- false

                    if directory.DirectoryVersionId = directoryId then
                        createdAt <- Some directory.CreatedAt

                    graceIndex.TryAdd(directory.RelativePath, directory)
                    |> ignore

                match belongsToRepository, createdAt with
                | true, Some timestamp ->
                    // Traversal can return a partial tree after a child read fails.
                    match Grace.Actors.DirectoryVersion.validateRecursiveDirectoryVersionsComplete directoryId directories correlationId with
                    | Error error -> return invalidOp error.Error
                    | Ok _ -> return Some(graceIndex, timestamp)
                | _ -> return None
            }

        /// Gets a Stream from object storage for a specific FileVersion, using a generated Uri.
        member private this.getUncompressedStream (repositoryDto: RepositoryDto) (fileVersion: FileVersion) (url: UriWithSharedAccessSignature) correlationId =
            task {
                this.correlationId <- correlationId
                let objectStorageProvider = repositoryDto.ObjectStorageProvider

                match objectStorageProvider with
                | AWSS3 -> return new MemoryStream() :> Stream
                | AzureBlobStorage ->
                    let blobClient = BlockBlobClient(url)
                    let! fileStream = blobClient.OpenReadAsync(position = 0, bufferSize = (64 * 1024))

                    let uncompressedStream =
                        if fileVersion.IsBinary then
                            fileStream
                        else
                            let gzStream = new GZipStream(stream = fileStream, mode = CompressionMode.Decompress, leaveOpen = false)
                            gzStream :> Stream

                    return uncompressedStream
                | GoogleCloudStorage -> return new MemoryStream() :> Stream
                | ObjectStorageProvider.Unknown -> return new MemoryStream() :> Stream
            }

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()
            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)
            if state.RecordExists then diffDto <- state.State
            Task.CompletedTask

        interface IDiffActor with
            /// Sets a Grace reminder to perform a physical deletion of this actor.
            member this.ScheduleReminderAsync reminderType delay state correlationId =
                task {
                    let reminder =
                        ReminderDto.Create
                            actorName
                            $"{this.IdentityString}"
                            diffDto.OwnerId
                            diffDto.OrganizationId
                            diffDto.RepositoryId
                            reminderType
                            (getFutureInstant delay)
                            state
                            correlationId

                    do! createReminder reminder
                }
                :> Task

            /// Receives a Grace reminder.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                task {
                    this.correlationId <- reminder.CorrelationId

                    match reminder.ReminderType, reminder.State with
                    | ReminderTypes.DeleteCachedState, ReminderState.DiffDeleteCachedState deleteCachedStateReminderState ->
                        this.correlationId <- deleteCachedStateReminderState.CorrelationId

                        // Delete saved state for this actor.
                        do! state.ClearStateAsync()

                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Deleted cache for diff; RepositoryId: {RepositoryId}; DirectoryVersionId1: {DirectoryVersionId1}; DirectoryVersionId2: {DirectoryVersionId2}; deleteReason: {deleteReason}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            deleteCachedStateReminderState.CorrelationId,
                            diffDto.RepositoryId,
                            diffDto.DirectoryVersionId1,
                            diffDto.DirectoryVersionId2,
                            deleteCachedStateReminderState.DeleteReason
                        )

                        this.DeactivateActorOnIdle()
                        return Ok()
                    | reminderType, state ->
                        return
                            Error(
                                (GraceError.Create
                                    $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminderType} with state {getDiscriminatedUnionCaseName state}."
                                    this.correlationId)
                                    .enhance ("IsRetryable", "false")
                            )
                }

            /// Computes a diff artifact and stores the resulting diff text for later retrieval.
            member this.Compute repositoryId correlationId =
                this.correlationId <- correlationId

                task {
                    try
                        if repositoryId = RepositoryId.Empty then
                            return None
                        elif diffDto.DirectoryVersionId1
                             <> DiffDto.Default.DirectoryVersionId1 then
                            if diffDto.RepositoryId = repositoryId then
                                return Some(Ok "DiffActor.Compute: already populated.")
                            else
                                return None
                        else
                            let directoryVersionId1, directoryVersionId2 = deconstructActorId (string (this.GetGrainId().Key))
                            let! first = this.buildGraceIndex directoryVersionId1 repositoryId correlationId
                            let! second = this.buildGraceIndex directoryVersionId2 repositoryId correlationId

                            match first, second with
                            | Some (graceIndex1, createdAt1), Some (graceIndex2, createdAt2) ->
                                let repositoryActorProxy = Repository.CreateActorProxy repositoryId correlationId
                                let! repositoryDto = repositoryActorProxy.Get correlationId

                                if repositoryDto.RepositoryId <> repositoryId then
                                    return None
                                else
                                    // Compare the GraceIndices.
                                    let! differences =
                                        task {
                                            if createdAt1.CompareTo(createdAt2) > 0 then
                                                return! scanForDifferences graceIndex1 graceIndex2
                                            else
                                                return! scanForDifferences graceIndex2 graceIndex1
                                        }

                                    /// Gets a Stream for a given RelativePath.
                                    let getFileStream (graceIndex: ServerGraceIndex) (relativePath: RelativePath) (repositoryDto: RepositoryDto) =
                                        task {
                                            let relativeDirectoryPath = getRelativeDirectory relativePath Constants.RootDirectoryPath
                                            //logToConsole $"In DiffActor.getFileStream(); relativePath: {relativePath}; relativeDirectoryPath: {relativeDirectoryPath}; graceIndex.Count: {graceIndex.Count}."
                                            let directory = graceIndex[relativeDirectoryPath]
                                            let fileVersion = directory.Files.First(fun f -> f.RelativePath = relativePath)

                                            let! uri = getUriWithReadSharedAccessSignatureForFileVersion repositoryDto fileVersion correlationId
                                            let! uncompressedStream = this.getUncompressedStream repositoryDto fileVersion uri correlationId
                                            return Ok(uncompressedStream, fileVersion)
                                        }

                                    // Process each difference.
                                    let fileDiffs = ConcurrentBag<FileDiff>()

                                    do!
                                        Parallel.ForEachAsync(
                                            differences,
                                            Constants.ParallelOptions,
                                            (fun difference ct ->
                                                ValueTask(
                                                    task {
                                                        match difference.DifferenceType with
                                                        | Change ->
                                                            // This is the only case that we need to generate file diffs for.
                                                            match difference.FileSystemEntryType with
                                                            | Directory -> () // Might have to revisit this.
                                                            | File ->
                                                                // Get streams for both file versions.
                                                                let! result1 = getFileStream graceIndex1 difference.RelativePath repositoryDto

                                                                let! result2 = getFileStream graceIndex2 difference.RelativePath repositoryDto

                                                                match (result1, result2) with
                                                                | (Ok (fileStream1, fileVersion1), Ok (fileStream2, fileVersion2)) ->
                                                                    try
                                                                        // Compare the streams using DiffPlex, and get the Inline and Side-by-Side diffs.
                                                                        let! diffResults =
                                                                            task {
                                                                                if createdAt1.CompareTo(createdAt2) < 0 then
                                                                                    return! diffTwoFiles fileStream1 fileStream2
                                                                                else
                                                                                    return! diffTwoFiles fileStream2 fileStream1
                                                                            }

                                                                        // Create a FileDiff with the DiffPlex results and corresponding Sha256Hash values.
                                                                        let fileDiff =
                                                                            if createdAt1.CompareTo(createdAt2) < 0 then
                                                                                FileDiff.Create
                                                                                    fileVersion1.RelativePath
                                                                                    fileVersion1.Sha256Hash
                                                                                    fileVersion1.CreatedAt
                                                                                    fileVersion2.Sha256Hash
                                                                                    fileVersion2.CreatedAt
                                                                                    (fileVersion1.IsBinary || fileVersion2.IsBinary)
                                                                                    diffResults.InlineDiff
                                                                                    diffResults.SideBySideOld
                                                                                    diffResults.SideBySideNew
                                                                            else
                                                                                FileDiff.Create
                                                                                    fileVersion1.RelativePath
                                                                                    fileVersion2.Sha256Hash
                                                                                    fileVersion1.CreatedAt
                                                                                    fileVersion1.Sha256Hash
                                                                                    fileVersion2.CreatedAt
                                                                                    (fileVersion1.IsBinary || fileVersion2.IsBinary)
                                                                                    diffResults.InlineDiff
                                                                                    diffResults.SideBySideOld
                                                                                    diffResults.SideBySideNew

                                                                        fileDiffs.Add(fileDiff)
                                                                    finally
                                                                        if not <| isNull fileStream1 then fileStream1.Dispose()
                                                                        if not <| isNull fileStream2 then fileStream2.Dispose()
                                                                | (Error ex, _) -> raise ex
                                                                | (_, Error ex) -> raise ex
                                                        | Add -> ()
                                                        | Delete -> ()
                                                    }
                                                ))
                                        )

                                    // A failed write must leave the activation free to retry the computation.
                                    let computed =
                                        { DiffDto.Default with
                                            OwnerId = repositoryDto.OwnerId
                                            OrganizationId = repositoryDto.OrganizationId
                                            FileDiffs = List<FileDiff>(fileDiffs)
                                            HasDifferences = differences.Count <> 0
                                            RepositoryId = repositoryDto.RepositoryId
                                            DirectoryVersionId1 = directoryVersionId1
                                            Directory1CreatedAt = createdAt1
                                            DirectoryVersionId2 = directoryVersionId2
                                            Directory2CreatedAt = createdAt2
                                            Differences = differences
                                        }

                                    state.State <- computed
                                    do! state.WriteStateAsync()
                                    diffDto <- computed

                                    let (deleteCachedStateReminderState: DeleteCachedStateReminderState) =
                                        { DeleteReason = getDiscriminatedUnionCaseName ReminderTypes.DeleteCachedState; CorrelationId = correlationId }

                                    do!
                                        (this :> IDiffActor).ScheduleReminderAsync
                                            ReminderTypes.DeleteCachedState
                                            (Duration.FromDays(float repositoryDto.DiffCacheDays))
                                            (ReminderState.DiffDeleteCachedState deleteCachedStateReminderState)
                                            correlationId

                                    return Some(Ok "DiffActor.Compute: populated.")
                            | _ -> return None
                    with
                    | ex ->
                        logToConsole $"Exception in DiffActor.Compute(): {ExceptionResponse.Create ex}"
                        logToConsole $"directoryVersionId1: {diffDto.DirectoryVersionId1}; directoryVersionId2: {diffDto.DirectoryVersionId2}"

                        if not <| isNull Activity.Current then
                            Activity
                                .Current
                                .SetStatus(ActivityStatusCode.Error, "Exception while creating diff.")
                                .AddTag("ex.Message", ex.Message)
                                .AddTag("ex.StackTrace", ex.StackTrace)

                                .AddTag(
                                    "directoryVersionId1",
                                    $"{diffDto.DirectoryVersionId1}"
                                )
                                .AddTag("directoryVersionId2", $"{diffDto.DirectoryVersionId2}")
                            |> ignore

                        return Some(Error(GraceError.Create "Exception while creating diff." correlationId))
                }

            /// Apply the same Repository check to cached reads and new computations.
            member this.GetDiff repositoryId correlationId =
                task {
                    let! result = (this :> IDiffActor).Compute repositoryId correlationId

                    return
                        result
                        |> Option.map (Result.map (fun _ -> diffDto))
                }
