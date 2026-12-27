using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Intelligence;

public sealed class TreeSitterSymbolService : ISymbolService
{
    public const int DefaultMaxHistoricalRevisionCaches = 4;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly string[] IgnoredPrefixes =
    [
        "node_modules/", "bin/", "obj/", ".git/", "dist/", "build/", "out/", "__pycache__/", ".venv/", "venv/", ".vs/", ".idea/"
    ];

    private sealed class RepoSymbolIndex
    {
        public long EstimatedBytes { get; private set; } = 512;
        public LinkedListNode<string>? Node { get; set; }
        public bool Historical { get; set; }

        public void AddFile(IReadOnlyList<SymbolLocation> symbols)
        {
            if (symbols.Count == 0) return;
            EstimatedBytes += 24L + 2L * symbols[0].FilePath.Length;
            foreach (var symbol in symbols)
            {
                All.Add(symbol);
                if (!ByName.TryGetValue(symbol.SymbolName, out var list))
                {
                    list = [];
                    ByName[symbol.SymbolName] = list;
                    EstimatedBytes += 128; // 字典条目、列表及首批槽位的估算
                }

                list.Add(symbol);
                EstimatedBytes += 128L + 2L * (symbol.SymbolName.Length + symbol.SignaturePreview.Length);
            }
        }

        public Dictionary<string, List<SymbolLocation>> ByName { get; } = new(StringComparer.Ordinal);
        public List<SymbolLocation> All { get; } = [];
    }

    private sealed class RefCountedLock
    {
        public CancellationTokenSource Lifetime { get; } = new();
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private readonly IGitService _git;
    private readonly int _maxHistoricalRevisionCaches;
    private readonly Dictionary<string, RepoSymbolIndex> _cache = new(StringComparer.Ordinal);
    private readonly object _cacheSync = new();
    private readonly Dictionary<string, RefCountedLock> _buildLocks = new(StringComparer.Ordinal);
    // 旧构建退出前保留失效原因，仓库关闭时也要撤销这些构建的重试资格。
    private readonly Dictionary<RefCountedLock, string> _retryableBuilds = new();
    private readonly LinkedList<string> _lru = new();
    private readonly long _maxCacheBytes;
    private long _cacheBytes;
    private int _historicalCount;

    public TreeSitterSymbolService(IGitService git)
        : this(git, DefaultMaxHistoricalRevisionCaches)
    {
    }

    public TreeSitterSymbolService(IGitService git, int maxHistoricalRevisionCaches, long maxCacheBytes = 64L * 1024 * 1024)
    {
        _git = git;
        _maxCacheBytes = Math.Max(0, maxCacheBytes);
        _maxHistoricalRevisionCaches = Math.Max(0, maxHistoricalRevisionCaches);
    }

    public string ActiveEngineLabel => "Tree-sitter";

    public void ConfigureLsp(LspSettings settings)
    {
    }

    public async Task EnsureIndexedAsync(string repoPath, ReviewTarget target, CancellationToken ct = default)
    {
        await GetOrBuildIndexAsync(repoPath, target, ct, retryOnChange: false).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SymbolLocation>> FindDefinitionsAsync(
        string repoPath,
        ReviewTarget target,
        string filePath,
        int lineNumber,
        int column,
        string symbolName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || string.IsNullOrWhiteSpace(symbolName))
        {
            return [];
        }

        var index = await GetOrBuildIndexAsync(repoPath, target, ct).ConfigureAwait(false);
        if (!index.ByName.TryGetValue(symbolName.Trim(), out var matches) || matches.Count == 0)
        {
            return [];
        }

        var currentDir = Path.GetDirectoryName(filePath)?.Replace('\\', '/') ?? string.Empty;
        var currentStem = Path.GetFileNameWithoutExtension(filePath);

        return matches
            .Where(m => !(string.Equals(m.FilePath, filePath, StringComparison.Ordinal) && m.LineNumber == lineNumber))
            .OrderBy(m => RankMatch(m, filePath, currentDir, currentStem))
            .ThenBy(m => m.FilePath, StringComparer.Ordinal)
            .ThenBy(m => m.LineNumber)
            .ToList();
    }

    public async Task<IReadOnlyList<SymbolLocation>> SearchSymbolsAsync(
        string repoPath,
        ReviewTarget target,
        string query,
        int maxResults = 50,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return [];
        }

        var index = await GetOrBuildIndexAsync(repoPath, target, ct).ConfigureAwait(false);
        var q = query.Trim();

        IEnumerable<SymbolLocation> items = string.IsNullOrEmpty(q)
            ? index.All
            : index.All
                .Where(s => s.SymbolName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            s.FilePath.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.SymbolName.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(s => s.SymbolName.Length)
                .ThenBy(s => s.FilePath, StringComparer.Ordinal);

        return items.Take(maxResults).ToList();
    }

    public void InvalidateWorkingTree(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return;
        }

        var normalized = Path.GetFullPath(repoPath);
        var working = MakeCacheKey(normalized, "WORKING");
        var head = MakeCacheKey(normalized, "HEAD");
        var index = MakeCacheKey(normalized, ":INDEX");
        Invalidate(key => key == working || key == head || key == index, workingTreeChanged: true);
    }

    private async Task<RepoSymbolIndex> GetOrBuildIndexAsync(
        string repoPath,
        ReviewTarget target,
        CancellationToken ct,
        bool retryOnChange = true)
    {
        var normalizedRepo = Path.GetFullPath(repoPath);
        var rev = ResolveRevision(target);
        var revKey = rev ?? "WORKING";
        var cacheKey = MakeCacheKey(normalizedRepo, revKey);

        RefCountedLock lockEntry;
        lock (_cacheSync)
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetIndex(cacheKey, out var cached))
            {
                return cached;
            }

            lockEntry = RentBuildLock(cacheKey);
        }

        while (true)
        {
            var current = lockEntry;
            try
            {
                var index = await BuildOrWaitAsync(normalizedRepo, target, rev, cacheKey, current, ct).ConfigureAwait(false);
                if (index is not null) return index;
                lock (_cacheSync)
                {
                    ct.ThrowIfCancellationRequested();
                    // 只有显式查询才重试一次。检查旧构建和登记新构建在同一把锁内完成。
                    if (!retryOnChange || !_retryableBuilds.ContainsKey(current)) return new RepoSymbolIndex();
                    retryOnChange = false;
                    lockEntry = RentBuildLock(cacheKey);
                }
            }
            finally
            {
                ReturnBuildLock(cacheKey, current);
            }
        }
    }

    private async Task<RepoSymbolIndex?> BuildOrWaitAsync(string normalizedRepo, ReviewTarget target,
        string? rev, string cacheKey, RefCountedLock lockEntry, CancellationToken ct)
    {
        var isHistorical = !IsWorkingTreeRevision(rev ?? "WORKING");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lockEntry.Lifetime.Token);
        var lockAcquired = false;
        try
        {
            await lockEntry.Semaphore.WaitAsync(linked.Token).ConfigureAwait(false);
            lockAcquired = true;

            lock (_cacheSync)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (_buildLocks.GetValueOrDefault(cacheKey) != lockEntry) return null;
                if (TryGetIndex(cacheKey, out var cached))
                {
                    return cached;
                }
            }

            var built = await BuildIndexAsync(normalizedRepo, target, rev, linked.Token).ConfigureAwait(false);
            lock (_cacheSync)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (_buildLocks.GetValueOrDefault(cacheKey) != lockEntry) return null;
                if (built.EstimatedBytes <= _maxCacheBytes && (!isHistorical || _maxHistoricalRevisionCaches > 0))
                {
                    CacheIndex(cacheKey, built, isHistorical);
                }
            }

            return built;
        }
        catch (OperationCanceledException) when (lockEntry.Lifetime.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (lockAcquired)
            {
                lockEntry.Semaphore.Release();
            }
        }
    }

    private async Task<RepoSymbolIndex> BuildIndexAsync(
        string repoPath,
        ReviewTarget target,
        string? revision,
        CancellationToken ct)
    {
        var indexOnly = target is WorkingTreeTarget { StagedOnly: true };
        var files = await _git.ListRepositoryFilesAsync(repoPath, indexOnly ? null : revision, ct, indexOnly).ConfigureAwait(false);
        if (target is StashTarget stash)
        {
            var extra = await _git.ListRepositoryFilesAsync(repoPath, $"{stash.Revision}^3", ct).ConfigureAwait(false);
            files = files.Union(extra, StringComparer.Ordinal).ToArray();
        }
        var candidateFiles = files
            .Where(f => !IsIgnoredPath(f) && TreeSitterSymbolExtractor.DetectLanguage(f) != SupportedSyntaxLanguage.None)
            .Take(4000);

        var index = new RepoSymbolIndex();
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        await Parallel.ForEachAsync(candidateFiles, options, async (filePath, token) =>
        {
            try
            {
                var content = revision is null
                    ? await ReadWorktreeFileAsync(repoPath, filePath, token).ConfigureAwait(false)
                    : await _git.GetFileContentAsync(repoPath, target, filePath, DiffSide.Right, token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(content)) return;
                token.ThrowIfCancellationRequested();
                var symbols = TreeSitterSymbolExtractor.ExtractSymbols(filePath, content);
                lock (index)
                {
                    index.AddFile(symbols);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 跳过读取失败的单个文件，保留其他文件的符号。
            }
        }).ConfigureAwait(false);

        return index;
    }

    private static async Task<string> ReadWorktreeFileAsync(string repoPath, string relativePath, CancellationToken ct)
    {
        var fullPath = Path.Combine(repoPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length > 512 * 1024)
        {
            return string.Empty;
        }

        return await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
    }

    private static string? ResolveRevision(ReviewTarget target) => target switch
    {
        SingleCommitTarget c => c.Sha,
        CommitRangeTarget r => r.HeadSha,
        BranchCompareTarget b => b.TargetRef,
        StashTarget s => s.Revision,
        WorkingTreeTarget wt when wt.StagedOnly => ":INDEX",
        _ => null
    };

    private static bool IsIgnoredPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        foreach (var prefix in IgnoredPrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/" + prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int RankMatch(SymbolLocation match, string currentFile, string currentDir, string currentStem)
    {
        if (string.Equals(match.FilePath, currentFile, StringComparison.Ordinal))
        {
            return 0;
        }

        var matchStem = Path.GetFileNameWithoutExtension(match.FilePath);
        if (!string.IsNullOrEmpty(currentStem) &&
            string.Equals(matchStem, currentStem, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        var matchDir = Path.GetDirectoryName(match.FilePath)?.Replace('\\', '/') ?? string.Empty;
        if (string.Equals(matchDir, currentDir, StringComparison.Ordinal))
        {
            return 2;
        }

        return 3;
    }

    private static string MakeCacheKey(string repoPath, string revKey)
    {
        // Git 引用区分大小写，只有 Windows 仓库路径需要归一化。
        if (PathComparison == StringComparison.OrdinalIgnoreCase) repoPath = repoPath.ToUpperInvariant();
        return $"{repoPath}|{revKey}";
    }

    internal int CachedIndexCount { get { lock (_cacheSync) return _cache.Count; } }

    internal int CachedHistoricalCount
    {
        get
        {
            lock (_cacheSync)
            {
                return _historicalCount;
            }
        }
    }

    internal int ActiveBuildLockCount
    {
        get
        {
            lock (_cacheSync)
            {
                return _buildLocks.Count;
            }
        }
    }

    public void ReleaseRepository(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return;
        }

        var prefix = Path.GetFullPath(repoPath) + "|";
        Invalidate(key => key.StartsWith(prefix, PathComparison));
    }

    internal void ReleaseAll() => Invalidate(static _ => true);

    private void Invalidate(Func<string, bool> matches, bool workingTreeChanged = false)
    {
        List<KeyValuePair<string, RefCountedLock>> retired;
        lock (_cacheSync)
        {
            if (!workingTreeChanged)
            {
                foreach (var entry in _retryableBuilds.Where(pair => matches(pair.Value)).Select(pair => pair.Key).ToArray())
                    _retryableBuilds.Remove(entry);
            }

            retired = _buildLocks.Where(pair => matches(pair.Key)).ToList();
            foreach (var (key, entry) in retired)
            {
                entry.RefCount++; // 在锁外通知取消期间保留令牌源和信号量。
                if (workingTreeChanged) _retryableBuilds.Add(entry, key);
                _buildLocks.Remove(key);
            }

            foreach (var key in _cache.Keys.Where(matches).ToArray())
            {
                RemoveIndex(key);
            }
        }

        foreach (var (key, entry) in retired)
        {
            try
            {
                entry.Lifetime.Cancel();
            }
            catch (AggregateException ex)
            {
                // 取消回调可能抛错，仍需归还本次引用并继续取消其余构建。
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                ReturnBuildLock(key, entry);
            }
        }
    }

    private static bool IsWorkingTreeRevision(string revKey) =>
        string.Equals(revKey, "WORKING", StringComparison.Ordinal) ||
        string.Equals(revKey, "HEAD", StringComparison.Ordinal) || revKey == ":INDEX";

    private RefCountedLock RentBuildLock(string cacheKey)
    {
        if (!_buildLocks.TryGetValue(cacheKey, out var entry))
        {
            entry = new RefCountedLock();
            _buildLocks[cacheKey] = entry;
        }

        entry.RefCount++;
        return entry;
    }

    private void ReturnBuildLock(string cacheKey, RefCountedLock entry)
    {
        var shouldDispose = false;
        lock (_cacheSync)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                _retryableBuilds.Remove(entry);
                if (_buildLocks.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, entry))
                {
                    _buildLocks.Remove(cacheKey);
                }

                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
            entry.Lifetime.Dispose();
        }
    }

    private bool TryGetIndex(string key, out RepoSymbolIndex index)
    {
        if (!_cache.TryGetValue(key, out index!))
        {
            return false;
        }

        _lru.Remove(index.Node!);
        _lru.AddFirst(index.Node!);
        return true;
    }

    private void CacheIndex(string key, RepoSymbolIndex index, bool historical)
    {
        index.Node = _lru.AddFirst(key);
        index.Historical = historical;
        _cache[key] = index;
        _cacheBytes += index.EstimatedBytes;
        if (historical && ++_historicalCount > _maxHistoricalRevisionCaches)
        {
            RemoveIndex(_lru.Last(k => _cache[k].Historical));
        }

        while (_cacheBytes > _maxCacheBytes && _lru.Last is { } oldest)
        {
            RemoveIndex(oldest.Value);
        }
    }

    private void RemoveIndex(string key)
    {
        var index = _cache[key];
        _cache.Remove(key);
        _lru.Remove(index.Node!);
        _cacheBytes -= index.EstimatedBytes;
        if (index.Historical) _historicalCount--;
    }
}
