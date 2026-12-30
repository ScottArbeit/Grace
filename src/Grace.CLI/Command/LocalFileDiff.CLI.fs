namespace Grace.CLI.Command

open Grace.CLI.Common
open Grace.CLI.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Repository
open System
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

/// Compare two authorized immutable file descriptions in the order requested by the caller.
module internal LocalFileDiff =
    /// When the caller supplies both selectors, the resolved Branch must match both.
    type Side = { ReferenceId: Guid; BranchId: Guid; BranchName: string }

    let private cursorOption = Option<string>("--cursor", Description = "Continue a temporary JSON comparison with the same selectors.")
    let private pathOption = Option<string>("--path", Required = true, Description = "Repository-relative file path.")
    let private fromReference = Option<Guid>("--from-reference-id", Required = true, Description = "Exact old Reference ID.")
    let private toReference = Option<Guid>("--to-reference-id", Required = true, Description = "Exact new Reference ID.")
    let private fromId = Option<Guid>("--from-branch-id", Description = "Branch ID for the old Reference.")
    let private toId = Option<Guid>("--to-branch-id", Description = "Branch ID for the new Reference.")
    let private fromName = Option<string>("--from-branch-name", Description = "Branch name for the old Reference.")
    let private toName = Option<string>("--to-branch-name", Description = "Branch name for the new Reference.")

    /// Default only an omitted Branch. An empty Reference must never become a latest-Reference lookup.
    let selectors (parsed: ParseResult) currentBranch =
        let side (reference: Option<Guid>) (id: Option<Guid>) (name: Option<string>) =
            let referenceId = parsed.GetValue(reference)
            let branchName = if isNull (parsed.GetResult(name)) then "" else parsed.GetValue(name)

            let branchId =
                if not (isNull (parsed.GetResult(id))) then
                    let supplied = parsed.GetValue(id)

                    if supplied = Guid.Empty then
                        FileDiffPages.reject "A supplied Branch ID must not be empty."

                    supplied
                elif isNull (parsed.GetResult(name)) then
                    currentBranch
                else
                    Guid.Empty

            if referenceId = Guid.Empty then
                FileDiffPages.reject "Both Reference IDs must be nonempty."

            if not (isNull (parsed.GetResult(name))) && String.IsNullOrWhiteSpace branchName then
                FileDiffPages.reject "A supplied Branch name must not be empty."

            if branchId = Guid.Empty && branchName = "" then
                FileDiffPages.reject "Specify a Branch ID or name."

            { ReferenceId = referenceId; BranchId = branchId; BranchName = branchName }

        let path = normalizeFilePath (parsed.GetValue(pathOption))

        match WorkingDirectoryUpdateContracts.PreparedManifest.create [ WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory path ] with
        | Error _ -> FileDiffPages.reject "Specify a valid repository-relative file path."
        | Ok _ -> path, side fromReference fromId fromName, side toReference toId toName

    /// Check the server's resolved name even when the request was routed by ID.
    let matches repositoryId (side: Side) (read: ConnectReadDto) =
        read.ReferenceId = side.ReferenceId
        && read.ReferenceId <> Guid.Empty
        && read.Boundary.RepositoryId = repositoryId
        && read.Boundary.BranchId <> Guid.Empty
        && not (String.IsNullOrWhiteSpace read.Boundary.EventCursor)
        && (side.BranchId = Guid.Empty || side.BranchId = read.Boundary.BranchId)
        && (side.BranchName = ""
            || String.Equals(side.BranchName, read.BranchName, StringComparison.OrdinalIgnoreCase))

    /// Require an unambiguous exact path with both full hashes before deriving a cache path.
    let exactFile path (files: FileVersion seq) =
        match
            files
            |> Seq.filter (fun file -> file.RelativePath = path)
            |> Seq.truncate 2
            |> Seq.toList
        with
        | [ file ] when file.Size >= 0L ->
            let entry = WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(path, file.Sha256Hash, file.Blake3Hash)

            match WorkingDirectoryUpdateContracts.PreparedManifest.create [ entry ] with
            | Ok _ -> file
            | Error _ -> FileDiffPages.reject "Invalid file description."
        | _ -> FileDiffPages.reject "The exact file is unavailable at the selected Reference."

    /// Distinguish a refused selection from invalid input without exposing SDK diagnostics.
    exception private ReadFailed of GraceError

    /// Connect can materialize a Rebase's parent. Diff requires the Reference itself on the named Branch.
    let sameReference (read: ConnectReadDto) (reference: ReferenceDto) =
        reference.ReferenceId = read.ReferenceId
        && reference.RepositoryId = read.Boundary.RepositoryId
        && reference.BranchId = read.Boundary.BranchId
        && reference.DeletedAt.IsNone
        && reference.DirectoryId <> Guid.Empty
        && (read.Filtered || reference.DirectoryId = read.Boundary.DirectoryId)

    /// Route names through the standard Branch lookup and pin the resulting ID for the exact Reference read.
    let private selection (repo: RepositoryDto) correlationId (side: Side) (ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            let parameters =
                Parameters.Branch.GetReferenceMaterializationBoundaryParameters(
                    OwnerId = string repo.OwnerId,
                    OrganizationId = string repo.OrganizationId,
                    RepositoryId = string repo.RepositoryId,
                    BranchId = (if side.BranchId = Guid.Empty then "" else string side.BranchId),
                    BranchName = (if side.BranchId = Guid.Empty then side.BranchName else ""),
                    ReferenceId = string side.ReferenceId,
                    CorrelationId = correlationId
                )

            match! Grace.SDK.Branch.GetConnect parameters with
            | Error error -> return raise (ReadFailed error)
            | Ok result ->
                let read = result.ReturnValue

                if not (matches repo.RepositoryId side read) then
                    FileDiffPages.reject "The selected Repository, Branch and Reference must agree."

                ct.ThrowIfCancellationRequested()

                let request =
                    Parameters.Branch.GetReferenceParameters(
                        OwnerId = string repo.OwnerId,
                        OrganizationId = string repo.OrganizationId,
                        RepositoryId = string repo.RepositoryId,
                        BranchId = string read.Boundary.BranchId,
                        ReferenceId = string side.ReferenceId,
                        CorrelationId = correlationId
                    )

                match! Grace.SDK.Branch.GetReference request with
                | Error error -> return raise (ReadFailed error)
                | Ok value when sameReference read value.ReturnValue -> return read
                | Ok _ -> return raise (ReadFailed(GraceError.Create "Reference unavailable." correlationId))
        }

    /// Use only the permitted descriptions or the validated complete tree. Preserve the original manifest.
    let private resolve (repo: RepositoryDto) correlationId path side (ct: CancellationToken) =
        task {
            let! read = selection repo correlationId side ct

            if read.Filtered then
                if not (read.Files |> Array.exists (fun f -> f.RelativePath = path)) then
                    raise (ReadFailed(GraceError.Create "File unavailable." correlationId))

                return { side with BranchId = read.Boundary.BranchId }, exactFile path read.Files
            else
                ct.ThrowIfCancellationRequested()

                let request =
                    Parameters.DirectoryVersion.GetParameters(
                        OwnerId = string repo.OwnerId,
                        OrganizationId = string repo.OrganizationId,
                        RepositoryId = string repo.RepositoryId,
                        DirectoryVersionId = string read.Boundary.DirectoryId,
                        CorrelationId = correlationId
                    )

                match! Grace.SDK.DirectoryVersion.GetDirectoryVersionsRecursive request with
                | Error error -> return raise (ReadFailed error)
                | Ok tree ->
                    let nodes = tree.ReturnValue |> Seq.toArray

                    match Connect.createTargetStatus GraceStatus.Default read.Boundary nodes with
                    | Error _ -> return FileDiffPages.reject "The directory tree does not match the selected Reference."
                    | Ok _ ->
                        return
                            { side with BranchId = read.Boundary.BranchId }, (nodes |> Seq.collect (fun node -> node.DirectoryVersion.Files) |> exactFile path)
        }

    /// A large download may outlive a grant. Recheck both selections before displaying any content.
    let private recheck repo correlationId side (file: FileVersion) ct =
        task {
            let! read = selection repo correlationId side ct

            if read.Filtered then
                let current = exactFile file.RelativePath read.Files

                if
                    current.Size <> file.Size
                    || current.Sha256Hash <> file.Sha256Hash
                    || current.Blake3Hash <> file.Blake3Hash
                then
                    FileDiffPages.reject "The selected file is no longer available."
        }

    /// Verify the exact open stream that will be compared and rewind it before handing it to the reader.
    let verified (file: FileVersion) (stream: Stream) =
        task {
            stream.Position <- 0L
            let! sha, blake, size = Grace.Shared.Services.computeHashesAndSizeForFile stream
            stream.Position <- 0L
            return size = file.Size && sha = file.Sha256Hash && blake = file.Blake3Hash
        }

    /// Never repair the cache or fall back to a working file. Keep each download private to this invocation.
    let private openInput repo correlationId referenceId (file: FileVersion) (ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            let! cached =
                task {
                    try
                        let input = File.Open(getLocalObjectCachePathForFileVersion file, FileMode.Open, FileAccess.Read, FileShare.Read)
                        let mutable keep = false

                        try
                            if input.Length = file.Size then
                                let! valid = verified file input
                                keep <- valid

                            return if keep then Some input else None
                        finally
                            if not keep then
                                input.Dispose()
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> return None
                }

            match cached with
            | Some input -> return input
            | None ->
                ct.ThrowIfCancellationRequested()
                let path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())
                let staging = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose)

                try
                    let fail error = raise (ReadFailed error)
                    do! Connect.downloadSelectedFile repo referenceId file correlationId fail staging ct
                    ct.ThrowIfCancellationRequested()
                    let! valid = verified file staging

                    if not valid then
                        FileDiffPages.reject "Downloaded content failed length or hash verification."

                    return staging
                with ex ->
                    staging.Dispose()
                    return raise ex
        }

    /// Retain Grace's whitespace, case, word-level comparisons and overlapping context sections.
    let smallDiff (before: FileVersion) (after: FileVersion) left right =
        task {
            let! detail = Grace.Shared.Diff.diffTwoFiles left right

            return
                FileDiff.Create
                    before.RelativePath
                    before.Sha256Hash
                    before.CreatedAt
                    after.Sha256Hash
                    after.CreatedAt
                    false
                    detail.InlineDiff
                    detail.SideBySideOld
                    detail.SideBySideNew
        }

    /// Offset counts UTF-16 code units from the start of the one-based line. Keep terminators separate.
    type Fragment = { Line: int64; Offset: int64; Text: string; Ending: string }

    /// Decode continuously, stopping before a surrogate pair that would cross the fragment boundary.
    let private fragments (reader: TextReader) (ct: CancellationToken) =
        seq {
            let mutable line = 1L
            let mutable offset = 0L
            let buffer = StringBuilder(4096)

            while reader.Peek() <> -1 do
                ct.ThrowIfCancellationRequested()
                buffer.Clear() |> ignore
                let mutable reading = true

                while reading && buffer.Length < 4096 do
                    let next = reader.Peek()

                    if
                        next = -1
                        || next = 10
                        || next = 13
                        || (buffer.Length = 4095 && Char.IsHighSurrogate(char next))
                    then
                        reading <- false
                    else
                        buffer.Append(char (reader.Read())) |> ignore

                let ending =
                    match reader.Peek() with
                    | 13 ->
                        reader.Read() |> ignore

                        if reader.Peek() = 10 then
                            reader.Read() |> ignore
                            "\r\n"
                        else
                            "\r"
                    | 10 ->
                        reader.Read() |> ignore
                        "\n"
                    | _ -> ""

                yield { Line = line; Offset = offset; Text = buffer.ToString(); Ending = ending }

                if ending = "" then
                    offset <- offset + int64 buffer.Length
                else
                    line <- line + 1L
                    offset <- 0L
        }

    /// Compare content independently of the absolute positions on each side.
    let private equalPart a b = a.Text = b.Text && a.Ending = b.Ending && a.Offset = b.Offset

    /// Consume the common prefix, then seek a matching suffix within sixteen fragments on either side.
    /// Keep the first nearest anchor, preferring an old-side deletion on ties. Never seek or split a line to realign.
    let private middle (left: seq<Fragment>) (right: seq<Fragment>) (ct: CancellationToken) =
        seq {
            use oldParts = left.GetEnumerator()
            use newParts = right.GetEnumerator()
            let oldQueue = Collections.Generic.Queue<Fragment>()
            let newQueue = Collections.Generic.Queue<Fragment>()

            let fill (queue: Collections.Generic.Queue<Fragment>) (parts: Collections.Generic.IEnumerator<Fragment>) count =
                while queue.Count < count && parts.MoveNext() do
                    queue.Enqueue parts.Current

            let mutable running = true

            while running do
                ct.ThrowIfCancellationRequested()
                fill oldQueue oldParts 1
                fill newQueue newParts 1

                if oldQueue.Count = 0 && newQueue.Count = 0 then
                    running <- false
                elif oldQueue.Count = 0 then
                    yield None, Some(newQueue.Dequeue())
                elif newQueue.Count = 0 then
                    yield Some(oldQueue.Dequeue()), None
                else
                    let a, b = oldQueue.Peek(), newQueue.Peek()

                    if a.Offset > 0L && b.Offset = 0L then
                        yield Some(oldQueue.Dequeue()), None
                    elif b.Offset > 0L && a.Offset = 0L then
                        yield None, Some(newQueue.Dequeue())
                    elif equalPart a b || a.Offset > 0L then
                        yield Some(oldQueue.Dequeue()), Some(newQueue.Dequeue())
                    else
                        fill oldQueue oldParts 17
                        fill newQueue newParts 17

                        let distance target queue =
                            queue
                            |> Seq.tryFindIndex (equalPart target)
                            |> Option.defaultValue Int32.MaxValue

                        let deleted, inserted = distance b oldQueue, distance a newQueue

                        if deleted <= 16 && deleted <= inserted then
                            for _ in 1..deleted do
                                yield Some(oldQueue.Dequeue()), None
                        elif inserted <= 16 then
                            for _ in 1..inserted do
                                yield None, Some(newQueue.Dequeue())
                        else
                            yield Some(oldQueue.Dequeue()), Some(newQueue.Dequeue())
        }

    /// Forward-only comparison for non-seekable test readers.
    let pages left right ct = middle (fragments left ct) (fragments right ct) ct |> Seq.chunkBySize 8

    /// Match StreamReader BOM detection but reject malformed input instead of substituting replacement characters.
    let private strictReader (stream: Stream) =
        let prefix = Array.zeroCreate<byte> 4
        let count = stream.ReadAtLeast(prefix.AsSpan(), 4, false)

        let encoding, skip =
            match prefix with
            | [| 0xffuy; 0xfeuy; 0uy; 0uy |] when count = 4 -> UTF32Encoding(false, false, true) :> Encoding, 4
            | [| 0uy; 0uy; 0xfeuy; 0xffuy |] -> UTF32Encoding(true, false, true) :> Encoding, 4
            | [| 0xffuy; 0xfeuy; _; _ |] -> UnicodeEncoding(false, false, true) :> Encoding, 2
            | [| 0xfeuy; 0xffuy; _; _ |] -> UnicodeEncoding(true, false, true) :> Encoding, 2
            | [| 0xefuy; 0xbbuy; 0xbfuy; _ |] -> UTF8Encoding(false, true) :> Encoding, 3
            | _ -> UTF8Encoding(false, true) :> Encoding, 0

        stream.Position <- int64 skip
        new StreamReader(stream, encoding, false, 4096, true)

    /// Rewind only verified handles. Every pass uses the same decoder and fragment boundaries.
    let private scan (stream: Stream) ct =
        seq {
            stream.Position <- 0L
            use reader = strictReader stream
            yield! fragments reader ct
        }

    /// Count fragments and reserve complete common leading lines, then align the ends by fragment count.
    /// A suffix can begin only at a line boundary on both sides, even for multi-page lines.
    let aligned (left: Stream) (right: Stream) (ct: CancellationToken) =
        seq {
            let oldParts, newParts = scan left ct, scan right ct
            let mutable oldCount, newCount, prefix = 0L, 0L, 0L
            let mutable matching = true
            use a = oldParts.GetEnumerator()
            use b = newParts.GetEnumerator()
            let mutable more = true

            while more do
                let x, y = a.MoveNext(), b.MoveNext()
                more <- x || y

                if x then
                    oldCount <- oldCount + 1L

                if y then
                    newCount <- newCount + 1L

                if matching && x && y && equalPart a.Current b.Current then
                    if a.Current.Ending <> "" then
                        prefix <- oldCount
                else
                    matching <- false

            if matching then
                prefix <- oldCount

            let shared = min oldCount newCount - prefix
            let mutable suffix = 0L

            let advance (items: Collections.Generic.IEnumerator<Fragment>) count =
                for _ in 1L .. count do
                    if not (items.MoveNext()) then
                        FileDiffPages.reject "Input changed during comparison."

            if shared > 0L then
                use x = oldParts.GetEnumerator()
                use y = newParts.GetEnumerator()
                advance x (oldCount - shared)
                advance y (newCount - shared)

                for remaining in shared .. -1L .. 1L do
                    advance x 1L
                    advance y 1L

                    if not (equalPart x.Current y.Current) then
                        suffix <- 0L
                    elif suffix = 0L && x.Current.Offset = 0L then
                        suffix <- remaining

            use oldRows = oldParts.GetEnumerator()
            use newRows = newParts.GetEnumerator()

            let paired count =
                seq {
                    for _ in 1L .. count do
                        advance oldRows 1L
                        advance newRows 1L
                        yield Some oldRows.Current, Some newRows.Current
                }

            let take (rows: Collections.Generic.IEnumerator<Fragment>) count =
                seq {
                    for _ in 1L .. count do
                        advance rows 1L
                        yield rows.Current
                }

            yield! paired prefix
            yield! middle (take oldRows (oldCount - prefix - suffix)) (take newRows (newCount - prefix - suffix)) ct
            yield! paired suffix
        }
        |> Seq.chunkBySize 8

    // Provisional local work limits, independent of storage representation and compressed size.
    let private maxDiffPlexBytes = 256L * 1024L

    let private ordinalAlgorithm =
        "Common prefix and suffix (16-fragment middle lookahead, deterministic ordinal fallback, exact whitespace and endings, BOM ignored, UTF-16 offsets)"

    let private smallAlgorithm = "DiffPlex (case sensitive, surrounding whitespace ignored, line endings normalized, BOM ignored)"

    /// Bound both line and word work before entering the non-cancellable DiffPlex builders.
    let private manageable (input: Stream) ct =
        if input.Length > maxDiffPlexBytes then
            false
        else
            use reader = strictReader input

            let fits =
                fragments reader ct
                |> Seq.indexed
                |> Seq.forall (fun (index, part) -> index < 4096 && part.Offset = 0L)

            input.Position <- 0L
            fits

    /// Use the existing FileDiff result and keep immutable selection details in the Grace envelope.
    let private resultFor algorithm (oldSide: Side) (newSide: Side) (before: FileVersion) (after: FileVersion) detail correlationId =
        let result = GraceReturnValue.Create detail correlationId
        result.enhance ("Algorithm", algorithm) |> ignore
        result.enhance ("FromBranchId", oldSide.BranchId) |> ignore
        result.enhance ("ToBranchId", newSide.BranchId) |> ignore

        result.enhance ("BytesDiffer", before.Sha256Hash <> after.Sha256Hash || before.Blake3Hash <> after.Blake3Hash)
        |> ignore

        result.enhance ("FromReferenceId", oldSide.ReferenceId) |> ignore
        result.enhance ("ToReferenceId", newSide.ReferenceId) |> ignore
        result.enhance ("FromBlake3Hash", before.Blake3Hash) |> ignore
        result.enhance ("ToBlake3Hash", after.Blake3Hash) |> ignore
        result

    /// Explain byte-only changes even when the selected comparison produces no changed lines.
    let private summary bytesDiffer =
        if bytesDiffer then
            "Bytes differ but the comparison found no line changes. Check encoding, BOM, whitespace and line endings."
        else
            "No differences found."

    /// Buffer terminal writes and show both positions when a suffix moves.
    let private printPages escape bytesDiffer (left: Stream) (right: Stream) ct =
        let buffer = stringBuilderPool.Get()

        use lease =
            { new IDisposable with
                member _.Dispose() = stringBuilderPool.Return buffer
            }

        let flush () =
            Console.Out.Write(buffer.ToString())
            buffer.Clear() |> ignore

        let write (marker: string) (part: Fragment) =
            let ending =
                match part.Ending with
                | "\r\n" -> "CRLF"
                | "\n" -> "LF"
                | "\r" -> "CR"
                | _ -> ""

            buffer.AppendLine($"{marker} {part.Line}+{part.Offset} [{ending}] {escape part.Text}")
            |> ignore

            if buffer.Length >= 65536 then
                flush ()

        let mutable changed = false

        for page in aligned left right ct do
            for oldPart, newPart in page do
                match oldPart, newPart with
                | Some a, Some b when equalPart a b ->
                    // Still decode both verified streams, but omit context for identical files.
                    if bytesDiffer then
                        write $"= old {a.Line} new" b
                | _ ->
                    changed <- true
                    oldPart |> Option.iter (write "-")
                    newPart |> Option.iter (write "+")

        if not changed then
            buffer.AppendLine(summary bytesDiffer) |> ignore

        flush ()

    /// Inline positions count new lines. Re-anchor each section to handle skipped and repeated context.
    let private printSmall escape bytesDiffer (detail: FileDiff) =
        let buffer = stringBuilderPool.Get()

        use lease =
            { new IDisposable with
                member _.Dispose() = stringBuilderPool.Return buffer
            }

        if detail.InlineDiff.Count = 0 then
            buffer.AppendLine(summary bytesDiffer) |> ignore

        let mutable oldLine, newLine = 1L, 1L

        for section in detail.InlineDiff do
            buffer.AppendLine("-------") |> ignore

            match section |> Array.tryFind (fun row -> row.Position.HasValue) with
            | Some anchor ->
                let start = int64 anchor.Position.Value
                oldLine <- oldLine + start - newLine
                newLine <- start
            | None -> ()

            for row in section do
                let text = escape row.Text

                match row.Type with
                | DiffPlex.DiffBuilder.Model.ChangeType.Deleted ->
                    buffer.AppendLine($"Deleted {oldLine}: {text}") |> ignore
                    oldLine <- oldLine + 1L
                | DiffPlex.DiffBuilder.Model.ChangeType.Inserted ->
                    buffer.AppendLine($"Inserted {newLine}: {text}") |> ignore
                    newLine <- newLine + 1L
                | _ ->
                    buffer.AppendLine($"Unchanged old {oldLine} new {newLine}: {text}") |> ignore
                    oldLine <- oldLine + 1L
                    newLine <- newLine + 1L

        Console.Out.Write(buffer.ToString())

    /// Preserve the existing pane fields for DiffPlex. Large results carry one fragment page instead.
    type Comparison =
        {
            RelativePath: string
            FileSha1: string
            FileSha2: string
            CreatedAt1: NodaTime.Instant
            CreatedAt2: NodaTime.Instant
            IsBinary: bool
            InlineDiff: Collections.Generic.List<DiffPlex.DiffBuilder.Model.DiffPiece array>
            SideBySideOld: Collections.Generic.List<DiffPlex.DiffBuilder.Model.DiffPiece array>
            SideBySideNew: Collections.Generic.List<DiffPlex.DiffBuilder.Model.DiffPiece array>
            Page: FileDiffPages.Page option
        }

    /// Hash a length-delimited description of the exact comparison, independent of selector spelling.
    let private binding (repo: RepositoryDto) (oldSide: Side) (newSide: Side) (before: FileVersion) (after: FileVersion) =
        [|
            "1625-v2"
            ordinalAlgorithm
            "Json"
            string repo.OwnerId
            string repo.OrganizationId
            string repo.RepositoryId
            string oldSide.BranchId
            string oldSide.ReferenceId
            before.RelativePath
            before.Sha256Hash
            before.Blake3Hash
            string newSide.BranchId
            string newSide.ReferenceId
            after.RelativePath
            after.Sha256Hash
            after.Blake3Hash
        |]
        |> fun fields -> System.Text.Json.JsonSerializer.SerializeToUtf8Bytes fields
        |> fun bytes -> System.Security.Cryptography.SHA256.HashData bytes

    /// A second decoder over the same verified handle can replay a line whose last fragment differs.
    /// Only switch positions when the decoder refills, never reopen a cache path.
    let private replay (stream: Stream) ct =
        let mutable position = 0L

        { new Stream() with
            member _.CanRead = true
            member _.CanSeek = true
            member _.CanWrite = false
            member _.Length = stream.Length

            member _.Position
                with get () = position
                and set value = position <- value

            member _.Read(buffer, offset, count) =
                let saved = stream.Position

                try
                    stream.Position <- position
                    let n = stream.Read(buffer, offset, count)
                    position <- position + int64 n
                    n
                finally
                    stream.Position <- saved

            member _.Flush() = ()
            member _.Seek(_, _) = raise (NotSupportedException())
            member _.SetLength _ = raise (NotSupportedException())
            member _.Write(_, _, _) = raise (NotSupportedException())
        }
        |> fun source -> (scan source ct).GetEnumerator()

    /// Compare complete logical lines before omitting their text. A changed line retains every fragment.
    let private rangeRows left right ct =
        seq {
            use old = replay left ct
            use fresh = replay right ct
            use rows = (aligned left right ct |> Seq.concat).GetEnumerator()
            let mutable more = rows.MoveNext()
            let mutable startOld, startNew, count = 0L, 0L, 0L
            let range () = box {| Unchanged = {| OldStart = startOld; NewStart = startNew; Count = count |} |}

            let consume (items: Collections.Generic.IEnumerator<Fragment>) =
                if not (items.MoveNext()) then
                    FileDiffPages.reject "File comparison input changed."

                let f = items.Current
                box {| Line = f.Line; Offset = f.Offset; Text = f.Text; Ending = f.Ending |}

            while more do
                let a, b = rows.Current
                let mutable same = true
                let mutable oldCount, newCount = 0L, 0L
                let mutable reading = true

                while reading do
                    let x, y = rows.Current

                    if x.IsSome then
                        oldCount <- oldCount + 1L

                    if y.IsSome then
                        newCount <- newCount + 1L

                    match x, y with
                    | Some l, Some r when equalPart l r -> ()
                    | _ -> same <- false

                    more <- rows.MoveNext()

                    if more then
                        let nextOld, nextNew = rows.Current

                        reading <-
                            Option.exists (fun f -> f.Offset > 0L) nextOld
                            || Option.exists (fun f -> f.Offset > 0L) nextNew
                    else
                        reading <- false

                if same then
                    if count = 0L then
                        startOld <- a.Value.Line
                        startNew <- b.Value.Line

                    count <- count + 1L

                    for _ in 1L .. oldCount do
                        if not (old.MoveNext() && fresh.MoveNext()) then
                            FileDiffPages.reject "File comparison input changed."
                else
                    if count > 0L then
                        yield range ()
                        count <- 0L

                    for i in 1L .. max oldCount newCount do
                        let l = if i <= oldCount then consume old else null
                        let r = if i <= newCount then consume fresh else null
                        yield box {| Old = l; New = r |}

            if count > 0L then
                yield range ()
        }

    /// Pack short rows together to avoid a new authorization round trip every eight lines.
    /// Each input is a compact JSON array. Copy whole elements only, without splitting UTF-8.
    let private packPages (chunks: seq<byte[]>) =
        seq {
            use buffer = new MemoryStream()

            let finish () =
                buffer.WriteByte(byte ']')
                let page = buffer.ToArray()
                buffer.SetLength 0L
                page

            for chunk in chunks do
                if buffer.Length > 0L && buffer.Length + int64 chunk.Length > 131072L then
                    yield finish ()

                buffer.WriteByte(if buffer.Length = 0L then byte '[' else byte ',')
                buffer.Write(chunk, 1, chunk.Length - 2)

            if buffer.Length > 0L then
                yield finish ()
        }

    /// Resolve both versions before touching either cache entry. No working copy participates in this command.
    type private Handler(store: FileDiffPages.Store, escape: string -> string) =
        inherit AsynchronousCommandLineAction()

        /// Publish only after both streams have passed verification.
        override _.InvokeAsync(parsed: ParseResult, ct: CancellationToken) : Task<int> =
            task {
                let correlationId = getCorrelationId parsed
                let fail message = renderOutput parsed (Error(GraceError.Create message correlationId))

                try
                    let resume = not (isNull (parsed.GetResult cursorOption))
                    // Sweep on every invocation, deferring storage errors until we know pages are required.
                    let storage =
                        try
                            FileDiffPages.prepare store
                            Ok()
                        with
                        | :? IOException
                        | :? UnauthorizedAccessException
                        | :? InvalidOperationException as error -> Error error

                    let requireStorage () =
                        match storage with
                        | Ok() -> ()
                        | Error error -> raise error

                    if resume then
                        requireStorage ()

                    let config = Current()
                    let path, oldSide, newSide = selectors parsed config.BranchId

                    if config.RepositoryId = Guid.Empty then
                        FileDiffPages.reject "Select a Repository before comparing files."

                    let repo =
                        { RepositoryDto.Default with
                            OwnerId = config.OwnerId
                            OrganizationId = config.OrganizationId
                            RepositoryId = config.RepositoryId
                            RepositoryName = config.RepositoryName
                        }

                    // Re-resolve both selections on every retry. A failed read grants no page and does not consume the cursor.
                    let! oldSide, before = resolve repo correlationId path oldSide ct
                    let! newSide, after = resolve repo correlationId path newSide ct

                    if before.IsBinary || after.IsBinary then
                        FileDiffPages.reject "Both selected versions must be text files."

                    let key = binding repo oldSide newSide before after

                    let comparison (detail: FileDiff option) page =
                        {
                            RelativePath = path
                            FileSha1 = before.Sha256Hash
                            FileSha2 = after.Sha256Hash
                            CreatedAt1 = before.CreatedAt
                            CreatedAt2 = after.CreatedAt
                            IsBinary = false
                            InlineDiff = detail |> Option.map (fun d -> d.InlineDiff) |> Option.defaultWith ResizeArray
                            SideBySideOld =
                                detail
                                |> Option.map (fun d -> d.SideBySideOld)
                                |> Option.defaultWith ResizeArray
                            SideBySideNew =
                                detail
                                |> Option.map (fun d -> d.SideBySideNew)
                                |> Option.defaultWith ResizeArray
                            Page = page
                        }

                    let publish cursor =
                        task {
                            ct.ThrowIfCancellationRequested()

                            return
                                FileDiffPages.read store key cursor (fun page ->
                                    let result = resultFor ordinalAlgorithm oldSide newSide before after (comparison None (Some page)) correlationId
                                    renderOutput parsed (Ok result))
                        }

                    if resume then
                        if not (json parsed) || hasSelect parsed then
                            FileDiffPages.reject "A cursor requires JSON output without --select."

                        return! publish (parsed.GetValue cursorOption)
                    else
                        if json parsed && max before.Size after.Size > maxDiffPlexBytes then
                            requireStorage ()

                        use! left = openInput repo correlationId oldSide.ReferenceId before ct
                        use! right = openInput repo correlationId newSide.ReferenceId after ct

                        let verifyAccess () =
                            task {
                                do! recheck repo correlationId oldSide before ct
                                do! recheck repo correlationId newSide after ct
                            }

                        ct.ThrowIfCancellationRequested()

                        let bytesDiffer = before.Sha256Hash <> after.Sha256Hash || before.Blake3Hash <> after.Blake3Hash

                        let heading algorithm =
                            Console.Out.WriteLine(
                                $"{escape path} | {algorithm} | old {oldSide.ReferenceId} on {oldSide.BranchId} | new {newSide.ReferenceId} on {newSide.BranchId}"
                            )

                        if manageable left ct && manageable right ct then
                            let! detail = smallDiff before after left right
                            do! verifyAccess ()
                            ct.ThrowIfCancellationRequested()
                            let result = resultFor smallAlgorithm oldSide newSide before after (comparison (Some detail) None) correlationId

                            if not (json parsed || silent parsed) then
                                heading smallAlgorithm
                                printSmall escape bytesDiffer detail

                            return renderOutput parsed (Ok result)
                        elif json parsed then
                            if hasSelect parsed then
                                FileDiffPages.reject "Use --output Json without --select to retain the continuation cursor."

                            let records =
                                rangeRows left right ct
                                |> Seq.chunkBySize 8
                                |> Seq.map (fun rows -> System.Text.Json.JsonSerializer.SerializeToUtf8Bytes rows)
                                |> packPages

                            let cursor = FileDiffPages.create store key records ct

                            try
                                do! verifyAccess ()
                                let! status = publish cursor

                                if status <> 0 then
                                    FileDiffPages.discard store cursor

                                return status
                            with ex ->
                                FileDiffPages.discard store cursor
                                return raise ex
                        else
                            do! verifyAccess ()

                            if not (silent parsed) then
                                heading ordinalAlgorithm
                                printPages escape bytesDiffer left right ct
                            else
                                aligned left right ct |> Seq.iter ignore

                            let result = resultFor ordinalAlgorithm oldSide newSide before after () correlationId
                            return renderOutput parsed (Ok result)
                with
                | :? DecoderFallbackException -> return fail "Could not decode the selected text. Expected UTF-8 or BOM-marked UTF-16 or UTF-32."
                | ReadFailed _ -> return fail "The selected file could not be retrieved. Check access and retry."
                | :? OperationCanceledException -> return fail "File comparison cancelled."
                | :? InvalidOperationException as ex when ex.Data.Contains("Grace.LocalFileDiff") -> return fail ex.Message
                | :? IOException
                | :? UnauthorizedAccessException -> return fail "Cannot read or stage the file comparison. Check local storage permissions and free space."
                | _ -> return fail "Could not retrieve or compare the selected file versions."
            }

    /// Register only the immutable selectors, independent of the working-tree Diff handlers.
    let buildWith store escape =
        let command = Command("file", Description = "Compare one text file at two exact References without creating a Save.")
        command.Options.Add(pathOption)
        command.Options.Add(fromReference)
        command.Options.Add(toReference)
        command.Options.Add(fromId)
        command.Options.Add(toId)
        command.Options.Add(fromName)
        command.Options.Add(toName)
        command.Options.Add(cursorOption)
        command.Action <- Handler(store, escape)
        command

    /// Use the current user's private local result directory only when pages are needed.
    let build escape = buildWith FileDiffPages.defaults escape
