namespace Grace.Server.Unit.Tests

open System
open System.Net
open System.Threading
open System.Threading.Tasks
open Grace.Actors
open Grace.Server
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Microsoft.Azure.Cosmos
open NUnit.Framework
open Orleans.Persistence.Cosmos
open Orleans.Runtime

/// Exercises the actor's write and error handlers with inert operations and the pinned Orleans executor.
type DirectoryVersionWriteTests() =
    let options = CosmosGrainStorageOptions()
    do ActorStorage.configureSizeDiagnostics options
    let executor = options.OperationExecutor
    let activity = Guid.NewGuid()
    let current = DirectoryVersion(RepositoryId = Guid.NewGuid(), DirectoryVersionId = Guid.NewGuid(), Sha256Hash = "current")

    /// Keep the attempted version distinct from the actor's last saved version.
    let created count =
        let version = DirectoryVersion(RelativePath = "thousands")
        version.Files.AddRange(Seq.replicate count (FileVersion()))
        Created version

    /// Make a local SDK exception without opening a client.
    let failure status id = CosmosException("inert detail", status, 1234, id, 7.25) :> exn
    let raw = failure HttpStatusCode.RequestEntityTooLarge (string activity)

    /// Fail the test if the operation unexpectedly succeeds.
    let capture (operation: unit -> unit) =
        let mutable caught = None

        try
            operation ()
        with ex ->
            caught <- Some ex

        caught |> Option.defaultWith (fun () -> failwith "Expected a failed write.")

    /// Substitute a faulted task for the SDK call.
    let run ex = executor.ExecuteOperation(Func<unit, Task<string>>(fun () -> Task.FromException<string>(ex)), (), CancellationToken.None)

    /// Observe the exception before the persistence provider applies its general wrapper.
    let rejected event report ex = capture (fun () -> (DirectoryVersionWrite.write event report (fun () -> run ex :> Task)).GetAwaiter().GetResult())

    /// Use the same rethrow as the provider and the same error handler as ApplyEvent.
    let wrapped ex = capture (fun () -> WrappedException.CreateAndRethrow ex)
    let error event ex = DirectoryVersionWrite.error current { Event = event; Metadata = EventMetadata.New "synthetic" "test" } ex

    /// Return the actor's missing-child result without starting a silo.
    let missingChildren (parent: DirectoryVersion) : GraceResult<string> =
        match
            (Grace.Actors.DirectoryVersion.collectChildDirectoryVersionsForValidation (fun _ -> Task.FromResult None) "synthetic" parent)
                .GetAwaiter()
                .GetResult()
        with
        | Ok _ -> failwith "Expected a missing child."
        | Error failure -> Error failure

    /// Use the attempted IDs, since the actor's error describes its previous state.
    let batchFailure (entries: (DirectoryVersion * GraceResult<string>) list) =
        let ids = entries |> Seq.map (fun (version, _) -> version.DirectoryVersionId)

        let results = entries |> Seq.map (fun (version, result) -> Some version, result)

        match Grace.Server.DirectoryVersion.combineSaveDirectoryVersionsResults "synthetic" ids results with
        | Ok _ -> failwith "The rejected save must fail."
        | Error failure -> failure

    /// The message uses the attempted event. The four properties still describe the current actor state and event.
    [<TestCase(5000, "Directory 'thousands' has 5,000 files. That's too many for one directory")>]
    [<TestCase(1, "Directory 'thousands' has 1 file and is too large to save")>]
    [<TestCase(0, "Directory 'thousands' has 0 files and is too large to save")>]
    member _.``Created rejection survives provider wrapping without exposing diagnostics``(count: int, message: string) =
        let event = created count
        let reports = ResizeArray<DirectoryVersionWrite.Diagnostic>()
        let mapped = rejected event reports.Add raw |> wrapped
        let result = error event mapped
        Assert.That(result.Error, Is.EqualTo(message))
        Assert.That(result.Exception.IsDefault(), Is.True)
        Assert.That(result.CorrelationId, Is.EqualTo("synthetic"))
        Assert.That(result.Properties.Count, Is.EqualTo(4))
        Assert.That(result.Properties["RepositoryId"], Is.EqualTo(string current.RepositoryId))
        Assert.That(result.Properties["DirectoryVersionId"], Is.EqualTo(string current.DirectoryVersionId))
        Assert.That(result.Properties["Sha256Hash"], Is.EqualTo("current"))
        Assert.That(result.Properties["DirectoryVersionEventType"], Is.EqualTo("DirectoryVersionEventType.Created"))
        Assert.That(mapped.Message, Is.EqualTo("Cosmos DB rejected the request."))
        Assert.That(mapped.InnerException, Is.Null)
        Assert.That(mapped.Data.Count, Is.Zero)
        Assert.That(reports.Count, Is.EqualTo(1))
        Assert.That(reports[0].Status, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge))
        Assert.That(reports[0].SubStatus, Is.EqualTo(1234))
        Assert.That(reports[0].ActivityId, Is.EqualTo(Some activity))
        Assert.That(reports[0].RequestCharge, Is.EqualTo(7.25))
        Assert.That((error event (AggregateException(mapped))).Error, Is.EqualTo(message))

    /// The block addresses alone fill 2 MiB even though the directory contains only two files.
    [<Test>]
    member _.``a large manifest does not make two files too many for one directory``() =
        let version = DirectoryVersion(RelativePath = "media")
        version.Files.Add(FileVersion(RelativePath = "media/notes.txt"))
        let address = String.replicate 64 "a"
        let blockSize = 1048576L
        let blocks = List.init 32768 (fun index -> ContentBlock.Create(address, int64 index * blockSize, blockSize))
        let manifest = FileManifest.Create("manifest", int64 blocks.Length * blockSize, blocks)
        version.Files.Add(FileVersion(RelativePath = "media/video.bin", Size = manifest.Size, ContentReference = FileContentReference.FileManifest manifest))

        let event = Created version
        let result = error event (rejected event ignore raw |> wrapped)
        Assert.That(result.Error, Is.EqualTo("Directory 'media' has 2 files and is too large to save"))

    /// Only the oversized child explains why both ancestors failed.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.``an oversized child explains its missing parent and root``(jsonProperties: bool) =
        let child = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "src/thousands")
        child.Files.AddRange(Seq.replicate 5000 (FileVersion()))
        let parent = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "src")
        parent.Directories.Add(child.DirectoryVersionId)
        let root = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = ".")
        root.Directories.Add(parent.DirectoryVersionId)
        let event = Created child
        let rejection = error event (rejected event ignore raw |> wrapped)

        if jsonProperties then
            let key = nameof DirectoryVersionEventType
            rejection.Properties[key] <- System.Text.Json.JsonSerializer.SerializeToElement(rejection.Properties[key])

        let result =
            batchFailure
                [
                    child, Error rejection
                    parent, missingChildren parent
                    root, missingChildren root
                ]

        Assert.That(result.Error, Does.Contain("Directory 'src/thousands' has 5,000 files. That's too many for one directory"))
        Assert.That(result.Error, Does.Not.Contain("DirectoryVersion"))
        Assert.That(result.CorrelationId, Is.EqualTo("synthetic"))
        Assert.That(MissingDirectoryVersions.get result, Is.Empty)

    /// An unrelated write failure and a missing child outside the request still need attention.
    [<Test>]
    member _.``a size rejection leaves independent failures and recovery IDs intact``() =
        let child = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "media")
        child.Files.Add(FileVersion())
        let event = Created child
        let rejection = error event (rejected event ignore raw |> wrapped)
        let other = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "other")
        let unrelated = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "unrelated")
        unrelated.Directories.Add(other.DirectoryVersionId)
        let dependent = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "dependent")
        dependent.Directories.Add(child.DirectoryVersionId)
        let mixed = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "mixed")
        let absent = Guid.NewGuid()
        mixed.Directories.AddRange([ child.DirectoryVersionId; absent ])

        let result =
            batchFailure
                [
                    child, Error rejection
                    other, Error(GraceError.Create "unrelated failure" "synthetic")
                    unrelated, missingChildren unrelated
                    dependent, missingChildren dependent
                    mixed, missingChildren mixed
                ]

        Assert.That(result.Error, Does.Contain(rejection.Error))
        Assert.That(result.Error, Does.Contain("unrelated failure"))
        Assert.That(result.Error, Does.Contain("DirectoryVersion 'unrelated'"))
        Assert.That(result.Error, Does.Contain("DirectoryVersion 'mixed'"))
        Assert.That(result.Error, Does.Not.Contain("DirectoryVersion 'dependent'"))
        Assert.That(MissingDirectoryVersions.get result, Is.EqualTo<DirectoryVersionId array>([| absent |]))

    /// Non-size failures must still pass through the existing exception response.
    [<Test>]
    member _.``unrelated failures and mixed causes retain their details``() =
        let event = created 2
        let reports = ResizeArray<DirectoryVersionWrite.Diagnostic>()
        let mapped = rejected event ignore raw
        let timeout = TimeoutException("413") :> exn
        let mixed = AggregateException(mapped, timeout)

        for ex in
            [
                failure HttpStatusCode.NotFound "offline"
                failure HttpStatusCode.Conflict "offline"
                failure HttpStatusCode.PreconditionFailed "offline"
                failure HttpStatusCode.ServiceUnavailable "offline"
                timeout
                AggregateException(raw, timeout)
                mixed
            ] do
            Assert.That(rejected event reports.Add ex, Is.SameAs(ex))
            let result = error event ex
            Assert.That(result.Error, Is.EqualTo(DirectoryVersionError.getErrorMessage DirectoryVersionError.FailedWhileApplyingEvent))
            Assert.That(result.Exception.Message, Is.EqualTo(ex.Message))

        Assert.That(rejected (RecursiveSizeSet 1L) reports.Add raw, Is.SameAs(raw))

        Assert.That((error (RecursiveSizeSet 1L) mapped).Exception.Message, Is.EqualTo(mapped.Message))

        Assert.That((error event raw).Exception.Message, Is.EqualTo(raw.Message))
        Assert.That(reports, Is.Empty)

    /// A bad activity id or a failed logger must not change the rejection.
    [<Test>]
    member _.``invalid activity text is discarded and logging cannot replace the error``() =
        let event = created 2
        let reports = ResizeArray<DirectoryVersionWrite.Diagnostic>()
        let ex = failure HttpStatusCode.RequestEntityTooLarge "inert detail"
        let result = error event (rejected event reports.Add ex)
        Assert.That(result.Exception.IsDefault(), Is.True)
        Assert.That(reports.Count, Is.EqualTo(1))
        Assert.That(reports[0].ActivityId.IsNone, Is.True)

        Assert.That((error event (rejected event (fun _ -> failwith "logger failed") raw)).Error, Is.EqualTo(result.Error))

    /// Suspend two writes, then finish in reverse order with an unrelated call between them.
    [<Test>]
    member _.``shared storage keeps each diagnostic with its own write``() =
        let start id =
            let resume = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let reports = ResizeArray<DirectoryVersionWrite.Diagnostic>()

            let pending =
                DirectoryVersionWrite.write (created 2) reports.Add (fun () ->
                    task {
                        do! resume.Task
                        let! _ = run (failure HttpStatusCode.RequestEntityTooLarge (string id))
                        return ()
                    })

            fun () ->
                resume.SetResult()

                capture (fun () -> pending.GetAwaiter().GetResult()) |> ignore

                Assert.That(reports.Count, Is.EqualTo(1))
                Assert.That(reports[0].ActivityId, Is.EqualTo(Some id))

        let first = start activity
        let second = start (Guid.NewGuid())
        second ()
        Assert.That(capture (fun () -> (run raw).GetAwaiter().GetResult() |> ignore), Is.SameAs(raw))
        first ()

    /// Delegate both overloads to the existing executor, including its retry and cancellation behavior.
    [<Test>]
    member _.``throttled calls retry and canceled calls never start``() =
        let mutable attempts = 0
        let reports = ResizeArray<DirectoryVersionWrite.Diagnostic>()

        let operation =
            Func<string, Task<string>>(fun value ->
                attempts <- attempts + 1

                if attempts = 1 then
                    Task.FromException<string>(failure HttpStatusCode.TooManyRequests "offline")
                else
                    Task.FromResult value)

        let write = DirectoryVersionWrite.write (created 2) reports.Add
        let retry = write (fun () -> executor.ExecuteOperation(operation, "saved") :> Task)
        retry.GetAwaiter().GetResult()
        let token = CancellationToken(true)

        let canceled = capture (fun () -> (write (fun () -> executor.ExecuteOperation(operation, "unused", token) :> Task)).GetAwaiter().GetResult())

        Assert.That((canceled :?> OperationCanceledException).CancellationToken, Is.EqualTo(token))

        Assert.That(attempts, Is.EqualTo(2))
        Assert.That(reports, Is.Empty)

/// Exercise the batch route's per-entry decision with serial actor turns and independently constructed requests.
[<FixtureLifeCycle(LifeCycle.InstancePerTestCase)>]
type DirectoryVersionReplayTests() =
    let repository = Guid.NewGuid()
    let id = Guid.NewGuid()
    let events = ResizeArray<DirectoryVersionEventType>()
    let mutable probes = 0
    let mutable reads = 0
    let mutable commands = 0
    let mutable state = DirectoryVersionDto.Default

    /// Keep the supplied directory hashes unchanged even when a test changes a file.
    let version path =
        let item =
            DirectoryVersion(RepositoryId = repository, DirectoryVersionId = id, RelativePath = ".", Sha256Hash = String('a', 64), Blake3Hash = String('b', 64))

        item.Files.Add(FileVersion(RelativePath = path, Size = 7L, CreatedAt = item.CreatedAt, Sha256Hash = String('c', 64), Blake3Hash = String('d', 64)))
        item

    /// Count actor reads independently of writes.
    let read () =
        reads <- reads + 1
        Task.FromResult state

    /// Simulate the existing actor's duplicate refusal and the fields it sets on a successful write.
    let create (item: DirectoryVersion) () : Task<GraceResult<string>> =
        commands <- commands + 1

        if state.DirectoryVersion.DirectoryVersionId <> Guid.Empty then
            Task.FromResult(Error(GraceError.Create (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryAlreadyExists) "test"))
        else
            let saved = Grace.Actors.DirectoryVersion.normalizeDirectoryVersionForSaveBoundary item
            saved.HashesValidated <- true
            events.Add(Created saved)
            state <- { state with DirectoryVersion = saved }
            Task.FromResult(Ok(GraceReturnValue.Create "created" "test"))

    /// Send the result through the same aggregation as SaveDirectoryVersions.
    let batch entries = Grace.Server.DirectoryVersion.combineSaveDirectoryVersionsResults "test" [ id ] (Seq.concat entries)

    /// Run the route's decision with the supplied create turn.
    let save item turn =
        task {
            let results = System.Collections.Concurrent.ConcurrentQueue<DirectoryVersion option * GraceResult<string>>()

            let exists () =
                probes <- probes + 1
                Task.FromResult(state.DirectoryVersion.DirectoryVersionId <> Guid.Empty)

            do! Grace.Server.DirectoryVersion.saveEntry "test" item exists turn read results
            return results.ToArray()
        }

    /// Hold the first command until the other request has written its event.
    [<TestCase("a", true)>]
    [<TestCase("b", false)>]
    member _.Overlap(path: string, expected: bool) =
        task {
            let pending = version path
            let release = TaskCompletionSource<unit>()

            let delayed () =
                task {
                    do! release.Task
                    return! create pending ()
                }

            let first = save pending delayed
            Assert.That(first.IsCompleted, Is.False)
            let winner = version "a"
            let! second = save winner (create winner)
            release.SetResult(())
            let! result = first
            Assert.That(batch [ second ] |> Result.isOk, Is.True)
            Assert.That(batch [ result ] |> Result.isOk, Is.EqualTo(expected), "overlapping save")
            Assert.That(commands, Is.EqualTo(2))
            Assert.That(events.Count, Is.EqualTo(1))
            Assert.That(state.DirectoryVersion.Files[0].RelativePath, Is.EqualTo("a"))
            Assert.That(batch [ second; result ] |> Result.isOk, Is.EqualTo(expected), "mixed batch")
            Assert.That((probes, reads), Is.EqualTo((2, 1)))
        }

    /// Existing IDs still bypass Create and Get, including the local index conversion and deleted state.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.ExistingIndexResend(deleted: bool) =
        task {
            let original = version "a"
            original.Files[0].ContentReference <- FileContentReference.FileManifest FileManifest.Default
            let! fresh = save original (create original)
            Assert.That(batch [ fresh ] |> Result.isOk, Is.True)
            Assert.That((probes, commands, reads, events.Count), Is.EqualTo((1, 1, 0, 1)))

            if deleted then
                state <- { state with DeletedAt = Some original.CreatedAt }

            let local = original.ToLocalDirectoryVersion DateTime.UnixEpoch
            let resend = local.ToDirectoryVersion
            Assert.That(resend.CreatedAt, Is.Not.EqualTo(original.CreatedAt))
            Assert.That(resend.Files[0].ContentReference, Is.EqualTo(FileContentReference.WholeFileContent))

            for item in [ version "a"; resend; version "different" ] do
                let! result = save item (create item)
                Assert.That(result, Is.Empty)
                Assert.That(batch [ result ] |> Result.isOk, Is.True)

            Assert.That((probes, commands, reads, events.Count), Is.EqualTo((4, 1, 0, 1)))
            Assert.That(state.DeletedAt.IsSome, Is.EqualTo(deleted))
            Assert.That(state.DirectoryVersion.Files[0].ContentReference, Is.EqualTo(original.Files[0].ContentReference))
        }

    /// A missing hash must still fail before Create. Changed child IDs must fail after a race.
    [<Test>]
    member _.ValidateAndCompareChildren() =
        task {
            let invalid = version "a"
            invalid.Blake3Hash <- ""
            let! refused = save invalid (create invalid)
            Assert.That(batch [ refused ] |> Result.isError, Is.True)
            Assert.That((commands, reads), Is.EqualTo((0, 0)))
            let original = version "a"
            let child = Guid.NewGuid()
            original.Directories.Add(child)
            let changed = version "a"
            changed.Directories.Add(Guid.NewGuid())

            let compete () =
                task {
                    let! _ = create original ()
                    return! create changed ()
                }

            let! result = save changed compete
            Assert.That(batch [ result ] |> Result.isError, Is.True, "changed child")
            Assert.That(state.DirectoryVersion.Directories[0], Is.EqualTo(child))
            Assert.That(events.Count, Is.EqualTo(1))
        }

    /// An unrelated create failure must survive even if another writer succeeds.
    [<Test>]
    member _.PreserveFailure() =
        task {
            let item = version "a"

            let fail () =
                task {
                    let! _ = create item ()
                    return Error(GraceError.Create "validation failed" "test")
                }

            let! result = save item fail
            Assert.That(batch [ result ] |> Result.isError, Is.True)
            Assert.That(reads, Is.Zero)
        }
