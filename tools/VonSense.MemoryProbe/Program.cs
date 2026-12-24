using System.Diagnostics;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.TextMate;
using Microsoft.Data.Sqlite;
using VonSense.App.Controls;
using VonSense.App.Services;
using VonSense.App.ViewModels;
using VonSense.App.Views;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence;
using VonSense.Storage;

internal static class Program
{
    private const double MiB = 1024 * 1024;
    private static readonly WorkingTreeTarget Target = new();

    [STAThread]
    public static void Main(string[] args)
    {
        var temp = Directory.CreateTempSubdirectory("VonSenseMemory-");
        try
        {
            var repo = temp.CreateSubdirectory("repo").FullName;
            RunGit(repo, "init", "-q");
            if (args is ["--desktop"])
            {
                PrepareDesktopRepo(repo);
                VonSense.App.Program.BuildAvaloniaApp().SetupWithoutStarting();
                using var stop = new CancellationTokenSource();
                var result = new TaskCompletionSource();
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await MeasureDesktopAsync(repo, Path.Combine(temp.FullName, "settings"));
                        result.SetResult();
                    }
                    catch (Exception ex)
                    {
                        result.SetException(ex);
                    }
                    finally
                    {
                        stop.Cancel();
                    }
                });
                Dispatcher.UIThread.MainLoop(stop.Token);
                result.Task.GetAwaiter().GetResult();
            }
            else
            {
                MeasureGitAsync(repo).GetAwaiter().GetResult();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in temp.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (file.IsReadOnly) file.IsReadOnly = false;
            }
            temp.Delete(recursive: true);
        }
    }

    private static void RunGit(string repo, params string[] args) =>
        new GitProcessRunner().RunAsync(repo, ["-c", "core.hooksPath=.git/no-hooks", .. args])
            .GetAwaiter().GetResult().EnsureSuccess();

    private static async Task MeasureGitAsync(string repo)
    {
        var git = new GitService();
        var text = new FileChangeItem("file.txt", null, FileChangeStatus.Modified, false);
        var binary = new FileChangeItem("test.bin", null, FileChangeStatus.Untracked, false);
        File.WriteAllText(Path.Combine(repo, text.Path), "");
        RunGit(repo, "-c", "core.autocrlf=false", "add", text.Path);
        File.WriteAllText(Path.Combine(repo, text.Path), string.Concat(Enumerable.Repeat(new string('x', 63) + "\n", 65536)));
        using (var file = File.Create(Path.Combine(repo, binary.Path))) file.SetLength(32 * 1024 * 1024);
        var sample = string.Concat(Enumerable.Repeat("needle" + new string('z', 505) + "\n", 50));
        for (var i = 0; i < 200; i++) File.WriteAllText(Path.Combine(repo, $"s{i}.txt"), sample);

        async Task Preview(FileChangeItem file)
        {
            var data = await git.GetFilePreviewAsync(repo, Target, file);
            await git.GetSubmoduleDiffSummaryAsync(repo, data.Diff);
            if (file == text && (data.NewLines.Count != 65536 || data.NewLines[65000].Length != 63) ||
                file == binary && !data.Diff.IsBinary)
                throw new InvalidDataException(file.Path);
        }

        async Task Search()
        {
            if ((await git.SearchTextAsync(repo, "needle")).Count != 100)
                throw new InvalidDataException("Expected 100 matches");
        }

        await Preview(text);
        await Preview(binary);
        await Search();
        for (var i = 1; i <= 3; i++)
        {
            await MeasureAsync("Diff", () => Preview(text));
            await MeasureAsync("Binary", () => Preview(binary));
            await MeasureAsync("Search", Search);
        }
    }

    private static async Task MeasureAsync(string label, Func<Task> action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(true);
        await action();
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Console.WriteLine($"{label,-12} allocated {allocated / MiB:F3} MiB");
    }

    private static void PrepareDesktopRepo(string repo)
    {
        var files = Enumerable.Range(0, 12).Select(i => Path.Combine(repo, $"Sample{i:D2}.cs")).ToArray();
        var lines = Enumerable.Range(0, 6000).Select(i => $"// example line {i}").ToArray();
        var small = lines.Take(200).ToArray();
        small[0] = "public class ProbeDestination {}";
        foreach (var file in files) File.WriteAllLines(file, file == files[0] ? small : lines);
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "-c", "user.name=Probe", "-c", "user.email=probe@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-qm", "initial");
        small[100] = lines[3000] = "public class Changed {}";
        foreach (var file in files) File.WriteAllLines(file, file == files[0] ? small : lines);
    }

    private static async Task MeasureDesktopAsync(string repo, string settings)
    {
        var paths = new AppPaths(settings);
        var git = new GitService();
        var storage = new SqliteStorage(paths);
        var keys = new KeybindingStore(paths);
        using var symbols = new HybridSymbolService(git);
        var vm = new MainWindowViewModel(git, storage, keys, symbols);
        var window = new MainWindow(vm, keys, storage, new SyntaxHighlightService())
        {
            ShowInTaskbar = false, ShowActivated = false, Opacity = 0, IsHitTestVisible = false
        };
        window.Show();
        try
        {
            await vm.InitializeAsync([]);
            var host = window.GetControl<Border>("WorkspaceHost");
            if (host.Child is not null) throw new InvalidDataException("Workspace created before opening");
            await SnapshotAsync("startup");
            for (var pass = 1; pass <= 5; pass++)
            {
                var (fullCollections, controls) = await ExerciseWorkspaceAsync(vm, host, repo, pass);
                if (host.Child is not null) throw new InvalidDataException("Workspace still attached");
                await SnapshotAsync($"close {pass}");
                var timeout = Stopwatch.StartNew();
                while (GC.CollectionCount(GC.MaxGeneration) - fullCollections < 2)
                {
                    if (timeout.Elapsed > TimeSpan.FromSeconds(5))
                        throw new InvalidDataException("Missing second full GC after repository close");
                    await Task.Delay(50);
                }
                foreach (var (name, control) in controls)
                {
                    if (control.IsAlive) throw new InvalidDataException($"{name} still rooted after close");
                }
            }

            await CheckWorkspaceReopenAsync(vm, host, repo);
            await CheckDiffRowsAsync(vm, host);
            await CheckDefinitionNavigationAsync(vm);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task CheckDiffRowsAsync(MainWindowViewModel vm, Border host)
    {
        var file = vm.UnstagedFiles.Single(f => f.Path == "Sample01.cs").Model;
        await vm.OpenFileAsync(Target, file, CodeViewMode.Diff);
        var viewer = (DiffViewerControl)((Grid)host.Child!).GetControl<Decorator>("DiffHost").Child!;
        var list = viewer.GetControl<ListBox>("DiffList");
        await Task.Delay(200);
        var split = list.GetVisualDescendants().OfType<DiffLinePanel>()
            .First(p => p.DataContext is DiffSplitLineRow { Right.LineNumber: 3001 });
        var blocks = split.GetVisualChildren().OfType<SyntaxCodeBlock>().ToArray();
        if (blocks.Length != 2 || blocks[0].Side != DiffSide.Left || blocks[1].Side != DiffSide.Right ||
            blocks[1].Payload?.Text != "public class Changed {}" || blocks[0].Bounds.Right >= blocks[1].Bounds.Left ||
            blocks.Any(c => c.Bounds.Width <= 0 || c.SelectionBrush is null || c.FontSize != viewer.CodeFontSize))
            throw new InvalidDataException($"Split cells at {viewer.CodeFontSize}: " + string.Join(", ",
                blocks.Select(c => $"{c.Side} {c.Bounds} font={c.FontSize} brush={c.SelectionBrush} payload={c.Payload?.Text}")));

        var gap = list.Items.OfType<DiffExpandGapRow>().First();
        var top = list.GetVisualDescendants().OfType<Button>().First(b =>
            ReferenceEquals(b.DataContext, gap) && Equals(b.Content, AppLocalization.GetString("Diff_ExpandTop20")));
        top.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var timeout = Stopwatch.StartNew();
        while (!list.Items.OfType<DiffSplitLineRow>().Any(row => row.Right.LineNumber == 20))
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidDataException("Gap expansion timed out");
            await Task.Delay(30);
        }
        var expanded = list.Items.OfType<DiffSplitLineRow>().Single(r => r.Right.LineNumber == 20);
        if (expanded.Right.CodePayload?.Text != "// example line 19" ||
            list.Items.OfType<DiffExpandGapRow>().First().HiddenCount != gap.HiddenCount - 20)
            throw new InvalidDataException("Wrong expanded range");

        viewer.SetLayoutMode(DiffLayoutMode.Unified);
        viewer.ScrollToLine(3001);
        await Task.Delay(200);
        var unified = list.GetVisualDescendants().OfType<DiffLinePanel>()
            .First(p => p.DataContext is DiffUnifiedLineRow { NewLineNumber: 3001 });
        var block = unified.GetVisualChildren().OfType<SyntaxCodeBlock>().Single();
        if (block.Payload?.Text != "public class Changed {}" || block.Bounds.Width <= 0)
            throw new InvalidDataException("Wrong unified code cell");
        viewer.SetLayoutMode(DiffLayoutMode.Split);
    }

    private static async Task CheckDefinitionNavigationAsync(MainWindowViewModel vm)
    {
        var other = vm.UnstagedFiles.Single(f => f.Model.Path == "Sample01.cs").Model;
        await vm.OpenFileAsync(Target, other, CodeViewMode.Diff);
        var success = AppLocalization.Format("Status_JumpedToSymbol", "Sample00.cs", 1);
        var render = vm.RenderSource;
        Task? switched = null;
        try
        {
            // 在源码加载完成、跳转尚未返回时切换标签，旧跳转不得再写成功提示。
            vm.RenderSource = (_, _, _, _) => switched = vm.OpenFileAsync(Target, other, CodeViewMode.Diff);
            await vm.NavigateToDefinitionAsync(2, 1, "ProbeDestination", Target);
            if (switched is null) throw new InvalidDataException(vm.StatusMessage);
            await switched;
            if (vm.ActiveTab?.File != other || vm.StatusMessage != AppLocalization.GetString("Status_Ready"))
                throw new InvalidDataException("Stale definition navigation");
        }
        finally
        {
            vm.RenderSource = render;
        }

        await vm.NavigateToDefinitionAsync(2, 1, "ProbeDestination", Target);
        if (vm.ActiveTab?.File.Path != "Sample00.cs" || vm.StatusMessage != success)
            throw new InvalidDataException(vm.StatusMessage);
    }

    private static async Task CheckWorkspaceReopenAsync(MainWindowViewModel vm, Border host, string repo)
    {
        var second = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo)!, "second")).FullName;
        RunGit(second, "init", "-q");
        await vm.OpenRepositoryAsync(repo);
        var original = host.Child ?? throw new InvalidDataException("Missing workspace");
        await vm.OpenRepositoryAsync(second);
        if (vm.RepoTabs.Count != 2 || host.Child != original)
            throw new InvalidDataException("Workspace replaced while opening another repository");
        await vm.CloseRepoTabAsync(vm.ActiveRepoTab);
        if (vm.RepoTabs.Count != 1 || host.Child != original || !vm.HasActiveTab)
            throw new InvalidDataException("Lost active workspace while closing another repository");

        await vm.CloseAllRepoTabsAsync();
        await vm.OpenRepositoryAsync(repo);
        await Task.Delay(800);
        if (host.Child is not Grid reopened || reopened == original ||
            reopened.GetControl<Decorator>("DiffHost").Child is not DiffViewerControl diff ||
            diff.GetControl<ListBox>("DiffList").ItemCount == 0)
            throw new InvalidDataException("Missing diff after immediate reopen");
    }

    private static async Task<(int FullCollections, (string Name, WeakReference Control)[] Controls)> ExerciseWorkspaceAsync(
        MainWindowViewModel vm, Border host, string repo, int pass)
    {
        await vm.OpenRepositoryAsync(repo);
        if (vm.UnstagedFiles.Count != 12) throw new InvalidDataException(vm.StatusMessage);
        var grid = host.Child as Grid ?? throw new InvalidDataException("Missing workspace");
        // 模拟屏幕阅读器访问工作区，覆盖自动化树缓存旧节点的情况。
        if (ControlAutomationPeer.CreatePeerForElement(host)?.GetChildren().Count != 1)
            throw new InvalidDataException("Workspace missing from automation tree");
        var viewer = (DiffViewerControl)grid.GetControl<Decorator>("DiffHost").Child!;
        var list = viewer.GetControl<ListBox>("DiffList");
        var sourceHost = grid.GetControl<Decorator>("SourceHost");
        var blameHost = grid.GetControl<Decorator>("BlameHost");
        if (sourceHost.Child != null || blameHost.Child != null)
            throw new InvalidDataException("Unused editors initialized");
        await SnapshotAsync($"open {pass}");
        var files = vm.UnstagedFiles.Select(item => item.Model).ToArray();
        await Task.WhenAll(files.Select(file => vm.OpenFileAsync(Target, file, CodeViewMode.Diff)));
        if (vm.ActiveTab?.File != files[^1]) throw new InvalidDataException("Stale file selection");
        // 像虚拟化容器一样保留旧行，验证它不会继续持有整份高亮数据。
        LineSyntax previous = default;
        foreach (var file in files)
        {
            await vm.OpenFileAsync(Target, file, CodeViewMode.Diff);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (previous.Spans is not null) throw new InvalidDataException("Retained syntax after file switch");
            var changed = list.Items.OfType<DiffSplitLineRow>()
                .Single(row => row.Right.CodePayload?.Text == "public class Changed {}");
            var small = file.Path == "Sample00.cs";
            if (changed.Right.LineNumber != (small ? 101 : 3001) ||
                list.Items.OfType<DiffExpandGapRow>().Count() != 2)
                throw new InvalidDataException($"Wrong diff for {file.Path}");
            if (small && changed.Right.CodePayload?.Syntax.Spans is not { Count: > 0 })
                throw new InvalidDataException("Missing C# syntax");
            previous = changed.Right.CodePayload!.Syntax;
        }
        var sample = files.Single(f => f.Path == "Sample00.cs");
        await vm.OpenFileAsync(Target, sample, CodeViewMode.Source);
        await vm.OpenFileAsync(Target, sample, CodeViewMode.Blame);
        var source = sourceHost.Child!.FindControl<TextEditor>("Editor")!;
        var blame = blameHost.Child!.FindControl<TextEditor>("Editor")!;
        CheckHighlighting(source, blame, 1);
        await vm.OpenFileAsync(Target, sample, CodeViewMode.Diff);
        LineSyntax CurrentSyntax() => list.Items.OfType<DiffSplitLineRow>()
            .Single(row => row.Right.LineNumber == 101).Right.CodePayload!.Syntax;
        var beforeRefresh = CurrentSyntax();
        var syntax = beforeRefresh.Lines ?? throw new InvalidDataException("Missing syntax source");
        var count = syntax.Count;
        _ = syntax[^1];
        if (syntax.Count != count || beforeRefresh.Spans is not { Count: > 0 })
            throw new InvalidDataException("Lost cached syntax after reading the last line");
        viewer.RefreshTheme();
        var beforeClose = CurrentSyntax();
        if (beforeRefresh.Spans is not null || beforeClose.Spans is not { Count: > 0 })
            throw new InvalidDataException("Stale syntax after theme refresh");
        await SnapshotAsync($"switch {pass}");
        (string, WeakReference)[] controls =
        [
            ("Workspace", new(grid)),
            ("Diff", new(viewer)),
            ("Source", new(sourceHost.Child)),
            ("Blame", new(blameHost.Child))
        ];
        var fullCollections = GC.CollectionCount(GC.MaxGeneration);
        await vm.CloseAllRepoTabsAsync();
        CheckHighlighting(source, blame, 0);
        if (beforeClose.Spans is not null) throw new InvalidDataException("Retained syntax after close");
        if (vm.HasRepo || vm.HasActiveTab || list.ItemCount > 0) throw new InvalidDataException(vm.StatusMessage);
        return (fullCollections, controls);
    }

    private static void CheckHighlighting(TextEditor source, TextEditor blame, int expected)
    {
        foreach (var editor in new[] { source, blame })
        {
            if (editor.TextArea.TextView.LineTransformers.OfType<TextMateColoringTransformer>().Count() != expected)
                throw new InvalidDataException($"Expected {expected} TextMate transformer(s) per editor");
        }
    }

    private static async Task SnapshotAsync(string label)
    {
        await Task.Delay(800);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"{label,-12} managed {GC.GetTotalMemory(false) / MiB:F1} MiB, " +
            $"private {process.PrivateMemorySize64 / MiB:F1} MiB, working set {process.WorkingSet64 / MiB:F1} MiB");
    }
}
