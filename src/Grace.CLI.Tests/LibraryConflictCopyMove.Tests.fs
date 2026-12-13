namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.LibraryConflictCopyMove
open Grace.CLI.LibraryOperation
open Grace.Shared.Utilities
open Grace.Shared.Validation.Library
open Grace.Types.Library
open NUnit.Framework
open System
open System.IO

/// #1148, move first: the pure decisions sync will take when the server keeps this copy's own save or folder as a
/// conflict copy, checked against the witness's scenarios (witness-1148-20261207): S1 file first, S2 folder first, S3
/// files saved inside meanwhile, S4 a folder replaces an edited file. A small in-memory disk stands in for the Library
/// folder, and a crash can stop the steps before any durable effect; the restart then runs from what was durable.
module LibraryConflictCopyMoveTests =

    let private fileKind = Grace.Types.Common.ItemKind.File
    let private folderKind = Grace.Types.Common.ItemKind.Directory

    let private root = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }

    let private bytesOf (text: string) = Text.Encoding.UTF8.GetBytes text

    /// A saved object reference for these bytes, without writing anything.
    let private savedObject text =
        let content = LibraryFilesystem.content (bytesOf text)
        { ObjectPath = $"fixture-{text}"; Content = { Size = content.Size; Sha256Hash = content.Sha256Hash; Blake3Hash = content.Blake3Hash } }

    let private contentVersion text : LibraryContentVersionDto =
        let content = LibraryFilesystem.content (bytesOf text)

        {
            ContentVersionId = Guid.NewGuid()
            Blake3Hash = content.Blake3Hash
            Sha256Hash = content.Sha256Hash
            Size = content.Size
            CreatedAt = getCurrentInstant ()
        }

    /// A live Library item directly under the root.
    let private item kind name (content: string option) =
        {
            ItemId = Guid.NewGuid()
            ItemKind = kind
            LastChangeCursor = "cursor-1"
            Namespace = Some { Parent = root; Name = name; NamespaceVersion = Guid.NewGuid() }
            Content = content |> Option.map contentVersion
            ContentRevision = content |> Option.map (fun _ -> "cursor-1")
            Tombstone = None
        }

    /// The item renamed, as the server names a conflict copy.
    let private named name (value: LibraryItemDto) = { value with Namespace = Some { Parent = root; Name = name; NamespaceVersion = Guid.NewGuid() } }

    /// An accepted change for this operation; a conflict copy names the item that held the name.
    let private change operationId changeKind (value: LibraryItemDto) (conflictWith: Guid option) =
        {
            OperationId = operationId
            ChangeKind = changeKind
            AcceptedAt = getCurrentInstant ()
            AcceptedBy = "copy-b"
            LibraryCatalogVersion = Guid.NewGuid()
            Item = value
            Conflict =
                conflictWith
                |> Option.map (fun id -> { OriginalItemId = id; BaseContentVersionId = None; BaseContentRevision = None })
        }

    let private accepted (value: LibraryChangeDto) = { RequestHash = "hash"; Change = value }

    let private placement name = { Parent = root; Name = name }

    /// Resolves the Library root, as sync resolves parents through materialized items; these fixtures have no folders.
    let private rootPath (parent: LibraryParentDto) =
        match parent.Kind, parent.LibraryPath with
        | "root", Some path -> Some path
        | _ -> None

    /// A local folder create whose stored receipt is a conflict copy of the item that took its name.
    let private folderCreate name (holder: LibraryItemDto) ticks =
        let operationId = Guid.NewGuid()
        let copy = item ItemKind.Directory (conflictName "Library" name operationId 0) None

        {
            OperationId = operationId
            CreatedAtTicks = ticks
            Work =
                OperationWork.DirectoryCreate(
                    { SourcePath = $"Library/{name}"; Placement = placement name },
                    DirectoryProgress.Accepted(
                        "frozen request",
                        accepted (change operationId ChangeKind.CreateDirectory copy (Some holder.ItemId)),
                        ApplicationProgress.AwaitingPreparation
                    )
                )
        }

    /// A local save with this base, still only captured.
    let private captured path bytes sourceBase ticks =
        {
            OperationId = Guid.NewGuid()
            CreatedAtTicks = ticks
            Work = OperationWork.SavedFile({ SourcePath = path; Object = savedObject bytes; Base = sourceBase }, SavedFileProgress.Captured)
        }

    /// The pending incoming change that brings `value` to its name, as apply stores it before any conflict-copy move:
    /// the durable proof a move needs that the other kind arrives there (provenOppositeKind).
    let private arriving (value: LibraryItemDto) ticks =
        let path = $"Library/{value.Namespace.Value.Name}"

        {
            OperationId = Guid.NewGuid()
            CreatedAtTicks = ticks
            Work =
                OperationWork.Incoming(
                    change
                        (Guid.NewGuid())
                        (if value.ItemKind = ItemKind.Directory then
                             ChangeKind.CreateDirectory
                         else
                             ChangeKind.CreateFile)
                        value
                        None,
                    path,
                    None,
                    ApplicationProgress.AwaitingPreparation
                )
        }

    /// Gives a captured save its stored receipt: the server's accepted change of `value`.
    let private withReceipt changeKind (value: LibraryItemDto) (conflictWith: Guid option) (operation: Operation) =
        match operation.Work with
        | OperationWork.SavedFile (intent, _) ->
            { operation with
                Work =
                    OperationWork.SavedFile(
                        intent,
                        SavedFileProgress.Accepted(
                            "frozen request",
                            accepted (change operation.OperationId changeKind value conflictWith),
                            ApplicationProgress.AwaitingPreparation
                        )
                    )
            }
        | _ -> invalidOp "Expected a saved file."

    /// Finishes application of an operation, as completion does after its own change applies.
    let private applied (operation: Operation) =
        let checkpoint =
            {
                ExpectedCursor = "cursor-3"
                ExpectedAncestry = [||]
                ExpectedTarget = TargetObservation.Absent
                SourcePath = operation.SourcePath
                TargetPath = operation.SourcePath
                Echo = EchoState.Clear
            }

        operation
        |> LibraryOperation.prepare checkpoint
        |> LibraryOperation.complete

    /// Conflict-copy names read back into the name they came from and the operation id prefix they carry, by the shared
    /// rule's own output. Names that aren't conflict copies have no reading.
    [<Test>]
    let ``a conflict-copy name reads back into its original name and operation`` () =
        let operationId = Guid.Parse "1a2b3c4d-5e6f-4a1b-8c2d-3e4f5a6b7c8d"

        for original, attempt in
            [
                "Photos", 0
                "notes.txt", 0
                "notes.txt", 2
                "a.tar.gz", 0
                "report.7z", 1
            ] do
            let name = conflictName "Library" original operationId attempt

            Assert.That(conflictCopyNameReadings name, Does.Contain { OriginalName = original; OperationIdPrefix = "1a2b3c4d5"; Attempt = attempt }, name)

            Assert.That(conflictCopyNameOf "Library" operationId name, Is.True, name)

        Assert.Multiple(
            Action (fun () ->
                for name in
                    [
                        "Photos"
                        "notes.txt"
                        "x.conflict-12345678.txt"
                        "x.conflict-XYZXYZXYZ"
                        "x.conflict-1a2b3c4d5txt"
                        ""
                    ] do
                    Assert.That(conflictCopyNameReadings name, Is.Empty, name)

                Assert.That(
                    conflictCopyNameOf "Library" (Guid.NewGuid()) (conflictName "Library" "notes.txt" operationId 0),
                    Is.False,
                    "Another operation's name."
                ))
        )

    /// Every name the server's rule makes reads back to its operation, including names whose extension is all digits
    /// (bundle.001 isn't attempt 1 of "bundle"), a dotfile, an extension past Int32, and later attempts. The stored
    /// receipt's exact name is the destination.
    [<Test>]
    let ``every server-made conflict-copy name names its operation``
        ([<Values(".config", "bundle.001", "ledger.2026.123", "ledger.2147483648", "notes.txt", "Photos")>] original: string)
        ([<Values(0, 1)>] attempt: int)
        =
        let create = captured $"Library/{original}" "b0" (SavedBase.NewFile(placement original)) 1L
        let copy = conflictName "Library" original create.OperationId attempt

        let received =
            create
            |> withReceipt ChangeKind.CreateFile (item ItemKind.File copy (Some "b0")) (Some(Guid.NewGuid()))

        Assert.That(conflictCopyNameOf "Library" create.OperationId copy, Is.True, copy)

        Assert.That(
            operationOfConflictCopyName "Library" [| create |] copy
            |> Option.map (fun value -> value.OperationId),
            Is.EqualTo(Some create.OperationId),
            copy
        )

        Assert.That(conflictCopyPath rootPath received, Is.EqualTo(Some $"Library/{copy}"), copy)

    /// Review P3 (round 3): a legal name whose extension leaves no room beside the suffix, such as "x." and 240 more
    /// bytes, gets the whole-name form, cut to fit, sometimes short of the budget when the next rune doesn't fit. The
    /// name alone still names its operation.
    [<Test>]
    let ``a conflict-copy name cut to fit still names its operation`` ([<Values("a", "é", "😀")>] rune: string) ([<Values(0, 1)>] attempt: int) =
        let original =
            "x."
            + String.replicate (240 / Text.Encoding.UTF8.GetByteCount rune) rune

        let create = captured $"Library/{original}" "b0" (SavedBase.NewFile(placement original)) 1L
        let copy = conflictName "Library" original create.OperationId attempt

        Assert.That(copy.StartsWith("x." + rune, StringComparison.Ordinal), Is.True, "The whole-name form, cut to fit.")
        Assert.That(copy.Length, Is.LessThan(original.Length + 19), "Cut to fit.")
        Assert.That(conflictCopyNameOf "Library" create.OperationId copy, Is.True)

        Assert.That(
            operationOfConflictCopyName "Library" [| create |] copy
            |> Option.map (fun value -> value.OperationId),
            Is.EqualTo(Some create.OperationId)
        )

    /// Review P3 (round 4): a name no legal original can produce isn't a conflict copy of the operation, though it carries
    /// its suffix. Forty x's, a dot and 195 b's would keep their extension and lose the stem, not be cut whole; "CON" can't
    /// be a Library name at all.
    [<Test>]
    let ``a name no legal original produces doesn't name its operation`` () =
        let create = captured "Library/Photos" "b0" (SavedBase.NewFile(placement "Photos")) 1L

        let suffix =
            ".conflict-"
            + create.OperationId.ToString("N").Substring(0, 9)

        let neverMade = String('x', 40) + "." + String('b', 195) + suffix

        Assert.Multiple(
            Action (fun () ->
                Assert.That(Text.Encoding.UTF8.GetByteCount neverMade, Is.EqualTo 255)
                Assert.That(conflictCopyNameOf "Library" create.OperationId neverMade, Is.False, "No legal original is cut to that.")
                Assert.That(conflictCopyNameOf "Library" create.OperationId ("CON" + suffix), Is.False, "CON isn't a legal original.")
                Assert.That(operationOfConflictCopyName "Library" [| create |] neverMade, Is.EqualTo None))
        )

    /// Review P3 (round 5): Windows allows a filename with an unpaired UTF-16 surrogate, which normalization can't read.
    /// No Library item can have such a name, so a conflict-copy name made from one names no operation, and looking it up
    /// doesn't throw. The rule keeps the extension as it is, so the surrogate, high or low, stays in the copy's name.
    [<Test>]
    let ``a name with an unpaired surrogate doesn't name its operation`` ([<Values(0xD800, 0xDC00)>] surrogate: int) =
        let original = $"notes.{string (char surrogate)}txt"
        let create = captured "Library/notes.txt" "b0" (SavedBase.NewFile(placement "notes.txt")) 1L
        let copy = conflictName "Library" original create.OperationId 0

        Assert.Multiple(
            Action (fun () ->
                Assert.That(carriesOperationId create.OperationId copy, Is.True)
                Assert.That(conflictCopyNameOf "Library" create.OperationId copy, Is.False)
                Assert.That(operationOfConflictCopyName "Library" [| create |] copy, Is.EqualTo None))
        )

    /// Review P3 (round 4): an original whose kept extension would leave only a device name of its stem gets the whole-name
    /// form, cut to fit, and the name alone still names its operation.
    [<Test>]
    let ``a cut conflict-copy name made instead of a device name still names its operation`` () =
        let original = "Console." + String('a', 232)
        let create = captured $"Library/{original}" "b0" (SavedBase.NewFile(placement original)) 1L
        let copy = conflictName "Library" original create.OperationId 0

        Assert.That(copy.StartsWith("Console.aaa", StringComparison.Ordinal), Is.True, "The whole-name form, cut to fit.")
        Assert.That(conflictCopyNameOf "Library" create.OperationId copy, Is.True)

    /// Every name the shared rule makes from a legal original names its operation: a fixed-seed sweep of long legal
    /// names. A short head (sometimes the start of a device name) and, often, a dot, then a long body of runes of every
    /// UTF-8 length, so extensions are often too long to keep and stems are cut on and off rune boundaries.
    [<Test>]
    let ``every conflict-copy name made from a legal original names its operation`` ([<Values(0, 4)>] deepFolders: int) =
        // Deep folders leave the path limit (#1126) less room than the segment limit, so it cuts most names.
        let parentPath = String.Join("/", Array.append [| "Library" |] (Array.init deepFolders (fun index -> String(char (int 'p' + index), 200))))

        let random = Random(1148)

        let heads =
            [|
                "a"
                "."
                "Con"
                "sole"
                "LPT1"
                "é"
                "x"
            |]

        let body = [| "a"; "b"; "é"; "€"; "😀" |]
        let operationId = Guid.NewGuid()
        let mutable checkedNames = 0
        let mutable cutNames = 0

        for _ in 1..3000 do
            let builder = Text.StringBuilder()

            for _ in 1 .. random.Next(1, 5) do
                builder.Append(heads[random.Next(heads.Length)])
                |> ignore

            if random.Next(3) > 0 then builder.Append('.') |> ignore

            let budget = random.Next(200, 256)

            while Text.Encoding.UTF8.GetByteCount(builder.ToString()) < budget do
                builder.Append(body[random.Next(body.Length)])
                |> ignore

            let mutable original = builder.ToString()

            while Text.Encoding.UTF8.GetByteCount original > MaximumSegmentBytes do
                original <-
                    original.Substring(
                        0,
                        original.Length
                        - (if Char.IsLowSurrogate(original[original.Length - 1]) then 2 else 1)
                    )

            if normalizeName original = Ok original then
                for attempt in [ 0; 1; 12 ] do
                    let copy = conflictName parentPath original operationId attempt
                    checkedNames <- checkedNames + 1

                    if not (copy.Contains(Path.GetFileNameWithoutExtension original, StringComparison.Ordinal)) then
                        cutNames <- cutNames + 1

                    Assert.That(conflictCopyNameOf parentPath operationId copy, Is.True, $"{original} ({attempt})")

        Assert.That(checkedNames, Is.GreaterThan 3000)
        Assert.That(cutNames, Is.GreaterThan 1000, "Most names are cut.")

    /// The name finds its operation among this copy's operations, and only when exactly one carries it.
    [<Test>]
    let ``a conflict-copy name finds the one operation whose id it carries`` () =
        let create = captured "Library/Photos" "b0" (SavedBase.NewFile(placement "Photos")) 1L
        let other = captured "Library/Other" "o" (SavedBase.NewFile(placement "Other")) 2L
        let name = conflictName "Library" "Photos" create.OperationId 0

        Assert.That(
            operationOfConflictCopyName "Library" [| other; create |] name
            |> Option.map (fun value -> value.OperationId),
            Is.EqualTo(Some create.OperationId)
        )

        Assert.That(operationOfConflictCopyName "Library" [| other |] name, Is.EqualTo None)

    /// What's on the in-memory disk: each repository-relative path's kind and, for a file, its bytes.
    type private Disk = Map<string, Grace.Types.Common.ItemKind * string>

    let private observe (disk: Disk) path = disk |> Map.tryFind path |> Option.map fst

    let private under (top: string) (path: string) = path = top || path.StartsWith(top + "/")

    /// Moves an entry and everything inside it, as a rename does.
    let private moveTree (source: string) (destination: string) (disk: Disk) : Disk =
        disk
        |> Map.toList
        |> List.map (fun (path, entry) -> (if under source path then destination + path.Substring(source.Length) else path), entry)
        |> Map.ofList

    /// Writes a move record the way the LibraryLocalState writer will: every row as read is still current, and only
    /// SourcePath changes, all together.
    let private record (operations: Operation array) (rows: (Operation * Operation) array) =
        rows
        |> Array.fold
            (fun (current: Operation array) (expected, updated) ->
                Assert.That(onlySourcePathChanged expected updated, Is.True, "A move record changes only SourcePath.")

                let index =
                    current
                    |> Array.findIndex (fun value -> value.OperationId = expected.OperationId)

                Assert.That(current[index], Is.EqualTo expected, "A move record rewrites only rows still as read.")
                current |> Array.updateAt index updated)
            operations

    /// The durable effects one pass made, in order.
    type private Effect =
        | Moved of string * string
        | Recorded of Guid * int

    /// Takes the move steps until none is left, as sync will at run start and in apply: the move, then its record. With
    /// `crashBefore = Some n`, the pass stops just before its nth durable effect (from 0), keeping what came before.
    let private finishMovesUnder parentPath (crashBefore: int option) ((disk: Disk), (operations: Operation array)) =
        let mutable disk = disk
        let mutable operations = operations
        let effects = ResizeArray<Effect>()
        let mutable crashed = false
        let mutable guard = 0

        let durable effect =
            if crashBefore = Some effects.Count then
                crashed <- true
                false
            else
                effects.Add effect
                true

        // Every step comes from the pure planner, from the disk and operations as they are after the last step.
        let plan () =
            let probed =
                conflictCopyProbes parentPath operations
                |> List.map (fun path -> path, observe disk path)
                |> Map.ofList

            planConflictCopyStep parentPath operations probed

        let mutable step = plan ()

        let finished () =
            match step with
            | ConflictCopyStep.Done -> true
            | _ -> false

        while not crashed && not (finished ()) do
            guard <- guard + 1
            Assert.That(guard, Is.LessThan 10, "The move steps finish.")

            match step with
            | ConflictCopyStep.Move (_, source, destination) ->
                Assert.That(observe disk destination, Is.EqualTo None, "A move never goes over an entry.")

                if durable (Moved(source, destination)) then
                    disk <- moveTree source destination disk
            | ConflictCopyStep.Record (operation, rows) ->
                if durable (Recorded(operation.OperationId, rows.Length)) then
                    operations <- record operations rows
            | ConflictCopyStep.Done -> ()

            if not crashed then step <- plan ()

        (disk, operations), List.ofSeq effects

    let private finishMoves crashBefore start = finishMovesUnder rootPath crashBefore start

    /// One witness scenario as copy B holds it after recording its conflict-copy receipt, before its move: B's disk,
    /// its operations, the clashing path and the conflict-copy path, and the operations a move record rewrites.
    type private Scenario = { Disk: Disk; Operations: Operation array; Original: string; ConflictCopy: string; Chain: Guid list }

    /// S1, file first: A's file Photos is accepted first; B's folder Photos, holding a.txt, comes back as a conflict copy.
    /// S3 adds b.txt, saved inside B's folder after its create was accepted.
    let private fileFirst withSaveInside =
        let photos = item ItemKind.File "Photos" (Some "A")
        let create = folderCreate "Photos" photos 1L
        let copy = conflictName "Library" "Photos" create.OperationId 0

        let disk =
            [
                "Library/Photos", (folderKind, "")
                "Library/Photos/a.txt", (fileKind, "a")
                if withSaveInside then "Library/Photos/b.txt", (fileKind, "b")
            ]
            |> Map.ofList

        {
            Disk = disk
            Operations = [| create; arriving photos 9L |]
            Original = "Library/Photos"
            ConflictCopy = $"Library/{copy}"
            Chain = [ create.OperationId ]
        }

    /// S2, folder first: A's folder Photos is accepted first; B's file Photos comes back as a conflict copy, and B saved it
    /// again before that create applied, so a second save chains on the create.
    let private folderFirst () =
        let photos = item ItemKind.Directory "Photos" None
        let create = captured "Library/Photos" "b0" (SavedBase.NewFile(placement "Photos")) 1L
        let copy = conflictName "Library" "Photos" create.OperationId 0

        let create =
            create
            |> withReceipt ChangeKind.CreateFile (item ItemKind.File copy (Some "b0")) (Some photos.ItemId)

        let again = captured "Library/Photos" "b1" (SavedBase.PendingCreate(create.OperationId, placement "Photos")) 2L

        {
            Disk = Map.ofList [ "Library/Photos", (fileKind, "b1") ]
            Operations = [| create; again; arriving photos 9L |]
            Original = "Library/Photos"
            ConflictCopy = $"Library/{copy}"
            Chain =
                [
                    create.OperationId
                    again.OperationId
                ]
        }

    /// S4, a folder replaces an edited file: A deletes notes.txt and creates the folder notes.txt while B edits the file
    /// twice. Main's server brings B's first edit back as the deleted item itself at the conflict-copy name (#1143);
    /// the second edit chains on it.
    let private folderReplacesEdited () =
        let notes = item ItemKind.File "notes.txt" (Some "n0")
        let folder = item ItemKind.Directory "notes.txt" None
        let edit = captured "Library/notes.txt" "e1" (SavedBase.MaterializedItem notes) 1L
        let copy = conflictName "Library" "notes.txt" edit.OperationId 0

        let restored = { (named copy notes) with Content = Some(contentVersion "e1"); ContentRevision = Some "cursor-4" }

        let edit =
            edit
            |> withReceipt ChangeKind.UpdateContent restored (Some folder.ItemId)

        let again = captured "Library/notes.txt" "e2" (SavedBase.PendingSave(edit.OperationId, notes)) 2L

        {
            Disk = Map.ofList [ "Library/notes.txt", (fileKind, "e2") ]
            Operations = [| edit; again; arriving folder 9L |]
            Original = "Library/notes.txt"
            ConflictCopy = $"Library/{copy}"
            Chain = [ edit.OperationId; again.OperationId ]
        }

    let private scenario name =
        match name with
        | "S1" -> fileFirst false
        | "S2" -> folderFirst ()
        | "S3" -> fileFirst true
        | "S4" -> folderReplacesEdited ()
        | _ -> invalidOp name

    /// Every entry at or under one path, re-rooted at another, so a moved tree can be compared with the original.
    let private treeAt (top: string) (disk: Disk) =
        disk
        |> Map.toList
        |> List.filter (fun (path, _) -> under top path)
        |> List.map (fun (path, entry) -> path.Substring(top.Length), entry)

    /// The ending every crash point must reach: the original entry, with everything in it and its newest bytes, sits at
    /// the conflict-copy name; nothing is at the original name; the moved operation and its chain all have the
    /// conflict-copy path as SourcePath; and no step is left, so the next capture can't see the move half done.
    let private assertMovedEnding (start: Scenario) ((disk: Disk), (operations: Operation array)) =
        Assert.Multiple(
            Action (fun () ->
                Assert.That(
                    treeAt start.ConflictCopy disk,
                    Is.EqualTo(treeAt start.Original start.Disk),
                    "The entry and its bytes are at the conflict-copy name."
                )

                Assert.That(treeAt start.Original disk, Is.Empty, "Nothing is left at the original name.")

                for operation in operations do
                    let expected =
                        if start.Chain |> List.contains operation.OperationId then
                            start.ConflictCopy
                        else
                            operation.SourcePath

                    Assert.That(operation.SourcePath, Is.EqualTo expected, $"SourcePath of {operation.OperationId}.")

                Assert.That(nextStep rootPath (observe disk) operations, Is.EqualTo None, "No move step is left."))
        )

    /// The move points the witness crashes at: before the move, between the move and its record, and after both. The
    /// restart takes what's left, and every crash point ends exactly where an uninterrupted pass does.
    [<Test>]
    let ``a move interrupted at any point ends the same after the next run start``
        ([<Values("S1", "S2", "S3", "S4")>] name: string)
        ([<Values(-1, 0, 1, 2)>] crashBefore: int)
        =
        let start = scenario name
        let uninterrupted, effects = finishMoves None (start.Disk, start.Operations)

        Assert.That(
            effects,
            Is.EqualTo [ Moved(start.Original, start.ConflictCopy)
                         Recorded(start.Chain.Head, start.Chain.Length) ],
            "One move and one record of 1 + k rows."
        )

        assertMovedEnding start uninterrupted

        let crashed, before = finishMoves (if crashBefore < 0 then None else Some crashBefore) (start.Disk, start.Operations)
        let restarted, after = finishMoves None crashed

        assertMovedEnding start restarted
        Assert.That(fst restarted, Is.EqualTo(fst uninterrupted))
        Assert.That(snd restarted = snd uninterrupted, Is.True, "The same rows.")
        Assert.That(before @ after, Is.EqualTo effects, "Each durable effect happens once across the crash.")

    /// Only a stored, pending, live item of the other kind arriving at the exact original path proves a move. Without it
    /// (the same kind arriving, a delete alone, a change already applied, the other kind arriving elsewhere, or nothing)
    /// a conflict-copy receipt leaves the entry and every SourcePath where main leaves them.
    [<Test>]
    let ``a conflict copy moves only for the other kind arriving at its name``
        ([<Values("S1", "S2", "S3", "S4")>] name: string)
        ([<Values("same kind", "delete", "applied", "elsewhere", "none")>] proof: string)
        =
        let start = scenario name

        let local =
            start.Operations
            |> Array.filter (fun operation -> operation.Direction = "local")

        let incoming =
            start.Operations
            |> Array.find (fun operation -> operation.Direction = "remote")

        let value =
            match incoming.Work with
            | OperationWork.Incoming (change, _, _, _) -> change.Item
            | other -> invalidOp $"{other}"

        let replaced =
            match proof with
            | "same kind" ->
                [|
                    arriving
                        { value with
                            ItemKind =
                                if value.ItemKind = ItemKind.Directory then
                                    ItemKind.File
                                else
                                    ItemKind.Directory
                        }
                        9L
                |]
            | "delete" ->
                [|
                    arriving
                        { value with
                            Tombstone =
                                Some
                                    {
                                        DeletedAt = getCurrentInstant ()
                                        DeletedBy = "another copy"
                                        DeleteCursor = "cursor-9"
                                        LastNamespace = value.Namespace.Value
                                        LastContentVersionId = None
                                    }
                        }
                        9L
                |]
            | "applied" -> [| applied incoming |]
            | "elsewhere" -> [| arriving (named "Other" value) 9L |]
            | _ -> [||]

        let operations = Array.append local replaced
        let finished, effects = finishMoves None (start.Disk, operations)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(effects, Is.Empty, "Nothing moved or recorded.")
                Assert.That(fst finished, Is.EqualTo start.Disk, "The entry stays at its name.")
                Assert.That(snd finished = operations, Is.True, "Every SourcePath is unchanged.")
                Assert.That(nextStep rootPath (observe start.Disk) operations, Is.EqualTo None)

                Assert.That(
                    local
                    |> Array.exists (provenOppositeKind rootPath operations),
                    Is.False,
                    "No move is proven."
                ))
        )

    /// A crash between the move and its record: the next run start records the move from the stored receipt and doesn't
    /// move anything again.
    [<Test>]
    let ``the next run start records a move an earlier run made and didn't record`` ([<Values("S1", "S2", "S3", "S4")>] name: string) =
        let start = scenario name
        let crashed, _ = finishMoves (Some 1) (start.Disk, start.Operations)

        match nextStep rootPath (observe (fst crashed)) (snd crashed) with
        | Some (MoveStep.Record (operation, destination)) ->
            Assert.That(operation.OperationId, Is.EqualTo start.Chain.Head)
            Assert.That(destination, Is.EqualTo start.ConflictCopy)
        | other -> Assert.Fail $"Expected the move to be recorded, got {other}."

    /// A save at the original name after the move and before its record is a new file there. The restart records the
    /// move, leaves that file for capture, and never moves it onto the conflict copy.
    [<Test>]
    let ``a save at the original name before the record stays there for capture`` ([<Values("S2", "S4")>] name: string) =
        let start = scenario name
        let (disk, operations), _ = finishMoves (Some 1) (start.Disk, start.Operations)

        let disk =
            disk
            |> Map.add start.Original (fileKind, "saved after the move")

        let (disk, operations), effects = finishMoves None (disk, operations)

        Assert.That(effects, Is.EqualTo [ Recorded(start.Chain.Head, start.Chain.Length) ])
        Assert.That(disk[start.Original], Is.EqualTo((fileKind, "saved after the move")))
        Assert.That(disk[start.ConflictCopy], Is.EqualTo(start.Disk[start.Original]))
        Assert.That(nextStep rootPath (observe disk) operations, Is.EqualTo None)

    /// A save before the move changes the bytes the move carries: the newest bytes end up at the conflict-copy name.
    [<Test>]
    let ``the move carries the newest local bytes`` () =
        let start = scenario "S2"

        let disk =
            start.Disk
            |> Map.add start.Original (fileKind, "b2")

        let (disk, _), _ = finishMoves None (disk, start.Operations)

        Assert.That(disk[start.ConflictCopy], Is.EqualTo((fileKind, "b2")))

    /// Only an operation whose stored receipt is a conflict copy moves: not before the receipt is recorded (a crash
    /// between the server's commit and the receipt; the resubmit brings the same receipt back), not after its own change
    /// applied, and not when the receipt kept it at its own name.
    [<Test>]
    let ``only a pending operation with a conflict-copy receipt moves`` () =
        let disk = Map.ofList [ "Library/Photos", (fileKind, "b0") ]
        let unsent = captured "Library/Photos" "b0" (SavedBase.NewFile(placement "Photos")) 1L
        let start = folderFirst ()

        let plain =
            unsent
            |> withReceipt ChangeKind.CreateFile (item ItemKind.File "Photos" (Some "b0")) None

        Assert.Multiple(
            Action (fun () ->
                Assert.That(nextStep rootPath (observe disk) [| unsent |], Is.EqualTo None, "No receipt yet.")
                Assert.That(nextStep rootPath (observe disk) [| plain |], Is.EqualTo None, "Accepted at its own name.")

                Assert.That(
                    nextStep
                        rootPath
                        (observe start.Disk)
                        (start.Operations
                         |> Array.map (fun operation ->
                             if operation.OperationId = start.Chain.Head then
                                 applied operation
                             else
                                 operation)),
                    Is.EqualTo None,
                    "Terminal."
                )

                Assert.That(conflictCopyPath rootPath plain, Is.EqualTo None))
        )

    /// The rule leaves what it can't decide alone: nothing to move when the entry is gone or is the other kind, and no
    /// move into a name that something else already holds, which apply's own checks then stop on.
    [<Test>]
    let ``nothing moves onto another entry or from a missing one`` () =
        let start = folderFirst ()
        let create = start.Operations[0]

        Assert.Multiple(
            Action (fun () ->
                Assert.That(nextStep rootPath (observe Map.empty) start.Operations, Is.EqualTo None, "The entry is gone.")

                Assert.That(
                    nextStep rootPath (observe (Map.ofList [ start.Original, (folderKind, "") ])) start.Operations,
                    Is.EqualTo None,
                    "The other kind sits at the original name."
                )

                Assert.That(
                    nextStep
                        rootPath
                        (observe (
                            start.Disk
                            |> Map.add start.ConflictCopy (folderKind, "")
                        ))
                        start.Operations,
                    Is.EqualTo None,
                    "A folder holds the conflict-copy name of a file."
                )

                Assert.That(
                    stepFor
                        rootPath
                        (observe (
                            start.Disk
                            |> Map.add start.ConflictCopy (fileKind, "b0")
                        ))
                        create,
                    Is.EqualTo(Some(MoveStep.Record(create, start.ConflictCopy))),
                    "A file at the conflict-copy name of a pending file is the moved one."
                ))
        )

    /// The receipt decides the destination only when it names a sibling that carries this operation's id: a conflict copy
    /// under another parent, or under a name made for another operation, isn't moved into.
    [<Test>]
    let ``a conflict copy elsewhere or under another operation's name isn't moved into`` () =
        let photos = item ItemKind.Directory "Photos" None
        let create = captured "Library/Photos" "b0" (SavedBase.NewFile(placement "Photos")) 1L
        let folder = { Kind = "item"; LibraryPath = None; ItemId = Some photos.ItemId }

        let elsewhere =
            { (item ItemKind.File (conflictName "Library" "Photos" create.OperationId 0) (Some "b0")) with
                Namespace = Some { Parent = folder; Name = conflictName "Library" "Photos" create.OperationId 0; NamespaceVersion = Guid.NewGuid() }
            }

        let otherName = item ItemKind.File (conflictName "Library" "Photos" (Guid.NewGuid()) 0) (Some "b0")
        let mineName = conflictName "Library" "Photos" create.OperationId 0
        let mine = item ItemKind.File mineName (Some "b0")

        let receipt value =
            create
            |> withReceipt ChangeKind.CreateFile value (Some photos.ItemId)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(conflictCopyPath rootPath (receipt elsewhere), Is.EqualTo None)
                Assert.That(conflictCopyPath rootPath (receipt otherName), Is.EqualTo None)
                Assert.That(conflictCopyPath rootPath (receipt mine), Is.EqualTo(Some $"Library/{mineName}")))
        )

    /// The receipt names the parent folder by item, and the copy goes beside the entry in the folder that item is in
    /// on this copy now. The entry was captured there, so after the folder is renamed, or brought back under another
    /// name with its id kept, the entry is found under its own name in the folder's new path and moves beside itself
    /// there. A folder this copy can't resolve sends the move nowhere.
    [<Test>]
    let ``the copy goes beside the entry in the folder its parent is in now`` () =
        let albums = item ItemKind.Directory "Albums" None
        let inAlbums = { Kind = "item"; LibraryPath = None; ItemId = Some albums.ItemId }
        let create = captured "Library/Albums/Photos" "b0" (SavedBase.NewFile { Parent = inAlbums; Name = "Photos" }) 1L
        let copy = conflictName "Library" "Photos" create.OperationId 0

        let copyItem = { (item ItemKind.File copy (Some "b0")) with Namespace = Some { Parent = inAlbums; Name = copy; NamespaceVersion = Guid.NewGuid() } }

        let received =
            create
            |> withReceipt ChangeKind.CreateFile copyItem (Some(Guid.NewGuid()))

        let albumsAt (path: string option) (parent: LibraryParentDto) = if parent.ItemId = Some albums.ItemId then path else rootPath parent

        // A's folder Photos, arriving in Albums: what proves B's file is in the way of the other kind.
        let arrives =
            arriving
                { item ItemKind.Directory "Photos" None with Namespace = Some { Parent = inAlbums; Name = "Photos"; NamespaceVersion = Guid.NewGuid() } }
                9L

        let disk folder =
            Map.ofList [ folder, (folderKind, "")
                         $"{folder}/Photos", (fileKind, "b0") ]

        Assert.Multiple(
            Action (fun () ->
                Assert.That(
                    conflictCopyPlacement (albumsAt (Some "Library/Albums")) received,
                    Is.EqualTo(Some("Library/Albums/Photos", $"Library/Albums/{copy}"))
                )

                Assert.That(
                    conflictCopyPlacement (albumsAt (Some "Library/Albums.conflict-0123456789")) received,
                    Is.EqualTo(Some("Library/Albums.conflict-0123456789/Photos", $"Library/Albums.conflict-0123456789/{copy}")),
                    "Brought back under another name."
                )

                Assert.That(conflictCopyPlacement (albumsAt None) received, Is.EqualTo None, "Not resolvable here.")

                Assert.That(
                    nextStep (albumsAt (Some "Library/Renamed")) (observe (disk "Library/Renamed")) [| received; arrives |],
                    Is.EqualTo(Some(MoveStep.Move(received, "Library/Renamed/Photos", $"Library/Renamed/{copy}"))),
                    "Renamed."
                )

                Assert.That(
                    nextStep (albumsAt (Some "Library/Renamed")) (observe (disk "Library/Albums")) [| received; arrives |],
                    Is.EqualTo None,
                    "Nothing of its kind where the folder is now."
                )

                Assert.That(
                    nextStep (albumsAt (Some "Library/Albums")) (observe (disk "Library/Albums")) [| received; arrives |],
                    Is.EqualTo(Some(MoveStep.Move(received, "Library/Albums/Photos", $"Library/Albums/{copy}")))
                ))
        )

    /// Section C (b): B creates Drafts/notes.txt and saves it again; A renames Drafts to Final. The rename applies on B
    /// before B's create comes back as a conflict copy, so the entry is at Final/notes.txt while both of B's operations
    /// say Drafts. The move settles the rename: the entry moves beside itself in Final, and the record rewrites both
    /// operations there. Interrupted after the rename and before the record, the next pass records it, with the same end.
    [<Test>]
    let ``a move owed after its folder was renamed finishes in the folder's new path`` () =
        let drafts = item ItemKind.Directory "Drafts" None
        let inDrafts = { Kind = "item"; LibraryPath = None; ItemId = Some drafts.ItemId }
        let create = captured "Library/Drafts/notes.txt" "b0" (SavedBase.NewFile { Parent = inDrafts; Name = "notes.txt" }) 1L
        let copy = conflictName "Library" "notes.txt" create.OperationId 0

        let copyItem = { (item ItemKind.File copy (Some "b0")) with Namespace = Some { Parent = inDrafts; Name = copy; NamespaceVersion = Guid.NewGuid() } }

        let create =
            create
            |> withReceipt ChangeKind.CreateFile copyItem (Some(Guid.NewGuid()))

        let again = captured "Library/Drafts/notes.txt" "b1" (SavedBase.PendingCreate(create.OperationId, { Parent = inDrafts; Name = "notes.txt" })) 2L

        // A's folder notes.txt, arriving in Drafts: what proves B's file is in the way of the other kind.
        let arrives =
            arriving
                { item ItemKind.Directory "notes.txt" None with Namespace = Some { Parent = inDrafts; Name = "notes.txt"; NamespaceVersion = Guid.NewGuid() } }
                9L

        let inFinal (parent: LibraryParentDto) =
            if parent.ItemId = Some drafts.ItemId then
                Some "Library/Final"
            else
                rootPath parent

        let renamed =
            Map.ofList [ "Library/Final", (folderKind, "")
                         "Library/Final/notes.txt", (fileKind, "b1") ]

        let expected =
            Map.ofList [ "Library/Final", (folderKind, "")
                         $"Library/Final/{copy}", (fileKind, "b1") ]

        let finished, effects = finishMovesUnder inFinal None (renamed, [| create; again; arrives |])
        let crashed, _ = finishMovesUnder inFinal (Some 1) (renamed, [| create; again; arrives |])

        let local (operations: Operation array) =
            operations
            |> Array.filter (fun operation -> operation.Direction = "local")

        let resumed, resumedEffects = finishMovesUnder inFinal None crashed

        Assert.Multiple(
            Action (fun () ->
                Assert.That(fst finished, Is.EqualTo expected)

                Assert.That(
                    local (snd finished)
                    |> Array.map (fun operation -> operation.SourcePath),
                    Is.EqualTo [| $"Library/Final/{copy}"
                                  $"Library/Final/{copy}" |]
                )

                Assert.That(
                    effects,
                    Is.EqualTo [ Moved("Library/Final/notes.txt", $"Library/Final/{copy}")
                                 Recorded(create.OperationId, 2) ]
                )

                Assert.That(fst crashed, Is.EqualTo expected, "Moved before the crash.")
                Assert.That(snd crashed, Is.EqualTo [| create; again; arrives |], "Not recorded before the crash.")
                Assert.That(resumedEffects, Is.EqualTo [ Recorded(create.OperationId, 2) ], "The next pass only records.")
                Assert.That(resumed, Is.EqualTo finished))
        )

    /// The record is 1 + k rows: the moved operation, then each pending save chained on it, directly or through another,
    /// that was captured at the same path, in capture order. A save at another path, an unrelated save at the same path
    /// and a save already applied keep their rows.
    [<Test>]
    let ``a move record rewrites the moved operation and its pending chained saves in order`` () =
        let start = folderFirst ()
        let create, again = start.Operations[0], start.Operations[1]
        let third = captured "Library/Photos" "b2" (SavedBase.PendingCreate(again.OperationId, placement "Photos")) 3L
        let elsewhere = captured "Library/Other" "o" (SavedBase.PendingCreate(create.OperationId, placement "Other")) 4L
        let unrelated = captured "Library/Photos" "u" (SavedBase.NewFile(placement "Photos")) 5L

        let finished =
            captured "Library/Photos" "d" (SavedBase.PendingCreate(create.OperationId, placement "Photos")) 0L
            |> withReceipt ChangeKind.UpdateContent (item ItemKind.File "x" (Some "d")) None
            |> applied

        let operations =
            [|
                finished
                create
                again
                third
                elsewhere
                unrelated
            |]

        match sourcePathRewrite rootPath operations create with
        | Ok rows ->
            Assert.That(
                rows
                |> Array.map (fun (row, _) -> row.OperationId),
                Is.EqualTo [| create.OperationId
                              again.OperationId
                              third.OperationId |]
            )

            for expected, updated in rows do
                Assert.That(updated.SourcePath, Is.EqualTo start.ConflictCopy)
                Assert.That(onlySourcePathChanged expected updated, Is.True)
                Assert.That(updated.OperationId, Is.EqualTo expected.OperationId)
                Assert.That(updated.Receipt, Is.EqualTo expected.Receipt)
                Assert.That(updated.Placement, Is.EqualTo expected.Placement, "A PendingCreate placement isn't rewritten.")
        | Error reason -> Assert.Fail reason

    /// The writer refuses a stale read, a terminal operation and a move already recorded, and accepts no other change.
    [<Test>]
    let ``a move record is refused for stale, terminal or recorded operations`` () =
        let start = folderFirst ()
        let create = start.Operations[0]
        let recorded, _ = finishMoves None (start.Disk, start.Operations)
        let stale = withSourcePath "Library/Elsewhere" create
        let recordedCreate = (snd recorded)[0]

        Assert.Multiple(
            Action (fun () ->
                Assert.That(
                    sourcePathRewrite rootPath [||] create
                    |> Result.isError,
                    Is.True,
                    "Not stored."
                )

                Assert.That(
                    sourcePathRewrite rootPath [| stale |] create
                    |> Result.isError,
                    Is.True,
                    "Changed since read."
                )

                Assert.That(
                    sourcePathRewrite rootPath [| applied create |] (applied create)
                    |> Result.isError,
                    Is.True,
                    "Terminal."
                )

                Assert.That(
                    sourcePathRewrite rootPath (snd recorded) recordedCreate
                    |> Result.isError,
                    Is.True,
                    "Already recorded."
                )

                Assert.That(onlySourcePathChanged create (applied create), Is.False, "Progress isn't a SourcePath change.")
                Assert.That(onlySourcePathChanged create (withSourcePath "Library/x" create), Is.True))
        )

    /// "Moved" is derived from rows alone: the moved operation and anything chained on it, once the record is written.
    [<Test>]
    let ``moved is derived from SourcePath and the chain`` ([<Values("S2", "S4")>] name: string) =
        let start = scenario name

        let local (operations: Operation array) =
            operations
            |> Array.filter (fun operation -> operation.Direction = "local")

        let crashed, _ = finishMoves (Some 1) (start.Disk, start.Operations)
        let recorded, _ = finishMoves None crashed

        Assert.Multiple(
            Action (fun () ->
                for operation in local (snd crashed) do
                    Assert.That(inMovedChain (snd crashed) operation, Is.False, "Moved on disk, not recorded.")

                for operation in local (snd recorded) do
                    Assert.That(inMovedChain (snd recorded) operation, Is.True, "Recorded.")

                for operation in
                    snd recorded
                    |> Array.filter (fun operation -> operation.Direction = "remote") do
                    Assert.That(inMovedChain (snd recorded) operation, Is.False, "The arriving change doesn't move."))
        )

    /// S4 once the move is recorded and before A's delete applies on B: the edited item is still live at notes.txt, and
    /// both of B's edits have the conflict-copy path as SourcePath.
    let private recordedFolderReplacesEdited () =
        let start = folderReplacesEdited ()
        let (_, operations), _ = finishMoves None (start.Disk, start.Operations)
        start, operations, operations[0].MaterializedBase.Value

    /// Witness correction 4, unlink: after a recorded move, a save at the original path is neither the moved edit's file
    /// nor a save chained on it. Capture records it as an edit of the item there, so it can't be accepted as an edit of
    /// the conflict copy and stay at a name the incoming folder needs.
    [<Test>]
    let ``after a recorded move a save at the original path isn't matched to the moved chain`` () =
        let start, operations, notes = recordedFolderReplacesEdited ()

        Assert.Multiple(
            Action (fun () ->
                Assert.That(predecessorAt operations (Some notes) start.Original, Is.EqualTo None, "Not chained on the moved edit.")
                Assert.That(savesComparedAt operations (Some notes) start.Original, Is.Empty, "Not taken for the moved edit's bytes.")

                // Before the move, the same file is the edit's own, as on main.
                Assert.That(
                    predecessorAt start.Operations (Some notes) start.Original
                    |> Option.map (fun value -> value.OperationId),
                    Is.EqualTo(Some start.Chain[1])
                ))
        )

    /// At the conflict-copy path the moved chain is matched as usual: by path while that name isn't live on this copy, and
    /// by item once the copy's own change has applied there. Main's server brings the edited item back under its own id
    /// (#1143), so the item there is the same item the chain was captured against.
    [<Test>]
    let ``at the conflict-copy path a save chains on the moved chain`` () =
        let start, operations, notes = recordedFolderReplacesEdited ()
        let restored = named (Path.GetFileName start.ConflictCopy) notes

        let ownApplied =
            operations
            |> Array.mapi (fun index operation -> if index = 0 then applied operation else operation)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(
                    predecessorAt operations None start.ConflictCopy
                    |> Option.map (fun value -> value.OperationId),
                    Is.EqualTo(Some start.Chain[1])
                )

                Assert.That(
                    savesComparedAt operations None start.ConflictCopy
                    |> Array.map (fun value -> value.OperationId),
                    Is.EqualTo(List.toArray start.Chain)
                )

                Assert.That(
                    predecessorAt ownApplied (Some restored) start.ConflictCopy
                    |> Option.map (fun value -> value.OperationId),
                    Is.EqualTo(Some start.Chain[1]),
                    "Same item, at the chain's own SourcePath."
                ))
        )

    /// Witness correction 4, kept-save fix (#1164): once the delete applies, a deleted item's latest pending save is
    /// looked for at the moved chain's rewritten SourcePath, not at the deleted item's last name, where a same-bytes save
    /// would otherwise never be captured.
    [<Test>]
    let ``a moved chain's kept save is looked for at its rewritten SourcePath`` () =
        let start, operations, _ = recordedFolderReplacesEdited ()
        let latest = operations[1]

        Assert.Multiple(
            Action (fun () ->
                Assert.That(keptSaveKey operations latest (Some start.Original), Is.EqualTo(Some start.ConflictCopy))
                Assert.That(keptSaveKey start.Operations start.Operations[1] (Some start.Original), Is.EqualTo(Some start.Original), "Not moved."))
        )

    /// Review P3: after S4's move, an editor recreates notes.txt with the item's last materialized bytes. That file isn't
    /// the item's own file, which now sits at the conflict-copy name, so capture must record it and delete must keep it.
    /// The item counts as moved away only while the recorded move is pending and the item is still the version the edit
    /// was captured against.
    [<Test>]
    let ``an item whose own file moved away doesn't own the entry left at its path`` () =
        let start, operations, notes = recordedFolderReplacesEdited ()
        let crashed, _ = finishMoves (Some 1) (start.Disk, start.Operations)
        let rewritten = { notes with LastChangeCursor = "cursor-9" }

        let ownApplied =
            operations
            |> Array.mapi (fun index operation -> if index = 0 then applied operation else operation)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(entryMovedAway operations notes, Is.True, "Recorded move of an edit of this version.")
                Assert.That(entryMovedAway (snd crashed) notes, Is.False, "Not recorded yet; run start records it before capture.")
                Assert.That(entryMovedAway start.Operations notes, Is.False, "Not moved.")
                Assert.That(entryMovedAway operations rewritten, Is.False, "An incoming change rewrote the item here.")
                Assert.That(entryMovedAway ownApplied notes, Is.False, "The edit's own change applied.")

                let created = folderFirst ()
                let createdMoved, _ = finishMoves None (created.Disk, created.Operations)
                Assert.That(entryMovedAway (snd createdMoved) notes, Is.False, "A create edits no item."))
        )

    /// Review P2 (round 3): B's first edit of notes.txt is accepted and applied, so the item is now that edit's version. B's
    /// second edit, chained on the first, comes back as a conflict copy and moves. An editor then recreates notes.txt with
    /// the first edit's bytes: that isn't the item's own file, which sits at the conflict-copy name, so capture must record
    /// it and delete must keep it, though the second edit was captured against the older version.
    [<Test>]
    let ``a chained save's move leaves no entry at the item's path for the item`` () =
        let notes = item ItemKind.File "notes.txt" (Some "n0")
        let folder = item ItemKind.Directory "notes.txt" None
        let first = captured "Library/notes.txt" "e1" (SavedBase.MaterializedItem notes) 1L
        let edited = { notes with Content = Some(contentVersion "e1"); ContentRevision = Some "cursor-2"; LastChangeCursor = "cursor-2" }

        let first =
            first
            |> withReceipt ChangeKind.UpdateContent edited None
            |> applied

        let second = captured "Library/notes.txt" "e2" (SavedBase.PendingSave(first.OperationId, notes)) 2L
        let copy = conflictName "Library" "notes.txt" second.OperationId 0

        let restored = { (named copy edited) with Content = Some(contentVersion "e2"); ContentRevision = Some "cursor-5"; LastChangeCursor = "cursor-5" }

        let second =
            second
            |> withReceipt ChangeKind.UpdateContent restored (Some folder.ItemId)

        let (disk, operations), _ = finishMoves None (Map.ofList [ "Library/notes.txt", (fileKind, "e2") ], [| first; second; arriving folder 9L |])

        let ownApplied =
            operations
            |> Array.map (fun operation ->
                if operation.OperationId = second.OperationId then
                    applied operation
                else
                    operation)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(disk |> Map.tryFind $"Library/{copy}", Is.EqualTo(Some(fileKind, "e2")), "The second edit moved.")
                Assert.That(entryMovedAway operations edited, Is.True, "The item is the first edit's version.")
                Assert.That(entryMovedAway [| first; second |] edited, Is.False, "Not moved.")
                Assert.That(entryMovedAway ownApplied edited, Is.False, "The second edit's own change applied."))
        )

    /// One probe in a pass of its own over the working root.
    let private entryKindUnder (root: string) path =
        use held = LibraryFilesystem.holdConflictCopyRoot root
        LibraryFilesystem.conflictCopyEntryKind held path

    /// One move in a pass of its own over the working root.
    let private moveUnder (root: string) kind source destination =
        use held = LibraryFilesystem.holdConflictCopyRoot root
        LibraryFilesystem.moveToConflictCopy held kind source destination

    /// Takes one step's effect on the in-memory disk and operations, as sync's pass will on disk and in SQLite.
    let private take (disk: Disk, operations: Operation array) step =
        match step with
        | ConflictCopyStep.Move (_, source, destination) -> moveTree source destination disk, operations
        | ConflictCopyStep.Record (_, rows) -> disk, record operations rows
        | ConflictCopyStep.Done -> disk, operations

    /// Plans one step from the in-memory disk, probing only the paths the planner names.
    let private planOn (disk: Disk, operations: Operation array) =
        conflictCopyProbes rootPath operations
        |> List.map (fun path -> path, observe disk path)
        |> Map.ofList
        |> planConflictCopyStep rootPath operations

    /// The planner's step kinds, for comparing sequences.
    let private kindOf step =
        match step with
        | ConflictCopyStep.Move _ -> "Move"
        | ConflictCopyStep.Record _ -> "Record"
        | ConflictCopyStep.Done -> "Done"

    /// Success: a pass over each witness scenario plans the move, then its record from what's on disk after the move,
    /// then Done, and the record's rows are the move record's 1 + k rows. A pass that owes nothing probes nothing.
    [<Test>]
    let ``a pass plans the move then its record then done`` ([<Values("S1", "S2", "S3", "S4")>] name: string) =
        let start = scenario name
        let first = planOn (start.Disk, start.Operations)
        let afterMove = take (start.Disk, start.Operations) first
        let second = planOn afterMove
        let afterRecord = take afterMove second

        Assert.Multiple(
            Action (fun () ->
                Assert.That(first, Is.EqualTo(ConflictCopyStep.Move(start.Operations[0], start.Original, start.ConflictCopy)))

                match second with
                | ConflictCopyStep.Record (operation, rows) ->
                    Assert.That(operation.OperationId, Is.EqualTo start.Chain.Head)

                    Assert.That(
                        rows
                        |> Array.map (fun (row, _) -> row.OperationId),
                        Is.EqualTo(List.toArray start.Chain)
                    )

                    Assert.That(
                        rows
                        |> Array.forall (fun (_, updated) -> updated.SourcePath = start.ConflictCopy),
                        Is.True
                    )
                | other -> Assert.Fail $"Expected a record, got {kindOf other}."

                Assert.That(kindOf (planOn afterRecord), Is.EqualTo "Done")
                Assert.That(conflictCopyProbes rootPath (snd afterRecord), Is.Empty, "Nothing owed, nothing probed.")
                assertMovedEnding start afterRecord)
        )

    /// Crash recovery: a pass interrupted after the rename and before the record resumes on the next pass, which plans
    /// only the record from what's on disk, then Done, and ends exactly where an uninterrupted pass ends.
    [<Test>]
    let ``a pass interrupted after the rename resumes with only the record`` ([<Values("S1", "S2", "S3", "S4")>] name: string) =
        let start = scenario name
        let uninterrupted, _ = finishMoves None (start.Disk, start.Operations)
        let interrupted = take (start.Disk, start.Operations) (planOn (start.Disk, start.Operations))
        let resumedStep = planOn interrupted
        let resumed = take interrupted resumedStep

        Assert.Multiple(
            Action (fun () ->
                Assert.That(snd interrupted, Is.EqualTo start.Operations, "Nothing recorded before the interruption.")
                Assert.That(kindOf resumedStep, Is.EqualTo "Record", "The next pass doesn't move again.")
                Assert.That(kindOf (planOn resumed), Is.EqualTo "Done")
                Assert.That(resumed, Is.EqualTo uninterrupted))
        )

    /// An owned temporary Library folder on the Windows filesystem, removed by the caller.
    let private windowsFolder () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        Directory
            .CreateDirectory(
                Path.Combine(Path.GetTempPath(), $"grace-conflict-move-{Guid.NewGuid():N}", "Library")
            )
            .FullName

    /// The working root that holds a test's Library folder.
    let private rootOf (folder: string) = Path.GetDirectoryName folder

    /// Removes a test's working root, taking any junction inside it down first without following it.
    let private removeFolder (folder: string) =
        for entry in
            Directory.GetDirectories(rootOf folder, "*", SearchOption.AllDirectories)
            |> Array.sortByDescending String.length do
            if
                Directory.Exists(entry)
                && File
                    .GetAttributes(entry)
                    .HasFlag(FileAttributes.ReparsePoint)
            then
                Directory.Delete(entry)

        Directory.Delete(rootOf folder, true)

    /// Makes a directory junction, which needs no privilege on Windows.
    let private junction (link: string) (target: string) =
        use made =
            Diagnostics.Process.Start(
                Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"", UseShellExecute = false, RedirectStandardOutput = true)
            )

        made.WaitForExit()

        Assert.That(
            File
                .GetAttributes(link)
                .HasFlag(FileAttributes.ReparsePoint),
            Is.True,
            "The junction exists."
        )

    /// Review P2: a folder above B's entry replaced by a junction after the receipt was stored can't redirect the rename.
    /// The move checks every folder from the entry's up to the working root, as apply does before publication, and
    /// changes nothing on either side of the junction.
    [<Test>]
    let ``a junction above the entry stops the move and nothing changes behind it`` () =
        let folder = windowsFolder ()
        let outside = Path.Combine(rootOf folder, "outside")

        try
            Directory.CreateDirectory(outside) |> ignore
            File.WriteAllText(Path.Combine(outside, "Photos"), "outside the Library")
            let albums = Path.Combine(folder, "Albums")
            junction albums outside
            let copy = conflictName "Library" "Photos" (Guid.NewGuid()) 0

            Assert.Throws<InvalidOperationException> (fun () ->
                moveUnder (rootOf folder) fileKind (Path.Combine(albums, "Photos")) (Path.Combine(albums, copy))
                |> ignore)
            |> ignore

            Assert.That(
                Directory.GetFileSystemEntries(outside)
                |> Array.map Path.GetFileName,
                Is.EqualTo [| "Photos" |]
            )

            Assert.That(File.ReadAllText(Path.Combine(outside, "Photos")), Is.EqualTo "outside the Library")
        finally
            removeFolder folder

    /// The move decision reads what's on disk through the same checks: an entry behind a junction can't make a move look
    /// done (Record) or still to do (Move), and an ordinary entry reads as its kind.
    [<Test>]
    let ``the move decision reads entries only through ordinary folders`` () =
        let folder = windowsFolder ()
        let outside = Path.Combine(rootOf folder, "outside")

        try
            Directory.CreateDirectory(outside) |> ignore
            File.WriteAllText(Path.Combine(outside, "Photos"), "outside the Library")

            Directory.CreateDirectory(Path.Combine(folder, "Plain"))
            |> ignore

            File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine")
            let albums = Path.Combine(folder, "Albums")
            junction albums outside

            Assert.Throws<InvalidOperationException> (fun () ->
                entryKindUnder (rootOf folder) (Path.Combine(albums, "Photos"))
                |> ignore)
            |> ignore

            Assert.Throws<InvalidOperationException>(fun () -> entryKindUnder (rootOf folder) albums |> ignore)
            |> ignore

            Assert.That(entryKindUnder (rootOf folder) (Path.Combine(folder, "notes.txt")), Is.EqualTo(Some fileKind))
            Assert.That(entryKindUnder (rootOf folder) (Path.Combine(folder, "Plain")), Is.EqualTo(Some folderKind))
            Assert.That(entryKindUnder (rootOf folder) (Path.Combine(folder, "absent")), Is.EqualTo None)
        finally
            removeFolder folder

    /// An entry that is itself a reparse point isn't moved, as capture doesn't follow one either.
    [<Test>]
    let ``an entry that is itself a junction isn't moved`` () =
        let folder = windowsFolder ()
        let outside = Path.Combine(rootOf folder, "outside")

        try
            Directory.CreateDirectory(outside) |> ignore
            let photos = Path.Combine(folder, "Photos")
            junction photos outside
            let destination = Path.Combine(folder, conflictName "Library" "Photos" (Guid.NewGuid()) 0)

            Assert.Throws<InvalidOperationException> (fun () ->
                moveUnder (rootOf folder) folderKind photos destination
                |> ignore)
            |> ignore

            Assert.That(
                File
                    .GetAttributes(photos)
                    .HasFlag(FileAttributes.ReparsePoint),
                Is.True
            )

            Assert.That(Directory.Exists(destination), Is.False)
        finally
            removeFolder folder

    /// The move stays beside its entry, inside the working root: another folder or a path outside the root is refused.
    [<Test>]
    let ``the move stays beside its entry inside the working root`` () =
        let folder = windowsFolder ()

        try
            let source = Path.Combine(folder, "notes.txt")

            let other =
                Directory
                    .CreateDirectory(
                        Path.Combine(folder, "Other")
                    )
                    .FullName

            File.WriteAllText(source, "mine")
            let copy = conflictName "Library" "notes.txt" (Guid.NewGuid()) 0

            Assert.Throws<InvalidOperationException> (fun () ->
                moveUnder (rootOf folder) fileKind source (Path.Combine(other, copy))
                |> ignore)
            |> ignore

            Assert.Throws<InvalidOperationException> (fun () ->
                moveUnder other fileKind source (Path.Combine(folder, copy))
                |> ignore)
            |> ignore

            Assert.That(File.ReadAllText(source), Is.EqualTo "mine")
            Assert.That(Directory.GetFiles(other), Is.Empty)
            Assert.That(File.Exists(Path.Combine(folder, copy)), Is.False)
        finally
            removeFolder folder

    /// Tries to swap a checked folder for a junction to another folder, as a same-user script could between the last check
    /// and the rename or probe. Says whether the swap went through.
    let private trySwapForJunction (checkedFolder: string) (target: string) =
        try
            Directory.Move(checkedFolder, checkedFolder + "-before-swap")
            junction checkedFolder target
            true
        with
        | :? IOException
        | :? UnauthorizedAccessException -> false

    /// Review P1: a folder swapped for a junction after the last check can't redirect the rename. Every checked folder is
    /// held from the check through the rename, so the swap is refused, B's file moves beside itself inside the Library,
    /// and nothing behind the junction target changes.
    [<Test>]
    [<NonParallelizable>]
    let ``a folder swapped for a junction after the last check can't redirect the move`` () =
        let folder = windowsFolder ()
        let outside = Path.Combine(rootOf folder, "outside")
        let previous = LibraryFilesystem.afterConflictCopyCheck

        try
            Directory.CreateDirectory(outside) |> ignore
            File.WriteAllText(Path.Combine(outside, "Photos"), "outside the Library")

            let albums =
                Directory
                    .CreateDirectory(
                        Path.Combine(folder, "Albums")
                    )
                    .FullName

            File.WriteAllText(Path.Combine(albums, "Photos"), "mine")
            let copy = conflictName "Library" "Photos" (Guid.NewGuid()) 0
            let mutable swapped = None
            LibraryFilesystem.afterConflictCopyCheck <- fun _ -> swapped <- Some(trySwapForJunction albums outside)

            try
                moveUnder (rootOf folder) fileKind (Path.Combine(albums, "Photos")) (Path.Combine(albums, copy))
                |> ignore
            with
            | :? IOException
            | :? InvalidOperationException -> ()

            LibraryFilesystem.afterConflictCopyCheck <- previous
            Assert.That(swapped, Is.EqualTo(Some false), "The checked folder can't be swapped during the move.")

            Assert.That(
                Directory.GetFileSystemEntries(outside)
                |> Array.map Path.GetFileName,
                Is.EqualTo [| "Photos" |]
            )

            Assert.That(File.ReadAllText(Path.Combine(outside, "Photos")), Is.EqualTo "outside the Library")
            Assert.That(File.ReadAllText(Path.Combine(albums, copy)), Is.EqualTo "mine")
        finally
            LibraryFilesystem.afterConflictCopyCheck <- previous
            removeFolder folder

    /// Review P1, the move decision: a folder swapped for a junction after the last check can't make the probe read an
    /// entry outside the Library. The probe reads B's own file, not the folder behind the junction.
    [<Test>]
    [<NonParallelizable>]
    let ``a folder swapped for a junction after the last check can't change what the decision reads`` () =
        let folder = windowsFolder ()
        let outside = Path.Combine(rootOf folder, "outside")
        let previous = LibraryFilesystem.afterConflictCopyCheck

        try
            Directory.CreateDirectory(Path.Combine(outside, "Photos"))
            |> ignore

            let albums =
                Directory
                    .CreateDirectory(
                        Path.Combine(folder, "Albums")
                    )
                    .FullName

            File.WriteAllText(Path.Combine(albums, "Photos"), "mine")
            let mutable swapped = None
            LibraryFilesystem.afterConflictCopyCheck <- fun _ -> swapped <- Some(trySwapForJunction albums outside)

            let kind =
                try
                    entryKindUnder (rootOf folder) (Path.Combine(albums, "Photos"))
                with
                | :? InvalidOperationException -> None

            LibraryFilesystem.afterConflictCopyCheck <- previous
            Assert.That(swapped, Is.EqualTo(Some false), "The checked folder can't be swapped during the probe.")
            Assert.That(kind, Is.EqualTo(Some fileKind))
        finally
            LibraryFilesystem.afterConflictCopyCheck <- previous
            removeFolder folder

    /// Review P1 (round 4): the entry itself, renamed aside after its final check and replaced by a junction at its name,
    /// can't be swapped for the junction. The rename uses the handle the final check read the entry through, held without
    /// delete sharing, so the swap is refused and B's own folder moves with everything inside.
    [<Test>]
    [<NonParallelizable>]
    let ``an entry replaced after its final check can't be swapped into the move`` () =
        let folder = windowsFolder ()
        let outside = Path.Combine(rootOf folder, "outside")
        let previous = LibraryFilesystem.afterConflictCopyCheck

        try
            Directory.CreateDirectory(outside) |> ignore
            File.WriteAllText(Path.Combine(outside, "outside.txt"), "outside the Library")

            let photos =
                Directory
                    .CreateDirectory(
                        Path.Combine(folder, "Photos")
                    )
                    .FullName

            File.WriteAllText(Path.Combine(photos, "a.txt"), "a")
            let destination = Path.Combine(folder, conflictName "Library" "Photos" (Guid.NewGuid()) 0)
            let mutable swapped = None
            LibraryFilesystem.afterConflictCopyCheck <- fun _ -> swapped <- Some(trySwapForJunction photos outside)

            let moved =
                try
                    Some(moveUnder (rootOf folder) folderKind photos destination)
                with
                | :? IOException
                | :? InvalidOperationException -> None

            LibraryFilesystem.afterConflictCopyCheck <- previous

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(swapped, Is.EqualTo(Some false), "The checked entry can't be renamed aside.")
                    Assert.That(moved, Is.EqualTo(Some true))

                    Assert.That(
                        Directory.Exists(destination)
                        && not (
                            File
                                .GetAttributes(destination)
                                .HasFlag(FileAttributes.ReparsePoint)
                        ),
                        Is.True,
                        "B's own folder moved, not a junction."
                    )

                    Assert.That(File.Exists(Path.Combine(destination, "a.txt")), Is.True)

                    Assert.That(
                        Directory.GetFileSystemEntries(outside)
                        |> Array.map Path.GetFileName,
                        Is.EqualTo [| "outside.txt" |]
                    ))
            )
        finally
            LibraryFilesystem.afterConflictCopyCheck <- previous
            removeFolder folder

    /// A working root reached through a junction above it: `link` leads to `first`, which holds root/Library. `second`
    /// holds another root/Library a swap can lead to instead. Returns the base folder, the link, the two Library folders
    /// and the root as the caller names it, through the link.
    let private rootBehindJunction () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let baseFolder =
            Directory
                .CreateDirectory(
                    Path.Combine(Path.GetTempPath(), $"grace-conflict-move-{Guid.NewGuid():N}")
                )
                .FullName

        let library side =
            Directory
                .CreateDirectory(
                    Path.Combine(baseFolder, side, "root", "Library")
                )
                .FullName

        let first = library "first"
        let second = library "second"
        let link = Path.Combine(baseFolder, "link")
        junction link (Path.Combine(baseFolder, "first"))
        baseFolder, link, first, second, Path.Combine(link, "root")

    /// Points the junction above the root somewhere else, as a same-user script could after the last check.
    let private retarget (link: string) (target: string) =
        Directory.Delete(link)
        junction link target

    /// Removes a rootBehindJunction folder, taking the junction down first without following it.
    let private removeBehindJunction (baseFolder: string) (link: string) =
        if Directory.Exists(link) then Directory.Delete(link)

        Directory.Delete(baseFolder, true)

    /// Review P1 (round 4): a junction above the working root, pointed elsewhere after the last check, can't redirect
    /// the rename. The entry and its new name are looked up only from the folders already held, so B's own file moves
    /// and the file the junction leads to afterwards stays as it is.
    [<Test>]
    [<NonParallelizable>]
    let ``a junction above the root pointed elsewhere after the last check can't redirect the move`` () =
        let baseFolder, link, first, second, root = rootBehindJunction ()
        let previous = LibraryFilesystem.afterConflictCopyCheck

        try
            File.WriteAllText(Path.Combine(first, "Photos"), "mine")
            File.WriteAllText(Path.Combine(second, "Photos"), "elsewhere")
            let copy = conflictName "Library" "Photos" (Guid.NewGuid()) 0
            let source = Path.Combine(root, "Library", "Photos")
            LibraryFilesystem.afterConflictCopyCheck <- fun _ -> retarget link (Path.Combine(baseFolder, "second"))

            let moved =
                try
                    Some(moveUnder root fileKind source (Path.Combine(root, "Library", copy)))
                with
                | :? IOException
                | :? InvalidOperationException -> None

            LibraryFilesystem.afterConflictCopyCheck <- previous

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        Directory.GetFileSystemEntries(second)
                        |> Array.map Path.GetFileName,
                        Is.EqualTo [| "Photos" |],
                        "Nothing changes where the junction leads now."
                    )

                    Assert.That(File.ReadAllText(Path.Combine(second, "Photos")), Is.EqualTo "elsewhere")
                    Assert.That(moved, Is.EqualTo(Some true))
                    Assert.That(File.ReadAllText(Path.Combine(first, copy)), Is.EqualTo "mine", "B's own file moved."))
            )
        finally
            LibraryFilesystem.afterConflictCopyCheck <- previous
            removeBehindJunction baseFolder link

    /// Review P1 (round 5): a junction above the working root, pointed elsewhere between the probe and the move, can't
    /// send the move to another tree. The pass holds one root for both, so the move takes the file the probe read.
    [<Test>]
    let ``a junction above the root pointed elsewhere between the probe and the move can't redirect the move`` () =
        let baseFolder, link, first, second, root = rootBehindJunction ()

        try
            File.WriteAllText(Path.Combine(first, "Photos"), "mine")
            File.WriteAllText(Path.Combine(second, "Photos"), "elsewhere")
            let copy = conflictName "Library" "Photos" (Guid.NewGuid()) 0
            let source = Path.Combine(root, "Library", "Photos")
            let destination = Path.Combine(root, "Library", copy)
            use held = LibraryFilesystem.holdConflictCopyRoot root
            let before = LibraryFilesystem.conflictCopyEntryKind held destination
            let kind = LibraryFilesystem.conflictCopyEntryKind held source
            retarget link (Path.Combine(baseFolder, "second"))

            let moved =
                try
                    Some(LibraryFilesystem.moveToConflictCopy held fileKind source destination)
                with
                | :? IOException
                | :? InvalidOperationException -> None

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(before, Is.EqualTo None)
                    Assert.That(kind, Is.EqualTo(Some fileKind))
                    Assert.That(moved, Is.EqualTo(Some true))
                    Assert.That(File.ReadAllText(Path.Combine(first, copy)), Is.EqualTo "mine", "The file the probe read moved.")

                    Assert.That(
                        Directory.GetFileSystemEntries(second)
                        |> Array.map Path.GetFileName,
                        Is.EqualTo [| "Photos" |],
                        "Nothing changes where the junction leads now."
                    ))
            )
        finally
            removeBehindJunction baseFolder link

    /// Review P1 (round 4), the move decision: a junction above the working root, pointed elsewhere after the last check,
    /// can't change what the probe reads. It reads B's own file, not the folder the junction leads to afterwards.
    [<Test>]
    [<NonParallelizable>]
    let ``a junction above the root pointed elsewhere after the last check can't change what the decision reads`` () =
        let baseFolder, link, first, second, root = rootBehindJunction ()
        let previous = LibraryFilesystem.afterConflictCopyCheck

        try
            File.WriteAllText(Path.Combine(first, "Photos"), "mine")

            Directory.CreateDirectory(Path.Combine(second, "Photos"))
            |> ignore

            LibraryFilesystem.afterConflictCopyCheck <- fun _ -> retarget link (Path.Combine(baseFolder, "second"))

            let kind =
                try
                    entryKindUnder root (Path.Combine(root, "Library", "Photos"))
                with
                | :? InvalidOperationException -> None

            LibraryFilesystem.afterConflictCopyCheck <- previous
            Assert.That(kind, Is.EqualTo(Some fileKind))
        finally
            LibraryFilesystem.afterConflictCopyCheck <- previous
            removeBehindJunction baseFolder link

    /// S2 and S4: B's file moves to its conflict-copy name with its own bytes, and nothing stays at the original name.
    [<Test>]
    let ``a file moves to its conflict-copy name with its bytes`` () =
        let folder = windowsFolder ()

        try
            let source = Path.Combine(folder, "notes.txt")
            let destination = Path.Combine(folder, conflictName "Library" "notes.txt" (Guid.NewGuid()) 0)
            File.WriteAllText(source, "edited on B")

            Assert.That(moveUnder (rootOf folder) fileKind source destination, Is.True)
            Assert.That(File.ReadAllText(destination), Is.EqualTo "edited on B")
            Assert.That(File.Exists(source) || Directory.Exists(source), Is.False)
        finally
            removeFolder folder

    /// S1 and S3: B's folder moves with everything saved inside it, b.txt included.
    [<Test>]
    let ``a folder moves to its conflict-copy name with everything inside`` () =
        let folder = windowsFolder ()

        try
            let source = Path.Combine(folder, "Photos")
            let destination = Path.Combine(folder, conflictName "Library" "Photos" (Guid.NewGuid()) 0)
            Directory.CreateDirectory(source) |> ignore
            File.WriteAllText(Path.Combine(source, "a.txt"), "a")
            File.WriteAllText(Path.Combine(source, "b.txt"), "b")

            Assert.That(moveUnder (rootOf folder) folderKind source destination, Is.True)
            Assert.That(File.ReadAllText(Path.Combine(destination, "a.txt")), Is.EqualTo "a")
            Assert.That(File.ReadAllText(Path.Combine(destination, "b.txt")), Is.EqualTo "b")
            Assert.That(Directory.Exists(source), Is.False)
        finally
            removeFolder folder

    /// Never overwrite: an entry already at the conflict-copy name stops the move, and both keep their bytes.
    [<Test>]
    let ``the move never overwrites an entry at the conflict-copy name`` ([<Values(true, false)>] fileThere: bool) =
        let folder = windowsFolder ()

        try
            let source = Path.Combine(folder, "notes.txt")
            let destination = Path.Combine(folder, conflictName "Library" "notes.txt" (Guid.NewGuid()) 0)
            File.WriteAllText(source, "mine")

            if fileThere then
                File.WriteAllText(destination, "already there")
            else
                Directory.CreateDirectory(destination) |> ignore

            Assert.Throws<InvalidOperationException> (fun () ->
                moveUnder (rootOf folder) fileKind source destination
                |> ignore)
            |> ignore

            Assert.That(File.ReadAllText(source), Is.EqualTo "mine")

            if fileThere then
                Assert.That(File.ReadAllText(destination), Is.EqualTo "already there")
            else
                Assert.That(Directory.Exists(destination), Is.True)
        finally
            removeFolder folder

    /// S2 and S4 +handle: an editor holding the file open without delete sharing blocks the move, as it blocks
    /// File.Replace. Nothing changes, and once the editor closes the file the move goes ahead.
    [<Test>]
    let ``an editor holding the file open blocks the move until it closes`` () =
        let folder = windowsFolder ()

        try
            let source = Path.Combine(folder, "Photos")
            let destination = Path.Combine(folder, conflictName "Library" "Photos" (Guid.NewGuid()) 0)
            File.WriteAllText(source, "b0")

            do
                use editor = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)

                Assert.Throws<IOException> (fun () ->
                    moveUnder (rootOf folder) fileKind source destination
                    |> ignore)
                |> ignore

                Assert.That(File.Exists(destination), Is.False)

            Assert.That(File.ReadAllText(source), Is.EqualTo "b0")
            Assert.That(moveUnder (rootOf folder) fileKind source destination, Is.True)
            Assert.That(File.ReadAllText(destination), Is.EqualTo "b0")
        finally
            removeFolder folder

    /// A file held open inside B's folder blocks the folder's move the same way (not modelled by the witness).
    [<Test>]
    let ``a file held open inside the folder blocks the folder's move until it closes`` () =
        let folder = windowsFolder ()

        try
            let source = Path.Combine(folder, "Photos")
            let destination = Path.Combine(folder, conflictName "Library" "Photos" (Guid.NewGuid()) 0)
            Directory.CreateDirectory(source) |> ignore
            File.WriteAllText(Path.Combine(source, "a.txt"), "a")

            do
                use editor = new FileStream(Path.Combine(source, "a.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)

                Assert.Catch<Exception> (fun () ->
                    moveUnder (rootOf folder) folderKind source destination
                    |> ignore)
                |> ignore

                Assert.That(Directory.Exists(destination), Is.False)

            Assert.That(moveUnder (rootOf folder) folderKind source destination, Is.True)
            Assert.That(File.ReadAllText(Path.Combine(destination, "a.txt")), Is.EqualTo "a")
        finally
            removeFolder folder

    /// A save that lands just before the move goes with the file: the move takes the entry, whatever it holds by then.
    [<Test>]
    [<NonParallelizable>]
    let ``a save that lands just before the move goes with the file`` () =
        let folder = windowsFolder ()
        let previous = LibraryFilesystem.beforeDisplace

        try
            let source = Path.Combine(folder, "notes.txt")
            let destination = Path.Combine(folder, conflictName "Library" "notes.txt" (Guid.NewGuid()) 0)
            File.WriteAllText(source, "e1")
            LibraryFilesystem.beforeDisplace <- fun path -> File.WriteAllText(path, "e2, saved during the move")

            Assert.That(moveUnder (rootOf folder) fileKind source destination, Is.True)
            Assert.That(File.ReadAllText(destination), Is.EqualTo "e2, saved during the move")
            Assert.That(File.Exists(source), Is.False)
        finally
            LibraryFilesystem.beforeDisplace <- previous
            removeFolder folder

    /// Nothing of the operation's kind at the original name: nothing moves and nothing is created.
    [<Test>]
    let ``nothing moves when the entry is gone or is the other kind`` () =
        let folder = windowsFolder ()

        try
            let source = Path.Combine(folder, "Photos")
            let destination = Path.Combine(folder, conflictName "Library" "Photos" (Guid.NewGuid()) 0)

            Assert.That(moveUnder (rootOf folder) fileKind source destination, Is.False)
            Directory.CreateDirectory(source) |> ignore
            Assert.That(moveUnder (rootOf folder) fileKind source destination, Is.False)
            Assert.That(Directory.Exists(source), Is.True)

            Assert.That(
                File.Exists(destination)
                || Directory.Exists(destination),
                Is.False
            )
        finally
            removeFolder folder

    /// S2 on disk and in a real local database, as copy B holds it after recording its conflict-copy receipt: the file
    /// Photos holds B's newest bytes, B's create and its chained save are pending with their saved objects, and A's
    /// folder Photos, which took the name, is the next change to pull.
    let private folderFirstOnDisk () =
        task {
            let folder = windowsFolder ()
            let start = folderFirst ()
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RootDirectory <- rootOf folder
            configuration.ObjectDirectory <- Path.Combine(rootOf folder, ".grace", "objects")
            configuration.GraceStatusFile <- Path.Combine(rootOf folder, "grace-local.db")
            configuration.RepositoryId <- Guid.NewGuid()
            do! LibraryLocalState.initialize configuration.GraceStatusFile

            LibraryLocalState.enable
                configuration.GraceStatusFile
                {
                    LibraryLocalState.RepositoryId = configuration.RepositoryId
                    Catalog =
                        {
                            RepositoryId = configuration.RepositoryId
                            Version = Guid.NewGuid()
                            Libraries = [| "Library" |]
                            CreatedAt = getCurrentInstant ()
                            CreatedBy = "library-test"
                            PreviousVersion = None
                        }
                    AppliedCursor = "cursor-2"
                    BaselinePageToken = None
                    State = "current"
                    Paused = false
                    Baseline = None
                }

            for operation in start.Operations do
                LibraryLocalState.insertOperation configuration.GraceStatusFile configuration.RepositoryId operation

            Directory.CreateDirectory(configuration.ObjectDirectory)
            |> ignore

            for text in [ "b0"; "b1" ] do
                File.WriteAllBytes(Path.Combine(configuration.ObjectDirectory, (savedObject text).ObjectPath), bytesOf text)

            File.WriteAllBytes(Path.Combine(folder, "Photos"), bytesOf "b1")

            let expected =
                (LibraryLocalState.readRepository configuration.GraceStatusFile configuration.RepositoryId)
                    .Value

            let photos =
                { item ItemKind.Directory "Photos" None with
                    ItemId =
                        start.Operations[0]
                            .Accepted
                            .Value
                            .Conflict
                            .Value
                            .OriginalItemId
                    LastChangeCursor = "cursor-3"
                }

            let pulled = { change (Guid.NewGuid()) ChangeKind.CreateDirectory photos None with LibraryCatalogVersion = expected.Catalog.Version }
            return folder, configuration, start, expected, pulled
        }

    /// Serves this copy's catalog, and A's folder as the one change after B's cursor, from a loopback listener on a free
    /// port, as the server answers sync.
    let private withPulled
        (configuration: Grace.Shared.Client.Configuration.GraceConfiguration)
        (expected: LibraryLocalState.RepositoryState)
        (pulled: LibraryChangeDto)
        action
        =
        let reply value = Some(serialize (Grace.Types.Common.GraceReturnValue.Create value "conflict-copy-test"))

        let page applied : LibraryChangePageDto =
            if applied = pulled.Item.LastChangeCursor then
                { Changes = [||]; LastCursor = applied; HasMore = false }
            else
                { Changes = [| pulled |]; LastCursor = pulled.Item.LastChangeCursor; HasMore = false }

        LibraryBaselineTests.withLibraryServer
            (fun line ->
                if line.StartsWith("POST /libraries/catalog/get ", StringComparison.Ordinal) then
                    reply expected.Catalog
                elif line.StartsWith("POST /libraries/changes/get ", StringComparison.Ordinal) then
                    (LibraryLocalState.readRepository configuration.GraceStatusFile configuration.RepositoryId)
                        .Value
                        .AppliedCursor
                    |> page
                    |> reply
                else
                    None)
            action

    /// What B's pending operations hold, in order: each one's id and SourcePath.
    let private pendingSources (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) =
        LibraryLocalState.readOperations configuration.GraceStatusFile configuration.RepositoryId
        |> Array.filter (fun operation ->
            operation.Direction = "local"
            && not operation.Terminal)
        |> Array.map (fun operation -> operation.OperationId, operation.SourcePath)

    /// B's chain, each operation at this path.
    let private chainAt (start: Scenario) path =
        start.Chain
        |> List.map (fun id -> id, path)
        |> List.toArray

    /// After A's folder applies: B's file keeps its newest bytes under the receipt's name, B's create and chained save
    /// name that path and nothing else was captured, and A's folder holds Photos.
    let private assertFolderApplied folder configuration (start: Scenario) =
        Assert.Multiple(
            Action (fun () ->
                Assert.That(File.ReadAllText(Path.Combine(folder, Path.GetFileName start.ConflictCopy)), Is.EqualTo "b1")
                Assert.That(Directory.Exists(Path.Combine(folder, "Photos")), Is.True)
                Assert.That(pendingSources configuration, Is.EqualTo(chainAt start start.ConflictCopy)))
        )

    /// Success: S2's pulled folder applies after B's file moves to its conflict copy and the move is recorded, without
    /// overwriting B's bytes or capturing them again. The apply itself makes the move.
    [<Test>]
    let ``a pulled folder applies after the file that held its name moves to its conflict copy`` () =
        task {
            let! folder, configuration, start, expected, pulled = folderFirstOnDisk ()

            try
                do!
                    withPulled configuration expected pulled (fun () ->
                        LibrarySynchronization.applyChangeWith ignore configuration "conflict-copy-apply" expected pulled)

                assertFolderApplied folder configuration start
            finally
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
                removeFolder folder
        }

    /// Crash recovery: a pass stopped after the rename and before its record leaves B's file moved and B's rows as they
    /// were. The next sync run records the move at its start, before capture looks, so capture adds nothing and nothing
    /// is submitted, and the run's pull applies A's folder.
    [<Test>]
    let ``a move interrupted before its record is recorded at the next run start`` () =
        task {
            let! folder, configuration, start, expected, pulled = folderFirstOnDisk ()

            try
                let crash = LibraryLocalState.recordConflictCopyMoveWith (fun _ -> invalidOp "interrupted")

                Assert.Throws<InvalidOperationException>(fun () -> LibrarySynchronization.finishConflictCopyMovesWith crash configuration)
                |> ignore

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(File.ReadAllText(Path.Combine(folder, Path.GetFileName start.ConflictCopy)), Is.EqualTo "b1")
                        Assert.That(File.Exists(Path.Combine(folder, "Photos")), Is.False)
                        Assert.That(pendingSources configuration, Is.EqualTo(chainAt start start.Original)))
                )

                do!
                    withPulled configuration expected pulled (fun () ->
                        task {
                            let! _ = LibrarySynchronization.run configuration "conflict-copy-run" Threading.CancellationToken.None
                            return ()
                        })

                assertFolderApplied folder configuration start
            finally
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
                removeFolder folder
        }

    /// S1, file first, on disk and in a real local database: A's file Photos took the name, and B's folder Photos, holding
    /// a.txt, came back as a conflict copy. The pass sync runs before capture and before A's file applies moves B's folder,
    /// with a.txt inside, to the receipt's name and records the move. A's file itself isn't applied here.
    [<Test>]
    let ``a folder whose name a file took moves with its files to its conflict copy`` () =
        task {
            let folder = windowsFolder ()
            let start = fileFirst false
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RootDirectory <- rootOf folder
            configuration.ObjectDirectory <- Path.Combine(rootOf folder, ".grace", "objects")
            configuration.GraceStatusFile <- Path.Combine(rootOf folder, "grace-local.db")
            configuration.RepositoryId <- Guid.NewGuid()

            try
                do! LibraryLocalState.initialize configuration.GraceStatusFile

                LibraryLocalState.enable
                    configuration.GraceStatusFile
                    {
                        LibraryLocalState.RepositoryId = configuration.RepositoryId
                        Catalog =
                            {
                                RepositoryId = configuration.RepositoryId
                                Version = Guid.NewGuid()
                                Libraries = [| "Library" |]
                                CreatedAt = getCurrentInstant ()
                                CreatedBy = "library-test"
                                PreviousVersion = None
                            }
                        AppliedCursor = "cursor-2"
                        BaselinePageToken = None
                        State = "current"
                        Paused = false
                        Baseline = None
                    }

                for operation in start.Operations do
                    LibraryLocalState.insertOperation configuration.GraceStatusFile configuration.RepositoryId operation

                Directory.CreateDirectory(Path.Combine(folder, "Photos"))
                |> ignore

                File.WriteAllText(Path.Combine(folder, "Photos", "a.txt"), "a")

                LibrarySynchronization.finishConflictCopyMoves configuration

                let copy = Path.Combine(folder, Path.GetFileName start.ConflictCopy)

                Assert.Multiple(
                    Action (fun () ->
                        Assert.That(Directory.Exists(copy), Is.True)
                        Assert.That(File.ReadAllText(Path.Combine(copy, "a.txt")), Is.EqualTo "a")

                        Assert.That(
                            File.Exists(Path.Combine(folder, "Photos"))
                            || Directory.Exists(Path.Combine(folder, "Photos")),
                            Is.False
                        )

                        Assert.That(pendingSources configuration, Is.EqualTo(chainAt start start.ConflictCopy)))
                )
            finally
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
                removeFolder folder
        }

    /// S4 on disk and in a real local database, as copy B holds it once sync has moved its edits to their conflict copy
    /// and recorded the move, before A's delete applies: the item notes.txt is still live here, and its own file now sits
    /// at the conflict-copy name.
    let private folderReplacesEditedMoved () =
        task {
            let folder = windowsFolder ()
            let start = folderReplacesEdited ()

            let notes = start.Operations[0].MaterializedBase.Value

            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RootDirectory <- rootOf folder
            configuration.ObjectDirectory <- Path.Combine(rootOf folder, ".grace", "objects")
            configuration.GraceStatusFile <- Path.Combine(rootOf folder, "grace-local.db")
            configuration.RepositoryId <- Guid.NewGuid()
            do! LibraryLocalState.initialize configuration.GraceStatusFile

            LibraryLocalState.enable
                configuration.GraceStatusFile
                {
                    LibraryLocalState.RepositoryId = configuration.RepositoryId
                    Catalog =
                        {
                            RepositoryId = configuration.RepositoryId
                            Version = Guid.NewGuid()
                            Libraries = [| "Library" |]
                            CreatedAt = getCurrentInstant ()
                            CreatedBy = "library-test"
                            PreviousVersion = None
                        }
                    AppliedCursor = "cursor-2"
                    BaselinePageToken = None
                    State = "current"
                    Paused = false
                    Baseline = None
                }

            // The item as B materialized it before either edit.
            do
                use connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={configuration.GraceStatusFile}")
                connection.Open()
                use command = connection.CreateCommand()
                command.CommandText <- "INSERT INTO library_items(repository_id,item_id,item_json) VALUES($repository,$item,$json);"

                command.Parameters.AddWithValue("$repository", configuration.RepositoryId.ToString("D"))
                |> ignore

                command.Parameters.AddWithValue("$item", notes.ItemId.ToString("D"))
                |> ignore

                command.Parameters.AddWithValue("$json", serialize notes)
                |> ignore

                command.ExecuteNonQuery() |> ignore

            for operation in start.Operations do
                LibraryLocalState.insertOperation configuration.GraceStatusFile configuration.RepositoryId operation

            Directory.CreateDirectory(configuration.ObjectDirectory)
            |> ignore

            for text in [ "e1"; "e2" ] do
                File.WriteAllBytes(Path.Combine(configuration.ObjectDirectory, (savedObject text).ObjectPath), bytesOf text)

            File.WriteAllBytes(Path.Combine(folder, "notes.txt"), bytesOf "e2")
            LibrarySynchronization.finishConflictCopyMoves configuration
            return folder, configuration, start, notes
        }

    /// Review of ace74f72: after S4's move is recorded, an editor saves notes.txt again before A's delete applies. Sync's
    /// own capture records that file as a new edit of the item there, never chained on the moved edits and never taken
    /// for them, whether it holds the moved chain's newest bytes or new ones. Otherwise the save stays at notes.txt
    /// unrecorded, or is accepted as an edit of the conflict copy, and the incoming folder can't take the name.
    [<Test>]
    let ``a save at the original path after a recorded move is captured as its own edit`` ([<Values("e2", "e3")>] text: string) =
        task {
            let! folder, configuration, start, notes = folderReplacesEditedMoved ()

            try
                Assert.That(pendingSources configuration, Is.EqualTo(chainAt start start.ConflictCopy), "The move is recorded.")
                File.WriteAllBytes(Path.Combine(folder, "notes.txt"), bytesOf text)

                Assert.That(LibrarySynchronization.captureSaved configuration, Is.True, "The save at notes.txt wasn't captured.")

                let added =
                    LibraryLocalState.readOperations configuration.GraceStatusFile configuration.RepositoryId
                    |> Array.filter (fun operation ->
                        operation.Direction = "local"
                        && not (start.Chain |> List.contains operation.OperationId))

                Assert.That(added, Has.Length.EqualTo(1))

                match added[0].Work with
                | OperationWork.SavedFile (intent, _) ->
                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(intent.SourcePath, Is.EqualTo start.Original)
                            Assert.That(intent.Object.Content, Is.EqualTo((savedObject text).Content))
                            Assert.That(intent.Base, Is.EqualTo(SavedBase.MaterializedItem notes), "Not chained on the moved edits."))
                    )
                | other -> Assert.Fail($"Expected a saved file, got {other}.")
            finally
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
                removeFolder folder
        }
