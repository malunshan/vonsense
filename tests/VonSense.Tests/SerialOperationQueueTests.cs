using VonSense.Core.Helpers;
using Xunit;

namespace VonSense.Tests;

public sealed class SerialOperationQueueTests
{
    [Fact]
    public async Task Requests_RunInOrderAndRecoverFromFailure()
    {
        var queue = new SerialOperationQueue();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();
        var first = queue.RunAsync(async _ => { await gate.Task; order.Add(1); });
        var second = queue.RunAsync(_ => throw new IOException());
        var last = queue.RunAsync(_ => { order.Add(3); return Task.CompletedTask; });
        Assert.Empty(order);
        gate.SetResult();
        await first;
        await Assert.ThrowsAsync<IOException>(() => second);
        await last;
        Assert.Equal([1, 3], order);
    }

    [Fact]
    public async Task Cancel_InvalidatesQueuedAndFutureReadsEvenWhenFirstReadIgnoresCancellation()
    {
        var queue = new SerialOperationQueue();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queue.RunAsync(async ct => { await gate.Task; Assert.True(ct.IsCancellationRequested); });
        var next = queue.RunAsync(_ => throw new InvalidOperationException());
        queue.Cancel();
        await next.WaitAsync(TimeSpan.FromSeconds(2));
        await queue.RunAsync(_ => throw new InvalidOperationException());
        gate.SetResult();
        await first;
    }
}
