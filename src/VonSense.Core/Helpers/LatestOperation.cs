namespace VonSense.Core.Helpers;

/// <summary>由同一 UI 线程调用，替换操作时取消旧请求，等待操作退出后再释放令牌源。</summary>
public sealed class LatestOperation
{
    private CancellationTokenSource? _current;

    public void Cancel()
    {
        var previous = _current;
        _current = null;
        previous?.Cancel();
    }

    public async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        Cancel();
        using var source = new CancellationTokenSource();
        _current = source;
        try
        {
            await operation(source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // 被下一次请求替代或视图已关闭。
        }
        finally
        {
            if (_current == source) _current = null;
        }
    }
}
