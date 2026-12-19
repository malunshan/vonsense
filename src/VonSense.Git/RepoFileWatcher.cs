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
    private bool _isWatching;
    private int _watchVersion;

    public event EventHandler? RepositoryChanged;

    public void Watch(string? repoPath)
    {
        var version = StopCore();
        lock (_timerLock)
        {
            if (_disposed || version != _watchVersion) return;
        }
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath)) return;

        FileSystemWatcher? worktree = new FileSystemWatcher(repoPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        FileSystemWatcher? metadata = null;
        try
        {
            worktree.Changed += OnWorktreeChanged;
            worktree.Created += OnWorktreeChanged;
            worktree.Deleted += OnWorktreeChanged;
            worktree.Renamed += OnWorktreeChanged;

            var gitDir = Path.Combine(repoPath, ".git");
            if (Directory.Exists(gitDir))
            {
                metadata = new FileSystemWatcher(gitDir)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                };
                metadata.Changed += OnGitMetaChanged;
                metadata.Created += OnGitMetaChanged;
                metadata.Renamed += OnGitMetaChanged;
            }

            lock (_timerLock)
            {
                if (!_disposed && version == _watchVersion)
                {
                    worktree.EnableRaisingEvents = true;
                    if (metadata is not null) metadata.EnableRaisingEvents = true;
                    _worktreeWatcher = worktree;
                    _gitMetaWatcher = metadata;
                    _isWatching = true;
                    worktree = metadata = null; // 所有权已移交给 StopCore。
                }
            }
        }
        finally
        {
            worktree?.Dispose();
            metadata?.Dispose();
        }
    }

    public void Stop() => StopCore();

    private int StopCore()
    {
        FileSystemWatcher? worktree, metadata;
        int version;
        lock (_timerLock)
        {
            _isWatching = false;
            version = ++_watchVersion;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            worktree = _worktreeWatcher;
            metadata = _gitMetaWatcher;
            _worktreeWatcher = _gitMetaWatcher = null;
        }

        if (worktree is not null)
        {
            worktree.EnableRaisingEvents = false;
            worktree.Dispose();
        }

        if (metadata is not null)
        {
            metadata.EnableRaisingEvents = false;
            metadata.Dispose();
        }

        return version;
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

        ScheduleNotify(sender);
    }

    private void OnGitMetaChanged(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.FullPath);
        if (string.Equals(name, "index", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "HEAD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "MERGE_HEAD", StringComparison.OrdinalIgnoreCase))
        {
            ScheduleNotify(sender);
        }
    }

    private void ScheduleNotify(object sender)
    {
        lock (_timerLock)
        {
            if (_disposed || !_isWatching ||
                (sender != _worktreeWatcher && sender != _gitMetaWatcher))
            {
                return;
            }

            if (_debounceTimer is null)
            {
                var version = _watchVersion;
                _debounceTimer = new Timer(_ =>
                {
                    lock (_timerLock)
                    {
                        if (_disposed || !_isWatching || version != _watchVersion) return;
                    }

                    RepositoryChanged?.Invoke(this, EventArgs.Empty);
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
        lock (_timerLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Stop();
    }
}
