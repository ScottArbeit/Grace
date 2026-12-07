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

    /// What a conflict-copy name says about the name it was made from and the operation that made it. The name keeps
    /// only the first nine hex digits of the operation id (see conflictName), so a prefix identifies the operation only
    /// among this copy's own operations, and only together with the exact name check in conflictCopyNameOf.
    type ConflictCopyName = { OriginalName: string; OperationIdPrefix: string; Attempt: int }

    /// The ".conflict-" marker plus the nine hex digits conflictName keeps.
    [<Literal>]
    let private Marker = ".conflict-"

    [<Literal>]
    let private PrefixLength = 9

    /// Reads a conflict-copy name back into its parts, or None when the name isn't one. The original name is the stem
    /// and the extension around the suffix; near the 255-byte segment limit the stem may be shortened (#1126). A name
    /// like "log.conflict-<id>.123" reads as attempt 123 of "log", though it's also attempt 0 of "log.123": both give
    /// the same name, so the operation it names is the same either way.
    let tryParseConflictCopyName (name: string) =
        let isHex (text: string) = text |> Seq.forall Char.IsAsciiHexDigitLower

        let rec search from =
            let index = name.LastIndexOf(Marker, from, StringComparison.Ordinal)

            if index <= 0 then
                None
            else
                let digitsAt = index + Marker.Length
                let after = digitsAt + PrefixLength

                let parsed =
                    if
                        after > name.Length
                        || not (isHex (name.Substring(digitsAt, PrefixLength)))
                    then
                        None
                    else
                        let prefix = name.Substring(digitsAt, PrefixLength)
                        let rest = name.Substring(after)

                        // An attempt after the first is ".<number>"; what remains is the extension, or nothing.
                        let attempt, extension =
                            if rest.StartsWith('.') then
                                let digits =
                                    rest.Substring(1)
                                    |> Seq.takeWhile Char.IsAsciiDigit
                                    |> Seq.toArray
                                    |> String

                                let remainder = rest.Substring(1 + digits.Length)

                                if digits.Length > 0
                                   && (remainder = "" || remainder.StartsWith('.')) then
                                    Int32.Parse(digits, CultureInfo.InvariantCulture), remainder
                                else
                                    0, rest
                            else
                                0, rest

                        let wellFormed =
                            (rest = "" || rest.StartsWith('.'))
                            && extension.LastIndexOf('.') <= 0

                        if wellFormed then
                            Some { OriginalName = name.Substring(0, index) + extension; OperationIdPrefix = prefix; Attempt = attempt }
                        else
                            None

                match parsed with
                | Some _ -> parsed
                | None -> search (index - 1)

        if name.Length = 0 then None else search (name.Length - 1)

    /// Whether `name` is exactly the conflict-copy name this operation's id gives some original name, by the one shared
    /// rule the server and sync use.
    let conflictCopyNameOf (operationId: Guid) (name: string) =
        tryParseConflictCopyName name
        |> Option.exists (fun parsed ->
            operationId
                .ToString("N")
                .StartsWith(parsed.OperationIdPrefix, StringComparison.Ordinal)
            && conflictName parsed.OriginalName operationId parsed.Attempt = name)

    /// The one operation among these whose id a conflict-copy name carries, or None when no operation or more than one
    /// does.
    let operationOfConflictCopyName (operations: Operation array) (name: string) =
        match operations
              |> Array.filter (fun operation -> conflictCopyNameOf operation.OperationId name)
            with
        | [| operation |] -> Some operation
        | _ -> None

    /// The folder part of a repository-relative path, with its trailing slash, or None for a path with no folder.
    let private folderOf (path: string) =
        let slash = path.LastIndexOf('/')
        if slash <= 0 then None else Some(path.Substring(0, slash + 1))

    /// Where a local save or folder's own entry belongs when its stored receipt is a conflict copy: beside its
    /// SourcePath, under the receipt's conflict-copy name. None when there's no such receipt, or when the receipt puts
    /// the copy under another parent or under a name that doesn't carry this operation's id; those aren't moved.
    let conflictCopyPath (operation: Operation) =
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
                && conflictCopyNameOf operation.OperationId ns.Name
                ->
                folderOf operation.SourcePath
                |> Option.map (fun folder -> folder + ns.Name)
            | _ -> None
        | _ -> None

    /// Whether this operation's move is recorded: its SourcePath is already its conflict-copy path.
    let moveRecorded (operation: Operation) =
        conflictCopyPath operation
        |> Option.exists (pathsEqual operation.SourcePath)

    /// Finds an operation by id among these.
    let private find (operations: Operation array) id =
        operations
        |> Array.tryFind (fun value -> value.OperationId = id)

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

    /// Decides what's left of one operation's move from what's on disk at its two paths (`observe` gives the kind of
    /// entry at a repository-relative path, or None). An entry of the operation's kind at the conflict-copy path means
    /// the move happened; whatever else is at the original path then is a later save, which capture finds there.
    let stepFor (observe: string -> Common.ItemKind option) (operation: Operation) =
        if operation.Terminal
           || operation.Direction <> "local" then
            None
        else
            match conflictCopyPath operation with
            | Some destination when not (pathsEqual destination operation.SourcePath) ->
                match observe destination with
                | Some kind when kind = operation.Kind -> Some(MoveStep.Record(operation, destination))
                // Something else holds the name; apply's own checks stop on it rather than this rule guessing.
                | Some _ -> None
                | None ->
                    match observe operation.SourcePath with
                    | Some kind when kind = operation.Kind -> Some(MoveStep.Move(operation, operation.SourcePath, destination))
                    | _ -> None
            | _ -> None

    /// The first operation in capture order with a move step left, and that step.
    let nextStep (observe: string -> Common.ItemKind option) (operations: Operation array) = operations |> Array.tryPick (stepFor observe)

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
    /// every pending Save chained on it, directly or through another, that was captured at the same path, in capture
    /// order. That's 1 + k rows in one transaction. Error when the operation isn't one whose move is left to record.
    let sourcePathRewrite (operations: Operation array) (moved: Operation) =
        match find operations moved.OperationId, conflictCopyPath moved with
        | None, _ -> Error "The operation isn't among the stored operations."
        | Some current, _ when current <> moved -> Error "The operation changed after it was read."
        | _ when moved.Terminal -> Error "A terminal operation's move isn't recorded."
        | _, None -> Error "The operation has no conflict-copy receipt beside its SourcePath."
        | _, Some destination when pathsEqual destination moved.SourcePath -> Error "The move is already recorded."
        | _, Some destination ->
            let original = moved.SourcePath

            let rec chainedOn (operation: Operation) =
                operation.PredecessorId
                |> Option.exists (fun id ->
                    id = moved.OperationId
                    || (find operations id |> Option.exists chainedOn))

            let chained =
                operations
                |> Array.filter (fun operation ->
                    operation.Direction = "local"
                    && not operation.Terminal
                    && operation.OperationId <> moved.OperationId
                    && pathsEqual operation.SourcePath original
                    && chainedOn operation)

            Array.append [| moved |] chained
            |> Array.map (fun operation -> operation, withSourcePath destination operation)
            |> Ok
