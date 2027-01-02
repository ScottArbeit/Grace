namespace Grace.CLI.Tests

open Grace.CLI
open Grace.Shared
open Grace.Shared.Parameters.Storage
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Holds synthetic uploads open so the tests can observe admission without timing a network request.
module WholeFileUploadTests =
    let private timeout = TimeSpan.FromSeconds(10.0)

    /// Start all the metadata groups before completing any writes. Each file must run exactly once.
    [<TestCase(24, 900, 4)>]
    [<TestCase(300, 60, 24)>]
    [<TestCase(1000, 1, 24)>]
    [<TestCase(50, 0, 24)>]
    let SharedLimitAcrossGroups (count: int, kib: int, expected: int) =
        task {
            use limit = new Services.WholeFileUploadLimit(24)
            let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let starts = Array.zeroCreate<int> count

            let upload index =
                limit.Run(
                    int64 kib * 1024L,
                    CancellationToken.None,
                    fun () ->
                        Interlocked.Increment(&starts[index]) |> ignore
                        release.Task
                )

            let uploads =
                [| 0 .. count - 1 |]
                |> Array.chunkBySize 32
                |> Array.map (fun group -> Task.WhenAll(Array.map upload group))

            let beforeRelease = Array.sum starts
            release.SetResult(())
            let! _ = Task.WhenAll(uploads).WaitAsync(timeout)
            Assert.That(beforeRelease, Is.EqualTo(expected))
            Assert.That(starts, Is.All.EqualTo(1))
        }

    /// A cancelled large upload must let the next file use the remaining space before the first file finishes.
    [<Test>]
    let CancelWaitingUpload () =
        task {
            use limit = new Services.WholeFileUploadLimit(24)
            use stop = new CancellationTokenSource()
            let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let first = limit.Run(3L * 1024L * 1024L, CancellationToken.None, (fun () -> release.Task))
            let mutable called = false

            let waiting =
                limit.Run(
                    Int64.MaxValue,
                    stop.Token,
                    fun () ->
                        called <- true
                        Task.FromResult(())
                )

            let small = limit.Run(1024L * 1024L, CancellationToken.None, (fun () -> Task.FromResult("saved")))
            stop.Cancel()

            try
                do! waiting.WaitAsync(timeout)
                Assert.Fail("The cancelled upload completed.")
            with :? OperationCanceledException ->
                ()

            let! result = small.WaitAsync(timeout)
            release.SetResult(())
            do! first.WaitAsync(timeout)
            Assert.That(called, Is.False)
            Assert.That(result, Is.EqualTo("saved"))
        }

    /// One oversized file runs alone. Failure must return the entire allowance without retrying it.
    [<Test>]
    let FailedOversizedUploadReleasesCapacity () =
        task {
            use limit = new Services.WholeFileUploadLimit(24)
            let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable attempts = 0

            let first =
                limit.Run(
                    Int64.MaxValue,
                    CancellationToken.None,
                    fun () ->
                        attempts <- attempts + 1
                        release.Task
                )

            let next = limit.Run(1L, CancellationToken.None, (fun () -> Task.FromResult("saved")))
            let overlapped = next.IsCompleted
            release.SetException(InvalidOperationException("synthetic failure"))

            try
                do! first.WaitAsync(timeout)
                Assert.Fail("The upload failure was lost.")
            with :? InvalidOperationException as ex ->
                Assert.That(ex.Message, Is.EqualTo("synthetic failure"))

            let! result = next.WaitAsync(timeout)
            Assert.That(overlapped, Is.False)
            Assert.That(attempts, Is.EqualTo(1))
            Assert.That(result, Is.EqualTo("saved"))
        }

    /// The next file can start as soon as enough space returns, even if another write is still running.
    [<Test>]
    let MixedSizesReuseReleasedBytes () =
        task {
            use limit = new Services.WholeFileUploadLimit(24)
            let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let hold = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let first = limit.Run(1024L, CancellationToken.None, (fun () -> release.Task))
            let second = limit.Run(4194304L - 1024L, CancellationToken.None, (fun () -> hold.Task))
            let third = limit.Run(1L, CancellationToken.None, (fun () -> Task.FromResult(42)))
            let early = third.IsCompleted
            release.SetResult(())
            let! value = third.WaitAsync(timeout)
            hold.SetResult(())
            do! first.WaitAsync(timeout)
            do! second.WaitAsync(timeout)
            Assert.That(early, Is.False)
            Assert.That(value, Is.EqualTo(42))
        }

    /// Save must stop starting writes when Watch loses confidence or the command is cancelled during a write.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let SaveStopsQueuedWrites (cancel: bool) =
        task {
            use stop = new CancellationTokenSource()

            let files =
                Array.init 24 (fun i ->
                    FileVersion.CreateWithHashes $"{i}.bin" "sha" (ContentAddress.computeBlake3Hex (BitConverter.GetBytes i)) "" true 5000000L)

            let parameters = GetUploadMetadataForFilesParameters(RepositoryId = string Guid.Empty, FileVersions = files, CorrelationId = "test")
            let mutable requests = 0
            let mutable writes = 0
            let firstStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let finish = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let getMetadata (_: GetUploadMetadataForFilesParameters) =
                requests <- requests + 1
                let metadata = List<UploadMetadata>()

                for file in files do
                    metadata.Add(
                        {
                            RelativePath = file.RelativePath
                            BlobUriWithSasToken = Uri("https://example.invalid/")
                            Sha256Hash = file.Sha256Hash
                            Blake3Hash = file.Blake3Hash
                            ContentReference = FileContentReference.WholeFileContent
                        }
                    )

                Task.FromResult(Ok(GraceReturnValue.Create metadata "test"))

            let allowed () = cancel || not finish.Task.IsCompleted

            let saveFile _ _ _ _ =
                task {
                    Interlocked.Increment(&writes) |> ignore
                    firstStarted.TrySetResult(()) |> ignore
                    do! finish.Task
                    return Ok(GraceReturnValue.Create "saved" "test")
                }

            let saving = Services.uploadWholeFilesToAzureBlobStorageWithClients stop.Token allowed getMetadata saveFile parameters
            do! firstStarted.Task.WaitAsync(timeout)

            if cancel then
                stop.Cancel()

            finish.SetResult(())

            try
                let! result = saving.WaitAsync(timeout)
                Assert.That(cancel, Is.False)
                Assert.That(Result.isError result, Is.True)
            with :? OperationCanceledException when cancel ->
                ()

            Assert.That(requests, Is.EqualTo(1))
            Assert.That(writes, Is.EqualTo(1))
        }

    /// The shared group scheduler must wait for the first group to release its 3 MiB reservation.
    [<Test>]
    let ShareAdmissionBetweenMetadataGroups () =
        task {
            let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let submitted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let starts = Array.zeroCreate<int> 2
            let mutable requests = 0
            let groups = [| 0..63 |] |> Array.chunkBySize 32

            let work =
                Services.WholeFileUploadLimit.ForEachGroup(
                    groups,
                    (fun _ -> 98304L),
                    2,
                    CancellationToken.None,
                    fun limit group token ->
                        let pending =
                            limit.Run(
                                3145728L,
                                token,
                                fun () ->
                                    Interlocked.Increment(&starts[group[0] / 32]) |> ignore
                                    release.Task
                            )

                        if Interlocked.Increment(&requests) = 2 then
                            submitted.SetResult()

                        ValueTask(pending)
                )

            try
                do! submitted.Task.WaitAsync(timeout)
                Assert.That(Array.sum starts, Is.EqualTo(1))
            finally
                release.TrySetResult() |> ignore

            do! work.WaitAsync(timeout)
            Assert.That(starts, Is.All.EqualTo(1))
        }

    /// Two large groups can overlap, but a third waits until the outstanding groups fit together.
    [<Test>]
    let MixedMetadataReservations () =
        task {
            use groups = new Services.UploadAdmission(16, 2)
            let first = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let second = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let third = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable started = 0

            let hold (gate: TaskCompletionSource<unit>) () =
                Interlocked.Increment(&started) |> ignore
                gate.Task

            let huge = groups.Run(Int64.MaxValue, CancellationToken.None, hold first)
            let medium = groups.Run(3145728L, CancellationToken.None, hold second)
            let small = groups.Run(1048576L, CancellationToken.None, hold third)
            Assert.That(started, Is.EqualTo(2))
            first.SetResult()
            do! huge.WaitAsync(timeout)
            let extra = groups.Run(1L, CancellationToken.None, fun () -> Task.FromResult(42))
            second.SetResult()
            do! medium.WaitAsync(timeout)
            let! result = extra.WaitAsync(timeout)
            Assert.That(started, Is.EqualTo(3))
            Assert.That(result, Is.EqualTo(42))
            third.SetResult()
            do! small.WaitAsync(timeout)
        }

    /// Cancelling a waiting group must leave both reservations in place. A failed group returns its own bytes.
    [<Test>]
    let CancelMetadataWaitAndReleaseFailure () =
        task {
            use groups = new Services.UploadAdmission(16, 2)
            use stop = new CancellationTokenSource()
            let first = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let second = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let a = groups.Run(3145728L, CancellationToken.None, fun () -> first.Task)
            let b = groups.Run(1048576L, CancellationToken.None, fun () -> second.Task)
            let mutable called = false

            let blocked =
                groups.Run(
                    1L,
                    stop.Token,
                    fun () ->
                        called <- true
                        Task.FromResult()
                )

            stop.Cancel()

            try
                do! blocked.WaitAsync(timeout)
                Assert.Fail("Cancelled metadata work ran.")
            with :? OperationCanceledException ->
                ()

            Assert.That(called, Is.False)
            let next = groups.Run(1L, CancellationToken.None, fun () -> Task.FromResult(42))
            Assert.That(next.IsCompleted, Is.False)
            first.SetException(InvalidOperationException("metadata failure"))

            try
                do! a.WaitAsync(timeout)
                Assert.Fail("Lost metadata failure.")
            with :? InvalidOperationException as ex ->
                Assert.That(ex.Message, Is.EqualTo("metadata failure"))

            let! value = next.WaitAsync(timeout)
            Assert.That(value, Is.EqualTo(42))
            second.SetResult()
            do! b.WaitAsync(timeout)
        }

    /// Exercise the grouped path with held callbacks. No metadata or object requests leave this process.
    [<TestCase(24, 1024L, 16, 512)>]
    [<TestCase(8, 1024L, 8, 64)>]
    [<TestCase(24, 60000L, 2, 64)>]
    [<TestCase(24, 900000L, 2, 4)>]
    [<TestCase(24, 9223372036854775807L, 2, 1)>]
    let GroupedAdmission (workers: int, size: int64, expectedGroups: int, expectedFiles: int) =
        task {
            let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let ready = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable issued = 0
            let mutable started = 0
            let count = (expectedGroups + 1) * 32
            let groups = [| 0 .. count - 1 |] |> Array.chunkBySize 32
            let counts = Array.zeroCreate<int> count

            let signal () =
                if
                    Volatile.Read(&issued) >= expectedGroups
                    && Volatile.Read(&started) >= expectedFiles
                then
                    ready.TrySetResult() |> ignore

            let work =
                Services.WholeFileUploadLimit.ForEachGroup(
                    groups,
                    (fun _ -> size),
                    workers,
                    CancellationToken.None,
                    fun limit group token ->
                        Interlocked.Increment(&issued) |> ignore
                        signal ()

                        let jobs =
                            group
                            |> Array.map (fun id ->
                                limit.Run(
                                    size,
                                    token,
                                    fun () ->
                                        Interlocked.Increment(&counts[id]) |> ignore
                                        Interlocked.Increment(&started) |> ignore
                                        signal ()
                                        release.Task
                                ))

                        ValueTask(Task.WhenAll(jobs))
                )

            try
                do! ready.Task.WaitAsync(timeout)
                Assert.That(Volatile.Read(&issued), Is.EqualTo(expectedGroups))
                Assert.That(Volatile.Read(&started), Is.EqualTo(expectedFiles))
            finally
                release.TrySetResult() |> ignore

            do! work.WaitAsync(timeout)
            Assert.That(counts, Is.All.EqualTo(1))
        }
