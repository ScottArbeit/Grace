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

    /// SYNCHRONIZE, which a handle opened for synchronous I/O needs.
    [<Literal>]
    let Synchronize = 0x00100000u

    /// FILE_OPEN: open the entry only if it's there.
    [<Literal>]
    let NtOpen = 1u

    /// FILE_SYNCHRONOUS_IO_NONALERT ||| FILE_OPEN_REPARSE_POINT: an ordinary synchronous handle on the entry itself,
    /// never on what a reparse point leads to.
    [<Literal>]
    let NtOpenOptions = 0x00200020u

    /// OBJ_CASE_INSENSITIVE, as Win32 opens names.
    [<Literal>]
    let CaseInsensitive = 0x00000040u

    /// FILE_INFORMATION_CLASS.FileRenameInformation.
    [<Literal>]
    let FileRenameInformation = 10

    [<Literal>]
    let StatusObjectNameNotFound = 0xC0000034u

    [<Literal>]
    let StatusObjectNameCollision = 0xC0000035u

    [<Literal>]
    let StatusObjectPathNotFound = 0xC000003Au

    /// OBJECT_ATTRIBUTES: a name to open, relative to RootDirectory when that's set.
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type ObjectAttributes =
        val mutable Length: uint32
        val mutable RootDirectory: nativeint
        val mutable ObjectName: nativeint
        val mutable Attributes: uint32
        val mutable SecurityDescriptor: nativeint
        val mutable SecurityQualityOfService: nativeint

    /// IO_STATUS_BLOCK.
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type IoStatusBlock =
        val mutable Status: nativeint
        val mutable Information: nativeint

    /// Opens a name relative to a folder handle already open, so nothing above that folder is looked up again.
    [<DllImport("ntdll.dll")>]
    extern int NtCreateFile(nativeint& fileHandle, uint32 desiredAccess, ObjectAttributes& objectAttributes, IoStatusBlock& ioStatusBlock, nativeint allocationSize, uint32 fileAttributes, uint32 shareAccess, uint32 createDisposition, uint32 createOptions, nativeint eaBuffer, uint32 eaLength)

    /// Sets file information through an open handle; with FileRenameInformation it renames the entry the handle is on.
    [<DllImport("ntdll.dll")>]
    extern int NtSetInformationFile(SafeFileHandle fileHandle, IoStatusBlock& ioStatusBlock, nativeint information, uint32 length, int informationClass)

    [<DllImport("ntdll.dll")>]
    extern int RtlNtStatusToDosError(int status)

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

        let sha, blake =
            Grace.Shared.Services.computeHashesForFile stream ""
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

    /// Only a locked working file can wait for another scan. A locked object or staging file must still fail the run.
    exception CaptureSourceLocked

    /// Recognizes Windows sharing and byte-range lock violations only while reading the working file.
    let private readCaptureSource read source =
        try
            read source
        with
        | :? IOException as ex when ex.HResult = 0x80070020 || ex.HResult = 0x80070021 -> raise CaptureSourceLocked

    /// Checks the working file before deciding whether it needs a saved object.
    let captureIdentity path = readCaptureSource stableIdentity path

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

    /// A range lock can interrupt a read after the source opened. Keep writes outside the source lock handler.
    let copyCaptureSource (source: Stream) (staged: Stream) =
        let buffer = Buffers.ArrayPool<byte>.Shared.Rent (65536)

        try
            /// Only the working file's read can defer capture.
            let read = readCaptureSource (fun (stream: Stream) -> stream.Read(buffer, 0, 65536))
            let mutable count = read source

            while count > 0 do
                staged.Write(buffer, 0, count)
                count <- read source
        finally
            Buffers.ArrayPool<byte>.Shared.Return (buffer)

    /// Publishes a complete verified snapshot before its caller can commit a saved operation.
    let captureObjectWith afterPublication (configuration: GraceConfiguration) relative expected =
        let sourcePath = Path.Combine(configuration.RootDirectory, relative)

        Directory.CreateDirectory(configuration.ObjectDirectory)
        |> ignore

        let temporary = Path.Combine(configuration.ObjectDirectory, $"library-capture-{Guid.NewGuid():N}.tmp")

        try
            use source = readCaptureSource openStableSource sourcePath
            if source.Length <= 0L then invalidOp "Library capture excludes empty files."

            do
                use staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough)
                copyCaptureSource source staged
                staged.Flush(true)

            let captured = stableIdentity temporary

            if captured <> expected
               || readCaptureSource streamIdentity source
                  <> captured then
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

    /// Watch can defer a locked observation. Incoming changes still require the ordinary fingerprint check.
    let watchFingerprint path = readCaptureSource fingerprint path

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

    /// #1148: the exception a failed NT file call stands for, as .NET raises it for the same Win32 error.
    let private ntFailure (status: int) (name: string) =
        let error = LibraryWin32.RtlNtStatusToDosError status

        // ERROR_ACCESS_DENIED.
        if error = 5 then
            UnauthorizedAccessException($"Library sync was denied access to '{name}'.") :> exn
        else
            IOException($"Library sync couldn't open or rename '{name}'.", int (0x80070000u ||| uint32 error))

    /// #1148: opens one entry by name relative to a folder handle already open, never following a reparse point. The
    /// lookup starts at that folder, so nothing above it is resolved again. None when the entry isn't there.
    let private openRelative (folder: SafeFileHandle) (name: string) access share =
        let buffer = Marshal.StringToHGlobalUni name
        let objectName = Marshal.AllocHGlobal(2 * IntPtr.Size)

        try
            // UNICODE_STRING: Length, MaximumLength, then the buffer pointer at pointer alignment.
            Marshal.WriteInt16(objectName, 0, int16 (2 * name.Length))
            Marshal.WriteInt16(objectName, 2, int16 (2 * name.Length))
            Marshal.WriteIntPtr(objectName, IntPtr.Size, buffer)

            let mutable attributes = LibraryWin32.ObjectAttributes()
            attributes.Length <- uint32 (Marshal.SizeOf<LibraryWin32.ObjectAttributes>())
            attributes.RootDirectory <- folder.DangerousGetHandle()
            attributes.ObjectName <- objectName
            attributes.Attributes <- LibraryWin32.CaseInsensitive
            let mutable status = LibraryWin32.IoStatusBlock()
            let mutable handle = 0n

            let result =
                LibraryWin32.NtCreateFile(
                    &handle,
                    access ||| LibraryWin32.Synchronize,
                    &attributes,
                    &status,
                    0n,
                    0u,
                    share,
                    LibraryWin32.NtOpen,
                    LibraryWin32.NtOpenOptions,
                    0n,
                    0u
                )

            GC.KeepAlive folder

            if result >= 0 then
                Some(new SafeFileHandle(handle, true))
            elif uint32 result = LibraryWin32.StatusObjectNameNotFound
                 || uint32 result = LibraryWin32.StatusObjectPathNotFound then
                None
            else
                raise (ntFailure result name)
        finally
            Marshal.FreeHGlobal objectName
            Marshal.FreeHGlobal buffer

    /// #1148: the kind of an entry, read through a handle on the entry itself. Raises when it's a reparse point.
    let private kindOf (handle: SafeFileHandle) =
        let attributes = File.GetAttributes(handle)

        if attributes.HasFlag(FileAttributes.ReparsePoint) then
            invalidOp "Library synchronization does not follow reparse points."
        elif attributes.HasFlag(FileAttributes.Directory) then
            Grace.Types.Common.ItemKind.Directory
        else
            Grace.Types.Common.ItemKind.File

    /// #1148: the working root, opened once by its path and held without delete sharing for a whole pass of
    /// conflict-copy decisions and moves. Every probe and move in the pass looks names up from this one handle, so a
    /// junction above the root pointed elsewhere between them can't send a later call to another tree. Disposing it
    /// ends the pass.
    type ConflictCopyRoot internal (path: string, handle: SafeFileHandle) =
        member _.Path = path
        member internal _.Handle = handle

        interface IDisposable with
            member _.Dispose() = handle.Dispose()

    /// #1148: opens and checks the working root for one pass of conflict-copy decisions and moves. Raises when it's
    /// gone, isn't a folder or is a reparse point.
    let holdConflictCopyRoot (root: string) =
        let path =
            Path
                .GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar)

        match
            openEntry
                path
                (LibraryWin32.ListDirectory
                 ||| LibraryWin32.ReadAttributes)
                LibraryWin32.ShareReadWrite
            with
        | None -> invalidOp "The Library working root is gone."
        | Some handle ->
            try
                if kindOf handle
                   <> Grace.Types.Common.ItemKind.Directory then
                    invalidOp "The Library working root isn't a folder."

                new ConflictCopyRoot(path, handle)
            with
            | _ ->
                handle.Dispose()
                reraise ()

    /// #1148: holds every folder below the pass's working root down to a Library path's own folder open, without delete
    /// sharing, so none of them can be renamed, deleted or swapped for a junction until the result is disposed. Each is
    /// opened by name relative to the folder above, starting from the root the pass holds, so a junction put anywhere on
    /// the path afterwards, above the root included, can't redirect what's held. Raises when the path isn't inside the
    /// root, or a folder on the way is a reparse point or isn't a folder: the checks apply makes before publication. The
    /// second value is the handle on the path's own folder, or None when a folder on the way is gone.
    let private holdAncestry (root: ConflictCopyRoot) (path: string) =
        let rootPath = root.Path
        let path = Path.GetFullPath path

        if not (path.StartsWith(rootPath + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) then
            invalidOp "A Library path left the working root."

        let below =
            path
                .Substring(rootPath.Length + 1)
                .Split(Path.DirectorySeparatorChar)

        let held = ResizeArray<SafeFileHandle>()

        let release =
            { new IDisposable with
                member _.Dispose() = held |> Seq.iter (fun handle -> handle.Dispose())
            }

        let access =
            LibraryWin32.ListDirectory
            ||| LibraryWin32.ReadAttributes

        let checkedFolder (handle: SafeFileHandle) =
            held.Add handle

            if kindOf handle
               <> Grace.Types.Common.ItemKind.Directory then
                invalidOp "Library filesystem ancestry changed before the conflict-copy move."

            handle

        try
            let mutable folder = Some root.Handle

            for name in below[.. below.Length - 2] do
                folder <-
                    folder
                    |> Option.bind (fun parent -> openRelative parent name access LibraryWin32.ShareReadWrite)
                    |> Option.map checkedFolder

            release, folder
        with
        | _ ->
            release.Dispose()
            reraise ()

    /// #1148: the kind of the entry with this name in a held folder, read from the entry itself. Raises when it's a
    /// reparse point.
    let private entryKindIn (folder: SafeFileHandle) (name: string) =
        openRelative folder name LibraryWin32.ReadAttributes LibraryWin32.ShareAll
        |> Option.map (fun handle ->
            use handle = handle
            kindOf handle)

    /// #1148: what kind of entry sits at a Library path, for the conflict-copy move decision. Every folder from the
    /// pass's working root down is checked and held while the entry itself is read through them, so a junction can't
    /// make a move look done or still to do. A path whose folder is gone holds nothing.
    let conflictCopyEntryKind (root: ConflictCopyRoot) (path: string) =
        let held, folder = holdAncestry root path
        use _ = held

        folder
        |> Option.bind (fun folder ->
            afterConflictCopyCheck path
            entryKindIn folder (Path.GetFileName path))

    /// #1148: renames the entry an open handle is on to `name` inside a held folder, never over anything there. The
    /// new name is looked up from that folder, not from a path.
    let private renameIn (entry: SafeFileHandle) (folder: SafeFileHandle) (name: string) =
        let nameOffset = 2 * IntPtr.Size + 4
        // A single UTF-16 character still needs the full aligned FILE_RENAME_INFORMATION header.
        let length = max (3 * IntPtr.Size) (nameOffset + 2 * name.Length)
        let information = Marshal.AllocHGlobal(length + 2)

        try
            // FILE_RENAME_INFORMATION: ReplaceIfExists (false), RootDirectory, FileNameLength, FileName.
            Marshal.WriteInt32(information, 0, 0)
            Marshal.WriteIntPtr(information, IntPtr.Size, folder.DangerousGetHandle())
            Marshal.WriteInt32(information, 2 * IntPtr.Size, 2 * name.Length)
            Marshal.Copy(name.ToCharArray(), 0, information + nativeint nameOffset, name.Length)
            let mutable status = LibraryWin32.IoStatusBlock()

            let result = LibraryWin32.NtSetInformationFile(entry, &status, information, uint32 length, LibraryWin32.FileRenameInformation)

            GC.KeepAlive folder

            if result >= 0 then Ok() else Error result
        finally
            Marshal.FreeHGlobal information

    /// Hold both parent chains until the no-replace rename finishes. A restored directory
    /// may now belong to a different parent under the same working root.
    let private moveEntry (root: ConflictCopyRoot) kind (source: string) (destination: string) =
        let held, folder = holdAncestry root source
        use _ = held

        let folder =
            match folder with
            | Some folder -> folder
            | None -> invalidOp "Library filesystem ancestry changed before the conflict-copy move."

        let name = Path.GetFileName source
        let present () = entryKindIn folder name = Some kind

        if not (present ()) then
            false
        else
            if kind = Grace.Types.Common.ItemKind.File then beforeDisplace source

            // The final check reads the entry through the handle the rename uses, opened with delete access but without
            // delete sharing, so nobody can rename the checked entry aside or replace it before the rename. An editor
            // holding the file open without delete sharing still makes this a sharing violation, as it does for File.Move.
            match
                openRelative
                    folder
                    name
                    (LibraryWin32.DeleteAccess
                     ||| LibraryWin32.ReadAttributes)
                    LibraryWin32.ShareReadWrite
                with
            | None -> invalidOp "The Library entry changed just before its conflict-copy move."
            | Some entry ->
                use entry = entry

                if kindOf entry <> kind then
                    invalidOp "The Library entry changed just before its conflict-copy move."

                afterConflictCopyCheck source

                let result =
                    if String.Equals(Path.GetDirectoryName source, Path.GetDirectoryName destination, StringComparison.OrdinalIgnoreCase) then
                        renameIn entry folder (Path.GetFileName destination)
                    else
                        let destinationHeld, destinationParent = holdAncestry root destination
                        use _ = destinationHeld
                        let parent = destinationParent |> Option.defaultWith (fun () -> invalidOp "The Library destination parent is gone.")
                        renameIn entry parent (Path.GetFileName destination)

                match result with
                | Ok () -> true
                | Error status when uint32 status = LibraryWin32.StatusObjectNameCollision ->
                    invalidOp $"The conflict-copy name '{Path.GetFileName destination}' is taken; Library sync kept both entries as they are."
                | Error status -> raise (ntFailure status name)

    /// Ordinary conflict copies must remain siblings.
    let moveToConflictCopy (root: ConflictCopyRoot) (kind: Grace.Types.Common.ItemKind) (source: string) (destination: string) =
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

        moveEntry root kind source destination

    /// Move a retained ancestor or a direct pending child by its expected kind.
    let moveRetainedEntry root kind source destination = moveEntry root kind source destination

    /// Windows refuses disposition of a nonempty directory. Never enumerate and recursively delete a residual tree.
    let removeEmptyRetainedDirectory root path =
        let held, folder = holdAncestry root path
        use _ = held

        folder
        |> Option.bind (fun parent ->
            openRelative parent (Path.GetFileName path) (LibraryWin32.DeleteAccess ||| LibraryWin32.ReadAttributes) LibraryWin32.ShareReadWrite)
        |> Option.iter (fun entry ->
            use entry = entry

            if kindOf entry = Grace.Types.Common.ItemKind.Directory then
                if not (LibraryWin32.SetFileInformationByHandle(entry, LibraryWin32.FileDispositionInfo, [| 1uy |], 1u)) then
                    let error = Marshal.GetLastWin32Error()
                    // ERROR_DIR_NOT_EMPTY leaves unrelated work for the next capture.
                    if error <> 145 then raise (System.ComponentModel.Win32Exception(error)))
