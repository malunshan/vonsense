using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Storage;

namespace VonSense.App.ViewModels;

public enum SidebarMode
{
    WorkingTree,
    HistoryLog,
    BranchCompare,
    Stash
}

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IGitService _git;
    private readonly IAppStorage _storage;
    private readonly IKeybindingService _keybindings;
    private readonly ISymbolService _symbols;
    private readonly RepoFileWatcher _watcher = new();
    private NavigationHistory _navHistory = new();
    private bool _suppressNavPush;
    private CommitRangeTarget? _activeCommitRangeTarget;
    private List<BlameTrailEntry> _blameTrail = [];
    private string? _overrideBlameRevision;
    private string? _overrideBlameFilePath;
    private Func<string> _statusFactory = () => AppLocalization.GetString("Status_Ready");
    private int _commitRangeCount;
    private int _comparisonVersion;
    private readonly LatestOperation _preindex = new();
    private readonly LatestOperation _contentLoad = new();
    private readonly LatestOperation _quickOpenLoad = new();
    private readonly LatestOperation _definitionLookup = new();
    private readonly LatestOperation _logLoad = new();
    private readonly LatestOperation _stashLoad = new();
    private Task? _branchLoad;
    private int _branchLoadVersion;
    private int _historyLoadVersion;
    private int _repoVersion;
    private int _viewVersion;
    private int _workingTreeRequest;
    private readonly List<RepoTabViewModel?> _busyOwners = [];
    private bool _blameReady;
    private int _commentsVersion;
    private ReviewTarget? _commentsTarget;
    private bool _suppressComparisonInvalidation;
    private bool _branchesLoaded;
    private bool _logLoaded;
    private bool _suppressModeLoad;
    private string? _pendingCompareBaseRef;
    private string? _pendingCompareTargetRef;
    public BranchCompareTarget? ComparisonResult { get; private set; }

    [ObservableProperty]
    private bool _needsComparison;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCleanActions))]
    private bool _workingTreeClean;

    [ObservableProperty]
    private bool _noHistory;

    public bool NoComments => TargetComments.Count == 0;
    public bool ShowCleanActions => WorkingTreeClean && IsWorkingTreeMode;

    [ObservableProperty]
    private bool _noStashes;
    private string _commitRangeOldestShortSha = string.Empty;
    private string _commitRangeNewestShortSha = string.Empty;

    [ObservableProperty]
    private bool _hasRepo;

    [ObservableProperty]
    private string _repoPath = string.Empty;

    [ObservableProperty]
    private string _repoDisplayName = "VonSense";

    [ObservableProperty]
    private string _currentBranch = string.Empty;

    [ObservableProperty]
    private string _branchAheadBehind = string.Empty;

    [ObservableProperty]
    private SidebarMode _mode = SidebarMode.WorkingTree;

    [ObservableProperty]
    private bool _isSidebarVisible = true;

    [ObservableProperty]
    private bool _isCommitDrawerExpanded = true;

    [ObservableProperty]
    private string _commitMessage = string.Empty;

    [ObservableProperty]
    private bool _isAmend;

    [ObservableProperty]
    private string _logSearchQuery = string.Empty;

    [ObservableProperty]
    private CommitItemViewModel? _selectedCommit;

    [ObservableProperty]
    private CodeTabViewModel? _activeTab;

    [ObservableProperty]
    private CodeViewMode _currentViewMode = CodeViewMode.Diff;

    [ObservableProperty]
    private DiffLayoutMode _diffLayout = DiffLayoutMode.Split;

    [ObservableProperty]
    private bool _ignoreWhitespace;

    [ObservableProperty]
    private string _statusMessage = AppLocalization.GetString("Status_Ready");

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private AppSettings _settings = AppSettings.Default;

    [ObservableProperty]
    private bool _isCommentsDrawerVisible;

    [ObservableProperty]
    private string _workingTreeProgressText = string.Empty;

    [ObservableProperty]
    private string _commitProgressText = string.Empty;

    [ObservableProperty]
    private string _commitFilesHeader = AppLocalization.GetString("Main_CommitFilesSingleHeader");

    [ObservableProperty]
    private RepoTabViewModel? _activeRepoTab;

    [ObservableProperty]
    private GitBranch? _compareBaseBranch;

    [ObservableProperty]
    private GitBranch? _compareTargetBranch;

    [ObservableProperty]
    private bool _compareThreeDot = true;

    [ObservableProperty]
    private string _compareProgressText = string.Empty;

    [ObservableProperty]
    private StashItemViewModel? _selectedStash;

    [ObservableProperty]
    private string _newStashMessage = string.Empty;

    [ObservableProperty]
    private bool _stashIncludeUntracked = true;

    [ObservableProperty]
    private string _stashProgressText = string.Empty;

    public MainWindowViewModel(
        IGitService git,
        IAppStorage storage,
        IKeybindingService keybindings,
        ISymbolService symbols)
    {
        _git = git;
        _storage = storage;
        _keybindings = keybindings;
        _symbols = symbols;

        CompareFiles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(CompareFilesHeader));
        OpenTabs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasOpenTabs));
        AppLocalization.LanguageChanged += OnLanguageChanged;

        _watcher.RepositoryChanged += async (_, _) =>
        {
            if (HasRepo && !IsBusy)
            {
                _symbols.InvalidateWorkingTree(RepoPath);
                await RefreshWorkingTreeFromWatcherAsync();
            }
        };
    }

    public ObservableCollection<RecentRepoItem> RecentRepos { get; } = [];
    public ObservableCollection<RepoTabViewModel> RepoTabs { get; } = [];
    public ObservableCollection<GitBranch> LocalBranches { get; } = [];
    public ObservableCollection<GitBranch> AllBranches { get; } = [];
    public ObservableCollection<FileChangeItemViewModel> StagedFiles { get; } = [];
    public ObservableCollection<FileChangeItemViewModel> UnstagedFiles { get; } = [];
    public ObservableCollection<CommitItemViewModel> Commits { get; } = [];
    public ObservableCollection<FileChangeItemViewModel> CommitFiles { get; } = [];
    public ObservableCollection<FileChangeItemViewModel> CompareFiles { get; } = [];
    public ObservableCollection<StashItemViewModel> Stashes { get; } = [];
    public ObservableCollection<FileChangeItemViewModel> StashFiles { get; } = [];
    public ObservableCollection<CodeTabViewModel> OpenTabs { get; } = [];
    public ObservableCollection<ReviewCommentItemViewModel> TargetComments { get; } = [];

    public bool IsWorkingTreeMode => Mode == SidebarMode.WorkingTree;
    public bool IsHistoryLogMode => Mode == SidebarMode.HistoryLog;
    public bool IsBranchCompareMode => Mode == SidebarMode.BranchCompare;
    public bool IsStashMode => Mode == SidebarMode.Stash;
    public bool IsSourceView => CurrentViewMode == CodeViewMode.Source;
    public bool IsDiffView => CurrentViewMode == CodeViewMode.Diff;
    public bool IsBlameView => CurrentViewMode == CodeViewMode.Blame;
    public bool CanCommentOnVersion => !IsBlameView || (_blameReady && _blameTrail.Count == 0);
    public bool IsSplitLayout => DiffLayout == DiffLayoutMode.Split;
    public string DiffLayoutShortLabel => AppLocalization.GetString(IsSplitLayout ? "Main_DiffLayoutSplitShort" : "Main_DiffLayoutUnifiedShort");
    public bool CanGoBack => _navHistory.CanGoBack;
    public bool CanGoForward => _navHistory.CanGoForward;
    public bool HasActiveTab => ActiveTab is not null;
    public bool HasOpenTabs => OpenTabs.Count > 0;
    public bool HasRecentRepos => RecentRepos.Count > 0;
    public bool HasRepoTabs => RepoTabs.Count > 0;
    public bool HasMultipleRepoTabs => RepoTabs.Count > 1;
    public bool CanCommit => HasRepo && !string.IsNullOrWhiteSpace(CommitMessage) && (StagedFiles.Count > 0 || IsAmend);
    public string StagedHeader => AppLocalization.Format("Main_StagedHeader", StagedFiles.Count);
    public string UnstagedHeader => AppLocalization.Format("Main_UnstagedHeader", UnstagedFiles.Count);
    public string CommentsHeader => AppLocalization.Format("Main_CommentsHeader", TargetComments.Count);
    public string SymbolEngineLabel => AppLocalization.Format("Main_SymbolEngineLabel", _symbols.ActiveEngineLabel);
    public string CompareFilesHeader => AppLocalization.Format("Main_CompareFilesCount", CompareFiles.Count);
    public string StatusBranchText => AppLocalization.Format("Main_StatusBranch", CurrentBranch);

    partial void OnCurrentBranchChanged(string value) => OnPropertyChanged(nameof(StatusBranchText));

    // UI 视口交互回调（由 MainWindow 代码隐藏层挂载）
    public Func<Task<string?>>? PickFolderAsync { get; set; }
    public Func<string, string, Task<bool>>? ConfirmActionAsync { get; set; }
    public Action? OpenSettingsRequested { get; set; }
    public Func<int>? GetCurrentEditorLine { get; set; }
    public Action<FilePreview, DiffLayoutMode, bool, int?, IReadOnlyList<ReviewComment>, SubmoduleDiffSummary?>? RenderDiff { get; set; }
    public Action<string, string, FileDiff?, int?>? RenderSource { get; set; }
    public Action<BlameDocument, int?>? RenderBlame { get; set; }
    public Action<IReadOnlyList<BlameTrailEntry>, string?, string?>? UpdateBlameTrailUI { get; set; }
    public Action<DiffLayoutMode>? UpdateDiffLayoutOnly { get; set; }
    public Action? JumpToNextHunkAction { get; set; }
    public Action? JumpToPrevHunkAction { get; set; }
    public Action? RequestJumpToSourceFromDiffAction { get; set; }
    public Action? OpenFindInSourceAction { get; set; }
    public Action<AppSettings>? ApplyAppSettings { get; set; }
    public Func<string, ReviewCommentRange, ReviewSeverity, string, Task<Views.ReviewCommentDraft?>>? OpenCommentDialogAsync { get; set; }
    public Action<IReadOnlyList<string>, Func<string, CancellationToken, Task<IReadOnlyList<SymbolLocation>>>, Func<string, CancellationToken, Task<IReadOnlyList<TextSearchMatch>>>, string>? ShowQuickOpenAction { get; set; }
    public Action<string, IReadOnlyList<SymbolLocation>>? ShowSymbolCandidatesAction { get; set; }
    public Func<(int Line, int Column, string SymbolName)?>? GetSourceCaretSymbolAction { get; set; }
    public Func<(int Line, DiffSide Side, int Column, string SymbolName)?>? GetDiffFocusedSymbolAction { get; set; }
    public Func<(int StartLine, int EndLine)>? GetSourceSelectedRangeAction { get; set; }
    public Func<ReviewCommentRange?>? GetDiffCommentRangeAction { get; set; }
    public Action<string>? FocusDiffCommentAction { get; set; }
    public Func<string, Task>? CopyToClipboardAsync { get; set; }
    public Func<string, string, Task<bool>>? SaveMarkdownFileAsync { get; set; }
    public Action<CodeViewMode?>? ClearViewers { get; set; }
    public Action? ClearQuickOpen { get; set; }
    public Action? ReleaseHighlightingCaches { get; set; }
    public Action? TrimHighlightingCaches { get; set; }
    public Action? RequestMemoryTrim { get; set; }
    public Action? RequestRepoSwitchMemoryTrim { get; set; }

    public async Task InitializeAsync(IReadOnlyList<string> initialRepoPaths, AppSettings? initialSettings = null)
    {
        await _storage.InitializeAsync();
        var loadedSettings = initialSettings ?? await _storage.GetSettingsAsync();
        ApplySettings(loadedSettings);

        await ReloadRecentReposAsync();

        foreach (var repoArg in initialRepoPaths)
        {
            if (!string.IsNullOrWhiteSpace(repoArg))
            {
                await OpenRepositoryAsync(repoArg);
            }
        }
    }

    public void ApplySettings(AppSettings updated)
    {
        if (Settings.DefaultDiffLayout != updated.DefaultDiffLayout)
        {
            DiffLayout = updated.DefaultDiffLayout;
            UpdateDiffLayoutOnly?.Invoke(DiffLayout);
        }
        if (Settings.EffectiveLsp != updated.EffectiveLsp)
            _symbols.ConfigureLsp(updated.EffectiveLsp);
        var preindexChanged = Settings.PreindexSymbols != updated.PreindexSymbols;
        Settings = updated;
        _git.SetCustomGitPath(updated.CustomGitPath);
        AppLocalization.SetLanguage(updated.Language);
        OnPropertyChanged(nameof(SymbolEngineLabel));
        if (preindexChanged) UpdatePreindex();
        ApplyAppSettings?.Invoke(updated);
    }

    public async Task ReloadRecentReposAsync()
    {
        RecentRepos.Clear();
        var items = await _storage.GetRecentReposAsync();
        foreach (var item in items)
        {
            RecentRepos.Add(item);
        }

        OnPropertyChanged(nameof(HasRecentRepos));
    }

    [RelayCommand]
    private async Task BrowseAndOpenRepositoryAsync()
    {
        if (PickFolderAsync is null)
        {
            return;
        }

        var path = await PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await OpenRepositoryAsync(path);
        }
    }

    [RelayCommand]
    public async Task OpenRepositoryAsync(string path)
    {
        var version = _repoVersion;
        var busyOwner = BeginBusy();
        try
        {
            var root = await _git.GetRepositoryRootAsync(path);
            if (version != _repoVersion) return;
            if (string.IsNullOrEmpty(root))
            {
                SetLocalizedStatus(() => AppLocalization.Format("Status_InvalidGitRepo", path));
                return;
            }

            var existingRepoTab = RepoTabs.FirstOrDefault(r =>
                string.Equals(r.RepoPath, root, StringComparison.OrdinalIgnoreCase));
            if (existingRepoTab is not null)
            {
                await SelectRepoTabAsync(existingRepoTab);
                return;
            }

            var hadPreviousRepo = RepoTabs.Count > 0;
            SaveActiveRepoState();

            var displayName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var repoTab = new RepoTabViewModel(root, displayName);
            RepoTabs.Add(repoTab);
            OnPropertyChanged(nameof(HasRepoTabs));
            OnPropertyChanged(nameof(HasMultipleRepoTabs));
            SetActiveRepoTabInternal(repoTab);
            EndBusy(busyOwner);
            busyOwner = BeginBusy();
            version = _repoVersion;

            RepoPath = root;
            RepoDisplayName = displayName;
            HasRepo = true;
            InvalidateSidebarLists();
            _pendingCompareBaseRef = null;
            _pendingCompareTargetRef = null;
            SetModeSilently(SidebarMode.WorkingTree);
            ResetRepositoryFields();
            SelectedStash = null;
            Commits.Clear();
            Stashes.Clear();
            ClearBranchSelections();
            NoHistory = false;
            NoStashes = false;
            _activeCommitRangeTarget = null;
            _commitRangeCount = 0;
            RefreshCommitFilesHeader();
            SelectedCommit = null;
            CommitFiles.Clear();
            CompareFiles.Clear();
            StashFiles.Clear();
            ResetBlameTrailState();

            OpenTabs.Clear();
            ActiveTab = null;
            ClearViewers?.Invoke(null);
            if (hadPreviousRepo) TrimHighlightingCaches?.Invoke();
            _navHistory = repoTab.NavHistory;
            _navHistory.Clear();
            UpdateNavFlags();

            var view = _viewVersion;
            await _storage.UpsertRecentRepoAsync(root, RepoDisplayName);
            if (version != _repoVersion) return;
            await ReloadRecentReposAsync();
            if (version != _repoVersion) return;
            _watcher.Watch(root);

            await RefreshWorkingTreeAsync();
            if (version != _repoVersion) return;
            if (view == _viewVersion) await ReloadTargetCommentsAsync(new WorkingTreeTarget(false));
            if (version != _repoVersion) return;

            repoTab.CurrentBranch = CurrentBranch;
            repoTab.BranchAheadBehind = BranchAheadBehind;

            _symbols.InvalidateWorkingTree(RepoPath);
            UpdatePreindex();

            if (view == _viewVersion && StagedFiles.Count > 0)
            {
                await OpenFileAsync(new WorkingTreeTarget(StagedOnly: true), StagedFiles[0].Model, CodeViewMode.Diff);
                if (version != _repoVersion) return;
            }
            else if (view == _viewVersion && UnstagedFiles.Count > 0)
            {
                await OpenFileAsync(new WorkingTreeTarget(StagedOnly: false), UnstagedFiles[0].Model, CodeViewMode.Diff);
                if (version != _repoVersion) return;
            }

            if (hadPreviousRepo) RequestRepoSwitchMemoryTrim?.Invoke();

            var repoDisplay = RepoDisplayName;
            SetLocalizedStatus(() => AppLocalization.Format("Status_RepoOpened", repoDisplay));
        }
        catch (Exception ex)
        {
            if (version != _repoVersion) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_OpenRepoFailed", errMsg));
        }
        finally
        {
            EndBusy(busyOwner);
        }
    }

    [RelayCommand]
    private void SwitchToWorkingTree() => Mode = SidebarMode.WorkingTree;

    [RelayCommand]
    private void SwitchToHistoryLog() => Mode = SidebarMode.HistoryLog;

    [RelayCommand]
    private void SwitchToBranchCompare() => Mode = SidebarMode.BranchCompare;

    [RelayCommand]
    private void SwitchToStash() => Mode = SidebarMode.Stash;

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarVisible = !IsSidebarVisible;

    [RelayCommand]
    private void ToggleCommitDrawer() => IsCommitDrawerExpanded = !IsCommitDrawerExpanded;

    [RelayCommand]
    private void OpenSettings() => OpenSettingsRequested?.Invoke();

    [RelayCommand]
    private async Task RefreshAllAsync()
    {
        if (!HasRepo)
        {
            return;
        }

        var version = _repoVersion;
        var view = _viewVersion;
        var busyOwner = BeginBusy();
        try
        {
            var hadBranches = _branchesLoaded;
            var preferBase = _branchesLoaded ? CompareBaseBranch?.Name : _pendingCompareBaseRef;
            var preferTarget = _branchesLoaded ? CompareTargetBranch?.Name : _pendingCompareTargetRef;
            InvalidateSidebarLists();
            _pendingCompareBaseRef = preferBase;
            _pendingCompareTargetRef = preferTarget;

            await RefreshWorkingTreeAsync();
            if (version != _repoVersion || view != _viewVersion) return;
            if (Mode == SidebarMode.BranchCompare || hadBranches)
            {
                await LoadBranchesAsync(preferBase, preferTarget);
                if (version != _repoVersion || view != _viewVersion) return;
            }
            else
            {
                ClearBranchSelections();
            }

            if (Mode == SidebarMode.HistoryLog)
            {
                await LoadLogAsync();
                if (version != _repoVersion || view != _viewVersion) return;
            }
            else
            {
                ClearHiddenHistory();
            }

            if (Mode == SidebarMode.Stash)
            {
                await LoadStashesAsync();
                if (version != _repoVersion || view != _viewVersion) return;
            }
            else
            {
                Stashes.Clear();
                StashFiles.Clear();
                SelectedStash = null;
            }

            if (ActiveTab is not null)
            {
                await LoadActiveTabContentAsync(focusLine: GetCurrentEditorLine?.Invoke() ?? ActiveTab.LineNumber);
                if (version != _repoVersion || view != _viewVersion) return;
            }
            else
            {
                await ReloadTargetCommentsAsync(GetCurrentReviewTarget());
                if (version != _repoVersion || view != _viewVersion) return;
            }

            SetLocalizedStatus(() => AppLocalization.GetString("Status_RepoRefreshed"));
        }
        catch (Exception ex)
        {
            if (version != _repoVersion || view != _viewVersion) return;
            SetLocalizedStatus(() => AppLocalization.Format("Status_OperationFailed", ex.Message));
        }
        finally
        {
            EndBusy(busyOwner);
        }
    }

    private void InvalidateBranches()
    {
        _branchesLoaded = false;
        _branchLoad = null;
        ++_branchLoadVersion;
    }

    private void InvalidateSidebarLists()
    {
        InvalidateBranches();
        _logLoad.Cancel();
        _stashLoad.Cancel();
        _logLoaded = false;
    }

    private void ClearHiddenHistory()
    {
        _logLoad.Cancel();
        _logLoaded = false;
        Commits.Clear();
        CommitFiles.Clear();
        SelectedCommit = null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public Task LoadLogAsync() => _logLoad.RunAsync(LoadLogCoreAsync);

    private async Task LoadLogCoreAsync(CancellationToken ct)
    {
        if (!HasRepo)
        {
            return;
        }

        var version = _repoVersion;
        try
        {
            NoHistory = false;
            var repo = RepoPath;
            var list = await _git.GetLogAsync(repo, 0, 200, LogSearchQuery, ct);
            if (ct.IsCancellationRequested || version != _repoVersion || repo != RepoPath) return;
            NoHistory = list.Count == 0;
            Commits.Clear();
            foreach (var commit in list)
            {
                Commits.Add(new CommitItemViewModel(commit));
            }
            _logLoaded = true;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || version != _repoVersion) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_LoadLogFailed", errMsg));
        }
    }

    public async Task RefreshWorkingTreeAsync()
    {
        if (!HasRepo)
        {
            return;
        }

        var version = _repoVersion;
        var repo = RepoPath;
        var request = ++_workingTreeRequest;
        var statusTask = _git.GetWorkingTreeStatusAsync(repo);
        var reviewKey = GetReviewTargetKey(new WorkingTreeTarget(false));
        var statesTask = _storage.GetFileReviewStatesAsync(RepoPath, reviewKey);
        await Task.WhenAll(statusTask, statesTask);

        if (request != _workingTreeRequest || version != _repoVersion || repo != RepoPath) return;
        var status = statusTask.Result;
        var states = statesTask.Result;

        CurrentBranch = status.CurrentBranch;
        BranchAheadBehind = (status.Ahead, status.Behind) switch
        {
            (> 0, > 0) => $"↑{status.Ahead} ↓{status.Behind}",
            (> 0, 0) => $"↑{status.Ahead}",
            (0, > 0) => $"↓{status.Behind}",
            _ => string.Empty
        };

        if (ActiveRepoTab is not null)
        {
            ActiveRepoTab.CurrentBranch = CurrentBranch;
            ActiveRepoTab.BranchAheadBehind = BranchAheadBehind;
        }

        StagedFiles.Clear();
        foreach (var f in status.Staged)
        {
            var reviewed = states.GetValueOrDefault(f.Path, false);
            StagedFiles.Add(new FileChangeItemViewModel(f, UnstageFileCommand, null, reviewed, OnWorkingFileReviewedToggledAsync));
        }

        UnstagedFiles.Clear();
        foreach (var f in status.Unstaged.Concat(status.Untracked))
        {
            var reviewed = states.GetValueOrDefault(f.Path, false);
            UnstagedFiles.Add(new FileChangeItemViewModel(f, StageFileCommand, DiscardFileCommand, reviewed, OnWorkingFileReviewedToggledAsync));
        }

        WorkingTreeClean = StagedFiles.Count == 0 && UnstagedFiles.Count == 0;
        UpdateWorkingTreeProgress();
        OnPropertyChanged(nameof(StagedHeader));
        OnPropertyChanged(nameof(UnstagedHeader));
        OnPropertyChanged(nameof(CanCommit));
    }

    private Task RefreshWorkingTreeFromWatcherAsync()
    {
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                await RefreshWorkingTreeAsync();
            }
            catch
            {
                // 忽略后台文件事件刷新瞬态错误
            }
        });
    }

    partial void OnCommitMessageChanged(string value) => OnPropertyChanged(nameof(CanCommit));
    partial void OnIsAmendChanged(bool value) => OnPropertyChanged(nameof(CanCommit));

    public async Task HandleCommitSelectionChangedAsync(IReadOnlyList<CommitItemViewModel> selected)
    {
        if (!HasRepo)
        {
            return;
        }

        if (selected.Count == 0)
        {
            ++_historyLoadVersion;
            _activeCommitRangeTarget = null;
            _commitRangeCount = 0;
            RefreshCommitFilesHeader();
            SelectedCommit = null;
            CommitFiles.Clear();
            CommitProgressText = string.Empty;
            return;
        }

        ++_viewVersion;
        ClearTargetComments();
        CommitFiles.Clear();
        if (selected.Count == 1)
        {
            var version = ++_historyLoadVersion;
            _activeCommitRangeTarget = null;
            SelectedCommit = selected[0];
            _commitRangeCount = 0;
            RefreshCommitFilesHeader();
            await LoadSelectedCommitFilesAsync(selected[0].Model, version);
            return;
        }

        // 按 Commits 列表中下标从小到大（由新到旧）排序，构造连续范围 Diff
        var ordered = selected
            .Select(c => (Item: c, Index: Commits.IndexOf(c)))
            .Where(x => x.Index >= 0)
            .OrderBy(x => x.Index)
            .Select(x => x.Item)
            .ToList();

        if (ordered.Count < 2)
        {
            return;
        }

        var rangeVersion = ++_historyLoadVersion;
        var newest = ordered[0];
        var oldest = ordered[^1];
        var baseSha = oldest.Model.Parents.Count > 0 ? oldest.Model.Parents[0] : GitService.EmptyTreeHash;
        var rangeTarget = new CommitRangeTarget(baseSha, newest.Sha);
        _activeCommitRangeTarget = rangeTarget;
        SelectedCommit = newest;
        _commitRangeCount = ordered.Count;
        _commitRangeOldestShortSha = oldest.ShortSha;
        _commitRangeNewestShortSha = newest.ShortSha;
        RefreshCommitFilesHeader();

        await LoadCommitRangeFilesAsync(rangeTarget, rangeVersion);
    }

    public ReviewTarget? GetCurrentHistoryTarget() =>
        (ReviewTarget?)_activeCommitRangeTarget ??
        (SelectedCommit is not null ? new SingleCommitTarget(SelectedCommit.Sha, SelectedCommit.Subject) : null);

    private async Task LoadCommitRangeFilesAsync(CommitRangeTarget target, int version)
    {
        var view = _viewVersion;
        var repoVersion = _repoVersion;
        bool IsCurrent() => view == _viewVersion && repoVersion == _repoVersion &&
            Mode == SidebarMode.HistoryLog && version == _historyLoadVersion;
        try
        {
            var repo = RepoPath;
            var filesTask = _git.GetTargetFilesAsync(repo, target);
            var statesTask = _storage.GetFileReviewStatesAsync(repo, GetReviewTargetKey(target));
            await Task.WhenAll(filesTask, statesTask);
            if (!IsCurrent())
            {
                return;
            }

            var files = filesTask.Result;
            var states = statesTask.Result;
            CommitFiles.Clear();
            foreach (var f in files)
            {
                var reviewed = states.GetValueOrDefault(f.Path, false);
                CommitFiles.Add(new FileChangeItemViewModel(f, null, null, reviewed, OnCommitFileReviewedToggledAsync));
            }

            UpdateCommitProgress();
            await ReloadTargetCommentsAsync(target);
            if (!IsCurrent())
            {
                return;
            }

            if (CommitFiles.Count > 0)
            {
                await OpenFileAsync(target, CommitFiles[0].Model, CodeViewMode.Diff);
            }
        }
        catch (Exception ex)
        {
            if (!IsCurrent())
            {
                return;
            }

            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_LoadCommitRangeFailed", errMsg));
        }
    }

    private async Task LoadSelectedCommitFilesAsync(GitCommit commit, int version)
    {
        var view = _viewVersion;
        var repoVersion = _repoVersion;
        bool IsCurrent() => view == _viewVersion && repoVersion == _repoVersion &&
            Mode == SidebarMode.HistoryLog && version == _historyLoadVersion;
        try
        {
            var repo = RepoPath;
            var target = new SingleCommitTarget(commit.Sha, commit.Subject);
            var filesTask = _git.GetCommitFilesAsync(repo, commit.Sha);
            var statesTask = _storage.GetFileReviewStatesAsync(repo, GetReviewTargetKey(target));
            await Task.WhenAll(filesTask, statesTask);
            if (!IsCurrent())
            {
                return;
            }

            var files = filesTask.Result;
            var states = statesTask.Result;
            CommitFiles.Clear();
            foreach (var f in files)
            {
                var reviewed = states.GetValueOrDefault(f.Path, false);
                CommitFiles.Add(new FileChangeItemViewModel(f, null, null, reviewed, OnCommitFileReviewedToggledAsync));
            }

            UpdateCommitProgress();
            await ReloadTargetCommentsAsync(target);
            if (!IsCurrent())
            {
                return;
            }

            if (CommitFiles.Count > 0)
            {
                await OpenFileAsync(target, CommitFiles[0].Model, CodeViewMode.Diff);
            }
        }
        catch (Exception ex)
        {
            if (!IsCurrent())
            {
                return;
            }

            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_LoadCommitFilesFailed", errMsg));
        }
    }

    public async Task OpenFileAsync(
        ReviewTarget target,
        FileChangeItem file,
        CodeViewMode viewMode,
        int lineNumber = 1,
        DiffSide side = DiffSide.Right,
        bool asPreview = false)
    {
        ++_viewVersion;
        ResetBlameTrailState();

        var currentStash = target is StashTarget stash
            ? Stashes.FirstOrDefault(s => s.Target.TargetKey == stash.TargetKey)?.Target
            : null;
        target = currentStash ?? target;

        var existing = OpenTabs.FirstOrDefault(t =>
            string.Equals(t.Target.TargetKey, target.TargetKey, StringComparison.Ordinal) &&
            string.Equals(t.File.Path, file.Path, StringComparison.Ordinal));

        if (existing is not null)
        {
            if (currentStash is not null) existing.Target = currentStash;
            target = existing.Target;
            existing.File = file;
            existing.ViewMode = viewMode;
            existing.LineNumber = lineNumber;
            existing.Side = side;
            if (!asPreview)
            {
                existing.IsPreview = false;
            }

            ActiveTab = existing;
            CurrentViewMode = viewMode;
            PushNavigationIfAllowed(new NavigationLocation(target, file.Path, viewMode, lineNumber, side));
            await LoadActiveTabContentAsync(lineNumber);
            return;
        }

        CodeTabViewModel tab;
        if (asPreview)
        {
            var previewTab = OpenTabs.FirstOrDefault(t => t.IsPreview);
            if (previewTab is not null)
            {
                previewTab.Target = target;
                previewTab.File = file;
                previewTab.ViewMode = viewMode;
                previewTab.LineNumber = lineNumber;
                previewTab.Side = side;
                tab = previewTab;
            }
            else
            {
                tab = new CodeTabViewModel(target, file, viewMode, lineNumber, side, isPreview: true);
                OpenTabs.Add(tab);
            }
        }
        else
        {
            tab = new CodeTabViewModel(target, file, viewMode, lineNumber, side, isPreview: false);
            OpenTabs.Add(tab);
        }

        ActiveTab = tab;
        CurrentViewMode = viewMode;
        PushNavigationIfAllowed(new NavigationLocation(target, file.Path, viewMode, lineNumber, side));
        await LoadActiveTabContentAsync(lineNumber);
    }

    public void PinTab(CodeTabViewModel tab) => tab.IsPreview = false;

    [RelayCommand]
    private async Task SelectTabAsync(CodeTabViewModel? tab)
    {
        ++_viewVersion;
        if (tab is null)
        {
            return;
        }

        ActiveTab = tab;
        CurrentViewMode = tab.ViewMode;
        await LoadActiveTabContentAsync(tab.LineNumber);
    }

    [RelayCommand]
    private Task CloseTabAsync(CodeTabViewModel? tab) =>
        CloseTabsBatchAsync(tab, TabBatchCloseKind.Single);

    [RelayCommand]
    private async Task SwitchViewModeAsync(CodeViewMode mode)
    {
        ++_viewVersion;
        if (ActiveTab is null)
        {
            CurrentViewMode = mode;
            return;
        }

        var anchorLine = GetCurrentEditorLine?.Invoke() ?? ActiveTab.LineNumber;
        if (anchorLine <= 0)
        {
            anchorLine = 1;
        }

        if (mode != CodeViewMode.Blame)
        {
            ResetBlameTrailState();
        }

        ActiveTab.ViewMode = mode;
        ActiveTab.LineNumber = anchorLine;
        CurrentViewMode = mode;

        PushNavigationIfAllowed(new NavigationLocation(ActiveTab.Target, ActiveTab.File.Path, mode, anchorLine, ActiveTab.Side));
        await LoadActiveTabContentAsync(anchorLine);
    }

    [RelayCommand]
    private void SetViewSource()
    {
        if (ActiveTab is not null)
        {
            ActiveTab.Side = DiffSide.Right;
        }

        _ = SwitchViewModeAsync(CodeViewMode.Source);
    }

    [RelayCommand]
    private async Task ToggleThemeAsync()
    {
        var isCurrentlyDark = Settings.Theme switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
        };

        var nextTheme = isCurrentlyDark ? AppThemeMode.Light : AppThemeMode.Dark;
        var updated = Settings with { Theme = nextTheme };
        await _storage.SaveSettingsAsync(updated);
        ApplySettings(updated);
        SetLocalizedStatus(() => AppLocalization.GetString(
            nextTheme == AppThemeMode.Dark ? "Status_ThemeSwitchedDark" : "Status_ThemeSwitchedLight"));
    }

    [RelayCommand]
    private void SetViewDiff() => _ = SwitchViewModeAsync(CodeViewMode.Diff);

    [RelayCommand]
    private void SetViewBlame() => _ = SwitchViewModeAsync(CodeViewMode.Blame);

    [RelayCommand]
    private void ToggleDiffLayout()
    {
        DiffLayout = DiffLayout == DiffLayoutMode.Split ? DiffLayoutMode.Unified : DiffLayoutMode.Split;
        UpdateDiffLayoutOnly?.Invoke(DiffLayout);
    }

    [RelayCommand]
    private async Task ToggleWhitespaceAsync()
    {
        IgnoreWhitespace = !IgnoreWhitespace;
        if (ActiveTab is not null && CurrentViewMode == CodeViewMode.Diff)
        {
            await LoadActiveTabContentAsync(GetCurrentEditorLine?.Invoke() ?? ActiveTab.LineNumber);
        }
    }

    [RelayCommand]
    private void JumpToNextHunk()
    {
        if (CurrentViewMode == CodeViewMode.Diff)
        {
            JumpToNextHunkAction?.Invoke();
        }
    }

    [RelayCommand]
    private void JumpToPrevHunk()
    {
        if (CurrentViewMode == CodeViewMode.Diff)
        {
            JumpToPrevHunkAction?.Invoke();
        }
    }

    [RelayCommand]
    private void JumpDiffToSource()
    {
        if (CurrentViewMode == CodeViewMode.Diff)
        {
            RequestJumpToSourceFromDiffAction?.Invoke();
        }
    }

    public async Task JumpFromDiffToSourceAsync(int lineNumber, DiffSide side)
    {
        if (ActiveTab is null)
        {
            return;
        }

        // 先将当前 Diff 锚点压入历史，方便 Alt+← 退回
        PushNavigationIfAllowed(new NavigationLocation(ActiveTab.Target, ActiveTab.File.Path, CodeViewMode.Diff, lineNumber, side));

        ActiveTab.Side = side;
        ActiveTab.LineNumber = lineNumber;
        ActiveTab.ViewMode = CodeViewMode.Source;
        CurrentViewMode = CodeViewMode.Source;

        PushNavigationIfAllowed(new NavigationLocation(ActiveTab.Target, ActiveTab.File.Path, CodeViewMode.Source, lineNumber, side));
        await LoadActiveTabContentAsync(lineNumber);
    }

    public async Task OpenCommitFromBlameAsync(BlameLine blameLine)
    {
        if (ActiveTab is null || blameLine.IsUncommitted)
        {
            return;
        }

        // 保留当前 Blame 行作为回退点
        PushNavigationIfAllowed(new NavigationLocation(
            ActiveTab.Target,
            ActiveTab.File.Path,
            CodeViewMode.Blame,
            blameLine.LineNumber,
            DiffSide.Right));

        var commitTarget = new SingleCommitTarget(blameLine.CommitSha, blameLine.Summary);
        var filePath = string.IsNullOrWhiteSpace(blameLine.OriginalFilePath) ? ActiveTab.File.Path : blameLine.OriginalFilePath;
        var item = new FileChangeItem(filePath, null, FileChangeStatus.Modified, IsStaged: false);
        await OpenFileAsync(commitTarget, item, CodeViewMode.Diff, blameLine.OriginalLineNumber, DiffSide.Right, asPreview: true);
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        var loc = _navHistory.GoBack();
        if (loc is null)
        {
            return;
        }

        await NavigateToHistoryLocationAsync(loc);
    }

    [RelayCommand]
    private async Task GoForwardAsync()
    {
        var loc = _navHistory.GoForward();
        if (loc is null)
        {
            return;
        }

        await NavigateToHistoryLocationAsync(loc);
    }

    [RelayCommand]
    private void FindInCurrentView()
    {
        if (CurrentViewMode == CodeViewMode.Source)
        {
            OpenFindInSourceAction?.Invoke();
        }
    }

    private async Task NavigateToHistoryLocationAsync(NavigationLocation loc)
    {
        _suppressNavPush = true;
        try
        {
            var file = new FileChangeItem(loc.FilePath, null, FileChangeStatus.Modified,
                loc.Target is WorkingTreeTarget wt && wt.StagedOnly);
            await OpenFileAsync(loc.Target, file, loc.ViewMode, loc.LineNumber, loc.Side, asPreview: false);
        }
        finally
        {
            _suppressNavPush = false;
            UpdateNavFlags();
        }
    }

    public Task LoadActiveTabContentAsync(int? focusLine = null) =>
        _contentLoad.RunAsync(ct => LoadActiveTabContentCoreAsync(focusLine, ct));

    private async Task LoadActiveTabContentCoreAsync(int? focusLine, CancellationToken ct)
    {
        _blameReady = false;
        OnPropertyChanged(nameof(CanCommentOnVersion));
        if (!HasRepo || ActiveTab is null)
        {
            OnPropertyChanged(nameof(HasActiveTab));
            return;
        }

        OnPropertyChanged(nameof(HasActiveTab));
        var tab = ActiveTab;
        var view = _viewVersion;
        bool IsCurrent() => !ct.IsCancellationRequested && tab == ActiveTab;
        var line = focusLine ?? tab.LineNumber;
        // Diff 加载期间就切换导出身份，避免仍使用上一个储藏的批注。
        if (tab.ViewMode == CodeViewMode.Diff && _commentsTarget != tab.Target &&
            Mode != SidebarMode.BranchCompare)
        {
            ClearTargetComments();
            _commentsTarget = tab.Target;
        }

        try
        {
            if (tab.ViewMode != CodeViewMode.Diff && _commentsTarget != tab.Target)
            {
                await ReloadTargetCommentsAsync(tab.Target, ct);
                if (!IsCurrent()) return;
            }
            switch (tab.ViewMode)
            {
                case CodeViewMode.Diff:
                {
                    var comments = await _storage.GetReviewCommentsAsync(RepoPath, GetReviewTargetKey(tab.Target), tab.File.Path, ct);
                    if (!IsCurrent()) return;
                    // 带批注的文件需要双侧原文来校验精确选区。
                    var preview = await _git.GetFilePreviewAsync(RepoPath, tab.Target, tab.File, IgnoreWhitespace,
                        allowDeferredContext: comments.Count == 0, ct: ct);
                    if (!IsCurrent()) return;
                    var submodule = await _git.GetSubmoduleDiffSummaryAsync(RepoPath, preview.Diff, ct);

                    if (!IsCurrent()) return;
                    if (view == _viewVersion) await ReloadTargetCommentsAsync(tab.Target, ct);
                    if (!IsCurrent()) return;
                    ClearViewers?.Invoke(CodeViewMode.Diff);
                    RenderDiff?.Invoke(
                        preview,
                        DiffLayout,
                        tab.Target is WorkingTreeTarget,
                        line,
                        comments,
                        submodule);
                    break;
                }

                case CodeViewMode.Source:
                {
                    var pathToLoad = tab.Side == DiffSide.Left && !string.IsNullOrEmpty(tab.File.OldPath)
                        ? tab.File.OldPath
                        : tab.File.Path;
                    var preview = await _git.GetFilePreviewAsync(RepoPath, tab.Target, tab.File, IgnoreWhitespace, tab.Side, ct);
                    if (!IsCurrent()) return;
                    ClearViewers?.Invoke(CodeViewMode.Source);
                    RenderSource?.Invoke(pathToLoad, preview.SourceContent, preview.Diff, line);
                    break;
                }

                case CodeViewMode.Blame:
                {
                    var revision = _overrideBlameRevision ?? ResolveDefaultBlameRevision(tab.Target);
                    var blamePath = _overrideBlameFilePath ?? tab.File.Path;
                    var blame = await _git.GetBlameAsync(RepoPath, revision, blamePath, ct);
                    if (!IsCurrent()) return;
                    ClearViewers?.Invoke(CodeViewMode.Blame);
                    RenderBlame?.Invoke(blame, line);
                    _blameReady = blame.Lines.Count > 0;
                    OnPropertyChanged(nameof(CanCommentOnVersion));
                    UpdateBlameTrailUI?.Invoke(_blameTrail, revision, blamePath);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_LoadViewFailed", errMsg));
        }
    }

    [RelayCommand]
    private async Task StageFileAsync(FileChangeItemViewModel? item)
    {
        if (item is null || !HasRepo || !UnstagedFiles.Contains(item)) return;
        var repoPath = RepoPath;
        var name = item.DisplayName;
        await RunGitMutationAsync(
            () => _git.StageFileAsync(repoPath, item.Model),
            () => AppLocalization.Format("Status_FileStaged", name));
    }

    [RelayCommand]
    private async Task UnstageFileAsync(FileChangeItemViewModel? item)
    {
        if (item is null || !HasRepo || !StagedFiles.Contains(item)) return;
        var repoPath = RepoPath;
        var name = item.DisplayName;
        await RunGitMutationAsync(
            () => _git.UnstageFileAsync(repoPath, item.Path),
            () => AppLocalization.Format("Status_FileUnstaged", name));
    }

    [RelayCommand]
    private async Task DiscardFileAsync(FileChangeItemViewModel? item)
    {
        if (item is null || !HasRepo || !UnstagedFiles.Contains(item)) return;
        var repoPath = RepoPath;
        var version = _repoVersion;
        var owner = ActiveRepoTab;
        if (ConfirmActionAsync is not null)
        {
            var msg = item.Model.Status == FileChangeStatus.Untracked
                ? AppLocalization.Format("Dialog_ConfirmDeleteUntracked", item.Path)
                : AppLocalization.Format("Dialog_ConfirmDiscardFile", item.Path);
            if (!await ConfirmActionAsync(AppLocalization.GetString("Dialog_ConfirmDiscardTitle"), msg))
            {
                return;
            }
        }

        if (version != _repoVersion || owner != ActiveRepoTab || repoPath != RepoPath) return;
        var current = UnstagedFiles.FirstOrDefault(f =>
            string.Equals(f.Path, item.Path, StringComparison.Ordinal) &&
            (f.Model.Status == FileChangeStatus.Untracked) == (item.Model.Status == FileChangeStatus.Untracked));
        if (current is null) return;
        var name = current.DisplayName;
        await RunGitMutationAsync(
            () => _git.DiscardFileAsync(repoPath, current.Model),
            () => AppLocalization.Format("Status_FileDiscarded", name));
    }

    public Task HandleStageHunkAsync(DiffHunk hunk) =>
        MutateHunkAsync(hunk, _git.StageHunkAsync, "Status_HunkStaged");

    public Task HandleUnstageHunkAsync(DiffHunk hunk) =>
        MutateHunkAsync(hunk, _git.UnstageHunkAsync, "Status_HunkUnstaged");

    public Task HandleDiscardHunkAsync(DiffHunk hunk) =>
        MutateHunkAsync(hunk, _git.DiscardHunkAsync, "Status_HunkDiscarded", confirm: true);

    private async Task MutateHunkAsync(DiffHunk hunk,
        Func<string, FileDiff, DiffHunk, CancellationToken, Task> mutate, string status, bool confirm = false)
    {
        if (!HasRepo || ActiveRepoTab is not { } owner ||
            ActiveTab is not { Target: WorkingTreeTarget, ViewMode: CodeViewMode.Diff } tab) return;
        var version = _repoVersion;
        var view = _viewVersion;
        var repoPath = RepoPath;
        var target = tab.Target;
        var file = tab.File;
        var ignoreWhitespace = IgnoreWhitespace;
        bool IsCurrent() => version == _repoVersion && view == _viewVersion && owner == ActiveRepoTab &&
            repoPath == RepoPath && tab == ActiveTab && tab.Target == target && tab.File == file &&
            ignoreWhitespace == IgnoreWhitespace;

        if (confirm && ConfirmActionAsync is not null &&
            !await ConfirmActionAsync(AppLocalization.GetString("Dialog_ConfirmDiscardHunkTitle"),
                AppLocalization.GetString("Dialog_ConfirmDiscardHunkMsg"))) return;
        if (!IsCurrent()) return;
        var diff = await _git.GetFileDiffAsync(repoPath, target, file, ignoreWhitespace);
        if (!IsCurrent()) return;
        await RunGitMutationAsync(() => mutate(repoPath, diff, hunk, default),
            () => AppLocalization.GetString(status));
    }

    [RelayCommand]
    private async Task CommitAsync()
    {
        if (!CanCommit || ActiveRepoTab is not { } owner)
        {
            return;
        }

        var version = _repoVersion;
        var repoPath = RepoPath;
        var message = CommitMessage;
        var amend = IsAmend;
        var busyOwner = BeginBusy();
        try
        {
            await _git.CommitAsync(repoPath, message, amend);
            _symbols.InvalidateWorkingTree(repoPath);
            // 切仓会把输入框保存到原标签。成功后只清理本次提交使用的那份草稿。
            if (ActiveRepoTab != owner || repoPath != RepoPath)
            {
                if (owner.CommitMessage == message && owner.IsAmend == amend)
                {
                    owner.CommitMessage = string.Empty;
                    owner.IsAmend = false;
                }
                return;
            }
            if (CommitMessage == message && IsAmend == amend)
            {
                CommitMessage = string.Empty;
                IsAmend = false;
            }
            version = _repoVersion;
            UpdatePreindex();
            await RefreshWorkingTreeAsync();
            if (version != _repoVersion) return;
            var hadBranches = _branchesLoaded;
            var preferBase = _branchesLoaded ? CompareBaseBranch?.Name : _pendingCompareBaseRef;
            var preferTarget = _branchesLoaded ? CompareTargetBranch?.Name : _pendingCompareTargetRef;
            InvalidateBranches();
            _pendingCompareBaseRef = preferBase;
            _pendingCompareTargetRef = preferTarget;
            if (hadBranches || Mode == SidebarMode.BranchCompare)
            {
                await LoadBranchesAsync(preferBase, preferTarget);
                if (version != _repoVersion) return;
            }
            else
            {
                ClearBranchSelections();
            }

            if (_logLoaded || Mode == SidebarMode.HistoryLog)
            {
                await LoadLogAsync();
                if (version != _repoVersion) return;
            }
            else
            {
                ClearHiddenHistory();
            }
            await ReloadTargetCommentsAsync(GetCurrentReviewTarget());
            if (version != _repoVersion) return;
            if (ActiveTab is { Target: WorkingTreeTarget })
            {
                await LoadActiveTabContentAsync();
                if (version != _repoVersion) return;
            }

            SetLocalizedStatus(() => AppLocalization.GetString("Status_CommitSuccess"));
        }
        catch (Exception ex)
        {
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_CommitFailed", errMsg));
        }
        finally
        {
            EndBusy(busyOwner);
        }
    }

    private async Task RunGitMutationAsync(Func<Task> action, Func<string> statusMessageFactory,
        bool refreshOnFailure = false)
    {
        if (ActiveRepoTab is not { } owner) return;
        var repoPath = RepoPath;
        var version = _repoVersion;
        var busyOwner = BeginBusy();
        try
        {
            try
            {
                await action();
            }
            catch (Exception ex) when (refreshOnFailure)
            {
                // 储藏冲突或应用成功后删除失败时，工作区仍可能已有变更。
                var error = ex.Message;
                statusMessageFactory = () => AppLocalization.Format("Status_OperationFailed", error);
            }
            _symbols.InvalidateWorkingTree(repoPath);
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            version = _repoVersion;
            UpdatePreindex();
            await RefreshWorkingTreeAsync();
            if (version != _repoVersion) return;
            if (ActiveTab is { Target: WorkingTreeTarget })
            {
                await LoadActiveTabContentAsync();
                if (version != _repoVersion) return;
            }

            SetLocalizedStatus(statusMessageFactory);
        }
        catch (Exception ex)
        {
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_OperationFailed", errMsg));
        }
        finally
        {
            EndBusy(busyOwner);
        }
    }

    private void PushNavigationIfAllowed(NavigationLocation loc)
    {
        if (_suppressNavPush)
        {
            return;
        }

        _navHistory.Push(loc);
        UpdateNavFlags();
    }

    private void UpdateNavFlags()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    partial void OnCurrentViewModeChanged(CodeViewMode value)
    {
        ++_viewVersion;
        OnPropertyChanged(nameof(IsSourceView));
        OnPropertyChanged(nameof(IsDiffView));
        OnPropertyChanged(nameof(IsBlameView));
        OnPropertyChanged(nameof(CanCommentOnVersion));
    }

    partial void OnDiffLayoutChanged(DiffLayoutMode value)
    {
        OnPropertyChanged(nameof(IsSplitLayout));
        OnPropertyChanged(nameof(DiffLayoutShortLabel));
    }

    partial void OnActiveTabChanged(CodeTabViewModel? oldValue, CodeTabViewModel? newValue)
    {
        ++_viewVersion;
        CancelViewOperations();
        if (oldValue is not null)
        {
            oldValue.IsActive = false;
            ResetBlameTrailState();
        }

        if (newValue is not null)
        {
            newValue.IsActive = true;
        }

        OnPropertyChanged(nameof(HasActiveTab));
    }

    partial void OnModeChanged(SidebarMode value)
    {
        ++_viewVersion;
        OnPropertyChanged(nameof(IsWorkingTreeMode));
        OnPropertyChanged(nameof(ShowCleanActions));
        OnPropertyChanged(nameof(IsHistoryLogMode));
        OnPropertyChanged(nameof(IsBranchCompareMode));
        OnPropertyChanged(nameof(IsStashMode));
        if (_suppressModeLoad || !HasRepo)
        {
            return;
        }

        ClearTargetComments();
        if (value == SidebarMode.HistoryLog && !_logLoaded)
        {
            _ = LoadLogAsync();
        }
        else if (value == SidebarMode.BranchCompare && !_branchesLoaded)
        {
            _ = LoadBranchCommentsAsync();
            return;
        }
        else if (value == SidebarMode.Stash)
        {
            // 外部 push / pop 会改变所有序号，重新进入时不保留旧操作按钮。
            SelectedStash = null;
            Stashes.Clear();
            _ = LoadStashesAsync();
        }

        _ = ReloadTargetCommentsAsync(GetCurrentReviewTarget());
    }

    private async Task LoadBranchCommentsAsync()
    {
        var version = _repoVersion;
        var commentsVersion = _commentsVersion;
        await EnsureBranchesLoadedAsync();
        if (version != _repoVersion || commentsVersion != _commentsVersion ||
            Mode != SidebarMode.BranchCompare || GetCurrentReviewTarget() is not BranchCompareTarget target) return;
        await ReloadTargetCommentsAsync(target);
    }

    [RelayCommand]
    private void ToggleCommentsDrawer() => IsCommentsDrawerVisible = !IsCommentsDrawerVisible;

    [RelayCommand]
    private Task OpenQuickOpenAsync() => OpenQuickOpenWithQueryAsync(string.Empty);

    public Task OpenQuickOpenWithQueryAsync(string initialQuery) =>
        _quickOpenLoad.RunAsync(ct => OpenQuickOpenCoreAsync(initialQuery, ct));

    private async Task OpenQuickOpenCoreAsync(string initialQuery, CancellationToken ct)
    {
        if (!HasRepo || ShowQuickOpenAction is null)
        {
            return;
        }

        var target = GetCurrentReviewTarget();
        if (target is null) return;
        var rev = ResolveDefaultBlameRevision(target);
        var repo = RepoPath;
        var files = await _git.ListRepositoryFilesAsync(repo, rev, ct);
        if (ct.IsCancellationRequested) return;
        ShowQuickOpenAction(
            files,
            (q, token) => _symbols.SearchSymbolsAsync(repo, target, q, ct: token),
            (q, token) => _git.SearchTextAsync(repo, q, rev, ct: token),
            initialQuery);
    }

    [RelayCommand]
    private async Task GoToDefinitionAsync()
    {
        if (!HasRepo || ActiveTab is null)
        {
            return;
        }

        if (CurrentViewMode == CodeViewMode.Source && GetSourceCaretSymbolAction?.Invoke() is { } sym)
        {
            await NavigateToDefinitionAsync(sym.Line, sym.Column, sym.SymbolName, ActiveTab.Target);
        }
        else if (CurrentViewMode == CodeViewMode.Diff && GetDiffFocusedSymbolAction?.Invoke() is { } diffSym)
        {
            await NavigateToDefinitionAsync(diffSym.Line, diffSym.Column, diffSym.SymbolName, ActiveTab.Target);
        }
        else
        {
            SetLocalizedStatus(() => AppLocalization.GetString("Status_GoToDefHint"));
        }
    }

    public Task NavigateToDefinitionAsync(int lineNumber, int column, string symbolName, ReviewTarget target) =>
        _definitionLookup.RunAsync(ct => NavigateToDefinitionCoreAsync(lineNumber, column, symbolName, target, ct));

    private async Task NavigateToDefinitionCoreAsync(int lineNumber, int column, string symbolName,
        ReviewTarget target, CancellationToken ct)
    {
        if (!HasRepo || ActiveTab is null || string.IsNullOrWhiteSpace(symbolName))
        {
            return;
        }

        var repo = ActiveRepoTab;
        Func<string> resolving = () => AppLocalization.Format("Status_ResolvingSymbol", symbolName);
        SetLocalizedStatus(resolving);
        var matches = await _symbols.FindDefinitionsAsync(
            RepoPath,
            target,
            ActiveTab.File.Path,
            lineNumber,
            column,
            symbolName,
            ct);
        if (ct.IsCancellationRequested) return;
        OnPropertyChanged(nameof(SymbolEngineLabel));

        if (matches.Count == 0)
        {
            SetLocalizedStatus(() => AppLocalization.Format("Status_SymbolNotFound", symbolName));
            return;
        }

        if (matches.Count == 1)
        {
            var match = matches[0];
            await JumpToSymbolLocationAsync(match);
            // 跳转本身会取消原查询，预览标签也可能被复用。保留加载错误和后续操作的状态。
            if (!ReferenceEquals(_statusFactory, resolving)) return;
            if (ActiveRepoTab != repo ||
                ActiveTab is not { ViewMode: CodeViewMode.Source, Side: DiffSide.Right } tab ||
                tab.Target.TargetKey != target.TargetKey || tab.File.Path != match.FilePath ||
                tab.LineNumber != match.LineNumber)
            {
                SetLocalizedStatus(() => AppLocalization.GetString("Status_Ready"));
                return;
            }
            SetLocalizedStatus(() => AppLocalization.Format("Status_JumpedToSymbol", match.FilePath, match.LineNumber));
            return;
        }

        var count = matches.Count;
        SetLocalizedStatus(() => AppLocalization.Format("Status_FoundMultipleSymbols", count, symbolName));
        ShowSymbolCandidatesAction?.Invoke(symbolName, matches);
    }

    public async Task JumpToSymbolLocationAsync(SymbolLocation loc)
    {
        if (ActiveTab is null)
        {
            return;
        }

        var currentLine = GetCurrentEditorLine?.Invoke() ?? ActiveTab.LineNumber;
        PushNavigationIfAllowed(new NavigationLocation(ActiveTab.Target, ActiveTab.File.Path, ActiveTab.ViewMode, currentLine, ActiveTab.Side));

        var fileItem = new FileChangeItem(loc.FilePath, null, FileChangeStatus.Modified,
            ActiveTab.Target is WorkingTreeTarget wt && wt.StagedOnly);
        await OpenFileAsync(ActiveTab.Target, fileItem, CodeViewMode.Source, loc.LineNumber, DiffSide.Right, asPreview: true);
    }

    public async Task OpenQuickOpenSelectionAsync(string filePath, int lineNumber)
    {
        if (!HasRepo)
        {
            return;
        }

        if (ActiveTab is not null)
        {
            var currentLine = GetCurrentEditorLine?.Invoke() ?? ActiveTab.LineNumber;
            PushNavigationIfAllowed(new NavigationLocation(
                ActiveTab.Target,
                ActiveTab.File.Path,
                ActiveTab.ViewMode,
                currentLine,
                ActiveTab.Side));
        }

        var target = ActiveTab?.Target ?? GetCurrentReviewTarget();
        if (target is null) return;
        var item = new FileChangeItem(filePath, null, FileChangeStatus.Modified,
            target is WorkingTreeTarget wt && wt.StagedOnly);
        await OpenFileAsync(target, item, CodeViewMode.Source, lineNumber, DiffSide.Right, asPreview: true);
    }

    [RelayCommand]
    private async Task AddReviewCommentOnCurrentViewAsync()
    {
        if (!HasRepo || ActiveTab is null)
        {
            return;
        }

        if (CurrentViewMode == CodeViewMode.Source && GetSourceSelectedRangeAction is not null)
        {
            var (start, end) = GetSourceSelectedRangeAction();
            await AddCommentAsync(new ReviewCommentRange(start, end, ActiveTab.Side));
        }
        else if (CurrentViewMode == CodeViewMode.Blame)
        {
            var line = GetCurrentEditorLine?.Invoke() ?? 0;
            if (!CanCommentOnVersion || line <= 0)
            {
                SetLocalizedStatus(() => AppLocalization.GetString("Status_BlameCommentUnavailable"));
                return;
            }

            // 已暂存文件的注解显示 HEAD，其他目标显示右侧版本。
            var side = ActiveTab.Target is WorkingTreeTarget { StagedOnly: true } ? DiffSide.Left : DiffSide.Right;
            await AddCommentAsync(new ReviewCommentRange(line, line, side));
        }
        else if (CurrentViewMode == CodeViewMode.Diff && GetDiffCommentRangeAction?.Invoke() is { } range)
        {
            await AddCommentAsync(range);
        }
    }

    public async Task AddCommentAsync(ReviewCommentRange range)
    {
        if (!HasRepo || ActiveTab is null || OpenCommentDialogAsync is null)
        {
            return;
        }

        var tab = ActiveTab;
        var repo = RepoPath;
        var view = _viewVersion;
        var draft = await OpenCommentDialogAsync(
            tab.File.Path,
            range,
            ReviewSeverity.Suggestion,
            string.Empty);
        if (draft is null || view != _viewVersion || tab != ActiveTab || repo != RepoPath)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var comment = new ReviewComment(
            Id: Guid.NewGuid().ToString("N"),
            RepoPath: repo,
            TargetKey: GetReviewTargetKey(tab.Target),
            FilePath: tab.File.Path,
            StartLine: draft.Range.StartLine,
            EndLine: draft.Range.EndLine,
            Side: draft.Range.Side,
            Severity: draft.Severity,
            Body: draft.Body,
            CreatedUtc: now,
            UpdatedUtc: now,
            Selection: draft.Range.Selection);

        await _storage.UpsertReviewCommentAsync(comment);
        if (tab != ActiveTab || repo != RepoPath) return;
        await ReloadTargetCommentsAsync(tab.Target);
        if (tab != ActiveTab || repo != RepoPath) return;
        if (CurrentViewMode == CodeViewMode.Diff)
        {
            await LoadActiveTabContentAsync(comment.EndLine);
            FocusDiffCommentAction?.Invoke(comment.Id);
        }

        SetLocalizedStatus(() => AppLocalization.GetString("Status_CommentSaved"));
    }

    public async Task EditCommentAsync(ReviewComment comment)
    {
        if (!HasRepo || OpenCommentDialogAsync is null)
        {
            return;
        }

        var draft = await OpenCommentDialogAsync(
            comment.FilePath,
            comment.Range,
            comment.Severity,
            comment.Body);
        if (draft is null)
        {
            return;
        }

        var updated = comment with
        {
            StartLine = draft.Range.StartLine,
            EndLine = draft.Range.EndLine,
            Selection = draft.Range.Selection,
            Severity = draft.Severity,
            Body = draft.Body,
            UpdatedUtc = DateTimeOffset.UtcNow
        };

        await _storage.UpsertReviewCommentAsync(updated);
        await ReloadTargetCommentsAsync(_commentsTarget ?? GetCurrentReviewTarget());
        if (ActiveTab?.File.Path == updated.FilePath && CurrentViewMode == CodeViewMode.Diff)
        {
            await LoadActiveTabContentAsync(updated.EndLine);
            FocusDiffCommentAction?.Invoke(updated.Id);
        }

        SetLocalizedStatus(() => AppLocalization.GetString("Status_CommentUpdated"));
    }

    public async Task DeleteCommentAsync(ReviewComment comment)
    {
        await _storage.DeleteReviewCommentAsync(comment.Id);
        await ReloadTargetCommentsAsync(_commentsTarget ?? GetCurrentReviewTarget());
        if (ActiveTab is not null && CurrentViewMode == CodeViewMode.Diff)
        {
            await LoadActiveTabContentAsync();
        }

        SetLocalizedStatus(() => AppLocalization.GetString("Status_CommentDeleted"));
    }

    public async Task JumpToCommentAsync(ReviewComment comment)
    {
        if (!HasRepo)
        {
            return;
        }

        if (_commentsTarget is not { } target || comment.RepoPath != RepoPath ||
            GetReviewTargetKey(target) != comment.TargetKey) return;
        IEnumerable<FileChangeItemViewModel> candidates = target switch
        {
            WorkingTreeTarget { StagedOnly: true } => StagedFiles.Concat(UnstagedFiles),
            WorkingTreeTarget => UnstagedFiles.Concat(StagedFiles),
            BranchCompareTarget when target == ComparisonResult => CompareFiles,
            StashTarget stash when SelectedStash?.Target.TargetKey == stash.TargetKey => StashFiles,
            SingleCommitTarget or CommitRangeTarget when target == GetCurrentHistoryTarget() => CommitFiles,
            _ => []
        };
        var changedItem = candidates.FirstOrDefault(f => f.Path == comment.FilePath)?.Model
            ?? OpenTabs.FirstOrDefault(t => t.Target.TargetKey == target.TargetKey && t.File.Path == comment.FilePath)?.File
            ?? new FileChangeItem(comment.FilePath, null, FileChangeStatus.Modified, target is WorkingTreeTarget { StagedOnly: true });
        if (target is WorkingTreeTarget) target = new WorkingTreeTarget(changedItem.IsStaged);

        await OpenFileAsync(target, changedItem, CodeViewMode.Diff, comment.StartLine, comment.Side);
        FocusDiffCommentAction?.Invoke(comment.Id);
    }

    [RelayCommand]
    private Task ExportMarkdownCopyAsync() => ExportReviewAsync(isAiPrompt: false, saveToFile: false);

    [RelayCommand]
    private Task ExportMarkdownSaveAsync() => ExportReviewAsync(isAiPrompt: false, saveToFile: true);

    [RelayCommand]
    private Task ExportAiPromptCopyAsync() => ExportReviewAsync(isAiPrompt: true, saveToFile: false);

    [RelayCommand]
    private Task ExportAiPromptSaveAsync() => ExportReviewAsync(isAiPrompt: true, saveToFile: true);

    private async Task ExportReviewAsync(bool isAiPrompt, bool saveToFile)
    {
        if (!HasRepo)
        {
            return;
        }

        var version = _repoVersion;
        var view = _viewVersion;
        var repo = RepoPath;
        bool IsCurrent() => version == _repoVersion && view == _viewVersion && repo == RepoPath;
        if (Mode == SidebarMode.BranchCompare)
        {
            await EnsureBranchesLoadedAsync();
            if (!IsCurrent() || Mode != SidebarMode.BranchCompare ||
                GetCurrentReviewTarget() is not BranchCompareTarget) return;
        }
        var target = ExportTarget();
        if (target is null) return;
        ReviewTarget? ExportTarget() => Mode == SidebarMode.BranchCompare
            ? GetCurrentReviewTarget()
            : _commentsTarget ?? GetCurrentReviewTarget();
        var comments = await _storage.GetReviewCommentsAsync(repo, GetReviewTargetKey(target));
        if (!IsCurrent() || target != ExportTarget()) return;
        if (comments.Count == 0)
        {
            SetLocalizedStatus(() => AppLocalization.GetString("Status_NoCommentsToExport"));
            return;
        }

        // 预加载所有涉及批注的文件片段，保证导出正文完整携带上下文
        var fileLinesCache = new Dictionary<(string Path, DiffSide Side), string[]>();
        foreach (var c in comments)
        {
            // 跨版本或跨折叠区时没有单一连续的源码范围，导出原始选区即可。
            if (c.Selection is { Spans.Count: > 1 }) continue;
            var key = (c.FilePath, c.Side);
            if (!fileLinesCache.ContainsKey(key))
            {
                var content = await _git.GetFileContentAsync(repo, target, c.FilePath, c.Side);
                if (!IsCurrent() || target != ExportTarget()) return;
                fileLinesCache[key] = content.Replace("\r\n", "\n").Split('\n');
            }
        }

        string? ResolveSnippet(ReviewComment c)
        {
            if (c.Selection is { Spans.Count: > 1 } ||
                !fileLinesCache.TryGetValue((c.FilePath, c.Side), out var lines) || c.StartLine > lines.Length)
            {
                return null;
            }

            var start = Math.Clamp(c.StartLine, 1, lines.Length);
            var end = Math.Clamp(c.EndLine, start, lines.Length);
            return string.Join('\n', lines[(start - 1)..end]);
        }

        var branch = string.IsNullOrWhiteSpace(CurrentBranch) ? "HEAD" : CurrentBranch;
        var output = isAiPrompt
            ? ReviewExporter.ExportAiFixPrompt(RepoDisplayName, branch, target, comments, ResolveSnippet)
            : ReviewExporter.ExportMarkdown(RepoDisplayName, target, comments, ResolveSnippet);

        if (saveToFile)
        {
            if (SaveMarkdownFileAsync is null)
            {
                return;
            }

            var fileName = isAiPrompt
                ? $"{RepoDisplayName}-ai-fix-prompt.md"
                : $"{RepoDisplayName}-review-report.md";
            var saved = await SaveMarkdownFileAsync(fileName, output);
            SetLocalizedStatus(() => saved
                ? AppLocalization.Format("Status_ExportedToFile", fileName)
                : AppLocalization.GetString("Status_ExportCancelled"));
        }
        else if (CopyToClipboardAsync is not null)
        {
            await CopyToClipboardAsync(output);
            SetLocalizedStatus(() => AppLocalization.GetString(
                isAiPrompt ? "Status_CopiedAiPrompt" : "Status_CopiedMarkdown"));
        }
    }

    private ReviewTarget? GetCurrentReviewTarget()
    {
        if (Mode == SidebarMode.HistoryLog)
        {
            return GetCurrentHistoryTarget() ?? new WorkingTreeTarget(false);
        }

        if (Mode == SidebarMode.BranchCompare)
        {
            return _branchesLoaded && CompareBaseBranch is not null && CompareTargetBranch is not null
                ? new BranchCompareTarget(CompareBaseBranch.Name, CompareTargetBranch.Name, CompareThreeDot)
                : null;
        }

        if (Mode == SidebarMode.Stash && SelectedStash is not null)
        {
            return SelectedStash.Target;
        }

        return new WorkingTreeTarget(false);
    }

    private static string GetReviewTargetKey(ReviewTarget target) =>
        target is WorkingTreeTarget ? "working-tree" : target.TargetKey;

    private async Task ReloadTargetCommentsAsync(ReviewTarget? target, CancellationToken ct = default)
    {
        if (Mode == SidebarMode.BranchCompare && target is WorkingTreeTarget)
            target = GetCurrentReviewTarget();
        if (!HasRepo || target is null)
        {
            return;
        }

        var repoVersion = _repoVersion;
        var repo = RepoPath;
        var view = _viewVersion;
        var current = GetCurrentReviewTarget();
        var version = ++_commentsVersion;
        var items = await _storage.GetReviewCommentsAsync(repo, GetReviewTargetKey(target), ct: ct);
        if (ct.IsCancellationRequested || version != _commentsVersion || repoVersion != _repoVersion ||
            repo != RepoPath || view != _viewVersion || current != GetCurrentReviewTarget()) return;
        _commentsTarget = target;
        TargetComments.Clear();
        foreach (var item in items)
        {
            TargetComments.Add(new ReviewCommentItemViewModel(item));
        }

        OnPropertyChanged(nameof(CommentsHeader));
        OnPropertyChanged(nameof(NoComments));
    }

    private async Task OnWorkingFileReviewedToggledAsync(FileChangeItemViewModel item, bool isReviewed)
    {
        if (!HasRepo)
        {
            return;
        }

        await _storage.SetFileReviewedAsync(RepoPath, GetReviewTargetKey(new WorkingTreeTarget(false)), item.Path, isReviewed);
        // 同步另一组列表（若同一文件同时在 Staged 和 Unstaged 出现）
        foreach (var peer in StagedFiles.Concat(UnstagedFiles))
        {
            if (!ReferenceEquals(peer, item) && string.Equals(peer.Path, item.Path, StringComparison.Ordinal))
            {
                peer.SetReviewedSilently(isReviewed);
            }
        }

        UpdateWorkingTreeProgress();
    }

    private async Task OnCommitFileReviewedToggledAsync(FileChangeItemViewModel item, bool isReviewed)
    {
        if (!HasRepo)
        {
            return;
        }

        var target = GetCurrentHistoryTarget();
        if (target is null)
        {
            return;
        }

        await _storage.SetFileReviewedAsync(RepoPath, GetReviewTargetKey(target), item.Path, isReviewed);
        UpdateCommitProgress();
    }

    private void UpdateWorkingTreeProgress()
    {
        var distinct = StagedFiles.Concat(UnstagedFiles)
            .GroupBy(f => f.Path, StringComparer.Ordinal)
            .Select(g => g.Any(x => x.IsReviewed))
            .ToList();
        WorkingTreeProgressText = distinct.Count == 0
            ? string.Empty
            : AppLocalization.Format("Main_ReviewedProgress", distinct.Count(x => x), distinct.Count);
    }

    private void UpdateCommitProgress()
    {
        if (CommitFiles.Count == 0)
        {
            CommitProgressText = string.Empty;
            return;
        }

        CommitProgressText = AppLocalization.Format("Main_ReviewedProgress", CommitFiles.Count(f => f.IsReviewed), CommitFiles.Count);
    }

    private void UpdatePreindex()
    {
        _preindex.Cancel();
        if (!HasRepo || !Settings.PreindexSymbols) return;
        var repo = RepoPath;
        _ = _preindex.RunAsync(async ct =>
        {
            try
            {
                await _symbols.EnsureIndexedAsync(repo, new WorkingTreeTarget(), ct);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // 后台预建失败时，首次显式查询会重新尝试。
                System.Diagnostics.Debug.WriteLine(ex);
            }
        });
    }

    private void CancelViewOperations()
    {
        _contentLoad.Cancel();
        _quickOpenLoad.Cancel();
        _definitionLookup.Cancel();
    }

    public void Dispose()
    {
        InvalidateSidebarLists();
        _preindex.Cancel();
        CancelViewOperations();
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        _watcher.Dispose();
    }

    // ==================== M3 新增逻辑：多仓库标签页 / 分支对比 / Stash / Blame追溯 / 子模块 ====================

    [RelayCommand]
    public async Task SelectRepoTabAsync(RepoTabViewModel? tab)
    {
        if (tab is null || ReferenceEquals(tab, ActiveRepoTab))
        {
            return;
        }

        SaveActiveRepoState();
        SetActiveRepoTabInternal(tab);
        await RestoreRepoTabAsync(tab);
    }

    [RelayCommand]
    public Task CloseRepoTabAsync(RepoTabViewModel? tab) =>
        CloseRepoTabsBatchAsync(tab, TabBatchCloseKind.Single);

    private void SetActiveRepoTabInternal(RepoTabViewModel? tab)
    {
        if (ActiveRepoTab is not null)
        {
            ActiveRepoTab.IsActive = false;
        }

        ++_repoVersion;
        ActiveRepoTab = tab;
        IsBusy = _busyOwners.Contains(tab);
        if (tab is not null)
        {
            tab.IsActive = true;
        }
    }

    private void SaveActiveRepoState()
    {
        if (ActiveRepoTab is null || !HasRepo)
        {
            return;
        }

        ActiveRepoTab.CurrentBranch = CurrentBranch;
        ActiveRepoTab.BranchAheadBehind = BranchAheadBehind;
        ActiveRepoTab.Mode = Mode;
        ActiveRepoTab.OpenTabs = OpenTabs.ToList();
        ActiveRepoTab.ActiveTab = ActiveTab;
        ActiveRepoTab.CurrentViewMode = CurrentViewMode;
        ActiveRepoTab.LogSearchQuery = LogSearchQuery;
        ActiveRepoTab.CompareBaseRef = _branchesLoaded ? CompareBaseBranch?.Name : _pendingCompareBaseRef;
        ActiveRepoTab.CompareTargetRef = _branchesLoaded ? CompareTargetBranch?.Name : _pendingCompareTargetRef;
        ActiveRepoTab.CompareThreeDot = CompareThreeDot;
        ActiveRepoTab.BlameTrail.Clear();
        ActiveRepoTab.BlameTrail.AddRange(_blameTrail);
        ActiveRepoTab.OverrideBlameRevision = _overrideBlameRevision;
        ActiveRepoTab.OverrideBlameFilePath = _overrideBlameFilePath;
        ActiveRepoTab.CommitMessage = CommitMessage;
        ActiveRepoTab.IsAmend = IsAmend;
        ActiveRepoTab.NewStashMessage = NewStashMessage;
    }

    private async Task RestoreRepoTabAsync(RepoTabViewModel tab)
    {
        var version = _repoVersion;
        bool IsCurrent() => version == _repoVersion && ReferenceEquals(ActiveRepoTab, tab);

        var busyOwner = BeginBusy();
        try
        {
            InvalidateSidebarLists();
            RepoPath = tab.RepoPath;
            RepoDisplayName = tab.DisplayName;
            HasRepo = true;
            _navHistory = tab.NavHistory;
            UpdateNavFlags();

            OpenTabs.Clear();
            foreach (var codeTab in tab.OpenTabs)
            {
                OpenTabs.Add(codeTab);
            }

            ActiveTab = tab.ActiveTab;
            CurrentViewMode = tab.CurrentViewMode;
            CurrentBranch = tab.CurrentBranch;
            BranchAheadBehind = tab.BranchAheadBehind;
            LogSearchQuery = tab.LogSearchQuery;
            CompareThreeDot = tab.CompareThreeDot;
            CommitMessage = tab.CommitMessage;
            IsAmend = tab.IsAmend;
            NewStashMessage = tab.NewStashMessage;
            _blameTrail = [.. tab.BlameTrail];
            _overrideBlameRevision = tab.OverrideBlameRevision;
            _overrideBlameFilePath = tab.OverrideBlameFilePath;
            _activeCommitRangeTarget = null;
            _commitRangeCount = 0;
            SelectedCommit = null;
            SelectedStash = null;
            _pendingCompareBaseRef = tab.CompareBaseRef;
            _pendingCompareTargetRef = tab.CompareTargetRef;
            StagedFiles.Clear();
            UnstagedFiles.Clear();
            WorkingTreeProgressText = string.Empty;
            OnPropertyChanged(nameof(StagedHeader));
            OnPropertyChanged(nameof(UnstagedHeader));
            OnPropertyChanged(nameof(CanCommit));
            Commits.Clear();
            Stashes.Clear();
            ClearBranchSelections();
            NoHistory = false;
            NoStashes = false;
            CommitFiles.Clear();
            CompareFiles.Clear();
            StashFiles.Clear();
            CommitProgressText = string.Empty;
            CompareProgressText = string.Empty;
            StashProgressText = string.Empty;
            RefreshCommitFilesHeader();
            ClearViewers?.Invoke(null);
            TrimHighlightingCaches?.Invoke();
            SetModeSilently(tab.Mode);
            var view = _viewVersion;

            _watcher.Watch(tab.RepoPath);
            UpdatePreindex();
            // 侧栏模式变化只应使旧批注失效。内容独立恢复，显式打开其他文件仍由 _contentLoad 取消。
            var content = ActiveTab is { } active
                ? LoadActiveTabContentAsync(active.LineNumber)
                : Task.CompletedTask;
            await Task.WhenAll(RefreshWorkingTreeAsync(), content);
            if (!IsCurrent() || view != _viewVersion) return;

            if (tab.Mode == SidebarMode.BranchCompare)
            {
                await LoadBranchesAsync(tab.CompareBaseRef, tab.CompareTargetRef);
                if (!IsCurrent() || view != _viewVersion) return;
            }
            else if (tab.Mode == SidebarMode.HistoryLog)
            {
                await LoadLogAsync();
                if (!IsCurrent() || view != _viewVersion) return;
            }
            else if (tab.Mode == SidebarMode.Stash)
            {
                await LoadStashesAsync();
                if (!IsCurrent() || view != _viewVersion) return;
            }

            if (ActiveTab is null || Mode == SidebarMode.BranchCompare)
            {
                await ReloadTargetCommentsAsync(GetCurrentReviewTarget());
                if (!IsCurrent() || view != _viewVersion) return;
            }

            var repoDisplay = RepoDisplayName;
            SetLocalizedStatus(() => AppLocalization.Format("Status_SwitchedRepo", repoDisplay));
        }
        catch (Exception) when (!IsCurrent())
        {
            // 已切走或关闭的仓库可能不再可访问。
        }
        finally
        {
            EndBusy(busyOwner);
            if (IsCurrent()) RequestRepoSwitchMemoryTrim?.Invoke();
        }
    }

    public Task LoadBranchesAsync(string? preferBase = null, string? preferTarget = null) =>
        _branchLoad = LoadBranchesCoreAsync(preferBase, preferTarget, ++_branchLoadVersion);

    private async Task LoadBranchesCoreAsync(string? preferBase, string? preferTarget, int request)
    {
        if (!HasRepo)
        {
            return;
        }

        var version = _repoVersion;
        try
        {
            var repo = RepoPath;
            var list = await _git.GetBranchesAsync(repo);
            if (version != _repoVersion || request != _branchLoadVersion || repo != RepoPath) return;

            var prevBase = CompareBaseBranch?.Name;
            var prevTarget = CompareTargetBranch?.Name;

            _suppressComparisonInvalidation = true;
            try
            {
                LocalBranches.Clear();
                AllBranches.Clear();
                foreach (var b in list)
                {
                    AllBranches.Add(b);
                    if (!b.IsRemote)
                    {
                        LocalBranches.Add(b);
                    }
                }

                CompareTargetBranch = (!string.IsNullOrEmpty(preferTarget)
                    ? AllBranches.FirstOrDefault(b => string.Equals(b.Name, preferTarget, StringComparison.Ordinal))
                    : null)
                    ?? LocalBranches.FirstOrDefault(b => b.IsCurrent)
                    ?? AllBranches.FirstOrDefault();

                CompareBaseBranch = (!string.IsNullOrEmpty(preferBase)
                    ? AllBranches.FirstOrDefault(b => string.Equals(b.Name, preferBase, StringComparison.Ordinal))
                    : null)
                    ?? AllBranches.FirstOrDefault(b => !b.IsCurrent &&
                        (string.Equals(b.Name, "main", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(b.Name, "master", StringComparison.OrdinalIgnoreCase)))
                    ?? AllBranches.FirstOrDefault(b => !ReferenceEquals(b, CompareTargetBranch))
                    ?? AllBranches.FirstOrDefault();
            }
            finally
            {
                _suppressComparisonInvalidation = false;
            }

            _branchesLoaded = true;
            _pendingCompareBaseRef = null;
            _pendingCompareTargetRef = null;

            var optionsChanged =
                (ComparisonResult is { } current &&
                 (!string.Equals(current.BaseRef, CompareBaseBranch?.Name, StringComparison.Ordinal) ||
                  !string.Equals(current.TargetRef, CompareTargetBranch?.Name, StringComparison.Ordinal))) ||
                (RunBranchCompareCommand.IsRunning &&
                 (!string.Equals(prevBase, CompareBaseBranch?.Name, StringComparison.Ordinal) ||
                  !string.Equals(prevTarget, CompareTargetBranch?.Name, StringComparison.Ordinal)));
            if (optionsChanged)
            {
                InvalidateComparison();
            }
        }
        catch (Exception ex)
        {
            if (version != _repoVersion || request != _branchLoadVersion) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_LoadBranchesFailed", errMsg));
        }
    }

    public async Task SwitchBranchAsync(GitBranch branch)
    {
        if (!HasRepo || ActiveRepoTab is not { } owner) return;

        var repoPath = RepoPath;
        var version = _repoVersion;
        var busyOwner = BeginBusy();
        try
        {
            await _git.SwitchBranchAsync(repoPath, branch.Name);
            _symbols.InvalidateWorkingTree(repoPath);
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            version = _repoVersion;
            UpdatePreindex();
            InvalidateSidebarLists();
            await RefreshWorkingTreeAsync();
            if (version != _repoVersion) return;
            await LoadBranchesAsync();
            if (version != _repoVersion) return;
            if (Mode == SidebarMode.HistoryLog)
            {
                await LoadLogAsync();
                if (version != _repoVersion) return;
            }
            else
            {
                ClearHiddenHistory();
            }

            if (Mode == SidebarMode.Stash)
            {
                await LoadStashesAsync();
                if (version != _repoVersion) return;
            }
            else
            {
                Stashes.Clear();
                StashFiles.Clear();
                SelectedStash = null;
            }
            if (ActiveRepoTab is not null)
            {
                ActiveRepoTab.CurrentBranch = CurrentBranch;
                ActiveRepoTab.BranchAheadBehind = BranchAheadBehind;
            }

            if (ActiveTab is { Target: WorkingTreeTarget })
            {
                await LoadActiveTabContentAsync();
                if (version != _repoVersion) return;
            }

            var branchName = branch.Name;
            SetLocalizedStatus(() => AppLocalization.Format("Status_SwitchedBranch", branchName));
        }
        catch (Exception ex)
        {
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_SwitchBranchFailed", errMsg));
        }
        finally
        {
            EndBusy(busyOwner);
        }
    }

    partial void OnRepoPathChanged(string value)
    {
        _preindex.Cancel();
        CancelViewOperations();
        ClearQuickOpen?.Invoke();
        ++_historyLoadVersion;
        ClearTargetComments();
        WorkingTreeClean = NoStashes = NoHistory = false;
        InvalidateComparison();
        NeedsComparison = false;
    }

    private void ClearTargetComments()
    {
        ++_commentsVersion;
        _commentsTarget = null;
        TargetComments.Clear();
        OnPropertyChanged(nameof(CommentsHeader));
        OnPropertyChanged(nameof(NoComments));
    }

    partial void OnCompareBaseBranchChanged(GitBranch? value)
    {
        OnComparisonOptionsChanged();
    }

    partial void OnCompareTargetBranchChanged(GitBranch? value)
    {
        OnComparisonOptionsChanged();
    }

    partial void OnCompareThreeDotChanged(bool value) => OnComparisonOptionsChanged();

    private void OnComparisonOptionsChanged()
    {
        if (_suppressComparisonInvalidation) return;
        InvalidateComparison();
        if (Mode != SidebarMode.BranchCompare || !_branchesLoaded || !HasRepo) return;
        ClearTargetComments();
        _ = ReloadTargetCommentsAsync(GetCurrentReviewTarget());
    }

    private void InvalidateComparison()
    {
        ++_comparisonVersion;
        NeedsComparison |= ComparisonResult is not null || RunBranchCompareCommand.IsRunning;
        ComparisonResult = null;
        CompareFiles.Clear();
        UpdateCompareProgress();
    }

    [RelayCommand]
    public async Task RunBranchCompareAsync()
    {
        if (!HasRepo || Mode != SidebarMode.BranchCompare || CompareBaseBranch is null || CompareTargetBranch is null)
        {
            return;
        }

        var version = ++_comparisonVersion;
        var view = ++_viewVersion;
        var repoVersion = _repoVersion;
        bool IsCurrent() => version == _comparisonVersion && repoVersion == _repoVersion &&
            view == _viewVersion && Mode == SidebarMode.BranchCompare;
        var repo = RepoPath;
        var target = new BranchCompareTarget(CompareBaseBranch.Name, CompareTargetBranch.Name, CompareThreeDot);
        var busyOwner = BeginBusy();
        try
        {
            var filesTask = _git.GetTargetFilesAsync(repo, target);
            var statesTask = _storage.GetFileReviewStatesAsync(repo, target.TargetKey);
            await Task.WhenAll(filesTask, statesTask);
            if (!IsCurrent()) return;

            var files = filesTask.Result;
            var states = statesTask.Result;
            CompareFiles.Clear();
            ComparisonResult = target;
            NeedsComparison = false;
            foreach (var f in files)
            {
                var reviewed = states.GetValueOrDefault(f.Path, false);
                CompareFiles.Add(new FileChangeItemViewModel(f, null, null, reviewed, SetReviewedAsync));
            }

            UpdateCompareProgress();
            if (CompareFiles.Count > 0)
            {
                await OpenFileAsync(target, CompareFiles[0].Model, CodeViewMode.Diff);
                if (version != _comparisonVersion || repoVersion != _repoVersion ||
                    Mode != SidebarMode.BranchCompare || ActiveTab?.Target != target) return;
                SetLocalizedStatus(() => AppLocalization.Format("Status_ComparedBranches", target.DisplayTitle, files.Count));
            }
            else
            {
                await ReloadTargetCommentsAsync(target);
                if (!IsCurrent()) return;
                SetLocalizedStatus(() => AppLocalization.Format("Status_NoBranchDiff", target.DisplayTitle));
            }
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_BranchCompareFailed", errMsg));
        }
        finally
        {
            EndBusy(busyOwner);
        }

        async Task SetReviewedAsync(FileChangeItemViewModel item, bool isReviewed)
        {
            if (!ReferenceEquals(ComparisonResult, target) || RepoPath != repo) return;
            await _storage.SetFileReviewedAsync(repo, target.TargetKey, item.Path, isReviewed);
            if (ReferenceEquals(ComparisonResult, target)) UpdateCompareProgress();
        }
    }

    private void UpdateCompareProgress()
    {
        CompareProgressText = CompareFiles.Count == 0
            ? string.Empty
            : AppLocalization.Format("Main_ReviewedProgress", CompareFiles.Count(f => f.IsReviewed), CompareFiles.Count);
    }

    public Task LoadStashesAsync() => _stashLoad.RunAsync(LoadStashesCoreAsync);

    private async Task LoadStashesCoreAsync(CancellationToken ct)
    {
        if (!HasRepo)
        {
            return;
        }

        var version = _repoVersion;
        try
        {
            var repo = RepoPath;
            NoStashes = false;
            var items = await _git.GetStashesAsync(repo, ct);
            if (ct.IsCancellationRequested || version != _repoVersion || repo != RepoPath) return;
            NoStashes = items.Count == 0;
            SelectedStash = null;
            Stashes.Clear();
            foreach (var s in items)
            {
                Stashes.Add(new StashItemViewModel(s, ApplyStashCommand, PopStashCommand, DropStashCommand));
            }
            var targets = new Dictionary<string, StashTarget>(StringComparer.Ordinal);
            foreach (var item in Stashes) targets.TryAdd(item.Target.TargetKey, item.Target);
            foreach (var tab in OpenTabs)
            {
                if (tab.Target is StashTarget stash && targets.TryGetValue(stash.TargetKey, out var current))
                    tab.Target = current;
            }
            if (_commentsTarget is StashTarget commentStash &&
                targets.TryGetValue(commentStash.TargetKey, out var commentTarget))
                _commentsTarget = commentTarget;
            _navHistory.RefreshStashTargets(targets);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || version != _repoVersion) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_LoadStashesFailed", errMsg));
        }
    }

    partial void OnSelectedStashChanged(StashItemViewModel? value)
    {
        if (value is not null)
        {
            ++_viewVersion;
            StashFiles.Clear();
            ClearTargetComments();
            _ = LoadSelectedStashFilesAsync(value);
        }
        else
        {
            StashFiles.Clear();
            StashProgressText = string.Empty;
        }
    }

    private async Task LoadSelectedStashFilesAsync(StashItemViewModel stash)
    {
        var version = _repoVersion;
        var view = _viewVersion;
        bool IsCurrent() => version == _repoVersion && view == _viewVersion &&
            Mode == SidebarMode.Stash && SelectedStash == stash;
        try
        {
            var target = stash.Target;
            var filesTask = _git.GetTargetFilesAsync(RepoPath, target);
            var statesTask = _storage.GetFileReviewStatesAsync(RepoPath, GetReviewTargetKey(target));
            await Task.WhenAll(filesTask, statesTask);
            if (!IsCurrent()) return;

            var files = filesTask.Result;
            var states = statesTask.Result;
            StashFiles.Clear();
            foreach (var f in files)
            {
                var reviewed = states.GetValueOrDefault(f.Path, false);
                StashFiles.Add(new FileChangeItemViewModel(f, null, null, reviewed, OnStashFileReviewedToggledAsync));
            }

            UpdateStashProgress();
            await ReloadTargetCommentsAsync(target);
            if (!IsCurrent()) return;

            if (StashFiles.Count > 0)
            {
                await OpenFileAsync(target, StashFiles[0].Model, CodeViewMode.Diff);
            }
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            var refName = stash.RefName;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_LoadStashFilesFailed", refName, errMsg));
        }
    }

    [RelayCommand]
    private async Task CreateStashAsync()
    {
        if (!HasRepo || ActiveRepoTab is not { } owner)
        {
            return;
        }

        var version = _repoVersion;
        var repoPath = RepoPath;
        var message = NewStashMessage;
        var busyOwner = BeginBusy();
        try
        {
            await _git.CreateStashAsync(repoPath, message, StashIncludeUntracked);
            _symbols.InvalidateWorkingTree(repoPath);
            if (ActiveRepoTab != owner || repoPath != RepoPath)
            {
                if (owner.NewStashMessage == message) owner.NewStashMessage = string.Empty;
                return;
            }
            if (NewStashMessage == message) NewStashMessage = string.Empty;
            version = _repoVersion;
            UpdatePreindex();
            await RefreshWorkingTreeAsync();
            if (version != _repoVersion) return;
            await LoadStashesAsync();
            if (version != _repoVersion) return;
            if (ActiveTab is { Target: WorkingTreeTarget })
            {
                await LoadActiveTabContentAsync();
                if (version != _repoVersion) return;
            }
            SetLocalizedStatus(() => AppLocalization.GetString("Status_StashSaved"));
        }
        catch (Exception ex)
        {
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_StashSaveFailed", errMsg));
        }
        finally
        {
            EndBusy(busyOwner);
        }
    }

    [RelayCommand]
    private async Task ApplyStashAsync(StashItemViewModel? stash)
    {
        if (stash is null || !HasRepo || !Stashes.Contains(stash)) return;
        var owner = ActiveRepoTab;
        var repoPath = RepoPath;
        var refName = stash.RefName;
        await RunGitMutationAsync(
            () => _git.ApplyStashAsync(repoPath, stash.Model),
            () => AppLocalization.Format("Status_StashApplied", refName), refreshOnFailure: true);
        if (owner == ActiveRepoTab && repoPath == RepoPath) await LoadStashesAsync();
    }

    [RelayCommand]
    private async Task PopStashAsync(StashItemViewModel? stash)
    {
        if (stash is null || !HasRepo || !Stashes.Contains(stash)) return;
        var owner = ActiveRepoTab;
        var repoPath = RepoPath;
        var refName = stash.RefName;
        await RunGitMutationAsync(
            () => _git.PopStashAsync(repoPath, stash.Model),
            () => AppLocalization.Format("Status_StashPopped", refName), refreshOnFailure: true);
        if (owner == ActiveRepoTab && repoPath == RepoPath) await LoadStashesAsync();
    }

    [RelayCommand]
    private async Task DropStashAsync(StashItemViewModel? stash)
    {
        if (stash is null || !HasRepo || !Stashes.Contains(stash)) return;
        var owner = ActiveRepoTab;
        var repoPath = RepoPath;
        var version = _repoVersion;
        if (ConfirmActionAsync is not null &&
            !await ConfirmActionAsync(
                AppLocalization.GetString("Dialog_ConfirmDropStashTitle"),
                AppLocalization.Format("Dialog_ConfirmDropStashMsg", stash.RefName, stash.Message)))
        {
            return;
        }

        if (version != _repoVersion || owner != ActiveRepoTab || repoPath != RepoPath) return;
        var current = Stashes.FirstOrDefault(s => s.Target.TargetKey == stash.Target.TargetKey);
        if (current is null) return;
        stash = current;
        var busyOwner = BeginBusy();
        try
        {
            await _git.DropStashAsync(repoPath, stash.Model);
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            var refName = stash.RefName;
            SetLocalizedStatus(() => AppLocalization.Format("Status_StashDropped", refName));
        }
        catch (Exception ex)
        {
            if (owner != ActiveRepoTab || repoPath != RepoPath) return;
            var refName = stash.RefName;
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Status_StashDropFailed", refName, errMsg));
        }
        finally
        {
            EndBusy(busyOwner);
        }
        if (owner == ActiveRepoTab && repoPath == RepoPath) await LoadStashesAsync();
    }

    private async Task OnStashFileReviewedToggledAsync(FileChangeItemViewModel item, bool isReviewed)
    {
        if (!HasRepo || SelectedStash is null || !StashFiles.Contains(item))
        {
            return;
        }

        var target = SelectedStash.Target;
        await _storage.SetFileReviewedAsync(RepoPath, GetReviewTargetKey(target), item.Path, isReviewed);
        UpdateStashProgress();
    }

    private void UpdateStashProgress()
    {
        StashProgressText = StashFiles.Count == 0
            ? string.Empty
            : AppLocalization.Format("Main_ReviewedProgress", StashFiles.Count(f => f.IsReviewed), StashFiles.Count);
    }

    public async Task ReblameParentAsync(BlameLine blameLine)
    {
        if (!HasRepo || ActiveTab is null)
        {
            return;
        }

        if (blameLine.IsUncommitted)
        {
            SetLocalizedStatus(() => AppLocalization.GetString("Status_BlameUncommittedNoParent"));
            return;
        }

        if (string.IsNullOrWhiteSpace(blameLine.PreviousCommitSha))
        {
            var shortSha = blameLine.ShortSha;
            SetLocalizedStatus(() => AppLocalization.Format("Status_BlameNoEarlierParent", shortSha));
            return;
        }

        var currentRev = _overrideBlameRevision ?? ResolveDefaultBlameRevision(ActiveTab.Target) ?? string.Empty;
        var currentFile = _overrideBlameFilePath ?? ActiveTab.File.Path;
        var label = string.IsNullOrWhiteSpace(currentRev)
            ? AppLocalization.GetString("Blame_WorkingTreeShort")
            : (currentRev.Length > 7 ? currentRev[..7] : currentRev);

        _blameTrail.Add(new BlameTrailEntry(currentRev, currentFile, blameLine.LineNumber, label));
        _overrideBlameRevision = blameLine.PreviousCommitSha;
        _overrideBlameFilePath = string.IsNullOrWhiteSpace(blameLine.PreviousFilePath)
            ? currentFile
            : blameLine.PreviousFilePath;

        var targetLine = Math.Max(1, blameLine.OriginalLineNumber);
        ActiveTab.ViewMode = CodeViewMode.Blame;
        CurrentViewMode = CodeViewMode.Blame;
        await LoadActiveTabContentAsync(targetLine);
        var revShort = _overrideBlameRevision.Length > 7 ? _overrideBlameRevision[..7] : _overrideBlameRevision;
        SetLocalizedStatus(() => AppLocalization.Format("Status_ReblamedToParent", revShort));
    }

    public async Task ReblameBackAsync()
    {
        if (!HasRepo || ActiveTab is null || _blameTrail.Count == 0)
        {
            return;
        }

        var last = _blameTrail[^1];
        _blameTrail.RemoveAt(_blameTrail.Count - 1);
        _overrideBlameRevision = string.IsNullOrEmpty(last.Revision) ? null : last.Revision;
        _overrideBlameFilePath = last.FilePath;
        if (_blameTrail.Count == 0)
        {
            _overrideBlameFilePath = null;
        }

        await LoadActiveTabContentAsync(last.FocusLine);
    }

    public async Task ReblameResetAsync()
    {
        if (!HasRepo || ActiveTab is null)
        {
            return;
        }

        ResetBlameTrailState();
        await LoadActiveTabContentAsync();
    }

    public async Task OpenSubmoduleInNewTabAsync()
    {
        if (!HasRepo || ActiveTab is null)
        {
            return;
        }

        var subDir = Path.Combine(RepoPath, ActiveTab.File.Path.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(subDir))
        {
            var subPath = ActiveTab.File.Path;
            SetLocalizedStatus(() => AppLocalization.Format("Status_SubmoduleNotCheckedOut", subPath));
            return;
        }

        await OpenRepositoryAsync(subDir);
    }

    private void ResetBlameTrailState()
    {
        _blameTrail.Clear();
        _blameReady = false;
        OnPropertyChanged(nameof(CanCommentOnVersion));
        _overrideBlameRevision = null;
        _overrideBlameFilePath = null;
        UpdateBlameTrailUI?.Invoke(_blameTrail, null, null);
    }

    private static string? ResolveDefaultBlameRevision(ReviewTarget target) => target switch
    {
        SingleCommitTarget c => c.Sha,
        CommitRangeTarget r => r.HeadSha,
        BranchCompareTarget b => b.TargetRef,
        StashTarget s => s.Revision,
        WorkingTreeTarget wt when wt.StagedOnly => "HEAD",
        _ => null
    };

    private void SetLocalizedStatus(Func<string> factory)
    {
        _statusFactory = factory;
        StatusMessage = factory();
    }

    private void RefreshCommitFilesHeader()
    {
        CommitFilesHeader = _commitRangeCount >= 2
            ? AppLocalization.Format(
                "Main_CommitFilesRangeHeader",
                _commitRangeCount,
                _commitRangeOldestShortSha,
                _commitRangeNewestShortSha)
            : AppLocalization.GetString("Main_CommitFilesSingleHeader");
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(StagedHeader));
        OnPropertyChanged(nameof(UnstagedHeader));
        OnPropertyChanged(nameof(CommentsHeader));
        OnPropertyChanged(nameof(NoComments));
        OnPropertyChanged(nameof(SymbolEngineLabel));
        OnPropertyChanged(nameof(CompareFilesHeader));
        OnPropertyChanged(nameof(StatusBranchText));
        OnPropertyChanged(nameof(DiffLayoutShortLabel));
        RefreshCommitFilesHeader();
        UpdateWorkingTreeProgress();
        UpdateCommitProgress();
        UpdateCompareProgress();
        UpdateStashProgress();
        StatusMessage = _statusFactory();

        foreach (var item in StagedFiles) item.RefreshLocalization();
        foreach (var item in UnstagedFiles) item.RefreshLocalization();
        foreach (var item in Commits) item.RefreshLocalization();
        foreach (var item in CommitFiles) item.RefreshLocalization();
        foreach (var item in CompareFiles) item.RefreshLocalization();
        foreach (var item in StashFiles) item.RefreshLocalization();
        foreach (var item in TargetComments) item.RefreshLocalization();
        foreach (var tab in OpenTabs) tab.RefreshLocalization();
        ActiveTab?.RefreshLocalization();
    }

    // ==================== 标签页批量关闭（代码标签页 & 仓库标签页） ====================

    public bool CanCloseTabsBatch(CodeTabViewModel? tab, TabBatchCloseKind kind) =>
        TabCloseHelper.CanBatchClose(OpenTabs, tab ?? ActiveTab, kind);

    public async Task CloseTabsBatchAsync(CodeTabViewModel? tab, TabBatchCloseKind kind)
    {
        var anchor = tab ?? ActiveTab;
        var plan = TabCloseHelper.BuildClosePlan(OpenTabs, ActiveTab, anchor, kind);
        if (plan.TabsToClose.Count == 0)
        {
            return;
        }

        foreach (var closing in plan.TabsToClose)
        {
            OpenTabs.Remove(closing);
        }

        if (plan.ActiveTabChanged)
        {
            ActiveTab = plan.NextActiveTab;
            if (ActiveTab is not null)
            {
                CurrentViewMode = ActiveTab.ViewMode;
                await LoadActiveTabContentAsync(ActiveTab.LineNumber);
            }
            else
            {
                ClearViewers?.Invoke(null);
                OnPropertyChanged(nameof(HasActiveTab));
            }
        }

        RequestMemoryTrim?.Invoke();
    }

    [RelayCommand]
    private Task CloseOtherTabsAsync(CodeTabViewModel? tab) =>
        CloseTabsBatchAsync(tab, TabBatchCloseKind.Others);

    [RelayCommand]
    private Task CloseTabsToLeftAsync(CodeTabViewModel? tab) =>
        CloseTabsBatchAsync(tab, TabBatchCloseKind.ToLeft);

    [RelayCommand]
    private Task CloseTabsToRightAsync(CodeTabViewModel? tab) =>
        CloseTabsBatchAsync(tab, TabBatchCloseKind.ToRight);

    [RelayCommand]
    private Task CloseAllTabsAsync() =>
        CloseTabsBatchAsync(ActiveTab, TabBatchCloseKind.All);

    public bool CanCloseRepoTabsBatch(RepoTabViewModel? tab, TabBatchCloseKind kind) =>
        TabCloseHelper.CanBatchClose(RepoTabs, tab ?? ActiveRepoTab, kind);

    public async Task CloseRepoTabsBatchAsync(RepoTabViewModel? tab, TabBatchCloseKind kind)
    {
        var anchor = tab ?? ActiveRepoTab;
        var plan = TabCloseHelper.BuildClosePlan(RepoTabs, ActiveRepoTab, anchor, kind);
        if (plan.TabsToClose.Count == 0)
        {
            return;
        }

        var closedRepoPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var closing in plan.TabsToClose)
        {
            RepoTabs.Remove(closing);
            closing.OpenTabs.Clear();
            closing.ActiveTab = null;
            closing.NavHistory.Clear();
            closing.BlameTrail.Clear();
            closedRepoPaths.Add(closing.RepoPath);
        }

        foreach (var repoPath in closedRepoPaths)
        {
            if (!RepoTabs.Any(r => string.Equals(r.RepoPath, repoPath, StringComparison.OrdinalIgnoreCase)))
            {
                _symbols.ReleaseRepository(repoPath);
            }
        }

        OnPropertyChanged(nameof(HasRepoTabs));
        OnPropertyChanged(nameof(HasMultipleRepoTabs));

        if (!plan.ActiveTabChanged)
        {
            RequestMemoryTrim?.Invoke();
            return;
        }

        if (plan.NextActiveTab is not null)
        {
            SetActiveRepoTabInternal(plan.NextActiveTab);
            await RestoreRepoTabAsync(plan.NextActiveTab);
            RequestMemoryTrim?.Invoke();
            return;
        }

        ResetToNoRepoState();
    }

    [RelayCommand]
    public Task CloseOtherRepoTabsAsync(RepoTabViewModel? tab) =>
        CloseRepoTabsBatchAsync(tab, TabBatchCloseKind.Others);

    [RelayCommand]
    public Task CloseRepoTabsToLeftAsync(RepoTabViewModel? tab) =>
        CloseRepoTabsBatchAsync(tab, TabBatchCloseKind.ToLeft);

    [RelayCommand]
    public Task CloseRepoTabsToRightAsync(RepoTabViewModel? tab) =>
        CloseRepoTabsBatchAsync(tab, TabBatchCloseKind.ToRight);

    [RelayCommand]
    public Task CloseAllRepoTabsAsync() =>
        CloseRepoTabsBatchAsync(ActiveRepoTab, TabBatchCloseKind.All);

    private void ResetToNoRepoState()
    {
        SetActiveRepoTabInternal(null);
        IsBusy = false;
        HasRepo = false;
        RepoPath = string.Empty;
        RepoDisplayName = "VonSense";
        CurrentBranch = string.Empty;
        BranchAheadBehind = string.Empty;
        OpenTabs.Clear();
        ActiveTab = null;
        SelectedCommit = null;
        SelectedStash = null;
        ComparisonResult = null;
        _commentsTarget = null;
        _navHistory = new NavigationHistory();
        UpdateNavFlags();
        ResetRepositoryFields();
        InvalidateSidebarLists();
        _pendingCompareBaseRef = null;
        _pendingCompareTargetRef = null;
        Commits.Clear();
        CommitFiles.Clear();
        CompareFiles.Clear();
        Stashes.Clear();
        StashFiles.Clear();
        ClearBranchSelections();
        TargetComments.Clear();
        _activeCommitRangeTarget = null;
        _commitRangeCount = 0;
        RefreshCommitFilesHeader();
        ResetBlameTrailState();
        ClearViewers?.Invoke(null);
        ReleaseHighlightingCaches?.Invoke();
        _watcher.Watch(string.Empty);
        SetLocalizedStatus(() => AppLocalization.GetString("Status_Ready"));
        RequestMemoryTrim?.Invoke();
    }

    public Task EnsureBranchesLoadedAsync()
    {
        if (!HasRepo || _branchesLoaded) return Task.CompletedTask;
        return _branchLoad is { IsCompleted: false } pending
            ? pending : LoadBranchesAsync(_pendingCompareBaseRef, _pendingCompareTargetRef);
    }

    private void SetModeSilently(SidebarMode mode)
    {
        _suppressModeLoad = true;
        try
        {
            Mode = mode;
        }
        finally
        {
            _suppressModeLoad = false;
        }
    }

    private void ClearBranchSelections()
    {
        _suppressComparisonInvalidation = true;
        try
        {
            LocalBranches.Clear();
            AllBranches.Clear();
            CompareBaseBranch = null;
            CompareTargetBranch = null;
        }
        finally
        {
            _suppressComparisonInvalidation = false;
        }
    }

    private void ResetRepositoryFields()
    {
        StagedFiles.Clear();
        UnstagedFiles.Clear();
        WorkingTreeProgressText = string.Empty;
        CommitProgressText = string.Empty;
        CompareProgressText = string.Empty;
        StashProgressText = string.Empty;
        CommitMessage = string.Empty;
        NewStashMessage = string.Empty;
        LogSearchQuery = string.Empty;
        IsAmend = false;
        ClearBranchSelections();
        ComparisonResult = null;
        NeedsComparison = false;
        OnPropertyChanged(nameof(StagedHeader));
        OnPropertyChanged(nameof(UnstagedHeader));
        OnPropertyChanged(nameof(CanCommit));
    }

    // 同仓库的写入与恢复可重叠，保留每个未结束的操作，避免旧操作清除新仓库的忙碌状态。
    private RepoTabViewModel? BeginBusy()
    {
        var owner = ActiveRepoTab;
        _busyOwners.Add(owner);
        IsBusy = true;
        return owner;
    }

    private void EndBusy(RepoTabViewModel? owner)
    {
        _busyOwners.Remove(owner);
        IsBusy = _busyOwners.Contains(ActiveRepoTab);
    }
}
