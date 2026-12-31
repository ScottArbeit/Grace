namespace Grace.CLI.Command

open System
open System.IO
open System.Text
open System.Text.Json
open System.Security.Cryptography
open System.Threading

/// Private, short-lived single-file comparison results. No result grants access to a Reference.
module internal FileDiffPages =
    /// Caps include record framing and the ownership header.
    type Store = { ApplicationData: unit -> string; Clock: unit -> DateTime; PerResult: int64; Aggregate: int64 }
    /// Rows preserve explicit null sides, zero offsets and original line endings.
    type Page = { Rows: JsonElement; NextCursor: string; Complete: bool }

    let defaults =
        {
            ApplicationData = fun () -> Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)
            Clock = fun () -> DateTime.UtcNow
            PerResult = 512L * 1024L * 1024L
            Aggregate = 1024L * 1024L * 1024L
        }

    let private legacy = Encoding.ASCII.GetBytes("GraceFileDiff1625v1")
    let private magic = Encoding.ASCII.GetBytes("GraceFileDiff1625v2")
    let private header = int64 (magic.Length + 16 + 16 + 32 + 8)
    let private limit = 420000

    /// Only locally authored messages can be printed as diagnostics.
    let reject (message: string) =
        let error = InvalidOperationException(message)
        error.Data["Grace.LocalFileDiff"] <- true
        raise error

    /// Keep untrusted paths, cursors and file contents out of diagnostics.
    let private refuse () = reject "File comparison result unavailable, expired or mismatched. Start a new comparison."

    /// Only an owned, non-linked file under the private directory can be swept or opened.
    let private safe (info: FileSystemInfo) =
        if
            (info.Exists && info.Attributes.HasFlag FileAttributes.ReparsePoint)
            || not (isNull info.LinkTarget)
        then
            reject "Private comparison storage cannot use a linked Grace directory or file."

    /// Cleanup must never replace the original failure or invalidate output already written.
    let private bestEffort cleanup =
        try
            cleanup ()
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? InvalidOperationException -> ()

    /// Unix file locks report EWOULDBLOCK, whose value differs between Linux and macOS.
    let private busy (error: IOException) =
        let code = error.HResult &&& 65535

        code = 32
        || (OperatingSystem.IsMacOS() && code = 35)
        || (OperatingSystem.IsLinux() && code = 11)

    /// Bound contention without holding the gate while computing a comparison or writing stdout.
    let private locked store work =
        let parent =
            try
                store.ApplicationData()
            with _ ->
                reject "Private local comparison storage is unavailable."

        if String.IsNullOrWhiteSpace parent || not (Path.IsPathFullyQualified parent) then
            reject "Private local comparison storage is unavailable."

        let root, gate =
            try
                // The OS may redirect the profile. Only Grace-owned components must be link-free.
                let child path name =
                    let directory = Path.Combine(path, name)
                    safe (DirectoryInfo directory)
                    directory

                let root = List.fold child parent [ "Grace"; "Temporary"; "file-diff-1625" ]
                let gatePath = Path.Combine(root, ".lock")

                if OperatingSystem.IsWindows() then
                    Directory.CreateDirectory root |> ignore
                else
                    Directory.CreateDirectory(root, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                    |> ignore

                safe (FileInfo gatePath)
                let timer = Diagnostics.Stopwatch.StartNew()

                let rec acquire () =
                    try
                        File.Open(gatePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)
                    with :? IOException as ex when busy ex ->
                        if timer.ElapsedMilliseconds >= 1500L then
                            reject "Temporary comparison storage is busy. Retry shortly."

                        Thread.Sleep 25
                        acquire ()

                root, acquire ()
            with
            | :? UnauthorizedAccessException
            | :? IOException -> reject "Cannot open private comparison storage. Check local permissions and free space."

        use lease = gate
        work root

    /// A live producer owns its pending file exclusively. A crash releases that handle, so the next sweep can remove it.
    let private sweep store root =
        let mutable used = 0L
        // Limit deletions under the gate. Any deferred orphan still counts against the aggregate.
        let mutable reclaimed = 0

        for file in DirectoryInfo(root).EnumerateFiles() do
            match Guid.TryParseExact(Path.GetFileNameWithoutExtension file.Name, "N") with
            | true, id when
                (file.Extension = ".gdiff" || file.Extension = ".pending")
                && not (file.Attributes.HasFlag FileAttributes.ReparsePoint)
                ->
                let pending = file.Extension = ".pending"

                let remove =
                    try
                        use reader = new BinaryReader(file.OpenRead())

                        if file.Length < int64 (magic.Length + 16) then
                            false
                        else
                            let tag = reader.ReadBytes magic.Length

                            if (tag = magic || tag = legacy) && Guid(reader.ReadBytes 16) = id then
                                if pending && reclaimed < 32 then
                                    reclaimed <- reclaimed + 1
                                    true
                                elif
                                    not pending
                                    && file.Length >= header - 8L
                                    && reader.ReadInt64() <= (store.Clock()).Ticks
                                then
                                    true
                                else
                                    used <- used + file.Length
                                    false
                            else
                                false
                    with :? IOException when pending ->
                        used <- used + store.PerResult
                        false

                if remove then
                    file.Delete()
            | _ -> ()

        used

    /// Sweep before every invocation, including comparisons that will produce no stored pages.
    let prepare store = locked store (sweep store >> ignore)

    /// Bind the random record token to the exact offset and owned file.
    let private cursor (id: Guid) offset (token: Guid) = $"{id:N}.{offset}.{token:N}"

    /// Reserve at most one result under the gate. Never publish partial content.
    let create store (binding: byte[]) (records: seq<byte[]>) (ct: CancellationToken) =
        let id = Guid.NewGuid()
        let pending = $"{id:N}.pending"

        let check budget size =
            if size > budget then
                reject "Temporary file comparison storage limit exceeded."

        let path, budget, stream =
            locked store (fun root ->
                let budget = min store.PerResult (store.Aggregate - sweep store root)
                check budget header
                let path = Path.Combine(root, pending)
                let stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                try
                    use writer = new BinaryWriter(stream, Encoding.UTF8, true)
                    let now = store.Clock()
                    writer.Write magic
                    writer.Write(id.ToByteArray())
                    writer.Write(now.AddMinutes(30.).Ticks)
                    writer.Write(now.AddHours(24.).Ticks)
                    writer.Write binding
                    writer.Write 0L
                    writer.Flush()
                    path, budget, stream
                with ex ->
                    bestEffort stream.Dispose
                    bestEffort (fun () -> File.Delete path)
                    raise ex)

        try
            use writer = new BinaryWriter(stream)
            let mutable first = ""

            for bytes in records do
                ct.ThrowIfCancellationRequested()

                if bytes.Length > limit then
                    refuse ()

                check budget (stream.Position + 52L + int64 bytes.Length)
                let token = Guid.NewGuid()

                if first = "" then
                    first <- cursor id stream.Position token

                writer.Write(token.ToByteArray())
                writer.Write bytes.Length
                writer.Write(SHA256.HashData bytes)
                writer.Write bytes

            if first = "" then
                refuse ()

            let length = stream.Position
            stream.Position <- header - 8L
            writer.Write length
            writer.Flush()
            ct.ThrowIfCancellationRequested()

            locked store (fun root ->
                writer.Dispose()
                File.Move(path, Path.Combine(root, $"{id:N}.gdiff")))

            first
        with ex ->
            bestEffort stream.Dispose
            // If another sweep already reclaimed the closed reservation there is nothing left to remove.
            bestEffort (fun () -> prepare store)
            raise ex

    /// Check the exact cursor token even for deletion. A filename alone never authorizes cleanup.
    let private access store (value: string) work =
        locked store (fun root ->
            match value.Split('.') with
            | [| key; position; nonce |] ->
                match Guid.TryParseExact(key, "N"), Int64.TryParse position, Guid.TryParseExact(nonce, "N") with
                | (true, id), (true, offset), (true, token) when offset >= header && value = cursor id offset token ->
                    let path = Path.Combine(root, $"{id:N}.gdiff")
                    safe (FileInfo path)

                    if not (File.Exists path) then
                        refuse ()

                    use stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    use reader = new BinaryReader(stream)

                    if reader.ReadBytes(magic.Length) <> magic || Guid(reader.ReadBytes 16) <> id then
                        refuse ()

                    let expiry, maximum = reader.ReadInt64(), reader.ReadInt64()
                    let key = reader.ReadBytes 32

                    if reader.ReadInt64() <> stream.Length || offset > stream.Length - 52L then
                        refuse ()

                    stream.Position <- offset

                    if Guid(reader.ReadBytes 16) <> token then
                        refuse ()

                    let remove () =
                        reader.Dispose()
                        File.Delete path

                    work id reader key expiry maximum remove
                | _ -> refuse ()
            | _ -> refuse ())

    /// Remove an unpublished result without masking the initial failure.
    let discard store value = bestEffort (fun () -> access store value (fun _ _ _ _ _ remove -> remove ()))

    /// Copy one bounded record under the gate, render outside it, then renew only a successful page.
    let read store (binding: byte[]) value render =
        let bytes, next =
            access store value (fun id reader key expiry maximum remove ->
                if key <> binding then
                    refuse ()

                if (store.Clock()).Ticks >= min expiry maximum then
                    remove ()
                    refuse ()

                let length = reader.ReadInt32()

                if length < 1 || length > limit then
                    refuse ()

                let hash = reader.ReadBytes 32
                let bytes = reader.ReadBytes length

                if bytes.Length <> length || SHA256.HashData bytes <> hash then
                    refuse ()

                let position = reader.BaseStream.Position

                let next =
                    if position = reader.BaseStream.Length then
                        ""
                    else
                        cursor id position (Guid(reader.ReadBytes 16))

                bytes, next)

        use document = JsonDocument.Parse(ReadOnlyMemory<byte>(bytes))
        let code = render { Rows = document.RootElement.Clone(); NextCursor = next; Complete = next = "" }

        if code = 0 then
            // Output is already committed. Never append a second JSON document if concurrent cleanup won.
            bestEffort (fun () ->
                access store value (fun _ reader key expiry maximum remove ->
                    let now = store.Clock()

                    if key = binding then
                        if next = "" || now.Ticks >= min expiry maximum then
                            remove ()
                        else
                            reader.BaseStream.Position <- int64 (magic.Length + 16)
                            use writer = new BinaryWriter(reader.BaseStream, Encoding.UTF8, true)
                            writer.Write(min maximum (max expiry (now.AddMinutes(30.).Ticks)))))

        code
