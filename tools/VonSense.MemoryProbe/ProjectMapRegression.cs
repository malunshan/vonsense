using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using VonSense.App.Controls;
using VonSense.App.ViewModels;
using VonSense.App.Views;
using VonSense.Core.Models;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Storage;

internal static partial class Program
{
    private static async Task CheckProjectMapAsync(
        MainWindow window,
        MainWindowViewModel vm,
        Border host,
        string rootDir,
        SqliteStorage storage,
        KeybindingStore keys)
    {
        await CheckCompactSignalsAsync(vm, host, rootDir);
        var mapRepo = PrepareProjectMapRepo(Path.Combine(rootDir, "map-repo"));
        var bigRepo = PrepareLargeModuleRepo(Path.Combine(rootDir, "map-big-repo"));
        var cpp20Repo = PrepareCpp20ModulesRepo(Path.Combine(rootDir, "map-cpp20-repo"));

        var (fullBefore, controls) = await ExerciseProjectMapFlowAsync(window, vm, host, mapRepo, bigRepo, cpp20Repo, storage);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(900);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var sw = Stopwatch.StartNew();
        while (GC.CollectionCount(GC.MaxGeneration) - fullBefore < 2)
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(5))
                throw new InvalidDataException("Missing second full GC after repository close");
            await Task.Delay(50);
        }

        var alive = controls.Where(c => c.Ref.IsAlive).Select(c => c.Name).ToArray();
        if (alive.Length > 0)
            throw new InvalidDataException($"Still rooted after repository close: {string.Join(", ", alive)}");

        Console.WriteLine("  project-map rapid repo switch cancellation & close GC release passed");
    }

    private static async Task<(int FullBefore, (string Name, WeakReference Ref)[] Controls)> ExerciseProjectMapFlowAsync(
        MainWindow window,
        MainWindowViewModel vm,
        Border host,
        string mapRepo,
        string bigRepo,
        string cpp20Repo,
        SqliteStorage storage)
    {
        await vm.CloseAllRepoTabsAsync();
        await vm.OpenRepositoryAsync(mapRepo);
        var grid = (Grid)host.Child!;

        // 1. 干净仓库打开项目地图 -> 自动进入整仓全貌
        if (!vm.WorkingTreeClean) throw new InvalidDataException("Expected clean map repo initially");
        await vm.OpenProjectMapAsync();
        await WaitMapReadyAsync(vm);
        if (!vm.IsProjectMapActive || vm.ProjectMap.FocusChangedOnly || vm.ProjectMap.ViewGraph is null)
            throw new InvalidDataException("Clean repository should default to full overview mode");
        var overviewNodes = vm.ProjectMap.ViewGraph.Nodes.Count;
        var drawer = grid.GetControl<ProjectDrawerControl>("ProjectDrawerControl");
        await CheckSignalInteractionAsync(vm, storage, mapRepo, drawer);
        await CheckSyntaxDetailsAsync(vm, drawer);
        if (overviewNodes < 3) throw new InvalidDataException($"Expected >= 3 modules, got {overviewNodes}");
        Console.WriteLine($"  project-map clean overview: {overviewNodes} modules, {vm.ProjectMap.ViewGraph.Edges.Count} edges");

        var map = vm.ProjectMap;
        var panel = vm.ProjectDrawer;
        var canvas = ((ProjectMapControl)grid.GetControl<Decorator>("ProjectMapHost").Child!).CanvasControl;
        var hit = map.Layout!.Nodes.Single(n => n.Node.DisplayName == "Core");
        var badges = map.Present(new(hit.Node.Kind, hit.Node.Path)).Badges;
        var icon = new Point(hit.X + SignalBadgeLayout.Left(hit.Node.Kind, badges.Length) + 4,
            hit.Y + SignalBadgeLayout.Top(hit.Node.Kind) + 4);
        var body = new Point(hit.X + 2, hit.Y + 2);
        if (!hit.IsInCycle || canvas.NodeTip(hit, icon) != badges[0].Tip ||
            canvas.NodeTip(hit, body) != map.CycleTip(hit.Node.Id))
            throw new InvalidDataException("Cycle and signal hover priority failed");
        map.UseSignalListCommand.Execute(null);
        if (!map.ListNodes.Single(n => n.Model.Id == hit.Node.Id).HasCycle)
            throw new InvalidDataException("Manual list lost cycle");
        map.UseSignalListCommand.Execute(null);
        panel.ActiveTab = ProjectDrawerTab.Evidence;
        map.SelectNode(hit.Node);
        if (!panel.ShowCycleLink) throw new InvalidDataException("Missing cycle link");
        panel.SwitchToRelationsTabCommand.Execute(null);
        var language = AppLocalization.CurrentMode;
        try
        {
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            map.RefreshLocalization();
            panel.RefreshLocalization();
            var english = (panel.MemberTitle, panel.CyclePathText, panel.CycleEdgeTitle, canvas.NodeTip(hit, body));
            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            map.RefreshLocalization();
            panel.RefreshLocalization();
            if (english.MemberTitle == panel.MemberTitle || english.CyclePathText == panel.CyclePathText ||
                english.CycleEdgeTitle == panel.CycleEdgeTitle || english.Item4 == canvas.NodeTip(hit, body))
                throw new InvalidDataException("Cycle localization failed");
        }
        finally
        {
            AppLocalization.SetLanguage(language);
            map.RefreshLocalization();
            panel.RefreshLocalization();
        }
        panel.CycleDependencies[0].Open.Execute(null);
        if (panel.CycleReturnId != hit.Node.Id || panel.ActiveTab != ProjectDrawerTab.Evidence)
            throw new InvalidDataException("Cycle edge did not open evidence");
        panel.ReturnCycleCommand.Execute(null);
        if (panel.ActiveTab != ProjectDrawerTab.Relations || !panel.HasCycle || map.SelectedNodeId != hit.Node.Id)
            throw new InvalidDataException("Return to cycle failed");
        panel.CycleDependencies[0].Open.Execute(null);
        map.SelectEdge(map.ViewGraph!.Edges[0]);
        if (panel.CycleReturnId != null) throw new InvalidDataException("Ordinary edge retained a cycle return");
        map.SelectNode(hit.Node);
        panel.CycleDependencies[0].Open.Execute(null);
        await map.RebuildViewAndLayoutAsync();
        if (panel.CycleReturnId != null) throw new InvalidDataException("New graph retained a cycle return");
        map.SelectNode(hit.Node);
        // On narrow desktops the window consumes the first Escape to close the overlay.
        if (vm.IsProjectDrawerVisible && vm.IsProjectDrawerOverlayMode?.Invoke() == true)
        {
            canvas.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            if (vm.IsProjectDrawerVisible || !panel.HasCycle)
                throw new InvalidDataException("Overlay Escape should close only the drawer.");
        }
        canvas.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        if (panel.HasCycle) throw new InvalidDataException("Escape left cycle visible");
        map.SelectNode(hit.Node);
        map.SelectNode(null);
        if (panel.HasCycle) throw new InvalidDataException("Empty selection left cycle visible");
        panel.ActiveTab = ProjectDrawerTab.Directory;
        File.WriteAllText(Path.Combine(mapRepo, "src", "Core", "Core.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        // 2. 产生变更后刷新 -> 自动切换变更聚焦（含变更模块 + 直接上游复核候选）
        File.WriteAllText(
            Path.Combine(mapRepo, "src", "Core", "Model.cs"),
            "namespace MapDemo.Core;\npublic sealed class Model { public int Version => 2; public string Tag => \"changed\"; }\n",
            new UTF8Encoding(false));
        await vm.RefreshWorkingTreeAsync();
        if (vm.UnstagedFiles.Count == 0) throw new InvalidDataException("Expected unstaged modification in Core/Model.cs");
        vm.ActiveRepoTab!.ProjectMapState.FocusChangedOnly = null;
        vm.ActiveRepoTab!.ProjectMapState.WorkingTreeGeneration++;
        await vm.LoadProjectMapAsync(forceRebuild: true);
        // A watcher event can supersede the explicit build before its debounced replacement starts.
        await WaitConditionAsync(() => !vm.ProjectMap.IsLoading &&
            vm.ProjectMap.Snapshot?.SnapshotKey?.WorkingTreeGeneration == vm.ActiveRepoTab!.ProjectMapState.WorkingTreeGeneration);
        await WaitMapReadyAsync(vm);
        if (!vm.ProjectMap.FocusChangedOnly || !vm.ProjectMap.HasAnyChanges)
            throw new InvalidDataException(
                $"Dirty repository should default to changed focus mode (focus={vm.ProjectMap.FocusChangedOnly}, hasChanges={vm.ProjectMap.HasAnyChanges}, status={vm.ProjectMap.Snapshot?.Coverage.Status}, unstaged={vm.UnstagedFiles.Count}, target={vm.ProjectMap.Snapshot?.Target.TargetKey})");
        var coreNode = vm.ProjectMap.ViewGraph!.Nodes.Single(n => n.DisplayName == "Core");
        var appNode = vm.ProjectMap.ViewGraph!.Nodes.Single(n => n.DisplayName == "App");
        if (!coreNode.HasChanges || !appNode.IsDirectUpstreamCandidate)
            throw new InvalidDataException("Changed module or direct upstream candidate missing in focus view");
        Console.WriteLine("  project-map dirty focus: changed Core + upstream candidate App passed");

        // 3. 点击节点定位目录树 + 目录树中点击已展开的模块文件夹可正常折叠 + 切换候选虚线层同步刷新关系页 + 下钻目录并返回上级
        vm.ProjectMap.SelectNode(appNode);
        await LayoutAsync();
        if (vm.ProjectDrawer.SelectedTreePath != appNode.Path)
            throw new InvalidDataException($"Directory tree did not locate node path: {vm.ProjectDrawer.SelectedTreePath}");

        var expandedAppDirRow = vm.ProjectDrawer.TreeRows.Single(r => r.IsDirectory && r.Path == "src/App");
        if (!expandedAppDirRow.IsExpanded || !vm.ProjectDrawer.TreeRows.Any(r => r.Path == "src/App/Program.cs"))
            throw new InvalidDataException("Expected src/App to be expanded after locating node from map");

        // 在地图态点击目录树中已展开的模块文件夹：必须折叠且不被回调重新展开
        var tree = drawer.GetControl<ListBox>("DirectoryTreeList");
        if (!ReferenceEquals(tree.SelectedItem, expandedAppDirRow))
            throw new InvalidDataException("Tree did not select the located folder");
        PressDrawerEnter(tree);
        await LayoutAsync();
        var collapsedAppDirRow = vm.ProjectDrawer.TreeRows.Single(r => r.IsDirectory && r.Path == "src/App");
        if (collapsedAppDirRow.IsExpanded || vm.ProjectDrawer.TreeRows.Any(r => r.Path == "src/App/Program.cs"))
            throw new InvalidDataException("Clicking an expanded module folder in project tree while map is active failed to collapse");

        if (!ReferenceEquals(tree.SelectedItem, collapsedAppDirRow))
            throw new InvalidDataException("Collapsed tree lost selection");
        TapDrawerRow(tree, tree.SelectedIndex);
        await LayoutAsync();
        var reopened = vm.ProjectDrawer.TreeRows.Single(r => r.Path == "src/App");
        if (!reopened.IsExpanded || !ReferenceEquals(tree.SelectedItem, reopened))
            throw new InvalidDataException("Reopened tree lost selection");
        vm.ProjectDrawer.LoadSnapshot(vm.ProjectMap.Snapshot!, vm.ActiveRepoTab!.ProjectMapState.ExpandedDirectories);
        await LayoutAsync();
        if (ReferenceEquals(reopened, tree.SelectedItem) ||
            !ReferenceEquals(tree.SelectedItem, vm.ProjectDrawer.TreeRows.Single(r => r.Path == "src/App")))
            throw new InvalidDataException("Refreshed tree did not select the new row instance");

        // 切换候选虚线层时，关系页签应同步刷新显示候选关系
        vm.ProjectDrawer.ActiveTab = ProjectDrawerTab.Relations;
        vm.ProjectMap.SelectNode(appNode, syncDirectoryTree: false);
        await LayoutAsync();
        var relCountWithoutCandidate = vm.ProjectDrawer.OutgoingRelations.Count;
        vm.ProjectMap.ToggleCandidateLayerCommand.Execute(null);
        await LayoutAsync();
        var hasCandidateInRelations = vm.ProjectDrawer.OutgoingRelations.Any(r => r.IsCandidateLayer);
        if (!hasCandidateInRelations || vm.ProjectDrawer.OutgoingRelations.Count <= relCountWithoutCandidate)
            throw new InvalidDataException("Toggling candidate layer did not refresh active Relations tab");
        vm.ProjectMap.ToggleCandidateLayerCommand.Execute(null);
        await LayoutAsync();

        vm.ProjectMap.ActivateNode(appNode);
        await WaitMapReadyAsync(vm);
        if (!vm.ProjectMap.CanDrillUp || vm.ProjectMap.ScopePath != "src/App")
            throw new InvalidDataException($"Drill down failed: scope={vm.ProjectMap.ScopePath}");
        vm.ProjectMap.DrillUp();
        await WaitMapReadyAsync(vm);
        if (vm.ProjectMap.ScopePath != "src")
            throw new InvalidDataException($"First drill up expected 'src', got '{vm.ProjectMap.ScopePath}'");
        vm.ProjectMap.DrillUp();
        await WaitMapReadyAsync(vm);
        if (vm.ProjectMap.CanDrillUp || !string.IsNullOrEmpty(vm.ProjectMap.ScopePath))
            throw new InvalidDataException("Second drill up did not return to root");
        Console.WriteLine("  project-map node locate & drill down/up passed");

        // 4. 点击目录树文件：变更文件开 Diff，未改文件开同快照源码，连续打开均保留为常驻标签不被顶替（且不自动修改已审状态）
        vm.ApplySettings(vm.Settings with { UsePreviewTabs = true });
        var changedRow = vm.ProjectDrawer.TreeRows.FirstOrDefault(r => r.Path == "src/Core/Model.cs");
        if (changedRow is null)
        {
            vm.ProjectDrawer.LocatePath("src/Core/Model.cs");
            changedRow = vm.ProjectDrawer.TreeRows.Single(r => r.Path == "src/Core/Model.cs");
        }
        vm.ProjectDrawer.ActivateTreeRow(changedRow);
        await WaitConditionAsync(() => !vm.IsProjectMapActive && vm.ActiveTab?.File.Path == "src/Core/Model.cs");
        if (vm.CurrentViewMode != CodeViewMode.Diff || vm.ActiveTab!.IsPreview)
            throw new InvalidDataException("Changed file from project tree must open as permanent Diff tab");
        var firstTreeTab = vm.ActiveTab!;
        var reviewStates = await storage.GetFileReviewStatesAsync(mapRepo, "working-tree");
        if (reviewStates.GetValueOrDefault("src/Core/Model.cs", false))
            throw new InvalidDataException("Viewing file from project tree must not auto-mark reviewed");

        vm.ProjectDrawer.LocatePath("src/App/Program.cs");
        var unchangedRow = vm.ProjectDrawer.TreeRows.Single(r => r.Path == "src/App/Program.cs");
        vm.ProjectDrawer.ActivateTreeRow(unchangedRow);
        await WaitConditionAsync(() => vm.ActiveTab?.File.Path == "src/App/Program.cs");
        if (vm.CurrentViewMode != CodeViewMode.Source || vm.ActiveTab!.IsPreview || !vm.OpenTabs.Contains(firstTreeTab))
            throw new InvalidDataException("Consecutive project tree opens must remain permanent tabs without replacing each other");
        Console.WriteLine("  project-tree file open: permanent tabs, Diff for changed, Source for unchanged, review state preserved");

        // 5. 代码页「定位目录」与「一跳关系」开新常驻标签
        await vm.LocateCurrentFileInProjectTreeCommand.ExecuteAsync(null);
        if (!vm.IsProjectDrawerVisible || vm.ProjectDrawer.ActiveTab != ProjectDrawerTab.Directory ||
            vm.ProjectDrawer.SelectedTreePath != "src/App/Program.cs")
            throw new InvalidDataException("Locate current file in project tree failed");

        await vm.ToggleRelationsDrawerCommand.ExecuteAsync(null);
        await LayoutAsync();
        if (!vm.IsProjectDrawerVisible || vm.ProjectDrawer.ActiveTab != ProjectDrawerTab.Relations ||
            vm.ProjectDrawer.OutgoingRelations.Count == 0)
            throw new InvalidDataException("One-hop relations drawer did not show outgoing project relations");

        var prevTabCount = vm.OpenTabs.Count;
        var originTab = vm.ActiveTab!;
        var relRow = vm.ProjectDrawer.OutgoingRelations[0];
        vm.ProjectDrawer.RequestOpenRelation(relRow);
        await WaitConditionAsync(() => vm.ActiveTab is not null && vm.ActiveTab != originTab);
        if (!vm.OpenTabs.Contains(originTab) || vm.ActiveTab!.IsPreview || vm.OpenTabs.Count < prevTabCount)
            throw new InvalidDataException("Code-page one-hop relation click must keep origin and open permanent tab");
        Console.WriteLine("  code-page locate & one-hop relations permanent tab passed");

        // 6. 地图点击依赖边 -> 证据页签 -> 点击声明跳转源码行 -> 返回地图保留缩放与平移
        await vm.OpenProjectMapAsync();
        await WaitMapReadyAsync(vm);
        vm.ProjectMap.Zoom = 1.42;
        vm.ProjectMap.PanX = 76;
        vm.ProjectMap.PanY = 44;
        var mapControl = (ProjectMapControl)grid.GetControl<Decorator>("ProjectMapHost").Child!;
        mapControl.CanvasControl.UpdateScene(vm.ProjectMap.Layout, vm.ProjectMap.SelectedNodeId, vm.ProjectMap.SelectedEdgeId, 1.42, 76, 44);

        // 验证地图激活时代码查看器快捷键被拦截（如 Primary+W 不关闭代码标签）
        var tabsBeforeShortcut = vm.OpenTabs.Count;
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.W, KeyModifiers = primary });
        if (vm.OpenTabs.Count != tabsBeforeShortcut || !vm.IsProjectMapActive)
            throw new InvalidDataException("Code-viewer shortcut CloseTab was not blocked while Project Map is active");

        var edge = vm.ProjectMap.ViewGraph!.Edges.First(e => e.Layer == DependencyLayer.Verified);
        vm.ProjectMap.SelectEdge(edge);
        await LayoutAsync();
        if (vm.ProjectDrawer.ActiveTab != ProjectDrawerTab.Evidence || vm.ProjectDrawer.PagedEvidences.Count == 0)
            throw new InvalidDataException("Selecting an edge did not populate Evidence tab");

        var sample = vm.ProjectMap.Snapshot! with
        {
            UnresolvedReferences = Enumerable.Range(1, 201)
                .Select(i => new UnresolvedReference("test.cpp", i, "x", UnresolvedReason.External)).ToArray()
        };
        await CheckDrawerRowsAsync(drawer, sample, edge);
        vm.ProjectDrawer.ShowEdgeEvidence(edge, "a", "b", sample);
        vm.ProjectMap.SelectNode(vm.ProjectMap.ViewGraph!.Nodes.First());
        vm.ProjectDrawer.ActiveTab = ProjectDrawerTab.Evidence;
        await LayoutAsync();
        if (vm.ProjectDrawer.EvidenceEdgeTitle.Length != 0 || vm.ProjectDrawer.PagedEvidences.Count != 0 ||
            !drawer.GetControl<TextBlock>("EvidenceEmptyHint").IsVisible || vm.ProjectDrawer.UnresolvedItems.Count != 200)
            throw new InvalidDataException("Selecting a node left stale evidence or dropped unresolved references");
        vm.ProjectMap.SelectEdge(edge);
        await LayoutAsync();
        var evidenceRow = vm.ProjectDrawer.PagedEvidences[0];
        TapDrawerRow(drawer.GetControl<ListBox>("EvidenceList"));
        await WaitConditionAsync(() => !vm.IsProjectMapActive && vm.ActiveTab?.File.Path == evidenceRow.SourceFile);
        if (vm.CurrentViewMode != CodeViewMode.Source || vm.ActiveTab!.LineNumber != evidenceRow.LineNumber)
            throw new InvalidDataException("Clicking evidence did not jump to exact source line");

        // 通过 Alt+Left 返回项目地图并校验缩放和平移位置完整保留
        await vm.GoBackCommand.ExecuteAsync(null);
        await WaitMapReadyAsync(vm);
        if (!vm.IsProjectMapActive || Math.Abs(vm.ProjectMap.Zoom - 1.42) > 0.01 ||
            Math.Abs(vm.ProjectMap.PanX - 76) > 1 || Math.Abs(vm.ProjectMap.PanY - 44) > 1)
            throw new InvalidDataException($"Map viewport not preserved on return: zoom={vm.ProjectMap.Zoom}, pan=({vm.ProjectMap.PanX},{vm.ProjectMap.PanY})");
        Console.WriteLine("  project-map edge evidence jump & return viewport preservation passed");

        foreach (var side in new[] { DiffSide.Left, DiffSide.Right })
        {
            var origin = map.ViewGraph!.Nodes.Single(n => n.DisplayName == (side == DiffSide.Left ? "Core" : "App"));
            map.SelectNode(origin);
            panel.CycleDependencies[0].Open.Execute(null);
            await LayoutAsync();
            var row = panel.PagedEvidences[0];
            if (row.Model.Side != side) throw new InvalidDataException($"Expected {side} cycle evidence");
            TapDrawerRow(drawer.GetControl<ListBox>("EvidenceList"));
            await WaitConditionAsync(() => !vm.IsProjectMapActive && vm.ActiveTab?.File.Path == row.SourceFile);
            if (vm.ActiveTab!.Side != side || vm.ActiveTab.LineNumber != row.LineNumber || panel.CycleReturnId != null)
                throw new InvalidDataException($"Incorrect {side} cycle jump or stale return");
            await vm.GoBackCommand.ExecuteAsync(null);
            await WaitMapReadyAsync(vm);
        }
        Console.WriteLine("  cycle tooltips, localization, return and left/right evidence jumps passed");

        // 7. 分支对比/储藏明确展示不支持状态，绝不静默切工作区
        vm.Mode = SidebarMode.Stash;
        await WaitMapReadyAsync(vm);
        if (!vm.ProjectMap.IsUnsupportedTarget)
            throw new InvalidDataException("Stash mode must show explicit unsupported state on Project Map");
        vm.ProjectMap.SwitchToWorkingTreeCommand.Execute(null);
        await WaitMapReadyAsync(vm);
        if (vm.ProjectMap.IsUnsupportedTarget || !vm.ProjectMap.HasCanvasContent)
            throw new InvalidDataException("Explicit working tree switch from unsupported state failed");
        vm.Mode = SidebarMode.WorkingTree;
        await WaitMapReadyAsync(vm);
        Console.WriteLine("  project-map unsupported target & explicit switch passed");

        // 8. 窄屏（<=1280）浮层自动展开与 Esc 归还焦点
        var prevWidth = window.Width;
        try
        {
            window.Width = 1180;
            await LayoutAsync();
            vm.IsProjectDrawerVisible = false;
            await LayoutAsync();
            vm.ProjectMap.SelectNode(coreNode);
            await LayoutAsync();
            var backdrop = grid.GetControl<Border>("CommentsOverlayBackdrop");
            if (!vm.IsProjectDrawerVisible || !backdrop.IsVisible)
                throw new InvalidDataException("Narrow screen node click did not open overlay drawer");

            var esc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
            window.RaiseEvent(esc);
            await LayoutAsync();
            if (!esc.Handled || vm.IsProjectDrawerVisible || backdrop.IsVisible || !vm.IsProjectMapActive)
                throw new InvalidDataException("Escape did not dismiss narrow overlay drawer while keeping Project Map active");
            Console.WriteLine("  project-map narrow overlay & Escape focus return passed");
        }
        finally
        {
            window.Width = prevWidth;
            await LayoutAsync();
        }

        // 9. 超硬上限（>48 节点）平滑切换虚拟化模块关系列表，下钻子目录返回画布
        await vm.OpenRepositoryAsync(bigRepo);
        await vm.OpenProjectMapAsync();
        await WaitMapReadyAsync(vm);
        if (!vm.ProjectMap.IsListFallbackMode || !vm.ProjectMap.ShowListFallback || vm.ProjectMap.ShowCanvas ||
            vm.ProjectMap.ListNodes.Count < 50)
            throw new InvalidDataException($"Expected list fallback for >48 nodes, got listMode={vm.ProjectMap.IsListFallbackMode}, count={vm.ProjectMap.ListNodes.Count}");

        var firstBig = vm.ProjectMap.ListNodes[0];
        if (panel.HasCycle || panel.CycleReturnId != null || !firstBig.HasCycle || map.Layout != null)
            throw new InvalidDataException("Repository switch or large cycle list failed");
        map.SelectNode(firstBig.Model);
        if (panel.CycleMembers.Count != 8 || panel.CycleDependencies.Count != 12 || !panel.CyclePathText.Contains('…'))
            throw new InvalidDataException("Large cycle page bounds failed");
        var firstMember = panel.CycleMembers[0].Label;
        var firstDependency = panel.CycleDependencies[0].Label;
        panel.NextMembersCommand.Execute(null);
        panel.NextCycleEdgesCommand.Execute(null);
        if (panel.CycleMembers[0].Label == firstMember || panel.CycleDependencies[0].Label == firstDependency)
            throw new InvalidDataException("Cycle pagination did not advance");
        panel.CycleMembers[0].Open.Execute(null);
        if (map.SelectedNodeId == firstBig.Model.Id) throw new InvalidDataException("Cycle member selection failed");
        map.SelectNode(null);
        if (!firstBig.IsModule || !firstBig.CanDrillDown || firstBig.CanOpenFile)
            throw new InvalidDataException("Fallback module node item flags mismatch");
        vm.ProjectMap.ActivateNode(firstBig.Model);
        await WaitMapReadyAsync(vm);
        if (vm.ProjectMap.IsListFallbackMode || !vm.ProjectMap.ShowCanvas)
            throw new InvalidDataException("Drilling into a single module from fallback list did not return to canvas");
        // 下钻进入单模块后节点为 File（高度 50），验证与顶层 Module（68）区分
        if (vm.ProjectMap.Layout is null || !vm.ProjectMap.Layout.Nodes.Any(n => n.Node.Kind == ProjectMapNodeKind.File && Math.Abs(n.Height - 50.0) < 0.01))
            throw new InvalidDataException("Expected File nodes in drilled module to have compact height 50");
        var sampleFileNode = vm.ProjectMap.Layout.Nodes.First(n => n.Node.Kind == ProjectMapNodeKind.File).Node;
        var sampleFileSub = ProjectMapViewModel.FormatNodeSubtitle(sampleFileNode);
        if (sampleFileSub.Contains("1 files", StringComparison.OrdinalIgnoreCase) || sampleFileSub.Contains("1 个文件", StringComparison.Ordinal))
            throw new InvalidDataException($"Single file subtitle must not contain redundant 1-file count: '{sampleFileSub}'");
        Console.WriteLine("  project-map >48 nodes list fallback & drill-in file height/subtitle passed");

        // 9b. C++20 Modules 仓库：多顶层目录自动展开 src/* 且保留 src/main.cpp，验证模块导入边、文件夹/文件高度与双击打开文件
        await vm.OpenRepositoryAsync(cpp20Repo);
        await vm.OpenProjectMapAsync();
        await WaitMapReadyAsync(vm);
        if (vm.ProjectMap.ViewGraph is null || vm.ProjectMap.Layout is null)
            throw new InvalidDataException("C++20 modules map failed to build");
        if (!vm.ProjectMap.ViewGraph.Nodes.Any(n => n.Path == "src/core") ||
            !vm.ProjectMap.ViewGraph.Nodes.Any(n => n.Path == "src/render") ||
            !vm.ProjectMap.ViewGraph.Nodes.Any(n => n.Path == "src"))
            throw new InvalidDataException("Expected C++20 repo to expand src/core and src/render while preserving src root files");
        if (!vm.ProjectMap.ViewGraph.Edges.Any(e => e.SourceNodeId == "dir:src/render" && e.TargetNodeId == "dir:src/core"))
            throw new InvalidDataException("Expected Verified C++20 module import edge render -> core");
        if (!vm.ProjectMap.Layout.Nodes.All(n => Math.Abs(n.Height - 64.0) < 0.01))
            throw new InvalidDataException("Expected top-level Directory nodes in C++20 repo to have height 64");

        var cppCoreDir = vm.ProjectMap.ViewGraph.Nodes.Single(n => n.Path == "src/core");
        vm.ProjectMap.ActivateNode(cppCoreDir);
        await WaitMapReadyAsync(vm);
        var coreIxxNode = vm.ProjectMap.ViewGraph!.Nodes.Single(n => n.Path == "src/core/core.ixx");
        if (coreIxxNode.Kind != ProjectMapNodeKind.File)
            throw new InvalidDataException("Expected src/core/core.ixx to be a File node");
        var coreIxxLayout = vm.ProjectMap.Layout!.Nodes.Single(n => n.Node.Id == coreIxxNode.Id);
        if (Math.Abs(coreIxxLayout.Height - 50.0) > 0.01)
            throw new InvalidDataException($"Expected File node height 50, got {coreIxxLayout.Height}");
        vm.ProjectMap.ActivateNode(coreIxxNode);
        await WaitConditionAsync(() => !vm.IsProjectMapActive && vm.ActiveTab?.File.Path == "src/core/core.ixx");
        if (vm.ActiveTab!.IsPreview || vm.CurrentViewMode != CodeViewMode.Source)
            throw new InvalidDataException("Activating a File node on Project Map must open a permanent Source tab");
        Console.WriteLine("  project-map C++20 modules expansion, verified edges & file node open passed");

        // 10. 连续切仓取消与关仓内存回收
        (string, WeakReference)[] controls =
        [
            ("SignalIndex", new(vm.ProjectMap.Snapshot!.Signals!)),
            ("Workspace", new(host.Child!)),
            ("ProjectMapControl", new(((Grid)host.Child!).GetControl<Decorator>("ProjectMapHost").Child!)),
            ("ProjectDrawerControl", new(((Grid)host.Child!).GetControl<ProjectDrawerControl>("ProjectDrawerControl")))
        ];
        var repoTab0 = vm.RepoTabs[0];
        var repoTab1 = vm.RepoTabs[1];
        await Task.WhenAll(
            vm.SelectRepoTabAsync(repoTab0),
            vm.SelectRepoTabAsync(repoTab1),
            vm.SelectRepoTabAsync(repoTab0));
        await WaitMapReadyAsync(vm);

        var fullBefore = GC.CollectionCount(GC.MaxGeneration);
        await vm.CloseAllRepoTabsAsync();
        return (fullBefore, controls);

        static async Task WaitMapReadyAsync(MainWindowViewModel viewModel)
        {
            await WaitConditionAsync(() => !viewModel.ProjectMap.IsLoading);
            await LayoutAsync();
        }

        static async Task WaitConditionAsync(Func<bool> predicate)
        {
            for (var i = 0; i < 200; i++)
            {
                if (predicate()) return;
                await Task.Delay(25);
            }
            throw new InvalidDataException("Timed out waiting for project map condition");
        }

        void TapDrawerRow(ListBox list, int index = 0)
        {
            var item = list.ContainerFromIndex(index) ?? throw new InvalidDataException($"Missing row in {list.Name}");
            var pointer = new PointerEventArgs(InputElement.PointerReleasedEvent, item, new Pointer(1, PointerType.Mouse, true),
                window, default, 0, new PointerPointProperties(), KeyModifiers.None);
            item.RaiseEvent(new TappedEventArgs(InputElement.TappedEvent, pointer));
        }

        static void PressDrawerEnter(ListBox list) =>
            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

        async Task CheckDrawerRowsAsync(ProjectDrawerControl control, ProjectMapSnapshot snapshot, DependencyEdge selected)
        {
            var probe = new ProjectExplorerDrawerViewModel { ActiveTab = ProjectDrawerTab.Evidence };
            var many = selected with
            {
                EvidenceCount = 101,
                Evidences = Enumerable.Range(1, 101).Select(i => selected.Evidences[0] with { LineNumber = i }).ToArray()
            };
            var jumps = 0;
            var unresolvedJumps = 0;
            probe.EvidenceClicked += _ => jumps++;
            probe.UnresolvedClicked += _ => unresolvedJumps++;
            var evidence = control.GetControl<ListBox>("EvidenceList");
            var unresolved = control.GetControl<ListBox>("UnresolvedList");
            var expander = control.GetControl<Expander>("UnresolvedExpander");
            control.Bind(probe);
            try
            {
                probe.ShowEdgeEvidence(many, "a", "b", snapshot);
                probe.ShowChain(new SignalSubject(ProjectMapNodeKind.File, "a.cs"), []);
                probe.ShowUnresolvedCommand.Execute(null);
                await LayoutAsync();
                if (probe.SignalMode || !probe.IsUnresolvedExpanded || !expander.IsExpanded || !unresolved.IsEffectivelyVisible)
                    throw new InvalidDataException("View details did not reveal unresolved rows from signal mode.");
                evidence.SelectedIndex = 0;
                if (jumps != 0 || probe.SelectedEvidenceRow != probe.PagedEvidences[0] ||
                    !probe.UnresolvedHeader.Contains("200") || !probe.UnresolvedHeader.Contains("201"))
                    throw new InvalidDataException("Selection triggered navigation or unresolved limit was missing");
                TapDrawerRow(evidence);
                if (jumps != 1 || evidence.SelectedIndex != 0) throw new InvalidDataException("Evidence tap failed");
                TapDrawerRow(evidence);
                if (jumps != 2 || evidence.SelectedIndex != 0) throw new InvalidDataException("Repeated evidence tap failed");
                PressDrawerEnter(evidence);
                unresolved.SelectedIndex = 0;
                if (jumps != 3 || unresolvedJumps != 0 || evidence.SelectedItem != null || probe.SelectedUnresolvedRow == null)
                    throw new InvalidDataException("Evidence Enter or exclusive selection failed");
                TapDrawerRow(unresolved);
                PressDrawerEnter(unresolved);
                if (unresolvedJumps != 2 || unresolved.SelectedIndex != 0)
                    throw new InvalidDataException("Unresolved tap or Enter failed");
                evidence.SelectedIndex = 0;
                if (unresolved.SelectedItem != null) throw new InvalidDataException("Unresolved selection persisted");
                probe.NextEvidencePageCommand.Execute(null);
                if (evidence.SelectedItem != null || probe.EvidencePageIndex != 1)
                    throw new InvalidDataException("Paging retained stale evidence selection");
                evidence.SelectedIndex = 0;
                probe.ShowEdgeEvidence(selected with { Id = "other" }, "c", "d", snapshot);
                if (evidence.SelectedItem != null || probe.EvidencePageIndex != 0)
                    throw new InvalidDataException("Switching edges retained stale selection");
                probe.ShowEdgeEvidence(many, "a", "b", snapshot);
                if (probe.EvidencePageIndex != 1) throw new InvalidDataException("Edge page was not restored");
                Console.WriteLine("  project-map drawer selection, repeated taps, Enter, paging and unresolved cap passed");
            }
            finally
            {
                expander.IsExpanded = false;
                control.Bind(vm.ProjectDrawer);
            }
        }

        static async Task LayoutAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(60);
        }
    }

    private static string PrepareProjectMapRepo(string dir)
    {
        Directory.CreateDirectory(dir);
        RunGit(dir, "init", "-q", "-b", "main");
        RunGit(dir, "config", "user.name", "Probe");
        RunGit(dir, "config", "user.email", "probe@example.invalid");
        RunGit(dir, "config", "commit.gpgsign", "false");

        void Write(string rel, string text)
        {
            var full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text, new UTF8Encoding(false));
        }

        Write("src/Core/Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../App/App.csproj" /></ItemGroup>
            </Project>
            """);
        Write("src/Core/Model.cs", "namespace MapDemo.Core;\npublic sealed class Model { public int Version => 1; }\n");
        Write("src/Data/Data.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="..\Core\Core.csproj" /></ItemGroup>
            </Project>
            """);
        Write("src/Data/Store.cs", "using MapDemo.Core;\nnamespace MapDemo.Data;\npublic sealed class Store { Model _m = new(); }\n");
        Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Core\Core.csproj" />
                <ProjectReference Include="..\Data\Data.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write("src/App/Program.cs", """
            using MapDemo.Core;
            using MapDemo.Data;
            namespace MapDemo.App;
            public sealed class Program
            {
                Store _s = new();
                int calls;
                void Run()
                {
                    var handle = NativeLibrary.Load("demo");
                    Interlocked.Increment(ref calls);
                    NativeLibrary.Free(handle);
                }
            }
            """);

        RunGit(dir, "add", "--", ".");
        RunGit(dir, "commit", "-qm", "initial map repo");
        return dir;
    }

    private static string PrepareLargeModuleRepo(string dir)
    {
        Directory.CreateDirectory(dir);
        RunGit(dir, "init", "-q", "-b", "main");
        RunGit(dir, "config", "user.name", "Probe");
        RunGit(dir, "config", "user.email", "probe@example.invalid");
        RunGit(dir, "config", "commit.gpgsign", "false");

        for (var i = 0; i < 55; i++)
        {
            var modDir = Path.Combine(dir, "packages", $"mod-{i:D2}");
            Directory.CreateDirectory(modDir);
            var dep = i > 0 ? $"\"dependencies\": {{ \"@big/mod-{(i - 1):D2}\": \"workspace:*\" }}," : "\"dependencies\": { \"@big/mod-54\": \"workspace:*\" },";
            File.WriteAllText(
                Path.Combine(modDir, "package.json"),
                $$"""{ "name": "@big/mod-{{i:D2}}", {{dep}} "version": "1.0.0" }""",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(modDir, "index.ts"), $"export const id = {i};\n", new UTF8Encoding(false));
        }

        RunGit(dir, "add", "--", ".");
        RunGit(dir, "commit", "-qm", "large 55-module repo");
        return dir;
    }

    private static string PrepareCpp20ModulesRepo(string dir)
    {
        Directory.CreateDirectory(dir);
        RunGit(dir, "init", "-q", "-b", "main");
        RunGit(dir, "config", "user.name", "Probe");
        RunGit(dir, "config", "user.email", "probe@example.invalid");
        RunGit(dir, "config", "commit.gpgsign", "false");

        void Write(string rel, string text)
        {
            var full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text, new UTF8Encoding(false));
        }

        Write("CMakeLists.txt", "cmake_minimum_required(VERSION 3.28)\nproject(MushroomProbe)\n");
        Write("src/core/math.ixx", "export module mushroom.core:math;\nexport int Add(int a, int b) { return a + b; }\n");
        Write("src/core/core.ixx", "export module mushroom.core;\nexport import :math;\n");
        Write("src/core/core.cpp", "module mushroom.core;\nint Helper() { return Add(1, 2); }\n");
        Write("src/render/render.ixx", "export module mushroom.render;\nimport mushroom.core;\nexport int Render() { return Add(3, 4); }\n");
        Write("src/main.cpp", "import mushroom.render;\nint main() { return Render(); }\n");
        Write("tests/smoke.cpp", "import mushroom.core;\nint test() { return Add(1, 1); }\n");

        RunGit(dir, "add", "--", ".");
        RunGit(dir, "commit", "-qm", "initial cpp20 modules repo");
        return dir;
    }

    private static async Task CheckSyntaxDetailsAsync(MainWindowViewModel vm, ProjectDrawerControl control)
    {
        var map = vm.ProjectMap;
        var panel = vm.ProjectDrawer;
        var original = map.Snapshot!;
        var expanded = vm.ActiveRepoTab!.ProjectMapState.ExpandedDirectories;
        var sample = original with
        {
            Coverage = original.Coverage with { Status = ProjectMapBuildStatus.Partial, SyntaxErrorFileCount = 1 },
            UnresolvedReferences = Enumerable.Range(1, 200)
                .Select(i => new UnresolvedReference("a.cs", i, "x", UnresolvedReason.NotFound))
                .Append(new UnresolvedReference("z.cs", 42, "z.cs", UnresolvedReason.SyntaxErrorPartial)).ToArray()
        };
        await map.ApplySnapshotAsync(sample, map.FocusChangedOnly);
        panel.LoadSnapshot(sample, expanded);
        panel.ShowChain(new SignalSubject(ProjectMapNodeKind.File, "z.cs"), []);
        vm.IsProjectDrawerVisible = false;
        map.ShowDetailsCommand.Execute(null);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (!map.HasUnresolvedDetails || !vm.IsProjectDrawerVisible || panel.ActiveTab != ProjectDrawerTab.Evidence ||
            panel.SignalMode || !panel.IsUnresolvedFilterSyntaxOnly || !control.GetControl<Expander>("UnresolvedExpander").IsExpanded ||
            panel.UnresolvedItems.Count != 1 || panel.UnresolvedItems[0].Model is not { Reason: UnresolvedReason.SyntaxErrorPartial, LineNumber: 42 })
            throw new InvalidDataException("Map details failed to prioritize the parser error beyond the drawer cap.");
        panel.FilterUnresolvedAllCommand.Execute(null);
        if (!panel.IsUnresolvedFilterAll || panel.UnresolvedItems.Count != 200 || panel.UnresolvedCount != 201)
            throw new InvalidDataException("All unresolved details did not restore the capped list.");
        panel.FilterUnresolvedSyntaxOnlyCommand.Execute(null);
        await map.ApplySnapshotAsync(original, map.FocusChangedOnly);
        panel.LoadSnapshot(original, expanded);
        if (!panel.IsUnresolvedFilterAll || panel.HasSyntaxErrorUnresolved)
            throw new InvalidDataException("Syntax filter survived a clean snapshot.");
        Console.WriteLine("  map details, syntax filter, capped list and snapshot reset passed");
    }
}
