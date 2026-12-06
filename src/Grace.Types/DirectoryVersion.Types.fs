namespace Grace.Types

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Repository
open Grace.Types.Common
open NodaTime
open MessagePack
open Orleans
open System
open System.Collections.Generic
open System.Runtime.Serialization

/// Contains directory version helpers.
module DirectoryVersion =

    /// The state held in the database when creating a physical deletion reminder for a DirectoryVersion.
    type PhysicalDeletionReminderState = { DeleteReason: DeleteReason; CorrelationId: CorrelationId }

    /// Represents directory version command.
    [<KnownType("GetKnownTypes")>]
    type DirectoryVersionCommand =
        | Create of directoryVersion: DirectoryVersion * repositoryDto: RepositoryDto
        | SetRecursiveSize of recursizeSize: int64
        | DeleteLogical of DeleteReason: DeleteReason
        | DeletePhysical
        | Undelete

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<DirectoryVersionCommand>()

    /// Defines the events for the DirectoryVersion actor.
    [<KnownType("GetKnownTypes")>]
    type DirectoryVersionEventType =
        | Created of directoryVersion: DirectoryVersion
        | RecursiveSizeSet of recursiveSize: int64
        | LogicalDeleted of DeleteReason: DeleteReason
        | PhysicalDeleted
        | Undeleted

    /// Record that holds the event type and metadata for a DirectoryVersion event.
    type DirectoryVersionEvent =
        {
            /// The DirectoryVersionEventType case that describes the event.
            Event: DirectoryVersionEventType
            /// The EventMetadata for the event. EventMetadata includes the Timestamp, CorrelationId, Principal, and a Properties dictionary.
            Metadata: EventMetadata
        }

    /// The DirectoryVersionDto is a data transfer object that represents a directory version in the system.
    [<MessagePackObject>]
    type DirectoryVersionDto =
        {
            [<Key(0)>]
            DirectoryVersion: DirectoryVersion
            [<Key(1)>]
            RecursiveSize: int64
            [<Key(2)>]
            DeletedAt: Instant option
            [<Key(3)>]
            DeleteReason: DeleteReason
            [<Key(4)>]
            HashesValidated: bool
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                DirectoryVersion = DirectoryVersion.Default
                RecursiveSize = Constants.InitialDirectorySize
                DeletedAt = None
                DeleteReason = String.Empty
                HashesValidated = false
            }

        /// Creates the DTO shape used to carry partial updates without mutating the persisted aggregate directly.
        static member UpdateDto directoryVersionEvent currentDirectoryVersionDto =
            let directoryVersionEventType = directoryVersionEvent.Event

            match directoryVersionEventType with
            | Created directoryVersion -> { currentDirectoryVersionDto with DirectoryVersion = directoryVersion }
            | RecursiveSizeSet recursiveSize -> { currentDirectoryVersionDto with RecursiveSize = recursiveSize }
            | LogicalDeleted deleteReason -> { currentDirectoryVersionDto with DeletedAt = Some(getCurrentInstant ()); DeleteReason = deleteReason }
            | PhysicalDeleted -> currentDirectoryVersionDto // Do nothing because it's about to be deleted anyway.
            | Undeleted -> { currentDirectoryVersionDto with DeletedAt = None; DeleteReason = String.Empty }

    /// Reads and writes the typed answer a save or Reference create gets when it names DirectoryVersions the server no
    /// longer has. A DirectoryVersion is missing when its actor holds no state, or when it is condemned (DeletedAt is
    /// set), because a new save must never revive it.
    module MissingDirectoryVersions =

        /// Names the GraceError property that lists the missing DirectoryVersionIds as an array of GUID strings.
        [<Literal>]
        let PropertyName = "MissingDirectoryVersionIds"

        /// Reports whether a DirectoryVersion state read cannot be referenced by a new save or Reference.
        let isMissingOrCondemned (directoryVersionDto: DirectoryVersionDto) =
            directoryVersionDto.DirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty
            || directoryVersionDto.DeletedAt.IsSome

        /// Adds the missing DirectoryVersionIds to a GraceError, keeping first-seen order and dropping duplicates and
        /// empty ids. An error with no remaining ids is returned unchanged.
        let addTo (directoryVersionIds: DirectoryVersionId seq) (graceError: GraceError) =
            let ids =
                directoryVersionIds
                |> Seq.filter (fun directoryVersionId -> directoryVersionId <> DirectoryVersionId.Empty)
                |> Seq.distinct
                |> Seq.map (fun directoryVersionId -> directoryVersionId.ToString())
                |> Seq.toArray

            if ids.Length > 0 then graceError.Properties[ PropertyName ] <- ids

            graceError

        /// Parses one GUID, ignoring blanks and the empty GUID.
        let private tryParseId (text: string) =
            match Guid.TryParse(text) with
            | true, directoryVersionId when directoryVersionId <> DirectoryVersionId.Empty -> Some directoryVersionId
            | _ -> None

        /// Reads ids from the shapes the property takes in memory, after Orleans serialization, and after JSON.
        let rec private idsFromValue (value: obj) : DirectoryVersionId seq =
            match value with
            | null -> Seq.empty
            | :? Guid as directoryVersionId ->
                tryParseId (directoryVersionId.ToString())
                |> Option.toList
                :> seq<_>
            | :? string as text -> tryParseId text |> Option.toList :> seq<_>
            | :? System.Text.Json.JsonElement as element ->
                match element.ValueKind with
                | System.Text.Json.JsonValueKind.Array ->
                    element.EnumerateArray()
                    |> Seq.collect (fun item -> idsFromValue (box item))
                    |> Seq.toArray
                    :> seq<_>
                | System.Text.Json.JsonValueKind.String -> idsFromValue (box (element.GetString()))
                | _ -> Seq.empty
            | :? System.Collections.IEnumerable as items ->
                items
                |> Seq.cast<obj>
                |> Seq.collect idsFromValue
                |> Seq.toArray
                :> seq<_>
            | _ -> Seq.empty

        /// Returns the missing DirectoryVersionIds a GraceError carries, or an empty array when it carries none.
        let get (graceError: GraceError) : DirectoryVersionId array =
            if
                isNull (box graceError)
                || isNull graceError.Properties
            then
                Array.empty
            else
                let mutable value = null

                if graceError.Properties.TryGetValue(PropertyName, &value) then
                    idsFromValue value |> Seq.distinct |> Seq.toArray
                else
                    Array.empty

        /// Returns the DirectoryVersionIds that the root or a DirectoryVersion in a recursive traversal declares as a
        /// child, but that the traversal does not hold, or holds condemned. An empty array means the traversal is
        /// complete. It checks only the traversal it is given: a stale but complete cached traversal, or a deletion after
        /// the read, is not caught here.
        let inTraversal (root: DirectoryVersion) (traversal: DirectoryVersionDto seq) : DirectoryVersionId array =
            let held = System.Collections.Generic.Dictionary<DirectoryVersionId, DirectoryVersionDto>()

            for directoryVersionDto in traversal do
                let directoryVersionId = directoryVersionDto.DirectoryVersion.DirectoryVersionId

                if directoryVersionId <> DirectoryVersionId.Empty then
                    held[directoryVersionId] <- directoryVersionDto

            // A missing or condemned entry declares nothing trustworthy, so only present entries add declared children.
            let declaring =
                Seq.append
                    [ root ]
                    (held.Values
                     |> Seq.filter (fun directoryVersionDto -> not (isMissingOrCondemned directoryVersionDto))
                     |> Seq.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion))

            declaring
            |> Seq.collect (fun directoryVersion -> directoryVersion.Directories)
            |> Seq.filter (fun childId ->
                childId <> DirectoryVersionId.Empty
                && match held.TryGetValue childId with
                   | true, childDto -> isMissingOrCondemned childDto
                   | _ -> true)
            |> Seq.distinct
            |> Seq.toArray
