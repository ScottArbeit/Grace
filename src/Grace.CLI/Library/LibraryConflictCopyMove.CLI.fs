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
