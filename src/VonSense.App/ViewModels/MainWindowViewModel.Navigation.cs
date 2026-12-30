using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public Func<CodeViewMode, ReadingViewportAnchor?>? CaptureViewport { get; set; }
    public Func<CodeViewMode, ReadingViewportAnchor, CancellationToken, Task>? RestoreViewportAsync { get; set; }
    private (CodeTabViewModel Tab, NavigationLocation Location)? _rendered;
    private readonly LatestOperation _navigationLookup = new();

    private NavigationLocation Location(CodeTabViewModel tab, int? line = null) =>
        NavigationLocation.ForFile(ActiveRepoTab!.Session, tab.Target, tab.File, tab.ViewMode,
            line, tab.Side, tab.ViewMode == CodeViewMode.Blame ? tab.Blame : null);

    private void CaptureReadingPosition()
    {
        // ActiveTab 可能已切到下一项，控件仍显示旧文档。只写回真正渲染完成的那一项。
        if (_rendered is not { } rendered) return;
        _rendered = null;
        var (tab, location) = rendered;
        if (CaptureViewport?.Invoke(location.ViewMode) is { } viewport)
        {
            tab.SaveViewport(location, viewport);
            tab.LineNumber = viewport.FirstLine;
        }
    }

    private void RefreshTabSubtitles()
    {
        RefreshCompactTabs();
        var subtitles = TabNavigationHelper.Subtitles(OpenTabs.Select(t => (t.File.Path, t.Target)).ToArray());
        for (var i = 0; i < OpenTabs.Count; i++) OpenTabs[i].Subtitle = subtitles[i];
    }

    public Task OpenChangeAsync(ReviewTarget target, FileChangeItem file) =>
        OpenFileAsync(target, file, CodeViewMode.Diff, side: DiffSide.Right, preserveView: false);

    private CodeTabViewModel PrepareTab(NavigationLocation location, bool preview)
    {
        var existing = OpenTabs.FirstOrDefault(t => TabNavigationHelper.Matches(t.Target, t.File, location));
        var file = TabNavigationHelper.ResolveFile(location, existing?.File);
        var target = location.Target;
        if (target is StashTarget)
            target = Stashes.FirstOrDefault(s => s.Target.TargetKey == target.TargetKey)?.Target ?? existing?.Target ?? target;

        if (existing is not null)
        {
            existing.Target = target;
            existing.File = file;
            if (!TabNavigationHelper.UsePreview(preview, false, existing.IsPreview)) PinTab(existing);
            return existing;
        }

        var tab = new CodeTabViewModel(target, file, location.ViewMode, location.LineNumber ?? 1,
            location.Side, preview);
        if (preview && OpenTabs.FirstOrDefault(t => t.IsPreview) is { } old)
        {
            // 复用槽位而不改写旧对象，旧请求的文件身份和阅读位置不会泄漏给新文件。
            ActiveRepoTab!.RecentTabs.Remove(old);
            OpenTabs[OpenTabs.IndexOf(old)] = tab;
        }
        else OpenTabs.Add(tab);
        return tab;
    }

    private Task OpenLocationsAsync(IReadOnlyList<NavigationLocation> locations, bool preview,
        bool preserveView, bool replay = false)
    {
        if (ActiveRepoTab is not { } owner || locations.Count == 0 ||
            locations.Any(l => l.RepositorySession != owner.Session)) return Task.CompletedTask;

        CaptureReadingPosition();
        if (!preview && !replay && ActiveTab is { IsPreview: true } origin) PinTab(origin);
        for (var i = 0; i < locations.Count - 1; i++)
        {
            var background = PrepareTab(locations[i], false);
            owner.RecentTabs.Activate(background);
        }
        var destination = locations[^1];
        var tab = PrepareTab(destination, preview && locations.Count == 1);
        if (!preserveView || destination.LineNumber is > 0)
        {
            tab.ViewMode = destination.ViewMode;
            tab.Side = destination.Side;
            if (tab.ViewMode == CodeViewMode.Blame) tab.Blame = destination.Blame;
        }
        RefreshTabSubtitles();
        if (IsProjectMapActive) ReturnFromProjectMapToCode();
        return ActivateTabAsync(tab, destination.LineNumber, recordHistory: !replay);
    }

    private Task ActivateTabAsync(CodeTabViewModel tab, int? explicitLine = null,
        bool recordHistory = false, bool cycling = false)
    {
        if (ActiveRepoTab is null || !OpenTabs.Contains(tab)) return Task.CompletedTask;
        if (IsProjectMapActive) ReturnFromProjectMapToCode();
        CaptureReadingPosition();
        SetActiveCodeTab(tab);
        return LoadActivatedTabAsync(tab, explicitLine, recordHistory, cycling);
    }

    // 统一处理切换、同一标签切模式和关闭最后一项，避免依赖属性值变化才取消旧请求。
    private void SetActiveCodeTab(CodeTabViewModel? tab)
    {
        ++_viewVersion;
        CancelViewOperations();
        _rendered = null;
        if (tab is null || tab != ActiveTab) ResetBlameTrailState();
        var previous = ActiveTab?.Target.TargetKey;
        ActiveTab = tab;
        if (previous != tab?.Target.TargetKey && ProjectMap.Snapshot != null)
            RefreshCompactSignals();
        else RefreshCompactTabs();
    }

    private Task LoadActivatedTabAsync(CodeTabViewModel tab, int? explicitLine = null,
        bool recordHistory = false, bool cycling = false)
    {
        CurrentViewMode = tab.ViewMode;
        ActiveRepoTab!.RecentTabs.Activate(tab, cycling);
        if (explicitLine is > 0) tab.LineNumber = explicitLine.Value;
        var blame = tab.ViewMode == CodeViewMode.Blame ? tab.Blame : null;
        _blameTrail = blame is null ? [] : [.. blame.Trail];
        _overrideBlameRevision = blame?.Revision;
        _overrideBlameFilePath = blame?.Path;
        if (recordHistory) PushNavigation(Location(tab, explicitLine ?? tab.LineNumber));
        return LoadActiveTabContentAsync(explicitLine);
    }

    public Task CycleRecentTabAsync(bool reverse) =>
        ActiveRepoTab?.RecentTabs.Next(ActiveTab, reverse) is { } next
            ? ActivateTabAsync(next, cycling: true) : Task.CompletedTask;

    public void EndTabCycle() => ActiveRepoTab?.RecentTabs.EndCycle();

    public Task CycleTabAsync(bool reverse)
    {
        if (ActiveTab is null || OpenTabs.Count < 2) return Task.CompletedTask;
        var index = OpenTabs.IndexOf(ActiveTab);
        return ActivateTabAsync(OpenTabs[(index + (reverse ? -1 : 1) + OpenTabs.Count) % OpenTabs.Count]);
    }

    private ReviewTarget? CurrentChangeTarget(bool staged = false) => Mode switch
    {
        SidebarMode.WorkingTree => new WorkingTreeTarget(staged),
        SidebarMode.HistoryLog => GetCurrentHistoryTarget(),
        SidebarMode.BranchCompare => ComparisonResult,
        SidebarMode.Stash => SelectedStash?.Target,
        _ => null
    };

    public Task ReopenSelectedChangeAsync(FileChangeItemViewModel item)
    {
        var target = CurrentChangeTarget(item.IsStaged);
        if (target is null) return Task.CompletedTask;
        // 新选中一行时 SelectionChanged 已开始加载，随后到达的点击不重复发起请求。
        if (ActiveTab is { ViewMode: CodeViewMode.Diff, Side: DiffSide.Right, IsPreview: false } tab &&
            tab.Target.TargetKey == target.TargetKey && tab.File.Path == item.Path) return Task.CompletedTask;
        return ReviewFiles(target).Contains(item) ? OpenChangeAsync(target, item.Model) : Task.CompletedTask;
    }

    public Task NextUnreviewedAsync()
    {
        var target = CurrentChangeTarget();
        if (target is null) return Task.CompletedTask;
        var items = target is WorkingTreeTarget ? StagedFiles.Concat(UnstagedFiles).ToArray() : ReviewFiles(target).ToArray();
        var start = Array.FindIndex(items, item => ActiveTab is { } active && item.Path == active.File.Path &&
            (target is WorkingTreeTarget ? active.Target is WorkingTreeTarget wt && wt.StagedOnly == item.IsStaged
                : active.Target.TargetKey == target.TargetKey));
        for (var i = 1; i <= items.Length; i++)
        {
            var index = (start + i) % items.Length;
            var item = items[index];
            if (index == start || item.IsReviewed) continue;
            return OpenChangeAsync(target is WorkingTreeTarget ? new WorkingTreeTarget(item.IsStaged) : target, item.Model);
        }
        SetLocalizedStatus(() => AppLocalization.GetString("Status_NoUnreviewed"));
        return Task.CompletedTask;
    }

    private IEnumerable<FileChangeItemViewModel> ReviewFiles(ReviewTarget target) => target switch
    {
        WorkingTreeTarget wt => wt.StagedOnly ? StagedFiles : UnstagedFiles,
        BranchCompareTarget when target == ComparisonResult => CompareFiles,
        StashTarget stash when stash.TargetKey == SelectedStash?.Target.TargetKey => StashFiles,
        SingleCommitTarget or CommitRangeTarget when target.TargetKey == GetCurrentHistoryTarget()?.TargetKey => CommitFiles,
        _ => []
    };

    private NavigationQuery? CurrentQuery(DiffSide? side = null, int? line = null)
    {
        if (ActiveRepoTab is not { } owner) return null;
        var origin = ActiveTab is { } tab
            ? Location(tab, line ?? GetCurrentEditorLine?.Invoke() ?? tab.LineNumber) with { Side = side ?? tab.Side }
            : null;
        if (ActiveTab is { ViewMode: CodeViewMode.Blame, Blame: { Trail.Count: > 0, Revision: { } revision } })
            return new(owner.Session, new SingleCommitTarget(revision), DiffSide.Right, origin);
        var target = ActiveTab?.Target ?? GetCurrentReviewTarget();
        return target is null ? null : new(owner.Session, target,
            side ?? (ActiveTab is { ViewMode: CodeViewMode.Source } source ? source.Side : DiffSide.Right), origin);
    }

    public Task OpenSearchResultsAsync(NavigationQuery query, IReadOnlyList<(string Path, int? Line)> selections,
        bool forcePermanent = false) =>
        _navigationLookup.RunAsync(ct => OpenSearchResultsCoreAsync(query, selections, forcePermanent, ct));

    private async Task OpenSearchResultsCoreAsync(NavigationQuery query,
        IReadOnlyList<(string Path, int? Line)> selections, bool forcePermanent, CancellationToken ct)
    {
        if (ActiveRepoTab?.Session != query.RepositorySession || selections.Count == 0) return;
        var target = query.Target;
        var side = query.Side;
        var version = _viewVersion;
        var files = ReviewFiles(target).Select(i => i.Model).ToArray();
        if (files.Length == 0 && target is not WorkingTreeTarget)
        {
            // 旧标签可能已不属于侧栏当前目标，不能借用另一提交的文件状态。
            try
            {
                files = (await _git.GetTargetFilesAsync(RepoPath, target, ct)).ToArray();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                if (!ct.IsCancellationRequested && version == _viewVersion)
                    SetLocalizedStatus(() => AppLocalization.Format("Status_LoadViewFailed", ex.Message));
                return;
            }
        }
        if (ct.IsCancellationRequested || version != _viewVersion || ActiveRepoTab?.Session != query.RepositorySession) return;

        var destinations = new List<NavigationLocation>(selections.Count);
        foreach (var (path, line) in selections)
        {
            var file = files.FirstOrDefault(f => (side == DiffSide.Left ? f.OldPath ?? f.Path : f.Path) == path)
                ?? OpenTabs.FirstOrDefault(t => t.Target.TargetKey == target.TargetKey &&
                    (side == DiffSide.Left ? t.File.OldPath ?? t.File.Path : t.File.Path) == path)?.File
                ?? new FileChangeItem(path, null, FileChangeStatus.Unchanged, target is WorkingTreeTarget { StagedOnly: true });
            var sourceSide = file.Status == FileChangeStatus.Deleted ? DiffSide.Left : side;
            destinations.Add(NavigationLocation.ForFile(query.RepositorySession, target, file, CodeViewMode.Source, line, sourceSide));
        }
        if (query.Origin is { } origin) PushNavigation(origin);
        else if (ActiveTab is { } active)
            PushNavigation(Location(active, GetCurrentEditorLine?.Invoke() ?? active.LineNumber));
        var preview = TabNavigationHelper.UsePreview(Settings.UsePreviewTabs, forcePermanent || selections.Count > 1, null);
        await OpenLocationsAsync(destinations, preview, preserveView: true);
    }
}
