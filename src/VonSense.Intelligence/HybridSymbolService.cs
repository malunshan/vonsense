using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<string, LspJsonRpcClient> _clients = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _clientLock = new(1, 1);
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
        _activeLspName = null;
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
        if (_settings.Enabled && target is WorkingTreeTarget && !string.IsNullOrWhiteSpace(repoPath))
        {
            var ext = Path.GetExtension(filePath);
            var serverCfg = _settings.ResolveForExtension(ext);
            if (serverCfg is not null && !string.IsNullOrWhiteSpace(serverCfg.Command))
            {
                var lspHits = await TryQueryLspAsync(
                    repoPath,
                    filePath,
                    lineNumber,
                    column,
                    symbolName,
                    serverCfg,
                    ct).ConfigureAwait(false);
                if (lspHits.Count > 0)
                {
                    return lspHits;
                }
            }
        }

        return await _treeSitter
            .FindDefinitionsAsync(repoPath, target, filePath, lineNumber, column, symbolName, ct)
            .ConfigureAwait(false);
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
        string repoPath,
        string filePath,
        int lineNumber,
        int column,
        string symbolName,
        LspServerConfig serverCfg,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));

        var normalizedRepo = Path.GetFullPath(repoPath);
        var key = $"{normalizedRepo}|{serverCfg.Command}|{serverCfg.Arguments}";

        try
        {
            var client = await GetOrStartClientAsync(key, normalizedRepo, serverCfg, timeoutCts.Token)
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
                _activeLspName = Path.GetFileNameWithoutExtension(serverCfg.Command);
                return filtered;
            }
        }
        catch
        {
            // 若通道异常或进程退出，清理失败实例并静默回落至 Tree-sitter
            if (_clients.TryGetValue(key, out var broken) && broken.IsClosed &&
                _clients.TryRemove(key, out _))
            {
                broken.Dispose();
            }
        }

        return [];
    }

    private async Task<LspJsonRpcClient?> GetOrStartClientAsync(
        string key,
        string repoPath,
        LspServerConfig cfg,
        CancellationToken ct)
    {
        if (_clients.TryGetValue(key, out var existing) && !existing.IsClosed)
        {
            return existing;
        }

        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_clients.TryGetValue(key, out existing))
            {
                if (!existing.IsClosed)
                {
                    return existing;
                }

                _clients.TryRemove(key, out _);
                existing.Dispose();
            }

            var started = await LspJsonRpcClient
                .StartProcessAsync(cfg.Command, cfg.Arguments, repoPath, ct)
                .ConfigureAwait(false);
            _clients[key] = started;
            _activeLspName = Path.GetFileNameWithoutExtension(cfg.Command);
            return started;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    private void DisposeAllClients()
    {
        foreach (var kv in _clients)
        {
            if (_clients.TryRemove(kv.Key, out var client))
            {
                client.Dispose();
            }
        }
    }

    public void Dispose()
    {
        DisposeAllClients();
        _clientLock.Dispose();
    }
}
