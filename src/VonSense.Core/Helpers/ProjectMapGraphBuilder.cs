using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

/// <summary>
/// 负责模块/目录聚合、双侧依赖差异对齐、视图筛选、一跳关系查询以及画布规模护栏裁剪。
/// </summary>
public static class ProjectMapGraphBuilder
{
    public const string RootModuleId = "mod:(root)";

    public sealed record ModulePartition(
        IReadOnlyList<ProjectMapNode> Modules,
        IReadOnlyDictionary<string, string> FileToModuleId,
        bool HasManifestBoundaries);

    public static string NormalizeGitPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.Trim('/');
    }

    public static string GetParentDirectory(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return string.Empty;
        }

        var slash = normalizedPath.LastIndexOf('/');
        return slash <= 0 ? string.Empty : normalizedPath[..slash];
    }

    public static string DetectLanguageLabel(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".cs" or ".csproj" => "C#",
            ".c" or ".h" or ".cpp" or ".cc" or ".cxx" or ".c++" or ".hpp" or ".hh" or ".hxx" or ".h++"
                or ".ipp" or ".cppm" or ".ixx" or ".ccm" or ".cxxm" or ".c++m" or ".mpp" or ".mxx" or ".inl" or ".tpp" => "C/C++",
            ".ts" or ".tsx" or ".mts" or ".cts" => "TypeScript",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "JavaScript",
            ".py" => "Python",
            ".json" => "JSON",
            ".axaml" or ".xaml" or ".xml" => "XAML/XML",
            _ => string.Empty
        };
    }

    /// <summary>
    /// 按 .csproj / package.json 清单或有意义的业务子目录聚合仓库文件。
    /// 单项目仓库或无清单的 C/C++ 仓库自动下钻按子目录分组，避免内部关系被压缩成单节点自环。
    /// </summary>
    public static ModulePartition BuildModulePartition(
        IReadOnlyList<ProjectSnapshotFileEntry> files,
        IReadOnlyDictionary<string, FileChangeItem> changedFiles,
        IReadOnlyDictionary<string, bool> reviewedFiles)
    {
        var normalizedPaths = files
            .Where(f => !f.IsDeleted)
            .Select(f => NormalizeGitPath(f.Path))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        if (normalizedPaths.Length == 0)
        {
            return new ModulePartition([], new Dictionary<string, string>(StringComparer.Ordinal), false);
        }

        // 1. 检测 .csproj 与 package.json 清单边界（按目录深度降序匹配最长前缀）
        var manifestsByDir = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in normalizedPaths)
        {
            var fileName = Path.GetFileName(path);
            if (fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "package.json", StringComparison.OrdinalIgnoreCase))
            {
                var dir = GetParentDirectory(path);
                if (!manifestsByDir.ContainsKey(dir) || fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    manifestsByDir[dir] = path;
                }
            }
        }

        // 若根 package.json 同时存在子项目/子包清单（例如 monorepo），排除根清单作为大容器以免吞掉未归属子目录
        var nonRootManifestDirs = manifestsByDir.Keys.Where(d => d.Length > 0).ToList();
        var useManifestBoundaries = nonRootManifestDirs.Count >= 2 ||
            (manifestsByDir.Count >= 2 && nonRootManifestDirs.Count >= 1);

        var fileToModule = new Dictionary<string, string>(StringComparer.Ordinal);
        var moduleFiles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var moduleMeta = new Dictionary<string, (string Path, string DisplayName, ProjectMapNodeKind Kind, string? Manifest)>(StringComparer.Ordinal);

        if (useManifestBoundaries)
        {
            var orderedBoundaryDirs = nonRootManifestDirs
                .OrderByDescending(d => d.Length)
                .ThenBy(d => d, StringComparer.Ordinal)
                .ToArray();

            foreach (var filePath in normalizedPaths)
            {
                string? matchedDir = null;
                foreach (var dir in orderedBoundaryDirs)
                {
                    if (IsPathInDirectory(filePath, dir))
                    {
                        matchedDir = dir;
                        break;
                    }
                }

                if (matchedDir is not null)
                {
                    var id = $"mod:{matchedDir}";
                    var manifestPath = manifestsByDir[matchedDir];
                    var display = Path.GetFileName(manifestPath).EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetFileNameWithoutExtension(manifestPath)
                        : Path.GetFileName(matchedDir);
                    AddToGroup(id, matchedDir, display, ProjectMapNodeKind.Module, manifestPath, filePath);
                }
                else
                {
                    // 根配置文件或未归属目录按首层目录或根配置分组
                    var slash = filePath.IndexOf('/');
                    if (slash < 0)
                    {
                        manifestsByDir.TryGetValue(string.Empty, out var rootManifest);
                        AddToGroup(RootModuleId, string.Empty, "(root)", ProjectMapNodeKind.Directory, rootManifest, filePath);
                    }
                    else
                    {
                        var topDir = filePath[..slash];
                        AddToGroup($"dir:{topDir}", topDir, topDir, ProjectMapNodeKind.Directory, null, filePath);
                    }
                }
            }
        }
        else
        {
            // 单项目仓库或无清单的 C/C++ 仓库：自动下钻展开单顶层目录或知名源码容器目录（src/modules 等）
            var expandedContainers = ResolveExpandedSourceContainers(normalizedPaths);
            var duplicateSubNames = CollectDuplicateExpandedSubDirNames(normalizedPaths, expandedContainers);
            manifestsByDir.TryGetValue(string.Empty, out var rootManifest);

            foreach (var filePath in normalizedPaths)
            {
                var slash = filePath.IndexOf('/');
                if (slash < 0)
                {
                    AddToGroup(RootModuleId, string.Empty, "(root)", ProjectMapNodeKind.Directory, rootManifest, filePath);
                    continue;
                }

                var topDir = filePath[..slash];
                if (expandedContainers.Contains(topDir))
                {
                    var relative = filePath[(topDir.Length + 1)..];
                    var subSlash = relative.IndexOf('/');
                    if (subSlash < 0)
                    {
                        // 妥善保留源码容器根下的直属文件（如 src/main.cpp）
                        AddToGroup($"dir:{topDir}", topDir, topDir, ProjectMapNodeKind.Directory, null, filePath);
                    }
                    else
                    {
                        var subName = relative[..subSlash];
                        var subPath = $"{topDir}/{subName}";
                        var display = duplicateSubNames.Contains(subName) ? subPath : subName;
                        AddToGroup($"dir:{subPath}", subPath, display, ProjectMapNodeKind.Directory, null, filePath);
                    }
                }
                else
                {
                    AddToGroup($"dir:{topDir}", topDir, topDir, ProjectMapNodeKind.Directory, null, filePath);
                }
            }
        }

        // 将已删的变更文件也归属到最近已有分组（确保删除证据能映射回模块）
        foreach (var (changedPath, item) in changedFiles)
        {
            var norm = NormalizeGitPath(changedPath);
            if (norm.Length == 0 || fileToModule.ContainsKey(norm))
            {
                continue;
            }

            var matched = FindBestExistingModuleForPath(norm, moduleMeta);
            if (matched is not null)
            {
                fileToModule[norm] = matched;
            }
            else if (item.Status == FileChangeStatus.Deleted)
            {
                var parent = GetParentDirectory(norm);
                var id = string.IsNullOrEmpty(parent) ? RootModuleId : $"dir:{parent}";
                var display = string.IsNullOrEmpty(parent) ? "(root)" : Path.GetFileName(parent);
                AddToGroup(id, parent, display, ProjectMapNodeKind.Directory, null, norm);
            }
        }

        var nodes = BuildNodesFromGroups(moduleFiles, moduleMeta, changedFiles, reviewedFiles);
        return new ModulePartition(nodes, fileToModule, useManifestBoundaries);

        void AddToGroup(string id, string path, string displayName, ProjectMapNodeKind kind, string? manifest, string filePath)
        {
            fileToModule[filePath] = id;
            if (!moduleFiles.TryGetValue(id, out var list))
            {
                list = [];
                moduleFiles[id] = list;
                moduleMeta[id] = (path, displayName, kind, manifest);
            }

            list.Add(filePath);
        }
    }

    /// <summary>
    /// 聚合两套证据（基线侧与目标侧）并计算模块间边与差异状态。
    /// 仅当 comparableDiffAvailable == true 时标记 Added / Removed。
    /// </summary>
    public static (IReadOnlyList<DependencyEdge> Edges, IReadOnlyList<DependencyEvidence> AnnotatedEvidences, IReadOnlyList<ProjectMapNode> EnrichedNodes)
        AggregateAndDiff(
            IReadOnlyList<ProjectMapNode> modules,
            IReadOnlyList<DependencyEvidence> baseEvidences,
            IReadOnlyList<DependencyEvidence> headEvidences,
            bool comparableDiffAvailable)
    {
        var annotated = new List<DependencyEvidence>(headEvidences.Count + baseEvidences.Count);

        if (!comparableDiffAvailable)
        {
            foreach (var ev in headEvidences)
            {
                annotated.Add(ev with { DiffKind = DependencyDiffKind.Unchanged });
            }
        }
        else
        {
            var baseKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ev in baseEvidences)
            {
                baseKeys.Add(BuildEvidenceSignature(ev));
            }

            var headKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ev in headEvidences)
            {
                var sig = BuildEvidenceSignature(ev);
                headKeys.Add(sig);
                var diffKind = baseKeys.Contains(sig) ? DependencyDiffKind.Unchanged : DependencyDiffKind.Added;
                annotated.Add(ev with { DiffKind = diffKind, Side = DiffSide.Right });
            }

            foreach (var ev in baseEvidences)
            {
                var sig = BuildEvidenceSignature(ev);
                if (!headKeys.Contains(sig))
                {
                    annotated.Add(ev with { DiffKind = DependencyDiffKind.Removed, Side = DiffSide.Left });
                }
            }
        }

        var moduleIds = modules.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var edges = AggregateEvidencesToEdges(
            annotated,
            ev => moduleIds.Contains(ev.SourceModuleId) ? ev.SourceModuleId : null,
            ev => moduleIds.Contains(ev.TargetModuleId) ? ev.TargetModuleId : null);

        var enriched = MarkChangeNeighbors(modules, edges);
        return (edges, annotated, enriched);
    }

    /// <summary>
    /// 根据当前下钻范围、筛选条件与画布节点/边上限，构建当前画布显示的节点与聚合边。
    /// </summary>
    public static ProjectMapViewGraph BuildViewGraph(ProjectMapSnapshot snapshot, ProjectMapViewFilter filter)
    {
        var scope = NormalizeGitPath(filter.ScopePath);
        IReadOnlyList<ProjectMapNode> scopeNodes;
        IReadOnlyList<DependencyEdge> scopeEdges;

        if (string.IsNullOrEmpty(scope))
        {
            scopeNodes = snapshot.Modules;
            scopeEdges = snapshot.Edges;
        }
        else
        {
            (scopeNodes, scopeEdges) = BuildScopedSubgraph(snapshot, scope);
        }

        // 层级过滤：默认只看确定实线边，勾选候选层时加入虚线候选边
        var filteredEdges = scopeEdges
            .Where(e => filter.ShowCandidateLayer || e.Layer == DependencyLayer.Verified)
            .Where(e => !filter.DiffEdgesOnly || e.DiffKind != DependencyDiffKind.Unchanged)
            .ToList();

        var filteredNodes = scopeNodes.ToList();
        if (filter.FocusChangedOnly)
        {
            var changedIds = filteredNodes.Where(n => n.HasChanges).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            if (changedIds.Count > 0)
            {
                var keepIds = new HashSet<string>(changedIds, StringComparer.Ordinal);
                foreach (var edge in filteredEdges)
                {
                    if (edge.Layer != DependencyLayer.Verified && !filter.ShowCandidateLayer)
                    {
                        continue;
                    }

                    if (changedIds.Contains(edge.SourceNodeId) || changedIds.Contains(edge.TargetNodeId))
                    {
                        keepIds.Add(edge.SourceNodeId);
                        keepIds.Add(edge.TargetNodeId);
                    }
                }

                filteredNodes = filteredNodes.Where(n => keepIds.Contains(n.Id)).ToList();
                filteredEdges = filteredEdges
                    .Where(e => keepIds.Contains(e.SourceNodeId) && keepIds.Contains(e.TargetNodeId))
                    .ToList();
            }
        }

        if (filter.DiffEdgesOnly)
        {
            var diffNodeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in filteredEdges)
            {
                diffNodeIds.Add(e.SourceNodeId);
                diffNodeIds.Add(e.TargetNodeId);
            }

            if (diffNodeIds.Count > 0)
            {
                filteredNodes = filteredNodes.Where(n => diffNodeIds.Contains(n.Id)).ToList();
            }
        }

        if (filter.SignalFilter != SignalKind.All)
        {
            filteredNodes.RemoveAll(n => ((snapshot.Signals?.Get(n).Matches ?? 0) & filter.SignalFilter) == 0);
            var ids = filteredNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            filteredEdges.RemoveAll(e => !ids.Contains(e.SourceNodeId) || !ids.Contains(e.TargetNodeId));
        }

        filteredNodes = MarkChangeNeighbors(filteredNodes, filteredEdges).ToList();

        var totalNodes = filteredNodes.Count;
        var totalEdges = filteredEdges.Count;
        var exceedsHard = totalNodes > filter.HardMaxCanvasNodes || totalEdges > filter.HardMaxCanvasEdges;
        if (exceedsHard)
        {
            return new ProjectMapViewGraph(
                scope,
                filteredNodes,
                filteredEdges,
                totalNodes,
                totalEdges,
                WasCollapsedToLimit: false,
                ExceedsHardCanvasLimit: true,
                CanExpandToHardLimit: false);
        }

        var exceedsSoft = totalNodes > filter.MaxCanvasNodes || totalEdges > filter.MaxCanvasEdges;
        if (!exceedsSoft)
        {
            return new ProjectMapViewGraph(
                scope,
                filteredNodes,
                filteredEdges,
                totalNodes,
                totalEdges,
                WasCollapsedToLimit: false,
                ExceedsHardCanvasLimit: false,
                CanExpandToHardLimit: false);
        }

        // 超出默认上限（24/48）但未超硬上限（48/96）：优先保留变更节点、直接邻居和高度连接节点
        var degree = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in filteredEdges)
        {
            degree[e.SourceNodeId] = degree.GetValueOrDefault(e.SourceNodeId) + e.EvidenceCount;
            degree[e.TargetNodeId] = degree.GetValueOrDefault(e.TargetNodeId) + e.EvidenceCount;
        }

        var trimmedNodes = filteredNodes
            .OrderByDescending(n => n.HasChanges)
            .ThenByDescending(n => n.IsDirectUpstreamCandidate || n.IsDirectDownstreamNeighbor)
            .ThenByDescending(n => degree.GetValueOrDefault(n.Id))
            .ThenByDescending(n => n.FileCount)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .Take(filter.MaxCanvasNodes)
            .OrderBy(n => n.Id, StringComparer.Ordinal)
            .ToList();

        var keptIds = trimmedNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var trimmedEdges = filteredEdges
            .Where(e => keptIds.Contains(e.SourceNodeId) && keptIds.Contains(e.TargetNodeId))
            .OrderByDescending(e => e.DiffKind != DependencyDiffKind.Unchanged)
            .ThenBy(e => e.Layer)
            .ThenByDescending(e => e.EvidenceCount)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .Take(filter.MaxCanvasEdges)
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

        return new ProjectMapViewGraph(
            scope,
            trimmedNodes,
            trimmedEdges,
            totalNodes,
            totalEdges,
            WasCollapsedToLimit: true,
            ExceedsHardCanvasLimit: false,
            CanExpandToHardLimit: filter.MaxCanvasNodes < filter.HardMaxCanvasNodes || filter.MaxCanvasEdges < filter.HardMaxCanvasEdges);
    }

    /// <summary>
    /// 查询某个文件的一跳关系（它依赖谁 / 谁依赖它）。
    /// 若该文件本身无文件级确定证据，则回退展示所属模块的项目级关系并标记 IsProjectLevelFallback。
    /// </summary>
    public static FileRelationsSummary GetFileRelations(
        ProjectMapSnapshot snapshot,
        string filePath,
        bool includeCandidateLayer = false)
    {
        var norm = NormalizeGitPath(filePath);
        var displayName = Path.GetFileName(norm);
        if (string.IsNullOrEmpty(displayName))
        {
            displayName = norm;
        }

        snapshot.FileToModuleId.TryGetValue(norm, out var moduleId);
        moduleId ??= string.Empty;

        var directOutgoing = snapshot.FileEvidences
            .Where(e => string.Equals(e.SourceFile, norm, StringComparison.Ordinal) &&
                        (includeCandidateLayer || e.Layer == DependencyLayer.Verified))
            .ToList();

        var directIncoming = snapshot.FileEvidences
            .Where(e => string.Equals(e.TargetFile, norm, StringComparison.Ordinal) &&
                        !string.Equals(e.SourceFile, norm, StringComparison.Ordinal) &&
                        (includeCandidateLayer || e.Layer == DependencyLayer.Verified))
            .ToList();

        var isProjectFallback = false;
        if (directOutgoing.Count == 0 && directIncoming.Count == 0 && !string.IsNullOrEmpty(moduleId))
        {
            var projectOut = snapshot.FileEvidences
                .Where(e => e.IsProjectLevelOnly &&
                            string.Equals(e.SourceModuleId, moduleId, StringComparison.Ordinal) &&
                            !string.Equals(e.TargetModuleId, moduleId, StringComparison.Ordinal))
                .ToList();

            var projectIn = snapshot.FileEvidences
                .Where(e => e.IsProjectLevelOnly &&
                            string.Equals(e.TargetModuleId, moduleId, StringComparison.Ordinal) &&
                            !string.Equals(e.SourceModuleId, moduleId, StringComparison.Ordinal))
                .ToList();

            if (projectOut.Count > 0 || projectIn.Count > 0)
            {
                isProjectFallback = true;
                return new FileRelationsSummary(
                    norm,
                    displayName,
                    moduleId,
                    IsProjectLevelFallback: true,
                    snapshot.Coverage.ReverseScanComplete,
                    BuildModuleRelationEntries(snapshot, projectOut, isOutgoing: true),
                    BuildModuleRelationEntries(snapshot, projectIn, isOutgoing: false));
            }
        }

        return new FileRelationsSummary(
            norm,
            displayName,
            moduleId,
            isProjectFallback,
            snapshot.Coverage.ReverseScanComplete,
            BuildFileRelationEntries(snapshot, directOutgoing, isOutgoing: true),
            BuildFileRelationEntries(snapshot, directIncoming, isOutgoing: false));
    }

    /// <summary>
    /// 查询某个模块节点的一跳关系（它依赖谁 / 谁依赖它）。
    /// </summary>
    public static FileRelationsSummary GetNodeRelations(
        ProjectMapSnapshot snapshot,
        ProjectMapNode node,
        IReadOnlyList<ProjectMapNode> scopeNodes,
        IReadOnlyList<DependencyEdge> scopeEdges,
        bool includeCandidateLayer = false)
    {
        var nodeMap = scopeNodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var outgoing = scopeEdges
            .Where(e => string.Equals(e.SourceNodeId, node.Id, StringComparison.Ordinal) &&
                        (includeCandidateLayer || e.Layer == DependencyLayer.Verified))
            .Select(e => CreateNodeRelationEntry(e, e.TargetNodeId, nodeMap))
            .OrderByDescending(r => r.HasChanges)
            .ThenBy(r => r.Layer)
            .ThenBy(r => r.TargetDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var incoming = scopeEdges
            .Where(e => string.Equals(e.TargetNodeId, node.Id, StringComparison.Ordinal) &&
                        (includeCandidateLayer || e.Layer == DependencyLayer.Verified))
            .Select(e => CreateNodeRelationEntry(e, e.SourceNodeId, nodeMap))
            .OrderByDescending(r => r.HasChanges)
            .ThenBy(r => r.Layer)
            .ThenBy(r => r.TargetDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new FileRelationsSummary(
            node.Path,
            node.DisplayName,
            node.Id,
            IsProjectLevelFallback: false,
            snapshot.Coverage.ReverseScanComplete,
            outgoing,
            incoming);
    }

    private static FileRelationEntry CreateNodeRelationEntry(
        DependencyEdge edge,
        string peerId,
        IReadOnlyDictionary<string, ProjectMapNode> nodeMap)
    {
        nodeMap.TryGetValue(peerId, out var peer);
        var path = peer?.Path ?? peerId;
        var display = peer?.DisplayName ?? peerId;
        var isProjectOnly = edge.Evidences.Count > 0 && edge.Evidences.All(ev => ev.IsProjectLevelOnly);
        return new FileRelationEntry(
            path,
            display,
            peerId,
            edge.Layer,
            edge.DiffKind,
            isProjectOnly,
            peer?.HasChanges ?? false,
            peer?.ChangeStatus ?? FileChangeStatus.Unchanged,
            edge.EvidenceCount,
            edge.Evidences);
    }

    private static IReadOnlyList<FileRelationEntry> BuildFileRelationEntries(
        ProjectMapSnapshot snapshot,
        IReadOnlyList<DependencyEvidence> evidences,
        bool isOutgoing)
    {
        var moduleMap = snapshot.Modules.ToDictionary(m => m.Id, StringComparer.Ordinal);
        return evidences
            .GroupBy(e =>
            {
                var keyPath = isOutgoing ? (e.TargetFile ?? e.TargetModuleId) : e.SourceFile;
                return (Key: keyPath, e.Layer);
            })
            .Select(g =>
            {
                var list = g.ToArray();
                var sample = list[0];
                var targetPath = isOutgoing ? (sample.TargetFile ?? string.Empty) : sample.SourceFile;
                var targetModuleId = isOutgoing ? sample.TargetModuleId : sample.SourceModuleId;
                string displayName;
                if (!string.IsNullOrEmpty(targetPath))
                {
                    displayName = Path.GetFileName(targetPath);
                }
                else if (moduleMap.TryGetValue(targetModuleId, out var mod))
                {
                    displayName = mod.DisplayName;
                    targetPath = mod.ManifestPath ?? mod.Path;
                }
                else
                {
                    displayName = targetModuleId;
                }

                var hasChange = snapshot.ChangedFiles.TryGetValue(targetPath, out var changeItem);
                var diffKind = ComputeGroupDiffKind(list);
                return new FileRelationEntry(
                    targetPath,
                    displayName,
                    targetModuleId,
                    g.Key.Layer,
                    diffKind,
                    list.All(ev => ev.IsProjectLevelOnly),
                    hasChange,
                    changeItem?.Status ?? FileChangeStatus.Unchanged,
                    list.Length,
                    list);
            })
            .OrderByDescending(r => r.HasChanges)
            .ThenBy(r => r.Layer)
            .ThenBy(r => r.TargetPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<FileRelationEntry> BuildModuleRelationEntries(
        ProjectMapSnapshot snapshot,
        IReadOnlyList<DependencyEvidence> evidences,
        bool isOutgoing)
    {
        var moduleMap = snapshot.Modules.ToDictionary(m => m.Id, StringComparer.Ordinal);
        return evidences
            .GroupBy(e => isOutgoing ? e.TargetModuleId : e.SourceModuleId, StringComparer.Ordinal)
            .Select(g =>
            {
                var list = g.ToArray();
                moduleMap.TryGetValue(g.Key, out var peer);
                var targetPath = peer?.ManifestPath ?? peer?.Path ?? g.Key;
                return new FileRelationEntry(
                    targetPath,
                    peer?.DisplayName ?? g.Key,
                    g.Key,
                    DependencyLayer.Verified,
                    ComputeGroupDiffKind(list),
                    IsProjectLevelOnly: true,
                    peer?.HasChanges ?? false,
                    peer?.ChangeStatus ?? FileChangeStatus.Unchanged,
                    list.Length,
                    list);
            })
            .OrderByDescending(r => r.HasChanges)
            .ThenBy(r => r.TargetDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static (IReadOnlyList<ProjectMapNode> Nodes, IReadOnlyList<DependencyEdge> Edges) BuildScopedSubgraph(
        ProjectMapSnapshot snapshot,
        string scope)
    {
        var filesInScope = snapshot.AllFiles
            .Where(f => !f.IsDeleted)
            .Select(f => NormalizeGitPath(f.Path))
            .Where(p => IsPathInDirectory(p, scope))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        if (filesInScope.Length == 0)
        {
            return ([], []);
        }

        var fileToScopeNode = new Dictionary<string, string>(StringComparer.Ordinal);
        var groupFiles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var groupMeta = new Dictionary<string, (string Path, string DisplayName, ProjectMapNodeKind Kind, string? Manifest)>(StringComparer.Ordinal);

        foreach (var filePath in filesInScope)
        {
            var rel = filePath.Length > scope.Length + 1 ? filePath[(scope.Length + 1)..] : Path.GetFileName(filePath);
            var slash = rel.IndexOf('/');
            string id;
            string nodePath;
            string display;
            ProjectMapNodeKind kind;
            if (slash < 0)
            {
                id = $"file:{filePath}";
                nodePath = filePath;
                display = rel;
                kind = ProjectMapNodeKind.File;
            }
            else
            {
                var subName = rel[..slash];
                nodePath = $"{scope}/{subName}";
                id = $"dir:{nodePath}";
                display = subName;
                kind = ProjectMapNodeKind.Directory;
            }

            fileToScopeNode[filePath] = id;
            if (!groupFiles.TryGetValue(id, out var list))
            {
                list = [];
                groupFiles[id] = list;
                groupMeta[id] = (nodePath, display, kind, null);
            }

            list.Add(filePath);
        }

        var nodes = BuildNodesFromGroups(groupFiles, groupMeta, snapshot.ChangedFiles, snapshot.ReviewedFiles);
        var edges = AggregateEvidencesToEdges(
            snapshot.FileEvidences,
            ev => fileToScopeNode.TryGetValue(ev.SourceFile, out var sid) ? sid : null,
            ev => ev.TargetFile is not null && fileToScopeNode.TryGetValue(ev.TargetFile, out var tid) ? tid : null);

        return (MarkChangeNeighbors(nodes, edges), edges);
    }

    private static IReadOnlyList<DependencyEdge> AggregateEvidencesToEdges(
        IReadOnlyList<DependencyEvidence> evidences,
        Func<DependencyEvidence, string?> resolveSource,
        Func<DependencyEvidence, string?> resolveTarget)
    {
        var grouped = new Dictionary<(string Source, string Target, DependencyLayer Layer), List<DependencyEvidence>>();
        foreach (var ev in evidences)
        {
            var src = resolveSource(ev);
            var dst = resolveTarget(ev);
            if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst) || string.Equals(src, dst, StringComparison.Ordinal))
            {
                continue;
            }

            var key = (src, dst, ev.Layer);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = [];
                grouped[key] = list;
            }

            list.Add(ev);
        }

        var edges = new List<DependencyEdge>(grouped.Count);
        foreach (var ((src, dst, layer), list) in grouped
            .OrderBy(kv => kv.Key.Layer)
            .ThenBy(kv => kv.Key.Source, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.Target, StringComparer.Ordinal))
        {
            var added = list.Count(e => e.DiffKind == DependencyDiffKind.Added);
            var removed = list.Count(e => e.DiffKind == DependencyDiffKind.Removed);
            var diffKind = ComputeGroupDiffKind(list);
            var hasCond = list.Any(e => e.IsConditional);
            var orderedList = list
                .OrderBy(e => e.SourceFile, StringComparer.Ordinal)
                .ThenBy(e => e.LineNumber)
                .ThenBy(e => e.RawText, StringComparer.Ordinal)
                .ToArray();

            edges.Add(new DependencyEdge(
                Id: $"{layer}:{src}->{dst}",
                SourceNodeId: src,
                TargetNodeId: dst,
                Layer: layer,
                DiffKind: diffKind,
                EvidenceCount: orderedList.Length,
                AddedCount: added,
                RemovedCount: removed,
                HasConditionalEvidence: hasCond,
                Evidences: orderedList));
        }

        return edges;
    }

    private static IReadOnlyList<ProjectMapNode> MarkChangeNeighbors(
        IReadOnlyList<ProjectMapNode> nodes,
        IReadOnlyList<DependencyEdge> edges)
    {
        var changedIds = nodes.Where(n => n.HasChanges).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        if (changedIds.Count == 0)
        {
            return nodes;
        }

        var upstreamCandidates = new HashSet<string>(StringComparer.Ordinal);
        var downstreamNeighbors = new HashSet<string>(StringComparer.Ordinal);

        // 仅依据 Verified 确定边标记上下游影响（候选虚线层排除在确定影响分析之外）
        foreach (var edge in edges)
        {
            if (edge.Layer != DependencyLayer.Verified)
            {
                continue;
            }

            // A -> B 表示 A 依赖 B。若 B 变更，A 是依赖它的直接上游复核候选；若 A 变更，B 是其下游邻居。
            if (changedIds.Contains(edge.TargetNodeId) && !changedIds.Contains(edge.SourceNodeId))
            {
                upstreamCandidates.Add(edge.SourceNodeId);
            }

            if (changedIds.Contains(edge.SourceNodeId) && !changedIds.Contains(edge.TargetNodeId))
            {
                downstreamNeighbors.Add(edge.TargetNodeId);
            }
        }

        return nodes.Select(n => n with
        {
            IsDirectUpstreamCandidate = upstreamCandidates.Contains(n.Id),
            IsDirectDownstreamNeighbor = downstreamNeighbors.Contains(n.Id)
        }).ToArray();
    }

    private static DependencyDiffKind ComputeGroupDiffKind(IReadOnlyList<DependencyEvidence> list)
    {
        if (list.Count == 0)
        {
            return DependencyDiffKind.Unchanged;
        }

        var allAdded = true;
        var allRemoved = true;
        var anyAdded = false;
        var anyRemoved = false;

        foreach (var e in list)
        {
            if (e.DiffKind == DependencyDiffKind.Added) anyAdded = true;
            else allAdded = false;

            if (e.DiffKind == DependencyDiffKind.Removed) anyRemoved = true;
            else allRemoved = false;
        }

        if (allAdded) return DependencyDiffKind.Added;
        if (allRemoved) return DependencyDiffKind.Removed;
        if (anyAdded && !anyRemoved) return DependencyDiffKind.Added;
        if (anyRemoved && !anyAdded) return DependencyDiffKind.Removed;
        return DependencyDiffKind.Unchanged;
    }

    private static string BuildEvidenceSignature(DependencyEvidence ev) =>
        $"{(int)ev.Layer}|{(int)ev.Kind}|{ev.SourceFile}|{ev.TargetFile ?? ev.TargetModuleId}|{ev.RawText}";

    private static IReadOnlyList<ProjectMapNode> BuildNodesFromGroups(
        Dictionary<string, List<string>> groupFiles,
        Dictionary<string, (string Path, string DisplayName, ProjectMapNodeKind Kind, string? Manifest)> groupMeta,
        IReadOnlyDictionary<string, FileChangeItem> changedFiles,
        IReadOnlyDictionary<string, bool> reviewedFiles)
    {
        var nodes = new List<ProjectMapNode>(groupFiles.Count);
        foreach (var (id, fileList) in groupFiles.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var meta = groupMeta[id];
            var langCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var changedCount = 0;
            var reviewedCount = 0;
            var status = FileChangeStatus.Unchanged;

            foreach (var f in fileList)
            {
                var lang = DetectLanguageLabel(f);
                if (lang.Length > 0)
                {
                    langCounts[lang] = langCounts.GetValueOrDefault(lang) + 1;
                }

                if (changedFiles.TryGetValue(f, out var change))
                {
                    changedCount++;
                    status = CombineChangeStatus(status, change.Status);
                    if (reviewedFiles.TryGetValue(f, out var isRev) && isRev)
                    {
                        reviewedCount++;
                    }
                }
            }

            var primaryLang = langCounts.Count == 0
                ? string.Empty
                : langCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;

            nodes.Add(new ProjectMapNode(
                Id: id,
                Path: meta.Path,
                DisplayName: meta.DisplayName,
                Kind: meta.Kind,
                FileCount: fileList.Count,
                PrimaryLanguage: primaryLang,
                ChangedFileCount: changedCount,
                ReviewedFileCount: reviewedCount,
                ChangeStatus: status,
                ManifestPath: meta.Manifest,
                ChildPaths: fileList));
        }

        return nodes;
    }

    private static FileChangeStatus CombineChangeStatus(FileChangeStatus current, FileChangeStatus next)
    {
        if (current == FileChangeStatus.Unchanged) return next;
        if (current == next) return current;
        return FileChangeStatus.Modified;
    }

    private static readonly string[] KnownSourceContainerOrder =
        ["src", "modules", "source", "sources", "engine", "lib", "libs", "packages"];

    private static HashSet<string> ResolveExpandedSourceContainers(string[] normalizedPaths)
    {
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        var singlePrefix = ResolveSingleProjectDrillPrefix(normalizedPaths);
        if (!string.IsNullOrEmpty(singlePrefix))
        {
            expanded.Add(singlePrefix);
            return expanded;
        }

        const int maxExpandedTopLevelNodes = 24;
        var hasRootFiles = false;
        var topDirSubDirs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var topDirHasDirectFiles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var p in normalizedPaths)
        {
            var slash = p.IndexOf('/');
            if (slash < 0)
            {
                hasRootFiles = true;
                continue;
            }

            var top = p[..slash];
            if (!topDirSubDirs.TryGetValue(top, out var subs))
            {
                subs = new HashSet<string>(StringComparer.Ordinal);
                topDirSubDirs[top] = subs;
            }

            var rel = p[(slash + 1)..];
            var subSlash = rel.IndexOf('/');
            if (subSlash < 0)
            {
                topDirHasDirectFiles.Add(top);
            }
            else
            {
                subs.Add(rel[..subSlash]);
            }
        }

        var currentNodeCount = topDirSubDirs.Count + (hasRootFiles ? 1 : 0);
        if (currentNodeCount >= maxExpandedTopLevelNodes)
        {
            return expanded;
        }

        // 按常见源码容器优先级依次评估展开，保证展开后总顶层节点数 <= 24
        foreach (var containerKey in KnownSourceContainerOrder)
        {
            var matchedTops = topDirSubDirs.Keys
                .Where(d => string.Equals(d, containerKey, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d, StringComparer.Ordinal)
                .ToArray();

            foreach (var top in matchedTops)
            {
                var subCount = topDirSubDirs[top].Count;
                if (subCount < 2)
                {
                    continue;
                }

                var directSlot = topDirHasDirectFiles.Contains(top) ? 1 : 0;
                var delta = subCount + directSlot - 1;
                if (currentNodeCount + delta <= maxExpandedTopLevelNodes)
                {
                    expanded.Add(top);
                    currentNodeCount += delta;
                }
            }
        }

        return expanded;
    }

    private static HashSet<string> CollectDuplicateExpandedSubDirNames(
        string[] normalizedPaths,
        HashSet<string> expandedContainers)
    {
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        if (expandedContainers.Count == 0)
        {
            return duplicates;
        }

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var p in normalizedPaths)
        {
            var slash = p.IndexOf('/');
            if (slash < 0) continue;

            var top = p[..slash];
            if (expandedContainers.Contains(top))
            {
                var rel = p[(slash + 1)..];
                var subSlash = rel.IndexOf('/');
                if (subSlash > 0)
                {
                    var subName = rel[..subSlash];
                    var subPath = $"{top}/{subName}";
                    if (seenPaths.Add(subPath) && !seenNames.Add(subName))
                    {
                        duplicates.Add(subName);
                    }
                }
                else if (seenPaths.Add(top) && !seenNames.Add(top))
                {
                    duplicates.Add(top);
                }
            }
            else if (seenPaths.Add(top) && !seenNames.Add(top))
            {
                duplicates.Add(top);
            }
        }

        return duplicates;
    }

    private static string ResolveSingleProjectDrillPrefix(string[] normalizedPaths)
    {
        var topDirs = normalizedPaths
            .Select(p =>
            {
                var slash = p.IndexOf('/');
                return slash > 0 ? p[..slash] : string.Empty;
            })
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (topDirs.Length == 1)
        {
            var singleTop = topDirs[0];
            var subDirs = normalizedPaths
                .Where(p => IsPathInDirectory(p, singleTop))
                .Select(p =>
                {
                    var rel = p[(singleTop.Length + 1)..];
                    var slash = rel.IndexOf('/');
                    return slash > 0 ? rel[..slash] : string.Empty;
                })
                .Where(d => d.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Count();

            if (subDirs >= 2)
            {
                return singleTop;
            }
        }

        return string.Empty;
    }

    private static string? FindBestExistingModuleForPath(
        string filePath,
        Dictionary<string, (string Path, string DisplayName, ProjectMapNodeKind Kind, string? Manifest)> moduleMeta)
    {
        string? bestId = null;
        var bestLen = -1;
        foreach (var (id, meta) in moduleMeta)
        {
            if (string.IsNullOrEmpty(meta.Path))
            {
                if (bestId is null && !filePath.Contains('/'))
                {
                    bestId = id;
                    bestLen = 0;
                }
                continue;
            }

            if (IsPathInDirectory(filePath, meta.Path) && meta.Path.Length > bestLen)
            {
                bestId = id;
                bestLen = meta.Path.Length;
            }
        }

        return bestId;
    }

    public static bool IsPathInDirectory(string filePath, string dirPath)
    {
        if (string.IsNullOrEmpty(dirPath))
        {
            return true;
        }

        return filePath.StartsWith(dirPath, StringComparison.Ordinal) &&
               filePath.Length > dirPath.Length &&
               filePath[dirPath.Length] == '/';
    }
}
