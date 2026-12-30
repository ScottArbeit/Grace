namespace Grace.Types.Tests

open Grace.Shared.Parameters.Library
open Grace.Shared.Validation.Library
open Grace.Types.Common
open Grace.Types.Library
open NodaTime
open NUnit.Framework
open System

/// Verifies the settled Library Content wire, validation, and initial repository contract.
[<TestFixture>]
type LibraryTypesTests() =

    /// Creates the minimum valid change parameter object for shape tests.
    let change changeKind itemKind =
        let parameters = SubmitLibraryChangeParameters()
        parameters.ChangeKind <- changeKind
        parameters.ItemKind <- itemKind
        parameters

    /// Returns true when validation rejected a value with a reason.
    let isError result =
        match result with
        | Error _ -> true
        | Ok _ -> false

    /// Asserts a successful validation result without losing its error type to NUnit inference.
    let assertOk expected result =
        match result with
        | Ok actual -> Assert.That(box actual, Is.EqualTo(box expected))
        | Error error -> Assert.Fail($"Expected success but received: {error}")

    /// Confirms repository creation facts produce a stable, non-null empty Library catalog.
    [<Test>]
    member _.``repository creation facts produce one stable empty Library catalog``() =
        let repositoryId = Guid.Parse("c9a233f1-a9be-4f18-a862-5d5c27accf0d")
        let timestamp = Instant.FromUtc(2026, 8, 27, 20, 30)
        let first = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "test-principal")
        let replay = LibraryCatalogDto.CreateInitial(repositoryId, timestamp, "test-principal")

        Assert.Multiple(
            Action(fun () ->
                Assert.That(first.RepositoryId, Is.EqualTo(repositoryId))
                Assert.That(first.Version, Is.Not.EqualTo(Guid.Empty))
                Assert.That(first.Libraries, Is.Empty)
                Assert.That(first.CreatedAt, Is.EqualTo(timestamp))
                Assert.That(first.CreatedBy, Is.EqualTo("test-principal"))
                Assert.That(replay.Version, Is.EqualTo(first.Version)))
        )

    /// Confirms portable normalization accepts slash conversion and NFC while excluding Grace internal state.
    [<Test>]
    member _.``portable path normalization is stable and rejects Grace internal paths``() =
        let decomposed = "shared\\cafe\u0301.txt"

        Assert.Multiple(
            Action(fun () ->
                assertOk "shared/café.txt" (normalizeRepositoryRelativePath decomposed)
                Assert.That(isError (normalizeRepositoryRelativePath ".grace/state"), Is.True)
                Assert.That(isError (normalizeRepositoryRelativePath "shared/CON.txt"), Is.True)
                Assert.That(isError (normalizeRepositoryRelativePath "shared/name."), Is.True)
                Assert.That(isError (normalizeRepositoryRelativePath "../escape"), Is.True))
        )

    /// Confirms normalized libraries are sorted and overlap is never silently collapsed.
    [<Test>]
    member _.``root normalization sorts unique libraries and rejects overlap``() =
        Assert.Multiple(
            Action(fun () ->
                assertOk [| "Alpha"; "zeta" |] (normalizeLibraries [| "zeta"; "Alpha" |])

                Assert.That(isError (normalizeLibraries [| "shared"; "shared/assets" |]), Is.True)

                Assert.That(isError (normalizeLibraries [| "shared"; "SHARED" |]), Is.True))
        )

    /// Confirms root changes use exact versions and never normalize overlap into success.
    [<Test>]
    member _.``root transitions require exact version and retain prior configuration on rejection``() =
        let current = LibraryCatalogDto.CreateInitial(Guid.Parse("a345ebd6-037a-45b8-b97e-64d6840bd440"), Instant.FromUtc(2026, 8, 27, 21, 0), "admin")

        let nextVersion = Guid.Parse("90af4bba-a884-46d8-a497-f68ce0b795ed")
        let added = addLibrary current.Version nextVersion "Shared" (Instant.FromUtc(2026, 8, 27, 21, 1)) "admin" current

        match added with
        | Error reason -> Assert.Fail($"Expected root add success but received {reason}.")
        | Ok configured ->
            Assert.Multiple(
                Action(fun () ->
                    Assert.That(box configured.Libraries, Is.EqualTo(box [| "Shared" |]))
                    Assert.That(configured.PreviousVersion, Is.EqualTo(Some current.Version))

                    Assert.That(
                        addLibrary current.Version (Guid.NewGuid()) "Shared/child" (Instant.FromUtc(2026, 8, 27, 21, 2)) "admin" configured
                        |> isError,
                        Is.True
                    )

                    Assert.That(
                        removeLibrary current.Version (Guid.NewGuid()) "Shared" (Instant.FromUtc(2026, 8, 27, 21, 3)) "admin" configured
                        |> isError,
                        Is.True
                    ))
            )

    /// Confirms each change kind accepts only its specified authority fields.
    [<Test>]
    member _.``change validation enforces exact field combinations``() =
        let parent = { Kind = "root"; LibraryPath = Some "shared"; ItemId = None }

        let createFile = change ChangeKind.CreateFile ItemKind.File
        createFile.DestinationParent <- Some parent
        createFile.DestinationName <- "file.txt"
        createFile.UploadSessionId <- Nullable(Guid.NewGuid())

        // A create names where it goes; the server decides what happens if that name is taken.
        let createFileWithoutName = change ChangeKind.CreateFile ItemKind.File
        createFileWithoutName.DestinationParent <- Some parent
        createFileWithoutName.UploadSessionId <- Nullable(Guid.NewGuid())

        let createDirectory = change ChangeKind.CreateDirectory ItemKind.Directory
        createDirectory.DestinationParent <- Some parent
        createDirectory.DestinationName <- "folder"

        let createDirectoryWithoutParent = change ChangeKind.CreateDirectory ItemKind.Directory
        createDirectoryWithoutParent.DestinationName <- "folder"

        let deleteDirectory = change ChangeKind.Delete ItemKind.Directory
        deleteDirectory.ItemId <- Nullable(Guid.NewGuid())

        deleteDirectory.NamespacePrecondition <- Some { ItemId = deleteDirectory.ItemId.Value; ExpectedNamespaceVersion = Guid.NewGuid() }

        let invalidRename = change ChangeKind.Rename ItemKind.File
        invalidRename.ItemId <- Nullable(Guid.NewGuid())

        // A name that is present but not one portable segment is refused here, with the portable-name reason.
        let namedCreate name =
            let create = change ChangeKind.CreateDirectory ItemKind.Directory
            create.DestinationParent <- Some parent
            create.DestinationName <- name
            create

        let renameTo name =
            let rename = change ChangeKind.Rename ItemKind.File
            rename.ItemId <- Nullable(Guid.NewGuid())
            rename.NamespacePrecondition <- Some { ItemId = rename.ItemId.Value; ExpectedNamespaceVersion = Guid.NewGuid() }
            rename.DestinationName <- name
            rename

        // A parent is a root with only its path, or an item with only its ID; anything else is refused here.
        let createUnder destination =
            let create = change ChangeKind.CreateDirectory ItemKind.Directory
            create.DestinationParent <- Some destination
            create.DestinationName <- "folder"
            create

        let moveTo destination =
            let move = change ChangeKind.Move ItemKind.File
            move.ItemId <- Nullable(Guid.NewGuid())
            move.NamespacePrecondition <- Some { ItemId = move.ItemId.Value; ExpectedNamespaceVersion = Guid.NewGuid() }
            move.DestinationParent <- Some destination
            move

        let folderId = Guid.NewGuid()

        let malformedParents =
            [
                { Kind = "item"; LibraryPath = None; ItemId = None }
                { Kind = "item"; LibraryPath = Some "shared"; ItemId = Some folderId }
                { Kind = "root"; LibraryPath = None; ItemId = None }
                { Kind = "root"; LibraryPath = Some "shared"; ItemId = Some folderId }
                { Kind = "folder"; LibraryPath = None; ItemId = Some folderId }
            ]

        Assert.Multiple(
            Action(fun () ->
                assertOk () (validateChangeShape createFile)
                assertOk () (validateChangeShape createDirectory)
                Assert.That(isError (validateChangeShape createFileWithoutName), Is.True)
                Assert.That(isError (validateChangeShape createDirectoryWithoutParent), Is.True)
                assertOk () (validateChangeShape deleteDirectory)
                Assert.That(isError (validateChangeShape invalidRename), Is.True)

                for destination in malformedParents do
                    Assert.That(isError (validateChangeShape (createUnder destination)), Is.True, $"create under {destination}")
                    Assert.That(isError (validateChangeShape (moveTo destination)), Is.True, $"move to {destination}")

                let itemParent = { Kind = "item"; LibraryPath = None; ItemId = Some folderId }
                assertOk () (validateChangeShape (createUnder itemParent))
                assertOk () (validateChangeShape (moveTo itemParent))
                assertOk () (validateChangeShape (moveTo parent))

                for name in [ ""; "CON"; "a/b"; "trailing."; "COM¹.txt"; "LPT³" ] do
                    Assert.That(isError (validateChangeShape (namedCreate name)), Is.True, $"create {name}")
                    Assert.That(isError (validateChangeShape (renameTo name)), Is.True, $"rename {name}")

                Assert.That(validateChangeShape (namedCreate ""), Is.EqualTo(Result<unit, string>.Error "A non-empty repository-relative path is required."))

                assertOk () (validateChangeShape (renameTo "renamed.txt")))
        )

    /// Confirms hashes, tokens, and paging obey the public wire bounds.
    [<Test>]
    member _.``wire scalar bounds reject uppercase hashes oversized tokens and pages``() =
        Assert.Multiple(
            Action(fun () ->
                Assert.That(isLowercaseHash (String.replicate 64 "a"), Is.True)
                Assert.That(isLowercaseHash (String.replicate 64 "A"), Is.False)
                Assert.That(opaqueTokenIsValid (String.replicate 2048 "a"), Is.True)
                Assert.That(opaqueTokenIsValid (String.replicate 2049 "a"), Is.False)
                Assert.That(pageSizeIsValid 1, Is.True)
                Assert.That(pageSizeIsValid 2000, Is.True)
                Assert.That(pageSizeIsValid 2001, Is.False))
        )

    /// Confirms one catalog judges a request's paths in order, by exact segment and without regard to case.
    [<Test>]
    member _.``the first path a Library owns is found by exact segment``() =
        let repositoryId = Guid.Parse("c9a233f1-a9be-4f18-a862-5d5c27accf0d")
        let empty = LibraryCatalogDto.CreateInitial(repositoryId, Instant.FromUtc(2026, 11, 26, 12, 0), "test-principal")
        let catalog = { empty with Libraries = [| "Shared" |] }

        Assert.Multiple(
            Action(fun () ->
                Assert.That(tryFindOwnedPath catalog [ "."; "Shared-old/a.txt"; "shared/docs"; "Shared" ], Is.EqualTo(Some "shared/docs"))

                Assert.That(tryFindOwnedPath catalog [ "."; "Shared-old"; "Sharedness/a.txt" ], Is.EqualTo(None))

                Assert.That(tryFindOwnedPath empty [ "Shared" ], Is.EqualTo(None)))
        )

    /// A Save or Reference rejection names the original path and needs no paths after the first match.
    [<Test>]
    member _.``a nested Library root matches whole segments and keeps the first path's spelling``() =
        let empty = LibraryCatalogDto.CreateInitial(Guid.NewGuid(), Instant.MinValue, "test-principal")
        let catalog = { empty with Libraries = [| "Design/Café"; "Design/Logo"; "Design/Maps" |] }
        let original = @"\design\CAFÉ/images/logo.png//"

        let paths =
            seq {
                for page in 1..100 do
                    yield $"Design/Docs/{page}.png"

                // Ownership ignores case but keeps composed and decomposed names distinct.
                yield "Design/Cafe\u0301/images"
                yield "Design/Café-old/images"
                yield original
                failwith "Read past the first Library path."
            }

        Assert.That(tryFindOwnedPath catalog paths, Is.EqualTo(Some original))
        Assert.That(tryFindOwnedPath catalog [ @"//DESIGN\café/" ], Is.EqualTo(Some @"//DESIGN\café/"))
