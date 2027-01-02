namespace Grace.Server.Tests

open Grace.Types.Common
open Grace.Types.RepositoryContentCounter
open Grace.Types.Usage
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks

module MeterCounter = Grace.Actors.RepositoryContentCounter
module Meter = Grace.Actors.RepositoryStorageMeter
module ByteTime = Grace.Operations.Data.StorageByteTime

/// Records the messages one component logs.
type internal MeterTestLogger() =
    let messages = List<string>()

    member _.Messages = messages

    interface ILogger with
        member _.BeginScope _ = null
        member _.IsEnabled _ = true
        member _.Log(level, _, state, error, formatter) = messages.Add($"{level}: {formatter.Invoke(state, error)}")

/// Durable counter snapshots for one repository, changed only through the counter's own decision and release functions.
type internal MeterTestCounters(repositoryId: RepositoryId) =
    let counters = Dictionary<Meter.CounterTarget, RepositoryContentCounterDto>()

    let metadata =
        {
            Timestamp = Instant.FromUtc(2026, 11, 28, 12, 0)
            CorrelationId = "storage-meter-test"
            Principal = "tester"
            ClientType = None
            Properties = Dictionary<string, string>()
        }

    member _.Get target =
        match counters.TryGetValue target with
        | true, counter -> counter
        | _ -> RepositoryContentCounterDto.Default

    /// Runs one counter command the way a save or a release does; the result is what the counter persists.
    member this.Handle (target: Meter.CounterTarget) command =
        match MeterCounter.decideCommand Seq.empty (this.Get target) command metadata with
        | Ok decision ->
            counters[target] <- decision.Counter
            decision
        | Error error -> failwith error.Error

    member this.Add (storagePoolId, manifestAddress) operationId size =
        this.Handle
            (storagePoolId, manifestAddress)
            (RepositoryContentCounterCommand.AddReference(operationId, repositoryId, storagePoolId, manifestAddress, size))

    member this.Remove (storagePoolId, manifestAddress) operationId =
        this.Handle
            (storagePoolId, manifestAddress)
            (RepositoryContentCounterCommand.RemoveReference(operationId, repositoryId, storagePoolId, manifestAddress))

    /// Applies a repair-only count replacement.
    member this.Repair (storagePoolId, manifestAddress) rebuiltCount =
        let current = this.Get(storagePoolId, manifestAddress)

        let command =
            {
                OperationId = MeterCounter.repairOperationId repositoryId storagePoolId manifestAddress current.Revision rebuiltCount
                RepositoryId = repositoryId
                StoragePoolId = storagePoolId
                ManifestAddress = manifestAddress
                ExpectedRevision = current.Revision
                RebuiltCount = rebuiltCount
            }

        match MeterCounter.decideRepairForKey None current command metadata with
        | Ok decision -> counters[(storagePoolId, manifestAddress)] <- decision.Counter
        | Error error -> failwith error.Error

    member this.Release target revisions = counters[target] <- MeterCounter.releaseMeterChanges revisions (this.Get target)

    member _.Targets = counters.Keys |> Seq.toList

    member _.PendingCount =
        counters.Values
        |> Seq.sumBy (fun counter -> counter.PendingMeterChanges.Length)

    /// Whether every counter's stored count, which the meter's query filters on, matches its pending list.
    member _.StoredCountsMatch =
        counters.Values
        |> Seq.forall (fun counter -> counter.PendingMeterChangeCount = counter.PendingMeterChanges.Length)

    /// The retained bytes Grace's own retention state has: the recorded size of every counter above zero.
    member _.Expected =
        counters.Values
        |> Seq.sumBy (fun counter -> if counter.Count > 0L then counter.LogicalSize else 0L)

/// Stores one meter document with an ETag, the way Orleans grain storage does: a write must name the current version.
type internal MeterTestStore() =
    member val Stored = RepositoryStorageMeterDto.Default with get, set
    member val Version = 0 with get, set

    /// Writes when `expectedVersion` is current; otherwise fails the version check, as Cosmos does on an ETag mismatch.
    member this.Write (expectedVersion: int) (next: RepositoryStorageMeterDto) =
        if expectedVersion <> this.Version then
            invalidOp $"ETag mismatch: wrote against version {expectedVersion}, storage holds {this.Version}."

        this.Stored <- next
        this.Version <- this.Version + 1

/// Covers the storage meter's sweep against the counter's real transitions, with failures injected at each step.
[<Parallelizable(ParallelScope.All)>]
type RepositoryStorageMeterTests() =
    let repositoryId = Guid.Parse("6d1c0e43-3a51-4b36-9a06-3f0d46f1d2c1")
    let manifestA: Meter.CounterTarget = "pool-main", "manifest:blake3:alpha"
    let manifestB: Meter.CounterTarget = "pool-main", "manifest:blake3:beta"

    /// Builds sweep dependencies over the counters. `faults` names the step that fails the next time it runs.
    let dependencies (counters: MeterTestCounters) (persisted: RepositoryStorageMeterDto ref) (faults: HashSet<string>) : Meter.SweepDependencies =
        {
            Collect =
                fun target ->
                    task {
                        if faults.Remove "collect" then failwith "counter unavailable"
                        return (counters.Get target).PendingMeterChanges
                    }
            Release =
                fun target revisions ->
                    task {
                        if faults.Remove "release-before" then failwith "release never ran"
                        counters.Release target revisions

                        if faults.Remove "release-response-lost" then
                            failwith "release ran, response lost"
                    }
            Persist =
                fun next ->
                    task {
                        if faults.Remove "persist" then failwith "meter storage unavailable"
                        persisted.Value <- next
                    }
            Record = fun _ _ -> Task.CompletedTask
            ReportUnreached = fun _ _ -> ()
        }

    /// Sweeps from the meter's persisted state, the way a fresh activation does after a restart.
    let sweepAfterRestart counters persisted faults = Meter.sweepWith (dependencies counters persisted faults) persisted.Value counters.Targets

    /// Heals every fault and sweeps until nothing is pending or applied-unreleased.
    let quiesce (counters: MeterTestCounters) (persisted: RepositoryStorageMeterDto ref) =
        task {
            let mutable rounds = 0

            while (counters.PendingCount > 0
                   || not persisted.Value.AppliedChanges.IsEmpty)
                  && rounds < 10 do
                let! _ = sweepAfterRestart counters persisted (HashSet())
                rounds <- rounds + 1
        }

    /// Builds sweep dependencies whose releases can be switched off and whose writes fail above `maxStoredIds` ids, the
    /// way Cosmos refuses a document over its item limit.
    let limitedDependencies
        (counters: MeterTestCounters)
        (persisted: RepositoryStorageMeterDto ref)
        (releasesWork: bool ref)
        (maxStoredIds: int)
        (largestWrite: int ref)
        : Meter.SweepDependencies
        =
        {
            Collect = fun target -> Task.FromResult (counters.Get target).PendingMeterChanges
            Release =
                fun target revisions ->
                    task {
                        if not releasesWork.Value then failwith "counter cannot release"
                        counters.Release target revisions
                    }
            Persist =
                fun next ->
                    task {
                        if next.AppliedChanges.Length > maxStoredIds then
                            failwith "request entity too large"

                        largestWrite.Value <- max largestWrite.Value next.AppliedChanges.Length
                        persisted.Value <- next
                    }
            Record = fun _ _ -> Task.CompletedTask
            ReportUnreached = fun _ _ -> ()
        }

    /// Selects the server's writer from synthetic settings, never the developer's own.
    let selectWriter (localOnly: string) (connectionString: string) isDevelopment isTesting (logger: ILogger) =
        let settings =
            [
                Grace.Shared.Constants.EnvironmentVariables.OperationsSqlLocalOnly, localOnly
                Grace.Shared.Constants.EnvironmentVariables.OperationsSqlConnectionString, connectionString
            ]
            |> List.map (fun (name, value) -> KeyValuePair(Grace.Shared.Utilities.getConfigKey name, value))

        let configuration =
            ConfigurationBuilder()
                .AddInMemoryCollection(settings)
                .Build()

        let loggerFactory =
            { new ILoggerFactory with
                member _.AddProvider _ = ()
                member _.CreateLogger _ = logger
                member _.Dispose() = ()
            }

        Grace.Server.Application.selectRecordChanges configuration isDevelopment isTesting loggerFactory

    /// A removal just before midnight keeps its sign and full counter time in the SQL parameter.
    [<Test>]
    member _.``the SQL batch preserves a removal at the UTC day boundary``() =
        let instant =
            Instant.FromUtc(2026, 12, 12, 0, 0)
            - Duration.FromNanoseconds(1L)

        let change = { Revision = 42L; LogicalBytesDelta = -99L; RecordedAt = instant }

        let batch =
            [
                Meter.changeId manifestA change, change
            ]

        use json = System.Text.Json.JsonDocument.Parse(Grace.Server.Application.storageChangeJson batch: string)
        Assert.That(json.RootElement.GetArrayLength(), Is.EqualTo 1)
        let row = json.RootElement[0]
        Assert.That(row.GetProperty("StoragePoolId").GetString(), Is.EqualTo(fst manifestA))
        Assert.That(row.GetProperty("ManifestAddress").GetString(), Is.EqualTo(snd manifestA))
        Assert.That(row.GetProperty("Revision").GetInt64(), Is.EqualTo 42L)
        Assert.That(row.GetProperty("LogicalBytesDelta").GetInt64(), Is.EqualTo -99L)
        Assert.That(row.GetProperty("RecordedAtSeconds").GetInt64(), Is.EqualTo(instant.ToUnixTimeSeconds()))

        Assert.That(
            row
                .GetProperty("RecordedAtNanoseconds")
                .GetInt32(),
            Is.EqualTo 999999999
        )

    /// Missing configuration must leave the original change pending and hinted for a later sweep.
    [<Test>]
    member _.``missing Operations SQL cannot advance the meter or release the counter``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            counters.Add manifestA "add" 100L |> ignore
            let pending = (counters.Get manifestA).PendingMeterChanges
            let persisted = ref { RepositoryStorageMeterDto.Default with RepositoryId = repositoryId }
            let hints = HashSet [ manifestA ]
            let writer = Grace.Operations.Data.OperationsStorageChanges(null)

            let deps =
                { dependencies counters persisted (HashSet()) with
                    Record = fun repo batch -> writer.RecordAsync(repo, Grace.Server.Application.storageChangeJson batch, Threading.CancellationToken.None)
                }

            let retry () = Meter.sweepHinted hints (Meter.sweepWith deps persisted.Value) [ manifestA ]

            for _ in 1..2 do
                let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> retry () :> Task)
                Assert.That(error.Message, Does.Contain "Operations SQL")
                Assert.That(hints, Does.Contain manifestA)
                Assert.That(persisted.Value.RetainedManifestBytes, Is.Zero)
                Assert.That(persisted.Value.AppliedChanges, Is.Empty)
                Assert.That((counters.Get manifestA).PendingMeterChanges, Is.EqualTo pending)

            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 100L)
            Assert.That(counters.PendingCount, Is.Zero)
        }

    // The ways local-only mode without Operations SQL could fail (Issue #1939), listed before it was written:
    //   1. The sweep still needs SQL, so counters keep their pending changes and permanent deletion can never clear them.
    //   2. Skipping history also skips the current total.
    //   3. The server logs the skip for every batch, or never.
    //   4. Leaving out the connection string turns the mode on by itself.
    //   5. A deployed server accepts the setting.
    //   6. A server with a connection string silently drops history because the setting is also on.

    /// Failures 1, 2 and 3. Two sweeps drain their counters and keep the total, and only the first logs.
    [<Test>]
    member _.``local-only mode drains counters without SQL and logs the missing history once``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref { RepositoryStorageMeterDto.Default with RepositoryId = repositoryId }
            let logger = MeterTestLogger()
            let record = selectWriter "true" null true true logger

            let deps = { dependencies counters persisted (HashSet()) with Record = record Threading.CancellationToken.None }

            for operationId, size in [ "first", 100L; "second", 40L ] do
                let target = if operationId = "first" then manifestA else manifestB
                counters.Add target operationId size |> ignore
                let! _ = Meter.sweepWith deps persisted.Value [ target ]
                Assert.That(counters.PendingCount, Is.Zero)

            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 140L)
            Assert.That(persisted.Value.AppliedChanges, Is.Empty)
            Assert.That(logger.Messages, Has.Count.EqualTo 1)
            Assert.That(logger.Messages[0], Does.StartWith "Warning:")
            Assert.That(logger.Messages[0], Does.Contain "Unknown")
        }

    /// Failures 5 and 6. Only a local development server without a connection string may skip history.
    [<TestCase(true, true, null, true)>]
    [<TestCase(true, true, " ", true)>]
    [<TestCase(true, false, null, false)>]
    [<TestCase(false, true, null, false)>]
    [<TestCase(false, false, null, false)>]
    [<TestCase(true, true, "Server=dev.invalid;Database=dev", false)>]
    member _.``only a local development server without a connection string accepts local-only mode``
        (
            isDevelopment: bool,
            isTesting: bool,
            connectionString: string,
            accepted: bool
        ) =
        let select () =
            selectWriter "true" connectionString isDevelopment isTesting NullLogger.Instance
            |> ignore

        if accepted then
            Assert.DoesNotThrow(fun () -> select ())
        else
            let error = Assert.Throws<InvalidOperationException>(fun () -> select ())
            Assert.That(error.Message, Does.Contain Grace.Shared.Constants.EnvironmentVariables.OperationsSqlLocalOnly)
            Assert.That(error.Message, Does.Not.Contain "dev.invalid")

    /// Failure 4. Without the explicit setting, the server selects the SQL writer, which refuses a missing connection string.
    [<TestCase(null)>]
    [<TestCase("false")>]
    member _.``a missing connection string selects the SQL writer unless local-only mode is explicit``(localOnly: string) =
        task {
            let logger = MeterTestLogger()
            let record = selectWriter localOnly null true true logger
            let change = { Revision = 1L; LogicalBytesDelta = 100L; RecordedAt = Instant.FromUtc(2026, 12, 12, 0, 0) }

            let batch =
                [
                    Meter.changeId manifestA change, change
                ]

            let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> record Threading.CancellationToken.None repositoryId batch)
            Assert.That(error.Message, Does.Contain "Operations SQL")
            Assert.That(logger.Messages, Is.Empty)
        }

    /// SQL failure, lost acknowledgement and a failed meter write all leave the counter batch replayable.
    [<TestCase("sql")>]
    [<TestCase("lost")>]
    [<TestCase("persist")>]
    member _.``a sweep retains the batch before saving or releasing it``(failure: string) =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref { RepositoryStorageMeterDto.Default with RepositoryId = repositoryId }
            let otherPool = "other", snd manifestA
            let targets = [ manifestA; manifestB; otherPool ]
            let rows = Dictionary<Guid * RepositoryStorageMeterChangeId, RepositoryStorageMeterChange>()
            let mutable calls = 0
            let mutable acknowledged = false
            let faults = HashSet [ failure; "release-before" ]
            let original = dependencies counters persisted faults

            let deps =
                { original with
                    Record =
                        fun repo batch ->
                            task {
                                calls <- calls + 1
                                Assert.That(repo, Is.EqualTo repositoryId)
                                Assert.That(batch.Length, Is.EqualTo 4)
                                if faults.Remove "sql" then raise (TimeoutException())

                                for id, change in batch do
                                    rows.TryAdd((repo, id), change) |> ignore

                                if faults.Remove "lost" then raise (TimeoutException())
                                acknowledged <- true
                            }
                    Persist =
                        fun next ->
                            if not acknowledged then invalidOp "meter saved before acknowledgement"
                            original.Persist next
                }

            for target in targets do
                counters.Add target "add" 100L |> ignore

            counters.Remove manifestA "remove" |> ignore

            let pending =
                targets
                |> List.map (fun target -> target, (counters.Get target).PendingMeterChanges)

            let sweep () = Meter.sweepWith deps persisted.Value (manifestA :: targets)

            if failure = "persist" then
                let! error = Assert.ThrowsAsync<Exception>(fun () -> sweep () :> Task)
                Assert.That(error.Message, Is.EqualTo "meter storage unavailable")
            else
                let! _ = Assert.ThrowsAsync<TimeoutException>(fun () -> sweep () :> Task)
                ()

            Assert.That(calls, Is.EqualTo 1)
            Assert.That(rows.Count, Is.EqualTo(if failure = "sql" then 0 else 4))
            Assert.That(persisted.Value.RetainedManifestBytes, Is.Zero)
            Assert.That(counters.PendingCount, Is.EqualTo 4)
            let! _ = sweep ()
            Assert.That(counters.PendingCount, Is.GreaterThan 0)
            let! _ = sweep ()
            Assert.That(calls, Is.EqualTo 2)
            Assert.That(rows.Count, Is.EqualTo 4)

            for (pool, address), changes in pending do
                for change in changes do
                    let key = repositoryId, { StoragePoolId = pool; ManifestAddress = address; Revision = change.Revision }
                    Assert.That(rows[key], Is.EqualTo change)

            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 200L)
            Assert.That(persisted.Value.AppliedChanges, Is.Empty)
            Assert.That(counters.PendingCount, Is.Zero)
        }

    /// #1361: 40 bytes kept for ten seconds leave the total at zero, so only the two delivered rows show they were ever
    /// held. Delivery fails before the ledger commits, after it commits, or at the meter's own write. The next sweep reads
    /// the counter's stored document again and must send both signed changes with their original instants. The in-memory
    /// ledger follows the SQL insert's rule: an exact replay adds nothing and a different payload for a stored key fails.
    /// A missing pair must not look like an idle day. Losing an acknowledgement must not double the 400 byte-seconds.
    [<TestCase("sql")>]
    [<TestCase("lost")>]
    [<TestCase("persist")>]
    member _.``opposite changes ten seconds apart are redelivered with their original instants``(failure: string) =
        task {
            let retainedAt =
                Instant
                    .FromUtc(2026, 12, 12, 10, 0)
                    .PlusNanoseconds(123_456_700L)

            let releasedAt = retainedAt + Duration.FromSeconds 10L
            let storagePoolId, manifestAddress = manifestA

            let metadata =
                {
                    Timestamp = Instant.FromUtc(2001, 1, 1, 0, 0)
                    CorrelationId = "offline-delivery-test"
                    Principal = "tester"
                    ClientType = None
                    Properties = Dictionary<string, string>()
                }

            // The counter reads the system clock when it decides. Applying its own events at a chosen instant through the
            // same UpdateDto call gives the ten-second interval without waiting for it.
            let applyAt instant command counter =
                match MeterCounter.decideCommand Seq.empty counter command metadata with
                | Ok decision ->
                    decision.Events
                    |> List.fold (fun current event -> RepositoryContentCounterDto.UpdateDto instant event current) counter
                | Error error -> failwith error.Error

            let store counter = ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState counter)

            let document =
                RepositoryContentCounterDto.Default
                |> applyAt retainedAt (RepositoryContentCounterCommand.AddReference("keep", repositoryId, storagePoolId, manifestAddress, 40L))
                |> applyAt releasedAt (RepositoryContentCounterCommand.RemoveReference("release", repositoryId, storagePoolId, manifestAddress))
                |> store
                |> ref

            let load () =
                (ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState> document.Value)
                    .Counter

            let stored = document.Value
            let persisted = ref { RepositoryStorageMeterDto.Default with RepositoryId = repositoryId }
            let faults = HashSet [ failure ]
            let deliveries = List<string>()
            let ledger = Dictionary<string * string * int64, int64 * Instant>()

            // Keep the original pending pair so releasing the counter cannot make an empty ledger look complete.
            let expected = (load ()).PendingMeterChanges

            /// Models coverage only for this one counter with a known zero opening and two expected changes.
            let usage () =
                let delivered =
                    expected
                    |> List.forall (fun change ->
                        match ledger.TryGetValue((storagePoolId, manifestAddress, change.Revision)) with
                        | true, value -> value = (change.LogicalBytesDelta, change.RecordedAt)
                        | _ -> false)

                let changes: ByteTime.StorageChange list =
                    [
                        for KeyValue ((_, _, revision), (delta, instant)) in ledger ->
                            {
                                Revision = revision
                                LogicalBytesDelta = delta
                                RecordedAtSeconds = instant.ToUnixTimeSeconds()
                                RecordedAtNanoseconds = instant.InUtc().NanosecondOfSecond
                            }
                    ]

                let history: ByteTime.CounterHistory = { Opening = Some { AtRevision = 0L; RetainedBytes = 0L }; Changes = changes }
                ByteTime.calculateDay (DateOnly(2026, 12, 12)) delivered [ history ]

            let tenSeconds = ByteTime.Known 400_000_000_000I
            Assert.That(usage (), Is.EqualTo ByteTime.Unknown)

            /// Commits one encoded batch as the SQL statement does, or changes nothing.
            let commit (payload: string) =
                use json = System.Text.Json.JsonDocument.Parse payload

                let rows =
                    [
                        for row in json.RootElement.EnumerateArray() ->
                            (row.GetProperty("StoragePoolId").GetString(),
                             row.GetProperty("ManifestAddress").GetString(),
                             row.GetProperty("Revision").GetInt64()),
                            (row.GetProperty("LogicalBytesDelta").GetInt64(),
                             Instant
                                 .FromUnixTimeSeconds(row.GetProperty("RecordedAtSeconds").GetInt64())
                                 .PlusNanoseconds(
                                     row
                                         .GetProperty("RecordedAtNanoseconds")
                                         .GetInt64()
                                 ))
                    ]

                for key, value in rows do
                    match ledger.TryGetValue key with
                    | true, existing when existing <> value -> invalidOp $"Conflicting payload for {key}."
                    | _ -> ()

                rows
                |> List.iter (fun (key, value) -> ledger[key] <- value)

            let deps: Meter.SweepDependencies =
                {
                    Collect = fun _ -> Task.FromResult (load ()).PendingMeterChanges
                    Release =
                        fun _ revisions ->
                            document.Value <-
                                load ()
                                |> MeterCounter.releaseMeterChanges revisions
                                |> store

                            Task.CompletedTask
                    Record =
                        fun _ batch ->
                            task {
                                let payload = Grace.Server.Application.storageChangeJson batch
                                deliveries.Add payload
                                use encoded = System.Text.Json.JsonDocument.Parse payload
                                Assert.That(encoded.RootElement.GetArrayLength(), Is.EqualTo 2, "Each payload must hold exactly two rows.")
                                if faults.Remove "sql" then raise (TimeoutException "SQL unavailable")
                                commit payload
                                if faults.Remove "lost" then raise (TimeoutException "SQL acknowledgement lost")
                            }
                    Persist =
                        fun next ->
                            task {
                                if faults.Remove "persist" then
                                    raise (TimeoutException "meter storage unavailable")

                                persisted.Value <- next
                            }
                    ReportUnreached = fun _ ex -> raise ex
                }

            let sweep () = Meter.sweepWith deps persisted.Value [ manifestA ]

            let! _ = Assert.ThrowsAsync<TimeoutException>(fun () -> sweep () :> Task)
            Assert.That(ledger.Count, Is.EqualTo(if failure = "sql" then 0 else 2))
            Assert.That(usage (), Is.EqualTo(if failure = "sql" then ByteTime.Unknown else tenSeconds))
            Assert.That(document.Value, Is.EqualTo stored, "A failed delivery must leave the stored counter unchanged.")
            Assert.That((load ()).PendingMeterChangeCount, Is.EqualTo 2, "The pending query must still find a pair that sums to zero.")

            let! recovered = sweep ()
            Assert.That(recovered.Unreached, Is.Empty)
            Assert.That(deliveries.Count, Is.EqualTo 2)
            Assert.That(deliveries[1], Is.EqualTo deliveries[0], "The retry must send the original payload.")
            Assert.That(ledger.Count, Is.EqualTo 2)
            Assert.That(ledger[(storagePoolId, manifestAddress, 1L)], Is.EqualTo((40L, retainedAt)))
            Assert.That(ledger[(storagePoolId, manifestAddress, 2L)], Is.EqualTo((-40L, releasedAt)))
            Assert.That(usage (), Is.EqualTo tenSeconds)
            Assert.That(persisted.Value.RetainedManifestBytes, Is.Zero)
            Assert.That(persisted.Value.AppliedChanges, Is.Empty)
            Assert.That((load ()).PendingMeterChanges, Is.Empty)
        }

    /// #1362: a change recorded on the last clock tick of a UTC day stays in that day when its release and its replay
    /// happen after midnight. The first sweep delivers and saves the change, then the release fails. Both documents are
    /// read back from their stored JSON before the caller replays the add and the next sweep retries the release. The
    /// change must be delivered once, with its original id and instant.
    [<Test>]
    member _.``a replay after midnight keeps the change recorded on the previous day's last tick``() =
        task {
            let midnight = Instant.FromUtc(2026, 12, 12, 0, 0)
            let recordedAt = midnight - Duration.FromTicks 1L
            let storagePoolId, manifestAddress = manifestA
            let expected = { Revision = 1L; LogicalBytesDelta = 40L; RecordedAt = recordedAt }
            let expectedId = { StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; Revision = 1L }
            let expectedBatch: Meter.ChangeBatch = [ expectedId, expected ]

            /// Runs the same add through the counter's own decision, which reads the system clock.
            let decideAdd counter =
                let metadata =
                    {
                        Timestamp = Instant.FromUtc(2001, 1, 1, 0, 0)
                        CorrelationId = "midnight-replay-test"
                        Principal = "tester"
                        ClientType = None
                        Properties = Dictionary<string, string>()
                    }

                let command = RepositoryContentCounterCommand.AddReference("keep", repositoryId, storagePoolId, manifestAddress, 40L)

                match MeterCounter.decideCommand Seq.empty counter command metadata with
                | Ok decision -> decision
                | Error error -> failwith error.Error

            let storeCounter counter = ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState counter)

            // Applying the add's own events through UpdateDto records it at the chosen tick without waiting for midnight.
            let counterDocument =
                (decideAdd RepositoryContentCounterDto.Default)
                    .Events
                |> List.fold (fun current event -> RepositoryContentCounterDto.UpdateDto recordedAt event current) RepositoryContentCounterDto.Default
                |> storeCounter
                |> ref

            let meterDocument = ref (ActorTestHarness.toCosmosGrainDocument { RepositoryStorageMeterDto.Default with RepositoryId = repositoryId })

            let loadCounter () =
                (ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState> counterDocument.Value)
                    .Counter

            let loadMeter () = ActorTestHarness.fromCosmosGrainDocument<RepositoryStorageMeterDto> meterDocument.Value
            let deliveries = List<Meter.ChangeBatch>()
            let steps = List<string>()
            let mutable releaseFails = true

            let deps: Meter.SweepDependencies =
                {
                    Collect = fun _ -> Task.FromResult (loadCounter ()).PendingMeterChanges
                    Record =
                        fun _ batch ->
                            steps.Add "deliver"
                            deliveries.Add batch
                            Task.CompletedTask
                    Persist =
                        fun next ->
                            steps.Add "save"
                            meterDocument.Value <- ActorTestHarness.toCosmosGrainDocument next
                            Task.CompletedTask
                    Release =
                        fun _ revisions ->
                            steps.Add "release"

                            if releaseFails then
                                Task.FromException(TimeoutException "counter unavailable")
                            else
                                counterDocument.Value <-
                                    loadCounter ()
                                    |> MeterCounter.releaseMeterChanges revisions
                                    |> storeCounter

                                Task.CompletedTask
                    ReportUnreached = fun _ ex -> raise ex
                }

            /// Sweeps from the stored meter document, as a new activation would.
            let sweep () = Meter.sweepWith deps (loadMeter ()) [ manifestA ]

            let! _ = sweep ()

            Assert.That(
                steps,
                Is.EqualTo [ "deliver"
                             "save"
                             "release" ],
                "The release must fail after the delivery and the save."
            )

            Assert.That((loadMeter ()).RetainedManifestBytes, Is.EqualTo 40L)
            Assert.That((loadMeter ()).AppliedChanges, Is.EqualTo [ expectedId ])
            Assert.That((loadCounter ()).PendingMeterChanges, Is.EqualTo [ expected ])

            // The chosen midnight has passed, so the clock the counter reads during this replay is after it.
            Assert.That(SystemClock.Instance.GetCurrentInstant(), Is.GreaterThan midnight)
            let beforeReplay = counterDocument.Value
            let replay = decideAdd (loadCounter ())
            counterDocument.Value <- storeCounter replay.Counter
            Assert.That(replay.WasIdempotentReplay, Is.True)
            Assert.That(counterDocument.Value, Is.EqualTo beforeReplay, "The replay must not change the count, the change id or its instant.")

            releaseFails <- false
            let! recovered = sweep ()
            Assert.That(recovered.Unreached, Is.Empty)
            Assert.That(deliveries, Is.EqualTo [ expectedBatch ], "The change must be delivered once, with its original id and instant.")
            Assert.That((loadMeter ()).RetainedManifestBytes, Is.EqualTo 40L)
            Assert.That((loadMeter ()).AppliedChanges, Is.Empty)
            Assert.That((loadCounter ()).PendingMeterChanges, Is.Empty)
            Assert.That((loadCounter ()).PendingMeterChangeCount, Is.Zero)
        }

    /// Done-when check: a replayed counter intent plus a meter restart must not double count.
    [<Test>]
    member _.``replaying a counter add and restarting the meter counts the change once``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default

            let first = counters.Add manifestA "directory-version:root:add" 2765L
            Assert.That(first.Intents, Is.Not.Empty, "The keep should emit the counter's zero-crossing intent.")

            // The meter applies and persists the change, but the counter's release never runs.
            let! applied = sweepAfterRestart counters persisted (HashSet [ "release-before" ])
            Assert.That(applied.Meter.RetainedManifestBytes, Is.EqualTo 2765L)
            Assert.That(counters.PendingCount, Is.EqualTo 1)

            // The caller retries the same add, so the counter replays its intent; then the meter restarts and sweeps.
            let replay = counters.Add manifestA "directory-version:root:add" 2765L
            Assert.That(replay.WasIdempotentReplay, Is.True)
            Assert.That(replay.Intents, Is.Not.Empty, "The replay should re-create the counter's intent.")

            let! afterRestart = sweepAfterRestart counters persisted (HashSet())
            Assert.That(afterRestart.Meter.RetainedManifestBytes, Is.EqualTo 2765L)

            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 2765L)
            Assert.That(persisted.Value.AppliedChanges, Is.Empty)
            Assert.That(counters.PendingCount, Is.Zero)
        }

    /// Done-when check: a meter failure never fails the save, and the change is applied later without loss.
    [<Test>]
    member _.``a meter that cannot write never blocks a save and applies the change later``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default
            counters.Add manifestA "add-a" 2765L |> ignore

            // The hint the counter sends after its commit fails; the commit has already happened and the save goes on.
            do! MeterCounter.notifyMeterSafely NullLogger.Instance (fun () -> raise (InvalidOperationException "meter down"))

            let sweep () = sweepAfterRestart counters persisted (HashSet [ "persist" ]) :> Task

            Assert.ThrowsAsync<Exception>(fun () -> sweep ())
            |> ignore

            Assert.That(persisted.Value.RetainedManifestBytes, Is.Zero)

            // Saves keep working while the meter is down.
            counters.Add manifestB "add-b" 1000L |> ignore

            counters.Add manifestA "add-a-branch-2" 2765L
            |> ignore

            Assert.That(counters.PendingCount, Is.EqualTo 2)

            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 3765L)
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo counters.Expected)
        }

    /// A release that ran but lost its response keeps the id applied, so the next sweep releases it without re-adding.
    [<Test>]
    member _.``a release whose response is lost is released again without counting twice``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default
            counters.Add manifestA "add-a" 2765L |> ignore

            let! first = sweepAfterRestart counters persisted (HashSet [ "release-response-lost" ])
            Assert.That(counters.PendingCount, Is.Zero)
            Assert.That(first.Meter.AppliedChanges, Has.Length.EqualTo 1)

            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 2765L)
            Assert.That(persisted.Value.AppliedChanges, Is.Empty)
        }

    /// A counter that cannot be read is reported back, so a read never answers as if it had no changes.
    [<Test>]
    member _.``a counter that cannot be read is reported and applied on a later sweep``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default
            counters.Add manifestA "add-a" 2765L |> ignore

            let reported = List<Meter.CounterTarget * string>()

            let deps = { dependencies counters persisted (HashSet [ "collect" ]) with ReportUnreached = fun target ex -> reported.Add((target, ex.Message)) }

            let! first = Meter.sweepWith deps persisted.Value counters.Targets
            Assert.That(first.Unreached, Is.EqualTo [ manifestA ])
            Assert.That(reported |> Seq.toList, Is.EqualTo [ manifestA, "counter unavailable" ], "The unreadable counter and its reason must be reported.")
            Assert.That(first.Meter.RetainedManifestBytes, Is.Zero)

            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 2765L)
        }

    /// Same content on another branch changes nothing; releasing the last reference reads as zero, not missing.
    [<Test>]
    member _.``only zero crossings move the total and the last release returns it to zero``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default
            counters.Add manifestA "branch-a" 2765L |> ignore
            do! quiesce counters persisted
            counters.Add manifestA "branch-b" 2765L |> ignore
            Assert.That(counters.PendingCount, Is.Zero)
            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 2765L)

            counters.Remove manifestA "remove-b" |> ignore
            counters.Remove manifestA "remove-a" |> ignore
            counters.Add manifestA "branch-c" 2765L |> ignore
            counters.Remove manifestA "remove-c" |> ignore
            Assert.That(counters.PendingCount, Is.EqualTo 3)
            Assert.That(counters.StoredCountsMatch, Is.True, "Crossings must keep the stored count with the list.")
            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 0L)
            Assert.That(counters.StoredCountsMatch, Is.True, "Releases must keep the stored count with the list.")
        }

    /// A repair from zero keeps the manifest again with no manifest in hand, so it adds the size the counter recorded.
    [<Test>]
    member _.``a repair from zero adds the recorded size``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default
            counters.Add manifestA "add-a" 2765L |> ignore
            counters.Remove manifestA "remove-a" |> ignore
            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.Zero)

            counters.Repair manifestA 2L
            do! quiesce counters persisted
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 2765L)
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo counters.Expected)
        }

    /// A failed counter write retires the activation so the next command reloads the stored snapshot and its ETag,
    /// and no hint goes out for a change that may not have been committed.
    [<Test>]
    member _.``a failed counter write retires the activation and sends no hint``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let keep = counters.Add manifestA "add-a" 2765L
            let mutable retired = false
            let mutable hinted = false

            let commit () =
                MeterCounter.commitSnapshot
                    NullLogger.Instance
                    (fun _ -> Task.FromException(TimeoutException "storage acknowledgement lost"))
                    (fun () -> retired <- true)
                    (fun _ ->
                        hinted <- true
                        Task.CompletedTask)
                    RepositoryContentCounterDto.Default
                    keep.Counter

            Assert.ThrowsAsync<TimeoutException>(fun () -> commit ())
            |> ignore

            Assert.That(retired, Is.True)
            Assert.That(hinted, Is.False)
        }

    /// After a commit, a hint that throws is swallowed: the save that made the commit still succeeds.
    [<Test>]
    member _.``a commit succeeds when the meter hint throws``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let keep = counters.Add manifestA "add-a" 2765L
            let mutable written = false
            let mutable retired = false
            let mutable hinted = false

            do!
                MeterCounter.commitSnapshot
                    NullLogger.Instance
                    (fun _ ->
                        written <- true
                        Task.CompletedTask)
                    (fun () -> retired <- true)
                    (fun _ ->
                        hinted <- true
                        Task.FromException(InvalidOperationException "meter down"))
                    RepositoryContentCounterDto.Default
                    keep.Counter

            Assert.That(written, Is.True)
            Assert.That(hinted, Is.True, "A commit that crosses zero must hint the meter.")
            Assert.That(retired, Is.False)
        }

    /// A counter that stays unavailable is tried once per read, and the read reports it instead of looping.
    [<Test>]
    member _.``a read tries an unavailable counter once and reports it``() =
        task {
            let sweeps = List<Meter.CounterTarget list>()

            let sweep _ targets =
                task {
                    sweeps.Add targets
                    return ({ Meter = RepositoryStorageMeterDto.Default; Unreached = targets }: Meter.SweepResult)
                }

            let! outcome = Meter.drainForRead (fun _ -> Task.FromResult [ manifestA ]) sweep (fun () -> [ manifestA ]) Threading.CancellationToken.None

            Assert.That(outcome, Is.EqualTo(Meter.CountersUnreached 1))
            Assert.That(sweeps.Count, Is.EqualTo 1)
        }

    /// A stale query row for a counter with nothing pending ends the drain instead of repeating it.
    [<Test>]
    member _.``a read ends when only already attempted counters remain``() =
        task {
            let mutable sweeps = 0

            let sweep _ _ =
                task {
                    sweeps <- sweeps + 1
                    return ({ Meter = RepositoryStorageMeterDto.Default; Unreached = [] }: Meter.SweepResult)
                }

            let! outcome = Meter.drainForRead (fun _ -> Task.FromResult [ manifestA; manifestB ]) sweep (fun () -> []) Threading.CancellationToken.None
            Assert.That(outcome, Is.EqualTo Meter.Drained)
            Assert.That(sweeps, Is.EqualTo 1)
        }

    /// A read that runs out of time says so rather than answering with a partial drain.
    [<Test>]
    member _.``a read past its deadline reports that it ran out of time``() =
        task {
            use expired = new Threading.CancellationTokenSource()
            expired.Cancel()
            let sweep _ _ = Task.FromResult({ Meter = RepositoryStorageMeterDto.Default; Unreached = [] }: Meter.SweepResult)
            let! outcome = Meter.drainForRead (fun _ -> Task.FromResult [ manifestA ]) sweep (fun () -> []) expired.Token
            Assert.That(outcome, Is.EqualTo Meter.BudgetExhausted)
        }

    /// The sweep gets the read's deadline, and a deadline that passes during a sweep ends the read as out of time.
    [<Test>]
    member _.``a deadline that passes during a sweep ends the read as out of time``() =
        task {
            use deadline = new Threading.CancellationTokenSource()
            let mutable sweepToken = Threading.CancellationToken.None

            let sweep (token: Threading.CancellationToken) _ =
                task {
                    sweepToken <- token
                    deadline.Cancel()
                    return ({ Meter = RepositoryStorageMeterDto.Default; Unreached = [] }: Meter.SweepResult)
                }

            let! outcome = Meter.drainForRead (fun _ -> Task.FromResult [ manifestA ]) sweep (fun () -> []) deadline.Token
            Assert.That(sweepToken, Is.EqualTo deadline.Token, "The sweep's counter calls must see the read's deadline.")
            Assert.That(outcome, Is.EqualTo Meter.BudgetExhausted)
        }

    /// A backlog of applied ids left while counters could not release is released before new changes are applied, so a
    /// write that would be too large with them never blocks the cleanup that makes room.
    [<Test>]
    member _.``a sweep releases earlier applied ids before it applies new changes``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default
            let releasesWork = ref false
            let largestWrite = ref 0

            let targets =
                [
                    for index in 1..6 -> ("pool-main", $"manifest:blake3:{index}"): Meter.CounterTarget
                ]

            targets
            |> List.take 4
            |> List.iter (fun target ->
                counters.Add target $"add-{snd target}" 100L
                |> ignore)

            // Counters cannot release, so four applied ids stay in the meter.
            let deps maxStoredIds = limitedDependencies counters persisted releasesWork maxStoredIds largestWrite
            let! _ = Meter.sweepWithLimit 100 (deps 100) persisted.Value (targets |> List.take 4)
            Assert.That(persisted.Value.AppliedChanges, Has.Length.EqualTo 4)

            // Releases recover, two new changes arrive, and storage now refuses any write above four ids.
            releasesWork.Value <- true

            targets
            |> List.skip 4
            |> List.iter (fun target ->
                counters.Add target $"add-{snd target}" 100L
                |> ignore)

            let! result = Meter.sweepWithLimit 100 (deps 4) persisted.Value targets
            Assert.That(result.Unreached, Is.Empty)
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 600L)
            Assert.That(persisted.Value.AppliedChanges, Is.Empty)
            Assert.That(counters.PendingCount, Is.Zero)
        }

    /// While counters cannot release, the meter holds at most its cap of applied ids. Changes past the cap stay in their
    /// counters, which are reported so a read does not answer without them, and they apply once releases recover.
    [<Test>]
    member _.``the meter never holds more applied ids than its cap``() =
        task {
            let counters = MeterTestCounters(repositoryId)
            let persisted = ref RepositoryStorageMeterDto.Default
            let releasesWork = ref false
            let largestWrite = ref 0

            let targets =
                [
                    for index in 1..6 -> ("pool-main", $"manifest:blake3:{index}"): Meter.CounterTarget
                ]

            targets
            |> List.iter (fun target ->
                counters.Add target $"add-{snd target}" 100L
                |> ignore)

            let deps = limitedDependencies counters persisted releasesWork Int32.MaxValue largestWrite
            let! first = Meter.sweepWithLimit 4 deps persisted.Value targets
            Assert.That(first.Unreached, Has.Length.EqualTo 2, "Counters past the cap must be reported, not drained.")
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 400L)

            let! second = Meter.sweepWithLimit 4 deps persisted.Value targets
            Assert.That(second.Unreached, Has.Length.EqualTo 2)
            Assert.That(largestWrite.Value, Is.EqualTo 4)

            releasesWork.Value <- true
            let! third = Meter.sweepWithLimit 4 deps persisted.Value targets
            Assert.That(third.Unreached, Is.Empty)
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 600L)
            Assert.That(persisted.Value.AppliedChanges, Is.Empty)
            Assert.That(largestWrite.Value, Is.EqualTo 4)
        }

    /// A meter write that committed but lost its acknowledgement reloads the stored state and ETag, so the next write
    /// goes through and builds on what storage holds instead of failing the version check.
    [<Test>]
    member _.``a meter write whose acknowledgement is lost reloads before the next write``() =
        task {
            let store = MeterTestStore()
            store.Stored <- { RepositoryStorageMeterDto.Default with RepositoryId = repositoryId; RetainedManifestBytes = 100L }
            store.Version <- 1

            // What the activation holds: its copy of the state and the version it last saw.
            let mutable held = store.Stored
            let mutable heldVersion = store.Version
            let mutable loseNextAcknowledgement = true
            let mutable retired = false

            let write (next: RepositoryStorageMeterDto) =
                task {
                    store.Write heldVersion next

                    if loseNextAcknowledgement then
                        loseNextAcknowledgement <- false
                        raise (TimeoutException "storage acknowledgement lost")

                    held <- next
                    heldVersion <- store.Version
                }
                :> Task

            let reload () =
                held <- store.Stored
                heldVersion <- store.Version
                Task.CompletedTask

            let persist = Meter.persistWith write reload (fun () -> retired <- true)

            Assert.ThrowsAsync<TimeoutException>(fun () -> persist { held with RetainedManifestBytes = 125L })
            |> ignore

            Assert.That(held.RetainedManifestBytes, Is.EqualTo 125L, "The activation should hold what storage committed.")
            Assert.That(retired, Is.False)

            do! persist { held with RetainedManifestBytes = held.RetainedManifestBytes + 10L }
            Assert.That(store.Stored.RetainedManifestBytes, Is.EqualTo 135L)
            Assert.That(store.Version, Is.EqualTo 3)
        }

    /// A failed write whose reload also fails retires the activation, so the next message loads the state fresh.
    [<Test>]
    member _.``a meter write that fails and cannot reload retires the activation``() =
        task {
            let mutable retired = false

            let persist () =
                Meter.persistWith
                    (fun _ -> Task.FromException(TimeoutException "storage acknowledgement lost"))
                    (fun () -> Task.FromException(InvalidOperationException "storage unreachable"))
                    (fun () -> retired <- true)
                    RepositoryStorageMeterDto.Default

            Assert.ThrowsAsync<TimeoutException>(fun () -> persist ())
            |> ignore

            Assert.That(retired, Is.True)
        }

    /// A timer sweep that fails before saving keeps its counters hinted, so the timer tries them again.
    [<Test>]
    member _.``a sweep that fails keeps its counters hinted``() =
        task {
            let hints = HashSet<Meter.CounterTarget>([ manifestA; manifestB ])

            let sweep (_: Meter.CounterTarget list) : Task<Meter.SweepResult> =
                Task.FromException<Meter.SweepResult>(InvalidOperationException "meter storage unavailable")

            Assert.ThrowsAsync<InvalidOperationException>(fun () -> Meter.sweepHinted hints sweep [ manifestA ] :> Task)
            |> ignore

            Assert.That(hints, Is.EquivalentTo [ manifestA; manifestB ])

            let! _ =
                Meter.sweepHinted
                    hints
                    (fun _ -> Task.FromResult({ Meter = RepositoryStorageMeterDto.Default; Unreached = [] }: Meter.SweepResult))
                    [ manifestA ]

            Assert.That(hints, Is.EquivalentTo [ manifestB ])
        }

    /// A query that cannot run fails the read instead of reporting that nothing is pending.
    [<Test>]
    member _.``a query with no container fails instead of finding nothing``() =
        Assert.ThrowsAsync<InvalidOperationException>(fun () -> Meter.queryPendingCounters null repositoryId Threading.CancellationToken.None :> Task)
        |> ignore

    /// Every counter one query finds is swept before the next query, so a large backlog costs two queries, not one per batch.
    [<Test>]
    member _.``a read sweeps every counter a query finds before querying again``() =
        task {
            let pending =
                HashSet<Meter.CounterTarget>(
                    [
                        for index in 1..4096 -> "pool-main", $"manifest:blake3:{index}"
                    ]
                )

            let mutable queries = 0
            let mutable rows = 0
            let mutable sweeps = 0

            // An immediately consistent query: it returns exactly the counters still pending.
            let query _ =
                queries <- queries + 1
                let found = pending |> Seq.toList
                rows <- rows + found.Length
                Task.FromResult found

            let sweep _ (targets: Meter.CounterTarget list) =
                sweeps <- sweeps + 1
                Assert.That(targets.Length, Is.LessThanOrEqualTo Meter.SweepBatchLimit)
                targets |> List.iter (pending.Remove >> ignore)
                Task.FromResult({ Meter = RepositoryStorageMeterDto.Default; Unreached = [] }: Meter.SweepResult)

            let! outcome = Meter.drainForRead query sweep (fun () -> []) Threading.CancellationToken.None
            Assert.That(outcome, Is.EqualTo Meter.Drained)
            Assert.That(pending, Is.Empty)
            Assert.That(sweeps, Is.EqualTo(4096 / Meter.SweepBatchLimit))
            Assert.That(queries, Is.EqualTo 2)
            Assert.That(rows, Is.EqualTo 4096)
        }

    /// An empty query that finishes after the deadline is not evidence that nothing is pending.
    [<Test>]
    member _.``an empty query that finishes after the deadline does not report drained``() =
        task {
            use deadline = new Threading.CancellationTokenSource()

            let query _ =
                task {
                    deadline.Cancel()
                    return ([]: Meter.CounterTarget list)
                }

            let sweep _ _ = Task.FromResult({ Meter = RepositoryStorageMeterDto.Default; Unreached = [] }: Meter.SweepResult)
            let! outcome = Meter.drainForRead query sweep (fun () -> []) deadline.Token
            Assert.That(outcome, Is.EqualTo Meter.BudgetExhausted)
        }
