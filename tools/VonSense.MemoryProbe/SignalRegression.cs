using System.Diagnostics;
using System.Windows.Input;
using Avalonia;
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
        if (!vm.ProjectDrawer.SignalMode || vm.ProjectDrawer.SignalRows.Count < 2 || !vm.ProjectDrawer.IsSignalFilterHub)
            throw new InvalidDataException("Expected Core fan-in evidence.");
        var panel = vm.ProjectDrawer;
        if (panel.PreviousSignalCommand.CanExecute(null) || panel.NextSignalCommand.CanExecute(null))
            throw new InvalidDataException("Single-page signal evidence must disable both paging commands.");
        panel.RetryBuildCommand.Execute(null);
        for (var i = 0; i < 400 && panel.IsMapLoading; i++) await Task.Delay(25);
        if (!panel.SignalMode || !panel.IsSignalFilterHub || panel.IsMapLoading ||
            panel.PartialCoverageText != VonSense.Core.Helpers.MapCoverageSummary.Format(map.Snapshot!.Coverage, rescanned: true))
            throw new InvalidDataException("Manual rescan lost the signal context or result.");
        // Drawer category switch back to All
        vm.ProjectDrawer.FilterSignalsAllCommand.Execute(null);
        if (!vm.ProjectDrawer.IsSignalFilterAll || vm.ProjectDrawer.SignalRows.Count < 2)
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
        // Marking while in SignalMode must preserve SignalMode and refresh its evidence
        map.Present(subject).Mark(ProjectMarkAction.SetBusiness);
        await WaitForMarkAsync(ManualRole.Business);
        var refreshWatch = Stopwatch.StartNew();
        while (vm.ProjectDrawer.SignalRows.Count == 0 && refreshWatch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(25);
        if (!vm.ProjectDrawer.SignalMode || vm.ProjectDrawer.SignalRows.Count == 0)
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
        var model = vm.ProjectDrawer;
        var buttons = drawer.GetVisualDescendants().OfType<Button>().ToArray();
        Button FindFilter(ICommand command) => buttons.Single(button => button.Command == command);
        var filters = new[]
        {
            (FindFilter(model.FilterSignalsAllCommand), "Signal_AllTip"),
            (FindFilter(model.FilterSignalsHubCommand), "Signal_HubTip"),
            (FindFilter(model.FilterSignalsEntryCommand), "Signal_EntryTip"),
            (FindFilter(model.FilterSignalsComplexityCommand), "Signal_ComplexityTip"),
            (FindFilter(model.FilterSignalsRiskCommand), "Signal_RiskTip")
        };

        void CheckFilterTips()
        {
            foreach (var (button, key) in filters)
            {
                var tip = ToolTip.GetTip(button) as string;
                if (string.IsNullOrWhiteSpace(tip) || tip != AppLocalization.GetString(key))
                    throw new InvalidDataException($"Incorrect drawer tooltip {key} in {AppLocalization.CurrentMode}.");
            }
        }

        var prevLang = AppLocalization.CurrentMode;
        try
        {
            map.UseSignalListCommand.Execute(null);
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            CheckFilterTips();
            vm.ProjectMap.RefreshLocalization();
            vm.ProjectDrawer.RefreshLocalization();
            var enCoverage = vm.ProjectDrawer.SignalCoverage;
            var enStatus = map.SignalStatus;
            var enTip = map.ListNodes.Single(n => n.Model.Id == core.Id).Presentation!.Badges[0].Tip;

            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            CheckFilterTips();
            vm.ProjectMap.RefreshLocalization();
            vm.ProjectDrawer.RefreshLocalization();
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
        if (!vm.IsProjectDrawerVisible || !vm.ProjectDrawer.IsEvidenceTab || !vm.ProjectDrawer.IsSignalFilterRisk ||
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
