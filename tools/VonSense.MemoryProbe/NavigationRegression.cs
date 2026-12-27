using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using VonSense.App.Controls;
using VonSense.App.ViewModels;
using VonSense.App.Views;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence;
using VonSense.Storage;

internal static partial class Program
{
    private static async Task CheckTabNavigationAsync(MainWindow window, MainWindowViewModel vm, Border host, string repo,
        SqliteStorage storage, KeybindingStore keys)
    {
        await vm.OpenRepositoryAsync(repo);
        var owner = vm.ActiveRepoTab!;
        var grid = (Grid)host.Child!;
        var a = vm.UnstagedFiles.Single(f => f.Path == "Sample00.cs").Model;
        var b = vm.UnstagedFiles.Single(f => f.Path == "Sample01.cs").Model;
        foreach (var mode in new[] { CodeViewMode.Diff, CodeViewMode.Source, CodeViewMode.Blame })
        {
            await vm.OpenFileAsync(Target, a, mode);
            var tab = vm.ActiveTab!;
            await LayoutAsync();
            var viewer = grid.GetControl<Decorator>($"{mode}Host").Child!;
            if (viewer is DiffViewerControl diff)
            {
                var list = diff.GetControl<ListBox>("DiffList");
                var gap = list.Items.OfType<DiffExpandGapRow>().First();
                var all = list.GetVisualDescendants().OfType<Button>().First(btn =>
                    ReferenceEquals(btn.DataContext, gap) &&
                    Equals(btn.Content, AppLocalization.Format("Diff_ExpandAllLines", gap.HiddenCount)));
                all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitAsync(() => list.Items.OfType<DiffSplitLineRow>().Any(r => r.Right.LineNumber == 29));
                await LayoutAsync();
                list.SelectedItem = list.Items.OfType<DiffSplitLineRow>().Single(row => row.Right.LineNumber == 101);
                await LayoutAsync();
                list.FindDescendantOfType<ScrollViewer>()!.Offset = new Vector(0, 784);
            }
            else
            {
                var editor = viewer.GetControl<TextEditor>("Editor");
                editor.TextArea.Caret.Line = 2;
                editor.TextArea.Caret.Column = 4;
                await LayoutAsync();
                var scroll = editor.FindDescendantOfType<ScrollViewer>()!;
                scroll.Offset = new Vector(0, 784);
                await LayoutAsync();
                scroll.Offset = new Vector(135, 784);
            }
            await LayoutAsync();
            var before = vm.CaptureViewport!(mode);
            if (before is null || before.FirstLine < 10 || mode != CodeViewMode.Diff && before.HorizontalOffset < 100)
                throw new InvalidDataException($"No scroll in {mode}: {before}");
            await vm.OpenFileAsync(Target, b, CodeViewMode.Diff);
            await vm.SelectTabCommand.ExecuteAsync(tab);
            await LayoutAsync();
            var after = vm.CaptureViewport(mode);
            if (after is null || before.FirstLine != after.FirstLine ||
                Math.Abs(before.VerticalOffset - after.VerticalOffset) > 1 ||
                Math.Abs(before.HorizontalOffset - after.HorizontalOffset) > 1 ||
                before.CaretLine != after.CaretLine || before.CaretColumn != after.CaretColumn ||
                before.SelectedLine != after.SelectedLine || before.SelectedSide != after.SelectedSide ||
                vm.CurrentViewMode != mode || vm.ActiveTab != tab)
                throw new InvalidDataException($"Lost {mode} viewport: {before} -> {after} ({vm.StatusMessage})");
            Console.WriteLine($"  {mode} A-B-A: first={after.FirstLine} offset={after.VerticalOffset:F2} horizontal={after.HorizontalOffset:F2} caret={after.CaretLine}");
            if (mode == CodeViewMode.Diff) await CheckChangeEntryAsync(tab, after);
        }

        // 模拟重命名前的 previous 元数据，实际读取测试仓库另一条路径的历史内容。
        var blameTab = vm.ActiveTab!;
        var line = (await new GitService().GetBlameAsync(repo, null, a.Path)).Lines[1];
        await vm.ReblameParentAsync(line with { PreviousCommitSha = line.CommitSha, PreviousFilePath = b.Path });
        await LayoutAsync();
        var blameEditor = grid.GetControl<Decorator>("BlameHost").Child!.GetControl<TextEditor>("Editor");
        blameEditor.FindDescendantOfType<ScrollViewer>()!.Offset = new Vector(0, 6000);
        await LayoutAsync();
        var parent = vm.CaptureViewport!(CodeViewMode.Blame)!;
        await vm.OpenChangeAsync(Target, b);
        await vm.SelectTabCommand.ExecuteAsync(blameTab);
        await LayoutAsync();
        if (blameTab.Blame?.Revision != line.CommitSha || blameTab.Blame.Path != b.Path ||
            blameTab.Blame.Trail.Count != 1 || parent.FirstLine < 210 ||
            vm.CaptureViewport(CodeViewMode.Blame)?.FirstLine != parent.FirstLine)
            throw new InvalidDataException("Lost parent revision, path, trail or viewport after switching tabs");
        await vm.ReblameBackAsync();
        await LayoutAsync();
        if (blameTab.Blame?.Path != a.Path || blameTab.Blame.Trail.Count != 0 ||
            vm.CaptureViewport(CodeViewMode.Blame)?.FirstLine > 5)
            throw new InvalidDataException("Parent revision viewport leaked into child");
        Console.WriteLine("  blame: previous path, parent viewport and return passed");

        await vm.OpenChangeAsync(Target, b);
        await QuickOpenAsync(b.Path, false);
        if (vm.CurrentViewMode != CodeViewMode.Diff || vm.ActiveTab!.IsPreview)
            throw new InvalidDataException("File-only search replaced an existing permanent Diff");
        await vm.OpenSearchResultsAsync(new(owner.Session, Target, DiffSide.Right), [(a.Path, 117)]);
        var source = (SourceViewerControl)grid.GetControl<Decorator>("SourceHost").Child!;
        if (source.CurrentLine != 117) throw new InvalidDataException("Saved viewport overrode explicit line");
        await vm.GoBackCommand.ExecuteAsync(null);
        if (vm.ActiveTab?.File != b || vm.CurrentViewMode != CodeViewMode.Diff)
            throw new InvalidDataException("History lost original Diff metadata");
        await vm.GoForwardCommand.ExecuteAsync(null);
        if (vm.ActiveTab?.File != a || source.CurrentLine != 117)
            throw new InvalidDataException("History lost explicit source line");
        await vm.OpenChangeAsync(Target, b);
        await QuickOpenAsync("Sample02.cs", false);
        var preview = vm.ActiveTab!;
        if (!preview.IsPreview) throw new InvalidDataException("Expected preview from Enter");
        await QuickOpenAsync("Sample03.cs", false);
        var origin = vm.ActiveTab!;
        if (!origin.IsPreview || vm.OpenTabs.Contains(preview))
            throw new InvalidDataException("Preview slot was not replaced");
        await QuickOpenAsync("Sample04.cs", true);
        if (vm.ActiveTab!.IsPreview || origin.IsPreview || !vm.OpenTabs.Contains(origin))
            throw new InvalidDataException("Primary+Enter must keep both endpoints");
        var kept = vm.ActiveTab;
        var render = vm.RenderSource;
        var rendered = new List<string>();
        try
        {
            vm.RenderSource = (path, content, diff, line) =>
            {
                rendered.Add(path);
                render!(path, content, diff, line);
            };
            var overlay = window.GetControl<QuickOpenOverlay>("QuickOpenOverlay");
            await vm.OpenQuickOpenWithQueryAsync("Sample");
            var list = overlay.GetControl<ListBox>("ResultList");
            await WaitAsync(() => list.ItemCount == 12);
            list.SelectedItems!.Clear();
            foreach (var name in new[] { "Sample05.cs", "Sample06.cs", "Sample07.cs" })
                list.SelectedItems.Add(list.Items.OfType<QuickOpenEntry>().Single(e => e.FilePath == name));
            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await WaitAsync(() => rendered.Count > 0);
            if (!rendered.SequenceEqual(["Sample07.cs"]) || vm.OpenTabs.Any(t => t.IsPreview) ||
                vm.OpenTabs.Count(t => t.File.Path is "Sample05.cs" or "Sample06.cs") != 2)
                throw new InvalidDataException("Batch opened intermediate documents");
        }
        finally { vm.RenderSource = render; }
        var history = owner.NavHistory.Current;
        Press(Key.Tab, KeyModifiers.Control);
        Press(Key.Tab, KeyModifiers.Control);
        if (vm.ActiveTab?.File.Path != "Sample05.cs") throw new InvalidDataException("MRU cycle bounced");
        Press(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);
        if (vm.ActiveTab?.File.Path != "Sample06.cs" || owner.NavHistory.Current != history)
            throw new InvalidDataException("Reverse MRU failed or changed location history");
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.LeftCtrl });
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        Press(Key.PageDown, primary);
        if (vm.ActiveTab?.File.Path != "Sample07.cs") throw new InvalidDataException("Next tab shortcut failed");
        Press(Key.PageUp, primary);
        if (vm.ActiveTab?.File.Path != "Sample06.cs") throw new InvalidDataException("Previous tab shortcut failed");
        await QuickOpenAsync("Sample08.cs", false);
        Press(Key.Enter, primary | KeyModifiers.Shift);
        if (vm.ActiveTab!.IsPreview) throw new InvalidDataException("Pin shortcut failed");
        vm.UnstagedFiles.Single(f => f.Path == "Sample09.cs").SetReviewedSilently(true);
        Press(Key.N, KeyModifiers.Alt);
        if (vm.ActiveTab?.File.Path != "Sample10.cs") throw new InvalidDataException("Did not skip reviewed file");
        vm.ApplySettings(vm.Settings with { UsePreviewTabs = false });
        await QuickOpenAsync("Sample11.cs", false);
        if (vm.ActiveTab!.IsPreview) throw new InvalidDataException("Disabled preview setting ignored");
        vm.ApplySettings(vm.Settings with { UsePreviewTabs = true });
        await LayoutAsync();
        var tabs = grid.GetControl<ItemsControl>("CodeTabs");
        var strip = tabs.FindAncestorOfType<ScrollViewer>()!;
        var currentTab = tabs.ContainerFromItem(vm.ActiveTab)!;
        var x = currentTab.TranslatePoint(default, strip)?.X;
        if (x is null or < -1 || x + currentTab.Bounds.Width > strip.Bounds.Width + 1)
            throw new InvalidDataException($"Tab outside strip: {x} + {currentTab.Bounds.Width} of {strip.Bounds.Width}");
        await vm.SelectTabCommand.ExecuteAsync(kept);
        Console.WriteLine("  quick open: preview replace, keep both, preserve Diff, single batch render, MRU passed");

        var second = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo)!, "nav-second")).FullName;
        RunGit(second, "init", "-q");
        File.WriteAllText(Path.Combine(second, "Other.txt"), "other repository");
        await vm.OpenRepositoryAsync(second);
        var other = vm.ActiveRepoTab!;
        await Task.WhenAll(vm.SelectRepoTabAsync(owner), vm.SelectRepoTabAsync(other));
        await vm.OpenSearchResultsAsync(new(owner.Session, Target, DiffSide.Right), [(a.Path, 5)]);
        if (vm.ActiveRepoTab != other || vm.ActiveTab?.File.Path != "Other.txt")
            throw new InvalidDataException("Stale search switched repositories");
        await vm.SelectRepoTabAsync(owner);
        if (vm.ActiveTab != kept || vm.ActiveTab.File.Path != "Sample04.cs")
            throw new InvalidDataException("Lost active tab on repository switch");
        await vm.CloseAllRepoTabsAsync();
        if (host.Child is not null || vm.OpenTabs.Count != 0 || vm.ActiveTab is not null ||
            owner.RecentTabs.Count != 0 || owner.OpenTabs.Count != 0 || other.RecentTabs.Count != 0)
            throw new InvalidDataException("Navigation state survived repository close");
        Console.WriteLine("  tab navigation: repository switch, stale session rejection and cleanup passed");
        await CheckClosingDuringNavigationAsync(repo, storage, keys);

        void Press(Key key, KeyModifiers modifiers)
        {
            var e = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
            window.RaiseEvent(e);
            if (!e.Handled) throw new InvalidDataException($"Shortcut not handled: {modifiers} + {key}");
        }

        async Task QuickOpenAsync(string path, bool keep)
        {
            var overlay = window.GetControl<QuickOpenOverlay>("QuickOpenOverlay");
            await vm.OpenQuickOpenWithQueryAsync(path);
            var query = overlay.GetControl<TextBox>("QueryBox");
            await WaitAsync(() => overlay.GetControl<ListBox>("ResultList").SelectedItem is QuickOpenEntry e && e.FilePath == path);
            var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            query.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = keep ? primary : KeyModifiers.None
            });
            await WaitAsync(() => !overlay.IsVisible && vm.ActiveTab?.File.Path == path);
            await LayoutAsync();
        }

        static async Task LayoutAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(80);
        }

        static async Task WaitAsync(Func<bool> condition)
        {
            for (var i = 0; i < 200; i++)
            {
                if (condition()) return;
                await Task.Delay(25);
            }
            throw new InvalidDataException("Timed out waiting for tab navigation");
        }

        async Task CheckChangeEntryAsync(CodeTabViewModel tab, ReadingViewportAnchor saved)
        {
            var diff = (DiffViewerControl)grid.GetControl<Decorator>("DiffHost").Child!;
            var rows = diff.GetControl<ListBox>("DiffList");
            var now = DateTimeOffset.UtcNow;
            var comment = new ReviewComment("navigation-anchor", vm.RepoPath, "working-tree", a.Path, 88, 88,
                DiffSide.Right, ReviewSeverity.Question, "context", now, now);
            await storage.UpsertReviewCommentAsync(comment);
            var renderDiff = vm.RenderDiff!;
            var initiallyHidden = false;
            try
            {
                // 带批注的 Diff 使用完整原文。锚点所在的折叠段在批注行之前。
                vm.RenderDiff = (preview, layout, working, focus, comments, summary) =>
                {
                    renderDiff(preview, layout, working, focus, comments, summary);
                    initiallyHidden = preview.DeferredContext is null && comments.Any(c => c.Id == comment.Id) &&
                        !rows.Items.OfType<DiffSplitLineRow>().Any(r => r.Right.LineNumber == saved.FirstLine);
                };
                await OpenSourceAsync(DiffSide.Left);
                await vm.OpenChangeAsync(Target, a);
                await LayoutAsync();
                var restored = rows.Items.OfType<DiffSplitLineRow>().Single(r => r.Right.LineNumber == saved.FirstLine);
                if (!initiallyHidden || !AtSavedDiff() ||
                    restored.Right.CodePayload?.Text != $"// example line {saved.FirstLine - 1}" ||
                    !rows.Items.OfType<DiffInlineCommentRow>().Any(r => r.Comment.Id == comment.Id))
                    throw new InvalidDataException($"Lost commented Diff after left source: {saved} -> {diff.CaptureViewport()}");
            }
            finally
            {
                vm.RenderDiff = renderDiff;
                await storage.DeleteReviewCommentAsync(comment.Id);
            }

            await OpenSourceAsync(DiffSide.Right);
            await LayoutAsync();
            var changes = grid.GetControl<ListBox>("UnstagedList");
            var selected = changes.ContainerFromItem(changes.SelectedItem!)!;
            var pointer = new PointerEventArgs(InputElement.PointerReleasedEvent, selected, new Pointer(1, PointerType.Mouse, true),
                window, default, 0, new PointerPointProperties(), KeyModifiers.None);
            selected.RaiseEvent(new TappedEventArgs(InputElement.TappedEvent, pointer));
            await WaitAsync(AtSavedDiff);

            // 从列表末项跳转到尚未审查的首项，另一侧源码不能覆盖已保存的 Diff 位置。
            await OpenSourceAsync(DiffSide.Left);
            var last = vm.UnstagedFiles[^1].Model;
            await vm.OpenChangeAsync(Target, last);
            Press(Key.N, KeyModifiers.Alt);
            await WaitAsync(AtSavedDiff);
            await vm.CloseTabCommand.ExecuteAsync(vm.OpenTabs.Single(t => t.File.Path == last.Path));
            Console.WriteLine("  change entry: left/right source, selected row tap, Alt+N and non-deferred comment gap passed");

            async Task OpenSourceAsync(DiffSide side)
            {
                await vm.OpenSearchResultsAsync(new(owner.Session, Target, side), [(a.Path, 117)]);
                if (vm.ActiveTab != tab || tab.ViewMode != CodeViewMode.Source || tab.Side != side)
                    throw new InvalidDataException($"Expected source on {side}");
            }

            bool AtSavedDiff() => vm.ActiveTab == tab && vm.IsDiffView && tab.ViewMode == CodeViewMode.Diff &&
                tab.Side == DiffSide.Right && !tab.IsPreview && diff.CaptureViewport() is { } current &&
                current.FirstLine == saved.FirstLine && current.SelectedLine == saved.SelectedLine &&
                Math.Abs(current.VerticalOffset - saved.VerticalOffset) <= 1;
        }
    }

    private static async Task CheckClosingDuringNavigationAsync(string repo, SqliteStorage storage, KeybindingStore keys)
    {
        var git = CreateDelayedGit();
        var delayed = (DelayedGit)git;
        using var vm = new MainWindowViewModel(git, storage, keys, new NullSymbolService());
        await vm.InitializeAsync([repo]);
        var file = vm.UnstagedFiles.First().Model;
        var document = await git.GetBlameAsync(repo, null, file.Path);
        var line = document.Lines[1];
        foreach (var closeAll in new[] { true, false })
        {
            if (closeAll) await vm.OpenChangeAsync(Target, vm.UnstagedFiles[1].Model);
            await vm.OpenFileAsync(Target, file, CodeViewMode.Blame);
            var renders = 0;
            var resets = 0;
            vm.RenderBlame = (_, _) => renders++;
            vm.UpdateBlameTrailUI = (trail, revision, path) =>
            {
                if (trail.Count == 0 && revision is null && path is null) resets++;
            };
            var blame = delayed.Blame = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var files = delayed.Files = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var load = vm.ReblameParentAsync(line with { PreviousCommitSha = line.CommitSha });
            var owner = vm.ActiveRepoTab!;
            var search = vm.OpenSearchResultsAsync(new(owner.Session, new SingleCommitTarget(line.CommitSha),
                DiffSide.Right), [(file.Path, 5)]);
            if (load.IsCompleted || search.IsCompleted || !delayed.BlameToken.CanBeCanceled || !delayed.FilesToken.CanBeCanceled)
                throw new InvalidDataException("Expected pending Blame and navigation requests");
            if (closeAll) await vm.CloseAllTabsCommand.ExecuteAsync(null);
            else await vm.CloseTabCommand.ExecuteAsync(vm.ActiveTab);

            // 即使 Git 忽略取消并晚到，关闭后也不能重新激活文件或恢复父提交。
            blame.SetResult(document);
            files.SetResult([file]);
            await Task.WhenAll(load, search);
            delayed.Blame = null;
            delayed.Files = null;
            if (!delayed.BlameToken.IsCancellationRequested || !delayed.FilesToken.IsCancellationRequested ||
                resets != 1 || renders != 0 || vm.ActiveTab is not null || vm.OpenTabs.Count != 0 || owner.RecentTabs.Count != 0)
                throw new InvalidDataException($"Late navigation after close (all={closeAll}, resets={resets}, renders={renders})");
        }
        await vm.CloseAllRepoTabsAsync();
        Console.WriteLine("  close last/all: pending navigation and Blame cancelled, late results ignored, trail reset once");
    }
}
