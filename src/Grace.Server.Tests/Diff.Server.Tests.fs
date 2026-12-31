namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.Diff
open NodaTime
open NUnit.Framework
open System
open System.Net

/// Groups shared helpers for diff server test helpers.
module DiffServerTestHelpers =
    /// Builds get diff parameters for route calls.
    let getDiffParameters (repositoryId: string) (directoryVersionId1: DirectoryVersionId) (directoryVersionId2: DirectoryVersionId) =
        let parameters = Parameters.Diff.GetDiffParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.DirectoryVersionId1 <- directoryVersionId1
        parameters.DirectoryVersionId2 <- directoryVersionId2
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get diff by SHA256 hash parameters for route calls.
    let getDiffBySha256HashParameters (repositoryId: string) (sha256Hash1: Sha256Hash) (sha256Hash2: Sha256Hash) =
        let parameters = Parameters.Diff.GetDiffBySha256HashParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.Sha256Hash1 <- sha256Hash1
        parameters.Sha256Hash2 <- sha256Hash2
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get diff by BLAKE3 hash parameters for route calls.
    let getDiffByBlake3HashParameters (repositoryId: string) (blake3Hash1: Blake3Hash) (blake3Hash2: Blake3Hash) =
        let parameters = Parameters.Diff.GetDiffByBlake3HashParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.Blake3Hash1 <- blake3Hash1
        parameters.Blake3Hash2 <- blake3Hash2
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Defines prefix behavior for the surrounding tests used by the server integration diff scenario.
    let private prefix (length: int) (hash: string) = hash.Substring(0, length)

    /// Builds a deterministic same BLAKE3 prefix directory pair for integration setup fixture for the server integration diff assertions.
    let createSameBlake3PrefixDirectoryPair repositoryId pathPrefix =
        let candidates =
            [|
                for index in 0..512 ->
                    DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath $"/{pathPrefix}/{index}/") []
            |]

        let pair =
            candidates
            |> Array.groupBy (fun directoryVersion -> prefix 2 (string directoryVersion.Blake3Hash))
            |> Array.tryPick (fun (sharedPrefix, matches) -> if matches.Length >= 2 then Some(matches[0], matches[1], sharedPrefix) else None)

        match pair with
        | Some pair -> pair
        | None -> failwith "Could not generate same-prefix BLAKE3 directory versions for diff route tests."

    /// Builds a deterministic same SHA256 prefix directory pair for integration setup fixture for the server integration diff assertions.
    let createSameSha256PrefixDirectoryPair repositoryId pathPrefix =
        let candidates =
            [|
                for index in 0..512 ->
                    DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath $"/{pathPrefix}/{index}/") []
            |]

        let pair =
            candidates
            |> Array.groupBy (fun directoryVersion -> prefix 2 (string directoryVersion.Sha256Hash))
            |> Array.tryPick (fun (sharedPrefix, matches) -> if matches.Length >= 2 then Some(matches[0], matches[1], sharedPrefix) else None)

        match pair with
        | Some pair -> pair
        | None -> failwith "Could not generate same-prefix SHA-256 directory versions for diff route tests."

/// Keep only a fixed category for the first writer. Never log frames, command arguments or captured text.
type private DiffOutput() =
    inherit IO.StringWriter()
    let mutable source = "unobserved"

    /// Classify the nearest recognized caller before the first write reaches the buffer.
    member private this.Observe() =
        if source = "unobserved" && this.GetStringBuilder().Length = 0 then
            source <-
                Diagnostics.StackTrace(false).GetFrames()
                |> Array.tryPick (fun frame ->
                    match frame.GetMethod() with
                    | null -> None
                    | methodInfo when isNull methodInfo.DeclaringType -> None
                    | methodInfo ->
                        match methodInfo.DeclaringType.Namespace, methodInfo.DeclaringType.FullName with
                        | "Grace.Server.Tests", name when name.StartsWith("Grace.Server.Tests.AspireTestHost", StringComparison.Ordinal) -> Some "Aspire host"
                        | "Grace.CLI", _ -> Some "CLI"
                        | "Grace.CLI.Command", _ -> Some "CLI command"
                        | "Spectre.Console", _ -> Some "Spectre"
                        | _ -> None)
                |> Option.defaultValue "other"

    override this.WriteLine(value: string) =
        if not (String.IsNullOrEmpty(value)) then
            this.Observe()

        base.WriteLine(value)

    override this.Write(value: string) =
        if not (String.IsNullOrEmpty(value)) then
            this.Observe()

        base.Write(value)

    override this.Write(value: char) =
        this.Observe()
        base.Write(value)

    override this.Write(buffer: char array, index, count) =
        if count > 0 then
            this.Observe()

        base.Write(buffer, index, count)

    /// Describe the original buffer without copying any part of it to test output.
    member _.Summary(output: string) =
        let category =
            match output |> Seq.tryFind (Char.IsWhiteSpace >> not) with
            | None -> "empty"
            | Some '{' -> "object"
            | Some c when Char.IsLetter(c) -> "letter"
            | _ -> "other"

        use reader = new IO.StringReader(output)
        let mutable lines = 0

        while not (isNull (reader.ReadLine())) do
            lines <- lines + 1

        $"first write nearest recognized frame={source}, category={category}, chars={output.Length}, lines={lines}"

/// Covers diff server scenarios.
[<Parallelizable(ParallelScope.Self)>]
type DiffServer() =

    /// Verifies the diff routes reject invalid directory IDs and SHA inputs before returning success envelopes scenario.
    [<Test>]
    member _.DiffRoutesRejectInvalidDirectoryIdsAndShaInputsBeforeReturningSuccessEnvelopes() =
        task {
            let repositoryId = repositoryIds[2]

            let invalidDirectoryParameters = DiffServerTestHelpers.getDiffParameters repositoryId Guid.Empty (Guid.NewGuid())

            let! invalidDirectoryResponse = Client.PostAsync("/diff/getDiff", createJsonContent invalidDirectoryParameters)
            let! invalidDirectoryBody = invalidDirectoryResponse.Content.ReadAsStringAsync()
            Assert.That(invalidDirectoryResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), invalidDirectoryBody)
            let invalidDirectoryError = deserialize<GraceError> invalidDirectoryBody
            Assert.That(invalidDirectoryError.Error, Is.EqualTo(DiffError.getErrorMessage DiffError.InvalidDirectoryVersionId))
            Assert.That(invalidDirectoryError.CorrelationId, Is.Not.Empty)

            let invalidHashParameters = DiffServerTestHelpers.getDiffBySha256HashParameters repositoryId "not-a-sha" "also-not-a-sha"

            let! invalidHashResponse = Client.PostAsync("/diff/getDiffBySha256Hash", createJsonContent invalidHashParameters)
            let! invalidHashBody = invalidHashResponse.Content.ReadAsStringAsync()
            Assert.That(invalidHashResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), invalidHashBody)
            let invalidHashError = deserialize<GraceError> invalidHashBody
            Assert.That(invalidHashError.Error, Is.EqualTo(DiffError.getErrorMessage DiffError.InvalidSha256Hash))
            Assert.That(invalidHashError.CorrelationId, Is.Not.Empty)
        }

    /// Even the uploader must have a live Reference for each side of a comparison.
    [<Test>]
    member _.DiffTreatsUnreferencedUploadsAsMissingOnEitherSide() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffVisibility"
            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/visible-{Guid.NewGuid():N}/" []
            let visible = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ child ]
            let uploadedChild = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/upload-{Guid.NewGuid():N}/" []
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch visible [ child; visible ]
            let upload = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ uploadedChild ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ uploadedChild; upload ]

            /// Compare public responses for absent and uploaded IDs using the same caller.
            let compareAsync first second =
                task {
                    let parameters = DiffServerTestHelpers.getDiffParameters repositoryId first second
                    use! response = Client.PostAsync("/diff/getDiff", createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
                    let error = deserialize<GraceError> body
                    Assert.That(error.Error, Is.EqualTo(DiffError.getErrorMessage DiffError.DirectoryDoesNotExist))
                    Assert.That(error.CorrelationId, Is.Not.Empty)
                }

            for id in [ Guid.NewGuid(); upload.DirectoryVersionId ] do
                do! compareAsync visible.DirectoryVersionId id
                do! compareAsync id visible.DirectoryVersionId

            let populate =
                Parameters.Diff.PopulateParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    DirectoryVersionId1 = visible.DirectoryVersionId,
                    DirectoryVersionId2 = upload.DirectoryVersionId,
                    CorrelationId = generateCorrelationId ()
                )

            use! populated = Client.PostAsync("/diff/populate", createJsonContent populate)
            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError (DiffError.getErrorMessage DiffError.DirectoryDoesNotExist) populated

            let sha = DiffServerTestHelpers.getDiffBySha256HashParameters repositoryId visible.Sha256Hash upload.Sha256Hash
            use! bySha = Client.PostAsync("/diff/getDiffBySha256Hash", createJsonContent sha)

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    $"No DirectoryVersion matched Sha256Hash2 prefix '{upload.Sha256Hash}' in repository scope."
                    bySha

            let blake = DiffServerTestHelpers.getDiffByBlake3HashParameters repositoryId upload.Blake3Hash visible.Blake3Hash
            use! byBlake = Client.PostAsync("/diff/getDiffByBlake3Hash", createJsonContent blake)

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    $"No DirectoryVersion matched Blake3Hash1 prefix '{upload.Blake3Hash}' in repository scope."
                    byBlake

            use! saved = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch upload.DirectoryVersionId upload.Sha256Hash
            do! BranchServerTestHelpers.assertOk saved
            let parameters = DiffServerTestHelpers.getDiffParameters repositoryId visible.DirectoryVersionId upload.DirectoryVersionId
            use! response = Client.PostAsync("/diff/getDiff", createJsonContent parameters)
            do! BranchServerTestHelpers.assertOk response
        }

    /// Verifies the get diff by BLAKE3 hash full hash matches SHA256 diff scenario.
    [<Test>]
    member _.GetDiffByBlake3HashFullHashMatchesSha256Diff() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffHashes"
            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/src/{Guid.NewGuid():N}/" []
            let rootWithChild = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ child ]
            let emptyRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/empty-{Guid.NewGuid():N}/" []

            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch rootWithChild [ child; rootWithChild ]
            let parent = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ emptyRoot ]
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch parent [ emptyRoot; parent ]

            let! blake3Response =
                Client.PostAsync(
                    "/diff/getDiffByBlake3Hash",
                    createJsonContent (DiffServerTestHelpers.getDiffByBlake3HashParameters repositoryId rootWithChild.Blake3Hash emptyRoot.Blake3Hash)
                )

            let! blake3Body = blake3Response.Content.ReadAsStringAsync()
            Assert.That(blake3Response.StatusCode, Is.EqualTo(HttpStatusCode.OK), blake3Body)
            let blake3Diff = deserialize<GraceReturnValue<DiffDto>> blake3Body

            let! shaResponse =
                Client.PostAsync(
                    "/diff/getDiffBySha256Hash",
                    createJsonContent (DiffServerTestHelpers.getDiffBySha256HashParameters repositoryId rootWithChild.Sha256Hash emptyRoot.Sha256Hash)
                )

            let! shaBody = shaResponse.Content.ReadAsStringAsync()
            Assert.That(shaResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), shaBody)
            let shaDiff = deserialize<GraceReturnValue<DiffDto>> shaBody

            Assert.That(blake3Diff.ReturnValue.HasDifferences, Is.EqualTo(shaDiff.ReturnValue.HasDifferences))
            Assert.That(blake3Diff.ReturnValue.Differences.Count, Is.EqualTo(shaDiff.ReturnValue.Differences.Count))
            Assert.That(blake3Diff.ReturnValue.DirectoryVersionId1, Is.EqualTo(shaDiff.ReturnValue.DirectoryVersionId1))
            Assert.That(blake3Diff.ReturnValue.DirectoryVersionId2, Is.EqualTo(shaDiff.ReturnValue.DirectoryVersionId2))
        }

    /// Verifies the get diff by SHA256 hash rejects no match and ambiguous prefixes before using directory IDs scenario.
    [<Test>]
    member _.GetDiffBySha256HashRejectsNoMatchAndAmbiguousPrefixesBeforeUsingDirectoryIds() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffPrefix"
            let fallbackRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/fallback-{Guid.NewGuid():N}/" []
            let fallbackOther = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/fallback-other-{Guid.NewGuid():N}/" []
            /// Defines first behavior for the surrounding tests used by the server integration diff scenario.
            let first, second, sharedPrefix = DiffServerTestHelpers.createSameSha256PrefixDirectoryPair repositoryId $"ambiguous-sha-diff-{Guid.NewGuid():N}"

            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync fallbackRoot
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync fallbackOther
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ first; second ]
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ first; second; root ]

            let noMatch =
                DiffServerTestHelpers.getDiffBySha256HashParameters
                    repositoryId
                    (Sha256Hash "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")
                    first.Sha256Hash

            noMatch.DirectoryVersionId1 <- fallbackRoot.DirectoryVersionId
            noMatch.DirectoryVersionId2 <- fallbackOther.DirectoryVersionId

            let! noMatchResponse = Client.PostAsync("/diff/getDiffBySha256Hash", createJsonContent noMatch)
            let! noMatchBody = noMatchResponse.Content.ReadAsStringAsync()
            Assert.That(noMatchResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), noMatchBody)
            Assert.That((deserialize<GraceError> noMatchBody).Error, Does.Contain("No DirectoryVersion matched Sha256Hash1 prefix"))

            let ambiguous = DiffServerTestHelpers.getDiffBySha256HashParameters repositoryId (Sha256Hash sharedPrefix) first.Sha256Hash
            ambiguous.DirectoryVersionId1 <- fallbackRoot.DirectoryVersionId
            ambiguous.DirectoryVersionId2 <- fallbackOther.DirectoryVersionId

            let! ambiguousResponse = Client.PostAsync("/diff/getDiffBySha256Hash", createJsonContent ambiguous)
            let! ambiguousBody = ambiguousResponse.Content.ReadAsStringAsync()
            Assert.That(ambiguousResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), ambiguousBody)
            Assert.That((deserialize<GraceError> ambiguousBody).Error, Does.Contain("Sha256Hash1 prefix"))
            Assert.That((deserialize<GraceError> ambiguousBody).Error, Does.Contain("ambiguous"))
        }

    /// Verifies the get diff by BLAKE3 hash rejects malformed zero and ambiguous inputs distinctly scenario.
    [<Test>]
    member _.GetDiffByBlake3HashRejectsMalformedZeroAndAmbiguousInputsDistinctly() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffPrefix"
            /// Defines first behavior for the surrounding tests used by the server integration diff scenario.
            let first, second, sharedPrefix = DiffServerTestHelpers.createSameBlake3PrefixDirectoryPair repositoryId $"ambiguous-diff-{Guid.NewGuid():N}"
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ first; second ]
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ first; second; root ]

            let malformed = DiffServerTestHelpers.getDiffByBlake3HashParameters repositoryId (Blake3Hash "not-a-blake3") first.Blake3Hash

            let! malformedResponse = Client.PostAsync("/diff/getDiffByBlake3Hash", createJsonContent malformed)
            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError (DiffError.getErrorMessage DiffError.InvalidBlake3Hash) malformedResponse

            let zero =
                DiffServerTestHelpers.getDiffByBlake3HashParameters
                    repositoryId
                    (Blake3Hash "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")
                    first.Blake3Hash

            let! zeroResponse = Client.PostAsync("/diff/getDiffByBlake3Hash", createJsonContent zero)
            let! zeroBody = zeroResponse.Content.ReadAsStringAsync()
            Assert.That(zeroResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), zeroBody)
            Assert.That((deserialize<GraceError> zeroBody).Error, Does.Contain("No DirectoryVersion matched Blake3Hash1 prefix"))

            let ambiguous = DiffServerTestHelpers.getDiffByBlake3HashParameters repositoryId (Blake3Hash sharedPrefix) first.Blake3Hash

            let! ambiguousResponse = Client.PostAsync("/diff/getDiffByBlake3Hash", createJsonContent ambiguous)
            let! ambiguousBody = ambiguousResponse.Content.ReadAsStringAsync()
            Assert.That(ambiguousResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), ambiguousBody)
            Assert.That((deserialize<GraceError> ambiguousBody).Error, Does.Contain("Blake3Hash1 prefix"))
            Assert.That((deserialize<GraceError> ambiguousBody).Error, Does.Contain("ambiguous"))
        }

    /// Verifies the get diff by BLAKE3 hash handles identical roots and repository scope scenario.
    [<Test>]
    member _.GetDiffByBlake3HashHandlesIdenticalRootsAndRepositoryScope() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffIdentical"
            let otherRepositoryId = repositoryIds[0]
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/scope-{Guid.NewGuid():N}/" []
            let parent = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ root ]
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch parent [ root; parent ]

            let! identicalResponse =
                Client.PostAsync(
                    "/diff/getDiffByBlake3Hash",
                    createJsonContent (DiffServerTestHelpers.getDiffByBlake3HashParameters repositoryId root.Blake3Hash root.Blake3Hash)
                )

            let! identicalBody = identicalResponse.Content.ReadAsStringAsync()
            Assert.That(identicalResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), identicalBody)
            let identicalDiff = deserialize<GraceReturnValue<DiffDto>> identicalBody
            Assert.That(identicalDiff.ReturnValue.HasDifferences, Is.False)
            Assert.That(identicalDiff.ReturnValue.DirectoryVersionId1, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(identicalDiff.ReturnValue.DirectoryVersionId2, Is.EqualTo(root.DirectoryVersionId))

            let scopedToOtherRepository = DiffServerTestHelpers.getDiffByBlake3HashParameters otherRepositoryId root.Blake3Hash root.Blake3Hash

            let! scopedResponse = Client.PostAsync("/diff/getDiffByBlake3Hash", createJsonContent scopedToOtherRepository)
            let! scopedBody = scopedResponse.Content.ReadAsStringAsync()
            Assert.That(scopedResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), scopedBody)
            Assert.That((deserialize<GraceError> scopedBody).Error, Does.Contain("No DirectoryVersion matched Blake3Hash1 prefix"))
        }

    /// Check ordered sections in both panes after the server compares two newly saved versions.
    [<TestCase(2); TestCase(3)>]
    member _.DiffReturnsContextInBothPanes(firstEdit: int) =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffContext"
            let path = "notes/context.txt"
            let changes = [ firstEdit; 10; 12; 15 ]

            /// Save a new root without a newline after the last edit.
            let save edited =
                task {
                    let text =
                        [ 1..15 ]
                        |> List.map (fun n -> if edited && List.contains n changes then $"edited {n}" else $"line {n}")
                        |> String.concat "\n"

                    let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId path text
                    let child = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId "notes" file
                    let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ child ]
                    do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ child; root ]
                    return root.DirectoryVersionId
                }

            let! first = save false
            let! second = save true
            let parameters = DiffServerTestHelpers.getDiffParameters repositoryId first second
            use! response = Client.PostAsync("/diff/getDiff", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let diff = (deserialize<GraceReturnValue<DiffDto>> body).ReturnValue

            let file = diff.FileDiffs |> Seq.find (fun entry -> entry.RelativePath = path)

            /// Keep the section boundaries so flattening the overlapping context fails the assertion.
            let checkPane name edited (sections: seq<DiffPlex.DiffBuilder.Model.DiffPiece[]>) =
                let actual =
                    sections
                    |> Seq.map (fun section -> [ for row in section -> row.Type, row.Text ])
                    |> Seq.toList

                let expected =
                    [ [ 1 .. firstEdit + 2 ]; [ 8..14 ]; [ 13..15 ] ]
                    |> List.map (
                        List.map (fun n ->
                            if List.contains n changes then
                                DiffPlex.DiffBuilder.Model.ChangeType.Modified, (if edited then $"edited {n}" else $"line {n}")
                            else
                                DiffPlex.DiffBuilder.Model.ChangeType.Unchanged, $"line {n}")
                    )

                Assert.That(actual, Is.EqualTo(expected), $"Unexpected sections in {name}")

            checkPane "SideBySideOld" false file.SideBySideOld
            checkPane "SideBySideNew" true file.SideBySideNew
        }

    /// A file that became binary is stored as ContentBlocks, so no whole-file blob exists for the Diff to read. The Diff must
    /// still report that file as binary, with its hashes and no text, and still show the changed lines of the text file beside it.
    [<Test>]
    member _.DiffReportsAChangedBinaryWithoutHidingTextChanges() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffBinary"
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let imagePath = RelativePath "image/picture.bin"
            let notesPath = RelativePath "notes/notes.txt"

            /// Stores one text file and describes it.
            let uploadText relativePath (text: string) =
                task {
                    let bytes = Text.Encoding.UTF8.GetBytes text

                    let file =
                        FileVersion.CreateWithHashes
                            relativePath
                            (BranchServerTestHelpers.sha256Hex bytes)
                            (BranchServerTestHelpers.blake3Hex bytes)
                            String.Empty
                            false
                            (int64 bytes.Length)

                    do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId bytes file
                    return file
                }

            /// Saves a root that holds the two files and returns its DirectoryVersionId.
            let save image notes =
                task {
                    let imageDirectory = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId "image" image
                    let notesDirectory = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId "notes" notes
                    let children = [ imageDirectory; notesDirectory ]
                    let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" children
                    do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root (children @ [ root ])
                    return root.DirectoryVersionId
                }

            let! placeholder = uploadText imagePath "placeholder"
            let! oldNotes = uploadText notesPath "first\nold line\nlast\n"
            let! newNotes = uploadText notesPath "first\nnew line\nlast\n"

            let payload = StorageManifestUploadHelpers.pseudoRandomBytes 220000
            let block = StorageManifestUploadHelpers.encodeBlock payload
            let scope = $"/{imagePath}"

            let! started =
                StorageManifestUploadHelpers.startManifestUploadSession
                    repositoryId
                    correlationId
                    sessionId
                    scope
                    "start-diff-binary"
                    (StorageManifestUploadHelpers.manifestFor payload block)
                    "diff-binary"

            let manifest = StorageManifestUploadHelpers.manifestForStoragePool started.ReturnValue.Session.StoragePoolId payload block

            let! _ =
                StorageManifestUploadHelpers.confirmUploadedBlock
                    repositoryId
                    correlationId
                    sessionId
                    scope
                    block
                    0L
                    (int64 payload.Length)
                    "register-diff-binary"
                    "confirm-diff-binary"

            let! _ = StorageManifestUploadHelpers.finalizeManifestUpload repositoryId correlationId sessionId scope "finalize-diff-binary" manifest
            let picture = StorageManifestUploadHelpers.manifestBackedFileVersion imagePath payload manifest

            let! first = save placeholder oldNotes
            let! second = save picture newNotes

            let! response = Client.PostAsync("/diff/getDiff", createJsonContent (DiffServerTestHelpers.getDiffParameters repositoryId first second))
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let diff = (deserialize<GraceReturnValue<DiffDto>> body).ReturnValue

            let binary = diff.FileDiffs |> Seq.find (fun fileDiff -> fileDiff.RelativePath = imagePath)

            Assert.That(binary.IsBinary, Is.True)

            Assert.That([| binary.FileSha1; binary.FileSha2 |], Is.EquivalentTo [| placeholder.Sha256Hash; picture.Sha256Hash |])

            Assert.That(binary.InlineDiff, Is.Empty)
            Assert.That(binary.SideBySideOld, Is.Empty)
            Assert.That(binary.SideBySideNew, Is.Empty)

            let notes = diff.FileDiffs |> Seq.find (fun fileDiff -> fileDiff.RelativePath = notesPath)

            let changedLines =
                notes.InlineDiff
                |> Seq.concat
                |> Seq.filter (fun piece ->
                    piece.Type = DiffPlex.DiffBuilder.Model.ChangeType.Deleted
                    || piece.Type = DiffPlex.DiffBuilder.Model.ChangeType.Inserted)
                |> Seq.map (fun piece -> piece.Text)

            Assert.That(notes.IsBinary, Is.False)

            Assert.That(changedLines, Is.EquivalentTo [| "old line"; "new line" |])
        }

/// Run the CLI cases outside the parallel fixtures because they redirect process-wide stdout.
[<NonParallelizable>]
type DiffCliOutputTests() =
    /// Both CLI orders use the same Diff actor. Exercise each possible age order in its ID-sorted key.
    [<TestCase(false); TestCase(true)>]
    member _.DiffCliPairsEachHashWithItsOwnDate(newerHasLowerId: bool) =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DiffDates"
            let first, second = Guid.NewGuid(), Guid.NewGuid()
            let lower, higher = min first second, max first second
            let olderId, newerId = if newerHasLowerId then higher, lower else lower, higher
            let path = RelativePath "notes/notes.txt"

            /// Save a visible root whose date differs from the date of its file.
            let save rootId rootDate fileDate (text: string) =
                task {
                    let bytes = Text.Encoding.UTF8.GetBytes text
                    let sha = BranchServerTestHelpers.sha256Hex bytes
                    let file = FileVersion.CreateWithHashes path sha (BranchServerTestHelpers.blake3Hex bytes) String.Empty false (int64 bytes.Length)
                    file.CreatedAt <- fileDate
                    do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId bytes file
                    let child = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId "notes" file
                    let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "/" [ child ]
                    root.CreatedAt <- rootDate
                    do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ child; root ]
                    return root.Blake3Hash, (sha, fileDate)
                }

            let! older, olderPair = save olderId (Instant.FromUtc(2026, 1, 2, 0, 0)) (Instant.FromUtc(2026, 1, 1, 0, 0)) "older notes\n"
            let! newer, newerPair = save newerId (Instant.FromUtc(2026, 1, 4, 0, 0)) (Instant.FromUtc(2026, 1, 3, 0, 0)) "newer notes\n"

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)

                        for hash1, hash2 in [ older, newer; newer, older ] do
                            use writer = new DiffOutput()

                            let exitCode, output =
                                BranchServerTestHelpers.runGraceCommandWithWriter
                                    writer
                                    [|
                                        "diff"
                                        "blake3"
                                        "--owner-id"
                                        ownerId
                                        "--organization-id"
                                        organizationId
                                        "--repository-id"
                                        repositoryId
                                        "--blake3-hash-1"
                                        hash1
                                        "--blake3-hash-2"
                                        hash2
                                        "--output"
                                        "Json"
                                    |]

                            let summary = writer.Summary(output)
                            Assert.That(exitCode, Is.Zero, summary)

                            use json =
                                try
                                    Text.Json.JsonDocument.Parse(output)
                                with :? Text.Json.JsonException ->
                                    raise (AssertionException($"Invalid Diff JSON. {summary}"))

                            let diff = deserialize<DiffDto>(json.RootElement.GetProperty("ReturnValue").GetRawText())
                            let file = Seq.exactlyOne diff.FileDiffs
                            Assert.That(file.RelativePath, Is.EqualTo(path))

                            Assert.That(
                                [| (file.FileSha1, file.CreatedAt1); (file.FileSha2, file.CreatedAt2) |],
                                Is.EqualTo([| olderPair; newerPair |]),
                                summary
                            )
                    })
        }
