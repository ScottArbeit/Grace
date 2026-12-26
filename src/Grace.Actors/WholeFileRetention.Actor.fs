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
/// recorded: a release queries the other stored DirectoryVersions of the same RelativePath instead.
///
/// RelativePaths match ignoring case, as in PromotionSetActor (decision 1364R2B). Object keys keep their original spelling
/// and match exactly, because storage keeps `Src/a.fs` and `src/a.fs` as two objects.
///
/// Nothing calls this module yet. How `State` is saved, and which grain serializes the calls, still need approval.
///
/// Whoever connects it must keep these rules:
/// - Run `retainWith` and `releaseWith` for one `turnKey` one at a time.
/// - Call `retainWith` for a DirectoryVersion that a retained Reference reaches, before its incoming ParentChild
///   relationship is written. A redelivery skips a child that already has that relationship.
/// - Call `releaseWith` after reclaim has marked the DirectoryVersion deleted and before its state is cleared, so an
///   interrupted release still has the file list to retry with.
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
            /// Passes each page of stored DirectoryVersions with this RelativePath, ignoring case, to the visitor until it
            /// answers false.
            VisitStoredDirectoryVersions: RepositoryId -> RelativePath -> (DirectoryVersionDto array -> bool) -> CancellationToken -> Task
            ReadState: RepositoryId -> string -> CancellationToken -> Task<State>
            WriteState: RepositoryId -> string -> State -> CancellationToken -> Task
            GetCurrentInstant: unit -> Instant
        }

    /// The RelativePath a DirectoryVersion's holders are matched by. A root is stored as "." or "/", and the
    /// RelativeDirectory of a file whose path starts with "/" is empty.
    let private holderPath (relativePath: RelativePath) =
        if String.IsNullOrEmpty relativePath
           || relativePath = RelativePath "/" then
            RelativePath Constants.RootDirectoryPath
        else
            relativePath

    /// Names the turn that every retain and release for one DirectoryVersion path shares, however the path is cased. It is
    /// not a storage key.
    let turnKey (repositoryId: RepositoryId) (relativePath: RelativePath) =
        let path = (holderPath relativePath).ToUpperInvariant()
        $"{repositoryId:N}|{path}"

    /// The DirectoryVersion's distinct whole files by object key. A manifest-backed file is counted by its manifest.
    ///
    /// The object key contains the file's path, so a release looks for holders only among DirectoryVersions at the file's
    /// own directory. Save doesn't require that match, so a file listed anywhere else is left out here. It is never
    /// counted, rather than counted with no way to know when to stop.
    let countedFiles (directoryVersion: DirectoryVersion) : IReadOnlyDictionary<string, FileVersion> =
        let files = Dictionary<string, FileVersion>(StringComparer.Ordinal)
        let directoryPath = holderPath directoryVersion.RelativePath

        for file in directoryVersion.Files do
            if
                DirectoryVersion.isWholeFileContentReference file
                && String.Equals(holderPath file.RelativeDirectory, directoryPath, StringComparison.OrdinalIgnoreCase)
            then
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

    /// Starts counting each whole file of a DirectoryVersion that a retained Reference reaches. A repeat changes nothing.
    ///
    /// The deletion mark is read inside the turn. A DirectoryVersion marked before that read starts no count, and one
    /// marked after it is released in a later turn, which ends what this turn started.
    let retainWith
        (dependencies: Dependencies)
        (repositoryId: RepositoryId)
        (directoryVersionId: DirectoryVersionId)
        (cancellationToken: CancellationToken)
        : Task
        =
        task {
            match! dependencies.ReadDirectoryVersion repositoryId directoryVersionId cancellationToken with
            | Some dto when dto.DeletedAt.IsNone ->
                do! updateStates dependencies repositoryId retain (countedFiles dto.DirectoryVersion |> Seq.toArray) cancellationToken
            | _ -> ()
        }

    /// Stops counting each whole file that no other stored DirectoryVersion holds. A repeat changes nothing.
    ///
    /// Any other DirectoryVersion not marked deleted is a holder, whether or not a Reference has reached it. So one from
    /// an abandoned upload keeps an existing count going (decision 1364C).
    let releaseWith (dependencies: Dependencies) (directoryVersionDto: DirectoryVersionDto) (cancellationToken: CancellationToken) : Task =
        task {
            let directoryVersion = directoryVersionDto.DirectoryVersion

            if directoryVersionDto.DeletedAt.IsNone then
                invalidArg (nameof directoryVersionDto) "Only a DirectoryVersion marked deleted can release its whole files."

            let unheld = Dictionary<string, FileVersion>(countedFiles directoryVersion, StringComparer.Ordinal)

            /// Removes the files these DirectoryVersions hold, and asks for more pages only while some file has no holder.
            let removeHeld (stored: DirectoryVersionDto array) =
                for other in stored do
                    // The query can still show the released DirectoryVersion without its mark, so its id excludes it.
                    if other.DeletedAt.IsNone
                       && other.DirectoryVersion.DirectoryVersionId
                          <> directoryVersion.DirectoryVersionId then
                        for key in (countedFiles other.DirectoryVersion).Keys do
                            unheld.Remove key |> ignore

                unheld.Count > 0

            if unheld.Count > 0 then
                do! dependencies.VisitStoredDirectoryVersions directoryVersion.RepositoryId directoryVersion.RelativePath removeHeld cancellationToken
                do! updateStates dependencies directoryVersion.RepositoryId release (Seq.toArray unheld) cancellationToken
        }

    /// Reads the stored DirectoryVersions with one RelativePath, ignoring case, a page at a time, until `visit` answers
    /// false. A page or document that can't be read throws, because "could not read" must not pass for "nothing holds this file".
    let visitStoredDirectoryVersions
        (container: Container)
        (repositoryId: RepositoryId)
        (relativePath: RelativePath)
        (visit: DirectoryVersionDto array -> bool)
        (cancellationToken: CancellationToken)
        : Task
        =
        task {
            if isNull container then
                invalidOp "Stored DirectoryVersions cannot be queried: the Cosmos container is not initialized."

            let path = holderPath relativePath

            let otherPath =
                if path = RelativePath Constants.RootDirectoryPath then
                    RelativePath "/"
                else
                    path

            let query =
                QueryDefinition(
                    "SELECT c.State FROM c WHERE c.PartitionKey = @partitionKey AND c.PartitionKey2 = @grainType AND (STRINGEQUALS(c.State[0].Event.created.RelativePath, @path, true) OR STRINGEQUALS(c.State[0].Event.created.RelativePath, @otherPath, true))"
                )
                    .WithParameter("@partitionKey", repositoryId)
                    .WithParameter("@grainType", StateName.DirectoryVersion)
                    .WithParameter("@path", path)
                    .WithParameter("@otherPath", otherPath)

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
