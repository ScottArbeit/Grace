namespace Grace.Server.Tests

open System
open System.Net
open System.Text
open Grace.Server.Tests.LibraryHttp
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Library
open NUnit.Framework

/// Proves Library admission rules that need the real server: Cosmos queries, uploaded content and the broker.
[<Parallelizable(ParallelScope.Self)>]
module LibraryAdmissionHttpTests =

    /// A Library root of 883 UTF-8 bytes, so a short name fits under the 1,024-byte limit and a long one doesn't.
    let private longRoot =
        [ 'a'; 'b'; 'c'; 'd' ]
        |> List.map (fun letter -> String.replicate 220 (string letter))
        |> String.concat "/"

    /// The parent edge for items directly under a root.
    let private rootParent root = { Kind = "root"; LibraryPath = Some root; ItemId = None }

    /// The parent edge for items under a directory item.
    let private itemParent (itemId: Guid) = { Kind = "item"; LibraryPath = None; ItemId = Some itemId }

    /// Creates a repository the test user administers and returns its default branch ID.
    let private administeredRepository (repository: string) =
        task {
            let create = Parameters.Repository.CreateRepositoryParameters(RepositoryName = "LibraryAdmission" + Guid.NewGuid().ToString("N"))
            scope repository create
            let! _, body = post<string> "/repository/create" create
            let created = deserialize<GraceReturnValue<string>> body
            let branchId = Common.requireGuidProperty (nameof BranchId) created.Properties[nameof BranchId]

            let grant =
                Parameters.Access.GrantRoleParameters(
                    PrincipalType = "User",
                    PrincipalId = testUserId,
                    ScopeKind = "repo",
                    RoleId = "RepositoryAdmin",
                    Source = "test"
                )

            scope repository grant
            use! granted = Client.PostAsync("/authorize/grant-role", createJsonContent grant)
            Assert.That(granted.StatusCode, Is.EqualTo HttpStatusCode.OK)
            return $"{branchId}"
        }

    /// Adds one Library at root and returns the new catalog.
    let private addLibrary (repository: string) (root: string) =
        task {
            let get = Parameters.Library.GetLibraryCatalogParameters()
            scope repository get
            let! catalog, _ = post<LibraryCatalogDto> "/libraries/catalog/get" get
            let add = Parameters.Library.AddLibraryParameters(ExpectedVersion = catalog.Version, LibraryPath = root, OperationId = Guid.NewGuid())
            scope repository add
            let! added, _ = post<LibraryCatalogChangeResultDto> "/libraries/add" add
            Assert.That(added.Outcome, Is.EqualTo OutcomeKind.Accepted)
            return added.LibraryCatalog
        }

    /// Creates a repository the test user administers, adds one Library at root, and returns the new catalog.
    let private libraryRepository (repository: string) (root: string) =
        task {
            let! _ = administeredRepository repository
            return! addLibrary repository root
        }

    /// Submits one change and returns its receipt.
    let private submit repository (parameters: Parameters.Library.SubmitLibraryChangeParameters) =
        task {
            scope repository parameters
            let! receipt, _ = post<LibraryOperationReceiptDto> "/libraries/changes/submit" parameters
            return receipt
        }

    /// Creates a directory and returns its receipt.
    let private createDirectory repository (catalog: LibraryCatalogDto) parent name =
        Parameters.Library.SubmitLibraryChangeParameters(
            OperationId = Guid.NewGuid(),
            ChangeKind = ChangeKind.CreateDirectory,
            ItemKind = ItemKind.Directory,
            DestinationParent = Some parent,
            DestinationName = name
        )
        |> submit repository

    /// Uploads bytes and returns the request that creates a file from them, so a test can submit it more than once.
    let private createFileRequest repository parent name (text: string) =
        task {
            let operation = Guid.NewGuid()
            let! prepared = prepare repository operation (Encoding.UTF8.GetBytes text)

            return
                Parameters.Library.SubmitLibraryChangeParameters(
                    OperationId = operation,
                    ChangeKind = ChangeKind.CreateFile,
                    ItemKind = ItemKind.File,
                    UploadSessionId = Nullable prepared.UploadSessionId,
                    DestinationParent = Some parent,
                    DestinationName = name
                )
        }

    /// Uploads bytes and creates a file from them, returning its receipt.
    let private createFile repository (catalog: LibraryCatalogDto) parent name (text: string) =
        task {
            let! request = createFileRequest repository parent name text
            return! submit repository request
        }

    /// Uploads new bytes for a file, claiming the given content as its base, and returns the receipt.
    let private updateContent repository (catalog: LibraryCatalogDto) (item: LibraryItemDto) (baseItem: LibraryItemDto) (text: string) =
        task {
            let operation = Guid.NewGuid()
            let! prepared = prepare repository operation (Encoding.UTF8.GetBytes text)

            return!
                Parameters.Library.SubmitLibraryChangeParameters(
                    OperationId = operation,
                    ChangeKind = ChangeKind.UpdateContent,
                    ItemKind = ItemKind.File,
                    ItemId = Nullable item.ItemId,
                    UploadSessionId = Nullable prepared.UploadSessionId,
                    ContentPrecondition =
                        Some
                            {
                                ItemId = item.ItemId
                                ExpectedContentVersionId = baseItem.Content.Value.ContentVersionId
                                ExpectedContentRevision = baseItem.ContentRevision.Value
                            }
                )
                |> submit repository
        }

    /// Returns the accepted item from a receipt, failing the test when the change wasn't accepted.
    let private acceptedItem (receipt: LibraryOperationReceiptDto) =
        Assert.That(receipt.Outcome, Is.EqualTo OutcomeKind.Accepted, $"Expected acceptance, got {receipt.Outcome} {receipt.ReasonCode}.")
        receipt.Change.Value.Item

    /// The precondition naming an item's current placement.
    let private placementOf (item: LibraryItemDto) = { ItemId = item.ItemId; ExpectedNamespaceVersion = item.Namespace.Value.NamespaceVersion }

    /// Every change kind that needs the real server rejects a resulting full path over 1,024 UTF-8 bytes: a file
    /// create, and a directory rename or move that would push a descendant over. A stale edit's conflict copy near the
    /// limit is placed instead, with its stem shortened until the copy's path fits (#1126).
    [<Test>]
    let ``changes whose resulting path passes 1,024 bytes are rejected`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let! catalog = libraryRepository repository longRoot
            let root = rootParent longRoot

            // File create: 883 + 1 + 150 bytes.
            let! longFile = createFile repository catalog root (String.replicate 150 "f") "too long"
            Assert.That(longFile.ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong), "file create")

            // Directory rename: the directory's own path fits, but its child's would not.
            let! directory = createDirectory repository catalog root "d"
            let directory = acceptedItem directory
            let! child = createFile repository catalog (itemParent directory.ItemId) (String.replicate 100 "c") "child"
            acceptedItem child |> ignore

            let! renamed =
                Parameters.Library.SubmitLibraryChangeParameters(
                    OperationId = Guid.NewGuid(),
                    ChangeKind = ChangeKind.Rename,
                    ItemKind = ItemKind.Directory,
                    ItemId = Nullable directory.ItemId,
                    NamespacePrecondition = Some(placementOf directory),
                    DestinationName = String.replicate 60 "r"
                )
                |> submit repository

            Assert.That(renamed.ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong), "directory rename")

            // Directory move: moving "d" under a 100-byte directory pushes its child to 883 + 1 + 100 + 1 + 1 + 1 + 100.
            let! destination = createDirectory repository catalog root (String.replicate 100 "m")
            let destination = acceptedItem destination

            let! moved =
                Parameters.Library.SubmitLibraryChangeParameters(
                    OperationId = Guid.NewGuid(),
                    ChangeKind = ChangeKind.Move,
                    ItemKind = ItemKind.Directory,
                    ItemId = Nullable directory.ItemId,
                    NamespacePrecondition = Some(placementOf directory),
                    DestinationParent = Some(itemParent destination.ItemId)
                )
                |> submit repository

            Assert.That(moved.ReasonCode, Is.EqualTo(Some RejectionReason.PathTooLong), "directory move")

            // Conflict copy: the original fits at 1,009 bytes. Its full conflict name would add 19, so the stem is
            // shortened and the copy keeps its suffix and extension.
            let originalName = String.replicate 121 "o" + ".txt"
            let! original = createFile repository catalog root originalName "base"
            let original = acceptedItem original
            let! edited = updateContent repository catalog original original "first edit"
            let edited = acceptedItem edited
            let! conflict = updateContent repository catalog edited original "stale edit"
            Assert.That(conflict.Outcome, Is.EqualTo OutcomeKind.ConflictCopy, $"conflict copy: got {conflict.Outcome} {conflict.ReasonCode}.")
            let placed = conflict.Change.Value.Item.Namespace.Value.Name

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Encoding.UTF8.GetByteCount(longRoot + "/" + placed), Is.LessThanOrEqualTo Validation.Library.MaximumPathBytes)
                    Assert.That(placed, Is.EqualTo(Validation.Library.conflictName longRoot originalName conflict.OperationId 0))
                    Assert.That(placed, Does.StartWith "ooo")
                    Assert.That(placed, Does.EndWith ".txt"))
            )
        }

    /// #1127: a file created at a name another copy took first keeps both versions. The same bytes merge into the file
    /// already there, which keeps its content, revision and placement, so an edit based on it before the merge is still
    /// an edit. Different bytes, or a file where a folder is, become a conflict copy named by the create's own operation,
    /// and resubmitting that create, as a client does when its receipt is lost, returns the same receipt.
    [<Test>]
    let ``a same-name file create keeps both versions`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let! catalog = libraryRepository repository "Shared"
            let root = rootParent "Shared"
            let! first = createFile repository catalog root "notes.txt" "alpha"
            let original = acceptedItem first

            let! same = createFile repository catalog root "Notes.txt" "alpha"
            let merged = acceptedItem same

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(same.Change.Value.ChangeKind, Is.EqualTo ChangeKind.CreateFile)
                    Assert.That(merged.ItemId, Is.EqualTo original.ItemId)
                    Assert.That(merged.Namespace, Is.EqualTo original.Namespace)
                    Assert.That(merged.Content, Is.EqualTo original.Content)
                    Assert.That(merged.ContentRevision, Is.EqualTo original.ContentRevision)
                    Assert.That(merged.LastChangeCursor, Is.Not.EqualTo original.LastChangeCursor))
            )

            let! edited = updateContent repository catalog original original "edit after the merge"
            let edited = acceptedItem edited
            Assert.That(edited.ItemId, Is.EqualTo original.ItemId, "An edit based on the item before the merge is still an edit.")

            let! request = createFileRequest repository root "notes.txt" "beta"
            let! different = submit repository request
            let! resubmitted = submit repository request
            let copy = different.Change.Value

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(different.Outcome, Is.EqualTo OutcomeKind.ConflictCopy)
                    Assert.That(copy.ChangeKind, Is.EqualTo ChangeKind.CreateFile)
                    Assert.That(copy.Item.ItemId, Is.Not.EqualTo original.ItemId)
                    Assert.That(copy.Item.Namespace.Value.Parent, Is.EqualTo root)
                    Assert.That(copy.Item.Namespace.Value.Name, Is.EqualTo(Validation.Library.conflictName "Shared" "notes.txt" request.OperationId 0))
                    Assert.That(copy.Conflict, Is.EqualTo(Some { OriginalItemId = original.ItemId; BaseContentVersionId = None; BaseContentRevision = None }))
                    Assert.That(resubmitted, Is.EqualTo different))
            )

            let! folder = createDirectory repository catalog root "Photos"
            let folder = acceptedItem folder
            let! fileOnFolder = createFile repository catalog root "Photos" "not a folder"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(fileOnFolder.Outcome, Is.EqualTo OutcomeKind.ConflictCopy)
                    Assert.That(fileOnFolder.Change.Value.Item.ItemKind, Is.EqualTo ItemKind.File)
                    Assert.That(fileOnFolder.Change.Value.Conflict.Value.OriginalItemId, Is.EqualTo folder.ItemId))
            )
        }

    /// A conflict copy follows the same capacity rule as a create: at the slot limit, a copy that needs a new slot record
    /// is refused. The test sets the stored slot count to the limit rather than creating 100,000 records.
    [<Test>]
    let ``a conflict copy at slot capacity is refused`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let repositoryId = Guid.Parse repository
            let! catalog = libraryRepository repository "Shared"
            let! original = createFile repository catalog (rootParent "Shared") "edited.txt" "base"
            let original = acceptedItem original
            let! edited = updateContent repository catalog original original "first edit"
            acceptedItem edited |> ignore

            let! _ =
                LibraryActorSnapshots.rewriteFrom<LibraryControlDocument>
                    HostState.Value
                    "grace-library-control"
                    "Grace.Library.Control.v2"
                    (fun control -> control.Catalog.RepositoryId = repositoryId)
                    (fun control -> { control with SlotRecordCount = Grace.Actors.LibraryDecision.MaximumRecordCount })
                    "Library control at slot capacity"

            let operation = Guid.NewGuid()
            let! prepared = prepare repository operation (Encoding.UTF8.GetBytes "stale edit")

            let stale =
                Parameters.Library.SubmitLibraryChangeParameters(
                    OperationId = operation,
                    ChangeKind = ChangeKind.UpdateContent,
                    ItemKind = ItemKind.File,
                    ItemId = Nullable original.ItemId,
                    UploadSessionId = Nullable prepared.UploadSessionId,
                    ContentPrecondition =
                        Some
                            {
                                ItemId = original.ItemId
                                ExpectedContentVersionId = original.Content.Value.ContentVersionId
                                ExpectedContentRevision = original.ContentRevision.Value
                            }
                )

            scope repository stale
            use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent stale)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.Not.EqualTo HttpStatusCode.OK, body)
            Assert.That(body, Does.Contain("capacity"))
        }

    /// Uploads new bytes for a file and returns the edit request, claiming the given content as its base, so a test can
    /// submit it more than once.
    let private updateContentRequest repository (item: LibraryItemDto) (baseItem: LibraryItemDto) (text: string) =
        task {
            let operation = Guid.NewGuid()
            let! prepared = prepare repository operation (Encoding.UTF8.GetBytes text)

            return
                Parameters.Library.SubmitLibraryChangeParameters(
                    OperationId = operation,
                    ChangeKind = ChangeKind.UpdateContent,
                    ItemKind = ItemKind.File,
                    ItemId = Nullable item.ItemId,
                    UploadSessionId = Nullable prepared.UploadSessionId,
                    ContentPrecondition =
                        Some
                            {
                                ItemId = item.ItemId
                                ExpectedContentVersionId = baseItem.Content.Value.ContentVersionId
                                ExpectedContentRevision = baseItem.ContentRevision.Value
                            }
                )
        }

    /// Deletes an item at its current placement and content, and returns the receipt.
    let private delete repository (item: LibraryItemDto) =
        Parameters.Library.SubmitLibraryChangeParameters(
            OperationId = Guid.NewGuid(),
            ChangeKind = ChangeKind.Delete,
            ItemKind = item.ItemKind,
            ItemId = Nullable item.ItemId,
            NamespacePrecondition = Some(placementOf item),
            ContentPrecondition =
                (item.Content
                 |> Option.map (fun content ->
                     { ItemId = item.ItemId; ExpectedContentVersionId = content.ContentVersionId; ExpectedContentRevision = item.ContentRevision.Value }))
        )
        |> submit repository

    /// #1143: an edit of a deleted file wins over the delete. The deleted item itself comes back at its name with the
    /// edit's bytes, whatever the edit's base, and adds no record, so it's accepted at the record limit. Resubmitting it
    /// returns the same receipt, and the restored item is edited and deleted like any other.
    [<Test>]
    let ``an edit of a deleted file brings the same item back`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let repositoryId = Guid.Parse repository
            let! catalog = libraryRepository repository "Shared"
            let! created = createFile repository catalog (rootParent "Shared") "notes.txt" "alpha"
            let original = acceptedItem created
            let! edited = updateContent repository catalog original original "beta"
            let edited = acceptedItem edited
            let! deleted = delete repository edited
            acceptedItem deleted |> ignore

            let! _ =
                LibraryActorSnapshots.rewriteFrom<LibraryControlDocument>
                    HostState.Value
                    "grace-library-control"
                    "Grace.Library.Control.v2"
                    (fun control -> control.Catalog.RepositoryId = repositoryId)
                    (fun control ->
                        { control with
                            ItemRecordCount = Grace.Actors.LibraryDecision.MaximumRecordCount
                            SlotRecordCount = Grace.Actors.LibraryDecision.MaximumRecordCount
                        })
                    "Library control at record capacity"

            // The edit's base is the version before "beta", which the delete already threw away.
            let! request = updateContentRequest repository original original "gamma"
            let! restored = submit repository request
            let! resubmitted = submit repository request
            let item = acceptedItem restored

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(restored.Change.Value.ChangeKind, Is.EqualTo ChangeKind.UpdateContent)
                    Assert.That(restored.Change.Value.Conflict, Is.EqualTo(None: LibraryConflictProvenanceDto option))
                    Assert.That(item.ItemId, Is.EqualTo original.ItemId)
                    Assert.That(item.Tombstone, Is.EqualTo(None: LibraryTombstoneDto option))
                    Assert.That(item.Namespace.Value.Parent, Is.EqualTo original.Namespace.Value.Parent)
                    Assert.That(item.Namespace.Value.Name, Is.EqualTo "notes.txt")
                    Assert.That(item.Namespace.Value.NamespaceVersion, Is.Not.EqualTo original.Namespace.Value.NamespaceVersion)

                    Assert.That(
                        item.Content.Value.Blake3Hash,
                        Is.EqualTo(BranchServerTestHelpers.blake3Hex (Encoding.UTF8.GetBytes "gamma")),
                        "The restore must carry the edit's bytes, not the base's."
                    )

                    Assert.That(item.ContentRevision, Is.EqualTo(Some item.LastChangeCursor))
                    Assert.That(resubmitted, Is.EqualTo restored))
            )

            let! again = updateContent repository catalog item item "delta"
            let again = acceptedItem again
            Assert.That(again.ItemId, Is.EqualTo original.ItemId, "An edit based on the restored item is an edit of it.")
            Assert.That(again.Namespace, Is.EqualTo item.Namespace)
            let! deletedAgain = delete repository again
            Assert.That((acceptedItem deletedAgain).Tombstone.IsSome, Is.True)
        }

    /// #1143: when another item took a deleted file's name, an edit of the deleted file still brings it back, beside the
    /// other item under the conflict-copy name named by the edit's operation. Here that first name is taken too, so it
    /// lands at the next attempt. Near the 1,024-byte path limit, the conflict-copy name is shortened to fit (#1126).
    [<Test>]
    let ``an edit of a deleted file whose name was taken comes back beside it`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let! catalog = libraryRepository repository "Shared"
            let root = rootParent "Shared"
            let! created = createFile repository catalog root "notes.txt" "alpha"
            let original = acceptedItem created
            let! deleted = delete repository original
            acceptedItem deleted |> ignore
            let! other = createFile repository catalog root "notes.txt" "other"
            let other = acceptedItem other
            let! request = updateContentRequest repository original original "restored"
            let! taken = createDirectory repository catalog root (Validation.Library.conflictName "Shared" "notes.txt" request.OperationId 0)
            acceptedItem taken |> ignore

            let! restored = submit repository request
            let! resubmitted = submit repository request
            Assert.That(restored.Outcome, Is.EqualTo OutcomeKind.ConflictCopy, $"Got {restored.Outcome} {restored.ReasonCode}.")
            let item = restored.Change.Value.Item

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(restored.Change.Value.ChangeKind, Is.EqualTo ChangeKind.UpdateContent)
                    Assert.That(item.ItemId, Is.EqualTo original.ItemId)
                    Assert.That(item.Tombstone, Is.EqualTo(None: LibraryTombstoneDto option))
                    Assert.That(item.Namespace.Value.Parent, Is.EqualTo root)
                    Assert.That(item.Namespace.Value.Name, Is.EqualTo(Validation.Library.conflictName "Shared" "notes.txt" request.OperationId 1))

                    Assert.That(
                        restored.Change.Value.Conflict,
                        Is.EqualTo(Some { OriginalItemId = other.ItemId; BaseContentVersionId = None; BaseContentRevision = None })
                    )

                    Assert.That(resubmitted, Is.EqualTo restored))
            )

            // The item at the name is untouched: an edit based on it is still an edit.
            let! otherEdited = updateContent repository catalog other other "other, edited"
            Assert.That((acceptedItem otherEdited).ItemId, Is.EqualTo other.ItemId)

            // The original name fits at 1,009 bytes. Its conflict name keeps its suffix and extension, and its stem is
            // shortened until the copy's path fits.
            let longRepository = Guid.NewGuid().ToString("D")
            let! longCatalog = libraryRepository longRepository longRoot
            let longName = String.replicate 121 "o" + ".txt"
            let! longCreated = createFile longRepository longCatalog (rootParent longRoot) longName "base"
            let longOriginal = acceptedItem longCreated
            let! longDeleted = delete longRepository longOriginal
            acceptedItem longDeleted |> ignore
            let! longOther = createFile longRepository longCatalog (rootParent longRoot) longName "other"
            acceptedItem longOther |> ignore
            let! nearLimit = updateContent longRepository longCatalog longOriginal longOriginal "restored"
            Assert.That(nearLimit.Outcome, Is.EqualTo OutcomeKind.ConflictCopy, $"Got {nearLimit.Outcome} {nearLimit.ReasonCode}.")
            let placed = nearLimit.Change.Value.Item.Namespace.Value.Name

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Encoding.UTF8.GetByteCount(longRoot + "/" + placed), Is.LessThanOrEqualTo Validation.Library.MaximumPathBytes)
                    Assert.That(placed, Is.EqualTo(Validation.Library.conflictName longRoot longName nearLimit.OperationId 0))
                    Assert.That(placed, Does.StartWith "ooo")

                    Assert.That(
                        placed,
                        Does.EndWith(
                            $".conflict-{nearLimit.OperationId:N}"
                                .Substring(0, 19)
                            + ".txt"
                        )
                    ))
            )
        }

    /// #1144: an edit of a deleted file whose folder was deleted too brings the folder back as the same item, then the
    /// file in it, over HTTP. A resubmit of the edit returns the same receipt and restores nothing twice. On main the
    /// edit is rejected with itemTombstoned.
    [<Test>]
    let ``an edit of a deleted file whose folder was deleted too brings both back`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let! catalog = libraryRepository repository "Shared"
            let! folder = createDirectory repository catalog (rootParent "Shared") "Docs"
            let folder = acceptedItem folder
            let! created = createFile repository catalog (itemParent folder.ItemId) "notes.txt" "alpha"
            let original = acceptedItem created
            let! deletedFile = delete repository original
            acceptedItem deletedFile |> ignore
            let! deletedFolder = delete repository folder
            acceptedItem deletedFolder |> ignore

            let! request = updateContentRequest repository original original "edited offline"
            let! edited = submit repository request
            let item = acceptedItem edited
            let! resubmitted = submit repository request

            // The folder is live again: a new file can go into it.
            let! beside = createFile repository catalog (itemParent folder.ItemId) "beside.txt" "beside"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(edited.Change.Value.ChangeKind, Is.EqualTo ChangeKind.UpdateContent)
                    Assert.That(item.ItemId, Is.EqualTo original.ItemId)
                    Assert.That(item.Tombstone, Is.EqualTo(None: LibraryTombstoneDto option))
                    Assert.That(item.Namespace.Value.Parent, Is.EqualTo(itemParent folder.ItemId))
                    Assert.That(item.Namespace.Value.Name, Is.EqualTo "notes.txt")
                    Assert.That(resubmitted, Is.EqualTo edited)
                    Assert.That(beside.Outcome, Is.EqualTo OutcomeKind.Accepted, $"%A{beside}"))
            )
        }

    /// Removing a Library is refused while any live item is under its root, and allowed once only tombstones remain.
    [<Test>]
    let ``removing a Library needs every item under it deleted`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let! catalog = libraryRepository repository "Shared"
            let! directory = createDirectory repository catalog (rootParent "Shared") "keep"
            let directory = acceptedItem directory

            let remove version =
                task {
                    let request = Parameters.Library.RemoveLibraryParameters(ExpectedVersion = version, LibraryPath = "Shared", OperationId = Guid.NewGuid())
                    scope repository request
                    let! result, _ = post<LibraryCatalogChangeResultDto> "/libraries/remove" request
                    return result
                }

            let! occupied = remove catalog.Version
            Assert.That(occupied.ReasonCode, Is.EqualTo(Some CatalogRejectionReason.SlotOccupied))

            let! deleted =
                Parameters.Library.SubmitLibraryChangeParameters(
                    OperationId = Guid.NewGuid(),
                    ChangeKind = ChangeKind.Delete,
                    ItemKind = ItemKind.Directory,
                    ItemId = Nullable directory.ItemId,
                    NamespacePrecondition = Some(placementOf directory)
                )
                |> submit repository

            acceptedItem deleted |> ignore
            let! removed = remove catalog.Version
            Assert.That(removed.Outcome, Is.EqualTo OutcomeKind.Accepted, $"{removed.ReasonCode}")
            Assert.That(removed.LibraryCatalog.Libraries, Is.Empty)
        }

    /// Waits for a change at most 30 seconds, so a change that waited on its wake fails the test instead of hanging it.
    let private withinThirtySeconds (change: Threading.Tasks.Task<LibraryOperationReceiptDto>) =
        task {
            let! finished = Threading.Tasks.Task.WhenAny(change, Threading.Tasks.Task.Delay(TimeSpan.FromSeconds 30.0))
            Assert.That(Object.ReferenceEquals(finished, change), Is.True, "The change waited for its wake.")
            return! change
        }

    /// A change never waits for its wake: the hosted server makes every wake for this one repository never finish, and
    /// each Submit still returns, accepted and committed, and the next change is accepted too.
    [<Test>]
    let ``a change never waits for its wake`` () =
        task {
            let repository = AspireTestHost.libraryWakeFaultRepositoryId.ToString("D")
            let! catalog = libraryRepository repository "Shared"

            let! first =
                createDirectory repository catalog (rootParent "Shared") "first"
                |> withinThirtySeconds

            acceptedItem first |> ignore

            let! second =
                createDirectory repository catalog (rootParent "Shared") "second"
                |> withinThirtySeconds

            acceptedItem second |> ignore

            let status = Parameters.Library.GetLibraryStatusParameters()
            scope repository status
            let! current, _ = post<LibraryRepositoryStatusDto> "/libraries/status/get" status

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(current.State, Is.EqualTo("ready"))
                    Assert.That(current.PendingOperationCount, Is.Zero)
                    Assert.That(current.LastCompletedAt, Is.EqualTo(Some second.Change.Value.AcceptedAt)))
            )
        }

    /// Posts directory versions to save and returns the status and body, so a test can read a rejection.
    let private trySaveDirectoryVersions repository branchId (directoryVersions: Grace.Types.Common.DirectoryVersion list) =
        task {
            let parameters = Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(BranchId = branchId)
            scope repository parameters
            parameters.CorrelationId <- generateCorrelationId ()

            for directoryVersion in directoryVersions do
                parameters.DirectoryVersions.Add directoryVersion

            use! response = Client.PostAsync("/directory/saveDirectoryVersions", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Version control can't save or reference a path a Library owns, and a sibling whose name only starts with the
    /// Library's name is still version-controlled. Each request checks all of its paths against one catalog read.
    [<Test>]
    let ``version control can't save or reference a Library path`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let! branchId = administeredRepository repository

            let directory (path: RelativePath) children = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repository path children

            // Adding a Library checks only references, so a root saved first can hold paths the Library then owns.
            let docs = directory "Shared/docs" []
            let shared = directory "Shared" [ docs ]
            let ownedRoot = directory Constants.RootDirectoryPath [ shared ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repository [ docs; shared; ownedRoot ]
            let! _ = addLibrary repository "Shared"

            let! savedStatus, savedBody = trySaveDirectoryVersions repository branchId [ directory "Shared/notes" [] ]
            Assert.That(savedStatus, Is.EqualTo HttpStatusCode.BadRequest, savedBody)
            Assert.That((deserialize<GraceError> savedBody).Error, Does.Contain "Path 'Shared/notes' belongs to the current Library policy and cannot be saved")

            let old = directory "Shared-old" []
            let siblingRoot = directory Constants.RootDirectoryPath [ old ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repository [ old; siblingRoot ]

            let! defaultBranch = BranchServerTestHelpers.getBranchAsync repository branchId
            let! branch = BranchServerTestHelpers.createBranchAsync repository defaultBranch $"Library{Guid.NewGuid():N}"
            use! owned = BranchServerTestHelpers.saveReferenceResponseAsync repository branch ownedRoot.DirectoryVersionId ownedRoot.Sha256Hash
            let! ownedBody = owned.Content.ReadAsStringAsync()
            Assert.That(owned.StatusCode, Is.EqualTo HttpStatusCode.BadRequest, ownedBody)
            Assert.That((deserialize<GraceError> ownedBody).Error, Does.Contain "belongs to the current Library policy and cannot be referenced")

            use! sibling = BranchServerTestHelpers.saveReferenceResponseAsync repository branch siblingRoot.DirectoryVersionId siblingRoot.Sha256Hash
            let! siblingBody = sibling.Content.ReadAsStringAsync()
            Assert.That(sibling.StatusCode, Is.EqualTo HttpStatusCode.OK, siblingBody)
        }

    /// A save with no directory versions holds no paths, so it never reads the Library catalog. It succeeds even while
    /// the repository's Library control record is missing.
    [<Test>]
    let ``an empty save doesn't read the Library catalog`` () =
        task {
            let repository = Guid.NewGuid().ToString("D")
            let repositoryId = Guid.Parse repository
            let! branchId = administeredRepository repository

            let! control =
                LibraryActorSnapshots.takeFrom<LibraryControlDocument>
                    HostState.Value
                    "grace-library-control"
                    "Grace.Library.Control.v2"
                    (fun control -> control.Catalog.RepositoryId = repositoryId)
                    "Library control"

            let! status, body = trySaveDirectoryVersions repository branchId []
            do! LibraryActorSnapshots.restoreTo HostState.Value "grace-library-control" control
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, body)
        }
