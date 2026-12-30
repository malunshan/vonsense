using System.Diagnostics;
using System.Windows.Input;
using Avalonia.Controls;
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
}
