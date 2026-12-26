namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Services
open Grace.Shared
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.RepositoryContentCounter
open Microsoft.Azure.Cosmos
open NodaTime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Decides when a Repository starts and stops counting one stored whole file (Issue #1364, decision 1364C). No holder is
/// recorded: a release queries the other stored DirectoryVersions that list a file at the same RelativeDirectory instead.
///
/// A DirectoryVersion holds every whole file it lists, even one outside its own RelativePath, because Save accepts that.
/// So the file's RelativeDirectory, not the DirectoryVersion's RelativePath, decides which turn and which query cover it.
///
/// RelativeDirectories match ignoring case, as in PromotionSetActor (decision 1364R2B). Object keys keep their original
/// spelling and match exactly, because storage keeps `Src/a.fs` and `src/a.fs` as two objects.
///
/// Nothing calls this module yet. How `State` is saved, and which grain serializes the calls, still need approval.
///
/// Whoever connects it must keep these rules:
/// - Call `retainWith` and `releaseWith` once for each of the DirectoryVersion's `turnPaths`. An already loaded copy will
///   do for finding them, because a DirectoryVersion's file list never changes.
/// - Run the calls for one `turnKey` one at a time, and finish one turn before waiting for the next.
/// - Retain a DirectoryVersion that a retained Reference reaches, and finish all its turns before its incoming ParentChild
///   relationship is written. A redelivery skips a child that already has that relationship.
/// - Release it after reclaim has marked the DirectoryVersion deleted, and finish all its turns before its state is
///   cleared, so an interrupted release still has the file list to retry with.
/// - Never delete a saved `State`. Its revision must keep rising for a change's identity to stay unique.
module WholeFileRetention =

    /// Whether the Repository counts one whole file. `RetainedWithoutLength` is a gap in coverage, not zero bytes.
    type Retention =
        | NotRetained
        | Retained
        | RetainedWithoutLength

    /// One whole file's retention and the changes not yet delivered to usage reporting. It holds no verified length
    /// (decision 1364D): each change takes its bytes from the DirectoryVersion being retained or released.
    type State =
        {
            Retention: Retention
            Revision: int64
            PendingChanges: RepositoryStorageMeterChange list
        }

        /// A whole file that was never retained.
        static member Default = { Retention = NotRetained; Revision = 0L; PendingChanges = [] }

    /// The storage effects and clock that retention needs. An object key is `StorageKeys.wholeFileContentObjectKey`.
    type Dependencies =
        {
            /// Reads one DirectoryVersion from storage, not from its grain: that grain can be waiting for this turn.
            ReadDirectoryVersion: RepositoryId -> DirectoryVersionId -> CancellationToken -> Task<DirectoryVersionDto option>
            /// Passes each page of stored DirectoryVersions that list a file at this RelativeDirectory, ignoring case, to the
            /// visitor until it answers false. Extra DirectoryVersions do no harm, but a missing one ends a count too early.
            VisitStoredDirectoryVersions: RepositoryId -> RelativePath -> (DirectoryVersionDto array -> bool) -> CancellationToken -> Task
            ReadState: RepositoryId -> string -> CancellationToken -> Task<State>
            WriteState: RepositoryId -> string -> State -> CancellationToken -> Task
            GetCurrentInstant: unit -> Instant
        }

    /// The RelativeDirectory that a file's holders are matched by. A file directly in the root has ".", and one whose path
    /// starts with "/" has an empty RelativeDirectory.
    let private holderPath (relativeDirectory: RelativePath) =
        if String.IsNullOrEmpty relativeDirectory
           || relativeDirectory = RelativePath "/" then
            RelativePath Constants.RootDirectoryPath
        else
            relativeDirectory

    /// The form in which two RelativeDirectories are equal when they differ only by case.
    let private foldedPath relativeDirectory = (holderPath relativeDirectory).ToUpperInvariant()

    /// Names the turn that every retain and release of the files at one RelativeDirectory shares, however it is cased. It is
    /// not a storage key.
    let turnKey (repositoryId: RepositoryId) (relativeDirectory: RelativePath) = $"{repositoryId:N}|{foldedPath relativeDirectory}"

    /// The RelativeDirectories of the DirectoryVersion's whole files, one for each turn it needs, in listed order and with
    /// the first spelling listed. Usually that is only its own RelativePath.
    let turnPaths (directoryVersion: DirectoryVersion) : RelativePath list =
        directoryVersion.Files
        |> Seq.filter DirectoryVersion.isWholeFileContentReference
        |> Seq.map (fun file -> RelativePath file.RelativeDirectory)
        |> Seq.distinctBy foldedPath
        |> Seq.toList

    /// The DirectoryVersion's distinct whole files at one RelativeDirectory, by object key. A manifest-backed file is counted
    /// by its manifest.
    let countedFiles (relativeDirectory: RelativePath) (directoryVersion: DirectoryVersion) : IReadOnlyDictionary<string, FileVersion> =
        let files = Dictionary<string, FileVersion>(StringComparer.Ordinal)
        let path = foldedPath relativeDirectory

        for file in directoryVersion.Files do
            if DirectoryVersion.isWholeFileContentReference file
               && foldedPath file.RelativeDirectory = path then
                files[StorageKeys.wholeFileContentObjectKey file] <- file

        files

    let private emptyContentHash = Blake3Hash(ContentAddress.computeBlake3Hex Array.empty)

    /// The file's length, or None when it is missing. Only empty content really has zero bytes.
    let private knownLength (file: FileVersion) =
        if file.Size > 0L
           || (file.Size = 0L
               && file.Blake3Hash = emptyContentHash) then
            Some file.Size
        else
            None

    /// Moves to a new retention, recording any change in counted bytes under the new revision.
    let private advance recordedAt retention logicalBytesDelta (state: State) =
        let revision = state.Revision + 1L

        {
            Retention = retention
            Revision = revision
            PendingChanges =
                if logicalBytesDelta = 0L then
                    state.PendingChanges
                else
                    state.PendingChanges
                    @ [
                        { Revision = revision; LogicalBytesDelta = logicalBytesDelta; RecordedAt = recordedAt }
                    ]
        }

    /// The state after a DirectoryVersion retains this file, or None when nothing changes.
    let private retain recordedAt file state =
        match state.Retention, knownLength file with
        | Retained, _
        | RetainedWithoutLength, None -> None
        | NotRetained, None -> Some(advance recordedAt RetainedWithoutLength 0L state)
        | (NotRetained
          | RetainedWithoutLength),
          Some length -> Some(advance recordedAt Retained length state)

    /// The state after the last DirectoryVersion releases this file, or None when nothing changes.
    let private release recordedAt (file: FileVersion) state =
        match state.Retention, knownLength file with
        | NotRetained, _ -> None
        | RetainedWithoutLength, _ -> Some(advance recordedAt NotRetained 0L state)
        | Retained, Some length -> Some(advance recordedAt NotRetained -length state)
        | Retained, None -> invalidOp $"Whole file '{file.RelativePath}' was counted, but the DirectoryVersion releasing it has no length for it."

    /// Applies one transition to each file, writing only the states that change.
    let private updateStates dependencies repositoryId transition (files: KeyValuePair<string, FileVersion> array) (cancellationToken: CancellationToken) =
        task {
            for pair in files do
                cancellationToken.ThrowIfCancellationRequested()
                let! state = dependencies.ReadState repositoryId pair.Key cancellationToken

                match transition (dependencies.GetCurrentInstant()) pair.Value state with
                | None -> ()
                | Some next -> do! dependencies.WriteState repositoryId pair.Key next cancellationToken
        }
        :> Task

    /// Starts counting the whole files at one RelativeDirectory of a DirectoryVersion that a retained Reference reaches. A
    /// repeat changes nothing.
    ///
    /// Every turn reads the deletion mark again. A DirectoryVersion marked before that read starts no count, and one
    /// marked after it is released in a later turn, which ends what this turn started.
    let retainWith
        (dependencies: Dependencies)
        (repositoryId: RepositoryId)
        (directoryVersionId: DirectoryVersionId)
        (relativeDirectory: RelativePath)
        (cancellationToken: CancellationToken)
        : Task
        =
        task {
            match! dependencies.ReadDirectoryVersion repositoryId directoryVersionId cancellationToken with
            | Some dto when dto.DeletedAt.IsNone ->
                do!
                    updateStates
                        dependencies
                        repositoryId
                        retain
                        (countedFiles relativeDirectory dto.DirectoryVersion
                         |> Seq.toArray)
                        cancellationToken
            | _ -> ()
        }

    /// Stops counting each whole file at one RelativeDirectory that no other stored DirectoryVersion lists. A repeat changes
    /// nothing.
    ///
    /// Any other DirectoryVersion not marked deleted is a holder, whether or not a Reference has reached it. So one from
    /// an abandoned upload keeps an existing count going (decision 1364C).
    let releaseWith
        (dependencies: Dependencies)
        (directoryVersionDto: DirectoryVersionDto)
        (relativeDirectory: RelativePath)
        (cancellationToken: CancellationToken)
        : Task
        =
        task {
            let directoryVersion = directoryVersionDto.DirectoryVersion

            if directoryVersionDto.DeletedAt.IsNone then
                invalidArg (nameof directoryVersionDto) "Only a DirectoryVersion marked deleted can release its whole files."

            let unheld = Dictionary<string, FileVersion>(countedFiles relativeDirectory directoryVersion, StringComparer.Ordinal)

            /// Removes the files these DirectoryVersions hold, and asks for more pages only while some file has no holder.
            let removeHeld (stored: DirectoryVersionDto array) =
                for other in stored do
                    // The query can still show the released DirectoryVersion without its mark, so its id excludes it.
                    if other.DeletedAt.IsNone
                       && other.DirectoryVersion.DirectoryVersionId
                          <> directoryVersion.DirectoryVersionId then
                        for key in
                            (countedFiles relativeDirectory other.DirectoryVersion)
                                .Keys do
                            unheld.Remove key |> ignore

                unheld.Count > 0

            if unheld.Count > 0 then
                do! dependencies.VisitStoredDirectoryVersions directoryVersion.RepositoryId relativeDirectory removeHeld cancellationToken
                do! updateStates dependencies directoryVersion.RepositoryId release (Seq.toArray unheld) cancellationToken
        }

    /// Reads the stored DirectoryVersions that list a file at one RelativeDirectory, ignoring case, a page at a time, until
    /// `visit` answers false. A page or document that can't be read throws, because "could not read" must not pass for
    /// "nothing holds this file". For the same reason, a stored file without a RelativeDirectory matches every query.
    let visitStoredDirectoryVersions
        (container: Container)
        (repositoryId: RepositoryId)
        (relativeDirectory: RelativePath)
        (visit: DirectoryVersionDto array -> bool)
        (cancellationToken: CancellationToken)
        : Task
        =
        task {
            if isNull container then
                invalidOp "Stored DirectoryVersions cannot be queried: the Cosmos container is not initialized."

            let path = holderPath relativeDirectory

            // The other two ways that a file directly in the root can be stored.
            let slashPath, emptyPath =
                if path = RelativePath Constants.RootDirectoryPath then
                    RelativePath "/", RelativePath String.Empty
                else
                    path, path

            let query =
                QueryDefinition(
                    "SELECT c.State FROM c WHERE c.PartitionKey = @partitionKey AND c.PartitionKey2 = @grainType AND EXISTS(SELECT VALUE f FROM f IN c.State[0].Event.created.Files WHERE NOT IS_DEFINED(f.RelativeDirectory) OR STRINGEQUALS(f.RelativeDirectory, @path, true) OR STRINGEQUALS(f.RelativeDirectory, @slashPath, true) OR STRINGEQUALS(f.RelativeDirectory, @emptyPath, true))"
                )
                    .WithParameter("@partitionKey", repositoryId)
                    .WithParameter("@grainType", StateName.DirectoryVersion)
                    .WithParameter("@path", path)
                    .WithParameter("@slashPath", slashPath)
                    .WithParameter("@emptyPath", emptyPath)

            /// Rebuilds one DirectoryVersion from its events.
            let toDto (row: DirectoryVersionEventValue) =
                let dto =
                    row.State
                    |> Array.fold (fun current event -> DirectoryVersionDto.UpdateDto event current) DirectoryVersionDto.Default

                if dto.DirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
                    invalidOp "A stored DirectoryVersion has no Created event."

                dto

            use iterator = container.GetItemQueryIterator<DirectoryVersionEventValue>(query, requestOptions = QueryRequestOptions())
            let mutable reading = true

            while reading && iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync cancellationToken

                reading <-
                    page.Resource
                    |> Seq.map toDto
                    |> Seq.toArray
                    |> visit
        }
