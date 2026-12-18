namespace VonSense.Git;

/// <summary>
/// 监听仓库工作区与关键 .git 状态文件变化，经 300ms 防抖后通知 UI 刷新。
/// </summary>
public sealed class RepoFileWatcher : IDisposable
{
    private readonly object _timerLock = new();
    private FileSystemWatcher? _worktreeWatcher;
    private FileSystemWatcher? _gitMetaWatcher;
    private Timer? _debounceTimer;
    private bool _disposed;

    public event EventHandler? RepositoryChanged;

    public void Watch(string? repoPath)
    {
        Stop();
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return;
        }

        _worktreeWatcher = new FileSystemWatcher(repoPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        _worktreeWatcher.Changed += OnWorktreeChanged;
        _worktreeWatcher.Created += OnWorktreeChanged;
        _worktreeWatcher.Deleted += OnWorktreeChanged;
        _worktreeWatcher.Renamed += OnWorktreeChanged;

        var gitDir = Path.Combine(repoPath, ".git");
        if (Directory.Exists(gitDir))
        {
            _gitMetaWatcher = new FileSystemWatcher(gitDir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            _gitMetaWatcher.Changed += OnGitMetaChanged;
            _gitMetaWatcher.Created += OnGitMetaChanged;
            _gitMetaWatcher.Renamed += OnGitMetaChanged;
        }
    }

    public void Stop()
    {
        lock (_timerLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        if (_worktreeWatcher is not null)
        {
            _worktreeWatcher.EnableRaisingEvents = false;
            _worktreeWatcher.Dispose();
            _worktreeWatcher = null;
        }

        if (_gitMetaWatcher is not null)
        {
            _gitMetaWatcher.EnableRaisingEvents = false;
            _gitMetaWatcher.Dispose();
            _gitMetaWatcher = null;
        }
    }

    private void OnWorktreeChanged(object sender, FileSystemEventArgs e)
    {
        // 忽略 .git 内部对象与临时文件噪音
        var normalized = e.FullPath.Replace('\\', '/');
        if (normalized.Contains("/.git/", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/.git", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ScheduleNotify();
    }

    private void OnGitMetaChanged(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.FullPath);
        if (string.Equals(name, "index", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "HEAD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "MERGE_HEAD", StringComparison.OrdinalIgnoreCase))
        {
            ScheduleNotify();
        }
    }

    private void ScheduleNotify()
    {
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(_ =>
                {
                    if (!_disposed)
                    {
                        RepositoryChanged?.Invoke(this, EventArgs.Empty);
                    }
                }, null, 300, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(300, Timeout.Infinite);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}
