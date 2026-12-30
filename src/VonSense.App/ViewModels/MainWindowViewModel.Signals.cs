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
                            if (ProjectDrawer.TryGetChainSubject(out var chainSubject))
                            {
                                var candidates = ProjectMap.ShowCandidateLayer;
                                var rows = await Task.Run(() => ProjectSignalGraph.ChainEvidence(updated, chainSubject, candidates));
                                if (ReferenceEquals(updated, ProjectMap.Snapshot) && ReferenceEquals(owner, ActiveRepoTab) &&
                                    ProjectDrawer.TryGetChainSubject(out var stillSubject) && stillSubject == chainSubject)
                                {
                                    ProjectDrawer.ShowChain(chainSubject, rows, activateEvidenceTab: false);
                                }
                            }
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
}
