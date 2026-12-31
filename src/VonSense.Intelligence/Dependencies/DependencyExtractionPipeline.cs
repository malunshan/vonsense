using System.Collections.Concurrent;
using VonSense.Intelligence.Signals;
using System.Security.Cryptography;
using System.Text;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;
using VonSense.Intelligence.Dependencies.Extractors;

namespace VonSense.Intelligence.Dependencies;

public sealed record ProjectMapBudgets(
    int MaxPathEntriesTotal = 50_000,
    long MaxPathBytesTotal = 8 * 1024 * 1024,
    int MaxDistinctContents = 4_000,
    int MaxSingleFileBytes = 512 * 1024,
    long MaxTotalReadBytes = 64 * 1024 * 1024,
    int MaxDeclarations = 30_000,
    int MaxCacheEntries = 4_000,
    long MaxCacheEstimatedBytes = 16 * 1024 * 1024,
    long MaxActiveGraphEstimatedBytes = 16 * 1024 * 1024,
    int MaxParseConcurrency = 2)
{
    public static ProjectMapBudgets Default { get; } = new();
}

/// <summary>
/// 可插拔静态依赖管线：静态注册首批五组适配器，严格执行两阶段解析、LRU 缓存预算、单建图并发与全链路取消。
/// </summary>
public sealed class DependencyExtractionPipeline : IProjectMapService
{
    private const int MaxRetainedUnresolvedPerSide = 2_000;
    private const int MaxUnresolvedCandidates = 16;
    private const int MaxUnresolvedDetailChars = 240;
    private const int MaxDisplayedMissingOwners = 4;

    private static readonly string[] JsTsExtensions =
        [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".json"];

    private static readonly string[] JsTsIndexNames =
        ["index.ts", "index.tsx", "index.js", "index.jsx", "index.mjs", "index.cjs"];

    private readonly IGitService _git;
    private readonly ProjectMapBudgets _budgets;
    private readonly IReadOnlyList<IDependencyExtractor> _extractors;

    // 全应用同时最多 1 个建图任务，内部最多 2 个文件解析并发
    private readonly object _buildCancelSync = new();
    private CancellationTokenSource? _activeBuildCts;
    private readonly SemaphoreSlim _singleBuildGate = new(1, 1);

    // 阶段一提取结果 LRU 缓存：键为 (ContentFingerprint, ExtractorId, RuleVersion)
    private readonly object _cacheSync = new();
    private readonly Dictionary<ExtractionCacheKey, LinkedListNode<CacheEntry>> _cacheMap = new();
    private readonly LinkedList<CacheEntry> _cacheLru = new();
    private long _cacheEstimatedBytes;

    // 仅保留 1 份活动图
    private readonly object _activeSync = new();
    private readonly SignalFactsCache _signalCache = new();
    private ProjectMapSnapshot? _activeSnapshot;
    private bool _disposed;

    public DependencyExtractionPipeline(
        IGitService git,
        ProjectMapBudgets? budgets = null,
        IReadOnlyList<IDependencyExtractor>? extractors = null)
    {
        _git = git;
        _budgets = budgets ?? ProjectMapBudgets.Default;
        _extractors = extractors ??
        [
            new CsprojDependencyExtractor(),
            new PackageJsonDependencyExtractor(),
            new CppIncludeDependencyExtractor(),
            new JsTsImportDependencyExtractor(),
            new CSharpUsingCandidateExtractor()
        ];
    }

    public ProjectMapSnapshot? ActiveSnapshot
    {
        get
        {
            lock (_activeSync)
            {
                return _activeSnapshot;
            }
        }
    }

    public int CachedExtractionCount
    {
        get
        {
            lock (_cacheSync)
            {
                return _cacheMap.Count;
            }
        }
    }

    public long CachedExtractionBytes
    {
        get
        {
            lock (_cacheSync)
            {
                return _cacheEstimatedBytes;
            }
        }
    }

    public async Task<ProjectMapSnapshot> BuildSnapshotAsync(
        ProjectMapBuildRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        // 若已有相同快照键的活动图且未要求强制重建，直接复用
        var snapshotKey = await _git.ResolveProjectMapSnapshotKeyAsync(
            request.RepoPath,
            request.Target,
            request.WorkingTreeGeneration,
            ct).ConfigureAwait(false);

        if (snapshotKey is null)
        {
            var unsupported = ProjectMapSnapshot.Unsupported(request.Target);
            SetActiveSnapshot(unsupported);
            return unsupported;
        }

        if (!request.ForceRebuild)
        {
            var existing = ActiveSnapshot;
            if (existing is not null &&
                existing.SnapshotKey is not null && existing.Signals?.IncludeAll == request.IncludeAllSignals &&
                string.Equals(existing.SnapshotKey.CacheKey, snapshotKey.CacheKey, StringComparison.Ordinal) &&
                existing.Coverage.Status is ProjectMapBuildStatus.Complete or ProjectMapBuildStatus.EmptyRepository)
            {
                // 同步最新的已审/变更状态（纯内存轻量重算，不重扫磁盘与 AST）
                var refreshed = RefreshSnapshotReviewMetadata(existing, request.ChangedFiles, request.ReviewedFiles);
                if (!ReferenceEquals(refreshed, existing))
                {
                    SetActiveSnapshot(refreshed);
                }

                return refreshed;
            }
        }

        // 抢占式取消上一个在途建图任务，保证全应用同时最多 1 个建图任务运行
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationTokenSource? previous;
        lock (_buildCancelSync)
        {
            previous = _activeBuildCts;
            _activeBuildCts = linkedCts;
        }

        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 上一个建图已经退出并释放
        }

        var token = linkedCts.Token;
        await _singleBuildGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var built = await BuildSnapshotCoreAsync(request, snapshotKey, token).ConfigureAwait(false);
            if (!token.IsCancellationRequested)
            {
                SetActiveSnapshot(built);
            }

            return built;
        }
        finally
        {
            _singleBuildGate.Release();
            lock (_buildCancelSync)
            {
                if (ReferenceEquals(_activeBuildCts, linkedCts))
                {
                    _activeBuildCts = null;
                }
            }
        }
    }

    public void InvalidateWorkingTree(string repoPath)
    {
        lock (_activeSync)
        {
            if (_activeSnapshot?.SnapshotKey is { } key &&
                string.Equals(key.RepoPath, repoPath, StringComparison.OrdinalIgnoreCase) &&
                (key.HeadKind is ProjectMapSnapshotSideKind.Index or ProjectMapSnapshotSideKind.WorkingDisk))
            {
                _activeSnapshot = null;
            }
        }
    }

    public void ReleaseRepository(string repoPath)
    {
        lock (_buildCancelSync)
        {
            if (_activeSnapshot?.SnapshotKey is { } key &&
                string.Equals(key.RepoPath, repoPath, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    _activeBuildCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        lock (_activeSync)
        {
            if (_activeSnapshot?.SnapshotKey is { } key &&
                string.Equals(key.RepoPath, repoPath, StringComparison.OrdinalIgnoreCase))
            {
                _activeSnapshot = null;
            }
        }
    }

    public void ClearActiveSnapshot()
    {
        lock (_activeSync)
        {
            _activeSnapshot = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_buildCancelSync)
        {
            try
            {
                _activeBuildCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            _activeBuildCts = null;
        }

        ClearActiveSnapshot();
        lock (_cacheSync)
        {
            _cacheMap.Clear();
            _cacheLru.Clear();
            _cacheEstimatedBytes = 0;
        }

        _singleBuildGate.Dispose();
    }

    private void SetActiveSnapshot(ProjectMapSnapshot snapshot)
    {
        lock (_activeSync)
        {
            _activeSnapshot = snapshot;
        }
    }

    private async Task<ProjectMapSnapshot> BuildSnapshotCoreAsync(
        ProjectMapBuildRequest request,
        ProjectMapSnapshotKey key,
        CancellationToken ct)
    {
        var skipReasons = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var budgetState = new BuildBudgetState(_budgets);

        // 1. 一致快照路径列举（两侧合计受 50,000 条 / 8 MiB 硬上限约束）
        var headList = await _git.ListSnapshotFilesAsync(
            request.RepoPath,
            key.HeadKind,
            key.HeadRevision,
            _budgets.MaxPathEntriesTotal,
            _budgets.MaxPathBytesTotal,
            ct).ConfigureAwait(false);

        if (headList.Status == ProjectSnapshotListStatus.Failed)
        {
            return ProjectMapSnapshot.Failed(key, request.Target, headList.ErrorMessage ?? "Failed to list snapshot files.");
        }

        var remainingEntries = Math.Max(0, _budgets.MaxPathEntriesTotal - headList.Files.Count);
        var remainingBytes = Math.Max(0L, _budgets.MaxPathBytesTotal - headList.TotalBytesRead);

        ProjectSnapshotFileListResult baseList;
        if (key.BaseKind == ProjectMapSnapshotSideKind.Empty)
        {
            baseList = new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.EmptyRepository, [], [], 0);
        }
        else if (remainingEntries == 0 || remainingBytes == 0)
        {
            baseList = new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.Truncated, [], [], 0);
        }
        else
        {
            baseList = await _git.ListSnapshotFilesAsync(
                request.RepoPath,
                key.BaseKind,
                key.BaseRevision,
                remainingEntries,
                remainingBytes,
                ct).ConfigureAwait(false);
        }

        if (baseList.Status == ProjectSnapshotListStatus.Failed)
        {
            skipReasons.TryAdd($"Base snapshot enumeration failed: {baseList.ErrorMessage}", 0);
        }

        if (headList.Status == ProjectSnapshotListStatus.EmptyRepository &&
            baseList.Status == ProjectSnapshotListStatus.EmptyRepository &&
            headList.Files.Count == 0 && baseList.Files.Count == 0)
        {
            return ProjectMapSnapshot.EmptyRepo(key, request.Target);
        }

        if (headList.ConflictedPaths.Count > 0) skipReasons.TryAdd("Unmerged index entries.", 0);
        var headPathTruncated = headList.Status == ProjectSnapshotListStatus.Truncated;
        var basePathTruncated = baseList.Status == ProjectSnapshotListStatus.Truncated;
        if (headPathTruncated) skipReasons.TryAdd("Head snapshot path limit reached (50,000 entries / 8 MiB).", 0);
        if (basePathTruncated) skipReasons.TryAdd("Base snapshot path limit reached (50,000 entries / 8 MiB).", 0);

        // 2. 收集变更文件与已审状态
        var changedFilesMap = new Dictionary<string, FileChangeItem>(StringComparer.Ordinal);
        IReadOnlyList<FileChangeItem> changedList = request.ChangedFiles ?? [];
        if (request.ChangedFiles is null)
        {
            try
            {
                changedList = await _git.GetTargetFilesAsync(request.RepoPath, request.Target, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skipReasons.TryAdd($"Changed files query unavailable: {ex.Message}", 0);
            }
        }

        foreach (var item in changedList)
        {
            var norm = ProjectMapGraphBuilder.NormalizeGitPath(item.Path);
            if (norm.Length > 0)
            {
                changedFilesMap[norm] = item;
            }
        }

        var reviewedMap = request.ReviewedFiles ?? new Dictionary<string, bool>(StringComparer.Ordinal);

        // 3. 模块分区
        var partition = ProjectMapGraphBuilder.BuildModulePartition(headList.Files, changedFilesMap, reviewedMap);

        // 4. 筛选两侧需要解析的文件，并按优先级排序：清单 -> 变更文件 -> 聚焦目录 -> 其他
        var focusDir = ProjectMapGraphBuilder.NormalizeGitPath(request.FocusDirectory ?? string.Empty);

        await using var analysis = new SignalAnalysisSession(_signalCache, request.IncludeAllSignals, ct);
        var headSideResult = await ExtractAndBindSideAsync(
            request.RepoPath,
            key.HeadKind,
            key.HeadRevision,
            DiffSide.Right,
            headList,
            partition.FileToModuleId,
            changedFilesMap,
            focusDir,
            budgetState,
            skipReasons,
            ct, analysis).ConfigureAwait(false);

        var canCompareBase = key.BaseKind != ProjectMapSnapshotSideKind.Empty &&
                             !headPathTruncated &&
                             !basePathTruncated &&
                             baseList.Status != ProjectSnapshotListStatus.Failed;

        SideBindingResult baseSideResult;
        if (key.BaseKind == ProjectMapSnapshotSideKind.Empty)
        {
            baseSideResult = SideBindingResult.Empty;
            canCompareBase = !headPathTruncated && headSideResult.IsComplete;
        }
        else if (canCompareBase)
        {
            // 对基线侧构建文件->模块映射（优先复用目标侧分区映射，再把仅存在于基线侧的旧路径/删除路径映射到最近模块）
            var baseFileToModule = BuildBaseFileToModuleMap(baseList.Files, partition, changedFilesMap);
            baseSideResult = await ExtractAndBindSideAsync(
                request.RepoPath,
                key.BaseKind,
                key.BaseRevision,
                DiffSide.Left,
                baseList,
                baseFileToModule,
                changedFilesMap,
                focusDir,
                budgetState,
                skipReasons,
                ct).ConfigureAwait(false);
            canCompareBase = headSideResult.IsComplete && baseSideResult.IsComplete;
        }
        else
        {
            baseSideResult = SideBindingResult.Empty;
        }

        // 5. 聚合与双侧依赖差异
        var (edges, annotatedEvidences, enrichedNodes) = ProjectMapGraphBuilder.AggregateAndDiff(
            partition.Modules,
            baseSideResult.Evidences,
            headSideResult.Evidences,
            canCompareBase);

        var unresolved = new List<UnresolvedReference>(headSideResult.Unresolved.Count + baseSideResult.Unresolved.Count);
        unresolved.AddRange(headSideResult.Unresolved);
        // 仅收录基线侧中冲突/关键删除相关未解析项，避免重复噪声
        foreach (var u in baseSideResult.Unresolved)
        {
            if (u.Reason == UnresolvedReason.ConflictedIndex)
            {
                unresolved.Add(u);
            }
        }

        // 6. 活动图内存预算估算与 16 MiB 截断保护
        var estimatedGraphBytes = EstimateGraphMemoryBytes(headList.Files, enrichedNodes, edges, annotatedEvidences, unresolved);
        var graphTruncated = false;
        if (estimatedGraphBytes > _budgets.MaxActiveGraphEstimatedBytes)
        {
            graphTruncated = true;
            skipReasons.TryAdd("Active graph memory limit reached (16 MiB); detail entries truncated.", 0);
            unresolved = unresolved.Take(500).ToList();
            annotatedEvidences = annotatedEvidences.Take(10_000).ToList();
            estimatedGraphBytes = EstimateGraphMemoryBytes(headList.Files, enrichedNodes, edges, annotatedEvidences, unresolved);
        }

        var isComplete = !headPathTruncated &&
                         !basePathTruncated &&
                         baseList.Status != ProjectSnapshotListStatus.Failed &&
                         !graphTruncated &&
                         headSideResult.IsComplete &&
                         baseSideResult.IsComplete &&
                         !headSideResult.HasSyntaxErrors &&
                         headList.ConflictedPaths.Count == 0;

        var hasPendingInRepo = unresolved.Any(u => u.IsPendingInRepo);
        var coverage = new MapCoverageReport(
            Status: isComplete ? ProjectMapBuildStatus.Complete : ProjectMapBuildStatus.Partial,
            ScannedFiles: headSideResult.ScannedFiles,
            TotalFiles: headPathTruncated ? null : headList.Files.Count,
            ParsedDistinctContents: budgetState.DistinctContentsParsed,
            TotalBytesRead: budgetState.TotalBytesRead,
            CollectedDeclarations: budgetState.DeclarationsCollected,
            ComparableDiffAvailable: canCompareBase && !graphTruncated,
            ReverseScanComplete: !headPathTruncated && headSideResult.IsComplete && !graphTruncated,
            SkipReasons: skipReasons.Keys.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            ErrorMessage: null,
            HasPendingInRepoUnresolved: hasPendingInRepo)
        {
            EligibleFiles = headPathTruncated ? null : headSideResult.EligibleFiles,
            SyntaxErrorFileCount = headSideResult.SyntaxErrorFileCount
        };

        var snapshot = new ProjectMapSnapshot(
            SnapshotKey: key,
            Target: request.Target,
            Coverage: coverage,
            AllFiles: headList.Files,
            BaseFiles: baseList.Files,
            ChangedFiles: changedFilesMap,
            ReviewedFiles: reviewedMap,
            Modules: enrichedNodes,
            FileToModuleId: partition.FileToModuleId,
            Edges: edges,
            FileEvidences: annotatedEvidences,
            UnresolvedReferences: unresolved,
            EstimatedMemoryBytes: estimatedGraphBytes,
            HasManifestBoundaries: partition.HasManifestBoundaries);
        var facts = await analysis.FinishAsync().ConfigureAwait(false);
        return snapshot with { Signals = ProjectSignalProjection.Build(snapshot, facts, headSideResult.Evidences,
            request.IncludeAllSignals, !coverage.ReverseScanComplete || coverage.HasPendingInRepoUnresolved) };
    }

    private async Task<SideBindingResult> ExtractAndBindSideAsync(
        string repoPath,
        ProjectMapSnapshotSideKind sideKind,
        string? revision,
        DiffSide side,
        ProjectSnapshotFileListResult listResult,
        IReadOnlyDictionary<string, string> fileToModuleId,
        IReadOnlyDictionary<string, FileChangeItem> changedFiles,
        string focusDir,
        BuildBudgetState budgetState,
        ConcurrentDictionary<string, byte> skipReasons,
        CancellationToken ct, SignalAnalysisSession? analysis = null)
    {
        var unresolved = new List<UnresolvedReference>();
        const int unresolvedCap = MaxRetainedUnresolvedPerSide;
        var unresolvedTruncated = false;
        var allPathsSet = new HashSet<string>(StringComparer.Ordinal);
        var allPathsCaseInsensitive = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in listResult.Files)
        {
            if (entry.IsDeleted) continue;
            var norm = ProjectMapGraphBuilder.NormalizeGitPath(entry.Path);
            if (norm.Length == 0) continue;

            if (entry.IsConflicted)
            {
                TryAddUnresolved(
                    unresolved,
                    new UnresolvedReference(
                        norm,
                        1,
                        norm,
                        UnresolvedReason.ConflictedIndex,
                        "Index entry has unmerged conflict stages",
                        Side: side),
                    unresolvedCap,
                    ref unresolvedTruncated,
                    skipReasons);
                continue;
            }

            allPathsSet.Add(norm);
            if (!allPathsCaseInsensitive.TryGetValue(norm, out var ciList))
            {
                ciList = [];
                allPathsCaseInsensitive[norm] = ciList;
            }

            ciList.Add(norm);
        }

        // 挑选可提取的文件并按优先级排序
        var candidates = new List<(ProjectSnapshotFileEntry Entry, string NormPath, IDependencyExtractor? Extractor, int Priority)>();
        foreach (var entry in listResult.Files)
        {
            if (entry.IsDeleted || entry.IsConflicted) continue;
            var norm = ProjectMapGraphBuilder.NormalizeGitPath(entry.Path);
            var extractor = FindExtractor(norm);
            // Python has facts only on the head side. Never submit it to declaration extraction.
            if (extractor is null && (analysis == null ||
                TreeSitterSymbolExtractor.DetectLanguage(norm) != SupportedSyntaxLanguage.Python ||
                !analysis.InScope(norm))) continue;

            var priority = ComputeFilePriority(norm, changedFiles, focusDir);
            candidates.Add((entry, norm, extractor, priority));
        }

        candidates.Sort((a, b) =>
        {
            var p = a.Priority.CompareTo(b.Priority);
            return p != 0 ? p : string.CompareOrdinal(a.NormPath, b.NormPath);
        });

        var extractedByFile = new ConcurrentDictionary<string, (IDependencyExtractor Extractor, RawExtractionResult Result)>(StringComparer.Ordinal);
        var hasSyntaxErrors = false;
        var sideComplete = true;
        var scannedCount = 0;

        async ValueTask<bool> QueueFactsOnlyAsync(string path, string fingerprint, byte[] bytes)
        {
            if (!LooksBinary(bytes) && !analysis!.Cached(path, fingerprint))
            {
                if (!budgetState.TryReserveDistinctContent(fingerprint))
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Distinct content limit reached ({_budgets.MaxDistinctContents}).", 0);
                    return false;
                }
                await analysis.QueueAsync(path, bytes).ConfigureAwait(false);
            }
            Interlocked.Increment(ref scannedCount);
            return true;
        }

        // 区分缓存命中 vs 待读取内容
        var toReadGitBlobs = new List<(ProjectSnapshotFileEntry Entry, string NormPath, IDependencyExtractor? Extractor)>();
        var toReadDiskFiles = new List<(ProjectSnapshotFileEntry Entry, string NormPath, IDependencyExtractor? Extractor)>();

        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();

            if (!string.IsNullOrEmpty(item.Entry.BlobId))
            {
                if (item.Extractor == null)
                {
                    if (analysis!.Cached(item.NormPath, item.Entry.BlobId)) scannedCount++;
                    else toReadGitBlobs.Add((item.Entry, item.NormPath, null));
                    continue;
                }
                var variant = item.Extractor.GetCacheVariant(item.NormPath);
                var cacheKey = new ExtractionCacheKey(item.Entry.BlobId, item.Extractor.Id, item.Extractor.RuleVersion, variant);
                if (TryGetCachedExtraction(cacheKey, out var cached) && (analysis?.Cached(item.NormPath, cacheKey.Fingerprint) ?? true))
                {
                    if (!budgetState.TryReserveDeclarations(CountExtractionBudgetItems(cached)))
                    {
                        Volatile.Write(ref sideComplete, false);
                        skipReasons.TryAdd($"Declaration budget reached ({_budgets.MaxDeclarations}).", 0);
                        break;
                    }

                    extractedByFile[item.NormPath] = (item.Extractor, cached);
                    if (cached.HasSyntaxErrors) Volatile.Write(ref hasSyntaxErrors, true);
                    Interlocked.Increment(ref scannedCount);
                    continue;
                }

                toReadGitBlobs.Add((item.Entry, item.NormPath, item.Extractor));
            }
            else if (sideKind == ProjectMapSnapshotSideKind.WorkingDisk)
            {
                toReadDiskFiles.Add((item.Entry, item.NormPath, item.Extractor));
            }
        }

        // 批量读取 Git 历史/索引对象（git cat-file --batch，避免逐文件启动 git 进程）
        if (toReadGitBlobs.Count > 0 && Volatile.Read(ref sideComplete))
        {
            var pendingOids = new List<string>();
            var seenOid = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in toReadGitBlobs)
            {
                var oid = item.Entry.BlobId!;
                if (seenOid.Add(oid))
                {
                    pendingOids.Add(oid);
                }
            }

            // 分批 512 个对象请求 cat-file --batch，确保每批检查取消与预算
            const int batchSize = 512;
            var loadedBlobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            for (var offset = 0; offset < pendingOids.Count; offset += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var remainingReadBudget = _budgets.MaxTotalReadBytes - budgetState.TotalBytesRead;
                if (remainingReadBudget <= 0)
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Read byte budget reached ({_budgets.MaxTotalReadBytes / (1024 * 1024)} MiB).", 0);
                    break;
                }

                var slice = pendingOids.Skip(offset).Take(batchSize).ToArray();
                var batchMap = await _git.ReadBlobsBatchAsync(
                    repoPath,
                    slice,
                    _budgets.MaxSingleFileBytes,
                    remainingReadBudget,
                    ct).ConfigureAwait(false);

                foreach (var (oid, bytes) in batchMap)
                {
                    loadedBlobs[oid] = bytes;
                    budgetState.AddReadBytes(bytes.Length);
                }

                if (budgetState.TotalBytesRead >= _budgets.MaxTotalReadBytes)
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Read byte budget reached ({_budgets.MaxTotalReadBytes / (1024 * 1024)} MiB).", 0);
                    break;
                }
            }

            // 最多 2 并发解析提取
            using var parseGate = new SemaphoreSlim(Math.Max(1, _budgets.MaxParseConcurrency));
            var tasks = new List<Task>();
            var parsedInBatch = new ConcurrentDictionary<ExtractionCacheKey, RawExtractionResult>();

            foreach (var item in toReadGitBlobs)
            {
                ct.ThrowIfCancellationRequested();
                if (!Volatile.Read(ref sideComplete))
                {
                    break;
                }

                var oid = item.Entry.BlobId!;
                if (!loadedBlobs.TryGetValue(oid, out var rawBytes))
                {
                    // 单文件超过 512 KiB 或因总读取预算未读到
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Skipped oversized or unread blob: {item.NormPath}", 0);
                    continue;
                }

                if (item.Extractor == null)
                {
                    if (!await QueueFactsOnlyAsync(item.NormPath, oid, rawBytes).ConfigureAwait(false)) break;
                    continue;
                }
                var variant = item.Extractor.GetCacheVariant(item.NormPath);
                var cacheKey = new ExtractionCacheKey(oid, item.Extractor.Id, item.Extractor.RuleVersion, variant);
                if (parsedInBatch.TryGetValue(cacheKey, out var alreadyParsed) && (analysis?.Cached(item.NormPath, cacheKey.Fingerprint) ?? true))
                {
                    if (!budgetState.TryReserveDeclarations(CountExtractionBudgetItems(alreadyParsed)))
                    {
                        Volatile.Write(ref sideComplete, false);
                        skipReasons.TryAdd($"Declaration budget reached ({_budgets.MaxDeclarations}).", 0);
                        break;
                    }

                    extractedByFile[item.NormPath] = (item.Extractor, alreadyParsed);
                    if (alreadyParsed.HasSyntaxErrors) Volatile.Write(ref hasSyntaxErrors, true);
                    Interlocked.Increment(ref scannedCount);
                    continue;
                }

                var distinctKey = string.IsNullOrEmpty(variant) ? oid : $"{oid}|{variant}";
                if (!budgetState.TryReserveDistinctContent(distinctKey))
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Distinct content limit reached ({_budgets.MaxDistinctContents}).", 0);
                    break;
                }

                // 跳过二进制文件
                if (LooksBinary(rawBytes))
                {
                    Interlocked.Increment(ref scannedCount);
                    continue;
                }

                var capturedItem = item;
                var capturedBytes = rawBytes;
                var capturedKey = cacheKey;

                // Bound outstanding producers too: a full channel must not pin an unbounded list of source buffers.
                if (tasks.Count >= Math.Max(1, _budgets.MaxParseConcurrency))
                {
                    var completed = await Task.WhenAny(tasks).ConfigureAwait(false);
                    tasks.Remove(completed);
                    await completed.ConfigureAwait(false);
                }
                await parseGate.WaitAsync(ct).ConfigureAwait(false);
                if (!Volatile.Read(ref sideComplete))
                {
                    parseGate.Release();
                    break;
                }

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var text = DecodeUtf8WithoutBom(capturedBytes);
                        var res = analysis?.Extract(capturedItem.Extractor, capturedItem.NormPath, capturedKey.Fingerprint, text)
                            ?? capturedItem.Extractor.Extract(capturedItem.NormPath, text, ct);
                        PutCachedExtraction(capturedKey, res);
                        parsedInBatch[capturedKey] = res;

                        if (budgetState.TryReserveDeclarations(CountExtractionBudgetItems(res)))
                        {
                            extractedByFile[capturedItem.NormPath] = (capturedItem.Extractor, res);
                            if (res.HasSyntaxErrors) Volatile.Write(ref hasSyntaxErrors, true);
                            Interlocked.Increment(ref scannedCount);
                        }
                        else
                        {
                            Volatile.Write(ref sideComplete, false);
                            skipReasons.TryAdd($"Declaration budget reached ({_budgets.MaxDeclarations}).", 0);
                        }
                    }
                    finally
                    {
                        parseGate.Release();
                    }
                    if (analysis != null) await analysis.QueueAsync(capturedItem.NormPath, capturedBytes).ConfigureAwait(false);
                }, ct));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        // 读取工作区磁盘文件（按 2 并发解析，受单文件 512 KiB / 总读取 64 MiB / 4,000 份不同内容约束）
        if (toReadDiskFiles.Count > 0 && Volatile.Read(ref sideComplete))
        {
            using var parseGate = new SemaphoreSlim(Math.Max(1, _budgets.MaxParseConcurrency));
            var tasks = new List<Task>();
            var parsedInBatch = new ConcurrentDictionary<ExtractionCacheKey, RawExtractionResult>();

            foreach (var item in toReadDiskFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!Volatile.Read(ref sideComplete))
                {
                    break;
                }

                var fullPath = Path.Combine(repoPath, item.NormPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                FileInfo fi;
                try
                {
                    fi = new FileInfo(fullPath);
                }
                catch
                {
                    continue;
                }

                if (fi.Length > _budgets.MaxSingleFileBytes)
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Skipped file over {_budgets.MaxSingleFileBytes / 1024} KiB: {item.NormPath}", 0);
                    continue;
                }

                if (budgetState.TotalBytesRead + fi.Length > _budgets.MaxTotalReadBytes)
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Read byte budget reached ({_budgets.MaxTotalReadBytes / (1024 * 1024)} MiB).", 0);
                    break;
                }

                byte[] bytes;
                try
                {
                    bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Unable to read working tree file: {item.NormPath}", 0);
                    continue;
                }

                budgetState.AddReadBytes(bytes.Length);
                if (LooksBinary(bytes))
                {
                    Interlocked.Increment(ref scannedCount);
                    continue;
                }

                var fingerprint = ComputeContentFingerprint(bytes);
                if (item.Extractor == null)
                {
                    if (!await QueueFactsOnlyAsync(item.NormPath, fingerprint, bytes).ConfigureAwait(false)) break;
                    continue;
                }
                var variant = item.Extractor.GetCacheVariant(item.NormPath);
                var cacheKey = new ExtractionCacheKey(fingerprint, item.Extractor.Id, item.Extractor.RuleVersion, variant);
                if ((parsedInBatch.TryGetValue(cacheKey, out var cached) || TryGetCachedExtraction(cacheKey, out cached)) && (analysis?.Cached(item.NormPath, cacheKey.Fingerprint) ?? true))
                {
                    if (!budgetState.TryReserveDeclarations(CountExtractionBudgetItems(cached)))
                    {
                        Volatile.Write(ref sideComplete, false);
                        skipReasons.TryAdd($"Declaration budget reached ({_budgets.MaxDeclarations}).", 0);
                        break;
                    }

                    extractedByFile[item.NormPath] = (item.Extractor, cached);
                    if (cached.HasSyntaxErrors) Volatile.Write(ref hasSyntaxErrors, true);
                    Interlocked.Increment(ref scannedCount);
                    continue;
                }

                var distinctKey = string.IsNullOrEmpty(variant) ? fingerprint : $"{fingerprint}|{variant}";
                if (!budgetState.TryReserveDistinctContent(distinctKey))
                {
                    Volatile.Write(ref sideComplete, false);
                    skipReasons.TryAdd($"Distinct content limit reached ({_budgets.MaxDistinctContents}).", 0);
                    break;
                }

                var capturedItem = item;
                var capturedBytes = bytes;
                var capturedKey = cacheKey;

                // Bound outstanding producers too: a full channel must not pin an unbounded list of source buffers.
                if (tasks.Count >= Math.Max(1, _budgets.MaxParseConcurrency))
                {
                    var completed = await Task.WhenAny(tasks).ConfigureAwait(false);
                    tasks.Remove(completed);
                    await completed.ConfigureAwait(false);
                }
                await parseGate.WaitAsync(ct).ConfigureAwait(false);
                if (!Volatile.Read(ref sideComplete))
                {
                    parseGate.Release();
                    break;
                }

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var text = DecodeUtf8WithoutBom(capturedBytes);
                        var res = analysis?.Extract(capturedItem.Extractor, capturedItem.NormPath, capturedKey.Fingerprint, text)
                            ?? capturedItem.Extractor.Extract(capturedItem.NormPath, text, ct);
                        PutCachedExtraction(capturedKey, res);
                        parsedInBatch[capturedKey] = res;

                        if (budgetState.TryReserveDeclarations(CountExtractionBudgetItems(res)))
                        {
                            extractedByFile[capturedItem.NormPath] = (capturedItem.Extractor, res);
                            if (res.HasSyntaxErrors) Volatile.Write(ref hasSyntaxErrors, true);
                            Interlocked.Increment(ref scannedCount);
                        }
                        else
                        {
                            Volatile.Write(ref sideComplete, false);
                            skipReasons.TryAdd($"Declaration budget reached ({_budgets.MaxDeclarations}).", 0);
                        }
                    }
                    finally
                    {
                        parseGate.Release();
                    }
                    if (analysis != null) await analysis.QueueAsync(capturedItem.NormPath, capturedBytes).ConfigureAwait(false);
                }, ct));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return BindSide(extractedByFile, allPathsSet, allPathsCaseInsensitive, fileToModuleId,
            side, unresolved, unresolvedTruncated, skipReasons, scannedCount, sideComplete, hasSyntaxErrors, ct)
            with { EligibleFiles = candidates.Count };
    }

    // 阶段二：结合当前快照清单同步绑定目标。
    internal static SideBindingResult BindSide(
        ConcurrentDictionary<string, (IDependencyExtractor Extractor, RawExtractionResult Result)> extractedByFile,
        HashSet<string> allPathsSet,
        Dictionary<string, List<string>> allPathsCaseInsensitive,
        IReadOnlyDictionary<string, string> fileToModuleId,
        DiffSide side,
        List<UnresolvedReference> unresolved,
        bool unresolvedTruncated,
        ConcurrentDictionary<string, byte> skipReasons,
        int scannedCount,
        bool sideComplete,
        bool hasSyntaxErrors,
        CancellationToken ct)
    {
        const int unresolvedCap = MaxRetainedUnresolvedPerSide;
        int syntaxErrorFileCount = 0;

        // 建立 package.json 包名 -> 清单路径索引（用于 workspace: 绑定）
        var packagesByName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        // 建立 C# 真实命名空间 -> 定义文件列表索引（用于 using 候选虚线层绑定）
        var namespaceDefinitions = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        // 建立 C++20 主模块接口索引（export module M;）与两级分区索引（ModuleName -> PartitionName -> targets），零拼接查找
        var cppPrimaryModuleInterfaces = new Dictionary<string, List<CppModuleTargetEntry>>(StringComparer.Ordinal);
        var cppModulePartitions = new Dictionary<string, Dictionary<string, List<CppModuleTargetEntry>>>(StringComparer.Ordinal);

        foreach (var (normPath, (_, result)) in extractedByFile)
        {
            if (!string.IsNullOrWhiteSpace(result.PackageName))
            {
                if (!packagesByName.TryGetValue(result.PackageName, out var list))
                {
                    list = [];
                    packagesByName[result.PackageName] = list;
                }

                list.Add(normPath);
            }

            if (result.DeclaredNamespaces.Count > 0)
            {
                foreach (var ns in result.DeclaredNamespaces)
                {
                    if (!namespaceDefinitions.TryGetValue(ns.NamespaceName, out var list))
                    {
                        list = [];
                        namespaceDefinitions[ns.NamespaceName] = list;
                    }

                    if (!list.Contains(normPath, StringComparer.Ordinal))
                    {
                        list.Add(normPath);
                    }
                }
            }

            foreach (var cppMod in GetDeclaredCppModules(result))
            {
                if (string.IsNullOrWhiteSpace(cppMod.ModuleName))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(cppMod.PartitionName))
                {
                    if (cppMod.IsExported)
                    {
                        AddCppModuleTarget(cppPrimaryModuleInterfaces, cppMod.ModuleName, normPath, cppMod.IsConditional, cppMod.ConditionExpression);
                    }
                }
                else
                {
                    AddCppModulePartitionTarget(cppModulePartitions, cppMod.ModuleName, cppMod.PartitionName, normPath, cppMod.IsConditional, cppMod.ConditionExpression);
                }
            }

            if (result.HasSyntaxErrors)
            {
                syntaxErrorFileCount++;
                TryAddUnresolved(
                    unresolved,
                    new UnresolvedReference(
                        normPath,
                        Math.Max(1, result.FirstSyntaxErrorLine ?? 1),
                        normPath,
                        UnresolvedReason.SyntaxErrorPartial,
                        "File had syntax errors; partial declarations extracted",
                        Side: side),
                    unresolvedCap,
                    ref unresolvedTruncated,
                    skipReasons);
            }
        }

        // 建立 C/C++ 文件名后缀索引以支持唯一后缀匹配/歧义检测
        var cppFileNameIndex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in allPathsSet)
        {
            if (TreeSitterSymbolExtractor.DetectLanguage(p) is SupportedSyntaxLanguage.C or SupportedSyntaxLanguage.Cpp)
            {
                var fn = Path.GetFileName(p);
                if (!cppFileNameIndex.TryGetValue(fn, out var list))
                {
                    list = [];
                    cppFileNameIndex[fn] = list;
                }

                list.Add(p);
            }
        }

        var evidences = new List<DependencyEvidence>();
        var bindStep = 0;
        foreach (var (sourceFile, (_, result)) in extractedByFile.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var sourceModuleId = fileToModuleId.TryGetValue(sourceFile, out var smid) ? smid : ProjectMapGraphBuilder.RootModuleId;
            // 每文件预计算一次去重后的 C++20 模块所有者分组，避免分区绑定内层重复 GroupBy/Distinct
            var ownerGroups = BuildOwnerModuleGroups(GetDeclaredCppModules(result));

            foreach (var decl in result.Declarations)
            {
                if ((++bindStep & 255) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                if (decl.UnresolvedHint is { } hint)
                {
                    if (hint == UnresolvedReason.BudgetExceeded)
                    {
                        Volatile.Write(ref sideComplete, false);
                        skipReasons.TryAdd($"Single-file declaration budget reached: {sourceFile}", 0);
                    }

                    TryAddUnresolved(
                        unresolved,
                        new UnresolvedReference(
                            sourceFile,
                            decl.LineNumber,
                            decl.RawText,
                            hint,
                            decl.UnresolvedDetail,
                            Side: side,
                            IsConditional: decl.IsConditional,
                            ReferenceKind: decl.Kind),
                        unresolvedCap,
                        ref unresolvedTruncated,
                        skipReasons);
                    continue;
                }

                var unresolvedBefore = unresolved.Count;
                switch (decl.Kind)
                {
                    case DependencyReferenceKind.ProjectReference:
                        BindCsprojReference(sourceFile, sourceModuleId, decl, side, allPathsSet, allPathsCaseInsensitive, fileToModuleId, evidences, unresolved);
                        break;

                    case DependencyReferenceKind.PackageFile:
                        BindPackageFileReference(sourceFile, sourceModuleId, decl, side, allPathsSet, fileToModuleId, evidences, unresolved);
                        break;

                    case DependencyReferenceKind.PackageWorkspace:
                        BindPackageWorkspaceReference(sourceFile, sourceModuleId, decl, side, allPathsSet, packagesByName, fileToModuleId, evidences, unresolved);
                        break;

                    case DependencyReferenceKind.CppInclude:
                        BindCppIncludeReference(sourceFile, sourceModuleId, decl, side, allPathsSet, allPathsCaseInsensitive, cppFileNameIndex, fileToModuleId, evidences, unresolved);
                        break;

                    case DependencyReferenceKind.CppHeaderUnitImport:
                        BindCppIncludeReference(sourceFile, sourceModuleId, decl, side, allPathsSet, allPathsCaseInsensitive, cppFileNameIndex, fileToModuleId, evidences, unresolved, DependencyReferenceKind.CppHeaderUnitImport);
                        break;

                    case DependencyReferenceKind.CppModuleImport:
                        BindCppModuleImportReference(sourceFile, sourceModuleId, decl, side, cppPrimaryModuleInterfaces, fileToModuleId, evidences, unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons);
                        break;

                    case DependencyReferenceKind.CppModulePartitionImport:
                        BindCppModulePartitionReference(sourceFile, sourceModuleId, ownerGroups, decl, side, cppModulePartitions, fileToModuleId, evidences, unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons);
                        break;

                    case DependencyReferenceKind.CppModuleImplementationOf:
                        BindCppModuleImplementationReference(sourceFile, sourceModuleId, decl, side, cppPrimaryModuleInterfaces, fileToModuleId, evidences, unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons);
                        break;

                    case DependencyReferenceKind.JsTsImport:
                    case DependencyReferenceKind.JsTsExportFrom:
                    case DependencyReferenceKind.JsTsRequire:
                        BindJsTsReference(sourceFile, sourceModuleId, decl, side, allPathsSet, fileToModuleId, evidences, unresolved);
                        break;

                    case DependencyReferenceKind.CSharpUsingCandidate:
                        BindCSharpUsingCandidate(sourceFile, sourceModuleId, decl, side, namespaceDefinitions, fileToModuleId, evidences);
                        break;
                }

                // 实时约束单侧未解析列表长度、Candidates 与 Detail 长度，彻底防止绑定期间内存放大
                if (unresolved.Count > unresolvedBefore)
                {
                    EnforceUnresolvedBounds(unresolved, unresolvedBefore, unresolvedCap, ref unresolvedTruncated, skipReasons);
                }
            }
        }

        if (unresolvedTruncated)
        {
            Volatile.Write(ref sideComplete, false);
        }

        return new SideBindingResult(evidences, unresolved, scannedCount, sideComplete, hasSyntaxErrors)
            { SyntaxErrorFileCount = syntaxErrorFileCount };
    }

    private static void BindCsprojReference(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        HashSet<string> allPaths,
        Dictionary<string, List<string>> caseInsensitivePaths,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved)
    {
        var resolved = TryResolveRelativeRepoPath(sourceFile, decl.Specifier, out var escapedRoot);
        if (escapedRoot)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.External, "ProjectReference points outside repository root",
                Side: side, IsConditional: decl.IsConditional));
            return;
        }

        var matched = MatchPathExactOrCaseInsensitive(resolved, allPaths, caseInsensitivePaths, out var ambiguous);
        if (ambiguous is { Count: > 1 })
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.Ambiguous, "Multiple case-variant project files matched",
                ambiguous, side, decl.IsConditional));
            return;
        }

        if (matched is null)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.NotFound, $"Referenced project not found: {resolved}",
                Side: side, IsConditional: decl.IsConditional));
            return;
        }

        var targetModuleId = fileToModuleId.TryGetValue(matched, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
        evidences.Add(new DependencyEvidence(
            sourceFile,
            matched,
            sourceModuleId,
            targetModuleId,
            decl.LineNumber,
            decl.RawText,
            side,
            DependencyReferenceKind.ProjectReference,
            DependencyLayer.Verified,
            DependencyDiffKind.Unchanged,
            decl.IsConditional,
            decl.ConditionExpression,
            IsTypeOnly: false,
            IsProjectLevelOnly: true));
    }

    private static void BindPackageFileReference(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        HashSet<string> allPaths,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved)
    {
        var resolved = TryResolveRelativeRepoPath(sourceFile, decl.Specifier, out var escapedRoot);
        if (escapedRoot)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.External, "file: dependency points outside repository root",
                Side: side));
            return;
        }

        string? matched = null;
        if (allPaths.Contains(resolved))
        {
            matched = resolved;
        }
        else
        {
            var pkgJson = string.IsNullOrEmpty(resolved) ? "package.json" : $"{resolved}/package.json";
            if (allPaths.Contains(pkgJson))
            {
                matched = pkgJson;
            }
        }

        if (matched is null)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.NotFound, $"Referenced local package not found: {resolved}",
                Side: side));
            return;
        }

        var targetModuleId = fileToModuleId.TryGetValue(matched, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
        evidences.Add(new DependencyEvidence(
            sourceFile,
            matched,
            sourceModuleId,
            targetModuleId,
            decl.LineNumber,
            decl.RawText,
            side,
            DependencyReferenceKind.PackageFile,
            DependencyLayer.Verified,
            DependencyDiffKind.Unchanged,
            IsProjectLevelOnly: true));
    }

    private static void BindPackageWorkspaceReference(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        HashSet<string> allPaths,
        Dictionary<string, List<string>> packagesByName,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved)
    {
        if (decl.Specifier.StartsWith("path:", StringComparison.Ordinal))
        {
            var rel = decl.Specifier["path:".Length..];
            var fakeDecl = decl with { Specifier = rel, Kind = DependencyReferenceKind.PackageFile };
            BindPackageFileReference(sourceFile, sourceModuleId, fakeDecl, side, allPaths, fileToModuleId, evidences, unresolved);
            return;
        }

        var pkgName = decl.Specifier.StartsWith("pkg:", StringComparison.Ordinal)
            ? decl.Specifier["pkg:".Length..]
            : decl.Specifier;

        if (!packagesByName.TryGetValue(pkgName, out var matches))
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.NotFound, $"Workspace package '{pkgName}' not found in snapshot",
                Side: side));
            return;
        }

        var others = matches.Where(m => !string.Equals(m, sourceFile, StringComparison.Ordinal)).ToArray();
        if (others.Length == 0)
        {
            return;
        }

        if (others.Length > 1)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.Ambiguous, $"Multiple workspace packages named '{pkgName}'",
                others, side));
            return;
        }

        var targetPkg = others[0];
        var targetModuleId = fileToModuleId.TryGetValue(targetPkg, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
        evidences.Add(new DependencyEvidence(
            sourceFile,
            targetPkg,
            sourceModuleId,
            targetModuleId,
            decl.LineNumber,
            decl.RawText,
            side,
            DependencyReferenceKind.PackageWorkspace,
            DependencyLayer.Verified,
            DependencyDiffKind.Unchanged,
            IsProjectLevelOnly: true));
    }

    private static void BindCppIncludeReference(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        HashSet<string> allPaths,
        Dictionary<string, List<string>> caseInsensitivePaths,
        Dictionary<string, List<string>> cppFileNameIndex,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved,
        DependencyReferenceKind referenceKind = DependencyReferenceKind.CppInclude)
    {
        // 0. 绝对路径（POSIX /...、UNC // 或 \\、Windows 盘符 C:/...）直接诚实归类 External，绝不误当相对/仓根路径
        if (IsAbsoluteHeaderPath(decl.Specifier))
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.External, $"Absolute include or header-unit path: {decl.Specifier}",
                Side: side, IsConditional: decl.IsConditional));
            return;
        }

        // 1. 优先匹配当前文件所在目录相对路径
        var relCandidate = TryResolveRelativeRepoPath(sourceFile, decl.Specifier, out var escaped);
        if (!escaped)
        {
            var matched = MatchPathExactOrCaseInsensitive(relCandidate, allPaths, caseInsensitivePaths, out var ambiguous);
            if (ambiguous is { Count: > 1 })
            {
                unresolved.Add(new UnresolvedReference(
                    sourceFile, decl.LineNumber, decl.RawText,
                    UnresolvedReason.Ambiguous, "Multiple case-variant headers matched",
                    ambiguous, side, decl.IsConditional));
                return;
            }

            if (matched is not null)
            {
                AddCppEvidence(matched);
                return;
            }
        }

        // 2. 仅当 specifier 显式含目录分隔或位于仓库根时，检查仓库根相对路径（如 #include "include/foo.h"）
        var rootCandidate = ProjectMapGraphBuilder.NormalizeGitPath(decl.Specifier);
        var allowRepoRootMatch = !string.IsNullOrEmpty(rootCandidate) &&
                                 !rootCandidate.StartsWith("..", StringComparison.Ordinal) &&
                                 (rootCandidate.Contains('/') || !sourceFile.Contains('/'));
        if (allowRepoRootMatch)
        {
            var rootMatch = MatchPathExactOrCaseInsensitive(rootCandidate, allPaths, caseInsensitivePaths, out var rootAmb);
            if (rootAmb is { Count: > 1 })
            {
                unresolved.Add(new UnresolvedReference(
                    sourceFile, decl.LineNumber, decl.RawText,
                    UnresolvedReason.Ambiguous, "Multiple headers matched repository-relative path",
                    rootAmb, side, decl.IsConditional));
                return;
            }

            if (rootMatch is not null)
            {
                AddCppEvidence(rootMatch);
                return;
            }
        }

        // 3. 未知搜索路径绝不强猜连 Verified 边：仅收集全仓后缀候选随未解析条目展示
        IReadOnlyList<string>? candidates = null;
        var fileName = Path.GetFileName(rootCandidate);
        if (!string.IsNullOrEmpty(fileName) && cppFileNameIndex.TryGetValue(fileName, out var byName))
        {
            var suffix = "/" + rootCandidate;
            var suffixMatches = byName
                .Where(p => string.Equals(p, rootCandidate, StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();

            if (suffixMatches.Length > 1)
            {
                unresolved.Add(new UnresolvedReference(
                    sourceFile, decl.LineNumber, decl.RawText,
                    UnresolvedReason.Ambiguous, $"Multiple headers match \"{decl.Specifier}\"",
                    suffixMatches, side, decl.IsConditional));
                return;
            }

            if (suffixMatches.Length == 1)
            {
                candidates = suffixMatches;
            }
        }

        unresolved.Add(new UnresolvedReference(
            sourceFile, decl.LineNumber, decl.RawText,
            UnresolvedReason.NotFound, $"Included header not resolved from local directory or repository root: {decl.Specifier}",
            candidates, side, decl.IsConditional));

        void AddCppEvidence(string targetFile)
        {
            var targetModuleId = fileToModuleId.TryGetValue(targetFile, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
            evidences.Add(new DependencyEvidence(
                sourceFile,
                targetFile,
                sourceModuleId,
                targetModuleId,
                decl.LineNumber,
                decl.RawText,
                side,
                referenceKind,
                DependencyLayer.Verified,
                DependencyDiffKind.Unchanged,
                decl.IsConditional,
                decl.ConditionExpression,
                IsReExport: decl.IsReExport));
        }
    }

    private static void BindCppModuleImportReference(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        Dictionary<string, List<CppModuleTargetEntry>> cppPrimaryModuleInterfaces,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved,
        int unresolvedCap,
        ref bool unresolvedTruncated,
        ConcurrentDictionary<string, byte> skipReasons)
    {
        var moduleName = decl.Specifier;
        if (cppPrimaryModuleInterfaces.TryGetValue(moduleName, out var matches))
        {
            var targets = matches
                .Where(m => !string.Equals(m.FilePath, sourceFile, StringComparison.Ordinal))
                .OrderBy(m => m.FilePath, StringComparer.Ordinal)
                .ToArray();

            if (targets.Length == 1)
            {
                var target = targets[0];
                var (isCond, condExpr) = CombineAndConditions(decl.IsConditional, decl.ConditionExpression, target.IsConditional, target.ConditionExpression);
                var targetModuleId = fileToModuleId.TryGetValue(target.FilePath, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
                evidences.Add(new DependencyEvidence(
                    sourceFile,
                    target.FilePath,
                    sourceModuleId,
                    targetModuleId,
                    decl.LineNumber,
                    decl.RawText,
                    side,
                    DependencyReferenceKind.CppModuleImport,
                    DependencyLayer.Verified,
                    DependencyDiffKind.Unchanged,
                    isCond,
                    condExpr,
                    IsReExport: decl.IsReExport));
                return;
            }

            if (targets.Length > 1)
            {
                if (IsUnresolvedFull(unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons)) return;
                var anyCond = decl.IsConditional || targets.Any(t => t.IsConditional);
                unresolved.Add(new UnresolvedReference(
                    sourceFile, decl.LineNumber, decl.RawText,
                    UnresolvedReason.Ambiguous, BuildBoundedDetail("Multiple primary module interfaces declare '", moduleName, "'"),
                    targets.Select(t => t.FilePath).Take(MaxUnresolvedCandidates).ToArray(), side, anyCond));
                return;
            }

            // 自引用（自身即为该模块唯一接口文件）：忽略不生成自边
            if (matches.Count > 0)
            {
                return;
            }
        }

        if (IsUnresolvedFull(unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons)) return;

        if (string.Equals(moduleName, "std", StringComparison.Ordinal) ||
            string.Equals(moduleName, "std.compat", StringComparison.Ordinal))
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.External, $"C++ standard library module '{moduleName}'",
                Side: side, IsConditional: decl.IsConditional));
            return;
        }

        unresolved.Add(new UnresolvedReference(
            sourceFile, decl.LineNumber, decl.RawText,
            UnresolvedReason.NotFound, BuildBoundedDetail("C++20 module '", moduleName, "' not declared in snapshot"),
            Side: side, IsConditional: decl.IsConditional));
    }

    private static void BindCppModulePartitionReference(
        string sourceFile,
        string sourceModuleId,
        IReadOnlyList<CppOwnerModuleGroup> distinctOwners,
        RawDependencyDeclaration decl,
        DiffSide side,
        Dictionary<string, Dictionary<string, List<CppModuleTargetEntry>>> cppModulePartitions,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved,
        int unresolvedCap,
        ref bool unresolvedTruncated,
        ConcurrentDictionary<string, byte> skipReasons)
    {
        if (distinctOwners.Count == 0)
        {
            if (IsUnresolvedFull(unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons)) return;
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.NotFound, BuildBoundedDetail("Partition import ':", decl.Specifier, "' requires an owning module declaration in the same file"),
                Side: side, IsConditional: decl.IsConditional));
            return;
        }

        var matchedByFile = new Dictionary<string, (bool IsConditional, string? ConditionExpression)>(StringComparer.Ordinal);
        var anySelfMatch = false;

        foreach (var owner in distinctOwners)
        {
            // 两级字典直接查找，彻底避免每次拼接 $"{owner.ModuleName}:{decl.Specifier}" 造成大临时分配
            if (!cppModulePartitions.TryGetValue(owner.ModuleName, out var byPartition) ||
                !byPartition.TryGetValue(decl.Specifier, out var matches))
            {
                continue;
            }

            foreach (var match in matches)
            {
                if (string.Equals(match.FilePath, sourceFile, StringComparison.Ordinal))
                {
                    anySelfMatch = true;
                    continue;
                }

                // 同一依赖链路（引用点条件 && 所有者条件 && 目标声明条件）使用 AND 合并
                var (c1, e1) = CombineAndConditions(decl.IsConditional, decl.ConditionExpression, owner.IsConditional, owner.ConditionExpression);
                var (combinedCond, combinedExpr) = CombineAndConditions(c1, e1, match.IsConditional, match.ConditionExpression);
                if (matchedByFile.TryGetValue(match.FilePath, out var prev))
                {
                    // 指向同一分区文件的多条替代条件分支使用 OR（||）合并，避免出现 #if A && #else
                    matchedByFile[match.FilePath] = CombineOrConditions(prev.IsConditional, prev.ConditionExpression, combinedCond, combinedExpr);
                }
                else
                {
                    matchedByFile[match.FilePath] = (combinedCond, combinedExpr);
                }
            }
        }

        if (matchedByFile.Count == 0)
        {
            if (anySelfMatch)
            {
                return;
            }

            if (IsUnresolvedFull(unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons)) return;
            var detail = BuildBoundedPartitionNotFoundDetail(distinctOwners, decl.Specifier);
            var anyCond = decl.IsConditional || distinctOwners.Any(o => o.IsConditional);
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.NotFound, detail,
                Side: side, IsConditional: anyCond));
            return;
        }

        if (matchedByFile.Count > 1)
        {
            if (IsUnresolvedFull(unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons)) return;
            var candidates = matchedByFile.Keys.OrderBy(p => p, StringComparer.Ordinal).Take(MaxUnresolvedCandidates).ToArray();
            var anyCond = decl.IsConditional || distinctOwners.Count > 1 || matchedByFile.Values.Any(v => v.IsConditional);
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.Ambiguous, BuildBoundedDetail("Multiple files match C++20 module partition ':", decl.Specifier, "'"),
                candidates, side, anyCond));
            return;
        }

        var single = matchedByFile.First();
        var targetFile = single.Key;
        var targetModuleId = fileToModuleId.TryGetValue(targetFile, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
        evidences.Add(new DependencyEvidence(
            sourceFile,
            targetFile,
            sourceModuleId,
            targetModuleId,
            decl.LineNumber,
            decl.RawText,
            side,
            DependencyReferenceKind.CppModulePartitionImport,
            DependencyLayer.Verified,
            DependencyDiffKind.Unchanged,
            single.Value.IsConditional,
            single.Value.ConditionExpression,
            IsReExport: decl.IsReExport));
    }

    private static void BindCppModuleImplementationReference(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        Dictionary<string, List<CppModuleTargetEntry>> cppPrimaryModuleInterfaces,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved,
        int unresolvedCap,
        ref bool unresolvedTruncated,
        ConcurrentDictionary<string, byte> skipReasons)
    {
        var moduleName = decl.Specifier;
        if (!cppPrimaryModuleInterfaces.TryGetValue(moduleName, out var matches))
        {
            if (IsUnresolvedFull(unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons)) return;
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.NotFound, BuildBoundedDetail("Primary interface for C++20 module '", moduleName, "' not found in snapshot"),
                Side: side, IsConditional: decl.IsConditional));
            return;
        }

        var targets = matches
            .Where(m => !string.Equals(m.FilePath, sourceFile, StringComparison.Ordinal))
            .OrderBy(m => m.FilePath, StringComparer.Ordinal)
            .ToArray();

        if (targets.Length == 0)
        {
            return;
        }

        if (targets.Length > 1)
        {
            if (IsUnresolvedFull(unresolved, unresolvedCap, ref unresolvedTruncated, skipReasons)) return;
            var anyCond = decl.IsConditional || targets.Any(t => t.IsConditional);
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.Ambiguous, BuildBoundedDetail("Multiple primary interfaces declare C++20 module '", moduleName, "'"),
                targets.Select(t => t.FilePath).Take(MaxUnresolvedCandidates).ToArray(), side, anyCond));
            return;
        }

        var target = targets[0];
        var (isCond, condExpr) = CombineAndConditions(decl.IsConditional, decl.ConditionExpression, target.IsConditional, target.ConditionExpression);
        var targetModuleId = fileToModuleId.TryGetValue(target.FilePath, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
        evidences.Add(new DependencyEvidence(
            sourceFile,
            target.FilePath,
            sourceModuleId,
            targetModuleId,
            decl.LineNumber,
            decl.RawText,
            side,
            DependencyReferenceKind.CppModuleImplementationOf,
            DependencyLayer.Verified,
            DependencyDiffKind.Unchanged,
            isCond,
            condExpr));
    }

    private static int CountExtractionBudgetItems(RawExtractionResult result) =>
        result.Declarations.Count + GetDeclaredCppModules(result).Count;

    private static IReadOnlyList<CppOwnerModuleGroup> BuildOwnerModuleGroups(IReadOnlyList<RawCppModuleDeclaration> ownerModules)
    {
        if (ownerModules.Count == 0)
        {
            return [];
        }

        var byName = new Dictionary<string, (bool IsConditional, string? ConditionExpression)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var m in ownerModules)
        {
            if (string.IsNullOrWhiteSpace(m.ModuleName))
            {
                continue;
            }

            if (!byName.TryGetValue(m.ModuleName, out var prev))
            {
                byName[m.ModuleName] = (m.IsConditional, m.ConditionExpression);
                order.Add(m.ModuleName);
            }
            else
            {
                var mergedIsCond = prev.IsConditional && m.IsConditional;
                var mergedExpr = mergedIsCond
                    ? CombineOrConditions(true, prev.ConditionExpression, true, m.ConditionExpression).ConditionExpression
                    : null;
                byName[m.ModuleName] = (mergedIsCond, mergedExpr);
            }
        }

        var hasMultipleOwners = order.Count > 1;
        var groups = new CppOwnerModuleGroup[order.Count];
        for (var i = 0; i < order.Count; i++)
        {
            var name = order[i];
            var (isCond, expr) = byName[name];
            groups[i] = new CppOwnerModuleGroup(name, isCond || hasMultipleOwners, expr);
        }

        return groups;
    }

    private static IReadOnlyList<RawCppModuleDeclaration> GetDeclaredCppModules(RawExtractionResult result)
    {
        if (result.DeclaredCppModules is { Count: > 0 } list)
        {
            return list;
        }

        return result.DeclaredCppModule is { } single ? [single] : [];
    }

    private static void AddCppModuleTarget(
        Dictionary<string, List<CppModuleTargetEntry>> index,
        string key,
        string filePath,
        bool isConditional,
        string? conditionExpression)
    {
        if (!index.TryGetValue(key, out var list))
        {
            list = [];
            index[key] = list;
        }

        for (var idx = 0; idx < list.Count; idx++)
        {
            if (string.Equals(list[idx].FilePath, filePath, StringComparison.Ordinal))
            {
                // 同文件多次替代条件声明合并：若任一条无条件则整体无条件，否则以 || 合并替代分支条件
                var mergedIsCond = list[idx].IsConditional && isConditional;
                var mergedExpr = mergedIsCond
                    ? CombineOrConditions(true, list[idx].ConditionExpression, true, conditionExpression).ConditionExpression
                    : null;
                list[idx] = new CppModuleTargetEntry(filePath, mergedIsCond, mergedExpr);
                return;
            }
        }

        list.Add(new CppModuleTargetEntry(filePath, isConditional, conditionExpression));
    }

    private static (bool IsConditional, string? ConditionExpression) CombineAndConditions(
        bool cond1,
        string? expr1,
        bool cond2,
        string? expr2) =>
        CombineConditionExpressions(cond1, expr1, cond2, expr2, " && ");

    private static (bool IsConditional, string? ConditionExpression) CombineOrConditions(
        bool cond1,
        string? expr1,
        bool cond2,
        string? expr2) =>
        CombineConditionExpressions(cond1, expr1, cond2, expr2, " || ");

    private static (bool IsConditional, string? ConditionExpression) CombineConditionExpressions(
        bool cond1,
        string? expr1,
        bool cond2,
        string? expr2,
        string op)
    {
        var isCond = cond1 || cond2;
        if (!isCond)
        {
            return (false, null);
        }

        if (string.IsNullOrEmpty(expr1)) return (true, expr2);
        if (string.IsNullOrEmpty(expr2)) return (true, expr1);
        if (string.Equals(expr1, expr2, StringComparison.Ordinal)) return (true, expr1);

        var combined = $"{expr1}{op}{expr2}";
        if (combined.Length > CppIncludeDependencyExtractor.MaxConditionExpressionChars)
        {
            combined = string.Concat(combined.AsSpan(0, CppIncludeDependencyExtractor.MaxConditionExpressionChars - 3), "...");
        }

        return (true, combined);
    }

    private static string TruncateDetail(string detail) =>
        detail.Length <= MaxUnresolvedDetailChars
            ? detail
            : string.Concat(detail.AsSpan(0, MaxUnresolvedDetailChars - 3), "...");

    private static UnresolvedReference NormalizeUnresolvedItem(UnresolvedReference item)
    {
        var detail = item.Detail is { Length: > MaxUnresolvedDetailChars } d ? TruncateDetail(d) : item.Detail;
        var candidates = item.Candidates is { Count: > MaxUnresolvedCandidates } c
            ? c.Take(MaxUnresolvedCandidates).ToArray()
            : item.Candidates;
        return ReferenceEquals(detail, item.Detail) && ReferenceEquals(candidates, item.Candidates)
            ? item
            : item with { Detail = detail, Candidates = candidates };
    }

    private static void TryAddUnresolved(
        List<UnresolvedReference> unresolved,
        UnresolvedReference item,
        int cap,
        ref bool truncated,
        ConcurrentDictionary<string, byte> skipReasons)
    {
        var normalized = NormalizeUnresolvedItem(item);
        if (unresolved.Count < cap)
        {
            unresolved.Add(normalized);
            return;
        }

        if (normalized.Reason == UnresolvedReason.BudgetExceeded)
        {
            unresolved[^1] = normalized;
            return;
        }

        truncated = true;
        skipReasons.TryAdd($"Unresolved reference limit reached ({cap}); remaining entries omitted.", 0);
    }

    private static void EnforceUnresolvedBounds(
        List<UnresolvedReference> unresolved,
        int startIndex,
        int cap,
        ref bool truncated,
        ConcurrentDictionary<string, byte> skipReasons)
    {
        for (var idx = startIndex; idx < unresolved.Count && idx < cap; idx++)
        {
            unresolved[idx] = NormalizeUnresolvedItem(unresolved[idx]);
        }

        if (unresolved.Count > cap)
        {
            unresolved.RemoveRange(cap, unresolved.Count - cap);
            truncated = true;
            skipReasons.TryAdd($"Unresolved reference limit reached ({cap}); remaining entries omitted.", 0);
        }
    }

    private static void AddCppModulePartitionTarget(
        Dictionary<string, Dictionary<string, List<CppModuleTargetEntry>>> partitionIndex,
        string moduleName,
        string partitionName,
        string filePath,
        bool isConditional,
        string? conditionExpression)
    {
        if (!partitionIndex.TryGetValue(moduleName, out var byPartition))
        {
            byPartition = new Dictionary<string, List<CppModuleTargetEntry>>(StringComparer.Ordinal);
            partitionIndex[moduleName] = byPartition;
        }

        AddCppModuleTarget(byPartition, partitionName, filePath, isConditional, conditionExpression);
    }

    private static bool IsUnresolvedFull(
        List<UnresolvedReference> unresolved,
        int cap,
        ref bool truncated,
        ConcurrentDictionary<string, byte> skipReasons)
    {
        if (unresolved.Count < cap)
        {
            return false;
        }

        truncated = true;
        skipReasons.TryAdd($"Unresolved reference limit reached ({cap}); remaining entries omitted.", 0);
        return true;
    }

    private static string BuildBoundedDetail(string prefix, string value, string suffix)
    {
        var sb = new StringBuilder(Math.Min(MaxUnresolvedDetailChars, prefix.Length + suffix.Length + Math.Min(value.Length, MaxUnresolvedDetailChars)));
        AppendBounded(sb, prefix, MaxUnresolvedDetailChars);
        var maxValueBudget = Math.Max(0, MaxUnresolvedDetailChars - sb.Length - suffix.Length);
        if (value.Length <= maxValueBudget)
        {
            sb.Append(value);
            AppendBounded(sb, suffix, MaxUnresolvedDetailChars);
            return sb.ToString();
        }

        var take = Math.Max(0, MaxUnresolvedDetailChars - sb.Length - 3);
        if (take > 0)
        {
            sb.Append(value.AsSpan(0, Math.Min(take, value.Length)));
        }

        sb.Append("...");
        return sb.ToString();
    }

    private static string BuildBoundedPartitionNotFoundDetail(
        IReadOnlyList<CppOwnerModuleGroup> distinctOwners,
        string partitionSpecifier)
    {
        const string prefix = "C++20 module partition '";
        const string tail = "' not declared in snapshot";
        var sb = new StringBuilder(MaxUnresolvedDetailChars);
        sb.Append(prefix);

        var shown = Math.Min(distinctOwners.Count, MaxDisplayedMissingOwners);
        var limit = MaxUnresolvedDetailChars - 3;
        var truncatedBody = false;

        for (var idx = 0; idx < shown; idx++)
        {
            if (idx > 0)
            {
                if (sb.Length + 2 > limit) { truncatedBody = true; break; }
                sb.Append(", ");
            }

            if (!AppendBoundedWithEllipsisFlag(sb, distinctOwners[idx].ModuleName, limit))
            {
                truncatedBody = true;
                break;
            }

            if (sb.Length + 1 > limit) { truncatedBody = true; break; }
            sb.Append(':');

            if (!AppendBoundedWithEllipsisFlag(sb, partitionSpecifier, limit))
            {
                truncatedBody = true;
                break;
            }
        }

        if (!truncatedBody && distinctOwners.Count > MaxDisplayedMissingOwners)
        {
            var more = $" (+{distinctOwners.Count - MaxDisplayedMissingOwners} more)";
            if (!AppendBoundedWithEllipsisFlag(sb, more, limit))
            {
                truncatedBody = true;
            }
        }

        if (truncatedBody)
        {
            sb.Append("...");
            return sb.ToString();
        }

        if (sb.Length + tail.Length <= MaxUnresolvedDetailChars)
        {
            sb.Append(tail);
            return sb.ToString();
        }

        AppendBoundedWithEllipsisFlag(sb, tail, limit);
        sb.Append("...");
        return sb.ToString();
    }

    private static void AppendBounded(StringBuilder sb, string text, int maxChars)
    {
        var remaining = maxChars - sb.Length;
        if (remaining <= 0) return;
        sb.Append(text.AsSpan(0, Math.Min(remaining, text.Length)));
    }

    private static bool AppendBoundedWithEllipsisFlag(StringBuilder sb, string text, int maxChars)
    {
        var remaining = maxChars - sb.Length;
        if (remaining <= 0) return false;
        if (text.Length <= remaining)
        {
            sb.Append(text);
            return true;
        }

        sb.Append(text.AsSpan(0, remaining));
        return false;
    }

    private static bool IsAbsoluteHeaderPath(string specifier)
    {
        if (string.IsNullOrWhiteSpace(specifier))
        {
            return false;
        }

        var trimmed = specifier.TrimStart();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed[0] is '/' or '\\')
        {
            return true;
        }

        return trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':';
    }

    private static void BindJsTsReference(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        HashSet<string> allPaths,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences,
        List<UnresolvedReference> unresolved)
    {
        var baseTarget = TryResolveRelativeRepoPath(sourceFile, decl.Specifier, out var escapedRoot);
        if (escapedRoot)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.External, "Import path points outside repository root",
                Side: side));
            return;
        }

        var matchedCandidates = new List<string>();

        // 1. 精确路径
        if (!string.IsNullOrEmpty(baseTarget) && allPaths.Contains(baseTarget))
        {
            matchedCandidates.Add(baseTarget);
        }

        // 2. 若无精确匹配，尝试已声明扩展名补全
        if (matchedCandidates.Count == 0 && !string.IsNullOrEmpty(baseTarget))
        {
            foreach (var ext in JsTsExtensions)
            {
                var candidate = baseTarget + ext;
                if (allPaths.Contains(candidate))
                {
                    matchedCandidates.Add(candidate);
                }
            }
        }

        // 3. ESM TypeScript 扩展名映射（如 ./foo.js -> ./foo.ts / ./foo.tsx）
        if (matchedCandidates.Count == 0 && !string.IsNullOrEmpty(baseTarget))
        {
            var ext = Path.GetExtension(baseTarget);
            string[]? mappedExts = ext.ToLowerInvariant() switch
            {
                ".js" => [".ts", ".tsx"],
                ".jsx" => [".tsx", ".ts"],
                ".mjs" => [".mts"],
                ".cjs" => [".cts"],
                _ => null
            };

            if (mappedExts is not null)
            {
                var stem = baseTarget[..^ext.Length];
                foreach (var mapped in mappedExts)
                {
                    var candidate = stem + mapped;
                    if (allPaths.Contains(candidate))
                    {
                        matchedCandidates.Add(candidate);
                    }
                }
            }
        }

        // 4. 目录入口 index.*
        if (matchedCandidates.Count == 0)
        {
            foreach (var indexName in JsTsIndexNames)
            {
                var candidate = string.IsNullOrEmpty(baseTarget) ? indexName : $"{baseTarget}/{indexName}";
                if (allPaths.Contains(candidate))
                {
                    matchedCandidates.Add(candidate);
                }
            }
        }

        if (matchedCandidates.Count == 0)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.NotFound, $"Relative JS/TS module not found: {decl.Specifier}",
                Side: side));
            return;
        }

        if (matchedCandidates.Count > 1)
        {
            unresolved.Add(new UnresolvedReference(
                sourceFile, decl.LineNumber, decl.RawText,
                UnresolvedReason.Ambiguous, $"Multiple JS/TS targets match '{decl.Specifier}'",
                matchedCandidates, side));
            return;
        }

        var targetFile = matchedCandidates[0];
        var targetModuleId = fileToModuleId.TryGetValue(targetFile, out var tmid) ? tmid : ProjectMapGraphBuilder.RootModuleId;
        evidences.Add(new DependencyEvidence(
            sourceFile,
            targetFile,
            sourceModuleId,
            targetModuleId,
            decl.LineNumber,
            decl.RawText,
            side,
            decl.Kind,
            DependencyLayer.Verified,
            DependencyDiffKind.Unchanged,
            decl.IsConditional,
            decl.ConditionExpression,
            decl.IsTypeOnly));
    }

    private static void BindCSharpUsingCandidate(
        string sourceFile,
        string sourceModuleId,
        RawDependencyDeclaration decl,
        DiffSide side,
        Dictionary<string, List<string>> namespaceDefinitions,
        IReadOnlyDictionary<string, string> fileToModuleId,
        List<DependencyEvidence> evidences)
    {
        if (!namespaceDefinitions.TryGetValue(decl.Specifier, out var defFiles) || defFiles.Count == 0)
        {
            // 外部命名空间（如 System.* / Avalonia.*）不产生仓内虚线候选
            return;
        }

        var dirs = defFiles
            .Select(ProjectMapGraphBuilder.GetParentDirectory)
            .Select(d => string.IsNullOrEmpty(d) ? "(root)" : d)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToArray();

        // 按定义模块分组输出候选虚线层证据
        var byTargetModule = defFiles
            .Select(f => (File: f, ModuleId: fileToModuleId.TryGetValue(f, out var m) ? m : ProjectMapGraphBuilder.RootModuleId))
            .GroupBy(x => x.ModuleId, StringComparer.Ordinal);

        foreach (var group in byTargetModule)
        {
            if (string.Equals(group.Key, sourceModuleId, StringComparison.Ordinal))
            {
                continue;
            }

            var repFile = group.Select(x => x.File).OrderBy(f => f, StringComparer.Ordinal).First();
            evidences.Add(new DependencyEvidence(
                sourceFile,
                repFile,
                sourceModuleId,
                group.Key,
                decl.LineNumber,
                decl.RawText,
                side,
                DependencyReferenceKind.CSharpUsingCandidate,
                DependencyLayer.Candidate,
                DependencyDiffKind.Unchanged,
                decl.IsConditional,
                decl.ConditionExpression,
                IsTypeOnly: false,
                IsProjectLevelOnly: false,
                CandidateDirectories: dirs));
        }
    }

    private IDependencyExtractor? FindExtractor(string filePath)
    {
        foreach (var extractor in _extractors)
        {
            if (extractor.CanExtract(filePath))
            {
                return extractor;
            }
        }

        return null;
    }

    private static int ComputeFilePriority(
        string normPath,
        IReadOnlyDictionary<string, FileChangeItem> changedFiles,
        string focusDir)
    {
        var fileName = Path.GetFileName(normPath);
        if (fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "package.json", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (changedFiles.ContainsKey(normPath))
        {
            return 1;
        }

        var ext = Path.GetExtension(fileName);
        if (ext.Equals(".ixx", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cppm", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ccm", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cxxm", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".c++m", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mpp", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mxx", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (!string.IsNullOrEmpty(focusDir) && ProjectMapGraphBuilder.IsPathInDirectory(normPath, focusDir))
        {
            return 2;
        }

        return 3;
    }

    private static IReadOnlyDictionary<string, string> BuildBaseFileToModuleMap(
        IReadOnlyList<ProjectSnapshotFileEntry> baseFiles,
        ProjectMapGraphBuilder.ModulePartition headPartition,
        IReadOnlyDictionary<string, FileChangeItem> changedFiles)
    {
        var map = new Dictionary<string, string>(headPartition.FileToModuleId, StringComparer.Ordinal);
        var modulePaths = headPartition.Modules
            .OrderByDescending(m => m.Path.Length)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToArray();

        // 处理重命名映射：若 OldPath 存在，优先归属到新路径所属模块（或目录归属）
        foreach (var item in changedFiles.Values)
        {
            if (!string.IsNullOrEmpty(item.OldPath))
            {
                var oldNorm = ProjectMapGraphBuilder.NormalizeGitPath(item.OldPath);
                var newNorm = ProjectMapGraphBuilder.NormalizeGitPath(item.Path);
                if (!map.ContainsKey(oldNorm) && map.TryGetValue(newNorm, out var newMod))
                {
                    map[oldNorm] = newMod;
                }
            }
        }

        foreach (var entry in baseFiles)
        {
            var norm = ProjectMapGraphBuilder.NormalizeGitPath(entry.Path);
            if (norm.Length == 0 || map.ContainsKey(norm)) continue;

            string? matchedId = null;
            foreach (var mod in modulePaths)
            {
                if (string.IsNullOrEmpty(mod.Path))
                {
                    if (!norm.Contains('/'))
                    {
                        matchedId = mod.Id;
                        break;
                    }
                }
                else if (ProjectMapGraphBuilder.IsPathInDirectory(norm, mod.Path))
                {
                    matchedId = mod.Id;
                    break;
                }
            }

            map[norm] = matchedId ?? ProjectMapGraphBuilder.RootModuleId;
        }

        return map;
    }

    private static string TryResolveRelativeRepoPath(string sourceFile, string relativeSpec, out bool escapedRoot)
    {
        escapedRoot = false;
        var baseDir = ProjectMapGraphBuilder.GetParentDirectory(sourceFile);
        var segments = new List<string>();
        if (!string.IsNullOrEmpty(baseDir))
        {
            segments.AddRange(baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }

        foreach (var rawPart in relativeSpec.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawPart == ".")
            {
                continue;
            }

            if (rawPart == "..")
            {
                if (segments.Count == 0)
                {
                    escapedRoot = true;
                    return string.Empty;
                }

                segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(rawPart);
            }
        }

        return string.Join('/', segments);
    }

    private static string? MatchPathExactOrCaseInsensitive(
        string candidate,
        HashSet<string> exactPaths,
        Dictionary<string, List<string>> caseInsensitivePaths,
        out IReadOnlyList<string>? ambiguous)
    {
        ambiguous = null;
        if (string.IsNullOrEmpty(candidate))
        {
            return null;
        }

        if (exactPaths.Contains(candidate))
        {
            return candidate;
        }

        if (caseInsensitivePaths.TryGetValue(candidate, out var variants))
        {
            if (variants.Count == 1) return variants[0];
            ambiguous = variants;
            return null;
        }

        return null;
    }

    private bool TryGetCachedExtraction(ExtractionCacheKey key, out RawExtractionResult result)
    {
        lock (_cacheSync)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                result = node.Value.Result;
                return true;
            }
        }

        result = null!;
        return false;
    }

    private void PutCachedExtraction(ExtractionCacheKey key, RawExtractionResult result)
    {
        var estimated = Math.Max(64, Math.Max(result.EstimatedBytes, ComputeMinimumExtractionBytes(result)));
        lock (_cacheSync)
        {
            if (_cacheMap.TryGetValue(key, out var existing))
            {
                _cacheEstimatedBytes -= existing.Value.EstimatedBytes;
                _cacheLru.Remove(existing);
                _cacheMap.Remove(key);
            }

            var entry = new CacheEntry(key, result, estimated);
            var node = new LinkedListNode<CacheEntry>(entry);
            _cacheLru.AddFirst(node);
            _cacheMap[key] = node;
            _cacheEstimatedBytes += estimated;

            while ((_cacheMap.Count > _budgets.MaxCacheEntries || _cacheEstimatedBytes > _budgets.MaxCacheEstimatedBytes) &&
                   _cacheLru.Last is { } oldest)
            {
                _cacheLru.RemoveLast();
                _cacheMap.Remove(oldest.Value.Key);
                _cacheEstimatedBytes -= oldest.Value.EstimatedBytes;
            }
        }
    }

    private static bool LooksBinary(byte[] bytes)
    {
        var probeLen = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < probeLen; i++)
        {
            if (bytes[i] == 0) return true;
        }

        return false;
    }

    private static string DecodeUtf8WithoutBom(byte[] bytes)
    {
        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }

    private static string ComputeContentFingerprint(byte[] bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash[..16]);
    }

    private static long EstimateGraphMemoryBytes(
        IReadOnlyList<ProjectSnapshotFileEntry> files,
        IReadOnlyList<ProjectMapNode> nodes,
        IReadOnlyList<DependencyEdge> edges,
        IReadOnlyList<DependencyEvidence> evidences,
        IReadOnlyList<UnresolvedReference> unresolved)
    {
        long bytes = 1024;
        var seenConditionStrings = new HashSet<string>(ReferenceEqualityComparer.Instance);
        foreach (var f in files) bytes += 96 + f.Path.Length * 2L;
        foreach (var n in nodes) bytes += 160 + n.Id.Length * 2L + n.Path.Length * 2L + (n.ChildPaths?.Count ?? 0) * 16L;
        foreach (var e in edges) bytes += 128 + e.Id.Length * 2L;
        foreach (var ev in evidences)
        {
            bytes += 192 + ev.SourceFile.Length * 2L + ev.RawText.Length * 2L;
            if (ev.ConditionExpression is { Length: > 0 } cond && seenConditionStrings.Add(cond))
            {
                bytes += 32 + cond.Length * 2L;
            }
        }

        foreach (var u in unresolved)
        {
            bytes += 192 + u.SourceFile.Length * 2L + u.RawText.Length * 2L;
            if (!string.IsNullOrEmpty(u.Detail)) bytes += 24 + u.Detail.Length * 2L;
            if (u.Candidates is { Count: > 0 } cands)
            {
                foreach (var c in cands) bytes += 24 + c.Length * 2L;
            }
        }

        return bytes;
    }

    private static int ComputeMinimumExtractionBytes(RawExtractionResult result)
    {
        long bytes = 64;
        var seenConds = new HashSet<string>(ReferenceEqualityComparer.Instance);
        foreach (var d in result.Declarations)
        {
            bytes += 96 + d.RawText.Length * 2L + d.Specifier.Length * 2L;
            if (!string.IsNullOrEmpty(d.UnresolvedDetail)) bytes += 24 + d.UnresolvedDetail.Length * 2L;
            if (d.ConditionExpression is { Length: > 0 } cond && seenConds.Add(cond)) bytes += 32 + cond.Length * 2L;
        }

        foreach (var m in GetDeclaredCppModules(result))
        {
            bytes += 64 + m.ModuleName.Length * 2L + (m.PartitionName?.Length ?? 0) * 2L + m.RawText.Length * 2L;
            if (m.ConditionExpression is { Length: > 0 } cond && seenConds.Add(cond)) bytes += 32 + cond.Length * 2L;
        }

        return (int)Math.Min(int.MaxValue, bytes);
    }

    private readonly record struct ExtractionCacheKey(string Fingerprint, string ExtractorId, int RuleVersion, string CacheVariant = "");
    private readonly record struct CppModuleTargetEntry(string FilePath, bool IsConditional, string? ConditionExpression);
    private readonly record struct CppOwnerModuleGroup(string ModuleName, bool IsConditional, string? ConditionExpression);
    private sealed record CacheEntry(ExtractionCacheKey Key, RawExtractionResult Result, int EstimatedBytes);

    internal sealed record SideBindingResult(
        IReadOnlyList<DependencyEvidence> Evidences,
        IReadOnlyList<UnresolvedReference> Unresolved,
        int ScannedFiles,
        bool IsComplete,
        bool HasSyntaxErrors)
    {
        public int EligibleFiles { get; init; }
        public int SyntaxErrorFileCount { get; init; }
        public static SideBindingResult Empty { get; } = new([], [], 0, true, false);
    }

    private sealed class BuildBudgetState(ProjectMapBudgets budgets)
    {
        private readonly object _sync = new();
        private readonly HashSet<string> _distinctFingerprints = new(StringComparer.Ordinal);
        private long _totalBytesRead;
        private int _declarationsCollected;

        public int DistinctContentsParsed
        {
            get { lock (_sync) return _distinctFingerprints.Count; }
        }

        public long TotalBytesRead => Interlocked.Read(ref _totalBytesRead);
        public int DeclarationsCollected => Volatile.Read(ref _declarationsCollected);

        public void AddReadBytes(long bytes) => Interlocked.Add(ref _totalBytesRead, bytes);

        public bool TryReserveDistinctContent(string fingerprint)
        {
            lock (_sync)
            {
                if (_distinctFingerprints.Contains(fingerprint))
                {
                    return true;
                }

                if (_distinctFingerprints.Count >= budgets.MaxDistinctContents)
                {
                    return false;
                }

                _distinctFingerprints.Add(fingerprint);
                return true;
            }
        }

        public bool TryReserveDeclarations(int count)
        {
            if (count <= 0) return true;
            lock (_sync)
            {
                if (_declarationsCollected + count > budgets.MaxDeclarations)
                {
                    return false;
                }

                _declarationsCollected += count;
                return true;
            }
        }
    }

    private static ProjectMapSnapshot RefreshSnapshotReviewMetadata(
        ProjectMapSnapshot existing,
        IReadOnlyList<FileChangeItem>? changedFiles,
        IReadOnlyDictionary<string, bool>? reviewedFiles)
    {
        if (changedFiles is null && reviewedFiles is null)
        {
            return existing;
        }

        IReadOnlyDictionary<string, FileChangeItem> nextChanged;
        if (changedFiles is not null)
        {
            var map = new Dictionary<string, FileChangeItem>(changedFiles.Count, StringComparer.Ordinal);
            foreach (var item in changedFiles)
            {
                var norm = ProjectMapGraphBuilder.NormalizeGitPath(item.Path);
                if (norm.Length > 0)
                {
                    map[norm] = item;
                }
            }

            nextChanged = map;
        }
        else
        {
            nextChanged = existing.ChangedFiles;
        }

        IReadOnlyDictionary<string, bool> nextReviewed;
        if (reviewedFiles is not null)
        {
            var map = new Dictionary<string, bool>(reviewedFiles.Count, StringComparer.Ordinal);
            foreach (var (path, isReviewed) in reviewedFiles)
            {
                var norm = ProjectMapGraphBuilder.NormalizeGitPath(path);
                if (norm.Length > 0)
                {
                    map[norm] = isReviewed;
                }
            }

            nextReviewed = map;
        }
        else
        {
            nextReviewed = existing.ReviewedFiles;
        }

        // 仅纯内存重算各模块节点上的变更与已审统计以及直接上下游邻居标记
        var updatedNodes = new List<ProjectMapNode>(existing.Modules.Count);
        foreach (var node in existing.Modules)
        {
            var childFiles = node.ChildPaths;
            if (childFiles is null || childFiles.Count == 0)
            {
                updatedNodes.Add(node);
                continue;
            }

            var changedCount = 0;
            var reviewedCount = 0;
            var status = FileChangeStatus.Unchanged;

            foreach (var f in childFiles)
            {
                if (nextChanged.TryGetValue(f, out var change))
                {
                    changedCount++;
                    status = status == FileChangeStatus.Unchanged
                        ? change.Status
                        : status == change.Status ? status : FileChangeStatus.Modified;
                    if (nextReviewed.TryGetValue(f, out var isRev) && isRev)
                    {
                        reviewedCount++;
                    }
                }
            }

            updatedNodes.Add(node with
            {
                ChangedFileCount = changedCount,
                ReviewedFileCount = reviewedCount,
                ChangeStatus = status
            });
        }

        // 同步直接上下游邻居标记（仅依据 Verified 确定边）
        var changedModuleIds = updatedNodes.Where(n => n.HasChanges).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var upstream = new HashSet<string>(StringComparer.Ordinal);
        var downstream = new HashSet<string>(StringComparer.Ordinal);
        if (changedModuleIds.Count > 0)
        {
            foreach (var edge in existing.Edges)
            {
                if (edge.Layer != DependencyLayer.Verified) continue;
                if (changedModuleIds.Contains(edge.TargetNodeId) && !changedModuleIds.Contains(edge.SourceNodeId))
                {
                    upstream.Add(edge.SourceNodeId);
                }

                if (changedModuleIds.Contains(edge.SourceNodeId) && !changedModuleIds.Contains(edge.TargetNodeId))
                {
                    downstream.Add(edge.TargetNodeId);
                }
            }
        }

        var finalNodes = updatedNodes.Select(n => n with
        {
            IsDirectUpstreamCandidate = upstream.Contains(n.Id),
            IsDirectDownstreamNeighbor = downstream.Contains(n.Id)
        }).ToArray();

        return existing with
        {
            ChangedFiles = nextChanged,
            ReviewedFiles = nextReviewed,
            Modules = finalNodes
        };
    }
}
