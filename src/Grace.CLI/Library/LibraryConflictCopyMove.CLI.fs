namespace Grace.CLI

open System
open System.Globalization
open Grace.Shared.Validation.Library
open Grace.Types
open Grace.Types.Library
open Grace.CLI.LibraryOperation

/// #1148: move first. When the server keeps a local save or folder as a conflict copy, this copy moves its own entry to
/// the conflict-copy name before it applies the change that arrives at the original name. It never overwrites, and the
/// local bytes go with the entry. It records the move by rewriting SourcePath of the moved operation and of every pending
/// Save chained on it, in one LibraryLocalState transaction. There's no intent-to-move record: the conflict-copy name
/// carries the operation's id, so an entry there for a non-terminal operation means the move already happened, and the
/// next run finishes it from the stored receipt before its first capture. "Moved" is derived, never stored: an
/// operation's SourcePath is its receipt's conflict-copy path, or it chains on such an operation.
///
/// Everything here is a pure decision. Sync supplies what's on disk and makes the effects.
module internal LibraryConflictCopyMove =

    /// One reading of a conflict-copy name: the name it may have been made from, the operation id prefix it carries and
    /// the attempt number. The name keeps only the first nine hex digits of the operation id (see conflictName), so a
    /// prefix identifies the operation only among this copy's own operations, and only together with the exact name
    /// check in conflictCopyNameOf.
    type ConflictCopyName = { OriginalName: string; OperationIdPrefix: string; Attempt: int }

    /// The ".conflict-" marker plus the nine hex digits conflictName keeps.
    [<Literal>]
    let private Marker = ".conflict-"

    [<Literal>]
    let private PrefixLength = 9

    /// The suffix conflictName gives every name made for this operation, whatever the attempt.
    let private suffixOf (operationId: Guid) =
        Marker
        + operationId
            .ToString("N")
            .Substring(0, PrefixLength)

    /// Whether a name carries this operation's conflict-copy suffix. The stored receipt's exact name is the authority
    /// for where a copy goes; this only checks that the name was made for this operation.
    let carriesOperationId (operationId: Guid) (name: string) = name.Contains(suffixOf operationId, StringComparison.Ordinal)

    /// Every way a name can be read as a conflict copy, or none when it isn't one. A name can read more than one way:
    /// "bundle.conflict-<id>.001" is attempt 0 of "bundle.001", and "log.conflict-<id>.123" is attempt 0 of "log.123"
    /// and attempt 123 of "log". conflictCopyNameOf keeps only the readings the shared rule actually produces.
    let conflictCopyNameReadings (name: string) =
        let isHex (text: string) = text |> Seq.forall Char.IsAsciiHexDigitLower
        let extensionLike (text: string) = text = "" || text.StartsWith('.')

        [
            let mutable index = name.IndexOf(Marker, StringComparison.Ordinal)

            while index >= 0 do
                let digitsAt = index + Marker.Length

                if
                    digitsAt + PrefixLength <= name.Length
                    && isHex (name.Substring(digitsAt, PrefixLength))
                then
                    let before = name.Substring(0, index)
                    let prefix = name.Substring(digitsAt, PrefixLength)
                    let rest = name.Substring(digitsAt + PrefixLength)

                    if extensionLike rest then
                        yield { OriginalName = before + rest; OperationIdPrefix = prefix; Attempt = 0 }

                    // A later attempt is ".<number>", written without leading zeros, before the extension.
                    if rest.StartsWith('.') then
                        let digits =
                            rest.Substring(1)
                            |> Seq.takeWhile Char.IsAsciiDigit
                            |> Seq.toArray
                            |> String

                        let extension = rest.Substring(1 + digits.Length)

                        match Int32.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture) with
                        | true, attempt when
                            attempt > 0
                            && not (digits.StartsWith('0'))
                            && extensionLike extension
                            ->
                            yield { OriginalName = before + extension; OperationIdPrefix = prefix; Attempt = attempt }
                        | _ -> ()

                index <- name.IndexOf(Marker, index + 1, StringComparison.Ordinal)
        ]

    /// Whether a Library item can have this name: one portable segment, stored as normalized. A name normalization
    /// can't read, such as one with an unpaired UTF-16 surrogate, which Windows allows in a filename, isn't one.
    let private legalName (name: string) =
        try
            match normalizeName name with
            | Ok normalized -> String.Equals(normalized, name, StringComparison.Ordinal)
            | Error _ -> false
        with
        | :? ArgumentException -> false

    /// The legal originals the shared rule may have cut to `stem`, before `extension`, for this attempt in a folder at
    /// `parentPath`: enough that every name it makes by cutting regenerates from one of them. The rule cuts a stem at the
    /// last rune that fits a byte budget, the segment limit's or the path limit's (#1126), so a cut stem falls short of
    /// that budget by k bytes, 0 to 3, and the next rune took more than k. A shorter original that keeps its extension
    /// regenerates the same name on its own; these stand-ins matter when the extension couldn't be kept, because
    /// shortening such an original would change its extension. An original that starts with the stem, goes on with a
    /// rune of exactly k + 1 bytes and then plain letters, before the same extension, has the same extension-rule outcome
    /// as any legal original cut there.
    let private cutOriginals (parentPath: string) (stem: string) (extension: string) attempt =
        let bytes (value: string) = Text.Encoding.UTF8.GetByteCount value

        let fixedBytes =
            Marker.Length
            + PrefixLength
            + (if attempt = 0 then 0 else 1 + (string attempt).Length)
            + bytes extension

        let pathBudget =
            MaximumPathBytes
            - bytes (parentPath.Normalize(Text.NormalizationForm.FormC))
            - 1

        [ MaximumSegmentBytes; pathBudget ]
        |> List.distinct
        |> List.collect (fun budget ->
            let short = budget - fixedBytes - bytes stem

            if short < 0 || short > 3 then
                []
            else
                let next = [| "a"; "é"; "€"; "😀" |][short]

                let room =
                    MaximumSegmentBytes
                    - bytes stem
                    - bytes next
                    - bytes extension

                [
                    for letters in 0..room -> stem + next + String('a', letters) + extension
                ])

    /// Whether `name` is exactly the conflict-copy name this operation's id gives some legal original name in the folder
    /// at `parentPath`, by the one shared rule the server and sync use. Each place the operation's suffix appears splits
    /// the name into a stem and an extension; the original is the two together unless the rule cut the stem to fit, and
    /// a cut name is accepted only when a legal original cut at the same place regenerates it.
    let conflictCopyNameOf (parentPath: string) (operationId: Guid) (name: string) =
        let id = operationId.ToString("N")

        let splits (suffix: string) =
            let rec from (start: int) =
                seq {
                    let index = name.IndexOf(suffix, start, StringComparison.Ordinal)

                    if index >= 0 then
                        yield name.Substring(0, index), name.Substring(index + suffix.Length)
                        yield! from (index + 1)
                }

            from 0

        carriesOperationId operationId name
        && conflictCopyNameReadings name
           |> List.filter (fun reading -> id.StartsWith(reading.OperationIdPrefix, StringComparison.Ordinal))
           |> List.map (fun reading -> reading.Attempt)
           |> List.distinct
           |> List.exists (fun attempt ->
               splits (
                   suffixOf operationId
                   + (if attempt = 0 then "" else $".{attempt}")
               )
               |> Seq.exists (fun (stem, extension) ->
                   (stem + extension)
                   :: cutOriginals parentPath stem extension attempt
                   |> List.exists (fun original ->
                       conflictName parentPath original operationId attempt = name
                       && legalName original)))

    /// The one operation among these whose id a conflict-copy name in the folder at `parentPath` carries, or None when no
    /// operation or more than one does.
    let operationOfConflictCopyName (parentPath: string) (operations: Operation array) (name: string) =
        match operations
              |> Array.filter (fun operation -> conflictCopyNameOf parentPath operation.OperationId name)
            with
        | [| operation |] -> Some operation
        | _ -> None

    /// The folder part of a repository-relative path, with its trailing slash, or None for a path with no folder.
    let private folderOf (path: string) =
        let slash = path.LastIndexOf('/')
        if slash <= 0 then None else Some(path.Substring(0, slash + 1))

    /// The last segment of a repository-relative path.
    let private nameOf (path: string) = path.Substring(path.LastIndexOf('/') + 1)

    /// The parent and exact name a local save's or folder's stored receipt gives its conflict copy, when the receipt is
    /// a conflict copy of this operation under the same parent item, with this operation's suffix.
    let private receiptConflictCopy (operation: Operation) =
        match operation.Work, acceptance operation with
        | (OperationWork.SavedFile _
          | OperationWork.DirectoryCreate _),
          Some receipt when
            receipt.Change.Conflict.IsSome
            && receipt.Change.OperationId = operation.OperationId
            ->
            match receipt.Change.Item.Namespace with
            | Some ns when
                ns.Parent = operation.Placement.Parent
                && carriesOperationId operation.OperationId ns.Name
                ->
                Some(ns.Parent, ns.Name)
            | _ -> None
        | _ -> None

    /// #1148: where a local save's or folder's own entry is now, and where its conflict copy goes, when its stored
    /// receipt is a conflict copy: both in the folder the receipt's parent item is in on this copy now. `parentPath`
    /// resolves a parent to that folder's repository-relative path, or None (sync's tryParentPath over materialized
    /// items). SourcePath was captured in that parent's folder, so this settles an earlier rename or move of the folder,
    /// or of one above it: once applied, the folder's contents went with it, and the entry is found under its own name in
    /// the folder's path now. While such a change is still pending, the folder resolves where SourcePath is and the move
    /// happens there first. Source and destination are always in one folder. None when there's no such receipt, the
    /// receipt puts the copy under another parent or under a name without this operation's suffix, or the parent can't
    /// be resolved here; those aren't moved.
    let conflictCopyPlacement (parentPath: LibraryParentDto -> string option) (operation: Operation) =
        receiptConflictCopy operation
        |> Option.bind (fun (parent, name) ->
            parentPath parent
            |> Option.map (fun path ->
                let folder = path + "/"

                let source =
                    match folderOf operation.SourcePath with
                    | Some captured when pathsEqual captured folder -> operation.SourcePath
                    | _ -> folder + nameOf operation.SourcePath

                source, folder + name))

    /// Where a local save's or folder's own entry goes when its stored receipt is a conflict copy (conflictCopyPlacement).
    let conflictCopyPath (parentPath: LibraryParentDto -> string option) (operation: Operation) =
        conflictCopyPlacement parentPath operation
        |> Option.map snd

    /// Whether this operation's move is recorded: its SourcePath already ends in the receipt's conflict-copy name. It
    /// needs no parent path, so a later rename of a folder above doesn't change it.
    let moveRecorded (operation: Operation) =
        receiptConflictCopy operation
        |> Option.exists (fun (_, name) -> pathsEqual (nameOf operation.SourcePath) name)

    /// Finds the operation that carries `id`'s intent among these: `id`'s own, or its replacement after it expired (#1145).
    let private find (operations: Operation array) id = LibraryOperation.carrying operations id

    /// Whether an operation belongs to a moved chain: its own move is recorded, or it chains on an operation whose move
    /// is, directly or through other saves.
    let rec inMovedChain (operations: Operation array) (operation: Operation) =
        moveRecorded operation
        || (operation.PredecessorId
            |> Option.bind (find operations)
            |> Option.exists (inMovedChain operations))

    /// One step that finishes a conflict copy's move. Sync takes them at run start before the first capture, and in
    /// apply after its capture and before its target checks, until none is left.
    [<RequireQualifiedAccess>]
    type MoveStep =
        /// Move the entry at the operation's SourcePath to its conflict-copy path, never over anything, then record it.
        | Move of operation: Operation * source: string * destination: string
        /// An earlier run moved the entry and stopped before recording it: record the move.
        | Record of operation: Operation * destination: string

    /// Decides what's left of one operation's move from what's on disk at its two paths (conflictCopyPlacement;
    /// `observe` gives the kind of entry at a repository-relative path, or None). An entry of the operation's kind at
    /// the conflict-copy path means the move happened; whatever else is at the original path then is a later save,
    /// which capture finds there.
    let stepFor (parentPath: LibraryParentDto -> string option) (observe: string -> Common.ItemKind option) (operation: Operation) =
        if operation.Terminal
           || operation.Direction <> "local"
           || moveRecorded operation then
            None
        else
            match conflictCopyPlacement parentPath operation with
            | Some (source, destination) ->
                match observe destination with
                | Some kind when kind = operation.Kind -> Some(MoveStep.Record(operation, destination))
                // Something else holds the name; apply's own checks stop on it rather than this rule guessing.
                | Some _ -> None
                | None ->
                    match observe source with
                    | Some kind when kind = operation.Kind -> Some(MoveStep.Move(operation, source, destination))
                    | _ -> None
            | _ -> None

    /// Whether this copy holds durable proof that its entry is in the way of the other kind: a pending incoming change
    /// of a live item, of the other kind, at exactly the entry's original path now (conflictCopyPlacement). Apply stores
    /// that incoming row before it takes any move step, so the proof survives a restart. A receipt alone doesn't prove
    /// it: the server keeps a stale edit of the same kind as a conflict copy too, and main's own handling covers that.
    /// Nor does a delete, which says nothing about what takes the name next. Without the proof, no move or record.
    let provenOppositeKind (parentPath: LibraryParentDto -> string option) (operations: Operation array) (operation: Operation) =
        match conflictCopyPlacement parentPath operation with
        | None -> false
        | Some (source, _) ->
            operations
            |> Array.exists (fun incoming ->
                match incoming.Work with
                | OperationWork.Incoming (change, _, _, _) ->
                    not incoming.Terminal
                    && change.Item.Tombstone.IsNone
                    && incoming.Kind <> operation.Kind
                    && change.Item.Namespace
                       |> Option.bind (fun ns ->
                           parentPath ns.Parent
                           |> Option.map (fun parent -> parent + "/" + ns.Name))
                       |> Option.exists (pathsEqual source)
                | _ -> false)

    /// The first operation in capture order with a move step left, and that step. Only an operation whose entry is
    /// proven in the way of the other kind (provenOppositeKind) gets a step.
    let nextStep (parentPath: LibraryParentDto -> string option) (observe: string -> Common.ItemKind option) (operations: Operation array) =
        operations
        |> Array.filter (provenOppositeKind parentPath operations)
        |> Array.tryPick (stepFor parentPath observe)

    /// Replaces only SourcePath in a saved file's or folder's intent.
    let withSourcePath (path: string) (operation: Operation) =
        match operation.Work with
        | OperationWork.SavedFile (intent, progress) -> { operation with Work = OperationWork.SavedFile({ intent with SourcePath = path }, progress) }
        | OperationWork.DirectoryCreate (intent, progress) ->
            { operation with Work = OperationWork.DirectoryCreate({ intent with SourcePath = path }, progress) }
        | _ -> invalidOp "Only a saved file or a folder create records a conflict-copy move."

    /// Whether `updated` is `expected` with nothing but SourcePath changed: the one change a move record may write.
    let onlySourcePathChanged (expected: Operation) (updated: Operation) =
        match expected.Work with
        | OperationWork.SavedFile _
        | OperationWork.DirectoryCreate _ -> withSourcePath updated.SourcePath expected = updated
        | _ -> false

    /// The rows one move record rewrites, in order, each as read and as it will be written: the moved operation, then
    /// every pending Save chained on it, directly or through another, that was captured at the same path, or at the
    /// path the entry is at now after a folder above it was renamed (conflictCopyPlacement), in capture order. That's
    /// 1 + k rows in one transaction. Error when the operation isn't one whose move is left to record.
    let sourcePathRewrite (parentPath: LibraryParentDto -> string option) (operations: Operation array) (moved: Operation) =
        match find operations moved.OperationId, conflictCopyPlacement parentPath moved with
        | None, _ -> Error "The operation isn't among the stored operations."
        | Some current, _ when current <> moved -> Error "The operation changed after it was read."
        | _ when moved.Terminal -> Error "A terminal operation's move isn't recorded."
        | _ when moveRecorded moved -> Error "The move is already recorded."
        | _, None -> Error "The operation has no conflict-copy receipt it can place on this copy."
        | _, Some (source, destination) ->
            let original = moved.SourcePath

            let rec chainedOn (operation: Operation) =
                operation.PredecessorId
                |> Option.bind (find operations)
                |> Option.exists (fun predecessor ->
                    predecessor.OperationId = moved.OperationId
                    || chainedOn predecessor)

            let chained =
                operations
                |> Array.filter (fun operation ->
                    operation.Direction = "local"
                    && not operation.Terminal
                    && operation.OperationId <> moved.OperationId
                    && (pathsEqual operation.SourcePath original
                        || pathsEqual operation.SourcePath source)
                    && chainedOn operation)

            Array.append [| moved |] chained
            |> Array.map (fun operation -> operation, withSourcePath destination operation)
            |> Ok

    /// #1148: the step a pass of conflict-copy moves takes next. Sync's pass (finishConflictCopyMoves) asks for it again
    /// after every step, from the operations and disk as they are then, so a pass interrupted anywhere resumes from what's
    /// on disk.
    [<RequireQualifiedAccess>]
    type ConflictCopyStep =
        /// Rename the entry at `source` to `destination` beside it, never over anything. Nothing is recorded with it:
        /// the next plan, from what's on disk then, gives the record.
        | Move of operation: Operation * source: string * destination: string
        /// The entry is at its conflict-copy name: write these rows, each as read and as it will be written, in one
        /// transaction (sourcePathRewrite).
        | Record of operation: Operation * rows: (Operation * Operation) array
        /// No move or record is left that this pass can take.
        | Done

    /// Whether a pass still owes this operation a move or its record: a local save or folder, not terminal, not yet
    /// recorded, whose entry is proven in the way of the other kind (provenOppositeKind; nextStep decides the same set).
    let private owesMove (parentPath: LibraryParentDto -> string option) (operations: Operation array) (operation: Operation) =
        operation.Direction = "local"
        && not operation.Terminal
        && not (moveRecorded operation)
        && provenOppositeKind parentPath operations operation

    /// The repository-relative paths the next plan needs probed, in capture order without repeats: each owed
    /// operation's conflict-copy path and the path its entry is at now. Empty when nothing is owed, so a pass that owes
    /// nothing opens nothing on disk.
    let conflictCopyProbes (parentPath: LibraryParentDto -> string option) (operations: Operation array) =
        operations
        |> Array.filter (owesMove parentPath operations)
        |> Array.collect (fun operation ->
            match conflictCopyPlacement parentPath operation with
            | Some (source, destination) -> [| destination; source |]
            | None -> [||])
        |> Array.distinct
        |> Array.toList

    /// The next step of a pass, from the operations as read and `probed`: the kind of entry at each path
    /// conflictCopyProbes named, or None when nothing is there. It reads nothing itself, so sync's pass is only the
    /// probes, this plan, and the rename or record it names. Raises when a path it needs wasn't probed.
    let planConflictCopyStep (parentPath: LibraryParentDto -> string option) (operations: Operation array) (probed: Map<string, Common.ItemKind option>) =
        let observe path =
            match probed.TryFind path with
            | Some kind -> kind
            | None -> invalidArg (nameof probed) $"'{path}' wasn't probed."

        match nextStep parentPath observe operations with
        | None -> ConflictCopyStep.Done
        | Some (MoveStep.Move (operation, source, destination)) -> ConflictCopyStep.Move(operation, source, destination)
        | Some (MoveStep.Record (operation, _)) ->
            match sourcePathRewrite parentPath operations operation with
            | Ok rows -> ConflictCopyStep.Record(operation, rows)
            | Error reason -> invalidOp reason

    /// Whether capture may match a file at `relative` to this pending operation by its item. After a recorded move, a
    /// moved chain is matched by item only at its own SourcePath, so a file at the original path is never taken for it
    /// or chained onto it.
    let matchesByItemAt (operations: Operation array) (relative: string) (operation: Operation) =
        not (inMovedChain operations operation)
        || pathsEqual operation.SourcePath relative

    /// The item an unapplied save edits, as far as this copy knows: the one it was captured against, or the one its
    /// create, or the save it chains on, produced (capture's own rule, #1146).
    let rec editedItemId (operations: Operation array) (operation: Operation) =
        match operation.MaterializedBase, operation.Accepted with
        | Some item, _ -> Some item.ItemId
        | None, Some change -> Some change.Item.ItemId
        | None, None ->
            operation.PredecessorId
            |> Option.bind (find operations)
            |> Option.bind (editedItemId operations)

    /// The pending saves capture compares a file's bytes with: those captured at its path, or else the pending saves of
    /// the live item there, leaving out a moved chain away from its own SourcePath.
    let savesComparedAt (operations: Operation array) (prior: LibraryItemDto option) (relative: string) =
        let pending =
            operations
            |> Array.filter (fun operation ->
                operation.Direction = "local"
                && not operation.Terminal)

        let samePath =
            pending
            |> Array.filter (fun operation -> pathsEqual operation.SourcePath relative)

        if samePath.Length > 0 then
            samePath
        else
            match prior with
            | Some prior ->
                pending
                |> Array.filter (fun operation ->
                    (operation.MaterializedBase
                     |> Option.exists (fun materialized -> materialized.ItemId = prior.ItemId))
                    && matchesByItemAt operations relative operation)
            | None -> [||]

    /// The pending save a new capture at `relative` chains on (#1146): the newest one of the live item there, or with
    /// none live, the newest one captured at this path. A moved chain is left out away from its own SourcePath.
    let predecessorAt (operations: Operation array) (prior: LibraryItemDto option) (relative: string) =
        operations
        |> Array.filter (fun operation ->
            operation.Direction = "local"
            && not operation.Terminal
            && operation.SourceObject.IsSome
            && (match prior with
                | Some item ->
                    editedItemId operations operation = Some item.ItemId
                    && matchesByItemAt operations relative operation
                | None -> pathsEqual operation.SourcePath relative))
        |> Array.tryLast

    /// Where #1164's lookup expects a deleted item's latest pending save: at its rewritten SourcePath when it's in a
    /// moved chain, otherwise where the deleted item's kept file sits now (`keptPath`).
    let keptSaveKey (operations: Operation array) (save: Operation) (keptPath: string option) =
        if inMovedChain operations save then Some save.SourcePath else keptPath

    /// The versions of an item a pending save edits: the one it was captured against and, for a save chained on an
    /// earlier save, the version that save's accepted change made, which its own request edits (as sync's editBase).
    let private editedVersions (operations: Operation array) (operation: Operation) =
        let predecessorChange =
            match operation.Work with
            | OperationWork.SavedFile ({ Base = SavedBase.PendingSave (id, _) }, _) ->
                find operations id
                |> Option.bind (fun predecessor ->
                    acceptance predecessor
                    |> Option.filter (fun receipt -> receipt.Change.OperationId = predecessor.OperationId))
                |> Option.map (fun receipt -> receipt.Change.Item)
            | _ -> None

        [
            operation.MaterializedBase
            predecessorChange
        ]
        |> List.choose id

    /// Whether a live item's own file has moved away from the item's path to a conflict copy: a recorded move of a
    /// pending save that edits exactly this version of the item, the one it was captured against or, for a chained save,
    /// the one its predecessor's accepted change made. Until that save's own change applies, or an incoming change
    /// rewrites the item here, an entry at the item's path is a new save, even one with the item's materialized bytes.
    /// Capture mustn't take it for the unchanged item, and an incoming delete of the item mustn't remove it.
    let entryMovedAway (operations: Operation array) (item: LibraryItemDto) =
        operations
        |> Array.exists (fun operation ->
            operation.Direction = "local"
            && not operation.Terminal
            && moveRecorded operation
            && editedVersions operations operation
               |> List.exists (fun edited ->
                   edited.ItemId = item.ItemId
                   && edited.LastChangeCursor = item.LastChangeCursor))
