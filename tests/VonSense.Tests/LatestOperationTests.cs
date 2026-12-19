using VonSense.Core.Helpers;
using Xunit;

namespace VonSense.Tests;

public sealed class LatestOperationTests
{
    [Fact]
    public async Task ConcurrentReplacementAndCancellationLeaveNoDetachedRequests()
    {
        var latest = new LatestOperation();
        var requests = new Task[128];
        Parallel.For(0, requests.Length, i =>
        {
            requests[i] = latest.RunAsync(ct => Task.Delay(Timeout.Infinite, ct));
            if (i % 2 == 0) latest.Cancel();
        });

        latest.Cancel();
        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task LateCompletionCannotDetachTheNewRequest()
    {
        var latest = new LatestOperation();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken first = default, second = default;
        var old = latest.RunAsync(ct => { first = ct; return release.Task; });
        var current = latest.RunAsync(ct => { second = ct; return Task.Delay(Timeout.Infinite, ct); });
        Assert.True(first.IsCancellationRequested);
        release.SetResult();
        await old;
        Assert.False(second.IsCancellationRequested);
        latest.Cancel();
        await current.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(second.IsCancellationRequested);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            latest.RunAsync(_ => throw new OperationCanceledException()));
    }
}
