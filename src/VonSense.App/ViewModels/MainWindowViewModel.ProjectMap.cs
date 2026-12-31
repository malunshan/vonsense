using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Intelligence.Dependencies;

namespace VonSense.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IProjectMapService _projectMap = null!;
    private bool _ownsProjectMapService;
    private readonly LatestOperation _mapBuildOp = new();
    private readonly LatestOperation _mapWatcherDebounce = new();
    private int _mapBuildVersion;
    private bool _suppressDrawerMutualExclusion;

    public ProjectMapViewModel ProjectMap { get; } = new();
    public ProjectExplorerDrawerViewModel ProjectDrawer { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCodeHeader))]
    [NotifyPropertyChangedFor(nameof(ShowCodeViewers))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyCodeHint))]
    private bool _isProjectMapActive;

    [ObservableProperty]
    private bool _isProjectDrawerVisible;

    public bool ShowCodeHeader => HasActiveTab && !IsProjectMapActive;
    public bool ShowCodeViewers => HasActiveTab && !IsProjectMapActive;
    public bool ShowEmptyCodeHint => !HasActiveTab && !IsProjectMapActive;

    public Action? FocusProjectMapNodeAction { get; set; }
    public Action? EnsureProjectMapViewerAction { get; set; }
    public Func<bool>? IsProjectDrawerOverlayMode { get; set; }

    private void InitializeProjectMap(IProjectMapService? projectMap)
    {
        if (projectMap is not null)
        {
            _projectMap = projectMap;
            _ownsProjectMapService = false;
        }
        else
        {
            _projectMap = new DependencyExtractionPipeline(_git);
            _ownsProjectMapService = true;
        }

        InitializeSignals();
        ProjectMap.SwitchToWorkingTreeRequested += () => _ = SwitchProjectMapToWorkingTreeAsync();
        ProjectMap.RetryBuildRequested += () => _ = RescanProjectMapAsync();
        ProjectMap.ShowDetailsRequested += syntaxOnly =>
        {
            IsProjectDrawerVisible = true;
            ProjectDrawer.ShowUnresolved(syntaxOnly);
        };
        ProjectMap.ReturnToCodeRequested += () => ReturnFromProjectMapToCode();
        ProjectMap.ScopeChangedByUser += OnProjectMapScopeChangedByUser;
        ProjectMap.NodeSelected += OnProjectMapNodeSelected;
        ProjectMap.NodeActivated += OnProjectMapNodeActivated;
        ProjectMap.EdgeSelected += OnProjectMapEdgeSelected;
        ProjectMap.FilterChanged += OnProjectMapFilterChanged;
        ProjectMap.ViewGraphUpdated += OnProjectMapViewGraphUpdated;
        ProjectMap.CycleContextChanged += RefreshCycleContext;
        ProjectDrawer.CycleMemberRequested += (index, id) =>
        {
            if (ReferenceEquals(index, ProjectMap.Cycles)) SelectCycleMember(id);
        };
        ProjectDrawer.CycleReturnRequested += SelectCycleMember;
        ProjectDrawer.CycleEdgeRequested += (index, origin, edgeId) =>
        {
            if (!IsProjectMapActive || !ReferenceEquals(index, ProjectMap.Cycles) ||
                ProjectMap.SelectedNodeId != origin || ProjectMap.ViewGraph is not { } graph ||
                graph.Edges.FirstOrDefault(e => e.Id == edgeId) is not { } edge ||
                !index.Edges(origin).Contains(edge)) return;
            ProjectMap.SelectEdge(edge);
            ProjectDrawer.CycleReturnId = origin;
        };

        ProjectDrawer.FileOpenRequested += path => _ = OpenFileFromProjectDrawerAsync(path, forcePermanent: true);
        ProjectDrawer.DirectoryLocateInMapRequested += OnDrawerDirectoryClicked;
        ProjectDrawer.RelationClicked += row => _ = OpenRelationRowAsync(row);
        ProjectDrawer.EvidenceClicked += ev => _ = OpenEvidenceLocationAsync(ev);
        ProjectDrawer.UnresolvedClicked += u => _ = OpenUnresolvedLocationAsync(u);
        ProjectDrawer.RetryBuildRequested += () => _ = RescanProjectMapAsync();
        ProjectDrawer.CloseRequested += () => CloseProjectDrawer(restoreMapFocus: IsProjectMapActive);
    }

    partial void OnIsProjectMapActiveChanged(bool value)
    {
        RefreshCycleContext();
        if (ActiveRepoTab is not null)
        {
            ActiveRepoTab.ProjectMapState.IsProjectMapActive = value;
        }

        if (value)
        {
            EnsureProjectMapViewerAction?.Invoke();
        }
    }

    partial void OnIsProjectDrawerVisibleChanged(bool value)
    {
        if (ActiveRepoTab is not null)
        {
            ActiveRepoTab.ProjectMapState.IsProjectDrawerVisible = value;
        }

        if (value && !_suppressDrawerMutualExclusion && IsCommentsDrawerVisible)
        {
            IsCommentsDrawerVisible = false;
        }
    }

    partial void OnIsCommentsDrawerVisibleChanged(bool value)
    {
        if (value && !_suppressDrawerMutualExclusion && IsProjectDrawerVisible)
        {
            IsProjectDrawerVisible = false;
        }
    }

    [RelayCommand]
    public async Task ToggleProjectMapAsync()
    {
        if (!HasRepo) return;

        if (IsProjectMapActive)
        {
            ReturnFromProjectMapToCode();
            return;
        }

        await OpenProjectMapAsync(recordHistory: true);
    }

    [RelayCommand]
    public Task OpenProjectMapCommandAsync() => OpenProjectMapAsync(recordHistory: true);

    public async Task OpenProjectMapAsync(
        bool recordHistory = true,
        string? scopeOverride = null,
        string? selectedNodeOverride = null,
        string? selectedEdgeOverride = null,
        bool? focusChangedOverride = null,
        bool forceRebuild = false)
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;

        var state = owner.ProjectMapState;
        if (!IsProjectMapActive)
        {
            CaptureReadingPosition();
            if (recordHistory && ActiveTab is { } originTab)
            {
                PushNavigation(Location(originTab, GetCurrentEditorLine?.Invoke() ?? originTab.LineNumber));
            }

            // 进地图前记住批注抽屉开关并收起批注抽屉
            state.SavedCommentsDrawerVisible = IsCommentsDrawerVisible;
            if (IsCommentsDrawerVisible)
            {
                _suppressDrawerMutualExclusion = true;
                try
                {
                    IsCommentsDrawerVisible = false;
                }
                finally
                {
                    _suppressDrawerMutualExclusion = false;
                }
            }
        }

        if (scopeOverride is not null)
        {
            state.ScopePath = ProjectMapGraphBuilder.NormalizeGitPath(scopeOverride);
        }

        if (selectedNodeOverride is not null)
        {
            state.SelectedNodeId = selectedNodeOverride;
        }

        if (selectedEdgeOverride is not null)
        {
            state.SelectedEdgeId = selectedEdgeOverride;
        }

        if (focusChangedOverride.HasValue)
        {
            state.FocusChangedOnly = focusChangedOverride;
        }

        ProjectMap.ApplyStateFromRepo(state);
        IsProjectMapActive = true;

        // 宽屏进入地图默认展开右侧共享抽屉；窄屏等用户点击节点再弹浮层
        if (!IsProjectDrawerVisible && IsProjectDrawerOverlayMode?.Invoke() != true)
        {
            ProjectDrawer.ActiveTab = state.ActiveDrawerTab;
            IsProjectDrawerVisible = true;
        }

        if (recordHistory)
        {
            var mapTarget = ResolveMapTarget(owner);
            PushNavigation(NavigationLocation.ForProjectMap(
                owner.Session,
                mapTarget,
                new ProjectMapNavigation(ProjectMap.ScopePath, ProjectMap.SelectedNodeId, ProjectMap.SelectedEdgeId, ProjectMap.FocusChangedOnly, ProjectMap.SignalFilter, ProjectMap.IncludeAllSignals, ProjectMap.ShowCandidateLayer, ProjectMap.DiffEdgesOnly)));
        }

        await LoadProjectMapAsync(forceRebuild);
    }

    public void ReturnFromProjectMapToCode()
    {
        if (!IsProjectMapActive) return;

        if (ActiveRepoTab is { } owner)
        {
            ProjectMap.SaveStateToRepo(owner.ProjectMapState);
            owner.ProjectMapState.ActiveDrawerTab = ProjectDrawer.ActiveTab;
        }

        IsProjectMapActive = false;

        // 恢复进入地图前的批注抽屉状态
        if (ActiveRepoTab is { } current && current.ProjectMapState.SavedCommentsDrawerVisible)
        {
            _suppressDrawerMutualExclusion = true;
            try
            {
                IsProjectDrawerVisible = false;
                IsCommentsDrawerVisible = true;
            }
            finally
            {
                _suppressDrawerMutualExclusion = false;
            }
        }
    }

    public bool HandleEscapeHierarchy()
    {
        // 1. 窄屏浮层项目抽屉：先关闭浮层并把焦点归还地图原节点
        if (IsProjectDrawerVisible && IsProjectDrawerOverlayMode?.Invoke() == true)
        {
            CloseProjectDrawer(restoreMapFocus: IsProjectMapActive);
            return true;
        }

        // 2. 窄屏浮层批注抽屉
        if (IsCommentsDrawerVisible && IsProjectDrawerOverlayMode?.Invoke() == true)
        {
            IsCommentsDrawerVisible = false;
            return true;
        }

        // 3. 地图处于下钻目录时退回上一级
        if (IsProjectMapActive && ProjectMap.CanDrillUp)
        {
            ProjectMap.DrillUp();
            return true;
        }

        // 4. 返回原代码标签
        if (IsProjectMapActive && ActiveTab is not null)
        {
            ReturnFromProjectMapToCode();
            return true;
        }

        return false;
    }

    [RelayCommand]
    public async Task LocateCurrentFileInProjectTreeAsync()
    {
        if (!HasRepo || ActiveTab is null) return;

        ProjectDrawer.ActiveTab = ProjectDrawerTab.Directory;
        if (ActiveRepoTab is not null)
        {
            ActiveRepoTab.ProjectMapState.ActiveDrawerTab = ProjectDrawerTab.Directory;
        }

        IsProjectDrawerVisible = true;
        await EnsureSnapshotLoadedForDrawerAsync();
        if (ActiveTab is not null)
        {
            ProjectDrawer.LocatePath(ActiveTab.File.Path, selectDirectoryInTree: false);
        }
    }

    [RelayCommand]
    public async Task ToggleRelationsDrawerAsync()
    {
        if (!HasRepo) return;

        if (IsProjectDrawerVisible && ProjectDrawer.ActiveTab == ProjectDrawerTab.Relations)
        {
            CloseProjectDrawer(restoreMapFocus: IsProjectMapActive);
            return;
        }

        ProjectDrawer.ActiveTab = ProjectDrawerTab.Relations;
        if (ActiveRepoTab is not null)
        {
            ActiveRepoTab.ProjectMapState.ActiveDrawerTab = ProjectDrawerTab.Relations;
        }

        IsProjectDrawerVisible = true;
        await EnsureSnapshotLoadedForDrawerAsync();
        RefreshCurrentRelationsInDrawer();
    }

    public Task LoadProjectMapAsync(bool forceRebuild = false, bool preserveSignals = false) =>
        _mapBuildOp.RunAsync(ct => LoadProjectMapCoreAsync(forceRebuild, preserveSignals, ct));

    private Task RescanProjectMapAsync() =>
        _mapBuildOp.RunAsync(ct => LoadProjectMapCoreAsync(true, true, ct, manual: true));

    private async Task LoadProjectMapCoreAsync(bool forceRebuild, bool preserveSignals, CancellationToken ct, bool manual = false)
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;

        var buildId = ++_mapBuildVersion;
        var repoVersion = _repoVersion;
        var repoPath = RepoPath;
        var state = owner.ProjectMapState;
        var target = ResolveMapTarget(owner);
        var focusDir = string.IsNullOrEmpty(ProjectMap.ScopePath)
            ? (ActiveTab is not null ? ProjectMapGraphBuilder.GetParentDirectory(ActiveTab.File.Path) : null)
            : ProjectMap.ScopePath;

        var (changedFiles, reviewedFiles) = CollectCurrentReviewMetadata(target);
        ProjectDrawer.IsMapLoading = ProjectMap.IsLoading = true;
        ProjectMap.TargetTitle = target.DisplayTitle;

        try
        {
            var request = new ProjectMapBuildRequest(
                RepoPath: repoPath,
                Target: target,
                WorkingTreeGeneration: state.WorkingTreeGeneration,
                FocusDirectory: focusDir,
                ChangedFiles: changedFiles,
                ReviewedFiles: reviewedFiles,
                ForceRebuild: forceRebuild || state.IsDirty, IncludeAllSignals: state.IncludeAllSignals);

            var snapshot = await _projectMap.BuildSnapshotAsync(request, ct);
            if (ct.IsCancellationRequested || repoVersion != _repoVersion || !ReferenceEquals(ActiveRepoTab, owner))
            {
                return;
            }

            if (snapshot.Signals is { } raw)
            {
                var marks = await _storage.GetProjectMarksAsync(repoPath, ct);
                snapshot = snapshot with { Signals = await Task.Run(() => ProjectSignalProjection.WithMarks(snapshot, raw, marks), ct) };
                if (ct.IsCancellationRequested || buildId != _mapBuildVersion || !ReferenceEquals(owner,ActiveRepoTab)) return;
            }
            if (target is WorkingTreeTarget && request.WorkingTreeGeneration != state.WorkingTreeGeneration)
                return; // A newer watcher generation owns the next rebuild.
            state.IsDirty = false;
            state.TargetKey = target.TargetKey;

            // 是否自动选择焦点模式：仅当未手动切换过时按是否有变更自动决定
            var explicitFocus = state.FocusChangedOnly;
            await ProjectMap.ApplySnapshotAsync(snapshot, explicitFocus, ct);
            if (ct.IsCancellationRequested || repoVersion != _repoVersion || !ReferenceEquals(ActiveRepoTab, owner))
            {
                return;
            }

            ProjectDrawer.LoadSnapshot(snapshot, state.ExpandedDirectories, preserveSignals);
            if (manual)
            {
                ProjectMap.ReportRescan();
                ProjectDrawer.ReportRescan();
            }
            if (ProjectMap.ViewGraph is null) ProjectDrawer.ClearEdgeEvidence(null);
            if (!IsProjectMapActive && ActiveTab is not null && IsProjectDrawerVisible)
            {
                RefreshCurrentRelationsInDrawer();
            }
            else if (IsProjectMapActive && ProjectMap.ViewGraph is { } vg)
            {
                if (ProjectMap.SelectedNodeId is { } selNodeId &&
                    vg.Nodes.FirstOrDefault(n => n.Id == selNodeId) is { } selNode)
                {
                    ProjectDrawer.ShowRelations(ProjectMapGraphBuilder.GetNodeRelations(
                        snapshot, selNode, vg.Nodes, vg.Edges, ProjectMap.ShowCandidateLayer));
                }
            }
            if (preserveSignals && snapshot.Signals != null)
                await RefreshChainEvidenceAsync(snapshot, ct);
        }
        catch (OperationCanceledException)
        {
            // 被新请求替代或切仓/关仓取消
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && buildId == _mapBuildVersion && repoVersion == _repoVersion && ReferenceEquals(ActiveRepoTab, owner))
            {
                var failed = ProjectMapSnapshot.Failed(null, target, ex.Message);
                await ProjectMap.ApplySnapshotAsync(failed, state.FocusChangedOnly, CancellationToken.None);
                ProjectDrawer.LoadSnapshot(failed, state.ExpandedDirectories);
                ProjectDrawer.ClearEdgeEvidence(null);
            }
        }
        finally
        {
            if (buildId == _mapBuildVersion && repoVersion == _repoVersion && ReferenceEquals(ActiveRepoTab, owner))
            {
                ProjectDrawer.IsMapLoading = ProjectMap.IsLoading = false;
            }
        }
    }

    private static readonly StringComparison RepoPathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private async Task EnsureSnapshotLoadedForDrawerAsync()
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;
        var target = ResolveMapTarget(owner);
        var current = ProjectMap.Snapshot;
        if (current is not null &&
            current.SnapshotKey is not null &&
            string.Equals(current.SnapshotKey.RepoPath, RepoPath, RepoPathComparison) &&
            string.Equals(current.Target.TargetKey, target.TargetKey, StringComparison.Ordinal) &&
            current.Signals?.IncludeAll == owner.ProjectMapState.IncludeAllSignals &&
            current.SnapshotKey.WorkingTreeGeneration == owner.ProjectMapState.WorkingTreeGeneration &&
            !owner.ProjectMapState.IsDirty &&
            current.Coverage.Status is ProjectMapBuildStatus.Complete or ProjectMapBuildStatus.Partial)
        {
            return;
        }

        await LoadProjectMapAsync(forceRebuild: false);
    }

    private async Task SwitchProjectMapToWorkingTreeAsync()
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;
        owner.ProjectMapState.ExplicitWorkingTreeOverride = true;
        owner.ProjectMapState.FocusChangedOnly = null;
        owner.ProjectMapState.ScopePath = string.Empty;
        ProjectMap.ScopePath = string.Empty;
        await LoadProjectMapAsync(forceRebuild: true);
    }

    private void OnProjectMapScopeChangedByUser(string nextScope)
    {
        if (ActiveRepoTab is not { } owner) return;
        ProjectDrawer.ClearEdgeEvidence(null);
        owner.ProjectMapState.ScopePath = nextScope;
        ProjectMap.SaveStateToRepo(owner.ProjectMapState);
        var mapTarget = ResolveMapTarget(owner);
        PushNavigation(NavigationLocation.ForProjectMap(
            owner.Session,
            mapTarget,
            new ProjectMapNavigation(nextScope, null, null, ProjectMap.FocusChangedOnly, ProjectMap.SignalFilter,
                ProjectMap.IncludeAllSignals, ProjectMap.ShowCandidateLayer, ProjectMap.DiffEdgesOnly)));
    }

    private void OnProjectMapFilterChanged()
    {
        if (ActiveRepoTab is not { } owner) return;
        ProjectMap.SaveStateToRepo(owner.ProjectMapState);
        RefreshActiveRelationsTabIfVisible();
    }

    private void OnProjectMapViewGraphUpdated()
    {
        if (ProjectMap.IsLoading && ProjectDrawer.SignalMode) return;
        if (ProjectMap.SelectedEdgeId is { } id && ProjectMap.ViewGraph is { } graph &&
            ProjectMap.Snapshot is { } snapshot && graph.Edges.FirstOrDefault(e => e.Id == id) is { } edge)
        {
            ShowEdgeEvidenceInDrawer(edge, graph, snapshot);
        }
        else if (ProjectDrawer.EvidenceEdgeTitle.Length > 0)
        {
            ProjectDrawer.ClearEdgeEvidence(null);
        }

        // Keep the hidden Relations tab aligned with the cycle card when filters change.
        RefreshActiveRelationsTabIfVisible(refreshMapSelection: true);
    }

    private void RefreshActiveRelationsTabIfVisible(bool refreshMapSelection = false)
    {
        if (ProjectMap.Snapshot is not { } snapshot ||
            (!(refreshMapSelection && IsProjectMapActive) &&
             (!IsProjectDrawerVisible || ProjectDrawer.ActiveTab != ProjectDrawerTab.Relations)))
        {
            return;
        }

        if (IsProjectMapActive)
        {
            if (ProjectMap.ViewGraph is { } vg &&
                ProjectMap.SelectedNodeId is { } nodeId &&
                vg.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal)) is { } selectedNode)
            {
                var relations = ProjectMapGraphBuilder.GetNodeRelations(
                    snapshot, selectedNode, vg.Nodes, vg.Edges, ProjectMap.ShowCandidateLayer);
                ProjectDrawer.ShowRelations(relations);
            }
        }
        else if (ActiveTab is not null)
        {
            RefreshCurrentRelationsInDrawer();
        }
    }

    private void OnProjectMapNodeSelected(ProjectMapNode node, bool syncDirectoryTree)
    {
        if (ActiveRepoTab is not { } owner || ProjectMap.Snapshot is not { } snapshot) return;
        ProjectMap.SaveStateToRepo(owner.ProjectMapState);
        var onEvidenceTab = ProjectDrawer.ActiveTab == ProjectDrawerTab.Evidence;
        var refreshSignals = onEvidenceTab || ProjectDrawer.SignalMode;
        ProjectDrawer.ClearEdgeEvidence(null);

        if (ProjectMap.ViewGraph is { } vg)
        {
            var relations = ProjectMapGraphBuilder.GetNodeRelations(
                snapshot, node, vg.Nodes, vg.Edges, ProjectMap.ShowCandidateLayer);
            ProjectDrawer.ShowRelations(relations);
        }

        // 仅在地图画布/列表点选节点时反向定位目录树；从目录抽屉点选文件夹时不强行重新展开
        if (syncDirectoryTree && !string.IsNullOrEmpty(node.Path))
        {
            ProjectDrawer.LocatePath(node.Path, selectDirectoryInTree: node.Kind != ProjectMapNodeKind.File);
        }

        // 若当前在证据页或节点线索模式，自动刷新为新选中节点的审查线索（保留上一条边书签 LastEdge）
        if (refreshSignals)
        {
            ProjectDrawer.ShowSignals(
                ProjectMap.Present(new(node.Kind, node.Path)),
                SignalKind.All,
                activateEvidenceTab: onEvidenceTab);
        }

        owner.ProjectMapState.ActiveDrawerTab = ProjectDrawer.ActiveTab;
        if (!IsProjectDrawerVisible)
        {
            IsProjectDrawerVisible = true;
        }
    }

    private void OnProjectMapNodeActivated(ProjectMapNode node)
    {
        if (node.Kind == ProjectMapNodeKind.File)
        {
            _ = OpenFileFromProjectDrawerAsync(node.Path, forcePermanent: true);
            return;
        }

        if (!string.IsNullOrEmpty(node.Path))
        {
            ProjectMap.NavigateToScope(node.Path);
        }
    }

    private void OnProjectMapEdgeSelected(DependencyEdge edge)
    {
        if (ActiveRepoTab is not { } owner ||
            ProjectMap.Snapshot is not { } snapshot ||
            ProjectMap.ViewGraph is not { } vg)
        {
            return;
        }

        ProjectMap.SaveStateToRepo(owner.ProjectMapState);
        ShowEdgeEvidenceInDrawer(edge, vg, snapshot);
        ProjectDrawer.ActiveTab = ProjectDrawerTab.Evidence;
        owner.ProjectMapState.ActiveDrawerTab = ProjectDrawerTab.Evidence;
        if (!IsProjectDrawerVisible)
        {
            IsProjectDrawerVisible = true;
        }
    }

    private void ShowEdgeEvidenceInDrawer(DependencyEdge edge, ProjectMapViewGraph vg, ProjectMapSnapshot snapshot)
    {
        var srcName = vg.Nodes.FirstOrDefault(n => n.Id == edge.SourceNodeId)?.DisplayName ?? edge.SourceNodeId;
        var dstName = vg.Nodes.FirstOrDefault(n => n.Id == edge.TargetNodeId)?.DisplayName ?? edge.TargetNodeId;
        ProjectDrawer.ShowEdgeEvidence(edge, srcName, dstName, snapshot);
    }

    private void OnDrawerDirectoryClicked(string dirPath)
    {
        if (!IsProjectMapActive || ProjectMap.ViewGraph is null) return;
        var matchingNode = ProjectMap.ViewGraph.Nodes.FirstOrDefault(n =>
            string.Equals(n.Path, dirPath, StringComparison.Ordinal));
        if (matchingNode is not null)
        {
            ProjectMap.SelectNode(matchingNode, syncDirectoryTree: false);
        }
    }

    private async Task OpenFileFromProjectDrawerAsync(string filePath, bool forcePermanent)
    {
        if (!HasRepo || ActiveRepoTab is not { } owner || string.IsNullOrWhiteSpace(filePath)) return;

        var norm = ProjectMapGraphBuilder.NormalizeGitPath(filePath);
        var snapshot = ProjectMap.Snapshot;
        var target = snapshot?.Target ?? ResolveMapTarget(owner);

        if (IsProjectMapActive)
        {
            ProjectMap.SaveStateToRepo(owner.ProjectMapState);
            PushNavigation(NavigationLocation.ForProjectMap(
                owner.Session,
                target,
                new ProjectMapNavigation(ProjectMap.ScopePath, ProjectMap.SelectedNodeId, ProjectMap.SelectedEdgeId, ProjectMap.FocusChangedOnly, ProjectMap.SignalFilter, ProjectMap.IncludeAllSignals, ProjectMap.ShowCandidateLayer, ProjectMap.DiffEdgesOnly)));
        }

        // 变更文件开 Diff，未改文件开同快照源码（不自动改动已审状态）
        if (snapshot is not null && snapshot.ChangedFiles.TryGetValue(norm, out var changed))
        {
            var effectiveTarget = target is WorkingTreeTarget
                ? new WorkingTreeTarget(changed.IsStaged)
                : target;
            await OpenFileAsync(effectiveTarget, changed, CodeViewMode.Diff, side: DiffSide.Right,
                asPreview: !forcePermanent && Settings.UsePreviewTabs, preserveView: false);
            return;
        }

        var unchanged = new FileChangeItem(norm, null, FileChangeStatus.Unchanged, target is WorkingTreeTarget { StagedOnly: true });
        await OpenFileAsync(target, unchanged, CodeViewMode.Source, side: DiffSide.Right,
            asPreview: !forcePermanent && Settings.UsePreviewTabs, preserveView: false);
    }

    private async Task OpenRelationRowAsync(ProjectRelationRowViewModel row)
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;

        // 地图态点击模块关系：若该模块在当前画布中，高亮并选中该节点；否则打开其清单/文件
        if (IsProjectMapActive && ProjectMap.ViewGraph is { } vg &&
            vg.Nodes.FirstOrDefault(n => string.Equals(n.Id, row.Model.TargetModuleId, StringComparison.Ordinal)) is { } node &&
            string.Equals(node.Path, row.PathText, StringComparison.Ordinal))
        {
            ProjectMap.SelectNode(node);
            return;
        }

        // 代码页一跳关系点击：默认保留当前文件并新开常驻标签（forcePermanent: true）
        if (!IsProjectMapActive && ActiveTab is { } origin)
        {
            PinTab(origin);
            PushNavigation(Location(origin, GetCurrentEditorLine?.Invoke() ?? origin.LineNumber));
        }

        var path = row.PathText;
        if (string.IsNullOrEmpty(path)) return;

        var snapshot = ProjectMap.Snapshot;
        var target = snapshot?.Target ?? ResolveMapTarget(owner);
        var isExistingFile = snapshot?.AllFiles.Any(f => !f.IsDeleted && string.Equals(
            ProjectMapGraphBuilder.NormalizeGitPath(f.Path), path, StringComparison.Ordinal)) == true;

        if (!isExistingFile && snapshot is not null)
        {
            // 若路径是目录，优先切到清单文件或在目录树中展开
            var mod = snapshot.Modules.FirstOrDefault(m => string.Equals(m.Id, row.Model.TargetModuleId, StringComparison.Ordinal));
            if (mod?.ManifestPath is { Length: > 0 } manifest)
            {
                path = manifest;
            }
            else
            {
                ProjectDrawer.ActiveTab = ProjectDrawerTab.Directory;
                ProjectDrawer.LocatePath(path, selectDirectoryInTree: true);
                return;
            }
        }

        await OpenFileFromProjectDrawerAsync(path, forcePermanent: true);
    }

    private Task OpenEvidenceLocationAsync(DependencyEvidence ev) => OpenSignalLocationAsync(ev.SourceFile, ev.LineNumber, ev.Side);

    private async Task OpenSignalLocationAsync(string sourceFile, int lineNumber, DiffSide side)
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;

        var snapshot = ProjectMap.Snapshot;
        if (snapshot?.SnapshotKey is not { } key || owner.ProjectMapState.IsDirty || ProjectMap.IsLoading ||
            !string.Equals(key.RepoPath, RepoPath, RepoPathComparison) ||
            key.HeadKind is ProjectMapSnapshotSideKind.WorkingDisk or ProjectMapSnapshotSideKind.Index &&
            key.WorkingTreeGeneration != owner.ProjectMapState.WorkingTreeGeneration)
        {
            ProjectDrawer.SetSignalCoverageStale();
            return;
        }
        var target = ProjectEvidenceNavigation.Resolve(key);
        if (IsProjectMapActive)
        {
            ProjectMap.SaveStateToRepo(owner.ProjectMapState);
            PushNavigation(NavigationLocation.ForProjectMap(
                owner.Session,
                target,
                new ProjectMapNavigation(ProjectMap.ScopePath, ProjectMap.SelectedNodeId, ProjectMap.SelectedEdgeId, ProjectMap.FocusChangedOnly, ProjectMap.SignalFilter, ProjectMap.IncludeAllSignals, ProjectMap.ShowCandidateLayer, ProjectMap.DiffEdgesOnly)));
        }
        else if (ActiveTab is { } origin)
        {
            PushNavigation(Location(origin, GetCurrentEditorLine?.Invoke() ?? origin.LineNumber));
        }

        var path = ProjectMapGraphBuilder.NormalizeGitPath(sourceFile);
        FileChangeItem file;
        if (snapshot is not null && snapshot.ChangedFiles.TryGetValue(path, out var changed))
        {
            file = changed;
        }
        else if (snapshot is not null &&
                 snapshot.ChangedFiles.Values.FirstOrDefault(f =>
                     !string.IsNullOrEmpty(f.OldPath) &&
                     string.Equals(ProjectMapGraphBuilder.NormalizeGitPath(f.OldPath), path, StringComparison.Ordinal)) is { } renamed)
        {
            file = renamed;
        }
        else
        {
            file = new FileChangeItem(path, null, FileChangeStatus.Unchanged, target is WorkingTreeTarget { StagedOnly: true });
        }

        // 直达对应快照与版本侧（Left=旧侧/移除边，Right=新侧）的精确源码行
        file = file with { IsStaged = target is WorkingTreeTarget { StagedOnly: true } };
        await OpenFileAsync(target, file, CodeViewMode.Source, lineNumber, side, asPreview: false, preserveView: false);
    }

    private Task OpenUnresolvedLocationAsync(UnresolvedReference item) =>
        OpenSignalLocationAsync(item.SourceFile, item.LineNumber, item.Side);

    private void CloseProjectDrawer(bool restoreMapFocus)
    {
        IsProjectDrawerVisible = false;
        if (restoreMapFocus && IsProjectMapActive)
        {
            FocusProjectMapNodeAction?.Invoke();
        }
    }

    private void RefreshCurrentRelationsInDrawer()
    {
        if (ProjectMap.Snapshot is not { } snapshot || ActiveTab is null) return;
        var summary = ProjectMapGraphBuilder.GetFileRelations(snapshot, ActiveTab.File.Path, ProjectMap.ShowCandidateLayer);
        ProjectDrawer.ShowRelations(summary);
    }

    private ReviewTarget ResolveMapTarget(RepoTabViewModel owner)
    {
        if (owner.ProjectMapState.ExplicitWorkingTreeOverride)
        {
            return ResolveWorkingTreeMapTarget();
        }

        if (Mode == SidebarMode.WorkingTree)
        {
            return ResolveWorkingTreeMapTarget();
        }

        if (Mode == SidebarMode.HistoryLog)
        {
            return GetCurrentHistoryTarget() ?? ResolveWorkingTreeMapTarget();
        }

        if (Mode == SidebarMode.BranchCompare)
        {
            return ComparisonResult
                ?? (_branchesLoaded && CompareBaseBranch is not null && CompareTargetBranch is not null
                    ? new BranchCompareTarget(CompareBaseBranch.Name, CompareTargetBranch.Name, CompareThreeDot)
                    : new BranchCompareTarget("HEAD", "HEAD", CompareThreeDot));
        }

        if (Mode == SidebarMode.Stash)
        {
            return SelectedStash?.Target ?? new StashTarget("stash@{0}");
        }

        return ResolveWorkingTreeMapTarget();
    }

    private ReviewTarget ResolveWorkingTreeMapTarget()
    {
        // 若当前活动代码标签处于已暂存视图，或仅存在已暂存变更而无未暂存变更，对工作区已暂存建图；否则对未暂存工作区建图
        if (ActiveTab is { Target: WorkingTreeTarget { StagedOnly: true } })
        {
            return new WorkingTreeTarget(StagedOnly: true);
        }

        if (UnstagedFiles.Count == 0 && StagedFiles.Count > 0)
        {
            return new WorkingTreeTarget(StagedOnly: true);
        }

        return new WorkingTreeTarget(StagedOnly: false);
    }

    private (IReadOnlyList<FileChangeItem>? ChangedFiles, IReadOnlyDictionary<string, bool> ReviewedFiles)
        CollectCurrentReviewMetadata(ReviewTarget target)
    {
        var reviewed = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (target is WorkingTreeTarget wt)
        {
            var list = wt.StagedOnly ? StagedFiles : UnstagedFiles;
            var changed = new List<FileChangeItem>(list.Count);
            foreach (var item in list)
            {
                changed.Add(item.Model);
                reviewed[ProjectMapGraphBuilder.NormalizeGitPath(item.Path)] = item.IsReviewed;
            }

            return (changed, reviewed);
        }

        var reviewItems = ReviewFiles(target).ToArray();
        if (reviewItems.Length > 0)
        {
            var changed = new List<FileChangeItem>(reviewItems.Length);
            foreach (var item in reviewItems)
            {
                changed.Add(item.Model);
                reviewed[ProjectMapGraphBuilder.NormalizeGitPath(item.Path)] = item.IsReviewed;
            }

            return (changed, reviewed);
        }

        return (null, reviewed);
    }

    private void MarkProjectMapDirtyForWatcher()
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;
        owner.ProjectMapState.WorkingTreeGeneration++;
        owner.ProjectMapState.IsDirty = true;
        ClearCompactSignals();
        _projectMap.InvalidateWorkingTree(RepoPath);

        if (!IsProjectMapActive && !IsProjectDrawerVisible) return;

        // 活跃视图防抖复核（避免文件事件风暴频繁重建）
        _ = _mapWatcherDebounce.RunAsync(async ct =>
        {
            await Task.Delay(400, ct);
            if (ct.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (!ct.IsCancellationRequested && HasRepo && ReferenceEquals(ActiveRepoTab, owner) &&
                    (IsProjectMapActive || IsProjectDrawerVisible))
                {
                    await LoadProjectMapAsync(forceRebuild: true);
                }
            });
        });
    }

    private void InvalidateAndRefreshProjectMapAfterGitAction(string repoPath)
    {
        _projectMap.InvalidateWorkingTree(repoPath);
        foreach (var tab in RepoTabs)
        {
            if (string.Equals(tab.RepoPath, repoPath, StringComparison.OrdinalIgnoreCase))
            {
                tab.ProjectMapState.WorkingTreeGeneration++;
                tab.ProjectMapState.IsDirty = true;
                if (ReferenceEquals(tab, ActiveRepoTab)) ClearCompactSignals();
            }
        }

        if (HasRepo && string.Equals(RepoPath, repoPath, StringComparison.OrdinalIgnoreCase) &&
            (IsProjectMapActive || IsProjectDrawerVisible))
        {
            _ = LoadProjectMapAsync(forceRebuild: true);
        }
    }

    private void SaveProjectMapRepoState()
    {
        if (ActiveRepoTab is not { } owner || !HasRepo) return;
        var state = owner.ProjectMapState;
        state.IsProjectMapActive = IsProjectMapActive;
        state.IsProjectDrawerVisible = IsProjectDrawerVisible;
        state.ActiveDrawerTab = ProjectDrawer.ActiveTab;
        ProjectMap.SaveStateToRepo(state);
    }

    private void RestoreProjectMapRepoState(RepoTabViewModel tab)
    {
        _mapBuildOp.Cancel();
        _mapWatcherDebounce.Cancel();
        var state = tab.ProjectMapState;
        ProjectMap.Clear();
        ProjectDrawer.Clear();
        ProjectMap.ApplyStateFromRepo(state);
        ProjectDrawer.ActiveTab = state.ActiveDrawerTab;

        _suppressDrawerMutualExclusion = true;
        try
        {
            IsProjectMapActive = state.IsProjectMapActive;
            IsProjectDrawerVisible = state.IsProjectDrawerVisible;
        }
        finally
        {
            _suppressDrawerMutualExclusion = false;
        }

        if (IsProjectMapActive || IsProjectDrawerVisible)
        {
            _ = LoadProjectMapAsync(forceRebuild: false);
        }
    }

    private void ResetProjectMapStateOnNoRepo()
    {
        _mapBuildOp.Cancel();
        _mapWatcherDebounce.Cancel();
        _projectMap.ClearActiveSnapshot();
        IsProjectMapActive = false;
        IsProjectDrawerVisible = false;
        ProjectMap.Clear();
        ProjectDrawer.Clear();
    }

    private void OnSidebarModeChangedForProjectMap()
    {
        if (ActiveRepoTab is not { } owner) return;
        owner.ProjectMapState.ExplicitWorkingTreeOverride = false;
        RefreshCompactSignals();
        if (IsProjectMapActive)
        {
            _ = LoadProjectMapAsync(forceRebuild: false);
        }
    }

    private void NotifyActiveTabChangedForProjectDrawer()
    {
        if (!IsProjectMapActive && IsProjectDrawerVisible && ActiveTab is not null)
        {
            if (ProjectDrawer.ActiveTab == ProjectDrawerTab.Relations)
            {
                RefreshCurrentRelationsInDrawer();
            }
            else if (ProjectDrawer.ActiveTab == ProjectDrawerTab.Directory)
            {
                ProjectDrawer.LocatePath(ActiveTab.File.Path, selectDirectoryInTree: false);
            }
        }
    }

    private Task SyncProjectMapReviewStateAsync()
    {
        if (!HasRepo || (!IsProjectMapActive && !IsProjectDrawerVisible))
        {
            return Task.CompletedTask;
        }

        return LoadProjectMapAsync(forceRebuild: false);
    }

    private void SelectCycleMember(string id)
    {
        if (!IsProjectMapActive || ProjectMap.Cycles?.IsInCycle(id) != true ||
            ProjectMap.ViewGraph?.Nodes.FirstOrDefault(n => n.Id == id) is not { } node) return;
        ProjectDrawer.ActiveTab = ProjectDrawerTab.Relations;
        ProjectMap.SelectNode(node);
    }

    private void RefreshCycleContext()
    {
        var selected = IsProjectMapActive && ProjectMap.SelectedNodeId is { } id
            ? ProjectMap.ViewGraph?.Nodes.FirstOrDefault(n => n.Id == id) : null;
        ProjectDrawer.SetCycle(ProjectMap.Cycles, selected);
    }
}
