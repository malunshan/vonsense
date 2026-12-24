namespace VonSense.Core.Helpers;

/// <summary>按入队顺序执行，取消后不再接受新任务。每个折叠区独立持有一个队列。</summary>
public sealed class SerialOperationQueue
{
    private readonly CancellationTokenSource _lifetime = new();
    private Task _tail = Task.CompletedTask;

    public void Cancel() => _lifetime.Cancel();

    public async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        var token = _lifetime.Token;
        if (token.IsCancellationRequested) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref _tail, done.Task);
        try
        {
            await previous.WaitAsync(token);
            if (!token.IsCancellationRequested) await operation(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            done.SetResult();
        }
    }
}
