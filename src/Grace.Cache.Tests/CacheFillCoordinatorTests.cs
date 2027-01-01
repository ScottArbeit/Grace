using System.Net;
using System.Text;
using Blake3;
using Grace.Cache;
using Grace.Cache.Storage;
using NUnit.Framework;

namespace Grace.Cache.Tests;

/// <summary>Exercises process-owned fill coalescing and distinct-fill capacity without a live Grace Server.</summary>
[TestFixture]
public sealed class CacheFillCoordinatorTests
{
    /// <summary>Answers only the redemption request. A failed redemption must never start a download.</summary>
    private sealed class FailedRedemption(HttpStatusCode status) : HttpMessageHandler
    {
        /// <summary>Returns a fabricated Server response without contacting storage.</summary>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    /// <summary>Distinguishes a Server failure from a rejected permit before any store lookup.</summary>
    [TestCase(HttpStatusCode.InternalServerError, 502, "Grace Server failed")]
    [TestCase(HttpStatusCode.Forbidden, 403, "Grace Server rejected the fill permit")]
    public async Task FailedRedemptionKeepsItsReason(HttpStatusCode status, int expected, string detail)
    {
        using var client = new HttpClient(new FailedRedemption(status));
        using var key = CacheProcessKey.Create();
        using var coordinator = new CacheFillCoordinator(null!, key, new Uri("http://server/"), client, 1);
        var result = await coordinator.Fill(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "test-permit");
        Assert.That(result.IsError, Is.True);
        var response = Host.fillError(result.ErrorValue);
        Assert.That(((IStatusCodeHttpResult)response).StatusCode, Is.EqualTo(expected));
        var json = System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)response).Value);
        Assert.That(json, Does.Contain(detail));
        if (expected == 502)
            Assert.That(json, Does.Not.Contain("permit").IgnoreCase);
    }

    /// <summary>An in-flight GET keeps its old bytes while a new GET opens the verified replacement.</summary>
    [Test]
    public async Task RepairPreservesBytesForAnOpenGet()
    {
        using var fixture = FillCoordinatorFixture.Create(1);
        var (path, original, damaged) = await DamageStoredZip(fixture);
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        var repaired = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "repair");

        Assert.That(repaired.IsOk, Is.True, () => repaired.ErrorValue.ToString());
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
        var previous = new byte[damaged.Length];
        reader.ReadExactly(previous);
        Assert.That(previous, Is.EqualTo(damaged));
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(2));
    }

    /// <summary>A Windows sharing violation during inspection must stop the fill before any source request.</summary>
    [Platform("Win")]
    [Test]
    public async Task ExclusiveLockPreventsFillInspectionUntilReleased()
    {
        using var fixture = FillCoordinatorFixture.Create(1);
        var (path, original, damaged) = await DamageStoredZip(fixture);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var blocked = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "locked");
            Assert.That(blocked.IsError && blocked.ErrorValue.IsRecoveryRequired, Is.True);
            Assert.That(fixture.Handler.SourceCount, Is.EqualTo(1));
            Assert.That(fixture.StagingEntries, Is.Empty);
        }

        Assert.That(File.ReadAllBytes(path), Is.EqualTo(damaged));
        var retry = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "released");
        Assert.That(retry.IsOk, Is.True, () => retry.ErrorValue.ToString());
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(2));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
    }

    /// <summary>Windows can refuse replacement when another reader denies delete sharing. Leave the file intact for a later retry.</summary>
    [Platform("Win")]
    [Test]
    public async Task RefusedRepairReturnsRecoveryRequiredAndAllowsRetry()
    {
        using var fixture = FillCoordinatorFixture.Create(1);
        var (path, original, damaged) = await DamageStoredZip(fixture);
        using (var blocker = File.OpenRead(path))
        {
            var result = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "blocked");
            Assert.That(result.IsError && result.ErrorValue.IsRecoveryRequired, Is.True);
            var stillBlocked = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "still-blocked");
            Assert.That(stillBlocked.IsError && stillBlocked.ErrorValue.IsRecoveryRequired, Is.True);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(damaged));
            Assert.That(fixture.StagingEntries, Is.Empty);
        }

        var retry = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "retry");
        Assert.That(retry.IsOk, Is.True, () => retry.ErrorValue.ToString());
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(3));
    }

    /// <summary>Fill the Cache through the synthetic source, then change one byte before the next GET.</summary>
    private static async Task<(string Path, byte[] Original, byte[] Damaged)> DamageStoredZip(FillCoordinatorFixture fixture)
    {
        fixture.Handler.ReleaseSource.TrySetResult();
        Assert.That((await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "cold")).IsOk, Is.True);
        var path = fixture.FinalPath;
        var original = File.ReadAllBytes(path);
        var damaged = original.ToArray();
        damaged[0] ^= 1;
        File.WriteAllBytes(path, damaged);
        return (path, original, damaged);
    }

    /// <summary>Repairs same-length damage and leaves a verified file in place for an open reader.</summary>
    [Test]
    public async Task RefillRepairsCorruptCompleteBytesAndPreservesHits()
    {
        using var fixture = FillCoordinatorFixture.Create(maxConcurrentFills: 2);
        fixture.Handler.ReleaseSource.TrySetResult();
        var coordinator = fixture.Coordinator;
        var repository = fixture.RepositoryId;
        var version = fixture.DirectoryVersionId;
        Assert.That((await coordinator.Fill(repository, version, "cold")).IsOk, Is.True);
        var path = fixture.FinalPath;
        var original = File.ReadAllBytes(path);
        var damaged = original.ToArray();
        damaged[0] ^= 1;
        File.WriteAllBytes(path, damaged);

        var refill = await coordinator.Fill(repository, version, "repair");
        Assert.That(refill.IsOk, Is.True, () => refill.ErrorValue.ToString());
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));

        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
        var timestamp = File.GetLastWriteTimeUtc(path);
        using var reader = File.OpenRead(path);
        Assert.That((await coordinator.Fill(repository, version, "late")).IsOk, Is.True);
        Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(timestamp));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(2));
    }

    /// <summary>Each report needs its own redemption. Only one caller downloads the replacement.</summary>
    [Test]
    public async Task ConcurrentReportsShareRepairAndRejectAnUnrelatedPermit()
    {
        using var fixture = FillCoordinatorFixture.Create(1);
        var handler = fixture.Handler;
        handler.ReleaseSource.TrySetResult();
        var cache = fixture.Coordinator;
        Assert.That((await cache.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "cold")).IsOk, Is.True);
        var path = fixture.FinalPath;
        var expected = File.ReadAllBytes(path);
        File.WriteAllBytes(path, new byte[expected.Length]);
        handler.SourceStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.ReleaseSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = Enumerable.Range(0, 16)
            .Select(i => cache.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, $"report-{i}")).ToArray();
        await handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var denied = await cache.Fill(fixture.RepositoryId, Guid.NewGuid().ToString(), "wrong");
        handler.ReleaseSource.TrySetResult();
        var results = await Task.WhenAll(reports);
        Assert.That(denied.IsError && denied.ErrorValue.IsRedemptionFailed, Is.True);
        Assert.That(results.All(result => result.IsOk), Is.True);
        Assert.That(handler.RedemptionCount, Is.EqualTo(18));
        Assert.That(handler.SourceCount, Is.EqualTo(2));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(expected));
    }

    /// <summary>Confirms many exact callers share one redemption and one source download.</summary>
    [Test]
    public async Task ExactConcurrentFillsCoalesceToOneNetworkRetrieval()
    {
        using var fixture = FillCoordinatorFixture.Create(maxConcurrentFills: 4);
        var calls = Enumerable.Range(0, 200)
            .Select(_ => fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "opaque-permit"))
            .ToArray();

        await fixture.Handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Handler.ReleaseSource.TrySetResult();
        var results = await Task.WhenAll(calls);

        Assert.Multiple(() =>
        {
            Assert.That(results.All(result => result.IsOk), Is.True);
            Assert.That(fixture.Handler.RedemptionCount, Is.EqualTo(1));
            Assert.That(fixture.Handler.SourceCount, Is.EqualTo(1));
        });
    }

    /// <summary>Each permit redeems independently, including a late caller that finds verified bytes.</summary>
    [Test]
    public async Task DistinctPermitsShareOnlyTheApprovedArtifact()
    {
        using var fixture = FillCoordinatorFixture.Create(4);
        var first = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "one");
        await fixture.Handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "two");
        var mismatch = await fixture.Coordinator.Fill(fixture.RepositoryId, Guid.NewGuid().ToString(), "wrong-route");
        fixture.Handler.ReleaseSource.TrySetResult();
        var results = await Task.WhenAll(first, second);
        var late = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "late");
        Assert.Multiple(() =>
        {
            Assert.That(mismatch.IsError && mismatch.ErrorValue.IsRedemptionFailed, Is.True);
            Assert.That(results.All(result => result.IsOk) && late.IsOk, Is.True);
            Assert.That(fixture.Handler.RedemptionCount, Is.EqualTo(4));
            Assert.That(fixture.Handler.SourceCount, Is.EqualTo(1));
        });
    }

    /// <summary>A source that sends no headers must fail before either caller's independent fill deadline.</summary>
    [Test]
    public async Task MissingHeadersReachInitiatorAndJoinerBeforeTheirFillDeadlines()
    {
        using var fixture = FillCoordinatorFixture.Create(1);
        var coordinator = fixture.Coordinator;
        var repository = fixture.RepositoryId;
        var version = fixture.DirectoryVersionId;
        using var initiator = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var first = coordinator.Fill(repository, version, "one");
        await fixture.Handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var joiner = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var second = coordinator.Fill(repository, version, "two");

        // Leave the handler blocked. Only the source request's own cancellation can release it.
        try
        {
            var results = await Task.WhenAll(first.WaitAsync(initiator.Token), second.WaitAsync(joiner.Token));
            Assert.That(results.All(result => result.IsError && result.ErrorValue.IsSourceUnavailable), Is.True);
            Assert.That(fixture.Handler.SourceCount, Is.EqualTo(1));
        }
        finally
        {
            fixture.Handler.ReleaseSource.TrySetResult();
            await Task.WhenAll(first, second);
        }

        Assert.That((await coordinator.Fill(repository, version, "three")).IsOk, Is.True);
        Assert.That((await coordinator.Fill(repository, version, "four")).IsOk, Is.True);
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(2));
        Assert.That(fixture.Handler.RedemptionCount, Is.EqualTo(4));
    }

    /// <summary>Detaching a waiter preserves the source result for its peers and releases the slot for a fresh permit.</summary>
    [TestCase("headers", "SourceUnavailable")]
    [TestCase("gateway", "SourceUnavailable")]
    [TestCase("missing", "SourceFailed")]
    [TestCase("io", "SourceFailed")]
    public async Task FailedDownloadCanRetryAfterCallerDetaches(string failure, string expected)
    {
        using var fixture = FillCoordinatorFixture.Create(1);
        using var cancellation = new CancellationTokenSource();
        fixture.Handler.SourceFailure = failure;
        var first = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "one", cancellation.Token);
        await fixture.Handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "two");
        cancellation.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await first);
        fixture.Handler.ReleaseSource.TrySetResult();
        var failed = await second;
        Assert.That(failed.IsError, Is.True);
        Assert.That(failed.ErrorValue.ToString(), Is.EqualTo(expected));
        fixture.Handler.SourceFailure = null;
        var retry = await fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "three");
        Assert.That(retry.IsOk, Is.True);
        Assert.That(fixture.Handler.RedemptionCount, Is.EqualTo(3));
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(2));
    }

    /// <summary>A different approved hash on the same route must verify its own source bytes.</summary>
    [Test]
    public async Task DifferentHashCannotBorrowSuccessfulDownload()
    {
        using var fixture = FillCoordinatorFixture.Create(2);
        var first = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "one");
        await fixture.Handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Handler.WrongHash = true;
        var second = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "two");
        fixture.Handler.ReleaseSource.TrySetResult();
        Assert.That((await first).IsOk, Is.True);
        var mismatch = await second;
        Assert.That(mismatch.IsError && mismatch.ErrorValue.IsIntegrityFailed, Is.True);
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(2));
    }

    /// <summary>Confirms a second distinct download receives typed backpressure rather than entering a queue.</summary>
    [Test]
    public async Task DistinctFillBeyondCapacityReturnsTypedBackpressure()
    {
        using var fixture = FillCoordinatorFixture.Create(maxConcurrentFills: 1);
        var leader = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "opaque-permit");
        await fixture.Handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fixture.Handler.RepositoryId = "5019a12e-8ff2-4f2b-a14a-0400ba875f19";
        fixture.Handler.DirectoryVersionId = "f184f58f-f30e-4d42-886f-95383b63f952";
        var rejected = await fixture.Coordinator.Fill(
            fixture.Handler.RepositoryId,
            fixture.Handler.DirectoryVersionId,
            "other-permit");

        Assert.That(rejected.IsError && rejected.ErrorValue.IsCapacityExceeded, Is.True);
        Assert.That(fixture.Handler.SourceCount, Is.EqualTo(1));
        fixture.Handler.ReleaseSource.TrySetResult();
        Assert.That((await leader).IsOk, Is.True);
    }

    /// <summary>Confirms a canceled follower detaches while the process-owned exact fill continues to completion.</summary>
    [Test]
    public async Task CanceledFollowerDetachesWithoutCancelingSharedFill()
    {
        using var fixture = FillCoordinatorFixture.Create(maxConcurrentFills: 1);
        var leader = fixture.Coordinator.Fill(fixture.RepositoryId, fixture.DirectoryVersionId, "opaque-permit");
        await fixture.Handler.SourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var follower = fixture.Coordinator.Fill(
            fixture.RepositoryId,
            fixture.DirectoryVersionId,
            "opaque-permit",
            cancellation.Token);

        cancellation.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await follower);
        fixture.Handler.ReleaseSource.TrySetResult();
        Assert.That((await leader).IsOk, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Handler.RedemptionCount, Is.EqualTo(1));
            Assert.That(fixture.Handler.SourceCount, Is.EqualTo(1));
        });
    }
}

/// <summary>Owns one isolated writer store and deterministic fake Server/source transport.</summary>
internal sealed class FillCoordinatorFixture : IDisposable
{
    private readonly string root;
    private readonly CacheStore store;
    private readonly CacheProcessKey processKey;
    private readonly HttpClient client;

    private FillCoordinatorFixture(
        string root,
        CacheStore store,
        CacheProcessKey processKey,
        HttpClient client,
        FillHttpHandler handler,
        CacheFillCoordinator coordinator)
    {
        this.root = root;
        this.store = store;
        this.processKey = processKey;
        this.client = client;
        Handler = handler;
        Coordinator = coordinator;
    }

    internal string RepositoryId => Handler.RepositoryId;
    internal string DirectoryVersionId => Handler.DirectoryVersionId;
    internal FillHttpHandler Handler { get; }
    internal CacheFillCoordinator Coordinator { get; }
    internal string FinalPath => Directory.GetFiles(Path.Combine(root, "managed", "artifacts")).Single();
    internal string[] StagingEntries => Directory.GetFileSystemEntries(Path.Combine(root, "managed", "staging"));

    internal static FillCoordinatorFixture Create(int maxConcurrentFills)
    {
        var root = Path.Combine(Path.GetTempPath(), "grace-cache-fill-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "cache.db");
        var open = CacheStoreModule.openStore(databasePath);
        if (open is not CacheStoreOpenResult.Opened opened)
            throw new InvalidOperationException("The fill test store did not open.");

        var artifacts = CacheArtifactStoreModule.create(opened.store, Path.Combine(root, "managed"));
        var payload = "grace-cache-directory-version-zip\n"u8.ToArray();
        var handler = new FillHttpHandler(payload);
        var client = new HttpClient(handler);
        var key = CacheProcessKey.Create();
        var coordinator = new CacheFillCoordinator(artifacts, key, new Uri("http://server/"), client, maxConcurrentFills);
        return new FillCoordinatorFixture(root, opened.store, key, client, handler, coordinator);
    }

    public void Dispose()
    {
        ((IDisposable)Coordinator).Dispose();
        client.Dispose();
        ((IDisposable)processKey).Dispose();
        CacheStoreModule.disposeStore(store);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

/// <summary>Returns one descriptor/source envelope and blocks its source until concurrency assertions are arranged.</summary>
internal sealed class FillHttpHandler(byte[] payload) : HttpMessageHandler
{
    private int redemptionCount;
    private int sourceCount;
    internal bool WrongHash { get; set; }
    internal string? SourceFailure { get; set; }

    // The artifact that the next redeemed permit authorizes.
    internal string RepositoryId { get; set; } = "4cb5fa2c-a145-4c6b-98d7-ee2274230f3e";
    internal string DirectoryVersionId { get; set; } = "70c90fec-e491-456a-a8e5-971db046ec17";

    internal int RedemptionCount => redemptionCount;
    internal int SourceCount => sourceCount;
    internal TaskCompletionSource SourceStarted { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseSource { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsolutePath == "/cache/redeemDirectoryVersionZipFill")
        {
            Interlocked.Increment(ref redemptionCount);
            var blake3 = Hasher.Hash(WrongHash ? "other"u8.ToArray() : payload).ToString();
            var body = $$"""
                {
                  "returnValue": {
                    "artifact": {
                      "repositoryId": "{{RepositoryId}}",
                      "directoryVersionId": "{{DirectoryVersionId}}",
                      "blake3Hash": "{{blake3}}"
                    },
                    "sourceUri": "http://source/artifact.zip",
                    "sourceExpiresAt": "2030-01-01T00:00:00Z"
                  },
                  "eventTime": "2030-01-01T00:00:00Z",
                  "correlationId": "fill-test",
                  "properties": {}
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }

        if (request.RequestUri?.Host == "source")
        {
            Interlocked.Increment(ref sourceCount);
            SourceStarted.TrySetResult();
            await ReleaseSource.Task.WaitAsync(cancellationToken);
            return SourceFailure switch
            {
                "headers" => throw new TaskCanceledException("Source headers timed out.", new TimeoutException()),
                "gateway" => new HttpResponseMessage(HttpStatusCode.BadGateway),
                "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "io" => throw new IOException("Local I/O failure."),
                null => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) },
                _ => throw new InvalidOperationException("Unknown source failure.")
            };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}
