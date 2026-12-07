namespace Grace.CLI.Command

open Grace.Shared
open Microsoft.Win32.SafeHandles
open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open Grace.Shared.Client.Configuration
open Grace.CLI.LibraryOperation

/// Calls the two Win32 file functions .NET doesn't expose: opening a file with delete access, and deleting a file
/// through a handle already open on it.
module internal LibraryWin32 =

    [<Literal>]
    let GenericRead = 0x80000000u

    [<Literal>]
    let DeleteAccess = 0x00010000u

    [<Literal>]
    let OpenExisting = 3u

    [<Literal>]
    let SequentialScan = 0x08000000u

    /// Opens a symbolic link or other reparse point itself instead of the file it points to.
    [<Literal>]
    let OpenReparsePoint = 0x00200000u

    /// FILE_LIST_DIRECTORY: read access to a folder, which counts for sharing, so a handle holding it can refuse others
    /// delete access.
    [<Literal>]
    let ListDirectory = 0x00000001u

    [<Literal>]
    let ReadAttributes = 0x00000080u

    /// FILE_SHARE_READ ||| FILE_SHARE_WRITE, without FILE_SHARE_DELETE: nobody can rename or delete the entry meanwhile.
    [<Literal>]
    let ShareReadWrite = 0x00000003u

    [<Literal>]
    let ShareAll = 0x00000007u

    /// Lets CreateFileW open a folder.
    [<Literal>]
    let BackupSemantics = 0x02000000u

    /// FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfo.
    [<Literal>]
    let FileDispositionInfo = 4

    /// Opens a file with the given access and sharing.
    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern SafeFileHandle CreateFileW(string fileName, uint32 desiredAccess, uint32 shareMode, nativeint securityAttributes, uint32 creationDisposition, uint32 flagsAndAttributes, nativeint templateFile)

    /// Sets file information through an open handle; with FileDispositionInfo it marks the file for deletion when the
    /// handle closes.
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte [] information, uint32 size)

    /// Returns the extended-length form of a path, which Win32 file functions need for paths over 260 characters when
    /// Windows long paths are off. .NET adds it for its own file calls, but a direct Win32 call has to add it itself.
    let extendedPath (path: string) =
        if path.StartsWith(@"\\?\", StringComparison.Ordinal) then
            path
        else
            let full = Path.GetFullPath path

            if full.StartsWith(@"\\.\", StringComparison.Ordinal) then
                // A device path (\\.\C:\...) is already absolute; only its prefix changes.
                @"\\?\" + full.Substring(4)
            elif full.StartsWith(@"\\", StringComparison.Ordinal) then
                @"\\?\UNC\" + full.Substring(2)
            else
                @"\\?\" + full

/// Supplies the existing narrow Windows read and same-volume publication mechanics for Library files.
module internal LibraryFilesystem =

    /// Holds immutable bytes and their complete content identity for one captured save.
    type StableContent = { Bytes: byte array; Blake3Hash: string; Sha256Hash: string; Size: int64 }

    /// Hashes complete immutable binary bytes using the same content identities as the server.
    let content bytes =
        {
            Bytes = bytes
            Blake3Hash = ContentAddress.computeBlake3Hex bytes
            Sha256Hash =
                SHA256.HashData(bytes)
                |> Convert.ToHexString
                |> fun value -> value.ToLowerInvariant()
            Size = int64 bytes.LongLength
        }

    /// Rejects a nonordinary file or a source that changes during a complete read.
    let stableReadWith afterRead (path: string) =
        if not (OperatingSystem.IsWindows()) then
            invalidOp "Library synchronization requires Windows 11."

        let before = FileInfo(path)

        if
            before.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || before.Attributes.HasFlag(FileAttributes.Directory)
        then
            invalidOp "Library synchronization accepts ordinary files only."

        let stamp = before.LastWriteTimeUtc
        let length = before.Length
        let bytes = File.ReadAllBytes(path)
        afterRead ()
        let after = FileInfo(path)

        if stamp <> after.LastWriteTimeUtc
           || length <> after.Length
           || bytes <> File.ReadAllBytes(path) then
            invalidOp "Library source changed during its stable read."

        content bytes

    /// Captures one immutable saved file without injecting an interleaving.
    let stableRead path = stableReadWith ignore path

    /// Computes both existing content hashes without buffering the whole source file.
    let private streamIdentity (stream: Stream) =
        stream.Position <- 0L

        let sha =
            Grace.Shared.Services.computeSha256ForFile stream ""
            |> fun value -> value.GetAwaiter().GetResult()

        stream.Position <- 0L

        let blake =
            Grace.Shared.Services.computeBlake3ForFile stream
            |> fun value -> value.GetAwaiter().GetResult()

        { Size = stream.Length; Sha256Hash = string sha; Blake3Hash = string blake }

    /// Opens an ordinary source with sharing that excludes changes throughout its stable snapshot.
    let private openStableSource (path: string) =
        if not (OperatingSystem.IsWindows()) then
            invalidOp "Library synchronization requires Windows 11."

        let attributes = File.GetAttributes path

        if
            attributes.HasFlag(FileAttributes.ReparsePoint)
            || attributes.HasFlag(FileAttributes.Directory)
        then
            invalidOp "Library synchronization accepts ordinary files only."

        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan)

    /// Reads a stable complete identity for admission and saved-observation comparison.
    let stableIdentity path =
        use stream = openStableSource path
        streamIdentity stream

    /// Resolves a frozen locator under the configured object directory, independent of working-file placement.
    let objectPath (configuration: GraceConfiguration) (reference: SavedObject) =
        let root =
            Path
                .GetFullPath(configuration.ObjectDirectory)
                .TrimEnd(Path.DirectorySeparatorChar)
            + string Path.DirectorySeparatorChar

        let path = Path.GetFullPath(Path.Combine(root, reference.ObjectPath))

        if not (path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) then
            invalidOp "Library object locator escaped the configured object directory."

        let mutable parent = Path.GetDirectoryName path

        while parent.Length
              >= root.TrimEnd(Path.DirectorySeparatorChar).Length do
            if
                (Directory.Exists(parent) || File.Exists(parent))
                && File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint)
            then
                invalidOp "Library object ancestry is a reparse point."

            parent <- Path.GetDirectoryName parent

        path

    /// Verifies the frozen object and returns a read lease that prevents its replacement during consumption.
    let openObject configuration reference =
        let stream = openStableSource (objectPath configuration reference)

        try
            if streamIdentity stream <> reference.Content
               || reference.Content.Size <= 0L then
                invalidOp "Library saved object is missing, incomplete or corrupt; working-file bytes cannot replace it."

            stream.Position <- 0L
            stream
        with
        | _ ->
            stream.Dispose()
            reraise ()

    /// Publishes a complete verified snapshot before its caller can commit a saved operation.
    let captureObjectWith afterPublication (configuration: GraceConfiguration) relative expected =
        let sourcePath = Path.Combine(configuration.RootDirectory, relative)

        Directory.CreateDirectory(configuration.ObjectDirectory)
        |> ignore

        let temporary = Path.Combine(configuration.ObjectDirectory, $"library-capture-{Guid.NewGuid():N}.tmp")

        try
            use source = openStableSource sourcePath
            if source.Length <= 0L then invalidOp "Library capture excludes empty files."

            do
                use staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough)
                source.CopyTo(staged, 65536)
                staged.Flush(true)

            let captured = stableIdentity temporary

            if captured <> expected
               || streamIdentity source <> captured then
                invalidOp "Library source changed before object capture."

            let name = Grace.CLI.Services.getLocalObjectCacheFileName relative captured.Sha256Hash captured.Blake3Hash
            let reference = { ObjectPath = Path.Combine(relative, name); Content = captured }

            let target = objectPath configuration reference

            Directory.CreateDirectory(Path.GetDirectoryName(target))
            |> ignore

            objectPath configuration reference |> ignore

            if File.Exists target then
                use verified = openObject configuration reference
                ()
            else
                try
                    File.Move(temporary, target, false)
                with
                | :? IOException when File.Exists target ->
                    use verified = openObject configuration reference
                    ()

            use verified = openObject configuration reference
            afterPublication reference
            reference
        finally
            if File.Exists temporary then File.Delete temporary

    /// Captures or reuses immutable content under the existing configured object layout.
    let captureObject configuration relative expected = captureObjectWith ignore configuration relative expected

    /// Encodes the full target content precondition, keeping absence distinct from an empty file.
    let fingerprint path =
        if File.Exists(path) then
            let value = stableIdentity path
            Some $"{value.Blake3Hash}:{value.Sha256Hash}:{value.Size}"
        elif Directory.Exists(path) then
            Some "directory"
        else
            None

    /// Names the test-only variable whose text the CLI writes to a Library path just after sync's last check of that path
    /// and just before it displaces it, once per process, and only while GRACE_TESTING is "1". It lets a hosted test
    /// put an editor's save in the window that timing can't reach.
    [<Literal>]
    let SaveBeforeDisplaceVariable = "GRACE_TEST_LIBRARY_SAVE_BEFORE_DISPLACE"

    /// Names the test-only variable that limits that save to a path with this file name, so a test can aim it at a
    /// rename's old path rather than the new path sync publishes first.
    [<Literal>]
    let SaveBeforeDisplaceNameVariable = "GRACE_TEST_LIBRARY_SAVE_BEFORE_DISPLACE_NAME"

    /// Writes the configured test save once, when the test variables ask for it.
    let private saveBeforeDisplaceFromEnvironment =
        let used = ref false

        fun (path: string) ->
            let name = Environment.GetEnvironmentVariable(SaveBeforeDisplaceNameVariable)

            if not used.Value
               && Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting) = "1"
               && (String.IsNullOrEmpty name
                   || String.Equals(Path.GetFileName path, name, StringComparison.OrdinalIgnoreCase)) then
                match Environment.GetEnvironmentVariable(SaveBeforeDisplaceVariable) with
                | null
                | "" -> ()
                | text ->
                    used.Value <- true
                    File.WriteAllText(path, text)

    /// Runs just after sync's last content check of a Library path and just before sync replaces, moves aside or
    /// deletes it. Tests replace it to put an editor's save in that window.
    let mutable internal beforeDisplace: string -> unit = saveBeforeDisplaceFromEnvironment

    /// The most numbered conflict-copy names sync tries next to one file.
    [<Literal>]
    let private MaximumConflictAttempts = 100

    /// Returns the conflict-copy paths next to a Library file, first choice first. `rootDirectory` is the working copy's
    /// root, so each name fits the Library path limit whenever any stem does (#1126).
    let private conflictPaths rootDirectory (path: string) operationId =
        let folder = Path.GetDirectoryName path
        let name = Path.GetFileName path

        let parentPath =
            Path
                .GetRelativePath(rootDirectory, folder)
                .Replace('\\', '/')

        seq { 0 .. MaximumConflictAttempts - 1 }
        |> Seq.map (fun attempt -> Path.Combine(folder, Grace.Shared.Validation.Library.conflictName parentPath name operationId attempt))

    /// Returns the first conflict-copy path next to a Library file that nothing occupies.
    let private vacantConflictPath rootDirectory path operationId =
        conflictPaths rootDirectory path operationId
        |> Seq.tryFind (fun candidate ->
            not (
                File.Exists candidate
                || Directory.Exists candidate
            ))
        |> Option.defaultWith (fun () -> invalidOp $"Every conflict-copy name next to '{path}' is taken.")

    /// Runs after sync has hashed a displaced file and before it deletes it. Tests replace it to try to swap the file
    /// out from under that check.
    let mutable internal afterDiscardCheck: string -> unit = ignore

    /// Deletes a file sync displaced only when it holds exactly the expected bytes. One handle, shared with nobody,
    /// both hashes the file and deletes it, so no other program can change, rename or replace it in between, and the
    /// file deleted is the file hashed. The handle opens the displaced entry itself, never what a link points to, so a
    /// file swapped for a link can't lead sync to delete a file outside the Library. Returns false, keeping the file,
    /// when it isn't an ordinary file, its bytes differ, or another program has it open.
    let private discardIfExpected (path: string) expected =
        let handle =
            LibraryWin32.CreateFileW(
                LibraryWin32.extendedPath path,
                LibraryWin32.GenericRead
                ||| LibraryWin32.DeleteAccess,
                0u,
                0n,
                LibraryWin32.OpenExisting,
                LibraryWin32.SequentialScan
                ||| LibraryWin32.OpenReparsePoint,
                0n
            )

        if handle.IsInvalid then
            handle.Dispose()
            false
        elif File
                 .GetAttributes(handle)
                 .HasFlag(FileAttributes.ReparsePoint) then
            // Like every other Library path, sync doesn't follow or remove a link; it keeps it.
            handle.Dispose()
            false
        else
            use stream = new FileStream(handle, FileAccess.Read, 65536)
            let matches = Some(Grace.CLI.LibraryOperation.fingerprint (streamIdentity stream)) = expected
            afterDiscardCheck path

            // The file goes away when this handle closes.
            matches
            && LibraryWin32.SetFileInformationByHandle(handle, LibraryWin32.FileDispositionInfo, [| 1uy |], 1u)

    /// Renames a Library file to the first free conflict-copy name next to it, without overwriting anything. Returns
    /// None when the file is already gone.
    let private moveAside rootDirectory (path: string) operationId =
        conflictPaths rootDirectory path operationId
        |> Seq.filter (fun candidate ->
            not (
                File.Exists candidate
                || Directory.Exists candidate
            ))
        |> Seq.tryPick (fun candidate ->
            try
                File.Move(path, candidate, false)
                Some(Some candidate)
            with
            | :? FileNotFoundException -> Some None
            | :? IOException when
                File.Exists candidate
                || Directory.Exists candidate
                ->
                None)
        |> Option.defaultWith (fun () ->
            if File.Exists path then
                invalidOp $"Every conflict-copy name next to '{path}' is taken."
            else
                None)

    /// Removes a Library file that sync no longer wants, a delete or a rename's old path, without ever destroying bytes
    /// it didn't expect. The file is first renamed aside, so a save that lands after the caller's check goes with it,
    /// and then deleted only if it holds exactly the expected bytes. Otherwise it goes back to its path, or stays under
    /// the conflict-copy name when its path has been taken again. Returns true when a file was kept, and false when it
    /// was removed or was already gone. `rootDirectory` is the working copy's root.
    let removeFile operationId (path: string) expected rootDirectory =
        beforeDisplace path

        match moveAside rootDirectory path operationId with
        | None -> false
        | Some aside ->
            if discardIfExpected aside expected then
                false
            else
                try
                    File.Move(aside, path, false)
                with
                | :? IOException -> ()

                true

    /// Publishes verified bytes from the same-volume Grace staging directory without ever destroying bytes Grace hasn't
    /// captured. Where nothing is expected, the file moves in without overwriting, so a file that appeared stops the
    /// publication and is kept. Where a file is expected, File.Replace swaps the new bytes in and keeps the displaced
    /// file next to it under the conflict-copy name; it's deleted only if it holds exactly the expected bytes. A save
    /// that landed after the last check therefore survives as a conflict copy, which capture then syncs like any other
    /// file. `rootDirectory` is the working copy's root, which the conflict-copy name is measured from.
    let publishAtomic beforePublish operationId (staged: string) (targetPath: string) expected (bytes: byte array) rootDirectory =
        try
            do
                use stream = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough)
                stream.Write(bytes)
                stream.Flush(true)

            if File.ReadAllBytes(staged) <> bytes then
                invalidOp "Library staging verification failed."

            beforePublish ()

            if fingerprint targetPath <> expected then
                invalidOp "Library target changed before atomic publication."

            beforeDisplace targetPath

            match expected with
            | None ->
                try
                    File.Move(staged, targetPath, false)
                with
                | :? IOException when
                    File.Exists targetPath
                    || Directory.Exists targetPath
                    ->
                    invalidOp "A file appeared at the Library target before publication; it was kept."
            | Some _ ->
                let aside = vacantConflictPath rootDirectory targetPath operationId

                try
                    File.Replace(staged, targetPath, aside, true)
                with
                | _ ->
                    // If the swap renamed the old file but couldn't move the new one in, put the old one back.
                    if not (File.Exists targetPath) && File.Exists aside then
                        try
                            File.Move(aside, targetPath, false)
                        with
                        | :? IOException -> ()

                    reraise ()

                discardIfExpected aside expected |> ignore

            if (stableRead targetPath).Bytes <> bytes then
                invalidOp "Library final target verification failed."
        finally
            if File.Exists(staged) then File.Delete(staged)

    /// #1148: runs after the conflict-copy checks, while the folders they checked are held, and just before the probe or
    /// rename. Tests replace it to try to swap a checked folder for a junction.
    let mutable internal afterConflictCopyCheck: string -> unit = ignore

    /// #1148: opens one entry itself, never what a reparse point leads to, with this access and sharing. None when it
    /// isn't there.
    let private openEntry (path: string) access share =
        let handle =
            LibraryWin32.CreateFileW(
                LibraryWin32.extendedPath path,
                access,
                share,
                0n,
                LibraryWin32.OpenExisting,
                LibraryWin32.BackupSemantics
                ||| LibraryWin32.OpenReparsePoint,
                0n
            )

        if handle.IsInvalid then
            let error = Marshal.GetLastWin32Error()
            handle.Dispose()

            // ERROR_FILE_NOT_FOUND and ERROR_PATH_NOT_FOUND.
            if error = 2 || error = 3 then
                None
            else
                raise (IOException($"Library sync couldn't open '{path}'.", Marshal.GetHRForLastWin32Error()))
        else
            Some handle

    /// #1148: holds every folder from the working root down to a Library path's own folder open, without delete
    /// sharing, so none of them can be renamed, deleted or swapped for a junction until the result is disposed. Raises
    /// when the path isn't inside the root, or a folder on the way is a reparse point or isn't a folder: the checks apply
    /// makes before publication. The second value says whether every folder was there.
    let private holdAncestry (root: string) (path: string) =
        let root =
            Path
                .GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar)

        let path = Path.GetFullPath path

        if not (path.StartsWith(root + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) then
            invalidOp "A Library path left the working root."

        let rec folders (folder: string) acc =
            if folder.Length >= root.Length then
                folders (Path.GetDirectoryName folder) (folder :: acc)
            else
                acc

        let held = ResizeArray<SafeFileHandle>()

        let release =
            { new IDisposable with
                member _.Dispose() = held |> Seq.iter (fun handle -> handle.Dispose())
            }

        try
            let mutable complete = true

            for folder in folders (Path.GetDirectoryName path) [] do
                if complete then
                    match
                        openEntry
                            folder
                            (LibraryWin32.ListDirectory
                             ||| LibraryWin32.ReadAttributes)
                            LibraryWin32.ShareReadWrite
                        with
                    | None -> complete <- false
                    | Some handle ->
                        held.Add handle
                        let attributes = File.GetAttributes(handle)

                        if
                            attributes.HasFlag(FileAttributes.ReparsePoint)
                            || not (attributes.HasFlag(FileAttributes.Directory))
                        then
                            invalidOp "Library filesystem ancestry changed before the conflict-copy move."

            release, complete
        with
        | _ ->
            release.Dispose()
            reraise ()

    /// #1148: the kind of the entry at a path, read from the entry itself. Raises when it's a reparse point.
    let private entryKind (path: string) =
        match openEntry path LibraryWin32.ReadAttributes LibraryWin32.ShareAll with
        | None -> None
        | Some handle ->
            use handle = handle
            let attributes = File.GetAttributes(handle)

            if attributes.HasFlag(FileAttributes.ReparsePoint) then
                invalidOp "Library synchronization does not follow reparse points."
            elif attributes.HasFlag(FileAttributes.Directory) then
                Some Grace.Types.Common.ItemKind.Directory
            else
                Some Grace.Types.Common.ItemKind.File

    /// #1148: what kind of entry sits at a Library path, for the conflict-copy move decision. Every folder from the
    /// working root down is checked and held while the entry itself is read, so a junction can't make a move look done
    /// or still to do. A path whose folder is gone holds nothing.
    let conflictCopyEntryKind (root: string) (path: string) =
        let held, complete = holdAncestry root path
        use _ = held

        if complete then
            afterConflictCopyCheck path
            entryKind path
        else
            None

    /// #1148: moves this copy's own Library file or folder to its conflict-copy name, never over anything already there.
    /// A rename keeps the entry itself, so its bytes and everything inside a folder go with it, and a save that lands at
    /// the old name afterwards is a new file there, which capture finds. A program holding the file, or a file inside the
    /// folder, open without delete sharing blocks the move, as it blocks File.Replace: the run stops and a later run tries
    /// again once it's closed. Returns false, having changed nothing, when no entry of that kind is at the source. Every
    /// folder from the working root down to the entry's is checked and held, without delete sharing, from before it looks
    /// at the source until the rename is done, so a folder swapped for a junction can't redirect the rename.
    let moveToConflictCopy (root: string) (kind: Grace.Types.Common.ItemKind) (source: string) (destination: string) =
        if
            not
                (
                    String.Equals(
                        Path.GetDirectoryName(Path.GetFullPath source),
                        Path.GetDirectoryName(Path.GetFullPath destination),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
        then
            invalidOp "A conflict-copy move stays beside its entry inside the working root."

        let held, complete = holdAncestry root source
        use _ = held

        if not complete then
            invalidOp "Library filesystem ancestry changed before the conflict-copy move."

        let present () = entryKind source = Some kind

        if not (present ()) then
            false
        else
            if kind = Grace.Types.Common.ItemKind.File then beforeDisplace source

            if not (present ()) then
                invalidOp "The Library entry changed just before its conflict-copy move."

            afterConflictCopyCheck source

            try
                match kind with
                | Grace.Types.Common.ItemKind.File -> File.Move(source, destination, false)
                | Grace.Types.Common.ItemKind.Directory -> Directory.Move(source, destination)

                true
            with
            | :? IOException when
                File.Exists destination
                || Directory.Exists destination
                ->
                invalidOp $"The conflict-copy name '{Path.GetFileName destination}' is taken; Library sync kept both entries as they are."
            | :? FileNotFoundException
            | :? DirectoryNotFoundException when not (present ()) -> false
