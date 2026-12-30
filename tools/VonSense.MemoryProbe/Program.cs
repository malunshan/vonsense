using System.Diagnostics;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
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

internal static partial class Program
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
            if (args is ["--signal-stress"])
            {
                StressSignalsAsync(repo).GetAwaiter().GetResult();
                return;
            }
            if (args is ["--desktop"] or ["--navigation"] or ["--project-map"])
            {
                PrepareDesktopRepo(repo);
                VonSense.App.Program.BuildAvaloniaApp().SetupWithoutStarting();
                using var stop = new CancellationTokenSource();
                var result = new TaskCompletionSource();
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await MeasureDesktopAsync(repo, Path.Combine(temp.FullName, "settings"), args[0]);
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
        var sparse = new FileChangeItem("sparse.txt", null, FileChangeStatus.Modified, false);
        var sparsePath = Path.Combine(repo, sparse.Path);
        var padding = new string('x', 58);
        using (var writer = File.CreateText(sparsePath))
            for (var i = 0; i < 65536; i++) writer.Write($"{i:D5}{padding}\n");
        RunGit(repo, "-c", "core.autocrlf=false", "add", sparse.Path);
        using (var stream = File.OpenWrite(sparsePath))
        {
            stream.Position = 32768 * 64;
            stream.WriteByte((byte)'Y');
        }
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

        async Task SparsePreview(bool deferred)
        {
            var data = await git.GetFilePreviewAsync(repo, Target, sparse, allowDeferredContext: deferred);
            if (data.Diff.Hunks.Count != 1 || (deferred
                ? data.DeferredContext?.NewLineCount != 65536 || data.NewLines.Count != 0 || data.OldLines.Count != 0
                : data.NewLines[32768][0] != 'Y' || data.OldLines[32768][0] == 'Y'))
                throw new InvalidDataException(sparse.Path);
        }

        async Task Search()
        {
            if ((await git.SearchTextAsync(repo, "needle")).Count != 100)
                throw new InvalidDataException("Expected 100 matches");
        }

        await Preview(text);
        await SparsePreview(false);
        await SparsePreview(true);
        await Preview(binary);
        await Search();
        for (var i = 1; i <= 3; i++)
        {
            await MeasureAsync("Diff", () => Preview(text));
            await MeasureAsync("Snapshots", () => SparsePreview(false));
            await MeasureAsync("Deferred", () => SparsePreview(true));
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
        small[50] = "// " + new string('x', 400); // 测试水平滚动与光标独立保存。
        foreach (var file in files) File.WriteAllLines(file, file == files[0] ? small : lines);
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "-c", "user.name=Probe", "-c", "user.email=probe@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-qm", "initial");
        small[100] = lines[3000] = "public class Changed {}";
        foreach (var file in files) File.WriteAllLines(file, file == files[0] ? small : lines);
    }

    private static async Task MeasureDesktopAsync(string repo, string settings, string mode)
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
            if (mode == "--navigation")
            {
                await CheckTabNavigationAsync(window, vm, host, repo, storage, keys);
                return;
            }
            if (mode == "--project-map")
            {
                await CheckProjectMapAsync(window, vm, host, Path.GetDirectoryName(repo)!, storage, keys);
                return;
            }
            // 跳过 glyf 后，首屏可能还没有发生 GC。只在启动采样前主动回收一次。
            await SnapshotAsync("startup", collect: true);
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
            if (OperatingSystem.IsWindows() && LargeObjectHeapMiB(GC.GetGCMemoryInfo()) >= 5)
                throw new InvalidDataException("Expected less than 5 MiB on the LOH after repository close");

            CheckNoSignalScan();
            await CheckWorkspaceReopenAsync(vm, host, repo);
            await CheckDiffRowsAsync(vm, host);
            await CheckDefinitionNavigationAsync(vm);
            await CheckMultiRepoAndVirtualizationAsync(vm, host, storage, repo);
            await CheckSidebarRacesAsync(Path.GetDirectoryName(repo)!, storage, keys);
            await CheckTabNavigationAsync(window, vm, host, repo, storage, keys);
            await CheckProjectMapAsync(window, vm, host, Path.GetDirectoryName(repo)!, storage, keys);
            CheckGrammarBudget();
            CheckLocalizedBindings(window);
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckLocalizedBindings(MainWindow window)
    {
        var caption = window.GetControl<TextBlock>("SearchCaption");
        var query = window.GetControl<QuickOpenOverlay>("QuickOpenOverlay").GetControl<TextBox>("QueryBox");
        var initialMode = AppLocalization.CurrentMode;
        try
        {
            foreach (var mode in new[] { AppLanguageMode.EnUs, AppLanguageMode.ZhCn, AppLanguageMode.EnUs })
            {
                AppLocalization.SetLanguage(mode);
                if (caption.Text != AppLocalization.GetString("Main_CommandBarPlaceholder") ||
                    query.PlaceholderText != AppLocalization.GetString("QuickOpen_Watermark"))
                    throw new InvalidDataException($"Stale localized search text after switching to {mode}");
            }
        }
        finally
        {
            AppLocalization.SetLanguage(initialMode);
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
            expanded.Right.CodePayload.Syntax.Spans is not { Count: > 0 } ||
            expanded.Left.CodePayload?.Syntax.Spans is not { Count: > 0 } ||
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
        await CheckDeferredGapsAsync(viewer, list, vm.RepoPath);
    }

    private static async Task CheckDeferredGapsAsync(DiffViewerControl viewer, ListBox list, string repo)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo)!, "gap-test")).FullName;
        RunGit(folder, "init", "-q");
        var file = new FileChangeItem("Comment.cs", null, FileChangeStatus.Modified, false);
        var path = Path.Combine(folder, file.Path);
        var lines = Enumerable.Range(1, 3000).Select(i => $"// {i} {new string('x', 95)}").ToArray();
        lines[1470] = "/*";
        lines[1499] = "int original = 1;";
        lines[1530] = "*/";
        File.WriteAllLines(path, lines);
        RunGit(folder, "add", file.Path);
        lines[1499] = "int changed = 2;";
        File.WriteAllLines(path, lines);
        var preview = await new GitService().GetFilePreviewAsync(folder, Target, file, allowDeferredContext: true);
        var context = preview.DeferredContext ?? throw new InvalidDataException("Expected bounded diff context");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = context with
        {
            ReadOldLinesAsync = async (start, count, ct) =>
            {
                if (start == 1) await release.Task.WaitAsync(ct);
                return await context.ReadOldLinesAsync(start, count, ct);
            }
        };
        viewer.LoadDiff(preview with { DeferredContext = delayed }, DiffLayoutMode.Split, true, 1500);
        var gaps = list.Items.OfType<DiffExpandGapRow>().ToArray();
        foreach (var gap in gaps)
        {
            list.ScrollIntoView(gap);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var button = list.GetVisualDescendants().OfType<Button>().First(b =>
                Equals(b.DataContext, gap) && Equals(b.Content, AppLocalization.GetString("Diff_ExpandTop20")));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (gap.GapIndex == 0)
            {
                var bottom = list.GetVisualDescendants().OfType<Button>().First(b =>
                    Equals(b.DataContext, gap) && Equals(b.Content, AppLocalization.GetString("Diff_ExpandBottom20")));
                bottom.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
        }
        await WaitForExpansionAsync(1);
        release.SetResult();
        await WaitForExpansionAsync(0);
        var changed = list.Items.OfType<DiffSplitLineRow>().Single(r => r.Right.LineNumber == 1500);
        if (!IsComment(changed.Left) || !IsComment(changed.Right))
            throw new InvalidDataException("Lost block comment state across a hidden range");

        foreach (var clear in new[] { false, true })
        {
            var read = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            CancellationToken token = default;
            var blocked = context with
            {
                ReadOldLinesAsync = (_, _, ct) =>
                {
                    calls++;
                    token = ct;
                    return read.Task;
                }
            };
            viewer.LoadDiff(preview with { DeferredContext = blocked }, DiffLayoutMode.Split, true);
            var gap = list.Items.OfType<DiffExpandGapRow>().First();
            list.ScrollIntoView(gap);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var button = list.GetVisualDescendants().OfType<Button>().First(b =>
                Equals(b.DataContext, gap) && Equals(b.Content, AppLocalization.GetString("Diff_ExpandTop20")));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (clear) viewer.Clear();
            else viewer.LoadDiff(preview, DiffLayoutMode.Split, true);
            read.SetResult(Enumerable.Repeat("stale", 20).ToArray());
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (!token.IsCancellationRequested || calls != 1 ||
                (!clear && list.Items.OfType<DiffExpandGapRow>().First().HiddenCount != gap.HiddenCount))
                throw new InvalidDataException("Stale deferred reads survived a diff change");
        }
        Console.WriteLine("Gap queue passed: 40 lines, independent gaps, reload and clear cancellation");

        viewer.LoadDiff(preview with { DeferredContext = context with { SyntaxPrefix = [] } }, DiffLayoutMode.Split, true);
        if (list.Items.OfType<DiffSplitLineRow>().Single(r => r.Right.LineNumber == 1500)
            .Right.CodePayload?.Syntax.Spans is { Count: > 0 })
            throw new InvalidDataException("Guessing syntax with missing prefix");

        static bool IsComment(DiffSplitCell cell) =>
            cell.CodePayload?.Syntax.Spans is [{ IsItalic: true, Start: 0 } span] && span.Length == cell.CodePayload.Text.Length;

        async Task WaitForExpansionAsync(int index)
        {
            var timeout = Stopwatch.StartNew();
            while (!list.Items.OfType<DiffExpandGapRow>().Any(g =>
                g.GapIndex == index && g.HiddenCount == gaps[index].HiddenCount - (index == 0 ? 40 : 20)))
            {
                if (timeout.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidDataException($"Lost expansion {index}");
                await Task.Delay(30);
            }
        }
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
        if (pass == 1) CheckFontTables();
        var files = vm.UnstagedFiles.Select(item => item.Model).ToArray();
        await Task.WhenAll(files.Select(file => vm.OpenFileAsync(Target, file, CodeViewMode.Diff)));
        if (vm.ActiveTab?.File != files[^1]) throw new InvalidDataException("Stale file selection");
        AssertNoCompactSignals(vm);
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
            if (changed.Right.CodePayload?.Syntax.Spans is not { Count: > 0 })
                throw new InvalidDataException("Missing C# syntax");
            if (!small && changed.Right.CodePayload.Syntax.Lines?.Count > 8)
                throw new InvalidDataException("Folded lines reached the syntax highlighter");
            previous = changed.Right.CodePayload!.Syntax;
        }
        var sample = files.Single(f => f.Path == "Sample00.cs");
        await vm.OpenFileAsync(Target, sample, CodeViewMode.Source);
        var source = sourceHost.Child!.FindControl<TextEditor>("Editor")!;
        CheckHighlighting(source, 1);
        if (pass == 1)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var textView = source.TextArea.TextView;
            if (!textView.VisualLinesValid || textView.VisualLines.Count == 0)
                throw new InvalidDataException("Source text was not laid out");
        }
        await vm.OpenFileAsync(Target, sample, CodeViewMode.Blame);
        var blame = blameHost.Child!.FindControl<TextEditor>("Editor")!;
        CheckHighlighting(source, 0);
        CheckHighlighting(blame, 1);
        await vm.OpenFileAsync(Target, sample, CodeViewMode.Diff);
        CheckHighlighting(source, 0);
        CheckHighlighting(blame, 0);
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
        CheckHighlighting(source, expected);
        CheckHighlighting(blame, expected);
    }

    private static void CheckHighlighting(TextEditor editor, int expected)
    {
        if (editor.TextArea.TextView.LineTransformers.OfType<TextMateColoringTransformer>().Count() != expected)
            throw new InvalidDataException($"Expected {expected} TextMate transformer(s) on editor");
    }

    private static async Task CheckMultiRepoAndVirtualizationAsync(
        MainWindowViewModel vm, Border host, SqliteStorage storage, string firstRepo)
    {
        var rootDir = Path.GetDirectoryName(firstRepo)!;
        var cppRepo = Directory.CreateDirectory(Path.Combine(rootDir, "multi-cpp")).FullName;
        var pyRepo = Directory.CreateDirectory(Path.Combine(rootDir, "multi-py")).FullName;
        RunGit(cppRepo, "init", "-q");
        RunGit(pyRepo, "init", "-q");

        File.WriteAllText(Path.Combine(cppRepo, "main.cpp"), "int main() { return 0; }\n");
        File.WriteAllText(Path.Combine(cppRepo, "app.ts"), "export const answer = 42;\n");
        File.WriteAllText(Path.Combine(cppRepo, "notes.plainext"), "plain text\n");
        RunGit(cppRepo, "add", "--", ".");
        RunGit(cppRepo, "-c", "user.name=Probe", "-c", "user.email=probe@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-qm", "init cpp");
        File.WriteAllText(Path.Combine(cppRepo, "main.cpp"), "int main() { return 1; }\n");
        File.WriteAllText(Path.Combine(cppRepo, "app.ts"), "export const answer = 43;\n");
        File.WriteAllText(Path.Combine(cppRepo, "notes.plainext"), "plain text updated\n");
        for (var i = 0; i < 200; i++)
            File.WriteAllText(Path.Combine(cppRepo, $"Extra{i:D3}.cpp"), $"int fn_{i}() {{ return {i}; }}\n");

        File.WriteAllText(Path.Combine(pyRepo, "app.py"), "def run():\n    return 1\n");
        RunGit(pyRepo, "add", "--", ".");
        RunGit(pyRepo, "-c", "user.name=Probe", "-c", "user.email=probe@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-qm", "init py");
        File.WriteAllText(Path.Combine(pyRepo, "app.py"), "def run():\n    return 2\n");

        await vm.OpenRepositoryAsync(cppRepo);
        if (vm.Commits.Count != 0 || vm.AllBranches.Count != 0 || vm.Stashes.Count != 0)
            throw new InvalidDataException("Eagerly loaded hidden sidebar data in WorkingTree mode");
        if (vm.UnstagedFiles.Count < 200)
            throw new InvalidDataException($"Expected >= 200 unstaged files, got {vm.UnstagedFiles.Count}");

        await Task.Delay(200);
        var unstagedList = ((Grid)host.Child!).GetControl<ListBox>("UnstagedList");
        var realized = unstagedList.GetRealizedContainers().Count();
        if (realized == 0 || realized >= 80)
            throw new InvalidDataException($"UnstagedList virtualization failed: realized {realized} / {vm.UnstagedFiles.Count}");

        await vm.OpenRepositoryAsync(pyRepo);
        if (vm.RepoTabs.Count < 3) throw new InvalidDataException("Expected 3 open repository tabs");

        var fullBeforeSwitch = GC.CollectionCount(GC.MaxGeneration);
        await vm.SelectRepoTabAsync(vm.RepoTabs[0]);
        await vm.SelectRepoTabAsync(vm.RepoTabs[1]);
        await vm.SelectRepoTabAsync(vm.RepoTabs[2]);

        var timeout = Stopwatch.StartNew();
        while (GC.CollectionCount(GC.MaxGeneration) == fullBeforeSwitch)
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(5))
                throw new InvalidDataException("Missing repo-switch memory trim collection");
            await Task.Delay(50);
        }

        // 验证切到历史模式与分支菜单时按需加载正常。
        vm.Mode = SidebarMode.HistoryLog;
        timeout.Restart();
        while (vm.Commits.Count == 0)
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(5))
                throw new InvalidDataException("Lazy history log load timed out");
            await Task.Delay(30);
        }
        await vm.EnsureBranchesLoadedAsync();
        if (vm.LocalBranches.Count == 0)
            throw new InvalidDataException("Lazy branch load returned no branches");

        // 验证切仓后不串台分支引用与提交草稿，且切回无活动页仓库仍加载批注。
        vm.CommitMessage = "py draft";
        vm.IsAmend = true;
        var pyTab = vm.ActiveRepoTab!;
        var cppTab = vm.RepoTabs.Single(t => string.Equals(t.RepoPath, cppRepo, StringComparison.OrdinalIgnoreCase));
        var now = DateTimeOffset.UtcNow;
        await storage.UpsertReviewCommentAsync(new ReviewComment(
            "probe-comment-1", pyRepo, "working-tree", "app.py",
            1, 1, DiffSide.Right, ReviewSeverity.Suggestion, "check return", now, now));
        await vm.CloseTabCommand.ExecuteAsync(vm.ActiveTab);
        if (vm.ActiveTab is not null) throw new InvalidDataException("Expected no active tab on pyRepo");

        await vm.SelectRepoTabAsync(cppTab);
        if (vm.CompareBaseBranch is not null || vm.CompareTargetBranch is not null ||
            !string.IsNullOrEmpty(vm.CommitMessage) || vm.IsAmend)
            throw new InvalidDataException("Leaked branch selection or commit draft across repositories");

        // 验证源码视图内直接跨语言切换（.cpp -> .ts -> 无语法）正常切换与卸载。
        var cppFile = vm.UnstagedFiles.Single(f => f.Path == "main.cpp").Model;
        var tsFile = vm.UnstagedFiles.Single(f => f.Path == "app.ts").Model;
        var plainFile = vm.UnstagedFiles.Single(f => f.Path == "notes.plainext").Model;
        await vm.OpenFileAsync(Target, cppFile, CodeViewMode.Source);
        var sourceEditor = ((Grid)host.Child!).GetControl<Decorator>("SourceHost").Child!.FindControl<TextEditor>("Editor")!;
        CheckHighlighting(sourceEditor, 1);
        await vm.OpenFileAsync(Target, tsFile, CodeViewMode.Source);
        CheckHighlighting(sourceEditor, 1);
        await vm.OpenFileAsync(Target, plainFile, CodeViewMode.Source);
        CheckHighlighting(sourceEditor, 0);

        await vm.SelectRepoTabAsync(pyTab);
        if (vm.CommitMessage != "py draft" || !vm.IsAmend)
            throw new InvalidDataException("Lost commit draft after switching back to repository");
        if (vm.TargetComments.Count != 1)
            throw new InvalidDataException($"Expected 1 working-tree comment on tabless repo, got {vm.TargetComments.Count}");

        await SnapshotAsync("multi-repo");
        await vm.CloseAllRepoTabsAsync();
        await SnapshotAsync("multi-close");
    }

    private static void CheckGrammarBudget()
    {
        var syntax = new SyntaxHighlightService();
        var pending = syntax.TokenizeLines("first.cs", ["// retained"]);
        var editor = new TextEditor();
        SyntaxHighlightService.EditorHighlightSession? session = null;
        try
        {
            foreach (var ext in new[] { "cs", "py", "js", "ts", "cpp", "java", "go", "rs", "json", "html", "css", "sql" })
            {
                var file = "test." + ext;
                syntax.ApplyEditorLanguage(editor, ref session, file);
                var lines = syntax.TokenizeLines(file, ["value"]);
                if (session is null || lines.Count != 1 || syntax.CachedGrammarCount is < 1 or > 2)
                    throw new InvalidDataException($"Unexpected grammar count for {ext}: {syntax.CachedGrammarCount}");
            }
            if (pending[0].Count == 0) throw new InvalidDataException("Eviction invalidated deferred syntax");
            syntax.TrimRegistryCaches(1);
            if (syntax.CachedGrammarCount != 0) throw new InvalidDataException("Registry trim failed");
            var retained = session;
            syntax.ApplyEditorLanguage(editor, ref session, "another.sql");
            if (session != retained || syntax.CachedGrammarCount != 0)
                throw new InvalidDataException("Unchanged editor reloaded trimmed grammar");
            Console.WriteLine("Grammar budget passed for 12 languages, retained syntax and unchanged editor");
        }
        finally
        {
            SyntaxHighlightService.UninstallFromEditor(editor, ref session);
        }
    }

    private static async Task SnapshotAsync(string label, bool collect = false)
    {
        await Task.Delay(800);
        if (collect) GC.Collect();
        // 用同一次 GC 的存活字节和 LOH 大小。紧缩后 GetTotalMemory(false) 可能低估甚至返回负数。
        var info = GC.GetGCMemoryInfo();
        var managed = (info.HeapSizeBytes - info.FragmentedBytes) / MiB;
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"{label,-12} managed {managed:F1} MiB, LOH {LargeObjectHeapMiB(info):F1} MiB, " +
            $"private {process.PrivateMemorySize64 / MiB:F1} MiB, working set {process.WorkingSet64 / MiB:F1} MiB");
    }

    private static double LargeObjectHeapMiB(GCMemoryInfo info) =>
        info.GenerationInfo[GC.MaxGeneration + 1].SizeAfterBytes / MiB;

    private static void CheckFontTables()
    {
        foreach (var weight in new[] { FontWeight.Normal, FontWeight.Bold })
        {
            Check(new Typeface(CodeFontService.BundledFontFamily, weight: weight).GlyphTypeface, "Abc");
            if (OperatingSystem.IsWindows() &&
                FontManager.Current.TryGetGlyphTypeface(new Typeface("Microsoft YaHei UI", weight: weight), out var face))
                Check(face, "A中文");
        }

        static void Check(GlyphTypeface face, string text)
        {
            using var shaped = TextShaper.Current.ShapeText(text, new TextShaperOptions(face));
            if (shaped.Length != text.Length) throw new InvalidDataException("Unexpected shaped glyph count");
            for (var i = 0; i < shaped.Length; i++)
            {
                var glyph = shaped[i];
                if (glyph.GlyphIndex == 0 || glyph.GlyphAdvance <= 0 ||
                    !face.TryGetGlyphMetrics(glyph.GlyphIndex, out var metrics) ||
                    metrics.Width != 0 || metrics.AdvanceWidth == 0)
                    throw new InvalidDataException($"Glyph metric fallback failed for {face.FamilyName} {face.Weight}");
            }
            Console.WriteLine($"{face.FamilyName} {face.Weight}: shaping and glyph metrics passed for {text}");
        }
    }
}
