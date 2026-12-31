using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly SemaphoreSlim _markWriter = new(1,1);

    private void InitializeSignals()
    {
        ProjectMap.SignalSnapshotChanged += () =>
        {
            _signalFiles.Clear();
            if (!ProjectMap.IsLoading && ProjectMap.Snapshot is { Signals: { } index } snapshot)
            {
                foreach (var file in snapshot.AllFiles)
                {
                    if (file.IsDeleted || file.IsConflicted) continue;
                    var path = ProjectMapGraphBuilder.NormalizeGitPath(file.Path);
                    var facts = index.Get(new SignalSubject(ProjectMapNodeKind.File, path));
                    if (facts.Icons != SignalKind.All) _signalFiles[path] = facts;
                }
            }
            RefreshCompactSignals();
        };
        ProjectMap.ChainRequested += async subject =>
        {
            if (ProjectMap.Snapshot is not { } snapshot) return;
            var candidates = ProjectMap.ShowCandidateLayer;
            var rows = await Task.Run(() => ProjectSignalGraph.ChainEvidence(snapshot,subject,candidates));
            if (!ReferenceEquals(snapshot,ProjectMap.Snapshot) || candidates != ProjectMap.ShowCandidateLayer) return;
            IsProjectDrawerVisible = true;
            ProjectDrawer.ShowChain(subject,rows);
        };
        ProjectDrawer.RestoreEdge = id =>
        {
            if (ProjectMap.ViewGraph?.Edges.FirstOrDefault(e => e.Id == id) is { } edge) ProjectMap.SelectEdge(edge);
            else ProjectDrawer.SetSignalCoverageStale();
        };
        ProjectDrawer.ShowSelected = ShowSelectedSignals;
        ProjectDrawer.Present = ProjectMap.Present;
        ProjectMap.ScopeOptionsChanged += () => _ = LoadProjectMapAsync();
        ProjectMap.ShowSignals += (s,k) =>
        {
            if (ProjectMap.ViewGraph?.Nodes.FirstOrDefault(n => n.Kind == s.Kind && n.Path == s.Path) is { } node)
                ProjectMap.SelectNode(node);
            IsProjectDrawerVisible = true;
            ProjectDrawer.ShowSignals(ProjectMap.Present(s),k);
        };
        ProjectDrawer.SignalJump += e => _ = OpenSignalLocationAsync(e.Path,e.Line,DiffSide.Right);
        ProjectMap.MarkRequested += async (subject,action) =>
        {
            var repo = RepoPath;
            var owner = ActiveRepoTab;
            await _markWriter.WaitAsync();
            try
            {
                await _storage.UpdateProjectMarkAsync(repo,subject,action);
                if (!ReferenceEquals(owner,ActiveRepoTab) || owner == null) return;
                // Re-project marks from the raw index without invalidating dependency or syntax caches.
                if (_projectMap.ActiveSnapshot is { Signals: { } raw } source &&
                    ProjectMap.Snapshot?.SnapshotKey == source.SnapshotKey && !owner.ProjectMapState.IsDirty &&
                    source.Signals.IncludeAll == ProjectMap.IncludeAllSignals)
                {
                    var marks = await _storage.GetProjectMarksAsync(repo);
                    var projected = await Task.Run(() => ProjectSignalProjection.WithMarks(source,raw,marks));
                    if (!ReferenceEquals(owner,ActiveRepoTab)) return;
                    if (ReferenceEquals(source,_projectMap.ActiveSnapshot) && !ProjectMap.IsLoading)
                    {
                        var updated = source with { Signals = projected };
                        await ProjectMap.ApplySnapshotAsync(updated,ProjectMap.FocusChangedOnly);
                        if (ReferenceEquals(updated,ProjectMap.Snapshot) && ReferenceEquals(owner,ActiveRepoTab))
                        {
                            ProjectDrawer.LoadSnapshot(updated, owner.ProjectMapState.ExpandedDirectories, preserveSignals: true);
                            await RefreshChainEvidenceAsync(updated, CancellationToken.None);
                        }
                        return;
                    }
                }
                await LoadProjectMapAsync(preserveSignals: true);
            }
            catch (Exception)
            {
                if (ReferenceEquals(owner,ActiveRepoTab)) ProjectDrawer.SetSignalCoverageError();
            }
            finally { _markWriter.Release(); }
        };
    }

    [RelayCommand]
    private void ShowSelectedSignals()
    {
        if (IsProjectMapActive && ProjectMap.ViewGraph?.Nodes.FirstOrDefault(n => n.Id == ProjectMap.SelectedNodeId) is { } node)
            ProjectMap.Present(new(node.Kind,node.Path)).Show();
        else if (ActiveTab is { } tab)
            ProjectMap.Present(new(ProjectMapNodeKind.File,tab.File.Path)).Show();
    }

    // Only decorated rows are retained, and only until the next invalidation.
    private readonly List<FileChangeItemViewModel> _signalRows = [];
    private HashSet<CodeTabViewModel> _signalTabs = [];
    private readonly Dictionary<string, SignalPresentation> _compact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NodeSignals> _signalFiles = new(StringComparer.Ordinal);
    private int _signalGeneration;

    private void ClearCompactSignals()
    {
        _signalGeneration++;
        foreach (var row in _signalRows) row.CompactSignals = null;
        foreach (var tab in _signalTabs) tab.CompactSignals = null;
        _signalRows.Clear();
        _signalTabs.Clear();
        _compact.Clear();
    }

    private ProjectMapSnapshot? CurrentSignalSnapshot()
    {
        if (!HasRepo || ActiveRepoTab is not { } owner || ProjectMap.IsLoading ||
            ProjectMap.Snapshot is not { SnapshotKey: { } key, Signals: not null } snapshot ||
            !string.Equals(key.RepoPath, RepoPath, RepoPathComparison) ||
            !string.Equals(owner.RepoPath, RepoPath, RepoPathComparison) ||
            key.TargetKey != snapshot.Target.TargetKey || key.TargetKey != ResolveMapTarget(owner).TargetKey ||
            key.TargetKey != owner.ProjectMapState.TargetKey ||
            snapshot.Signals.IncludeAll != owner.ProjectMapState.IncludeAllSignals ||
            !owner.ProjectMapState.ExplicitWorkingTreeOverride && Mode != SidebarMode.WorkingTree &&
                snapshot.Target is WorkingTreeTarget ||
            snapshot.Target is WorkingTreeTarget && (owner.ProjectMapState.IsDirty ||
                key.WorkingTreeGeneration != owner.ProjectMapState.WorkingTreeGeneration)) return null;
        return snapshot;
    }

    private void RefreshCompactSignals()
    {
        ClearCompactSignals();
        if (CurrentSignalSnapshot() is not { } snapshot) return;
        IEnumerable<FileChangeItemViewModel> rows = snapshot.Target switch
        {
            WorkingTreeTarget { StagedOnly: true } => StagedFiles,
            WorkingTreeTarget => UnstagedFiles,
            SingleCommitTarget or CommitRangeTarget when GetCurrentHistoryTarget()?.TargetKey == snapshot.Target.TargetKey => CommitFiles,
            BranchCompareTarget when ComparisonResult?.TargetKey == snapshot.Target.TargetKey => CompareFiles,
            StashTarget when SelectedStash?.Target.TargetKey == snapshot.Target.TargetKey => StashFiles,
            _ => []
        };
        foreach (var row in rows)
        {
            if (LookupCompact(row.Model) is not { } presentation) continue;
            row.CompactSignals = presentation;
            _signalRows.Add(row);
        }
        RefreshCompactTabs();
    }

    private SignalPresentation? LookupCompact(FileChangeItem file)
    {
        if (file.Status is FileChangeStatus.Deleted or FileChangeStatus.Conflicted) return null;
        var path = ProjectMapGraphBuilder.NormalizeGitPath(file.Path);
        if (!_signalFiles.TryGetValue(path, out var facts)) return null;
        if (_compact.TryGetValue(path, out var existing)) return existing;
        var generation = _signalGeneration;
        return _compact[path] = new SignalPresentation(new(ProjectMapNodeKind.File, path), facts, (s, kind) =>
        {
            if (generation == _signalGeneration && CurrentSignalSnapshot() != null)
                ProjectMap.Present(s).Show(kind);
        }, static (_, _) => { }, compact: true);
    }

    private void RefreshCompactTabs()
    {
        if (CurrentSignalSnapshot() is not { } snapshot)
        {
            ClearCompactSignals();
            return;
        }
        if (_signalFiles.Count == 0) return;
        var active = new HashSet<CodeTabViewModel>();
        foreach (var tab in OpenTabs)
        {
            if (tab.Target.TargetKey != snapshot.Target.TargetKey || LookupCompact(tab.File) is not { } badge) continue;
            tab.CompactSignals = badge;
            active.Add(tab);
        }
        foreach (var old in _signalTabs)
            if (!active.Contains(old)) old.CompactSignals = null;
        _signalTabs = active;
    }

    private async Task RefreshChainEvidenceAsync(ProjectMapSnapshot snapshot, CancellationToken ct)
    {
        if (!ProjectDrawer.TryGetChainSubject(out var subject)) return;
        var owner = ActiveRepoTab;
        var candidates = ProjectMap.ShowCandidateLayer;
        var rows = await Task.Run(() => ProjectSignalGraph.ChainEvidence(snapshot, subject, candidates), ct);
        if (!ct.IsCancellationRequested && ReferenceEquals(snapshot, ProjectMap.Snapshot) &&
            ReferenceEquals(owner, ActiveRepoTab) && candidates == ProjectMap.ShowCandidateLayer &&
            ProjectDrawer.TryGetChainSubject(out var current) && current == subject)
        {
            ProjectDrawer.ShowChain(subject, rows, activateEvidenceTab: false, preserveOffset: true);
        }
    }
}
