using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public enum ProjectDrawerTab
{
    Directory,
    Relations,
    Evidence
}

/// <summary>
/// 每仓轻量项目地图与共享抽屉状态（随仓库标签生存，关闭仓库立即释放）。
/// </summary>
public sealed class ProjectMapRepoState
{
    public bool IsProjectMapActive { get; set; }
    public string? TargetKey { get; set; }
    public string ScopePath { get; set; } = string.Empty;
    public string? SelectedNodeId { get; set; }
    public string? SelectedEdgeId { get; set; }
    public bool? FocusChangedOnly { get; set; }
    public bool DiffEdgesOnly { get; set; }
    public bool ShowCandidateLayer { get; set; }
    public bool ManualExpandLimit { get; set; }
    public double Zoom { get; set; } = 1.0;
    public double PanX { get; set; }
    public double PanY { get; set; }
    public bool SavedCommentsDrawerVisible { get; set; }
    public bool IsProjectDrawerVisible { get; set; }
    public ProjectDrawerTab ActiveDrawerTab { get; set; } = ProjectDrawerTab.Directory;
    public HashSet<string> ExpandedDirectories { get; } = new(StringComparer.Ordinal);
    public long WorkingTreeGeneration { get; set; }
    public bool IsDirty { get; set; }
    public bool ExplicitWorkingTreeOverride { get; set; }

    public void Reset()
    {
        IsProjectMapActive = false;
        TargetKey = null;
        ScopePath = string.Empty;
        SelectedNodeId = null;
        SelectedEdgeId = null;
        FocusChangedOnly = null;
        DiffEdgesOnly = false;
        ShowCandidateLayer = false;
        ManualExpandLimit = false;
        Zoom = 1.0;
        PanX = 0;
        PanY = 0;
        SavedCommentsDrawerVisible = false;
        IsProjectDrawerVisible = false;
        ActiveDrawerTab = ProjectDrawerTab.Directory;
        ExpandedDirectories.Clear();
        IsDirty = false;
        ExplicitWorkingTreeOverride = false;
    }
}

public sealed record ProjectMapBreadcrumbItem(string ScopePath, string DisplayName, bool IsCurrent);

public sealed record ProjectMapListNodeItem(
    ProjectMapNode Model,
    ProjectMapNodeKind Kind,
    string DisplayName,
    string PathText,
    string MetaText,
    string ChangeBadge,
    bool HasChanges,
    bool IsUpstreamCandidate,
    bool CanDrillDown)
{
    public bool IsModule => Kind == ProjectMapNodeKind.Module;
    public bool IsDirectory => Kind == ProjectMapNodeKind.Directory;
    public bool IsFile => Kind == ProjectMapNodeKind.File;
    public bool CanOpenFile => Kind == ProjectMapNodeKind.File && !string.IsNullOrEmpty(Model.Path);
}

public sealed record ProjectMapListEdgeItem(
    DependencyEdge Model,
    string SourceName,
    string TargetName,
    string LayerText,
    string DiffText,
    int EvidenceCount);

public sealed partial class ProjectMapViewModel : ObservableObject
{
    private int _layoutVersion;

    public ObservableCollection<ProjectMapBreadcrumbItem> Breadcrumbs { get; } = [];
    public ObservableCollection<ProjectMapListNodeItem> ListNodes { get; } = [];
    public ObservableCollection<ProjectMapListEdgeItem> ListEdges { get; } = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isUnsupportedTarget;

    [ObservableProperty]
    private bool _isEmptyRepository;

    [ObservableProperty]
    private bool _isFailed;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _targetTitle = string.Empty;

    [ObservableProperty]
    private string _scopePath = string.Empty;

    [ObservableProperty]
    private bool _focusChangedOnly;

    [ObservableProperty]
    private bool _diffEdgesOnly;

    [ObservableProperty]
    private bool _showCandidateLayer;

    [ObservableProperty]
    private bool _manualExpandLimit;

    [ObservableProperty]
    private bool _isListFallbackMode;

    [ObservableProperty]
    private bool _wasCollapsedToLimit;

    [ObservableProperty]
    private bool _canExpandToHardLimit;

    [ObservableProperty]
    private string _limitBannerText = string.Empty;

    [ObservableProperty]
    private bool _hasCoverageWarning;

    [ObservableProperty]
    private string _coverageBannerText = string.Empty;

    [ObservableProperty]
    private bool _hasNoDirectDependencies;

    [ObservableProperty]
    private bool _hasAnyChanges;

    [ObservableProperty]
    private string? _selectedNodeId;

    [ObservableProperty]
    private string? _selectedEdgeId;

    [ObservableProperty]
    private double _zoom = 1.0;

    [ObservableProperty]
    private double _panX;

    [ObservableProperty]
    private double _panY;

    [ObservableProperty]
    private bool _hasCanvasContent;

    [ObservableProperty]
    private string _summaryBadgeText = string.Empty;

    public ProjectMapSnapshot? Snapshot { get; private set; }
    public ProjectMapViewGraph? ViewGraph { get; private set; }
    public ProjectMapLayoutResult? Layout { get; private set; }

    public bool CanDrillUp => !string.IsNullOrEmpty(ScopePath);
    public bool ShowCanvas => HasCanvasContent && !IsListFallbackMode && !IsUnsupportedTarget && !IsEmptyRepository && !IsFailed;
    public bool ShowListFallback => IsListFallbackMode && !IsUnsupportedTarget && !IsEmptyRepository && !IsFailed;

    public event Action? LayoutChanged;
    public event Action? ViewGraphUpdated;
    public event Action? FitToViewRequested;
    public event Action? SwitchToWorkingTreeRequested;
    public event Action? RetryBuildRequested;
    public event Action? ReturnToCodeRequested;
    public event Action<string>? ScopeChangedByUser;
    public event Action<ProjectMapNode>? NodeActivated;
    public event Action<ProjectMapNode, bool>? NodeSelected;
    public event Action<DependencyEdge>? EdgeSelected;
    public event Action? FilterChanged;

    partial void OnScopePathChanged(string value) => OnPropertyChanged(nameof(CanDrillUp));
    partial void OnHasCanvasContentChanged(bool value) => NotifyPresentationFlags();
    partial void OnIsListFallbackModeChanged(bool value) => NotifyPresentationFlags();
    partial void OnIsUnsupportedTargetChanged(bool value) => NotifyPresentationFlags();
    partial void OnIsEmptyRepositoryChanged(bool value) => NotifyPresentationFlags();
    partial void OnIsFailedChanged(bool value) => NotifyPresentationFlags();

    private void NotifyPresentationFlags()
    {
        OnPropertyChanged(nameof(ShowCanvas));
        OnPropertyChanged(nameof(ShowListFallback));
    }

    public void Clear()
    {
        ++_layoutVersion;
        Snapshot = null;
        ViewGraph = null;
        Layout = null;
        IsLoading = false;
        IsUnsupportedTarget = false;
        IsEmptyRepository = false;
        IsFailed = false;
        ErrorMessage = string.Empty;
        TargetTitle = string.Empty;
        ScopePath = string.Empty;
        SelectedNodeId = null;
        SelectedEdgeId = null;
        HasCanvasContent = false;
        HasCoverageWarning = false;
        CoverageBannerText = string.Empty;
        HasNoDirectDependencies = false;
        IsListFallbackMode = false;
        WasCollapsedToLimit = false;
        CanExpandToHardLimit = false;
        LimitBannerText = string.Empty;
        SummaryBadgeText = string.Empty;
        Breadcrumbs.Clear();
        ListNodes.Clear();
        ListEdges.Clear();
        LayoutChanged?.Invoke();
    }

    public void ApplyStateFromRepo(ProjectMapRepoState state)
    {
        ScopePath = state.ScopePath;
        SelectedNodeId = state.SelectedNodeId;
        SelectedEdgeId = state.SelectedEdgeId;
        if (state.FocusChangedOnly.HasValue)
        {
            FocusChangedOnly = state.FocusChangedOnly.Value;
        }
        DiffEdgesOnly = state.DiffEdgesOnly;
        ShowCandidateLayer = state.ShowCandidateLayer;
        ManualExpandLimit = state.ManualExpandLimit;
        Zoom = state.Zoom is >= 0.25 and <= 2.5 ? state.Zoom : 1.0;
        PanX = state.PanX;
        PanY = state.PanY;
    }

    public void SaveStateToRepo(ProjectMapRepoState state)
    {
        state.ScopePath = ScopePath;
        state.SelectedNodeId = SelectedNodeId;
        state.SelectedEdgeId = SelectedEdgeId;
        state.FocusChangedOnly = FocusChangedOnly;
        state.DiffEdgesOnly = DiffEdgesOnly;
        state.ShowCandidateLayer = ShowCandidateLayer;
        state.ManualExpandLimit = ManualExpandLimit;
        state.Zoom = Zoom;
        state.PanX = PanX;
        state.PanY = PanY;
    }

    public async Task ApplySnapshotAsync(
        ProjectMapSnapshot snapshot,
        bool? explicitFocusChanged,
        CancellationToken ct = default)
    {
        Snapshot = snapshot;
        TargetTitle = snapshot.Target.DisplayTitle;
        HasAnyChanges = snapshot.HasAnyChanges;

        IsUnsupportedTarget = snapshot.Coverage.Status == ProjectMapBuildStatus.UnsupportedTarget;
        IsEmptyRepository = snapshot.Coverage.Status == ProjectMapBuildStatus.EmptyRepository;
        IsFailed = snapshot.Coverage.Status == ProjectMapBuildStatus.Failed;
        ErrorMessage = snapshot.Coverage.ErrorMessage ?? string.Empty;

        if (IsUnsupportedTarget || IsEmptyRepository || IsFailed)
        {
            ++_layoutVersion;
            ViewGraph = null;
            Layout = null;
            HasCanvasContent = false;
            IsListFallbackMode = false;
            HasCoverageWarning = false;
            HasNoDirectDependencies = false;
            Breadcrumbs.Clear();
            ListNodes.Clear();
            ListEdges.Clear();
            SummaryBadgeText = string.Empty;
            LayoutChanged?.Invoke();
            return;
        }

        // 自动默认视角：有变更聚焦变更模块+直接邻居，干净仓库默认整仓全貌
        FocusChangedOnly = explicitFocusChanged ?? snapshot.HasAnyChanges;

        UpdateCoverageBanner(snapshot.Coverage);
        await RebuildViewAndLayoutAsync(ct);
    }

    public async Task RebuildViewAndLayoutAsync(CancellationToken ct = default)
    {
        if (Snapshot is not { } snapshot ||
            snapshot.Coverage.Status is ProjectMapBuildStatus.UnsupportedTarget
                or ProjectMapBuildStatus.EmptyRepository
                or ProjectMapBuildStatus.Failed)
        {
            return;
        }

        var version = ++_layoutVersion;
        RebuildBreadcrumbs(ScopePath);

        var maxNodes = ManualExpandLimit ? 48 : 24;
        var maxEdges = ManualExpandLimit ? 96 : 48;
        var filter = new ProjectMapViewFilter(
            ScopePath: ScopePath,
            FocusChangedOnly: FocusChangedOnly,
            DiffEdgesOnly: DiffEdgesOnly,
            ShowCandidateLayer: ShowCandidateLayer,
            MaxCanvasNodes: maxNodes,
            MaxCanvasEdges: maxEdges,
            HardMaxCanvasNodes: 48,
            HardMaxCanvasEdges: 96);

        var viewGraph = await Task.Run(() => ProjectMapGraphBuilder.BuildViewGraph(snapshot, filter), ct);
        if (ct.IsCancellationRequested || version != _layoutVersion) return;

        ProjectMapLayoutResult? layout = null;
        if (!viewGraph.ExceedsHardCanvasLimit && viewGraph.Nodes.Count > 0)
        {
            layout = await Task.Run(() => ProjectMapLayoutEngine.ComputeLayout(viewGraph.Nodes, viewGraph.Edges), ct);
            if (ct.IsCancellationRequested || version != _layoutVersion) return;
        }

        if (!ReferenceEquals(snapshot, Snapshot)) return;
        ViewGraph = viewGraph;
        Layout = layout;
        IsListFallbackMode = viewGraph.ExceedsHardCanvasLimit;
        WasCollapsedToLimit = viewGraph.WasCollapsedToLimit;
        CanExpandToHardLimit = viewGraph.CanExpandToHardLimit;
        HasCanvasContent = viewGraph.Nodes.Count > 0;

        UpdateLimitBanner(viewGraph);

        HasNoDirectDependencies = snapshot.Coverage.CanShowNoDirectDependenciesMessage &&
                                  viewGraph.Nodes.Count > 0 &&
                                  viewGraph.Edges.Count == 0;

        var verifiedEdgesCount = viewGraph.Edges.Count(e => e.Layer == DependencyLayer.Verified);
        SummaryBadgeText = AppLocalization.Format("Map_SummaryCount", viewGraph.Nodes.Count, verifiedEdgesCount);

        RebuildListFallbackCollections(viewGraph);

        // 保留仍存在的选中节点/边，不存在时清空
        if (SelectedNodeId is not null && !viewGraph.Nodes.Any(n => n.Id == SelectedNodeId))
        {
            SelectedNodeId = null;
        }

        if (SelectedEdgeId is not null && !viewGraph.Edges.Any(e => e.Id == SelectedEdgeId))
        {
            SelectedEdgeId = null;
        }

        LayoutChanged?.Invoke();
        ViewGraphUpdated?.Invoke();
    }

    public void SelectNode(ProjectMapNode? node, bool syncDirectoryTree = true)
    {
        SelectedEdgeId = null;
        SelectedNodeId = node?.Id;
        LayoutChanged?.Invoke();
        if (node is not null)
        {
            NodeSelected?.Invoke(node, syncDirectoryTree);
        }
    }

    public void SelectEdge(DependencyEdge? edge)
    {
        SelectedNodeId = null;
        SelectedEdgeId = edge?.Id;
        LayoutChanged?.Invoke();
        if (edge is not null)
        {
            EdgeSelected?.Invoke(edge);
        }
    }

    public void ActivateNode(ProjectMapNode node) => NodeActivated?.Invoke(node);

    [RelayCommand]
    private void SetFocusChangedMode()
    {
        if (FocusChangedOnly) return;
        FocusChangedOnly = true;
        FilterChanged?.Invoke();
        _ = RebuildViewAndLayoutAsync();
    }

    [RelayCommand]
    private void SetOverviewMode()
    {
        if (!FocusChangedOnly) return;
        FocusChangedOnly = false;
        FilterChanged?.Invoke();
        _ = RebuildViewAndLayoutAsync();
    }

    [RelayCommand]
    private void ToggleDiffEdgesOnly()
    {
        DiffEdgesOnly = !DiffEdgesOnly;
        FilterChanged?.Invoke();
        _ = RebuildViewAndLayoutAsync();
    }

    [RelayCommand]
    private void ToggleCandidateLayer()
    {
        ShowCandidateLayer = !ShowCandidateLayer;
        FilterChanged?.Invoke();
        _ = RebuildViewAndLayoutAsync();
    }

    [RelayCommand]
    private void ExpandToHardLimit()
    {
        if (ManualExpandLimit) return;
        ManualExpandLimit = true;
        FilterChanged?.Invoke();
        _ = RebuildViewAndLayoutAsync();
    }

    [RelayCommand]
    private void FitToView() => FitToViewRequested?.Invoke();

    [RelayCommand]
    private void SwitchToWorkingTree() => SwitchToWorkingTreeRequested?.Invoke();

    [RelayCommand]
    private void RetryBuild() => RetryBuildRequested?.Invoke();

    [RelayCommand]
    private void ReturnToCode() => ReturnToCodeRequested?.Invoke();

    [RelayCommand]
    public void NavigateToScope(string? scopePath)
    {
        var normalized = ProjectMapGraphBuilder.NormalizeGitPath(scopePath ?? string.Empty);
        if (string.Equals(normalized, ScopePath, StringComparison.Ordinal))
        {
            return;
        }

        ScopePath = normalized;
        SelectedNodeId = null;
        SelectedEdgeId = null;
        ScopeChangedByUser?.Invoke(normalized);
        _ = RebuildViewAndLayoutAsync();
    }

    [RelayCommand]
    public void DrillUp()
    {
        if (string.IsNullOrEmpty(ScopePath)) return;
        var parent = ProjectMapGraphBuilder.GetParentDirectory(ScopePath);
        NavigateToScope(parent);
    }

    public void RefreshLocalization()
    {
        if (Snapshot is { } snap)
        {
            TargetTitle = snap.Target.DisplayTitle;
            UpdateCoverageBanner(snap.Coverage);
            if (ViewGraph is { } vg)
            {
                var verifiedCount = vg.Edges.Count(e => e.Layer == DependencyLayer.Verified);
                SummaryBadgeText = AppLocalization.Format("Map_SummaryCount", vg.Nodes.Count, verifiedCount);
                RebuildBreadcrumbs(ScopePath);
                UpdateLimitBanner(vg);
                RebuildListFallbackCollections(vg);
            }
        }
    }

    private void UpdateLimitBanner(ProjectMapViewGraph viewGraph)
    {
        if (viewGraph.ExceedsHardCanvasLimit)
        {
            LimitBannerText = AppLocalization.Format(
                "Map_HardLimitFallback",
                viewGraph.TotalNodesBeforeLimit,
                viewGraph.TotalEdgesBeforeLimit);
        }
        else if (viewGraph.WasCollapsedToLimit)
        {
            LimitBannerText = AppLocalization.Format(
                "Map_SoftLimitCollapsed",
                viewGraph.Nodes.Count,
                viewGraph.TotalNodesBeforeLimit,
                viewGraph.Edges.Count,
                viewGraph.TotalEdgesBeforeLimit);
        }
        else
        {
            LimitBannerText = string.Empty;
        }
    }

    private void UpdateCoverageBanner(MapCoverageReport coverage)
    {
        if (coverage.Status != ProjectMapBuildStatus.Partial)
        {
            HasCoverageWarning = false;
            CoverageBannerText = string.Empty;
            return;
        }

        HasCoverageWarning = true;
        var totalText = coverage.TotalFiles.HasValue
            ? coverage.TotalFiles.Value.ToString()
            : AppLocalization.GetString("Map_TotalUnknown");
        var reasons = coverage.SkipReasons.Count > 0
            ? string.Join("; ", coverage.SkipReasons.Take(3))
            : string.Empty;
        CoverageBannerText = string.IsNullOrEmpty(reasons)
            ? AppLocalization.Format("Map_PartialCoverageBanner", coverage.ScannedFiles, totalText)
            : AppLocalization.Format("Map_PartialCoverageBannerWithReasons", coverage.ScannedFiles, totalText, reasons);
    }

    private void RebuildBreadcrumbs(string scope)
    {
        Breadcrumbs.Clear();
        var rootLabel = AppLocalization.GetString("Map_RootScope");
        if (string.IsNullOrEmpty(scope))
        {
            Breadcrumbs.Add(new ProjectMapBreadcrumbItem(string.Empty, rootLabel, IsCurrent: true));
            return;
        }

        Breadcrumbs.Add(new ProjectMapBreadcrumbItem(string.Empty, rootLabel, IsCurrent: false));
        var parts = scope.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var acc = string.Empty;
        for (var i = 0; i < parts.Length; i++)
        {
            acc = string.IsNullOrEmpty(acc) ? parts[i] : $"{acc}/{parts[i]}";
            Breadcrumbs.Add(new ProjectMapBreadcrumbItem(acc, parts[i], IsCurrent: i == parts.Length - 1));
        }
    }

    private void RebuildListFallbackCollections(ProjectMapViewGraph graph)
    {
        ListNodes.Clear();
        ListEdges.Clear();
        if (!graph.ExceedsHardCanvasLimit)
        {
            return;
        }

        var nodeMap = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        foreach (var node in graph.Nodes.OrderByDescending(n => n.HasChanges)
                     .ThenByDescending(n => n.IsDirectUpstreamCandidate)
                     .ThenBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var meta = node.Kind == ProjectMapNodeKind.File && node.HasChanges
                ? (!string.IsNullOrEmpty(node.PrimaryLanguage)
                    ? node.PrimaryLanguage
                    : Path.GetExtension(node.DisplayName).TrimStart('.').ToUpperInvariant())
                : FormatNodeSubtitle(node);
            var badge = node.HasChanges
                ? (node.Kind == ProjectMapNodeKind.File
                    ? FormatFileStatusLabel(node.ChangeStatus)
                    : AppLocalization.Format("Map_NodeChangedBadge", node.ChangedFileCount))
                : string.Empty;
            var canDrill = node.Kind != ProjectMapNodeKind.File && !string.IsNullOrEmpty(node.Path);
            ListNodes.Add(new ProjectMapListNodeItem(
                node,
                node.Kind,
                node.DisplayName,
                string.IsNullOrEmpty(node.Path) ? "/" : node.Path,
                meta,
                badge,
                node.HasChanges,
                node.IsDirectUpstreamCandidate,
                canDrill));
        }

        foreach (var edge in graph.Edges.OrderByDescending(e => e.DiffKind != DependencyDiffKind.Unchanged)
                     .ThenBy(e => e.Layer)
                     .ThenByDescending(e => e.EvidenceCount))
        {
            var src = nodeMap.TryGetValue(edge.SourceNodeId, out var s) ? s.DisplayName : edge.SourceNodeId;
            var dst = nodeMap.TryGetValue(edge.TargetNodeId, out var t) ? t.DisplayName : edge.TargetNodeId;
            var layer = edge.Layer == DependencyLayer.Candidate
                ? AppLocalization.GetString("Map_LayerCandidate")
                : AppLocalization.GetString("Map_LayerVerified");
            var diff = edge.DiffKind switch
            {
                DependencyDiffKind.Added => AppLocalization.GetString("Map_EdgeAdded"),
                DependencyDiffKind.Removed => AppLocalization.GetString("Map_EdgeRemoved"),
                _ => string.Empty
            };
            ListEdges.Add(new ProjectMapListEdgeItem(edge, src, dst, layer, diff, edge.EvidenceCount));
        }
    }

    public static string FormatNodeSubtitle(ProjectMapNode node)
    {
        if (node.Kind == ProjectMapNodeKind.File)
        {
            var statusLabel = node.HasChanges ? FormatFileStatusLabel(node.ChangeStatus) : string.Empty;
            if (!string.IsNullOrEmpty(node.PrimaryLanguage) && !string.IsNullOrEmpty(statusLabel))
            {
                return $"{node.PrimaryLanguage} · {statusLabel}";
            }

            if (!string.IsNullOrEmpty(node.PrimaryLanguage))
            {
                return node.PrimaryLanguage;
            }

            if (!string.IsNullOrEmpty(statusLabel))
            {
                return statusLabel;
            }

            var ext = Path.GetExtension(node.DisplayName);
            return string.IsNullOrEmpty(ext) ? string.Empty : ext.TrimStart('.').ToUpperInvariant();
        }

        return string.IsNullOrEmpty(node.PrimaryLanguage)
            ? AppLocalization.Format("Map_NodeFilesCount", node.FileCount)
            : $"{node.PrimaryLanguage} · {AppLocalization.Format("Map_NodeFilesCount", node.FileCount)}";
    }

    internal static string FormatFileStatusLabel(FileChangeStatus status) => status switch
    {
        FileChangeStatus.Added => AppLocalization.GetString("Map_FileStatusAdded"),
        FileChangeStatus.Modified => AppLocalization.GetString("Map_FileStatusModified"),
        FileChangeStatus.Deleted => AppLocalization.GetString("Map_FileStatusDeleted"),
        FileChangeStatus.Renamed => AppLocalization.GetString("Map_FileStatusRenamed"),
        FileChangeStatus.Copied => AppLocalization.GetString("Map_FileStatusCopied"),
        FileChangeStatus.Untracked => AppLocalization.GetString("Map_FileStatusUntracked"),
        _ => string.Empty
    };
}
