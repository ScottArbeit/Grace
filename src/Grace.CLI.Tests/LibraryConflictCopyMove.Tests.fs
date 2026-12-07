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

    /// A local folder create whose stored receipt is a conflict copy of the item that took its name.
    let private folderCreate name (holder: LibraryItemDto) ticks =
        let operationId = Guid.NewGuid()
        let copy = item ItemKind.Directory (conflictName name operationId 0) None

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
    /// rule's own output.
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
            let name = conflictName original operationId attempt

            Assert.That(tryParseConflictCopyName name, Is.EqualTo(Some { OriginalName = original; OperationIdPrefix = "1a2b3c4d5"; Attempt = attempt }), name)

            Assert.That(conflictCopyNameOf operationId name, Is.True, name)

        Assert.Multiple(
            Action (fun () ->
                for name in
                    [
                        "Photos"
                        "notes.txt"
                        "x.conflict-12345678.txt"
                        "x.conflict-XYZXYZXYZ"
                        ".conflict-1a2b3c4d5"
                        ""
                    ] do
                    Assert.That(tryParseConflictCopyName name, Is.EqualTo None, name)

                Assert.That(conflictCopyNameOf (Guid.NewGuid()) (conflictName "notes.txt" operationId 0), Is.False, "Another operation's name."))
        )

    /// The name finds its operation among this copy's operations, and only when exactly one carries it.
    [<Test>]
    let ``a conflict-copy name finds the one operation whose id it carries`` () =
        let create = captured "Library/Photos" "b0" (SavedBase.NewFile(placement "Photos")) 1L
        let other = captured "Library/Other" "o" (SavedBase.NewFile(placement "Other")) 2L
        let name = conflictName "Photos" create.OperationId 0

        Assert.That(
            operationOfConflictCopyName [| other; create |] name
            |> Option.map (fun value -> value.OperationId),
            Is.EqualTo(Some create.OperationId)
        )

        Assert.That(operationOfConflictCopyName [| other |] name, Is.EqualTo None)
