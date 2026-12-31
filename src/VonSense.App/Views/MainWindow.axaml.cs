using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VonSense.App.Controls;
using VonSense.App.Services;
using VonSense.App.ViewModels;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _vm;
    private readonly IKeybindingService _keybindings;
    private readonly IAppStorage _storage;
    private readonly SyntaxHighlightService _syntaxService;
    private readonly KeybindingRouter _router;
    private readonly WindowBoundsState? _initialBounds;

    private bool _switchingListSelection;
    private bool _placementInitializedWithScreens;
    private bool _isClosingSaved;
    private WindowBoundsState? _lastNormalBounds;
    private int _lastSettingsSection;
    private double _savedSidebarWidth = 256;
    private readonly LatestOperation _memoryTrim = new();
    private bool _pendingRepoSwitchTrim;
    private bool _workingTreeBothPopulated;
    private CodeTabViewModel? _contextMenuCodeTab;
    private RepoTabViewModel? _contextMenuRepoTab;
    private int _contextMenuVersion;

    public MainWindow()
    {
        throw new InvalidOperationException(AppLocalization.GetString("Error_MainWindowRequiresDI"));
    }

    public MainWindow(
        MainWindowViewModel vm,
        IKeybindingService keybindings,
        IAppStorage storage,
        SyntaxHighlightService syntaxService,
        WindowBoundsState? initialBounds = null,
        double drawerWidth = WindowBoundsHelper.DefaultProjectDrawerWidth)
    {
        InitializeComponent();

        _vm = vm;
        _keybindings = keybindings;
        _storage = storage;
        _syntaxService = syntaxService;
        _initialBounds = initialBounds;
        _desiredDrawerWidth = WindowBoundsHelper.NormalizeProjectDrawerWidth(drawerWidth);
        DataContext = vm;

        ApplyInitialWindowPlacement(_initialBounds);

        WireViewModelCallbacks();

        _router = new KeybindingRouter(this, keybindings);
        RegisterShortcutHandlers();
        AddHandler(InputElement.KeyDownEvent, OnMainWindowTunnelKeyDown, RoutingStrategies.Tunnel);
        UpdateShortcutTooltips();
        _keybindings.BindingsChanged += OnBindingsOrLanguageChanged;
        AppLocalization.LanguageChanged += OnBindingsOrLanguageChanged;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.OpenTabs.CollectionChanged += OnTabsChanged;
        _vm.RepoTabs.CollectionChanged += OnTabsChanged;
        if (_vm.HasRepo) CreateWorkspace();

        TitleGrid.SizeChanged += (_, _) => UpdateTitleBar();
        SizeChanged += (_, _) => UpdateCommentsDrawerPresentation();
        PositionChanged += (_, _) => CaptureNormalWindowBounds();

        Opened += (_, _) =>
        {
            if (!_placementInitializedWithScreens)
            {
                ApplyInitialWindowPlacement(_initialBounds);
            }

            SyncWindowChromeInsets();
            SyncSidebarColumnWidth();
            UpdateCommentsDrawerPresentation();
        };

        SyncWindowChromeInsets();

        Closing += (_, _) => SaveCurrentWindowBounds();

        Closed += (_, _) =>
        {
            SaveCurrentWindowBounds();
            _keybindings.BindingsChanged -= OnBindingsOrLanguageChanged;
            AppLocalization.LanguageChanged -= OnBindingsOrLanguageChanged;
            _vm.RequestMemoryTrim = null;
            _vm.RequestRepoSwitchMemoryTrim = null;
            _vm.TrimHighlightingCaches = null;
            _memoryTrim.Cancel();
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.OpenTabs.CollectionChanged -= OnTabsChanged;
            _vm.RepoTabs.CollectionChanged -= OnTabsChanged;
            ReleaseWorkspace();
            QuickOpenOverlay.Clear();
            RemoveHandler(InputElement.KeyDownEvent, OnMainWindowTunnelKeyDown);
            _router.Dispose();
            _vm.Dispose();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty || change.Property == WindowStateProperty)
        {
            CaptureNormalWindowBounds();
        }

        if (change.Property == OffScreenMarginProperty ||
            change.Property == WindowDecorationMarginProperty ||
            change.Property == IsExtendedIntoWindowDecorationsProperty ||
            change.Property == WindowStateProperty)
        {
            SyncWindowChromeInsets();
        }
    }

    private void WireViewModelCallbacks()
    {
        _vm.PickFolderAsync = PickRepositoryFolderAsync;
        _vm.ConfirmActionAsync = ShowConfirmDialogAsync;
        _vm.OpenSettingsRequested = OpenSettingsDialog;

        _vm.GetCurrentEditorLine = () => _vm.CurrentViewMode switch
        {
            CodeViewMode.Diff => DiffViewer?.GetAnchorLine() ?? 1,
            CodeViewMode.Source => SourceViewer?.CurrentLine ?? 1,
            CodeViewMode.Blame => BlameViewer?.CurrentLine ?? 1,
            _ => 1
        };

        _vm.RenderDiff = (preview, layout, isWt, line, comments, submoduleSummary) =>
            EnsureDiffViewer().LoadDiff(preview, layout, isWt, line, comments, submoduleSummary,
                _vm.ActiveTab?.Side ?? DiffSide.Right);

        _vm.RenderSource = (filePath, content, diff, line) =>
            EnsureSourceViewer().LoadDocument(filePath, content, diff, line);

        _vm.RenderBlame = (blame, line) =>
            EnsureBlameViewer().LoadBlame(blame, line);

        _vm.UpdateBlameTrailUI = (trail, revision, filePath) =>
            BlameViewer?.SetReblameTrail(trail, revision, filePath);

        _vm.UpdateDiffLayoutOnly = layout => DiffViewer?.SetLayoutMode(layout);
        _vm.JumpToNextHunkAction = () => DiffViewer?.JumpToNextHunk();
        _vm.JumpToPrevHunkAction = () => DiffViewer?.JumpToPreviousHunk();
        _vm.RequestJumpToSourceFromDiffAction = () => DiffViewer?.RequestJumpToSelectedOrAnchor();
        _vm.OpenFindInSourceAction = () => SourceViewer?.OpenFindBar();
        _vm.ApplyAppSettings = settings => ApplyThemeAndFonts(settings);
        _vm.GetSourceCaretSymbolAction = () => SourceViewer?.TryGetSymbolAtCaret();
        _vm.GetDiffFocusedSymbolAction = () => DiffViewer?.TryGetSelectedSymbol();
        _vm.GetSourceSelectedRangeAction = () => SourceViewer?.GetSelectedLineRange() ?? (1, 1);
        _vm.GetDiffCommentRangeAction = () => DiffViewer?.GetCommentRange();
        _vm.FocusDiffCommentAction = id => DiffViewer?.FocusComment(id);
        _vm.OpenCommentDialogAsync = ShowCommentDialogAsync;
        _vm.CopyToClipboardAsync = async text =>
        {
            if (Clipboard is not null)
            {
                await Clipboard.SetTextAsync(text);
            }
        };
        _vm.SaveMarkdownFileAsync = SaveMarkdownFileDialogAsync;
        _vm.ShowQuickOpenAction = (query, files, symbolSearch, textSearch, initialQuery) =>
        {
            _router.IsSuspended = true;
            QuickOpenOverlay.OpenQuickSearch(query, files, symbolSearch, textSearch, initialQuery);
        };
        _vm.ShowSymbolCandidatesAction = (query, symName, candidates) =>
        {
            _router.IsSuspended = true;
            QuickOpenOverlay.OpenSymbolCandidates(query, symName, candidates);
        };
        _vm.CaptureViewport = mode => mode switch
        {
            CodeViewMode.Diff => DiffViewer?.CaptureViewport(),
            CodeViewMode.Source => SourceViewer?.CaptureViewport(),
            CodeViewMode.Blame => BlameViewer?.CaptureViewport(),
            _ => null
        };
        _vm.RestoreViewportAsync = (mode, anchor, ct) => mode switch
        {
            CodeViewMode.Diff => DiffViewer!.RestoreViewportAsync(anchor, ct),
            CodeViewMode.Source => SourceViewer!.RestoreViewportAsync(anchor, ct),
            CodeViewMode.Blame => BlameViewer!.RestoreViewportAsync(anchor, ct),
            _ => Task.CompletedTask
        };
        _vm.ClearViewers = ClearViewerControls;
        _vm.ClearQuickOpen = QuickOpenOverlay.Dismiss;
        _vm.ReleaseHighlightingCaches = _syntaxService.ResetCaches;
        _vm.TrimHighlightingCaches = () => _syntaxService.TrimRegistryCaches();
        _vm.RequestMemoryTrim = () => ScheduleMemoryTrim(repoSwitched: false);
        _vm.RequestRepoSwitchMemoryTrim = () => ScheduleMemoryTrim(repoSwitched: true);
        _vm.EnsureProjectMapViewerAction = () => EnsureProjectMapViewer();
        _vm.FocusProjectMapNodeAction = () => ProjectMapViewer?.FocusSelectedNode();
        _vm.IsProjectDrawerOverlayMode = IsDrawerOverlayActive;

        QuickOpenOverlay.EntriesActivated += async (_, selection) =>
            await _vm.OpenSearchResultsAsync(selection.Query,
                selection.Entries.Select(e => (e.FilePath, e.LineNumber)).ToArray(), selection.Keep);
        QuickOpenOverlay.Closed += (_, _) => _router.IsSuspended = false;
    }

    private Grid? WorkspaceGrid => WorkspaceHost.Child as Grid;
    private DiffViewerControl? DiffViewer { get; set; }
    private SourceViewerControl? SourceViewer { get; set; }
    private BlameViewerControl? BlameViewer { get; set; }
    private ProjectMapControl? ProjectMapViewer { get; set; }
    private ListBox StagedList => WorkspaceGrid!.GetControl<ListBox>(nameof(StagedList));
    private ListBox UnstagedList => WorkspaceGrid!.GetControl<ListBox>(nameof(UnstagedList));
    private Border MainCanvasBorder => WorkspaceGrid!.GetControl<Border>(nameof(MainCanvasBorder));
    private Grid CodeAndCommentsGrid => WorkspaceGrid!.GetControl<Grid>(nameof(CodeAndCommentsGrid));
    private Border CommentsDrawer => WorkspaceGrid!.GetControl<Border>(nameof(CommentsDrawer));
    private Border ProjectDrawer => WorkspaceGrid!.GetControl<Border>(nameof(ProjectDrawer));
    private ProjectDrawerControl ProjectDrawerControl => WorkspaceGrid!.GetControl<ProjectDrawerControl>(nameof(ProjectDrawerControl));
    private Border CommentsOverlayBackdrop => WorkspaceGrid!.GetControl<Border>(nameof(CommentsOverlayBackdrop));

    private void CreateWorkspace()
    {
        if (WorkspaceGrid is not null) return;
        _memoryTrim.Cancel();
        // 每个工作区使用独立名称作用域，窗口不持有上一个实例的命名控件。
        var template = (DataTemplate)Resources["WorkspaceTemplate"]!;
        var content = TemplateContent.Load(template.Content!)!;
        var grid = (Grid)content.Result!;
        NameScope.SetNameScope(grid, content.NameScope);
        WorkspaceHost.Child = grid;
        var fileIdentity = grid.GetControl<Grid>("FileIdentity");
        var viewSwitcher = grid.GetControl<Border>("ViewSwitcher");
        var layoutHint = grid.GetControl<TextBlock>("LayoutHint");
        var toggleDiffLayoutBtn = grid.GetControl<Button>("ToggleDiffLayoutBtn");
        CodeAndCommentsGrid.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 650;
            Grid.SetRow(fileIdentity, compact ? 1 : 0);
            Grid.SetColumnSpan(fileIdentity, compact ? 3 : 1);
            fileIdentity.Margin = compact ? new Thickness(0, 4, 0, 0) : default;
            Grid.SetColumn(viewSwitcher, compact ? 0 : 1);
            layoutHint.IsVisible = compact && e.NewSize.Width >= 430;
            toggleDiffLayoutBtn.Width = layoutHint.IsVisible ? double.NaN : 26;
            UpdateCommentsDrawerPresentation();
        };
        grid.SizeChanged += (_, _) => ClampSidebarOnResize();

        SyncSidebarColumnWidth();
        SyncWorkingTreeListRows();
        ProjectDrawerControl.Bind(_vm.ProjectDrawer);
        if (_vm.IsProjectMapActive) EnsureProjectMapViewer();
        UpdateCommentsDrawerPresentation();
        UpdateShortcutTooltips();
    }

    private void ReleaseWorkspace()
    {
        if (WorkspaceGrid is not { } grid) return;
        KeyboardNavigation.SetTabOnceActiveElement(this, null);
        SettingsBtn.Focus();
        FocusManager?.Focus(null);
        _workingTreeBothPopulated = false;
        var width = grid.ColumnDefinitions[0].Width;
        if (width.IsAbsolute && width.Value >= 180) _savedSidebarWidth = width.Value;
        _contextMenuCodeTab = null;
        _contextMenuRepoTab = null;
        DiffViewer?.Clear();
        SourceViewer?.DisposeResources();
        BlameViewer?.DisposeResources();
        ProjectMapViewer?.Clear();
        grid.GetControl<ProjectDrawerControl>(nameof(ProjectDrawerControl)).Clear();
        CommentsDrawer.BoxShadow = default;
        ProjectDrawer.BoxShadow = default;
        CommentsOverlayBackdrop.IsVisible = false;
        DiffViewer = null;
        SourceViewer = null;
        BlameViewer = null;
        ProjectMapViewer = null;
        // 编辑器内部的延迟操作不应通过父控件继续保留整个工作区。
        DetachChild(grid.GetControl<Decorator>("DiffHost"));
        DetachChild(grid.GetControl<Decorator>("SourceHost"));
        DetachChild(grid.GetControl<Decorator>("BlameHost"));
        DetachChild(grid.GetControl<Decorator>("ProjectMapHost"));
        DetachChild(WorkspaceHost);
    }

    private static void DetachChild(Decorator host)
    {
        host.Child = null;
        // Avalonia 标记子节点失效后仍保留旧列表，直到下次查询。仅刷新已创建的自动化节点。
        ControlAutomationPeer.FromElement(host)?.GetChildren();
    }

    private DiffViewerControl EnsureDiffViewer()
    {
        if (DiffViewer is { } existing) return existing;
        var viewer = new DiffViewerControl();
        var settings = _vm.Settings;
        viewer.Configure(_syntaxService, settings.CodeFontFamily, settings.CodeFontSize, settings.EffectiveDiffColors);
        viewer.JumpToSourceRequested += async (_, args) =>
            await _vm.JumpFromDiffToSourceAsync(args.LineNumber, args.Side);
        viewer.GoToDefinitionRequested += async (_, args) =>
        {
            if (_vm.ActiveTab is not null)
            {
                await _vm.NavigateToDefinitionAsync(args.LineNumber, args.Column, args.SymbolName, _vm.ActiveTab.Target, args.Side);
            }
        };
        viewer.StageHunkRequested += async (_, hunk) => await _vm.HandleStageHunkAsync(hunk);
        viewer.UnstageHunkRequested += async (_, hunk) => await _vm.HandleUnstageHunkAsync(hunk);
        viewer.DiscardHunkRequested += async (_, hunk) => await _vm.HandleDiscardHunkAsync(hunk);
        viewer.AddCommentRequested += async (_, _) =>
            await _vm.AddReviewCommentOnCurrentViewCommand.ExecuteAsync(null);
        viewer.EditCommentRequested += async (_, comment) => await _vm.EditCommentAsync(comment);
        viewer.DeleteCommentRequested += async (_, comment) => await _vm.DeleteCommentAsync(comment);
        viewer.GlobalSearchRequested += async (_, q) =>
            await _vm.OpenQuickOpenWithQueryAsync(string.IsNullOrWhiteSpace(q) ? "#" : $"#{q}");
        viewer.OpenSubmoduleRequested += async (_, _) =>
            await _vm.OpenSubmoduleInNewTabAsync();
        WorkspaceGrid!.GetControl<Decorator>("DiffHost").Child = viewer;
        DiffViewer = viewer;
        return viewer;
    }

    private SourceViewerControl EnsureSourceViewer()
    {
        if (SourceViewer is { } existing) return existing;
        var viewer = new SourceViewerControl();
        var settings = _vm.Settings;
        viewer.Configure(_syntaxService, settings.CodeFontFamily, settings.CodeFontSize);
        viewer.GoToDefinitionRequested += async (_, args) =>
        {
            if (_vm.ActiveTab is not null)
            {
                await _vm.NavigateToDefinitionAsync(args.LineNumber, args.Column, args.SymbolName, _vm.ActiveTab.Target);
            }
        };
        viewer.AddCommentRequested += async (_, args) =>
        {
            var side = _vm.ActiveTab?.Side ?? DiffSide.Right;
            await _vm.AddCommentAsync(new ReviewCommentRange(args.StartLine, args.EndLine, side));
        };
        viewer.GlobalSearchRequested += async (_, q) =>
            await _vm.OpenQuickOpenWithQueryAsync(string.IsNullOrWhiteSpace(q) ? "#" : $"#{q}");
        WorkspaceGrid!.GetControl<Decorator>("SourceHost").Child = viewer;
        SourceViewer = viewer;
        return viewer;
    }

    private BlameViewerControl EnsureBlameViewer()
    {
        if (BlameViewer is { } existing) return existing;
        var viewer = new BlameViewerControl();
        var settings = _vm.Settings;
        viewer.Configure(_syntaxService, settings.CodeFontFamily, settings.CodeFontSize);
        viewer.CommitClicked += async (_, blameLine) =>
            await _vm.OpenCommitFromBlameAsync(blameLine);
        viewer.GlobalSearchRequested += async (_, q) =>
            await _vm.OpenQuickOpenWithQueryAsync(string.IsNullOrWhiteSpace(q) ? "#" : $"#{q}");
        viewer.ReblameParentRequested += async (_, blameLine) =>
            await _vm.ReblameParentAsync(blameLine);
        viewer.ReblameBackRequested += async (_, _) =>
            await _vm.ReblameBackAsync();
        viewer.ReblameResetRequested += async (_, _) =>
            await _vm.ReblameResetAsync();
        WorkspaceGrid!.GetControl<Decorator>("BlameHost").Child = viewer;
        BlameViewer = viewer;
        return viewer;
    }

    private void RegisterShortcutHandlers()
    {
        _router.Register(AppCommandIds.ViewSource, () => _vm.SetViewSourceCommand.Execute(null));
        _router.Register(AppCommandIds.ViewDiff, () => _vm.SetViewDiffCommand.Execute(null));
        _router.Register(AppCommandIds.ViewBlame, () => _vm.SetViewBlameCommand.Execute(null));
        _router.Register(AppCommandIds.ToggleDiffLayout, () => _vm.ToggleDiffLayoutCommand.Execute(null));
        _router.RegisterAsync(AppCommandIds.ToggleWhitespace, () => _vm.ToggleWhitespaceCommand.ExecuteAsync(null));
        _router.Register(AppCommandIds.NextHunk, () => _vm.JumpToNextHunkCommand.Execute(null));
        _router.Register(AppCommandIds.PrevHunk, () => _vm.JumpToPrevHunkCommand.Execute(null));
        _router.Register(AppCommandIds.JumpDiffToSource, () => _vm.JumpDiffToSourceCommand.Execute(null));
        _router.RegisterAsync(AppCommandIds.NavigateBack, () => _vm.GoBackCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.NavigateForward, () => _vm.GoForwardCommand.ExecuteAsync(null));
        _router.Register(AppCommandIds.FindInFile, () => _vm.FindInCurrentViewCommand.Execute(null));
        _router.Register(AppCommandIds.ToggleSidebar, () => _vm.ToggleSidebarCommand.Execute(null));
        _router.RegisterAsync(AppCommandIds.RefreshRepo, () => _vm.RefreshAllCommand.ExecuteAsync(null));
        _router.Register(AppCommandIds.OpenSettings, () => _vm.OpenSettingsCommand.Execute(null));
        _router.RegisterAsync(AppCommandIds.CloseTab, () => _vm.CloseTabCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.QuickOpen, () => _vm.OpenQuickOpenCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.GoToDefinition, () => _vm.GoToDefinitionCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.AddReviewComment, () => _vm.AddReviewCommentOnCurrentViewCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.CloseOtherTabs, () => _vm.CloseOtherTabsCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.CloseTabsToLeft, () => _vm.CloseTabsToLeftCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.CloseTabsToRight, () => _vm.CloseTabsToRightCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.CloseAllTabs, () => _vm.CloseAllTabsCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.RecentTab, () => SwitchByKeyboardAsync(_vm.CycleRecentTabAsync, false));
        _router.RegisterAsync(AppCommandIds.ReverseRecentTab, () => SwitchByKeyboardAsync(_vm.CycleRecentTabAsync, true));
        _router.RegisterAsync(AppCommandIds.NextTab, () => SwitchByKeyboardAsync(_vm.CycleTabAsync, false));
        _router.RegisterAsync(AppCommandIds.PreviousTab, () => SwitchByKeyboardAsync(_vm.CycleTabAsync, true));
        _router.RegisterAsync(AppCommandIds.NextUnreviewed, _vm.NextUnreviewedAsync);
        _router.Register(AppCommandIds.PinTab, () => { if (!_vm.IsProjectMapActive && _vm.ActiveTab is { } tab) _vm.PinTab(tab); });
        _router.RegisterAsync(AppCommandIds.ToggleProjectMap, () => _vm.ToggleProjectMapCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.LocateInProjectTree, () => _vm.LocateCurrentFileInProjectTreeCommand.ExecuteAsync(null));
        _router.RegisterAsync(AppCommandIds.ToggleRelationsDrawer, () => _vm.ToggleRelationsDrawerCommand.ExecuteAsync(null));
        _router.CommandFilter = IsCommandAllowedInCurrentView;
        _router.CycleEnded += _vm.EndTabCycle;
    }

    private void OnBindingsOrLanguageChanged(object? sender, EventArgs e) => UpdateShortcutTooltips();

    private void UpdateShortcutTooltips()
    {
        string Tip(string labelKey, string cmd) =>
            $"{AppLocalization.GetString(labelKey)} ({_keybindings.FormatForDisplay(_keybindings.GetGesture(cmd))})";

        ToolTip.SetTip(SidebarToggleBtn, Tip("Main_TipToggleSidebar", AppCommandIds.ToggleSidebar));
        ToolTip.SetTip(QuickOpenBtn, Tip("Main_TipQuickOpen", AppCommandIds.QuickOpen));
        ToolTip.SetTip(RefreshBtn, Tip("Main_TipRefresh", AppCommandIds.RefreshRepo));
        ToolTip.SetTip(SettingsBtn, Tip("Main_TipOpenSettings", AppCommandIds.OpenSettings));
        if (WorkspaceGrid is { } grid)
        {
            ToolTip.SetTip(grid.GetControl<Button>("BackBtn"), Tip("Main_TipNavBack", AppCommandIds.NavigateBack));
            ToolTip.SetTip(grid.GetControl<Button>("ForwardBtn"), Tip("Main_TipNavForward", AppCommandIds.NavigateForward));
            ToolTip.SetTip(grid.GetControl<Button>("SourceViewBtn"), Tip("Main_TipViewSource", AppCommandIds.ViewSource));
            ToolTip.SetTip(grid.GetControl<Button>("DiffViewBtn"), Tip("Main_TipViewDiff", AppCommandIds.ViewDiff));
            ToolTip.SetTip(grid.GetControl<Button>("BlameViewBtn"), Tip("Main_TipViewBlame", AppCommandIds.ViewBlame));
            ToolTip.SetTip(grid.GetControl<Button>("ToggleDiffLayoutBtn"), Tip("Main_TipToggleDiffLayout", AppCommandIds.ToggleDiffLayout));
            ToolTip.SetTip(grid.GetControl<Button>("IgnoreWhitespaceBtn"), Tip("Main_TipIgnoreWhitespace", AppCommandIds.ToggleWhitespace));
            ToolTip.SetTip(grid.GetControl<Button>("PrevHunkBtn"), Tip("Main_TipPrevHunk", AppCommandIds.PrevHunk));
            ToolTip.SetTip(grid.GetControl<Button>("NextHunkBtn"), Tip("Main_TipNextHunk", AppCommandIds.NextHunk));
            ToolTip.SetTip(grid.GetControl<Button>("JumpToSourceBtn"), Tip("Main_TipJumpToSource", AppCommandIds.JumpDiffToSource));
            ToolTip.SetTip(grid.GetControl<Button>("ProjectMapTabBtn"), Tip("Map_TipToggleMap", AppCommandIds.ToggleProjectMap));
            ToolTip.SetTip(grid.GetControl<Button>("LocateTreeBtn"), Tip("Map_TipLocateInTree", AppCommandIds.LocateInProjectTree));
            ToolTip.SetTip(grid.GetControl<Button>("RelationsDrawerBtn"), Tip("Map_TipToggleRelations", AppCommandIds.ToggleRelationsDrawer));
        }

        UpdateTitleBar();
    }

    private void UpdateTitleBar()
    {
        if (TitleGrid.Bounds.Width <= 0 || _keybindings is null) return;
        var available = TitleGrid.Bounds.Width - CaptionButtonsLeftSpacer.Width - CaptionButtonsRightSpacer.Width - TitleMark.Width;
        var width = WindowBoundsHelper.QuickOpenWidth(available);
        bool compact = width == 32;
        TitleGrid.ColumnDefinitions[3].Width = compact ? GridLength.Auto : GridLength.Star;
        RepoMenuBtn.MaxWidth = Math.Clamp(available - 420, 76, 164);
        QuickOpenBtn.MaxWidth = width;
        SearchContent.ColumnSpacing = compact ? 0 : 8;
        QuickOpenBtn.Padding = compact ? new Thickness(7, 3) : new Thickness(10, 3);
        SearchCaption.IsVisible = !compact;
        var gesture = _keybindings.GetGesture(AppCommandIds.QuickOpen);
        QuickOpenShortcutBadge.IsVisible = !compact && !string.IsNullOrWhiteSpace(gesture);
        if (QuickOpenShortcutBadge.IsVisible)
            QuickOpenShortcutText.Text = _keybindings.FormatForDisplay(gesture);
    }

    private void ApplyThemeAndFonts(AppSettings settings)
    {
        var app = Application.Current;
        var previousTheme = app?.ActualThemeVariant;
        DiffViewer?.Configure(_syntaxService, settings.CodeFontFamily, settings.CodeFontSize, settings.EffectiveDiffColors);
        if (app is not null)
        {
            app.RequestedThemeVariant = settings.Theme switch
            {
                AppThemeMode.Dark => ThemeVariant.Dark,
                AppThemeMode.Light => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
            _syntaxService.SyncTheme(app.ActualThemeVariant);
        }

        SourceViewer?.Configure(_syntaxService, settings.CodeFontFamily, settings.CodeFontSize);
        BlameViewer?.Configure(_syntaxService, settings.CodeFontFamily, settings.CodeFontSize);
        // 主题实际变化时，DiffViewer 自身的 ActualThemeVariantChanged 已刷新。
        if (previousTheme == app?.ActualThemeVariant) DiffViewer?.RefreshTheme();
    }

    private async Task<string?> PickRepositoryFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = AppLocalization.GetString("Main_PickRepoTitle"),
            AllowMultiple = false
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async void OpenSettingsDialog()
    {
        var settingsVm = new SettingsWindowViewModel(
            _keybindings,
            _storage,
            _vm.Settings,
            updated => _vm.ApplySettings(updated))
        {
            SelectedSectionIndex = _lastSettingsSection,
            GetEngineLabel = () => _vm.SymbolEngineLabel
        };

        var dlg = new SettingsWindow(settingsVm, _router);
        dlg.ApplySafeBounds(this);
        _router.IsSuspended = true;
        try
        {
            await dlg.ShowDialog(this);
            _lastSettingsSection = settingsVm.SelectedSectionIndex;
        }
        finally
        {
            _router.IsSuspended = false;
        }
    }

    private async Task<bool> ShowConfirmDialogAsync(string title, string message)
    {
        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = this.FindResource("BgCanvas") as IBrush,
            Foreground = this.FindResource("FgPrimary") as IBrush
        };

        var cancelBtn = new Button { Content = AppLocalization.GetString("Dialog_Cancel"), Classes = { "pill" } };
        var okBtn = new Button { Content = AppLocalization.GetString("Dialog_ConfirmDiscard"), Classes = { "primary" } };
        cancelBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        okBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };

        dialog.Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13.5 },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelBtn, okBtn }
                    }
                }
            }
        };

        WindowSizingService.ApplyDialogBounds(dialog, this, 420, 240, 300, 160, sizeToContentHeight: true);
        dialog.Closed += (_, _) => tcs.TrySetResult(false);
        await dialog.ShowDialog(this);
        return await tcs.Task;
    }

    private async void OnRecentRepoClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecentRepoItem item } btn)
        {
            btn.FindAncestorOfType<Popup>()?.Close();
            await _vm.OpenRepositoryAsync(item.Path);
        }
    }

    private async void OnRepoMenuSwitchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RepoTabViewModel tab } btn)
        {
            btn.FindAncestorOfType<Popup>()?.Close();
            await _vm.SelectRepoTabCommand.ExecuteAsync(tab);
        }
    }

    private async void OnRepoMenuOpenNewClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            btn.FindAncestorOfType<Popup>()?.Close();
        }

        await _vm.BrowseAndOpenRepositoryCommand.ExecuteAsync(null);
    }

    private async void OnRepoMenuCloseCurrentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            btn.FindAncestorOfType<Popup>()?.Close();
        }

        await _vm.CloseRepoTabCommand.ExecuteAsync(null);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.Source is Visual v &&
            (v.FindAncestorOfType<Button>(includeSelf: true) is not null ||
             v.FindAncestorOfType<TextBox>(includeSelf: true) is not null ||
             v.FindAncestorOfType<ComboBox>(includeSelf: true) is not null))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            e.Handled = true;
            return;
        }

        BeginMoveDrag(e);
    }

    private void SyncWindowChromeInsets()
    {
        if (RootShellBorder is null || CaptionButtonsLeftSpacer is null || CaptionButtonsRightSpacer is null)
        {
            return;
        }

        if (IsExtendedIntoWindowDecorations)
        {
            RootShellBorder.Padding = OffScreenMargin;
            CaptionButtonsLeftSpacer.Width = WindowDecorationMargin.Left;
            CaptionButtonsRightSpacer.Width = Math.Max(
                WindowDecorationMargin.Right,
                OperatingSystem.IsWindows() ? 142 : 0);
        }
        else
        {
            RootShellBorder.Padding = new Thickness(0);
            CaptionButtonsLeftSpacer.Width = 0;
            CaptionButtonsRightSpacer.Width = 0;
        }
        UpdateTitleBar();
    }

    private async void OnWorkingFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (WorkspaceGrid is null || _switchingListSelection || sender is not ListBox list || list.SelectedItem is not FileChangeItemViewModel item)
        {
            return;
        }

        _switchingListSelection = true;
        try
        {
            if (ReferenceEquals(list, StagedList))
            {
                UnstagedList.SelectedItem = null;
            }
            else
            {
                StagedList.SelectedItem = null;
            }
        }
        finally
        {
            _switchingListSelection = false;
        }

        var target = new WorkingTreeTarget(item.IsStaged);
        await _vm.OpenChangeAsync(target, item.Model);
    }

    private async void OnCommitFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: FileChangeItemViewModel item })
        {
            var target = _vm.GetCurrentHistoryTarget();
            if (target is not null)
            {
                await _vm.OpenChangeAsync(target, item.Model);
            }
        }
    }

    private async void OnCommitsSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox list)
        {
            var selected = list.SelectedItems?.OfType<CommitItemViewModel>().ToList() ?? [];
            await _vm.HandleCommitSelectionChangedAsync(selected);
        }
    }

    private async void OnCompareFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: FileChangeItemViewModel item } &&
            _vm.ComparisonResult is { } target && _vm.CompareFiles.Contains(item))
        {
            await _vm.OpenChangeAsync(target, item.Model);
        }
    }

    private async void OnStashFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: FileChangeItemViewModel item } && _vm.SelectedStash is not null)
        {
            await _vm.OpenChangeAsync(_vm.SelectedStash.Target, item.Model);
        }
    }

    private async void OnSwitchBranchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GitBranch branch } btn)
        {
            var popup = btn.FindAncestorOfType<Avalonia.Controls.Primitives.Popup>();
            popup?.Close();
            await _vm.SwitchBranchAsync(branch);
        }
    }

    private async void OnRepoTabSelectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RepoTabViewModel tab })
        {
            await _vm.SelectRepoTabCommand.ExecuteAsync(tab);
        }
    }

    private async void OnRepoTabCloseClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RepoTabViewModel tab })
        {
            await _vm.CloseRepoTabCommand.ExecuteAsync(tab);
        }
    }

    private async void OnLogSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await _vm.LoadLogAsync();
        }
    }

    private async void OnTabSelectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CodeTabViewModel tab })
        {
            await _vm.SelectTabCommand.ExecuteAsync(tab);
        }
    }

    private async void OnTabCloseClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CodeTabViewModel tab })
        {
            await _vm.CloseTabCommand.ExecuteAsync(tab);
        }
    }

    private void OnTabDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<SignalBadgeStrip>(includeSelf: true) != null) return;
        if (sender is Border { DataContext: CodeTabViewModel tab })
        {
            _vm.PinTab(tab);
        }
    }

    private async Task<ReviewCommentDraft?> ShowCommentDialogAsync(
        string filePath,
        ReviewCommentRange range,
        ReviewSeverity severity,
        string body)
    {
        var dlg = new ReviewCommentDialog();
        dlg.Initialize(filePath, range, severity, body);
        dlg.ApplySafeBounds(this);
        _router.IsSuspended = true;
        try
        {
            await dlg.ShowDialog(this);
            return dlg.ResultDraft;
        }
        finally
        {
            _router.IsSuspended = false;
        }
    }

    private async Task<bool> SaveMarkdownFileDialogAsync(string suggestedFileName, string content)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = AppLocalization.GetString("Main_SaveReviewTitle"),
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "md",
            FileTypeChoices =
            [
                new FilePickerFileType(AppLocalization.GetString("Main_MarkdownFileType")) { Patterns = ["*.md"] }
            ]
        });

        var localPath = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(localPath))
        {
            return false;
        }

        await File.WriteAllTextAsync(localPath, content);
        return true;
    }

    private async void OnDrawerCommentSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ReviewCommentItemViewModel item })
        {
            await _vm.JumpToCommentAsync(item.Model);
        }
    }

    private async void OnDrawerEditCommentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReviewCommentItemViewModel item })
        {
            await _vm.EditCommentAsync(item.Model);
        }
    }

    private async void OnDrawerDeleteCommentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReviewCommentItemViewModel item })
        {
            await _vm.DeleteCommentAsync(item.Model);
        }
    }

    private void OnCloseCommentsClick(object? sender, RoutedEventArgs e)
    {
        _vm.IsCommentsDrawerVisible = false;
    }

    private void OnCommentsBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm.IsProjectDrawerVisible)
        {
            _vm.IsProjectDrawerVisible = false;
            if (_vm.IsProjectMapActive) ProjectMapViewer?.FocusSelectedNode();
        }
        if (_vm.IsCommentsDrawerVisible)
        {
            _vm.IsCommentsDrawerVisible = false;
        }
        e.Handled = true;
    }

    private void OnHorizontalTabStripWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.Extent.Width <= sv.Viewport.Width)
        {
            return;
        }

        if (Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y))
        {
            return;
        }

        var delta = -e.Delta.Y;
        if (Math.Abs(delta) < 0.001)
        {
            return;
        }

        var maxOffset = Math.Max(0, sv.Extent.Width - sv.Viewport.Width);
        var nextX = Math.Clamp(sv.Offset.X + delta * 48.0, 0, maxOffset);
        sv.Offset = new Vector(nextX, sv.Offset.Y);
        e.Handled = true;
    }

    private void ApplyInitialWindowPlacement(WindowBoundsState? initialBounds)
    {
        var screens = WindowSizingService.GetScreenWorkAreas(this);
        if (screens.Count > 0)
        {
            _placementInitializedWithScreens = true;
        }

        var placement = WindowBoundsHelper.ResolveMainWindowPlacement(screens, initialBounds);
        MinWidth = placement.MinWidth;
        MinHeight = placement.MinHeight;
        Width = placement.Width;
        Height = placement.Height;
        Position = new PixelPoint(placement.X, placement.Y);
        _lastNormalBounds = new WindowBoundsState(
            placement.X,
            placement.Y,
            placement.Width,
            placement.Height,
            placement.IsMaximized);

        if (placement.IsMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void CaptureNormalWindowBounds()
    {
        if (WindowState != WindowState.Normal)
        {
            return;
        }

        var w = ClientSize.Width > 0 ? ClientSize.Width : Width;
        var h = ClientSize.Height > 0 ? ClientSize.Height : Height;
        if (!double.IsFinite(w) || w <= 0 || !double.IsFinite(h) || h <= 0)
        {
            return;
        }

        _lastNormalBounds = new WindowBoundsState(Position.X, Position.Y, w, h, false);
    }

    private void SaveCurrentWindowBounds()
    {
        if (_isClosingSaved)
        {
            return;
        }

        _isClosingSaved = true;
        EndDrawerResize();
        CaptureNormalWindowBounds();
        var baseBounds = _lastNormalBounds ?? new WindowBoundsState(
            Position.X,
            Position.Y,
            double.IsFinite(Width) && Width > 0 ? Width : WindowBoundsHelper.DefaultMainWidth,
            double.IsFinite(Height) && Height > 0 ? Height : WindowBoundsHelper.DefaultMainHeight,
            false);

        var toSave = baseBounds with { IsMaximized = WindowState == WindowState.Maximized };
        try
        {
            Task.WaitAll([_drawerWrite, Task.Run(() => _storage.SaveWindowBoundsAsync(toSave))], 500);
        }
        catch
        {
            // 持久化窗口状态失败不应阻塞应用关闭
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.HasRepo))
        {
            if (_vm.HasRepo) CreateWorkspace();
            else ReleaseWorkspace();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ActiveTab) or nameof(MainWindowViewModel.StagedHeader)
            or nameof(MainWindowViewModel.UnstagedHeader) or nameof(MainWindowViewModel.WorkingTreeClean))
        {
            SyncWorkingTreeListRows();
            SyncWorkingFileSelection();
            if (e.PropertyName == nameof(MainWindowViewModel.ActiveTab)) RevealActiveTab();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsSidebarVisible))
        {
            SyncSidebarColumnWidth();
            UpdateCommentsDrawerPresentation();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.IsCommentsDrawerVisible)
            or nameof(MainWindowViewModel.IsProjectDrawerVisible)
            or nameof(MainWindowViewModel.IsProjectMapActive))
        {
            UpdateCommentsDrawerPresentation();
        }
    }

    private void SyncWorkingFileSelection()
    {
        if (WorkspaceGrid is null || _switchingListSelection) return;
        _switchingListSelection = true;
        try
        {
            var tab = _vm.ActiveTab;
            var working = tab?.Target as WorkingTreeTarget;
            StagedList.SelectedItem = working?.StagedOnly == true
                ? _vm.StagedFiles.FirstOrDefault(f => f.Path == tab!.File.Path) : null;
            UnstagedList.SelectedItem = working?.StagedOnly == false
                ? _vm.UnstagedFiles.FirstOrDefault(f => f.Path == tab!.File.Path) : null;
        }
        finally
        {
            _switchingListSelection = false;
        }
    }

    private void SyncSidebarColumnWidth()
    {
        if (WorkspaceGrid is null || WorkspaceGrid.ColumnDefinitions.Count == 0)
        {
            return;
        }

        var sidebarColumn = WorkspaceGrid.ColumnDefinitions[0];
        if (_vm.IsSidebarVisible)
        {
            var clamped = WindowBoundsHelper.ClampSidebarWidth(_savedSidebarWidth, WorkspaceGrid.Bounds.Width);
            sidebarColumn.MinWidth = 180;
            sidebarColumn.MaxWidth = 420;
            sidebarColumn.Width = new GridLength(clamped);
        }
        else
        {
            if (sidebarColumn.Width.IsAbsolute && sidebarColumn.Width.Value >= 180)
            {
                _savedSidebarWidth = sidebarColumn.Width.Value;
            }

            sidebarColumn.MinWidth = 0;
            sidebarColumn.MaxWidth = 0;
            sidebarColumn.Width = new GridLength(0);
        }

        MainCanvasBorder.Margin = _vm.IsSidebarVisible
            ? new Thickness(0, 2, 8, 4)
            : new Thickness(8, 2, 8, 4);
    }

    private void ClampSidebarOnResize()
    {
        if (WorkspaceGrid is null || !_vm.IsSidebarVisible || WorkspaceGrid.Bounds.Width <= 0 || WorkspaceGrid.ColumnDefinitions.Count == 0)
        {
            return;
        }

        var sidebarColumn = WorkspaceGrid.ColumnDefinitions[0];
        var current = sidebarColumn.Width.IsAbsolute ? sidebarColumn.Width.Value : _savedSidebarWidth;
        if (current >= 180)
        {
            _savedSidebarWidth = current;
        }

        var clamped = WindowBoundsHelper.ClampSidebarWidth(current, WorkspaceGrid.Bounds.Width);
        if (Math.Abs(clamped - current) > 0.5)
        {
            sidebarColumn.Width = new GridLength(clamped);
        }
    }

    private void UpdateCommentsDrawerPresentation()
    {
        if (WorkspaceGrid is null) return;
        if (!_vm.IsProjectDrawerVisible) EndDrawerResize();
        var anyVisible = _vm.IsCommentsDrawerVisible || _vm.IsProjectDrawerVisible;
        if (!anyVisible)
        {
            CommentsOverlayBackdrop.IsVisible = false;
            CommentsDrawer.BoxShadow = default;
            ProjectDrawer.BoxShadow = default;
            return;
        }

        var windowWidth = ClientSize.Width > 0 ? ClientSize.Width : Width;
        var hostWidth = CodeAndCommentsGrid.Bounds.Width;
        var useOverlay = WindowBoundsHelper.ShouldOverlayCommentsDrawer(windowWidth, hostWidth);
        if (_drawerDrag is { } drag && drag.Overlay != useOverlay) EndDrawerResize();
        ApplyDrawerPresentation(CommentsDrawer, _vm.IsCommentsDrawerVisible, useOverlay,
            useOverlay ? WindowBoundsHelper.ComputeOverlayDrawerWidth(hostWidth) : 270);
        ApplyDrawerPresentation(ProjectDrawer, _vm.IsProjectDrawerVisible, useOverlay,
            WindowBoundsHelper.ClampProjectDrawerWidth(_desiredDrawerWidth, hostWidth, useOverlay));
        CommentsOverlayBackdrop.IsVisible = useOverlay;
    }

    private static void ApplyDrawerPresentation(Border drawer, bool isVisible, bool useOverlay, double width)
    {
        if (!isVisible) return;
        drawer.Width = width;
        if (useOverlay)
        {
            Grid.SetColumn(drawer, 0);
            Grid.SetColumnSpan(drawer, 2);
            drawer.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            drawer.BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = -6,
                OffsetY = 0,
                Blur = 20,
                Spread = 0,
                Color = Color.FromArgb(0x48, 0, 0, 0)
            });
        }
        else
        {
            Grid.SetColumn(drawer, 1);
            Grid.SetColumnSpan(drawer, 1);
            drawer.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            drawer.BoxShadow = default;
        }
    }

    private void ClearViewerControls(CodeViewMode? keepMode)
    {
        if (keepMode != CodeViewMode.Diff)
        {
            DiffViewer?.Clear();
        }

        if (keepMode != CodeViewMode.Source)
        {
            SourceViewer?.Clear();
        }

        if (keepMode != CodeViewMode.Blame)
        {
            BlameViewer?.Clear();
        }
    }

    private void ScheduleMemoryTrim(bool repoSwitched = false)
    {
        _pendingRepoSwitchTrim |= repoSwitched;
        // 合并连续关页与切仓请求，延迟结束时重新检查用户是否已打开文件。
        _ = _memoryTrim.RunAsync(async ct =>
        {
            await Task.Delay(MemoryTrimPolicy.DelayMilliseconds(_vm.HasActiveTab), ct);
            if (ct.IsCancellationRequested) return;
            var isRepoSwitch = _pendingRepoSwitchTrim;
            _pendingRepoSwitchTrim = false;
            var hasActiveTab = _vm.HasActiveTab;
            var info = GC.GetGCMemoryInfo();
            var heapBytes = MemoryTrimPolicy.EstimateHeapBytes(
                GC.GetTotalMemory(false), info.HeapSizeBytes, info.FragmentedBytes);
            var policy = MemoryTrimPolicy.Select(hasActiveTab, heapBytes,
                info.MemoryLoadBytes, info.HighMemoryLoadThresholdBytes, isRepoSwitch);

            if (!hasActiveTab || isRepoSwitch) PurgeGraphicsCaches();

            await Task.Run(() =>
            {
                if (ct.IsCancellationRequested) return;
                CollectMemory(policy.Mode);
                if (!policy.DrainFinalizers || ct.IsCancellationRequested) return;

                // 首轮回收只会将带终结器的对象入队。空闲后可能长期没有下一轮 GC。
                GC.WaitForPendingFinalizers();
                if (!ct.IsCancellationRequested) CollectMemory(policy.Mode);
            }, ct);

            if (!ct.IsCancellationRequested && !hasActiveTab && !_vm.HasActiveTab)
                PurgeGraphicsCaches();
        });
    }

    private static void CollectMemory(GCCollectionMode mode)
    {
        var compact = mode == GCCollectionMode.Aggressive;
        if (compact)
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, mode, blocking: compact, compacting: compact);
    }

    private static void PurgeGraphicsCaches()
    {
        try
        {
            SkiaSharp.SKGraphics.PurgeAllCaches();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private void OnCodeTabContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (e.Cancel || sender is not ContextMenu menu)
        {
            return;
        }

        TrackTabMenu(menu);
        _contextMenuCodeTab = (menu.PlacementTarget as Control)?.DataContext as CodeTabViewModel
            ?? menu.DataContext as CodeTabViewModel;
        UpdateBatchCloseMenuItems(menu.Items, kind => _vm.CanCloseTabsBatch(_contextMenuCodeTab, kind));
    }

    private async void OnCodeTabContextMenuItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || !TryParseBatchCloseKind(item.Tag, out var kind))
        {
            return;
        }

        var tab = item.DataContext as CodeTabViewModel
            ?? (item.FindAncestorOfType<ContextMenu>()?.PlacementTarget as Control)?.DataContext as CodeTabViewModel
            ?? _contextMenuCodeTab;
        _contextMenuCodeTab = null;
        if (tab is not null) await _vm.CloseTabsBatchAsync(tab, kind);
    }

    private void OnCodeTabActionsMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        UpdateBatchCloseMenuItems(flyout.Items, kind => _vm.CanCloseTabsBatch(_vm.ActiveTab, kind));
    }

    private async void OnCodeTabActionsMenuItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || !TryParseBatchCloseKind(item.Tag, out var kind))
        {
            return;
        }

        await _vm.CloseTabsBatchAsync(_vm.ActiveTab, kind);
    }

    private void OnRepoTabContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (e.Cancel || sender is not ContextMenu menu)
        {
            return;
        }

        TrackTabMenu(menu);
        _contextMenuRepoTab = (menu.PlacementTarget as Control)?.DataContext as RepoTabViewModel
            ?? menu.DataContext as RepoTabViewModel;
        UpdateBatchCloseMenuItems(menu.Items, kind => _vm.CanCloseRepoTabsBatch(_contextMenuRepoTab, kind));
    }

    private async void OnRepoTabContextMenuItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || !TryParseBatchCloseKind(item.Tag, out var kind))
        {
            return;
        }

        var tab = item.DataContext as RepoTabViewModel
            ?? (item.FindAncestorOfType<ContextMenu>()?.PlacementTarget as Control)?.DataContext as RepoTabViewModel
            ?? _contextMenuRepoTab;
        _contextMenuRepoTab = null;
        if (tab is not null) await _vm.CloseRepoTabsBatchAsync(tab, kind);
    }

    private void OnRepoTabActionsMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        UpdateBatchCloseMenuItems(flyout.Items, kind => _vm.CanCloseRepoTabsBatch(_vm.ActiveRepoTab, kind));
    }

    private async void OnRepoTabActionsMenuItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || !TryParseBatchCloseKind(item.Tag, out var kind))
        {
            return;
        }

        await _vm.CloseRepoTabsBatchAsync(_vm.ActiveRepoTab, kind);
    }

    private static void UpdateBatchCloseMenuItems(System.Collections.IEnumerable items, Func<TabBatchCloseKind, bool> canExecute)
    {
        foreach (var entry in items)
        {
            if (entry is MenuItem menuItem && TryParseBatchCloseKind(menuItem.Tag, out var kind))
            {
                menuItem.IsEnabled = canExecute(kind);
            }
        }
    }

    private static bool TryParseBatchCloseKind(object? tag, out TabBatchCloseKind kind)
    {
        if (tag is TabBatchCloseKind parsed)
        {
            kind = parsed;
            return true;
        }

        if (tag is string text && Enum.TryParse(text, ignoreCase: true, out kind))
        {
            return true;
        }

        kind = default;
        return false;
    }

    private void TrackTabMenu(ContextMenu menu)
    {
        _contextMenuCodeTab = null;
        _contextMenuRepoTab = null;
        var version = ++_contextMenuVersion;
        menu.Closed += OnClosed;

        void OnClosed(object? sender, RoutedEventArgs e)
        {
            menu.Closed -= OnClosed;
            // Closed 可能先于 Click 到达，等本轮事件分发完成再清理。
            Dispatcher.UIThread.Post(() =>
            {
                if (version != _contextMenuVersion) return;
                _contextMenuCodeTab = null;
                _contextMenuRepoTab = null;
            });
        }
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_contextMenuCodeTab is { } code && !_vm.OpenTabs.Contains(code)) _contextMenuCodeTab = null;
        if (_contextMenuRepoTab is { } repo && !_vm.RepoTabs.Contains(repo)) _contextMenuRepoTab = null;
    }

    private void OnBranchFlyoutOpening(object? sender, EventArgs e)
    {
        _ = _vm.EnsureBranchesLoadedAsync();
    }

    private void SyncWorkingTreeListRows()
    {
        if (WorkspaceGrid is null) return;
        var listsGrid = WorkspaceGrid.GetControl<Grid>("WorkingTreeListsGrid");
        var splitter = WorkspaceGrid.GetControl<GridSplitter>("WorkingTreeSplitter");
        var hasStaged = _vm.StagedFiles.Count > 0;
        var hasUnstaged = _vm.UnstagedFiles.Count > 0;

        if (hasStaged && hasUnstaged)
        {
            StagedList.IsVisible = true;
            UnstagedList.IsVisible = true;
            splitter.IsVisible = true;
            if (!_workingTreeBothPopulated)
            {
                listsGrid.RowDefinitions[0].MinHeight = 68;
                listsGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                listsGrid.RowDefinitions[1].Height = GridLength.Auto;
                listsGrid.RowDefinitions[2].MinHeight = 68;
                listsGrid.RowDefinitions[2].Height = new GridLength(1.6, GridUnitType.Star);
                _workingTreeBothPopulated = true;
            }
            return;
        }

        _workingTreeBothPopulated = false;
        splitter.IsVisible = false;
        listsGrid.RowDefinitions[1].Height = new GridLength(0);

        if (hasStaged)
        {
            StagedList.IsVisible = true;
            UnstagedList.IsVisible = false;
            listsGrid.RowDefinitions[0].MinHeight = 0;
            listsGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            listsGrid.RowDefinitions[2].MinHeight = 0;
            listsGrid.RowDefinitions[2].Height = GridLength.Auto;
        }
        else if (hasUnstaged)
        {
            StagedList.IsVisible = false;
            UnstagedList.IsVisible = true;
            listsGrid.RowDefinitions[0].MinHeight = 0;
            listsGrid.RowDefinitions[0].Height = GridLength.Auto;
            listsGrid.RowDefinitions[2].MinHeight = 0;
            listsGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            StagedList.IsVisible = false;
            UnstagedList.IsVisible = false;
            listsGrid.RowDefinitions[0].MinHeight = 0;
            listsGrid.RowDefinitions[0].Height = GridLength.Auto;
            listsGrid.RowDefinitions[2].MinHeight = 0;
            listsGrid.RowDefinitions[2].Height = GridLength.Auto;
        }
    }

    private void OnPinTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CodeTabViewModel tab }) _vm.PinTab(tab);
    }

    private void RevealActiveTab()
    {
        if (_vm.ActiveTab is not { } tab) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (tab != _vm.ActiveTab || WorkspaceGrid is not { } grid) return;
            grid.GetControl<ItemsControl>("CodeTabs").ContainerFromItem(tab)?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private async Task SwitchByKeyboardAsync(Func<bool, Task> switchTab, bool reverse)
    {
        var fromViewer = DiffViewer?.IsKeyboardFocusWithin == true || SourceViewer?.IsKeyboardFocusWithin == true ||
            BlameViewer?.IsKeyboardFocusWithin == true || FocusManager?.GetFocusedElement() is null;
        var loading = switchTab(reverse);
        var destination = _vm.ActiveTab;
        await loading;
        // 切到另一类查看器后原焦点控件已隐藏。用户主动移到侧栏或输入框时保留其选择。
        if (!fromViewer || destination is null || destination != _vm.ActiveTab ||
            FocusManager?.GetFocusedElement() is not null || !IsActive || QuickOpenOverlay.IsVisible) return;
        switch (destination.ViewMode)
        {
            case CodeViewMode.Diff: DiffViewer?.GetControl<ListBox>("DiffList").Focus(); break;
            case CodeViewMode.Source: SourceViewer?.GetControl<AvaloniaEdit.TextEditor>("Editor").TextArea.Focus(); break;
            case CodeViewMode.Blame: BlameViewer?.GetControl<AvaloniaEdit.TextEditor>("Editor").TextArea.Focus(); break;
        }
    }

    private async void OnSelectedChangeTapped(object? sender, TappedEventArgs e)
    {
        // 快搜或 F12 后原行仍可能被选中，再点一次不会触发 SelectionChanged。
        if (sender is not ListBox { SelectedItem: FileChangeItemViewModel item } ||
            e.Source is not Visual source || source.FindAncestorOfType<Button>(includeSelf: true) is not null ||
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext != item) return;
        await _vm.ReopenSelectedChangeAsync(item);
    }

    private ProjectMapControl EnsureProjectMapViewer()
    {
        if (ProjectMapViewer is { } existing) return existing;
        var control = new ProjectMapControl();
        control.Bind(_vm.ProjectMap);
        WorkspaceGrid!.GetControl<Decorator>("ProjectMapHost").Child = control;
        ProjectMapViewer = control;
        return control;
    }

    private bool IsDrawerOverlayActive()
    {
        if (WorkspaceGrid is null) return false;
        var windowWidth = ClientSize.Width > 0 ? ClientSize.Width : Width;
        return WindowBoundsHelper.ShouldOverlayCommentsDrawer(windowWidth, CodeAndCommentsGrid.Bounds.Width);
    }

    private bool IsCommandAllowedInCurrentView(string commandId)
    {
        if (!_vm.IsProjectMapActive) return true;
        return commandId is not (
            AppCommandIds.ViewSource or
            AppCommandIds.ViewDiff or
            AppCommandIds.ViewBlame or
            AppCommandIds.ToggleDiffLayout or
            AppCommandIds.ToggleWhitespace or
            AppCommandIds.NextHunk or
            AppCommandIds.PrevHunk or
            AppCommandIds.JumpDiffToSource or
            AppCommandIds.FindInFile or
            AppCommandIds.GoToDefinition or
            AppCommandIds.AddReviewComment or
            AppCommandIds.CloseTab or
            AppCommandIds.CloseOtherTabs or
            AppCommandIds.CloseTabsToLeft or
            AppCommandIds.CloseTabsToRight or
            AppCommandIds.CloseAllTabs or
            AppCommandIds.PinTab);
    }

    private void OnMainWindowTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || QuickOpenOverlay.IsVisible)
        {
            return;
        }

        if (e.Source is TextBox)
        {
            return;
        }

        if (_vm.HandleEscapeHierarchy())
        {
            e.Handled = true;
        }
    }

    private void OnMapBreadcrumbClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProjectMapBreadcrumbItem item })
        {
            _vm.ProjectMap.NavigateToScope(item.ScopePath);
        }
    }

    private sealed record DrawerDrag(IPointer Pointer, Border Handle, double X, double Width, double Desired, bool Overlay);
    private const double DrawerWidthTolerance = 0.01;
    private DrawerDrag? _drawerDrag;
    private double _desiredDrawerWidth;
    private Task _drawerWrite = Task.CompletedTask;

    private void OnDrawerResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border handle || _drawerDrag != null || e.Pointer.Type != PointerType.Mouse ||
            e.GetCurrentPoint(handle).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;

        e.Handled = true;
        if (e.ClickCount == 2)
        {
            var changed = Math.Abs(_desiredDrawerWidth - WindowBoundsHelper.DefaultProjectDrawerWidth) > DrawerWidthTolerance;
            _desiredDrawerWidth = WindowBoundsHelper.DefaultProjectDrawerWidth;
            UpdateCommentsDrawerPresentation();
            if (changed) QueueDrawerWrite();
            return;
        }

        var drawer = ProjectDrawer;
        var width = double.IsFinite(drawer.Width) && drawer.Width > 0 ? drawer.Width : drawer.Bounds.Width;
        _drawerDrag = new(e.Pointer, handle, e.GetPosition(CodeAndCommentsGrid).X,
            width, _desiredDrawerWidth, CommentsOverlayBackdrop.IsVisible);
        handle.Classes.Set("dragging", true);
        e.Pointer.Capture(handle);
    }

    private void OnDrawerResizeMoved(object? sender, PointerEventArgs e)
    {
        if (_drawerDrag is not { } drag || e.Pointer != drag.Pointer) return;
        e.Handled = true;
        var host = CodeAndCommentsGrid;
        var point = e.GetCurrentPoint(host);
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndDrawerResize();
            return;
        }

        var target = Math.Clamp(drag.Width + (drag.X - point.Position.X),
            WindowBoundsHelper.MinProjectDrawerWidth, WindowBoundsHelper.MaxPersistedProjectDrawerWidth);
        var width = WindowBoundsHelper.ClampProjectDrawerWidth(target, host.Bounds.Width, drag.Overlay);
        _desiredDrawerWidth = width >= WindowBoundsHelper.MinProjectDrawerWidth &&
            Math.Abs(width - drag.Width) > DrawerWidthTolerance ? width : drag.Desired;
        if (Math.Abs(width - ProjectDrawer.Width) > DrawerWidthTolerance)
            ProjectDrawer.Width = width;
    }

    private void OnDrawerResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_drawerDrag?.Pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        e.Handled = true;
        EndDrawerResize();
    }

    private void OnDrawerResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_drawerDrag?.Pointer == e.Pointer) EndDrawerResize();
    }

    private void OnDrawerResizeUnloaded(object? sender, RoutedEventArgs e)
    {
        if (_drawerDrag?.Handle == sender) EndDrawerResize();
    }

    private void EndDrawerResize()
    {
        if (_drawerDrag is not { } drag) return;
        _drawerDrag = null;
        drag.Handle.Classes.Set("dragging", false);
        if (drag.Pointer.Captured == drag.Handle) drag.Pointer.Capture(null);
        if (Math.Abs(_desiredDrawerWidth - drag.Desired) > DrawerWidthTolerance) QueueDrawerWrite();
    }

    private void QueueDrawerWrite()
    {
        var previous = _drawerWrite;
        var width = _desiredDrawerWidth;
        _drawerWrite = Task.Run(async () =>
        {
            await previous;
            try { await _storage.SaveProjectDrawerWidthAsync(width); }
            catch { /* A failed preference write must not interrupt the next resize. */ }
        });
    }
}
