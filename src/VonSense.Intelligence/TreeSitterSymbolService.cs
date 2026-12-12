using System.Collections.Concurrent;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Intelligence;

public sealed class TreeSitterSymbolService(IGitService git) : ISymbolService
{
    private static readonly string[] IgnoredPrefixes =
    [
        "node_modules/", "bin/", "obj/", ".git/", "dist/", "build/", "out/", "__pycache__/", ".venv/", "venv/", ".vs/", ".idea/"
    ];

    private sealed class RepoSymbolIndex
    {
        public Dictionary<string, List<SymbolLocation>> ByName { get; } = new(StringComparer.Ordinal);
        public List<SymbolLocation> All { get; } = [];
    }

    private readonly IGitService _git = git;
    private readonly ConcurrentDictionary<string, RepoSymbolIndex> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _buildLocks = new(StringComparer.Ordinal);

    public string ActiveEngineLabel => "Tree-sitter";

    public void ConfigureLsp(LspSettings settings)
    {
    }

    public async Task EnsureIndexedAsync(string repoPath, ReviewTarget target, CancellationToken ct = default)
    {
        await GetOrBuildIndexAsync(repoPath, target, ct).ConfigureAwait(false);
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
        _cache.TryRemove(MakeCacheKey(normalized, "WORKING"), out _);
        _cache.TryRemove(MakeCacheKey(normalized, "HEAD"), out _);
    }

    private async Task<RepoSymbolIndex> GetOrBuildIndexAsync(
        string repoPath,
        ReviewTarget target,
        CancellationToken ct)
    {
        var normalizedRepo = Path.GetFullPath(repoPath);
        var rev = ResolveRevision(target);
        var revKey = rev ?? "WORKING";
        var cacheKey = MakeCacheKey(normalizedRepo, revKey);

        if (_cache.TryGetValue(cacheKey, out var existing))
        {
            return existing;
        }

        var gate = _buildLocks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(cacheKey, out existing))
            {
                return existing;
            }

            var built = await BuildIndexAsync(normalizedRepo, target, rev, ct).ConfigureAwait(false);
            _cache[cacheKey] = built;
            return built;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<RepoSymbolIndex> BuildIndexAsync(
        string repoPath,
        ReviewTarget target,
        string? revision,
        CancellationToken ct)
    {
        var files = await _git.ListRepositoryFilesAsync(repoPath, revision, ct).ConfigureAwait(false);
        var candidateFiles = files
            .Where(f => !IsIgnoredPath(f) && TreeSitterSymbolExtractor.DetectLanguage(f) != SupportedSyntaxLanguage.None)
            .Take(4000)
            .ToList();

        var index = new RepoSymbolIndex();
        var bag = new ConcurrentBag<SymbolLocation>();
        using var throttler = new SemaphoreSlim(4, 4);

        var tasks = candidateFiles.Select(async filePath =>
        {
            await throttler.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var content = revision is null
                    ? await ReadWorktreeFileAsync(repoPath, filePath, ct).ConfigureAwait(false)
                    : await _git.GetFileContentAsync(repoPath, target, filePath, DiffSide.Right, ct).ConfigureAwait(false);

                if (string.IsNullOrEmpty(content))
                {
                    return;
                }

                var symbols = TreeSitterSymbolExtractor.ExtractSymbols(filePath, content);
                foreach (var sym in symbols)
                {
                    bag.Add(sym);
                }
            }
            catch
            {
                // 跳过单文件读取或解析异常，避免阻塞整体索引
            }
            finally
            {
                throttler.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var sym in bag)
        {
            index.All.Add(sym);
            if (!index.ByName.TryGetValue(sym.SymbolName, out var list))
            {
                list = [];
                index.ByName[sym.SymbolName] = list;
            }

            list.Add(sym);
        }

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
        StashTarget s => s.StashRef,
        WorkingTreeTarget wt when wt.StagedOnly => "HEAD",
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

    private static string MakeCacheKey(string repoPath, string revKey) => $"{repoPath}|{revKey}";
}
