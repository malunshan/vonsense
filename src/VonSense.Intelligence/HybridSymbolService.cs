using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Intelligence.Lsp;

namespace VonSense.Intelligence;

/// <summary>
/// 混合符号服务：当用户启用本地 LSP 且处于工作区模式时优先通过 LSP JSON-RPC 获取精确定义，
/// 超时、无结果或不可用时自动无缝降级回 Tree-sitter 索引。
/// </summary>
public sealed class HybridSymbolService(IGitService git) : ISymbolService, IDisposable
{
    private readonly TreeSitterSymbolService _treeSitter = new(git);
    private readonly object _sync = new();
    private readonly Dictionary<string, RepositorySession> _sessions = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Func<string, string, string, CancellationToken, Task<LspJsonRpcClient>> _startClient =
        LspJsonRpcClient.StartProcessAsync;

    private sealed class RepositorySession
    {
        public CancellationTokenSource Lifetime { get; } = new();
        public SemaphoreSlim Startup { get; } = new(1, 1);
        public Dictionary<LspServerConfig, LspJsonRpcClient> Clients { get; } = [];

        public void Close()
        {
            TryCleanup(Lifetime.Cancel);
            TryCleanup(Lifetime.Dispose);
            foreach (var client in Clients.Values)
            {
                TryCleanup(client.Dispose);
            }
        }
    }

    internal HybridSymbolService(IGitService git,
        Func<string, string, string, CancellationToken, Task<LspJsonRpcClient>> startClient) : this(git)
    {
        _startClient = startClient;
    }

    private LspSettings _settings = LspSettings.Default;
    private volatile string? _activeLspName;

    public string ActiveEngineLabel =>
        !_settings.Enabled
            ? "Tree-sitter"
            : string.IsNullOrEmpty(_activeLspName)
                ? AppLocalization.GetString("Symbol_EngineLspStandby")
                : $"Tree-sitter + LSP ({_activeLspName})";

    public void ConfigureLsp(LspSettings settings)
    {
        _settings = settings;
        DisposeAllClients();
    }

    public Task EnsureIndexedAsync(string repoPath, ReviewTarget target, CancellationToken ct = default)
        => _treeSitter.EnsureIndexedAsync(repoPath, target, ct);

    public async Task<IReadOnlyList<SymbolLocation>> FindDefinitionsAsync(
        string repoPath,
        ReviewTarget target,
        string filePath,
        int lineNumber,
        int column,
        string symbolName,
        CancellationToken ct = default)
    {
        var settings = _settings;
        var server = settings.Enabled && target is WorkingTreeTarget { StagedOnly: false } && !string.IsNullOrWhiteSpace(repoPath)
            ? settings.ResolveForExtension(Path.GetExtension(filePath))
            : null;
        if (server is null || string.IsNullOrWhiteSpace(server.Command))
        {
            return await _treeSitter.FindDefinitionsAsync(repoPath, target, filePath, lineNumber, column,
                symbolName, ct).ConfigureAwait(false);
        }

        var normalizedRepo = Path.GetFullPath(repoPath);
        using var query = BeginQuery(normalizedRepo, ct, out var session);
        try
        {
            var hits = await TryQueryLspAsync(session, normalizedRepo, filePath, lineNumber, column,
                symbolName, server, query.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            lock (_sync)
            {
                if (_sessions.GetValueOrDefault(normalizedRepo) != session) return [];
                if (hits.Count > 0) return hits;
            }

            var matches = await _treeSitter.FindDefinitionsAsync(normalizedRepo, target, filePath, lineNumber,
                column, symbolName, query.Token).ConfigureAwait(false);
            query.Token.ThrowIfCancellationRequested();
            return matches;
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return [];
        }
    }

    private CancellationTokenSource BeginQuery(string repoPath, CancellationToken ct, out RepositorySession session)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(repoPath, out session!))
            {
                _sessions[repoPath] = session = new RepositorySession();
            }

            return CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token);
        }
    }

    public Task<IReadOnlyList<SymbolLocation>> SearchSymbolsAsync(
        string repoPath,
        ReviewTarget target,
        string query,
        int maxResults = 50,
        CancellationToken ct = default)
        => _treeSitter.SearchSymbolsAsync(repoPath, target, query, maxResults, ct);

    public void InvalidateWorkingTree(string repoPath)
        => _treeSitter.InvalidateWorkingTree(repoPath);

    private async Task<IReadOnlyList<SymbolLocation>> TryQueryLspAsync(
        RepositorySession session,
        string normalizedRepo,
        string filePath,
        int lineNumber,
        int column,
        string symbolName,
        LspServerConfig serverCfg,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
        try
        {
            var client = await GetOrStartClientAsync(session, normalizedRepo, serverCfg, timeoutCts.Token)
                .ConfigureAwait(false);
            if (client is null)
            {
                return [];
            }

            var fullFilePath = Path.Combine(normalizedRepo, filePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullFilePath))
            {
                return [];
            }

            var content = await File.ReadAllTextAsync(fullFilePath, timeoutCts.Token).ConfigureAwait(false);
            var langId = LspJsonRpcClient.MapExtensionToLanguageId(Path.GetExtension(filePath));
            await client.DidOpenOrChangeAsync(fullFilePath, langId, content, timeoutCts.Token).ConfigureAwait(false);

            var locations = await client.RequestDefinitionAsync(
                fullFilePath,
                lineNumber,
                column,
                symbolName,
                normalizedRepo,
                timeoutCts.Token).ConfigureAwait(false);

            var filtered = locations
                .Where(loc => !(string.Equals(loc.FilePath, filePath, StringComparison.Ordinal) &&
                                loc.LineNumber == lineNumber))
                .ToList();

            if (filtered.Count > 0)
            {
                lock (_sync)
                {
                    if (_sessions.GetValueOrDefault(normalizedRepo) != session) return [];
                    _activeLspName = Path.GetFileNameWithoutExtension(serverCfg.Command);
                }
                return filtered;
            }
        }
        catch
        {
            // 若通道异常或进程退出，清理失败实例并静默回落至 Tree-sitter
            LspJsonRpcClient? broken = null;
            lock (_sync)
            {
                if (_sessions.GetValueOrDefault(normalizedRepo) == session &&
                    session.Clients.GetValueOrDefault(serverCfg) is { IsClosed: true })
                {
                    session.Clients.Remove(serverCfg, out broken);
                    RefreshActiveLspName();
                }
            }

            if (broken is not null) TryCleanup(broken.Dispose);
        }

        return [];
    }

    private async Task<LspJsonRpcClient?> GetOrStartClientAsync(
        RepositorySession session,
        string repoPath,
        LspServerConfig cfg,
        CancellationToken ct)
    {
        await session.Startup.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LspJsonRpcClient? existing;
            lock (_sync)
            {
                if (_sessions.GetValueOrDefault(repoPath) != session) return null;
                if (session.Clients.TryGetValue(cfg, out existing))
                {
                    if (!existing.IsClosed) return existing;
                    session.Clients.Remove(cfg);
                    RefreshActiveLspName();
                }
            }

            if (existing is not null) TryCleanup(existing.Dispose);
            var started = await _startClient(cfg.Command, cfg.Arguments, repoPath, ct).ConfigureAwait(false);
            lock (_sync)
            {
                // 初始化期间仓库可能已经关闭，甚至以相同路径重新打开。
                if (!ct.IsCancellationRequested && _sessions.GetValueOrDefault(repoPath) == session)
                {
                    session.Clients[cfg] = started;
                    _activeLspName = Path.GetFileNameWithoutExtension(cfg.Command);
                    return started;
                }
            }

            started.Dispose();
            return null;
        }
        finally
        {
            session.Startup.Release();
        }
    }

    private void DisposeAllClients()
    {
        RepositorySession[] sessions;
        lock (_sync)
        {
            sessions = [.. _sessions.Values];
            _sessions.Clear();
            _activeLspName = null;
        }

        foreach (var session in sessions)
        {
            TryCleanup(session.Close);
        }
    }

    public void Dispose()
    {
        try
        {
            DisposeAllClients();
        }
        finally
        {
            _treeSitter.ReleaseAll();
        }
    }

    internal int CachedTreeSitterIndexCount => _treeSitter.CachedIndexCount;
    internal int ActiveLspClientCount
    {
        get
        {
            lock (_sync)
            {
                return _sessions.Values.Sum(s => s.Clients.Count);
            }
        }
    }

    public void ReleaseRepository(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return;
        }

        RepositorySession? session;
        lock (_sync)
        {
            _sessions.Remove(Path.GetFullPath(repoPath), out session);
            RefreshActiveLspName();
        }

        try
        {
            session?.Close();
        }
        finally
        {
            _treeSitter.ReleaseRepository(repoPath);
        }
    }

    // 调用方持有 _sync。保留仍在使用的引擎，否则选取其他存活客户端。
    private void RefreshActiveLspName()
    {
        string? remaining = null;
        foreach (var session in _sessions.Values)
        {
            foreach (var (config, client) in session.Clients)
            {
                if (client.IsClosed) continue;
                var name = Path.GetFileNameWithoutExtension(config.Command);
                if (name == _activeLspName) return;
                remaining ??= name;
            }
        }

        _activeLspName = remaining;
    }

    private static void TryCleanup(Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch (Exception ex)
        {
            // 单个取消回调或服务器的清理失败不应影响其余资源。
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }
}
