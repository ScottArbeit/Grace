namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI.Command
open Grace.Shared
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

module WorkingDirectoryUpdate = WorkingDirectoryUpdateContracts

/// Covers exact prepared-content manifests and byte-validation boundaries.
module WorkingDirectoryUpdatePreparedContentTests =
    /// Extracts a valid test value or fails with the contract rejection reason.
    let private required =
        function
        | Ok value -> value
        | Error error -> failwith error

    /// Builds declared SHA-256 and BLAKE3 values for fixed bytes.
    let private hashes (bytes: byte array) =
        let sha256 =
            System.Security.Cryptography.SHA256.HashData(bytes)
            |> Convert.ToHexString
            |> fun value -> Sha256Hash(value.ToLowerInvariant())

        let blake3 = Blake3Hash(ContentAddress.computeBlake3Hex bytes)
        sha256, blake3

    /// Builds a file manifest entry with hashes that independently describe the supplied bytes.
    let private fileEntry (path: string) (bytes: byte array) =
        let sha256, blake3 = hashes bytes
        WorkingDirectoryUpdate.PreparedManifestEntry.File(RelativePath path, sha256, blake3)

    /// Supplies deterministic byte streams and records whether preparation released the reader.
    type private TrackingReader(paths: string list, contents: (string * byte array) list) =
        let bytesByPath = Dictionary<string, byte array>(StringComparer.Ordinal)
        let mutable disposed = false
        let mutable openReadCount = 0

        do contents |> List.iter (fun (path, bytes) -> bytesByPath[path] <- bytes)

        member _.Disposed = disposed

        /// Reports the number of byte streams preparation attempted to open.
        member _.OpenReadCount = openReadCount

        interface WorkingDirectoryUpdate.IPreparedContentReader with
            /// Lists the uncompressed file paths made available by this test reader.
            member _.FilePaths = paths :> seq<string>

            /// Opens the bytes associated with one declared prepared-content path.
            member _.OpenReadAsync((relativePath: RelativePath), _cancellationToken) =
                openReadCount <- openReadCount + 1

                match bytesByPath.TryGetValue(string relativePath) with
                | true, bytes -> Task.FromResult<Stream>(new MemoryStream(bytes, writable = false))
                | false, _ -> Task.FromException<Stream>(FileNotFoundException($"Missing test bytes for '{relativePath}'."))

            /// Records source disposal after successful or rejected preparation.
            member _.Dispose() = disposed <- true

    /// Supplies one declared file whose open and read behavior the test chooses, and records whether preparation released it.
    type private ScriptedReader(path: string, openRead: CancellationToken -> Task<Stream>) =
        /// Reports whether preparation released this reader.
        member val Disposed = false with get, set

        interface WorkingDirectoryUpdate.IPreparedContentReader with
            /// Lists the single declared path.
            member _.FilePaths = Seq.singleton path

            /// Runs the behavior the test chose with the token preparation received.
            member _.OpenReadAsync(_, cancellationToken) = openRead cancellationToken

            /// Records source disposal after preparation ends.
            member this.Dispose() = this.Disposed <- true

    /// Runs an action when preparation starts copying bytes, then returns the copy task that the test chose.
    type private ScriptedCopyStream(copy: CancellationToken -> Task) =
        inherit MemoryStream()

        /// Replaces the copy with the test's own result.
        override _.CopyToAsync(_destination: Stream, _bufferSize: int, cancellationToken: CancellationToken) = copy cancellationToken

    /// Builds a manifest or fails the scenario with its validation error.
    let private manifest entries = WorkingDirectoryUpdate.PreparedManifest.create entries |> required

    /// Runs byte preparation with cancellation disabled for a deterministic test scenario.
    let private prepare preparedManifest reader =
        WorkingDirectoryUpdate.PreparedContent.create preparedManifest reader CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()

    /// Lists direct and nested superscript device aliases that Windows reserves before any reader opens bytes.
    let private superscriptDevicePaths =
        [
            "COM¹"
            "COM¹.txt"
            "COM²"
            "COM².txt"
            "COM³"
            "COM³.tar.gz"
            "LPT¹"
            "LPT¹.txt"
            "LPT²"
            "LPT².txt"
            "LPT³"
            "LPT³.tar.gz"
            "nested/COM¹"
            "nested/COM¹.txt"
            "nested/COM²"
            "nested/COM².txt"
            "nested/COM³"
            "nested/COM³.tar.gz"
            "nested/LPT¹"
            "nested/LPT¹.txt"
            "nested/LPT²"
            "nested/LPT².txt"
            "nested/LPT³"
            "nested/LPT³.tar.gz"
        ]

    /// Verifies exact deterministic content preserves empty files and releases its input reader.
    [<Test>]
    let ``prepared content validates exact bytes including an empty file`` () =
        let alpha = Encoding.UTF8.GetBytes("alpha")
        let empty = Array.empty<byte>

        let preparedManifest =
            manifest
                [
                    WorkingDirectoryUpdate.PreparedManifestEntry.Directory(RelativePath "src")
                    fileEntry "src/alpha.txt" alpha
                    fileEntry "empty.txt" empty
                ]

        let reader = new TrackingReader([ "src/alpha.txt"; "empty.txt" ], [ "src/alpha.txt", alpha; "empty.txt", empty ])

        let preparedContent = prepare preparedManifest reader |> required
        reader.Disposed |> should equal true

        use firstAlphaStream =
            WorkingDirectoryUpdate.PreparedContent.openRead preparedContent (RelativePath "src/alpha.txt")
            |> required

        let firstAlphaByte = firstAlphaStream.ReadByte()
        firstAlphaByte |> should equal (int alpha[0])

        use secondAlphaStream =
            WorkingDirectoryUpdate.PreparedContent.openRead preparedContent (RelativePath "src/alpha.txt")
            |> required

        let secondAlphaByte = secondAlphaStream.ReadByte()
        secondAlphaByte |> should equal (int alpha[0])

        use firstAlphaCopy = new MemoryStream()
        firstAlphaStream.CopyTo(firstAlphaCopy)

        let firstAlphaBytes = Array.append [| byte firstAlphaByte |] (firstAlphaCopy.ToArray())

        firstAlphaBytes |> should equal alpha

        use secondAlphaCopy = new MemoryStream()
        secondAlphaStream.CopyTo(secondAlphaCopy)

        let secondAlphaBytes = Array.append [| byte secondAlphaByte |] (secondAlphaCopy.ToArray())

        secondAlphaBytes |> should equal alpha

        use emptyStream =
            WorkingDirectoryUpdate.PreparedContent.openRead preparedContent (RelativePath "empty.txt")
            |> required

        emptyStream.Length |> should equal 0L

        WorkingDirectoryUpdate.PreparedContent.dispose preparedContent

        WorkingDirectoryUpdate.PreparedContent.openRead preparedContent (RelativePath "empty.txt")
        |> Result.isError
        |> should equal true

    /// Verifies unsafe and noncanonical manifest paths reject before a reader can be used.
    [<TestCase("")>]
    [<TestCase("/")>]
    [<TestCase("C:\\repo\\file.txt")>]
    [<TestCase("a/../b")>]
    [<TestCase("a//b")>]
    [<TestCase("a/./b")>]
    [<TestCase("CON")>]
    [<TestCase("con.txt")>]
    [<TestCase("AUX")>]
    [<TestCase("COM1.ext")>]
    [<TestCase("folder./item.txt")>]
    [<TestCase("folder /item.txt")>]
    [<TestCase("control\u0001.txt")>]
    let ``prepared manifest rejects unsafe paths`` path =
        let bytes = Encoding.UTF8.GetBytes("content")

        WorkingDirectoryUpdate.PreparedManifest.create [ fileEntry path bytes ]
        |> Result.isError
        |> should equal true

    /// Verifies all direct and nested superscript device aliases reject as manifest paths.
    [<Test>]
    let ``prepared manifest rejects superscript Windows device aliases`` () =
        let bytes = Encoding.UTF8.GetBytes("content")

        superscriptDevicePaths
        |> List.iter (fun path ->
            WorkingDirectoryUpdate.PreparedManifest.create [ fileEntry path bytes ]
            |> Result.isError
            |> should equal true)

    /// Verifies reserved reader paths reject before preparation opens any declared file bytes.
    [<Test>]
    let ``prepared content rejects superscript Windows device aliases before reader use`` () =
        let bytes = Encoding.UTF8.GetBytes("content")
        let preparedManifest = manifest [ fileEntry "safe.txt" bytes ]

        superscriptDevicePaths
        |> List.iter (fun path ->
            let reader = new TrackingReader([ path ], [ path, bytes ])

            prepare preparedManifest reader |> Result.isError |> should equal true

            reader.OpenReadCount |> should equal 0
            reader.Disposed |> should equal true)

    /// Verifies manifest construction rejects duplicate names, Windows case collisions, and file-directory conflicts.
    [<Test>]
    let ``prepared manifest rejects duplicate case-colliding and conflicting entries`` () =
        let bytes = Encoding.UTF8.GetBytes("content")
        let sha256, blake3 = hashes bytes

        let duplicate = [ fileEntry "same.txt" bytes; fileEntry "same.txt" bytes ]

        let caseCollision = [ fileEntry "Same.txt" bytes; fileEntry "same.txt" bytes ]

        let separatorAliasCollision = [ fileEntry "folder\\item.txt" bytes; fileEntry "folder/item.txt" bytes ]

        let directConflict =
            [
                WorkingDirectoryUpdate.PreparedManifestEntry.Directory(RelativePath "folder")
                fileEntry "folder" bytes
            ]

        let nestedConflict =
            [
                WorkingDirectoryUpdate.PreparedManifestEntry.File(RelativePath "folder", sha256, blake3)
                fileEntry "FOLDER/item.txt" bytes
            ]

        [
            duplicate
            caseCollision
            separatorAliasCollision
            directConflict
            nestedConflict
        ]
        |> List.iter (fun entries ->
            WorkingDirectoryUpdate.PreparedManifest.create entries
            |> Result.isError
            |> should equal true)

    /// Verifies content coverage rejects missing, extra, and duplicate readable files.
    [<Test>]
    let ``prepared content requires exact readable file coverage`` () =
        let alpha = Encoding.UTF8.GetBytes("alpha")
        let preparedManifest = manifest [ fileEntry "alpha.txt" alpha ]

        let readers =
            [
                new TrackingReader([], [ "alpha.txt", alpha ])
                new TrackingReader([ "alpha.txt"; "extra.txt" ], [ "alpha.txt", alpha; "extra.txt", alpha ])
                new TrackingReader([ "alpha.txt"; "alpha.txt" ], [ "alpha.txt", alpha ])
            ]

        readers
        |> List.iter (fun reader ->
            prepare preparedManifest reader |> Result.isError |> should equal true

            reader.Disposed |> should equal true)

    /// Verifies prepared bytes use BLAKE3 equality without revalidating retained SHA-256 metadata.
    [<Test>]
    let ``prepared content accepts BLAKE3-matching bytes when SHA-256 metadata differs`` () =
        let bytes = Encoding.UTF8.GetBytes("prepared bytes")
        let _, blake3 = hashes bytes

        let preparedManifest =
            manifest
                [
                    WorkingDirectoryUpdate.PreparedManifestEntry.File(
                        RelativePath "content.txt",
                        Sha256Hash "0000000000000000000000000000000000000000000000000000000000000000",
                        blake3
                    )
                ]

        let reader = new TrackingReader([ "content.txt" ], [ "content.txt", bytes ])

        prepare preparedManifest reader |> Result.isOk |> should equal true

        reader.Disposed |> should equal true

    /// Verifies prepared bytes reject when their declared BLAKE3 does not describe the single reader pass.
    [<Test>]
    let ``prepared content rejects bytes that mismatch declared BLAKE3`` () =
        let bytes = Encoding.UTF8.GetBytes("prepared bytes")
        let sha256, _ = hashes bytes

        let preparedManifest =
            manifest
                [
                    WorkingDirectoryUpdate.PreparedManifestEntry.File(
                        RelativePath "content.txt",
                        sha256,
                        Blake3Hash "0000000000000000000000000000000000000000000000000000000000000000"
                    )
                ]

        let reader = new TrackingReader([ "content.txt" ], [ "content.txt", bytes ])

        prepare preparedManifest reader |> Result.isError |> should equal true

        reader.Disposed |> should equal true

    /// Prepares one file and returns its error text, or the cancellation that escaped, after checking the reader was released.
    let private prepareScripted openRead cancellationToken =
        let preparedManifest = manifest [ fileEntry "large.bin" (Encoding.UTF8.GetBytes("content")) ]
        let reader = new ScriptedReader("large.bin", openRead)

        let outcome =
            try
                WorkingDirectoryUpdate.PreparedContent.create preparedManifest reader cancellationToken
                |> fun task -> task.GetAwaiter().GetResult()
                |> Result.map ignore
                |> Choice1Of2
            with :? OperationCanceledException as ex ->
                Choice2Of2 ex

        reader.Disposed |> should equal true
        outcome

    /// Cancel when preparation closes the first verified stream, before it opens the second.
    type private CancelOnCloseStream(bytes: byte array, cancellation: CancellationTokenSource) =
        inherit MemoryStream(bytes)

        override _.Dispose(disposing) =
            base.Dispose(disposing)
            cancellation.Cancel()

    /// Switch and filtered Connect should give the same short message at a file boundary and during a copy.
    [<TestCase(true, true, "Branch switch was cancelled.")>]
    [<TestCase(true, false, "Branch switch was cancelled.")>]
    [<TestCase(false, true, "Connect retrieval was cancelled.")>]
    [<TestCase(false, false, "Connect retrieval was cancelled.")>]
    let ``commands report cancellation between files and during a copy`` switch betweenFiles (expected: string) =
        use cancellation = new CancellationTokenSource()
        let bytes = [| 1uy |]
        let paths = [ "first.txt"; "second.txt" ]
        let preparedManifest = manifest (paths |> List.map (fun path -> fileEntry path bytes))
        let opened = ResizeArray<string>()

        let reader =
            { new WorkingDirectoryUpdate.IPreparedContentReader with
                member _.FilePaths = paths
                member _.Dispose() = ()

                member _.OpenReadAsync(path, _) =
                    opened.Add(string path)

                    if betweenFiles then
                        Task.FromResult<Stream>(new CancelOnCloseStream(bytes, cancellation))
                    else
                        Task.FromResult<Stream>(
                            new ScriptedCopyStream(fun token ->
                                cancellation.Cancel()
                                Task.FromCanceled(token))
                        )
            }

        let prepareCommand = if switch then Branch.prepareSwitchContent else Connect.prepareFilteredContent

        let result =
            try
                (prepareCommand preparedManifest reader cancellation.Token).GetAwaiter().GetResult()
            with :? OperationCanceledException ->
                failwith "The command let cancellation reach its general exception handler."

        opened |> Seq.toList |> should equal [ "first.txt" ]

        match result with
        | Error message -> message |> should equal expected
        | Ok _ -> Assert.Fail("The command accepted content after cancellation.")

    /// A successful download can finish just as Watch stops. Neither resync nor replay should report a failure.
    [<Test>]
    let ``Watch shutdown after a download requests no resync and prints no replay error`` () =
        use cancellation = new CancellationTokenSource()
        let reports = ResizeArray<string>()
        cancellation.Cancel()

        try
            cancellation.Token.ThrowIfCancellationRequested()
        with ex ->
            Watch.reportPreparationFailure cancellation.Token reports.Add ex
            Watch.reportReplayFailure cancellation.Token reports.Add ex

        reports.Count |> should equal 0

    /// Marker and transition callbacks use the same stop token as notification and timer callbacks.
    [<Test; NonParallelizable>]
    let ``Watch passes its stop token to transition replay only while registered`` () =
        use cancellation = new CancellationTokenSource()
        let tokens = ResizeArray<CancellationToken>()

        do
            use registration = Watch.registerTransitionReplay cancellation.Token tokens.Add
            Watch.requestCurrentBranchReplayAfterTransitionSubscriptionRefresh ()

        Watch.requestCurrentBranchReplayAfterTransitionSubscriptionRefresh ()
        tokens.Count |> should equal 1
        tokens[0] |> should equal cancellation.Token

    /// Replay handles the cancellation that escapes the reader without reporting a failed event.
    [<Test>]
    let ``Watch stays quiet when stopped during a file copy`` () =
        use cancellation = new CancellationTokenSource()
        let errors = ResizeArray<string>()

        let openRead _ =
            Task.FromResult<Stream>(
                new ScriptedCopyStream(fun token ->
                    cancellation.Cancel()
                    Task.FromCanceled(token))
            )

        match prepareScripted openRead cancellation.Token with
        | Choice2Of2 ex -> Watch.reportReplayFailure cancellation.Token errors.Add ex
        | Choice1Of2 result -> Assert.Fail($"Expected cancellation, got %A{result}.")

        errors.Count |> should equal 0

    /// Verifies the caller sees its own cancellation when it cancels while a file is being opened or copied.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``prepared content passes on caller cancellation during a file read`` cancelWhileOpening =
        use cancellation = new CancellationTokenSource()

        let openRead (cancellationToken: CancellationToken) =
            if cancelWhileOpening then
                cancellation.Cancel()
                Task.FromCanceled<Stream>(cancellationToken)
            else
                Task.FromResult<Stream>(
                    new ScriptedCopyStream(fun copyToken ->
                        cancellation.Cancel()
                        Task.FromCanceled(copyToken))
                )

        match prepareScripted openRead cancellation.Token with
        | Choice2Of2 ex -> ex.CancellationToken |> should equal cancellation.Token
        | Choice1Of2 result -> Assert.Fail($"Expected the caller's cancellation, but preparation returned %A{result}.")

    /// Cancellation after the first byte must interrupt a pending copy and release the open file.
    [<Test>]
    let ``prepared content releases a partially read file when the caller cancels a pending copy`` () =
        use cancellation = new CancellationTokenSource()
        let root = Directory.CreateTempSubdirectory("grace-read-")
        let path = Path.Combine(root.FullName, "large.bin")
        let bytes = Encoding.UTF8.GetBytes("content")
        let started = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
        let limit = TimeSpan.FromSeconds(5.0)

        try
            File.WriteAllBytes(path, bytes)
            let preparedManifest = manifest [ fileEntry "large.bin" bytes ]

            use stream =
                { new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None) with
                    override this.CopyToAsync(destination, _, token) =
                        let first = this.ReadByte()
                        destination.WriteByte(byte first)
                        started.SetResult(first)
                        Task.Delay(limit + limit, token)
                }

            let reader = new ScriptedReader("large.bin", fun _ -> Task.FromResult<Stream>(stream))
            let pending = WorkingDirectoryUpdate.PreparedContent.create preparedManifest reader cancellation.Token

            started.Task.WaitAsync(limit).GetAwaiter().GetResult()
            |> should equal (int bytes[0])

            pending.IsCompleted |> should equal false
            cancellation.Cancel()

            try
                pending.WaitAsync(limit).GetAwaiter().GetResult() |> ignore
                Assert.Fail("Expected cancellation while copying large.bin.")
            with :? OperationCanceledException as ex ->
                ex.CancellationToken |> should equal cancellation.Token

            reader.Disposed |> should equal true
            use reopened = File.OpenRead(path)
            reopened.ReadByte() |> should equal (int bytes[0])
        finally
            root.Delete(true)

    /// A stream can finish the last copy successfully even though the caller cancelled during the read.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``prepared content checks cancellation after the last copy without hiding corrupt bytes`` validBytes =
        use cancellation = new CancellationTokenSource()
        let bytes = Encoding.UTF8.GetBytes(if validBytes then "content" else "corrupt")

        let openRead _ =
            Task.FromResult<Stream>(
                { new MemoryStream(bytes) with
                    override this.CopyToAsync(destination, bufferSize, _) =
                        cancellation.Cancel()
                        this.CopyTo(destination, bufferSize)
                        Task.CompletedTask
                }
            )

        match validBytes, prepareScripted openRead cancellation.Token with
        | true, Choice2Of2 ex -> ex.CancellationToken |> should equal cancellation.Token
        | false, Choice1Of2(Error error) ->
            error
            |> should equal "Prepared-content bytes do not match declared BLAKE3 for 'large.bin'."
        | _, outcome -> Assert.Fail($"Unexpected result after cancellation during the final copy: %A{outcome}.")

    /// Verifies a download that times out by itself stays a read failure while the caller's token is not cancelled.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``prepared content reports a reader timeout as a read failure`` timeOutWhileOpening =
        use cancellation = new CancellationTokenSource()
        let timeout = TaskCanceledException("The download timed out.", TimeoutException())

        let openRead _ =
            if timeOutWhileOpening then
                Task.FromException<Stream>(timeout)
            else
                Task.FromResult<Stream>(new ScriptedCopyStream(fun _ -> Task.FromException(timeout)))

        match prepareScripted openRead cancellation.Token with
        | Choice1Of2(Error error) ->
            error
            |> should equal "Prepared-content reader failed for 'large.bin': The download timed out."
        | outcome -> Assert.Fail($"Expected a read failure, but preparation ended with %A{outcome}.")

    /// Verifies a real read failure names the file and the reason, even when the caller cancels at the same moment.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``prepared content reports a genuine read failure with its file and reason`` callerAlsoCancels =
        use cancellation = new CancellationTokenSource()

        let openRead _ =
            Task.FromResult<Stream>(
                new ScriptedCopyStream(fun _ ->
                    if callerAlsoCancels then
                        cancellation.Cancel()

                    Task.FromException(IOException("The disk could not be read.")))
            )

        match prepareScripted openRead cancellation.Token with
        | Choice1Of2(Error error) ->
            error
            |> should equal "Prepared-content reader failed for 'large.bin': The disk could not be read."
        | outcome -> Assert.Fail($"Expected a read failure, but preparation ended with %A{outcome}.")
