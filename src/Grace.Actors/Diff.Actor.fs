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

    /// Reject ambiguous slots within one snapshot. Keep exact keys across snapshots so a rename displays both spellings.
    let private getLookupCache (graceIndex: ServerGraceIndex) =
        let paths =
            seq {
                for directory in graceIndex.Values do
                    yield directory.RelativePath

                    for file in directory.Files do
                        yield file.RelativePath
            }

        match Grace.Shared.Services.tryFindRepositoryPathCollision paths with
        | Some message -> invalidOp message
        | None -> ()

        let lookupCache = Dictionary<FileSystemEntryType * RelativePath, VersionHashIdentity>()

        for directoryVersion in graceIndex.Values do
            // Add the directory to the lookup cache.
            lookupCache.Add(
                (FileSystemEntryType.Directory, directoryVersion.RelativePath),
                { Sha256Hash = directoryVersion.Sha256Hash; Blake3Hash = directoryVersion.Blake3Hash }
            )

            // Add each file to the lookup cache.
            for file in directoryVersion.Files do
                lookupCache.Add((FileSystemEntryType.File, file.RelativePath), { Sha256Hash = file.Sha256Hash; Blake3Hash = file.Blake3Hash })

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
                    && versionIdentity <> newerLookupCache.Item((fileSystemEntryType, relativePath))
                then
                    differences.Add(FileSystemDifference.Create Change fileSystemEntryType relativePath)

                // Find the entries that were deleted
                elif not <| newerLookupCache.ContainsKey((fileSystemEntryType, relativePath)) then
                    differences.Add(FileSystemDifference.Create Delete fileSystemEntryType relativePath)

            // Find the entries that were added
            for kvp in newerLookupCache do
                let ((fileSystemEntryType, relativePath), _) = kvp.Deconstruct()

                if not <| olderLookupCache.ContainsKey((fileSystemEntryType, relativePath)) then
                    differences.Add(FileSystemDifference.Create Add fileSystemEntryType relativePath)

            return differences
        }

    /// Creates the FileDiff for a file that changed between two DirectoryVersions, with the older DirectoryVersion's file first.
    /// The DirectoryVersions' own creation times decide the order, as they do for the line diff.
    let internal createFileDiff
        (createdAt1: Instant)
        (fileVersion1: FileVersion)
        (createdAt2: Instant)
        (fileVersion2: FileVersion)
        isBinary
        inlineDiff
        sideBySideOld
        sideBySideNew
        =
        let olderFile, newerFile =
            if createdAt1.CompareTo(createdAt2) < 0 then
                fileVersion1, fileVersion2
            else
                fileVersion2, fileVersion1

        FileDiff.Create
            olderFile.RelativePath
            olderFile.Sha256Hash
            olderFile.CreatedAt
            newerFile.Sha256Hash
            newerFile.CreatedAt
            isBinary
            inlineDiff
            sideBySideOld
            sideBySideNew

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

                    if directory.RepositoryId <> repositoryId then
                        belongsToRepository <- false

                    if directory.DirectoryVersionId = directoryId then
                        createdAt <- Some directory.CreatedAt

                    graceIndex.TryAdd(directory.RelativePath, directory) |> ignore

                match belongsToRepository, createdAt with
                | true, Some timestamp ->
                    // A failed read raises, but a tree can still name a DirectoryVersion that doesn't exist.
                    match Grace.Actors.DirectoryVersion.validateRecursiveDirectoryVersionsComplete directoryId directories correlationId with
                    | Error error -> return invalidOp error.Error
                    | Ok _ -> return Some(graceIndex, timestamp)
                | _ -> return None
            }

        /// Gets a decompressed Stream from object storage for a text file, using a generated Uri.
        member private this.getUncompressedStream (repositoryDto: RepositoryDto) (url: UriWithSharedAccessSignature) correlationId =
            task {
                this.correlationId <- correlationId
                let objectStorageProvider = repositoryDto.ObjectStorageProvider

                match objectStorageProvider with
                | AWSS3 -> return new MemoryStream() :> Stream
                | AzureBlobStorage ->
                    let blobClient = BlockBlobClient(url)
                    let! fileStream = blobClient.OpenReadAsync(position = 0, bufferSize = (64 * 1024))

                    return new GZipStream(stream = fileStream, mode = CompressionMode.Decompress, leaveOpen = false) :> Stream
                | GoogleCloudStorage -> return new MemoryStream() :> Stream
                | ObjectStorageProvider.Unknown -> return new MemoryStream() :> Stream
            }

        /// Use the verified ownership IDs even when the computed Diff has not been published yet.
        member private this.ScheduleReminderFor (diff: DiffDto) reminderType delay reminderState correlationId =
            ReminderDto.Create
                actorName
                this.IdentityString
                diff.OwnerId
                diff.OrganizationId
                diff.RepositoryId
                reminderType
                (getFutureInstant delay)
                reminderState
                correlationId
            |> createReminder

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()
            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            if state.RecordExists then
                diffDto <- state.State

            Task.CompletedTask

        interface IDiffActor with
            /// Schedule a reminder for the currently published Diff.
            member this.ScheduleReminderAsync reminderType delay state correlationId = this.ScheduleReminderFor diffDto reminderType delay state correlationId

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
                                    .enhance("IsRetryable", "false")
                            )
                }

            /// Computes a diff artifact and stores the resulting diff text for later retrieval.
            member this.Compute repositoryId correlationId =
                this.correlationId <- correlationId

                task {
                    // A first read can fail before the computed Diff replaces DiffDto.Default.
                    let mutable inputIds = None

                    try
                        if repositoryId = RepositoryId.Empty then
                            return None
                        elif diffDto.DirectoryVersionId1 <> DiffDto.Default.DirectoryVersionId1 then
                            if diffDto.RepositoryId = repositoryId then
                                return Some(Ok "DiffActor.Compute: already populated.")
                            else
                                return None
                        else
                            let (directoryVersionId1, directoryVersionId2) as ids = deconstructActorId (string (this.GetGrainId().Key))
                            inputIds <- Some ids
                            let! first = this.buildGraceIndex directoryVersionId1 repositoryId correlationId
                            let! second = this.buildGraceIndex directoryVersionId2 repositoryId correlationId

                            match first, second with
                            | Some(graceIndex1, createdAt1), Some(graceIndex2, createdAt2) ->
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

                                    /// Gets the FileVersion for a given RelativePath.
                                    let getFileVersion (graceIndex: ServerGraceIndex) (relativePath: RelativePath) =
                                        let relativeDirectoryPath = getRelativeDirectory relativePath Constants.RootDirectoryPath
                                        let directory = graceIndex[relativeDirectoryPath]
                                        directory.Files.First(fun f -> f.RelativePath = relativePath)

                                    /// Gets a Stream of the text in a given FileVersion.
                                    let getFileStream (fileVersion: FileVersion) =
                                        task {
                                            let! uri = getUriWithReadSharedAccessSignatureForFileVersion repositoryDto fileVersion correlationId
                                            return! this.getUncompressedStream repositoryDto uri correlationId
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
                                                                let fileVersion1 = getFileVersion graceIndex1 difference.RelativePath
                                                                let fileVersion2 = getFileVersion graceIndex2 difference.RelativePath
                                                                let isBinary = fileVersion1.IsBinary || fileVersion2.IsBinary

                                                                let! inlineDiff, sideBySideOld, sideBySideNew =
                                                                    task {
                                                                        if isBinary then
                                                                            // A line diff of a binary file is slow, huge, and never shown. Large ones have no whole-file blob to read.
                                                                            return List<DiffPiece[]>(), List<DiffPiece[]>(), List<DiffPiece[]>()
                                                                        else
                                                                            use! fileStream1 = getFileStream fileVersion1
                                                                            use! fileStream2 = getFileStream fileVersion2

                                                                            // Compare the streams using DiffPlex, and get the Inline and Side-by-Side diffs.
                                                                            let! diffResults =
                                                                                if createdAt1.CompareTo(createdAt2) < 0 then
                                                                                    diffTwoFiles fileStream1 fileStream2
                                                                                else
                                                                                    diffTwoFiles fileStream2 fileStream1

                                                                            return diffResults.InlineDiff, diffResults.SideBySideOld, diffResults.SideBySideNew
                                                                    }

                                                                // Create a FileDiff with the DiffPlex results and corresponding Sha256Hash values.
                                                                let fileDiff =
                                                                    createFileDiff
                                                                        createdAt1
                                                                        fileVersion1
                                                                        createdAt2
                                                                        fileVersion2
                                                                        isBinary
                                                                        inlineDiff
                                                                        sideBySideOld
                                                                        sideBySideNew

                                                                fileDiffs.Add(fileDiff)
                                                        | Add -> ()
                                                        | Delete -> ()
                                                    }
                                                ))
                                        )

                                    // Keep the candidate private until both the reminder and the Blob have been saved.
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

                                    let (deleteCachedStateReminderState: DeleteCachedStateReminderState) =
                                        { DeleteReason = getDiscriminatedUnionCaseName ReminderTypes.DeleteCachedState; CorrelationId = correlationId }

                                    do!
                                        this.ScheduleReminderFor
                                            computed
                                            ReminderTypes.DeleteCachedState
                                            (Duration.FromDays(float repositoryDto.DiffCacheDays))
                                            (ReminderState.DiffDeleteCachedState deleteCachedStateReminderState)
                                            correlationId

                                    state.State <- computed

                                    try
                                        do! state.WriteStateAsync()
                                    with ex ->
                                        // The upload may have committed without a reply. Reload on the next activation.
                                        this.DeactivateActorOnIdle()
                                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex

                                    diffDto <- computed
                                    return Some(Ok "DiffActor.Compute: populated.")
                            | _ -> return None
                    with ex ->
                        // Storage exceptions can include signed URLs. Report only the exception type and parsed IDs.
                        let failure = $"Exception in DiffActor.Compute(): {ex.GetType().Name}"
                        let activity = Activity.Current

                        if not (isNull activity) then
                            activity.SetStatus(ActivityStatusCode.Error, "Exception while creating diff.")
                            |> ignore

                        match inputIds with
                        | Some(id1, id2) ->
                            logToConsole $"{failure}; directoryVersionId1: {id1}; directoryVersionId2: {id2}"

                            if not (isNull activity) then
                                activity.SetTag("directoryVersionId1", string id1).SetTag("directoryVersionId2", string id2)
                                |> ignore
                        | None -> logToConsole failure

                        return Some(Error(GraceError.Create "Exception while creating diff." correlationId))
                }

            /// Apply the same Repository check to cached reads and new computations.
            member this.GetDiff repositoryId correlationId =
                task {
                    let! result = (this :> IDiffActor).Compute repositoryId correlationId

                    return result |> Option.map (Result.map (fun _ -> diffDto))
                }
