namespace Grace.Cache.Storage.Tests

open System
open System.IO
open System.Text
open Blake3
open Grace.Cache.Storage
open NUnit.Framework

/// Shares exact tuple construction and isolated durable restart setup for artifact-store tests.
module CacheArtifactStoreTestSupport =

    /// Returns fixed ZIP-shaped bytes used to verify size and digest independently on every test write.
    let payload = Encoding.UTF8.GetBytes("grace-cache-directory-version-zip\n")

    /// Returns the lowercase BLAKE3 digest required by the exact artifact generation.
    let digest (bytes: byte array) =
        use hasher = Hasher.New()
        hasher.Update(bytes)
        let digest = Array.zeroCreate<byte> Hash.Size
        hasher.Finalize(digest)
        Convert.ToHexString(digest).ToLowerInvariant()

    /// Creates one supported exact generation from a stable test seed and byte sequence.
    let createTuple (identitySeed: string) (bytes: byte array) =
        let repositoryId = "11111111-1111-1111-1111-111111111111"

        let directoryVersionId =
            Guid((digest (Encoding.UTF8.GetBytes(identitySeed)))[0..31])
                .ToString("D")

        let blake3 = digest bytes

        {
            Kind = "DirectoryVersionZip"
            CanonicalIdentity = CacheArtifactStore.canonicalIdentity repositoryId directoryVersionId blake3
            RepositoryId = repositoryId
            DirectoryVersionId = directoryVersionId
            ExpectedBlake3 = blake3
        }

    /// Opens an isolated private database and managed artifact root for a single test case.
    let createSession () =
        let databasePath = CacheStoreTestSupport.createDatabasePath ()
        let store = CacheStoreTestSupport.openStore databasePath
        let managedRoot = Path.Combine(Path.GetDirectoryName(databasePath), "managed-artifacts")
        let artifacts = CacheArtifactStore.create store managedRoot
        databasePath, managedRoot, store, artifacts

    /// Reopens the isolated database so tests classify only durable SQLite and filesystem residue.
    let reopen databasePath managedRoot =
        let store = CacheStoreTestSupport.openStore databasePath
        store, CacheArtifactStore.create store managedRoot

    /// Releases the store before deleting all isolated database and managed-root residue.
    let closeSession databasePath store =
        CacheStore.disposeStore store
        CacheStoreTestSupport.deleteDatabasePath databasePath

    /// Supplies a new readable source stream because every commit consumes its input exactly once.
    let source bytes = new MemoryStream(bytes, false)

    /// Return the open GET handle to the test that owns its lifetime.
    let requireStream (result: Result<FileStream, CacheArtifactOutcome>) =
        match result with
        | Ok stream -> stream
        | Error outcome -> failwith $"Expected an open ZIP, got {outcome}."

    /// Requires the expected artifact result while preserving a useful diagnostic for a changed state transition.
    let requireOutcome (expected: CacheArtifactOutcome) (actual: CacheArtifactOutcome) = Assert.That(actual, Is.EqualTo(expected))

    /// Returns verified staged bytes or fails the focused test with the storage rejection.
    let requireStaged result =
        match result with
        | Ok staged -> staged
        | Error message ->
            Assert.Fail($"Expected verified staged bytes, got: {message}")
            Unchecked.defaultof<CacheStagedArtifact>

    /// Maps test-case names to the internal effect seam without making that seam part of the test fixture API.
    let internal failurePoint effectName momentName =
        let effect =
            match effectName with
            | "staging-allocation" -> StagingAllocation
            | "staging-file-creation" -> StagingFileCreation
            | "byte-write-and-close" -> ByteWriteAndClose
            | "blake3-verification" -> Blake3Verification
            | "staging-state-transaction" -> StagingStateTransaction
            | "final-file-publication" -> FinalFilePublication
            | "complete-state-transaction" -> CompleteStateTransaction
            | "terminal-success-publication" -> TerminalSuccessPublication
            | _ -> invalidArg (nameof effectName) "Unknown calibrated effect name."

        let moment =
            match momentName with
            | "before" -> Before
            | "after" -> After
            | _ -> invalidArg (nameof momentName) "Unknown calibrated failure moment."

        { Effect = effect; Moment = moment }

    /// Returns the required restart outcome for one injected effect boundary.
    let expectedRestart effectName momentName =
        match effectName, momentName with
        | "final-file-publication", "after"
        | "complete-state-transaction", _
        | "terminal-success-publication", _ -> "Hit"
        | _ -> "Absent"

/// Holds an open file inside the only staging directory so Windows refuses to delete that directory.
type private StagingDeleteBlocker(managedRoot: string) =
    let stagingRoot = Path.Combine(managedRoot, "staging")
    let mutable held: FileStream option = None

    /// Opens the blocking file once the operation has created its staging directory.
    member _.Hold() =
        if held.IsNone then
            let operationDirectory =
                Directory.GetDirectories(stagingRoot)
                |> Array.exactlyOne

            held <- Some(new FileStream(Path.Combine(operationDirectory, "held.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None))

    /// Closes the blocking file so a later cleanup can succeed.
    member _.Release() =
        held
        |> Option.iter (fun stream -> stream.Dispose())

        held <- None

    interface IDisposable with
        member this.Dispose() = this.Release()

/// Runs one action at the first read, then supplies the payload or throws the action's exception.
type private FirstReadStream(bytes: byte array, onFirstRead: unit -> unit) =
    inherit MemoryStream(bytes, false)
    let mutable started = false

    override _.Read(buffer: byte array, offset: int, count: int) =
        if not started then
            started <- true
            onFirstRead ()

        ``base``.Read(buffer, offset, count)

/// Distinguishes the three finite expected results for conflict-control inputs.
type private ConflictControlExpectation =
    | ShouldConflict
    | ShouldReject
    | ShouldFill

/// Verifies the one-ZIP artifact state machine and finite restart classification table.
[<TestFixture>]
type CacheArtifactStoreTests() =

    /// Start repair after GET selects its ZIP but before it opens the handle. Only the next GET sees the repair.
    [<Test>]
    member _.``repair waits for GET to open the selected ZIP``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let payload = CacheArtifactStoreTestSupport.payload
        let tuple = CacheArtifactStoreTestSupport.createTuple "overlap" payload
        let path = CacheArtifactStore.finalPathForTest artifacts tuple

        /// Copy the GET response after publication has released the store lock.
        let read (stream: FileStream) =
            use buffer = new MemoryStream()
            stream.CopyTo(buffer)
            buffer.ToArray()

        try
            use source = CacheArtifactStoreTestSupport.source payload

            CacheArtifactStore.commit artifacts tuple source
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            let damaged = Array.zeroCreate<byte> payload.Length
            File.WriteAllBytes(path, damaged)
            let _, damage = CacheArtifactStore.inspectForFill artifacts tuple
            use fresh = CacheArtifactStoreTestSupport.source payload

            let staged =
                CacheArtifactStore.stage artifacts tuple fresh
                |> CacheArtifactStoreTestSupport.requireStaged

            use selected = new Threading.ManualResetEventSlim()
            let timeout = TimeSpan.FromSeconds(5.0)

            let repair =
                Threading.Tasks.Task.Run (fun () ->
                    if not (selected.Wait(timeout)) then failwith "GET did not select the ZIP."
                    CacheArtifactStore.publishAfterInspection artifacts damage staged)

            /// Both operations must be registered before GET opens the file. A premature unlock lets repair finish first.
            let beforeOpen () =
                selected.Set()

                if
                    not
                        (
                            Threading.SpinWait.SpinUntil(
                                (fun () ->
                                    repair.IsCompleted
                                    || CacheStore.activeOperationsForTest store = 2),
                                timeout
                            )
                        )
                then
                    failwith "Repair did not reach publication."

            use previous =
                CacheArtifactStore.locateForGetWith beforeOpen artifacts tuple
                |> CacheArtifactStoreTestSupport.requireStream

            repair.GetAwaiter().GetResult()
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            use current =
                CacheArtifactStore.locateForGet artifacts tuple
                |> CacheArtifactStoreTestSupport.requireStream

            Assert.That(read previous, Is.EqualTo<byte>(damaged))
            Assert.That(read current, Is.EqualTo<byte>(payload))
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Model replacement errors on either side of publication using only this test's files.
    [<TestCase("missing")>]
    [<TestCase("damaged")>]
    [<TestCase("installed")>]
    member _.``failed repair recovers only verified final bytes after restart``(residue: string) =
        let databasePath, managedRoot, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let payload = CacheArtifactStoreTestSupport.payload
        let tuple = CacheArtifactStoreTestSupport.createTuple "failed-repair" payload
        let path = CacheArtifactStore.finalPathForTest artifacts tuple

        try
            use source = CacheArtifactStoreTestSupport.source payload

            CacheArtifactStore.commit artifacts tuple source
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            File.WriteAllBytes(path, Array.zeroCreate payload.Length)
            let outcome, damaged = CacheArtifactStore.inspectForFill artifacts tuple
            CacheArtifactStoreTestSupport.requireOutcome Absent outcome

            /// Download a fresh copy through the same staged publication path as the coordinator.
            let stage current =
                use input = CacheArtifactStoreTestSupport.source payload

                CacheArtifactStore.stage current tuple input
                |> CacheArtifactStoreTestSupport.requireStaged

            /// Leave the old file, neither file at the destination, or the installed file before reporting failure.
            let failReplacement staged final =
                match residue with
                | "missing" -> File.Delete(final)
                | "installed" -> File.Move(staged, final, true)
                | _ -> ()

                raise (IOException("Simulated replacement failure."))

            match CacheArtifactStore.publishWithReplacement failReplacement artifacts damaged (stage artifacts) with
            | RecoveryRequired _ -> ()
            | other -> Assert.Fail($"Expected a failed repair, got {other}.")

            CacheStore.disposeStore store
            let reopened, current = CacheArtifactStoreTestSupport.reopen databasePath managedRoot

            try
                match residue, CacheArtifactStore.locateForGet current tuple with
                | "installed", Ok stream ->
                    use found = stream
                    Assert.That(found.Name, Is.EqualTo(path))
                | ("missing"
                  | "damaged"),
                  Error Absent ->
                    let next, previous = CacheArtifactStore.inspectForFill current tuple
                    CacheArtifactStoreTestSupport.requireOutcome Absent next

                    CacheArtifactStore.publishAfterInspection current previous (stage current)
                    |> CacheArtifactStoreTestSupport.requireOutcome Filled
                | _, other -> Assert.Fail($"Unexpected GET after {residue} replacement error: {other}.")

                Assert.That(File.ReadAllBytes(path), Is.EqualTo<byte>(payload))

                CacheArtifactStore.inspect current tuple
                |> CacheArtifactStoreTestSupport.requireOutcome (Hit path)
            finally
                CacheStore.disposeStore reopened
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// An exclusive lock or a missing file produces a GET miss instead of an unhandled open failure.
    [<Test>]
    member _.``GET handles a locked or missing Complete ZIP``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let payload = CacheArtifactStoreTestSupport.payload
        let tuple = CacheArtifactStoreTestSupport.createTuple "granted-get" payload

        try
            use source = CacheArtifactStoreTestSupport.source payload

            CacheArtifactStore.commit artifacts tuple source
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            let path = CacheArtifactStore.finalPathForTest artifacts tuple
            use held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)

            match CacheArtifactStore.locateForGet artifacts tuple with
            | Error (RecoveryRequired _) -> ()
            | Ok stream ->
                stream.Dispose()
                Assert.Fail("GET opened an exclusively locked ZIP.")
            | other -> Assert.Fail($"Unexpected locked GET result {other}.")

            held.Dispose()
            File.Delete(path)

            match CacheArtifactStore.locateForGet artifacts tuple with
            | Error (RecoveryRequired _) -> ()
            | other -> Assert.Fail($"Missing ZIP returned {other}.")
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Verify the file that will be renamed even when the source stream matched the expected hash.
    [<Test>]
    member _.``changed staged bytes cannot be published``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let payload = CacheArtifactStoreTestSupport.payload
        let tuple = CacheArtifactStoreTestSupport.createTuple "changed-stage" payload

        try
            use source = CacheArtifactStoreTestSupport.source payload

            let staged =
                CacheArtifactStore.stage artifacts tuple source
                |> CacheArtifactStoreTestSupport.requireStaged

            File.WriteAllBytes(staged.Path, Array.zeroCreate payload.Length)

            match CacheArtifactStore.publishStaged artifacts staged with
            | Rejected _ -> ()
            | other -> Assert.Fail($"Unexpected publication result {other}.")

            CacheArtifactStore.inspect artifacts tuple
            |> CacheArtifactStoreTestSupport.requireOutcome Absent
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Confirms two network-stage equivalents may overlap before short serialized publication.
    [<Test>]
    member _.``independent staging overlaps and publication serializes exact commits``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()

        let first =
            CacheArtifactStoreTestSupport.createTuple
                "artifact://grace/repositories/11111111-1111-1111-1111-111111111111/directory-version-zips/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"
                CacheArtifactStoreTestSupport.payload

        let second =
            CacheArtifactStoreTestSupport.createTuple
                "artifact://grace/repositories/11111111-1111-1111-1111-111111111111/directory-version-zips/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
                CacheArtifactStoreTestSupport.payload

        try
            use firstSource = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload
            use secondSource = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            let firstStaged =
                CacheArtifactStore.stage artifacts first firstSource
                |> CacheArtifactStoreTestSupport.requireStaged

            let secondStaged =
                CacheArtifactStore.stage artifacts second secondSource
                |> CacheArtifactStoreTestSupport.requireStaged

            CacheArtifactStore.publishStaged artifacts firstStaged
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            CacheArtifactStore.publishStaged artifacts secondStaged
            |> CacheArtifactStoreTestSupport.requireOutcome Filled
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Confirms overlapping exact downloads converge when another publisher commits first.
    [<Test>]
    member _.``duplicate exact staging reports success without replacement``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()

        let tuple =
            CacheArtifactStoreTestSupport.createTuple
                "artifact://grace/repositories/11111111-1111-1111-1111-111111111111/directory-version-zips/cccccccc-cccc-cccc-cccc-cccccccccccc"
                CacheArtifactStoreTestSupport.payload

        try
            use firstSource = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload
            use secondSource = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            let firstStaged =
                CacheArtifactStore.stage artifacts tuple firstSource
                |> CacheArtifactStoreTestSupport.requireStaged

            let secondStaged =
                CacheArtifactStore.stage artifacts tuple secondSource
                |> CacheArtifactStoreTestSupport.requireStaged

            CacheArtifactStore.publishStaged artifacts firstStaged
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            match CacheArtifactStore.publishStaged artifacts secondStaged with
            | Hit _ -> ()
            | outcome -> Assert.Fail($"Expected the duplicate publisher to converge on the exact hit, got {outcome}.")
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Confirms a staging directory that cannot be deleted yet changes no caller's result and is removed by a later operation.
    [<Platform("Win")>]
    [<TestCase("published")>]
    [<TestCase("hash-mismatch")>]
    [<TestCase("source-failure")>]
    member _.``failed staging cleanup preserves results and is retried later``(caseName: string) =
        let databasePath, managedRoot, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let tuple = CacheArtifactStoreTestSupport.createTuple $"cleanup-{caseName}" CacheArtifactStoreTestSupport.payload
        let other = CacheArtifactStoreTestSupport.createTuple $"cleanup-{caseName}-other" CacheArtifactStoreTestSupport.payload

        try
            use blocker = new StagingDeleteBlocker(managedRoot)

            match caseName with
            | "published" ->
                use input = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

                let staged =
                    CacheArtifactStore.stage artifacts tuple input
                    |> CacheArtifactStoreTestSupport.requireStaged

                blocker.Hold()

                CacheArtifactStore.publishStaged artifacts staged
                |> CacheArtifactStoreTestSupport.requireOutcome Filled
            | "hash-mismatch" ->
                use input = new FirstReadStream(Array.append CacheArtifactStoreTestSupport.payload [| 0uy |], blocker.Hold)

                match CacheArtifactStore.stage artifacts tuple input with
                | Error message -> Assert.That(message, Does.Contain("BLAKE3"))
                | Ok _ -> Assert.Fail("Mismatched bytes were accepted.")
            | _ ->
                use input =
                    new FirstReadStream(
                        CacheArtifactStoreTestSupport.payload,
                        fun () ->
                            blocker.Hold()
                            raise (InvalidDataException("source failed"))
                    )

                Assert.Throws<InvalidDataException>(
                    Action (fun () ->
                        CacheArtifactStore.stage artifacts tuple input
                        |> ignore)
                )
                |> ignore

            // The leftover directory must not fail an unrelated operation while it is still held open.
            CacheArtifactStore.inspect artifacts other
            |> CacheArtifactStoreTestSupport.requireOutcome Absent

            Assert.That(Directory.GetFileSystemEntries(Path.Combine(managedRoot, "staging")), Is.Not.Empty)

            blocker.Release()

            CacheArtifactStore.inspect artifacts other
            |> CacheArtifactStoreTestSupport.requireOutcome Absent

            Assert.That(Directory.GetFileSystemEntries(Path.Combine(managedRoot, "staging")), Is.Empty)
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Enumerates each before-and-after interruption at the eight calibrated durable effect boundaries.
    static member FailureCases =
        let effects =
            [
                "staging-allocation"
                "staging-file-creation"
                "byte-write-and-close"
                "blake3-verification"
                "staging-state-transaction"
                "final-file-publication"
                "complete-state-transaction"
                "terminal-success-publication"
            ]

        [
            for effect in effects do
                for moment in [ "before"; "after" ] do
                    TestCaseData(effect, moment)
                        .SetName($"{effect}-{moment}")
        ]

    /// Confirms success publishes verified final bytes and then exposes only an exact Complete hit.
    [<Test>]
    member _.``success publishes verified bytes before the exact Complete state is visible``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let tuple = CacheArtifactStoreTestSupport.createTuple "artifact://grace/root/zip/001" CacheArtifactStoreTestSupport.payload

        try
            use input = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            CacheArtifactStore.commit artifacts tuple input
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            match CacheArtifactStore.inspect artifacts tuple with
            | Hit finalPath ->
                Assert.That(File.Exists(finalPath), Is.True)
                Assert.That(File.ReadAllBytes(finalPath), Is.EqualTo<byte>(CacheArtifactStoreTestSupport.payload))
            | outcome -> Assert.Fail($"Expected a complete local hit, got {outcome}.")

            use retry = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            match CacheArtifactStore.commit artifacts tuple retry with
            | Hit _ -> ()
            | outcome -> Assert.Fail($"Same-tuple retry was not idempotent: {outcome}.")
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Proves all sixteen effect interruptions classify to the exact accepted durable restart result.
    [<TestCaseSource(nameof CacheArtifactStoreTests.FailureCases)>]
    member _.``each injected boundary has the required restart residue``(effectName: string, momentName: string) =
        let databasePath, managedRoot, initialStore, initialArtifacts = CacheArtifactStoreTestSupport.createSession ()
        let tuple = CacheArtifactStoreTestSupport.createTuple $"artifact://grace/root/zip/{effectName}-{momentName}" CacheArtifactStoreTestSupport.payload

        try
            let inject () =
                use input = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

                CacheArtifactStore.commitWithFailure initialArtifacts tuple input (CacheArtifactStoreTestSupport.failurePoint effectName momentName)
                |> ignore

            Assert.Throws<CacheArtifactInjectedFailure>(Action inject)
            |> ignore

            CacheStore.disposeStore initialStore
            let restartedStore, restartedArtifacts = CacheArtifactStoreTestSupport.reopen databasePath managedRoot

            try
                let expected = CacheArtifactStoreTestSupport.expectedRestart effectName momentName

                match expected, CacheArtifactStore.inspect restartedArtifacts tuple with
                | "Absent", Absent
                | "Hit", Hit _ -> ()
                | _, outcome -> Assert.Fail($"Restart classification was {outcome}, expected {expected} for {effectName}/{momentName}.")

                use retryInput = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

                match CacheArtifactStore.commit restartedArtifacts tuple retryInput with
                | Filled
                | Hit _ -> ()
                | outcome -> Assert.Fail($"Retry did not converge for {effectName}/{momentName}: {outcome}.")
            finally
                CacheStore.disposeStore restartedStore
        finally
            CacheStore.disposeStore initialStore
            CacheStoreTestSupport.deleteDatabasePath databasePath

    /// Confirms a mismatched byte stream cannot publish final bytes or Complete state and a later correct retry succeeds.
    [<Test>]
    member _.``integrity mismatch leaves no complete residue and permits a correct retry``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let tuple = CacheArtifactStoreTestSupport.createTuple "artifact://grace/root/zip/integrity" CacheArtifactStoreTestSupport.payload
        let mismatched = Array.append CacheArtifactStoreTestSupport.payload [| 0uy |]

        try
            use invalidInput = CacheArtifactStoreTestSupport.source mismatched

            Assert.Throws<InvalidOperationException>(
                Action (fun () ->
                    CacheArtifactStore.commit artifacts tuple invalidInput
                    |> ignore)
            )
            |> ignore

            CacheArtifactStore.inspect artifacts tuple
            |> CacheArtifactStoreTestSupport.requireOutcome Absent

            Assert.That(File.Exists(CacheArtifactStore.finalPathForTest artifacts tuple), Is.False)

            use validInput = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            CacheArtifactStore.commit artifacts tuple validInput
            |> CacheArtifactStoreTestSupport.requireOutcome Filled
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Confirms immutable tuple differences cannot replace the already completed baseline bytes.
    [<Test>]
    member _.``generation binding and invalid tuple controls preserve completed bytes``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let baseline = CacheArtifactStoreTestSupport.createTuple "artifact://grace/root/zip/001" CacheArtifactStoreTestSupport.payload

        try
            use seed = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            CacheArtifactStore.commit artifacts baseline seed
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            let originalPath = CacheArtifactStore.finalPathForTest artifacts baseline
            let originalBytes = File.ReadAllBytes(originalPath)

            let controls =
                [
                    "digest", { baseline with ExpectedBlake3 = String.replicate 64 "0" }, ShouldReject
                    "repository", { baseline with RepositoryId = "22222222-2222-2222-2222-222222222222" }, ShouldReject
                    "directory-version", { baseline with DirectoryVersionId = "22222222-2222-2222-2222-222222222222" }, ShouldReject
                    "kind", { baseline with Kind = "OtherKind" }, ShouldReject
                    "canonical-identity", { baseline with CanonicalIdentity = "artifact://grace/root/zip/002" }, ShouldReject
                ]

            for name, candidate, expectedKind in controls do
                use input = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

                match expectedKind, CacheArtifactStore.commit artifacts candidate input with
                | ShouldConflict, Conflict _
                | ShouldReject, Rejected _
                | ShouldFill, Filled -> ()
                | _, outcome -> Assert.Fail($"{name} control returned {outcome}.")

                Assert.That(File.ReadAllBytes(originalPath), Is.EqualTo<byte>(originalBytes), $"{name} replaced the original complete bytes.")
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Confirms traversal-shaped identity remains data under the opaque managed artifact root.
    [<Test>]
    member _.``traversal-shaped canonical identity remains an opaque managed filename``() =
        let databasePath, managedRoot, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let tuple = CacheArtifactStoreTestSupport.createTuple "../../outside/evil.zip" CacheArtifactStoreTestSupport.payload

        try
            use input = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            CacheArtifactStore.commit artifacts tuple input
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            let derived = Path.GetFullPath(CacheArtifactStore.finalPathForTest artifacts tuple)

            let expectedRoot =
                Path.GetFullPath(Path.Combine(managedRoot, "artifacts"))
                + string Path.DirectorySeparatorChar

            Assert.That(derived.StartsWith(expectedRoot, StringComparison.Ordinal), Is.True)
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Confirms unrecorded staging residue is deleted rather than becoming a completed artifact.
    [<Test>]
    member _.``unknown partial staging residue is removed without promotion``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let tuple = CacheArtifactStoreTestSupport.createTuple "artifact://grace/root/zip/unknown" CacheArtifactStoreTestSupport.payload

        try
            let unknownPath = CacheArtifactStore.unknownStagingPathForTest artifacts tuple
            File.WriteAllBytes(unknownPath, CacheArtifactStoreTestSupport.payload)

            CacheArtifactStore.inspect artifacts tuple
            |> CacheArtifactStoreTestSupport.requireOutcome Absent

            Assert.That(File.Exists(unknownPath), Is.False)
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store

    /// Confirms a missing Complete file fails closed and cannot be silently replaced.
    [<Test>]
    member _.``complete file disagreement requires local reset and preserves the durable record``() =
        let databasePath, _, store, artifacts = CacheArtifactStoreTestSupport.createSession ()
        let tuple = CacheArtifactStoreTestSupport.createTuple "artifact://grace/root/zip/disagreement" CacheArtifactStoreTestSupport.payload

        try
            use input = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            CacheArtifactStore.commit artifacts tuple input
            |> CacheArtifactStoreTestSupport.requireOutcome Filled

            File.Delete(CacheArtifactStore.finalPathForTest artifacts tuple)

            match CacheArtifactStore.inspect artifacts tuple with
            | RecoveryRequired _ -> ()
            | outcome -> Assert.Fail($"Complete disagreement did not require local reset: {outcome}.")

            use retry = CacheArtifactStoreTestSupport.source CacheArtifactStoreTestSupport.payload

            match CacheArtifactStore.commit artifacts tuple retry with
            | RecoveryRequired _ -> ()
            | outcome -> Assert.Fail($"Complete disagreement was replaced instead of preserved: {outcome}.")
        finally
            CacheArtifactStoreTestSupport.closeSession databasePath store
