namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.CommandLine
open System.IO
open System.Linq
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Compares what update-index does in each output mode. Local state, object storage, and Grace Server are all in memory.
[<NonParallelizable>]
module UpdateIndexCliTests =
    /// Which request the in-memory server refuses.
    type private Refusal =
        | Nothing
        | UploadUrls
        | FileUploads
        | DirectoryVersions

    /// Each in-memory file contains its name padded with spaces to ten bytes.
    let private file (path: string) =
        let bytes = System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(path).PadRight(10))

        LocalFileVersion.CreateWithHashes
            (RelativePath path)
            (Sha256Hash $"sha-{path}")
            (Blake3Hash(ContentAddress.computeBlake3Hex bytes))
            false
            10L
            (getCurrentInstant ())
            false
            DateTime.UtcNow

    /// Builds a DirectoryVersion that holds the given files and children.
    let private directory (path: string) (children: DirectoryVersionId list) (files: LocalFileVersion list) =
        LocalDirectoryVersion.CreateWithHashes
            (Guid.NewGuid())
            Guid.Empty
            Guid.Empty
            Guid.Empty
            (RelativePath path)
            (Sha256Hash $"sha-{path}")
            (Blake3Hash $"blake-{path}")
            (children.ToList())
            (files.ToList())
            (10L * int64 files.Length)
            DateTime.UtcNow

    /// Builds a status from its DirectoryVersions. The first one is the root.
    let private status (directories: LocalDirectoryVersion list) =
        let result = GraceStatus.Default

        for directory in directories do
            result.Index[directory.DirectoryVersionId] <- directory

        { result with
            RootDirectoryId = directories.Head.DirectoryVersionId
            RootDirectorySha256Hash = directories.Head.Sha256Hash
            RootDirectoryBlake3Hash = directories.Head.Blake3Hash
        }

    /// A repository where `old.txt` was saved earlier and `src/new.txt` is new.
    type private Repository(provider: ObjectStorageProvider) =
        let oldFile = file "old.txt"
        let source = directory "src" [] [ file "src/new.txt" ]
        let root = directory Constants.RootDirectoryPath [ source.DirectoryVersionId ] [ oldFile ]
        let workingDirectory = status [ root; source ]
        let mutable localStatus = status [ directory Constants.RootDirectoryPath [] [ oldFile ] ]
        let cachedFiles = ConcurrentDictionary<string, bool>([ KeyValuePair("old.txt", true) ])
        let cacheIndex = ConcurrentDictionary<DirectoryVersionId, bool>()
        let uploadedFiles = ConcurrentDictionary<string, bool>([ KeyValuePair("old.txt", true) ])
        let savedDirectoryVersions = ConcurrentDictionary<DirectoryVersionId, bool>()

        /// The scan can return two siblings whose names differ only by case.
        member _.RootFiles = root.Files

        /// Simulate a working file that changed after the scan.
        member val FailVerification = false with get, set

        /// Count attempts even if a file was already cached.
        member val CacheChecks = 0 with get, set

        /// The request that the server refuses from now on.
        member val Refuse = Nothing with get, set

        /// The request that ends the run with an exception, as if the process had stopped there.
        member val Interrupt = Nothing with get, set

        /// Whether any request reached storage or the server before the new local status was saved.
        member val RequestedBeforeSave = false with get, set

        /// Whether local status matches the working directory.
        member _.LocalStatusSaved = localStatus.RootDirectoryId = root.DirectoryVersionId

        /// The local status id, cached files, object cache index, uploaded files, and DirectoryVersions on the server.
        member _.State =
            localStatus.RootDirectoryId,
            (cachedFiles.Keys |> Seq.sort |> Seq.toList),
            (cacheIndex.Keys |> Seq.sort |> Seq.toList),
            (uploadedFiles.Keys |> Seq.sort |> Seq.toList),
            (savedDirectoryVersions.Keys |> Seq.sort |> Seq.toList)

        /// What `State` must be once everything has been cached and uploaded.
        member _.Complete =
            let files = [ "old.txt"; "src/new.txt" ]

            let directories = [ root.DirectoryVersionId; source.DirectoryVersionId ] |> List.sort

            root.DirectoryVersionId, files, directories, files, directories

        /// The operations that update-index calls.
        member this.Operations: Maintenance.UpdateIndexOperations =
            /// Answers a request, refuses it, or interrupts the run.
            let answer refusal value =
                if not this.LocalStatusSaved then
                    this.RequestedBeforeSave <- true

                if this.Interrupt = refusal then
                    raise (InvalidOperationException $"interrupted {refusal}")
                elif this.Refuse = refusal then
                    Error(GraceError.Create $"refused {refusal}" "update-index-test")
                else
                    Ok(GraceReturnValue.Create (value ()) "update-index-test")
                |> Task.FromResult

            {
                ObjectStorageProvider = provider
                ReadStatus = fun () -> Task.FromResult localStatus
                ComputeStatus = fun _ -> Task.FromResult workingDirectory
                WriteStatus =
                    fun newStatus ->
                        localStatus <- newStatus
                        Task.FromResult()
                EnsureCached =
                    fun onFileDone files ->
                        task {
                            for fileVersion in files do
                                this.CacheChecks <- this.CacheChecks + 1

                                if this.FailVerification then
                                    invalidOp "changed after scan"

                                cachedFiles[string fileVersion.RelativePath] <- true
                                onFileDone ()
                        }
                WriteObjectCacheIndex =
                    fun directories ->
                        for directory in directories do
                            cacheIndex[directory.DirectoryVersionId] <- true

                        Task.FromResult()
                GetUploadMetadata =
                    fun fileVersions ->
                        answer UploadUrls (fun () ->
                            fileVersions
                                .Where(fun fileVersion -> not (uploadedFiles.ContainsKey(string fileVersion.RelativePath)))
                                .Select(fun fileVersion ->
                                    ({
                                        RelativePath = fileVersion.RelativePath
                                        BlobUriWithSasToken = Uri("https://storage.invalid/")
                                        Sha256Hash = fileVersion.Sha256Hash
                                        Blake3Hash = fileVersion.Blake3Hash
                                        ContentReference = fileVersion.ContentReference
                                    }
                                    : Grace.Shared.Parameters.Storage.UploadMetadata))
                                .ToList())
                UploadFile =
                    fun fileVersion _ ->
                        answer FileUploads (fun () ->
                            uploadedFiles[string fileVersion.RelativePath] <- true
                            "Uploaded.")
                SaveDirectoryVersions =
                    fun directoryVersions ->
                        answer DirectoryVersions (fun () ->
                            for directoryVersion in directoryVersions do
                                savedDirectoryVersions[directoryVersion.DirectoryVersionId] <- true

                            "Saved.")
            }

    /// Runs update-index's steps with the given output options, and returns the exit code and what was printed.
    let private runWith (operations: Maintenance.UpdateIndexOperations) (outputOptions: string) =
        let rootCommand = RootCommand()
        rootCommand.Options.Add(Common.Options.output)
        rootCommand.Options.Add(Common.Options.select)
        rootCommand.Options.Add(Common.Options.correlationId)
        rootCommand.Subcommands.Add(Maintenance.Build)
        let parseResult = rootCommand.Parse($"maintenance update-index --correlation-id update-index-test {outputOptions}")
        Assert.That(parseResult.Errors, Is.Empty)

        // The shared progress display keeps the first console it sees, so it has to exist before the console is replaced.
        Common.progress |> ignore
        let originalOut = Console.Out
        let originalConsole = AnsiConsole.Console
        use output = new StringWriter()

        try
            Console.SetOut(output)
            AnsiConsole.Console <- AnsiConsole.Create(AnsiConsoleSettings(Out = AnsiConsoleOutput(output)))

            let exitCode = (Maintenance.runUpdateIndex operations parseResult System.Threading.CancellationToken.None).GetAwaiter().GetResult()

            exitCode, output.ToString()
        finally
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalConsole

    /// Run with the in-memory repository's normal operations.
    let private run (repository: Repository) options = runWith repository.Operations options

    /// Keep the first 3 MiB write open while another metadata group is ready. Record every actual write.
    [<Test>]
    let UpdateIndexSharesAdmissionAcrossGroups () =
        let repository = Repository(AzureBlobStorage)
        let original = repository.Operations
        let files = [ for i in 1..96 -> { file $"{i}.bin" with Size = 3145728L } ]
        let scan = status [ directory Constants.RootDirectoryPath [] files ]
        let groups = ConcurrentQueue<int>()
        let writes = ConcurrentQueue<RelativePath>()
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let ready = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let overlap = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable active = 0

        let signalReady () =
            if groups.Count >= min 2 Environment.ProcessorCount && not writes.IsEmpty then
                ready.TrySetResult() |> ignore

        let operations =
            { original with
                ComputeStatus = fun _ -> Task.FromResult scan
                GetUploadMetadata =
                    fun batch ->
                        let result = original.GetUploadMetadata batch
                        groups.Enqueue(batch.Length)
                        signalReady ()
                        result
                UploadFile =
                    fun version uri ->
                        task {
                            if System.Threading.Interlocked.Increment(&active) > 1 then
                                overlap.TrySetResult() |> ignore

                            try
                                writes.Enqueue(version.RelativePath)
                                signalReady ()
                                do! release.Task
                                return! original.UploadFile version uri
                            finally
                                System.Threading.Interlocked.Decrement(&active) |> ignore
                        }
            }

        let timeout = TimeSpan.FromSeconds(10.)
        let running = Task.Run(fun () -> runWith operations "--output Silent")
        let mutable issued = 0

        try
            ready.Task.WaitAsync(timeout).GetAwaiter().GetResult()
            // Give a second worker the chance to enter a separate or missing limiter.
            overlap.Task.Wait(TimeSpan.FromSeconds(1.)) |> ignore
            issued <- groups.Count
        finally
            release.TrySetResult() |> ignore

        let exitCode, output = running.WaitAsync(timeout).GetAwaiter().GetResult()
        Assert.That(exitCode, Is.Zero, output)
        Assert.That(overlap.Task.IsCompleted, Is.False)
        Assert.That(issued, Is.EqualTo(min 2 Environment.ProcessorCount))
        Assert.That(groups.ToArray(), Is.EqualTo([| 32; 32; 32 |]))
        Assert.That(writes.ToArray() |> Array.sort, Is.EqualTo(files |> List.map (fun f -> f.RelativePath) |> List.sort |> List.toArray))

    /// A new file reaches the local status, the object cache, and the server in every mode, and quiet modes print only their result.
    [<TestCase("--output Normal")>]
    [<TestCase("--output Verbose")>]
    [<TestCase("--output Minimal")>]
    [<TestCase("--output Silent")>]
    [<TestCase("--output Json")>]
    [<TestCase("--select FileCount")>]
    let ``update-index does the same work in every output mode`` (outputOptions: string) =
        let repository = Repository(AzureBlobStorage)
        let exitCode, output = run repository outputOptions

        Assert.That(exitCode, Is.Zero, output)
        Assert.That(repository.State, Is.EqualTo(repository.Complete))
        Assert.That(repository.RequestedBeforeSave, Is.False)

        match outputOptions with
        | "--output Json" ->
            // Parsing all of stdout fails if anything but the JSON document was printed.
            use document = JsonDocument.Parse(output)
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            Assert.That(returnValue.GetProperty("DirectoryCount").GetInt32(), Is.EqualTo(2))

            Assert.That(returnValue.GetProperty("FileCount").GetInt32(), Is.EqualTo(2))

            Assert.That(returnValue.GetProperty("TotalFileSize").GetInt64(), Is.EqualTo(20L))
        | "--select FileCount" -> Assert.That(output.Trim(), Is.EqualTo("2"))
        | "--output Minimal"
        | "--output Silent" -> Assert.That(output, Is.Empty)
        | _ -> Assert.That(output, Does.Contain("Number of files scanned: 2; total file size: 20."))

    /// A collision prevents even the first cache write. A failed cache check prevents status and uploads.
    [<Test>]
    let ``update-index rejects an invalid scan before saving or uploading``
        ([<Values("--output Normal", "--output Verbose", "--output Minimal", "--output Silent", "--output Json", "--select FileCount")>] outputOptions: string)
        ([<Values(true, false)>] collision: bool)
        =
        let repository = Repository(AzureBlobStorage)

        if collision then
            repository.RootFiles.Add(file "OLD.txt")
        else
            repository.FailVerification <- true

        let before = repository.State
        let error = Assert.Throws<InvalidOperationException>(Action(fun () -> run repository outputOptions |> ignore))
        let expected = if collision then "colliding" else "changed after scan"
        Assert.That(error.Message, Does.Contain(expected))
        let expectedChecks = if collision then 0 else 1
        Assert.That(repository.CacheChecks, Is.EqualTo(expectedChecks))
        Assert.That(repository.State, Is.EqualTo(before))
        Assert.That(repository.RequestedBeforeSave, Is.False)

    /// Distinct sibling names must both reach the cache and storage.
    [<Test>]
    let ``update-index accepts distinct siblings`` () =
        let repository = Repository(AzureBlobStorage)
        repository.RootFiles.Add(file "other.txt")
        let exitCode, output = run repository "--output Json"
        Assert.That(exitCode, Is.Zero, output)
        let _, cached, _, uploaded, _ = repository.State
        Assert.That(cached, Does.Contain("other.txt"))
        Assert.That(uploaded, Does.Contain("other.txt"))
        Assert.That(repository.LocalStatusSaved, Is.True)

    /// A refused upload makes every mode fail, and the next run uploads what was missing.
    [<Test>]
    let ``update-index fails when an upload is refused and can be run again``
        ([<Values("--output Normal", "--output Verbose", "--output Minimal", "--output Silent", "--output Json", "--select FileCount")>] outputOptions: string)
        ([<Values("UploadUrls", "FileUploads", "DirectoryVersions")>] refused: string)
        =
        let refusal, failure =
            match refused with
            | "UploadUrls" -> UploadUrls, "Files that failed to upload: 2."
            | "FileUploads" -> FileUploads, "Files that failed to upload: 1."
            | _ -> DirectoryVersions, "Directory version batches that failed to upload: 2."

        let repository = Repository(AzureBlobStorage)
        repository.Refuse <- refusal
        let exitCode, output = run repository outputOptions

        Assert.That(exitCode, Is.EqualTo(-1), output)
        Assert.That(repository.State, Is.Not.EqualTo(repository.Complete))
        Assert.That(repository.LocalStatusSaved, Is.True)
        Assert.That(repository.RequestedBeforeSave, Is.False)

        let reported =
            if outputOptions = "--output Json" || outputOptions = "--select FileCount" then
                use document = JsonDocument.Parse(output)

                Assert.That(document.RootElement.TryGetProperty("ReturnValue") |> fst, Is.False)

                document.RootElement.GetProperty("Error").GetString()
            else
                output

        Assert.That(reported, Does.Contain(failure))
        Assert.That(reported, Does.Contain($"refused {refused}"))

        // The console wraps long lines, so compare words without line breaks.
        let words = Regex.Replace(reported, @"\s+", " ")
        Assert.That(words, Does.Contain("'grace maintenance scan' may show no changes"))
        Assert.That(words, Does.Contain("Run 'grace maintenance update-index' again to upload what is missing."))

        repository.Refuse <- Nothing
        let secondExitCode, secondOutput = run repository outputOptions
        Assert.That(secondExitCode, Is.Zero, secondOutput)
        Assert.That(repository.State, Is.EqualTo(repository.Complete))

    /// A run that stops partway through uploading has already saved local status, and the next run uploads what was missing.
    [<Test>]
    let ``update-index can be run again after an interrupted upload``
        ([<Values("--output Normal", "--output Json")>] outputOptions: string)
        ([<Values("UploadUrls", "FileUploads", "DirectoryVersions")>] interrupted: string)
        =
        let repository = Repository(AzureBlobStorage)

        repository.Interrupt <-
            match interrupted with
            | "UploadUrls" -> UploadUrls
            | "FileUploads" -> FileUploads
            | _ -> DirectoryVersions

        Assert.Throws<InvalidOperationException>(Action(fun () -> run repository outputOptions |> ignore))
        |> ignore

        Assert.That(repository.LocalStatusSaved, Is.True)
        Assert.That(repository.RequestedBeforeSave, Is.False)
        Assert.That(repository.State, Is.Not.EqualTo(repository.Complete))

        repository.Interrupt <- Nothing
        let exitCode, output = run repository outputOptions
        Assert.That(exitCode, Is.Zero, output)
        Assert.That(repository.State, Is.EqualTo(repository.Complete))

    /// Without a storage provider no mode uploads files. Each mode keeps the exit code it had before the modes shared their steps.
    [<TestCase("Normal", 0)>]
    [<TestCase("Verbose", 0)>]
    [<TestCase("Minimal", -1)>]
    [<TestCase("Silent", -1)>]
    [<TestCase("Json", 0)>]
    let ``update-index keeps each mode's exit code when there is no storage provider`` (outputMode: string) (expected: int) =
        let repository = Repository(ObjectStorageProvider.Unknown)
        let exitCode, output = run repository $"--output {outputMode}"
        Assert.That(exitCode, Is.EqualTo(expected), output)

        let root, files, directories, _, _ = repository.Complete
        Assert.That(repository.State, Is.EqualTo((root, files, directories, [ "old.txt" ], directories)))

    /// A fast scan can start small writes from three metadata responses before any acknowledgement.
    [<Test>]
    let UpdateIndexAdmitsSmallFilesAcrossGroups () =
        let repository = Repository(AzureBlobStorage)
        let original = repository.Operations
        let files = [ for i in 1..96 -> { file $"{i}.bin" with Size = 1024L } ]
        let scan = status [ directory Constants.RootDirectoryPath [] files ]
        let writes = ConcurrentQueue<RelativePath>()
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let ready = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let workers = min 16 Environment.ProcessorCount
        let expected = min 96 (workers * workers)

        let operations =
            { original with
                ComputeStatus = fun _ -> Task.FromResult scan
                UploadFile =
                    fun version uri ->
                        task {
                            writes.Enqueue(version.RelativePath)

                            if writes.Count >= expected then
                                ready.TrySetResult() |> ignore

                            do! release.Task
                            return! original.UploadFile version uri
                        }
            }

        let timeout = TimeSpan.FromSeconds(10.)
        let running = Task.Run(fun () -> runWith operations "--output Silent")
        let admitted = ready.Task.Wait(timeout)
        let before = writes.Count
        release.SetResult()
        let exitCode, output = running.WaitAsync(timeout).GetAwaiter().GetResult()
        Assert.That(exitCode, Is.Zero, output)
        Assert.That(admitted, Is.True, $"Only {before} of {expected} small files started before release.")
        Assert.That(writes.ToArray() |> Array.sort, Is.EqualTo(files |> List.map (fun f -> f.RelativePath) |> List.sort |> List.toArray))
