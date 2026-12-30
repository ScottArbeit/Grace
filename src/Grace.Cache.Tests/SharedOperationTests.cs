using NUnit.Framework;

namespace Grace.Cache.Tests;

/// <summary>Counts in-memory work shared by overlapping callers without starting a Cache.</summary>
[TestFixture]
public sealed class SharedOperationTests
{
    /// <summary>Eight clients see the same failure. Each permitted retry round starts one new operation.</summary>
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task OverlappingAttemptsShareOnlyUnfinishedWork(int failures)
    {
        var operations = new SharedOperations<string, string>();
        var starts = 0;
        for (var attempt = 0; attempt <= Math.Min(failures, 2); attempt++)
        {
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clients = Enumerable.Range(0, 8).Select(_ => operations.Join("same", () =>
            {
                Interlocked.Increment(ref starts);
                return completion.Task;
            }, CancellationToken.None)).ToArray();

            var result = attempt < failures ? "unavailable" : "complete";
            completion.SetResult(result);
            Assert.That(starts, Is.EqualTo(attempt + 1));
            Assert.That(await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(5)), Is.All.EqualTo(result));
        }
    }

    /// <summary>A canceled waiter leaves the other caller running. A separate key can finish first.</summary>
    [Test]
    public async Task CancellationAndTerminalResultsStayLocal()
    {
        var operations = new SharedOperations<string, string>();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var first = operations.Join("same", () => completion.Task, cancellation.Token);
        var follower = operations.Join("same", () => throw new InvalidOperationException(), CancellationToken.None);
        cancellation.Cancel();

        try
        {
            await Assert.CatchAsync<OperationCanceledException>(async () => await first.WaitAsync(TimeSpan.FromSeconds(5)));
            var independent = operations.Join("other", () => Task.FromResult("complete"), CancellationToken.None);
            Assert.That(await independent.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo("complete"));
            Assert.That(follower.IsCompleted, Is.False);
        }
        finally
        {
            completion.TrySetResult("rejected");
        }

        Assert.That(await follower, Is.EqualTo("rejected"));
    }
}
