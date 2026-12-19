namespace VonSense.Core.Helpers;

/// <summary>替换操作时取消旧请求，等待操作退出后再释放令牌源。</summary>
public sealed class LatestOperation
{
    private readonly object _sync = new();
    private CancellationTokenSource? _current;

    public void Cancel() => Replace(null);

    private void Replace(CancellationTokenSource? next)
    {
        lock (_sync)
        {
            var previous = _current;
            _current = next;
            previous?.Cancel();
        }
    }

    public async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        var source = new CancellationTokenSource();
        try
        {
            Replace(source);
            await operation(source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // 被下一次请求替代或视图已关闭。
        }
        finally
        {
            lock (_sync)
            {
                if (_current == source) _current = null;
                source.Dispose();
            }
        }
    }
}
