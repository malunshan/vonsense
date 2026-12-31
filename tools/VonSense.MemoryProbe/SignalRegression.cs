using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using VonSense.App.Controls;
using VonSense.App.ViewModels;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence.Dependencies;
using VonSense.Intelligence.Signals;
using VonSense.Storage;

internal static partial class Program
{
    private static void CheckNoSignalScan()
    {
        Console.WriteLine($"  startup signal reads={SignalDiagnostics.Reads}, parses={SignalDiagnostics.Parses}");
        if (SignalDiagnostics.Reads != 0 || SignalDiagnostics.Parses != 0)
            throw new InvalidDataException("Unexpected signal analysis before map or drawer.");
    }

    private static async Task CheckSignalInteractionAsync(MainWindowViewModel vm, SqliteStorage storage, string repo, ProjectDrawerControl drawer)
    {
        var map = vm.ProjectMap;
        var core = map.ViewGraph!.Nodes.Single(n => n.DisplayName == "Core");
        var app = map.ViewGraph.Nodes.Single(n => n.DisplayName == "App");
        var signals = map.Present(new(core.Kind,core.Path));
        var badge = signals.Badges.Single(b => b.Kind == SignalKind.Hub);
        badge.Open.Execute(null);
        var combo = drawer.GetControl<ComboBox>("SignalFilterCombo");
        if (!vm.ProjectDrawer.SignalMode || vm.ProjectDrawer.SignalRows.Count < 2 || combo.SelectedIndex != 1)
            throw new InvalidDataException("Expected Core fan-in evidence.");
        var panel = vm.ProjectDrawer;
        if (panel.PreviousSignalCommand.CanExecute(null) || panel.NextSignalCommand.CanExecute(null))
            throw new InvalidDataException("Single-page signal evidence must disable both paging commands.");
        panel.RetryBuildCommand.Execute(null);
        for (var i = 0; i < 400 && panel.IsMapLoading; i++) await Task.Delay(25);
        if (!panel.SignalMode || combo.SelectedIndex != 1 || panel.IsMapLoading ||
            panel.PartialCoverageText != VonSense.Core.Helpers.MapCoverageSummary.Format(map.Snapshot!.Coverage, rescanned: true))
            throw new InvalidDataException("Manual rescan lost the signal context or result.");
        // Drawer category switch back to All
        combo.SelectedIndex = 0;
        if (vm.ProjectDrawer.SelectedSignalFilterOption?.Kind != SignalKind.All || vm.ProjectDrawer.SignalRows.Count < 2)
            throw new InvalidDataException("Drawer signal filter All failed.");

        // Switching map node while on Evidence tab must refresh SignalMode instead of kicking user out
        map.SelectNode(app);
        if (!vm.ProjectDrawer.SignalMode || vm.ProjectDrawer.ActiveTab != ProjectDrawerTab.Evidence ||
            !vm.ProjectDrawer.SignalTitle.Contains(app.Path, StringComparison.Ordinal))
            throw new InvalidDataException("Selecting node while on Evidence tab did not refresh node signals.");

        var subject = new SignalSubject(app.Kind,app.Path);
        async Task WaitForMarkAsync(ManualRole role)
        {
            var watch = Stopwatch.StartNew();
            while (map.IsLoading || (map.Snapshot?.Signals?.Get(subject).Mark?.Role ?? ManualRole.None) != role)
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(10))
                    throw new InvalidDataException($"Timed out waiting for {role}: {map.SignalStatus} {vm.ProjectDrawer.SignalCoverage}");
                await Task.Delay(25);
            }
            var persisted = (await storage.GetProjectMarksAsync(repo)).SingleOrDefault(m => m.Subject == subject);
            if ((persisted?.Role ?? ManualRole.None) != role) throw new InvalidDataException("Mark not persisted.");
        }
        await CheckRiskFiltersAsync(vm, drawer, subject, core);
        // Marking while in SignalMode must preserve SignalMode and refresh its evidence
        var beforeMark = panel.SelectedSignalFilterOption;
        map.Present(subject).Mark(ProjectMarkAction.SetBusiness);
        await WaitForMarkAsync(ManualRole.Business);
        var refreshWatch = Stopwatch.StartNew();
        while (beforeMark == panel.SelectedSignalFilterOption && refreshWatch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(25);
        CheckClosedFilter(combo, panel, 6);
        if (!panel.SignalMode || beforeMark == panel.SelectedSignalFilterOption || panel.SignalRows.Count != 2)
            throw new InvalidDataException($"Marking node closed SignalMode or failed to refresh its signals (mode={vm.ProjectDrawer.SignalMode}, rows={vm.ProjectDrawer.SignalRows.Count}).");

        map.SelectNode(app);
        if (!map.Chain.Contains(core.Id)) throw new InvalidDataException($"Expected App -> Core. {subject} marked={map.Snapshot?.Signals?.Get(subject).Mark} chain={string.Join(',',map.Chain)} status={map.SignalStatus} loading={map.IsLoading}, error={map.Snapshot?.Coverage.ErrorMessage}");

        panel.ShowChain(subject, []);
        map.RetryBuildCommand.Execute(null);
        for (var i = 0; i < 400 && panel.IsMapLoading; i++) await Task.Delay(25);
        if (panel.IsMapLoading || !panel.TryGetChainSubject(out var refreshed) || refreshed != subject || panel.SignalRows.Count == 0)
            throw new InvalidDataException("Rescan did not recompute downstream evidence.");
        panel.ShowSignals(map.Present(subject), SignalKind.All);

        // Hot-switch localization updates SignalCoverage, SignalTitle, SignalStatus, and list-view badge tooltips
        combo.SelectedIndex = 6;
        async Task CheckRiskLanguageAsync(string prefix)
        {
            var file = map.Present(new(ProjectMapNodeKind.File, "src/App/Program.cs"));
            if (!file.Badges.Single(b => b.IsRisk).Tip.Contains(prefix, StringComparison.Ordinal) ||
                panel.SignalRows.Count(r => r.Text.StartsWith(prefix, StringComparison.Ordinal)) != 2)
                throw new InvalidDataException($"Risk rows or badge missing {prefix}.");
            CheckClosedFilter(combo, panel, 6);
            await CheckFilterPopupAsync(combo, panel);
        }

        var prevLang = AppLocalization.CurrentMode;
        try
        {
            map.UseSignalListCommand.Execute(null);
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            vm.ProjectMap.RefreshLocalization();
            vm.ProjectDrawer.RefreshLocalization();
            await CheckRiskLanguageAsync("Resource risk");
            var enCoverage = vm.ProjectDrawer.SignalCoverage;
            var enStatus = map.SignalStatus;
            var enTip = map.ListNodes.Single(n => n.Model.Id == core.Id).Presentation!.Badges[0].Tip;

            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            vm.ProjectMap.RefreshLocalization();
            vm.ProjectDrawer.RefreshLocalization();
            await CheckRiskLanguageAsync("资源风险");
            var zhCoverage = vm.ProjectDrawer.SignalCoverage;
            var zhStatus = map.SignalStatus;
            var zhTip = map.ListNodes.Single(n => n.Model.Id == core.Id).Presentation!.Badges[0].Tip;

            if (enCoverage == zhCoverage || enStatus == zhStatus || enTip == zhTip)
                throw new InvalidDataException($"Hot-switch localization did not refresh signal texts: cov=({enCoverage}|{zhCoverage}), status=({enStatus}|{zhStatus})");
            map.UseSignalListCommand.Execute(null);
        }
        finally
        {
            AppLocalization.SetLanguage(prevLang);
            vm.ProjectMap.RefreshLocalization();
            vm.ProjectDrawer.RefreshLocalization();
        }

        vm.ProjectDrawer.ActiveTab = ProjectDrawerTab.Directory;
        map.Present(subject).Mark(ProjectMarkAction.ClearManual);
        await WaitForMarkAsync(ManualRole.None);
        map.SelectNode(null);
        Console.WriteLine("  signal icon, evidence, filter, manual entry, hot-switch localization and downstream passed");
    }

    private static readonly string[] FilterKeys =
    [
        "Signal_All", "Signal_Hub", "Signal_Entry", "Signal_Complexity", "Signal_Risk", "Signal_RiskConcurrency",
        "Signal_RiskResource", "Signal_RiskTransaction", "Signal_Summary"
    ];

    private static string ExpectedFilterLabel(int index, int resources = 2)
    {
        var label = AppLocalization.GetString(FilterKeys[index]);
        int[] counts = [3, 1, resources, 0];
        return index is >= 4 and <= 7 ? AppLocalization.Format("Signal_FilterCount", label, counts[index - 4]) : label;
    }

    private static void CheckFilterHelp(Control control, int index)
    {
        var expected = AppLocalization.GetString(index == 4 ? "Signal_RiskAllTip" : FilterKeys[index] + "Tip");
        if (!Equals(ToolTip.GetTip(control), expected) || AutomationProperties.GetHelpText(control) != expected)
            throw new InvalidDataException($"Incorrect filter help at {index}: {ToolTip.GetTip(control)}.");
    }

    private static void CheckClosedFilter(ComboBox combo, ProjectExplorerDrawerViewModel panel, int index, int resources = 2)
    {
        var expected = ExpectedFilterLabel(index, resources);
        combo.UpdateLayout();
        var label = combo.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(t => t.IsEffectivelyVisible && t.Text == expected);
        if (combo.IsDropDownOpen || combo.SelectedIndex != index || combo.SelectedItem != panel.SelectedSignalFilterOption ||
            combo.SelectedItem != panel.SignalFilterOptions[index] || label is null || label.Bounds.Width <= 0)
            throw new InvalidDataException($"Expected closed filter {index} {expected}, got {combo.SelectedIndex} / " +
                string.Join(", ", combo.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)));
        CheckFilterHelp(combo, index);
        try
        {
            combo.Measure(new Size(170, double.PositiveInfinity));
            combo.Arrange(new Rect(0, 0, 170, combo.DesiredSize.Height));
            var origin = label.TranslatePoint(default, combo);
            if (label.TextLayout.TextLines.Count != 1 || origin is null || origin.Value.X < 0 ||
                origin.Value.X + label.Bounds.Width > 170 || origin.Value.Y + label.Bounds.Height > combo.Bounds.Height)
                throw new InvalidDataException($"Narrow filter overflow: {expected} at {origin}, {label.Bounds}.");
        }
        finally { combo.InvalidateMeasure(); }
    }

    private static async Task CheckFilterPopupAsync(ComboBox combo, ProjectExplorerDrawerViewModel panel)
    {
        var selected = combo.SelectedIndex;
        var count = selected == 8 ? 9 : 8;
        if (combo.ItemCount != count) throw new InvalidDataException($"Expected {count} filter options.");
        combo.IsDropDownOpen = true;
        try
        {
            for (var i = 0; i < count; i++)
            {
                combo.ScrollIntoView(i);
                for (var attempt = 0; attempt < 20 && combo.ContainerFromIndex(i) is not { Bounds.Width: > 0 }; attempt++)
                    await Task.Delay(15);
                var item = combo.ContainerFromIndex(i) as ComboBoxItem ?? throw new InvalidDataException($"Missing filter {i}.");
                CheckFilterHelp(item, i);
                var label = item.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == ExpectedFilterLabel(i));
                var inset = label.TranslatePoint(default, label.FindAncestorOfType<Grid>()!)?.X;
                if (inset is null || (i is >= 5 and <= 7 ? inset < 12 : inset != 0))
                    throw new InvalidDataException($"Incorrect filter indentation at {i}: {inset}.");
            }
        }
        finally { combo.IsDropDownOpen = false; }
        if (selected == 8) return;
        for (var i = 0; i < count; i++)
        {
            combo.SelectedIndex = i;
            CheckClosedFilter(combo, panel, i);
        }
        combo.SelectedIndex = selected;
    }

    private static async Task CheckRiskFiltersAsync(MainWindowViewModel vm, ProjectDrawerControl drawer,
        SignalSubject subject, ProjectMapNode core)
    {
        var panel = vm.ProjectDrawer;
        var map = vm.ProjectMap;
        var combo = drawer.GetControl<ComboBox>("SignalFilterCombo");
        if (!combo.IsEffectivelyVisible || combo.FindAncestorOfType<StackPanel>()!.GetVisualDescendants().OfType<Button>()
            .Any(b => b.Classes.Contains("pill") && b.Command != panel.PreviousSignalCommand && b.Command != panel.NextSignalCommand))
            throw new InvalidDataException("Expected only a single signal filter combo and paging controls.");
        CheckClosedFilter(combo, panel, 0);
        string[] Labels() => panel.SignalFilterOptions.Select(o => o.Label).ToArray();
        var counts = Labels();
        combo.SelectedIndex = 6;
        if (panel.SelectedSignalFilterOption is not { Kind: SignalKind.Risk, Risk: RiskKind.Resource } ||
            panel.SignalRows.Count != 2 || !panel.SignalRows[0].Text.Contains("NativeLibrary.Load") ||
            !panel.SignalRows[1].Text.Contains("NativeLibrary.Free"))
            throw new InvalidDataException("Resource shortcut did not isolate native library calls.");
        combo.SelectedIndex = 7;
        if (panel.SelectedSignalFilterOption?.Risk != RiskKind.Transaction || panel.SignalRows.Count != 0 ||
            panel.SignalPage != AppLocalization.GetString("Signal_Empty") || !counts.SequenceEqual(Labels()))
            throw new InvalidDataException("Empty transaction filter changed source counts.");
        combo.SelectedIndex = 4;
        if (panel.SelectedSignalFilterOption is not { Kind: SignalKind.Risk, Risk: RiskKind.None } || panel.SignalRows.Count != 3)
            throw new InvalidDataException("All risks did not restore the three calls.");

        var presentation = map.Present(subject);
        presentation.Badges.Single(b => b.IsSummary).Open.Execute(null);
        CheckClosedFilter(combo, panel, 8);
        await CheckFilterPopupAsync(combo, panel);
        var summary = panel.SelectedSignalFilterOption;
        combo.SelectedIndex = 4;
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        panel.SelectedSignalFilterOption = summary;
        panel.SelectedSignalFilterOption = null;
        CheckClosedFilter(combo, panel, 4);
        if (combo.ItemCount != 8) throw new InvalidDataException("Summary survived a regular selection.");
        combo.SelectedIndex = 7;
        combo.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
        CheckClosedFilter(combo, panel, 6);
        combo.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
        CheckClosedFilter(combo, panel, 7);
        combo.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
        if (combo.SelectedIndex is < 0 or >= 8) throw new InvalidDataException("Ghost summary in keyboard navigation.");
        combo.SelectedIndex = 6;
        map.SelectNode(core);
        if (panel.SelectedSignalFilterOption?.Kind != SignalKind.All || combo.SelectedIndex != 0)
            throw new InvalidDataException("Changing nodes retained the risk selection.");
        map.SelectNode(map.ViewGraph!.Nodes.Single(n => n.Kind == subject.Kind && n.Path == subject.Path));

        // Use a separate drawer to observe jump events without opening an editor in the map fixture.
        var probe = new ProjectExplorerDrawerViewModel();
        SignalEvidence? jump = null;
        probe.SignalJump += e => jump = e;
        probe.ShowSignals(presentation, SignalKind.All);
        probe.SelectedSignalFilterOption = probe.SignalFilterOptions[6];
        probe.SignalRows[1].Jump.Execute(null);
        if (jump is not { Path: "src/App/Program.cs", Line: 12, Detail: "NativeLibrary.Free" })
            throw new InvalidDataException($"Incorrect resource jump: {jump}");
        var snapshot = map.Snapshot! with
        {
            UnresolvedReferences = [new UnresolvedReference("test.cs", 1, "x", UnresolvedReason.External)]
        };
        probe.LoadSnapshot(snapshot, []);
        void CheckExit(Action exit)
        {
            probe.ShowSignals(presentation, SignalKind.Risk);
            probe.SelectedSignalFilterOption = probe.SignalFilterOptions[6];
            exit();
            probe.SelectedSignalFilterOption = probe.SignalFilterOptions[6];
            if (probe.ShowSignalCategoryFilter || probe.SelectedSignalFilterOption?.Kind != SignalKind.All)
                throw new InvalidDataException("Risk selection survived leaving node evidence.");
        }
        CheckExit(() => probe.ShowChain(subject, []));
        CheckExit(() => probe.ShowEdgeEvidence(map.ViewGraph.Edges.First(), "App", "Core", snapshot));
        CheckExit(() => probe.ShowUnresolved(false));

        // A rescan replaces the synthetic second page with the real two-row resource result.
        var many = Enumerable.Range(1, ProjectExplorerDrawerViewModel.EvidencePageSize + 1)
            .Select(i => jump with { Line = i }).ToArray();
        panel.ShowSignals(new SignalPresentation(subject, presentation.Signals with { Evidence = many },
            (_, _) => { }, (_, _) => { }), SignalKind.Risk);
        combo.SelectedIndex = 6;
        CheckClosedFilter(combo, panel, 6, many.Length);
        panel.NextSignalCommand.Execute(null);
        if (!panel.CanPreviousSignal) throw new InvalidDataException("Missing second resource page.");
        panel.RetryBuildCommand.Execute(null);
        for (var i = 0; i < 400 && panel.IsMapLoading; i++) await Task.Delay(25);
        CheckClosedFilter(combo, panel, 6);
        if (panel.IsMapLoading || panel.CanPreviousSignal ||
            panel.SignalRows.Count != 2 || !counts.SequenceEqual(Labels()))
            throw new InvalidDataException("Rescan lost resource selection, counts or page bounds.");
        Console.WriteLine("  risk shortcuts, jumps, summary, resets and rescan paging passed");
    }

    private static async Task StressSignalsAsync(string repo)
    {
        var process = Process.GetCurrentProcess();
        var git = new GitService();
        for (int i = 0; i < 120; i++)
            File.WriteAllText(Path.Combine(repo,$"unit{i}.cpp"),$"int f{i}() {{ return {i}; }}");
        using var pipeline = new DependencyExtractionPipeline(git);
        var request = new ProjectMapBuildRequest(repo,new WorkingTreeTarget(),ForceRebuild:true);
        var samples = new List<double>();
        var weak = new List<WeakReference>();
        var total = GC.GetTotalAllocatedBytes(true);
        for (int i = 0; i < 23; i++)
        {
            var start = Stopwatch.GetTimestamp();
            var snapshot = await pipeline.BuildSnapshotAsync(request);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (snapshot.Signals == null) throw new InvalidDataException("Missing summary");
            weak.Add(new(snapshot.Signals));
            if (i == 0) Console.WriteLine($"  cold {elapsed:F1} ms");
            if (i >= 3) samples.Add(elapsed);
        }
        samples.Sort();
        Console.WriteLine($"  120 C++ files, 20 forced warm scans P50={samples[9]:F1} P95={samples[18]:F1} ms; hits={SignalDiagnostics.Hits} parses={SignalDiagnostics.Parses} allocated={(GC.GetTotalAllocatedBytes(true)-total)/MiB:F1} MiB");
        if (SignalDiagnostics.Parses != 120) throw new InvalidDataException("Warm parse regression");
        for (int i = 120; i <= 4000; i++)
            File.WriteAllText(Path.Combine(repo,$"unit{i}.cpp"),$"int f{i}() {{return {i};}}");
        File.WriteAllText(Path.Combine(repo,"z-large.cpp"),new string(' ',524289));
        using var cold = new DependencyExtractionPipeline(git);
        var large = await cold.BuildSnapshotAsync(request);
        if (large.Signals?.Partial != true || large.Coverage.ParsedDistinctContents != 4000) throw new InvalidDataException("Expected partial coverage");
        pipeline.ClearActiveSnapshot();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        process.Refresh();
        int alive = weak.Count(r => r.IsAlive);
        Console.WriteLine($"  large scan distinct={large.Coverage.ParsedDistinctContents} partial, previous indexes alive={alive}/{weak.Count}, private={process.PrivateMemorySize64/MiB:F1} MiB WS={process.WorkingSet64/MiB:F1} MiB");
        if (alive != 0) throw new InvalidDataException("Retained signal indexes");
    }

    private static void AssertNoCompactSignals(MainWindowViewModel vm)
    {
        if (vm.StagedFiles.Concat(vm.UnstagedFiles).Concat(vm.CommitFiles).Concat(vm.CompareFiles)
            .Concat(vm.StashFiles).Any(row => row.CompactSignals != null) ||
            vm.OpenTabs.Any(tab => tab.CompactSignals != null))
            throw new InvalidDataException("Stale compact file signals");
    }

    private static async Task CheckCompactSignalsAsync(MainWindowViewModel vm, Border host, string root)
    {
        var references = await ExerciseCompactSignalsAsync(vm, host, root);
        await Task.Delay(700);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        foreach (var (name, reference) in references)
            if (reference.IsAlive) throw new InvalidDataException($"Compact signals retained {name}");
        Console.WriteLine("  compact signals: hit targets, branch override, staging, commit/range, localization, click, invalidation and GC passed");
    }

    private static async Task<(string, WeakReference)[]> ExerciseCompactSignalsAsync(
        MainWindowViewModel vm, Border host, string root)
    {
        await vm.CloseAllRepoTabsAsync();
        var repo = PrepareProjectMapRepo(Path.Combine(root, "compact-repo"));
        var path = Path.Combine(repo, "service.py");
        File.WriteAllText(path, "if __name__ == '__main__': run()\n");
        RunGit(repo, "add", "--", "service.py");
        RunGit(repo, "commit", "-qm", "python entry");
        File.WriteAllText(path, "import threading\nthreading.Lock()\n");
        RunGit(repo, "add", "--", "service.py");
        File.AppendAllText(path, "if __name__ == '__main__': run()\n");
        var before = (SignalDiagnostics.Reads, SignalDiagnostics.Parses);
        await vm.OpenRepositoryAsync(repo);
        var staged = vm.StagedFiles.Single(r => r.Path == "service.py");
        var work = vm.UnstagedFiles.Single(r => r.Path == "service.py");
        await vm.OpenFileAsync(new WorkingTreeTarget(false), work.Model, CodeViewMode.Diff, asPreview: false);
        var tab = vm.ActiveTab!;
        AssertNoCompactSignals(vm);
        if (before != (SignalDiagnostics.Reads, SignalDiagnostics.Parses))
            throw new InvalidDataException("Opening file triggered analysis");
        await vm.OpenProjectMapAsync();
        vm.ReturnFromProjectMapToCode();
        await Task.Delay(80);
        if (work.CompactSignals?.Badges.Length != 2 || work.CompactSignals != tab.CompactSignals ||
            staged.CompactSignals != null) throw new InvalidDataException($"Working signal scope mismatch row={work.CompactSignals?.Badges.Length} tab={tab.CompactSignals?.Badges.Length} same={vm.UnstagedFiles.Contains(work)} dirty={vm.ActiveRepoTab!.ProjectMapState.IsDirty} gen={vm.ActiveRepoTab.ProjectMapState.WorkingTreeGeneration} key={vm.ProjectMap.Snapshot?.SnapshotKey}");
        var old = AppLocalization.CurrentMode;
        try
        {
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            var en = tab.CompactSignals!.Badges[0].Tip;
            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            if (work.CompactSignals!.Badges[0].Tip == en || work.CompactSignals != tab.CompactSignals)
                throw new InvalidDataException("Compact tooltip did not switch language");
        }
        finally { AppLocalization.SetLanguage(old); }
        await Task.Delay(100);
        var strips = host.GetVisualDescendants().OfType<SignalBadgeStrip>()
            .Where(s => s.DataContext == tab.CompactSignals).ToArray();
        if (strips.Length != 2 || strips.Any(s => s.GetVisualDescendants().OfType<Button>().Count() != 2)) throw new InvalidDataException($"Expected sidebar and tab strips, found {strips.Length}");
        await CheckBadgeHitTargetsAsync(strips);
        var button = strips[0].GetVisualDescendants().OfType<Button>().First();
        button.Command!.Execute(null);
        if (!vm.IsProjectDrawerVisible || !vm.ProjectDrawer.IsEvidenceTab || vm.ProjectDrawer.SelectedSignalFilterOption is not { Kind: SignalKind.Risk, Risk: RiskKind.None } ||
            !vm.ProjectDrawer.SignalTitle.Contains(work.Path) || vm.ActiveTab != tab)
            throw new InvalidDataException("Compact badge click did not open file risk evidence");
        var references = new (string, WeakReference)[]
        {
            ("SignalIndex", new(vm.ProjectMap.Snapshot!.Signals)),
            ("CodeTabViewModel", new(tab)), ("SignalBadgeStrip", new(strips[0]))
        };
        if (vm.AllBranches.Count != 0) throw new InvalidDataException("Expected lazy branch loading");
        vm.ActiveRepoTab!.ProjectMapState.ExplicitWorkingTreeOverride = true;
        vm.Mode = SidebarMode.BranchCompare;
        if (vm.ActiveRepoTab.ProjectMapState.ExplicitWorkingTreeOverride)
            throw new InvalidDataException("Branch comparison retained working tree override");
        await vm.OpenFileAsync(new WorkingTreeTarget(false), work.Model, CodeViewMode.Diff);
        AssertNoCompactSignals(vm);
        vm.Mode = SidebarMode.WorkingTree;
        await vm.OpenFileAsync(new WorkingTreeTarget(true), staged.Model, CodeViewMode.Diff, asPreview: false);
        AssertNoCompactSignals(vm);
        await vm.OpenProjectMapAsync();
        if (staged.CompactSignals?.Badges is not [{ Kind: SignalKind.Risk }] ||
            work.CompactSignals != null || tab.CompactSignals != null || vm.ActiveTab!.CompactSignals != staged.CompactSignals)
            throw new InvalidDataException("Index signals leaked across working tree sides");
        vm.ReturnFromProjectMapToCode();
        var refresh = vm.RefreshWorkingTreeAsync();
        AssertNoCompactSignals(vm);
        await refresh;
        AssertNoCompactSignals(vm);
        await vm.OpenProjectMapAsync();
        if (vm.ActiveTab!.CompactSignals == null) throw new InvalidDataException("Rebuilt signals missing");
        vm.ReturnFromProjectMapToCode();
        vm.Mode = SidebarMode.HistoryLog;
        AssertNoCompactSignals(vm);
        await vm.LoadLogAsync();
        await vm.HandleCommitSelectionChangedAsync([vm.Commits[0]]);
        AssertNoCompactSignals(vm);
        var historyFile = vm.CommitFiles.Single(r => r.Path == "service.py");
        var historyTarget = vm.GetCurrentHistoryTarget()!;
        await vm.OpenFileAsync(historyTarget, historyFile.Model, CodeViewMode.Diff);
        await vm.OpenProjectMapAsync();
        if (historyFile.CompactSignals?.Badges is not [{ Kind: SignalKind.Entry }] ||
            vm.ActiveTab!.CompactSignals != historyFile.CompactSignals ||
            vm.OpenTabs.Any(t => t.Target is WorkingTreeTarget && t.CompactSignals != null))
            throw new InvalidDataException("Commit badges crossed target boundaries");
        vm.ReturnFromProjectMapToCode();
        await vm.HandleCommitSelectionChangedAsync([vm.Commits[0], vm.Commits[1]]);
        AssertNoCompactSignals(vm);
        await vm.OpenProjectMapAsync();
        var range = vm.GetCurrentHistoryTarget() as CommitRangeTarget
            ?? throw new InvalidDataException("Missing commit range");
        if (vm.CommitFiles.Single(r => r.Path == "service.py").CompactSignals == null ||
            vm.OpenTabs.Any(t => t.CompactSignals != null && t.Target.TargetKey != range.TargetKey) ||
            !vm.OpenTabs.Any(t => t.Target.TargetKey == historyTarget.TargetKey && t.CompactSignals == null))
            throw new InvalidDataException("Range signals leaked to single commit");
        var lastTab = vm.ActiveTab;
        await vm.CloseAllRepoTabsAsync();
        if (lastTab.CompactSignals != null || vm.ProjectMap.Snapshot != null)
            throw new InvalidDataException("Close retained signals");
        return references;
    }

    private static async Task CheckBadgeHitTargetsAsync(SignalBadgeStrip[] strips)
    {
        var window = (Window)TopLevel.GetTopLevel(strips[0])!;
        var positionBefore = window.Position;
        var opacity = window.Opacity;
        var previous = window.IsHitTestVisible;
        try
        {
            // A zero-opacity window may skip composition of newly bound controls.
            window.Position = new PixelPoint(-30000, -30000);
            window.Opacity = 1;
            window.IsHitTestVisible = true;
            var first = strips[0].GetVisualDescendants().OfType<Button>().First();
            var wait = Stopwatch.StartNew();
            while (first.InputHitTest(new Point(8, 10)) == null && wait.Elapsed < TimeSpan.FromSeconds(2))
                await Task.Delay(25);
            foreach (var button in strips.SelectMany(s => s.GetVisualDescendants().OfType<Button>()))
            {
                if (button.Bounds.Size != new Size(16, 20))
                    throw new InvalidDataException($"Unexpected signal badge size {button.Bounds.Size}");
                foreach (var point in new Point[] { new(1, 1), new(15, 1), new(8, 10), new(1, 19), new(15, 19) })
                {
                    var position = button.TranslatePoint(point, window)!.Value;
                    var hit = window.InputHitTest(position) as Visual;
                    if (hit?.FindAncestorOfType<Button>(includeSelf: true) != button)
                        throw new InvalidDataException($"Signal badge missed at {point} / {position}, hit {hit}");
                }
            }
        }
        finally
        {
            window.IsHitTestVisible = previous;
            window.Opacity = opacity;
            window.Position = positionBefore;
        }
    }
}
