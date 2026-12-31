using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed partial class ProjectTreeRowViewModel : ObservableObject
{
    public ProjectTreeRowViewModel(
        string path,
        string displayName,
        int depth,
        bool isDirectory,
        bool isExpanded,
        bool hasChildren,
        int fileCount,
        int changedCount,
        int reviewedCount,
        FileChangeStatus changeStatus,
        bool isReviewed)
    {
        Path = path;
        DisplayName = displayName;
        Depth = depth;
        IsDirectory = isDirectory;
        _isExpanded = isExpanded;
        HasChildren = hasChildren;
        FileCount = fileCount;
        ChangedCount = changedCount;
        ReviewedCount = reviewedCount;
        ChangeStatus = changeStatus;
        IsReviewed = isReviewed;
    }

    public string Path { get; }
    public string DisplayName { get; }
    public int Depth { get; }
    public bool IsDirectory { get; }
    public bool IsFile => !IsDirectory;
    public bool HasChildren { get; }
    public int FileCount { get; }
    public int ChangedCount { get; }
    public int ReviewedCount { get; }
    public FileChangeStatus ChangeStatus { get; }
    public bool IsReviewed { get; }
    public bool HasChanges => ChangedCount > 0 || ChangeStatus != FileChangeStatus.Unchanged;
    public Thickness IndentMargin => new(Depth * 14.0, 0, 0, 0);
    public SignalPresentation? Presentation { get; init; }
    public string ExpandGlyph => !IsDirectory || !HasChildren ? string.Empty : IsExpanded ? "▾" : "▸";

    public string BadgeText
    {
        get
        {
            if (IsDirectory)
            {
                if (ChangedCount == 0) return string.Empty;
                return $"{ReviewedCount}/{ChangedCount}";
            }

            return ChangeStatus == FileChangeStatus.Unchanged
                ? string.Empty
                : ChangeStatus switch
                {
                    FileChangeStatus.Added => "A",
                    FileChangeStatus.Modified => "M",
                    FileChangeStatus.Conflicted => "!",
                    FileChangeStatus.Deleted => "D",
                    FileChangeStatus.Renamed => "R",
                    FileChangeStatus.Copied => "C",
                    FileChangeStatus.Untracked => "U",
                    _ => "M"
                };
        }
    }

    public bool HasBadge => BadgeText.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandGlyph))]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed record ProjectRelationRowViewModel(
    FileRelationEntry Model,
    string DisplayName,
    string PathText,
    string MetaBadge,
    string ChangeBadge,
    bool HasChanges,
    bool IsCandidateLayer,
    bool IsOutgoing);

public sealed record ProjectEvidenceRowViewModel(
    DependencyEvidence Model,
    string SourceFile,
    int LineNumber,
    string LineText,
    string RawText,
    string SideBadge,
    string DiffBadge,
    string ConditionText,
    string CandidateDirsText,
    bool HasCondition,
    bool HasCandidateDirs,
    string KindBadge = "",
    bool HasKindBadge = false);

public sealed record ProjectUnresolvedRowViewModel(
    UnresolvedReference Model,
    string LocationText,
    string RawText,
    string ReasonText,
    string DetailText,
    string CandidatesText,
    bool HasCandidates);

/// <summary>
/// 中央地图与代码阅读页共享的右侧抽屉 ViewModel：目录（虚拟化按需展开） / 关系（一跳正反向） / 证据（100 条分页 + 未解析）。
/// </summary>
public sealed partial class ProjectExplorerDrawerViewModel : ObservableObject
{
    public const int EvidencePageSize = 100;

    private sealed class TreeDirNode
    {
        public string Path { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public Dictionary<string, TreeDirNode> SubDirs { get; } = new(StringComparer.Ordinal);
        public List<string> Files { get; } = [];
        public int TotalFiles { get; set; }
        public int ChangedFiles { get; set; }
        public int ReviewedFiles { get; set; }
    }

    private TreeDirNode _treeRoot = new();
    private HashSet<string> _expandedDirs = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, FileChangeItem> _changedFiles = new Dictionary<string, FileChangeItem>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, bool> _reviewedFiles = new Dictionary<string, bool>(StringComparer.Ordinal);
    private IReadOnlyList<DependencyEvidence> _allEdgeEvidences = [];

    public ObservableCollection<ProjectTreeRowViewModel> TreeRows { get; } = [];
    public ObservableCollection<ProjectRelationRowViewModel> OutgoingRelations { get; } = [];
    public ObservableCollection<ProjectRelationRowViewModel> IncomingRelations { get; } = [];
    public ObservableCollection<ProjectEvidenceRowViewModel> PagedEvidences { get; } = [];
    public ObservableCollection<ProjectUnresolvedRowViewModel> UnresolvedItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirectoryTab))]
    [NotifyPropertyChangedFor(nameof(IsRelationsTab))]
    [NotifyPropertyChangedFor(nameof(IsEvidenceTab))]
    private ProjectDrawerTab _activeTab = ProjectDrawerTab.Directory;

    [ObservableProperty]
    private string? _selectedTreePath;

    [ObservableProperty]
    private string _relationsSubjectTitle = string.Empty;

    [ObservableProperty]
    private string _relationsSubjectPath = string.Empty;

    [ObservableProperty]
    private bool _isProjectLevelRelations;

    [ObservableProperty]
    private string _outgoingHeader = string.Empty;

    [ObservableProperty]
    private string _incomingHeader = string.Empty;

    [ObservableProperty]
    private bool _hasNoRelations;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEvidenceEmptyHint))]
    private string _evidenceEdgeTitle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEvidenceEmptyHint))]
    private int _evidenceTotalCount;

    [ObservableProperty]
    private int _evidencePageIndex;

    [ObservableProperty]
    private string _evidencePageSummary = string.Empty;

    [ObservableProperty]
    private bool _hasEvidencePagination;

    [ObservableProperty]
    private bool _canPrevEvidencePage;

    [ObservableProperty]
    private bool _canNextEvidencePage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnresolved))]
    private int _unresolvedCount;

    [ObservableProperty]
    private string _unresolvedHeader = string.Empty;

    [ObservableProperty]
    private bool _hasPartialCoverage;

    [ObservableProperty]
    private string _partialCoverageText = string.Empty;

    public bool IsDirectoryTab => ActiveTab == ProjectDrawerTab.Directory;
    public bool IsRelationsTab => ActiveTab == ProjectDrawerTab.Relations;
    public bool IsEvidenceTab => ActiveTab == ProjectDrawerTab.Evidence;

    public event Action<string>? FileOpenRequested;
    public event Action<string>? DirectoryLocateInMapRequested;
    public event Action<ProjectRelationRowViewModel>? RelationClicked;
    public event Action<DependencyEvidence>? EvidenceClicked;
    public event Action<UnresolvedReference>? UnresolvedClicked;
    public event Action? RetryBuildRequested;
    public event Action? CloseRequested;
    public event Action<ProjectTreeRowViewModel>? ScrollToTreeRowRequested;

    public ProjectExplorerDrawerViewModel()
    {
        RebuildSignalFilterOptions();
        RefreshEmptyHeaders();
    }

    public void Clear()
    {
        SetCycle(null, null);
        ResetSignals();
        _treeRoot = new TreeDirNode();
        _edgePages.Clear();
        _edgeId = null;
        IsMapLoading = false;
        SelectedTreeRow = null;
        SelectedEvidenceRow = null;
        SelectedUnresolvedRow = null;
        _allEdgeEvidences = [];
        TreeRows.Clear();
        OutgoingRelations.Clear();
        IncomingRelations.Clear();
        PagedEvidences.Clear();
        UnresolvedItems.Clear();
        SelectedTreePath = null;
        RelationsSubjectTitle = string.Empty;
        RelationsSubjectPath = string.Empty;
        IsProjectLevelRelations = false;
        HasNoRelations = true;
        EvidenceEdgeTitle = string.Empty;
        EvidenceTotalCount = 0;
        EvidencePageIndex = 0;
        EvidencePageSummary = string.Empty;
        HasEvidencePagination = false;
        CanPrevEvidencePage = false;
        CanNextEvidencePage = false;
        _unresolvedSource = [];
        SyntaxErrorUnresolvedCount = 0;
        IsUnresolvedFilterSyntaxOnly = false;
        _coverage = null;
        _rescanned = false;
        IsUnresolvedExpanded = false;
        UnresolvedCount = 0;
        HasPartialCoverage = false;
        PartialCoverageText = string.Empty;
        RefreshEmptyHeaders();
    }

    public void LoadSnapshot(ProjectMapSnapshot snapshot, HashSet<string> expandedDirs, bool preserveSignals = false)
    {
        if (!preserveSignals || snapshot.Signals is null)
        {
            ResetSignals();
        }
        _rescanned = false;
        SetSignalCoverageFromIndex(snapshot.Signals);
        SelectedEvidenceRow = null;
        _expandedDirs = expandedDirs;
        _changedFiles = snapshot.ChangedFiles;
        _reviewedFiles = snapshot.ReviewedFiles;

        BuildDirectoryTreeIndex(snapshot.AllFiles);
        if (_expandedDirs.Count == 0)
        {
            // 首次打开时默认展开首层目录（若首层数量适中）
            if (_treeRoot.SubDirs.Count <= 6)
            {
                foreach (var dir in _treeRoot.SubDirs.Keys)
                {
                    _expandedDirs.Add(dir);
                }
            }
        }

        RebuildVisibleTreeRows();
        LoadUnresolvedAndCoverage(snapshot);

        if (preserveSignals && SignalMode)
        {
            if (_signalViewKind == SignalViewModeKind.NodeSignals && Present is not null)
            {
                ShowSignals(Present(_signalSubject), _signalKindFilter, activateEvidenceTab: false,
                    preserveOffset: true, riskFilter: _signalRiskFilter);
            }
            else if (_signalViewKind == SignalViewModeKind.Chain)
            {
                RebuildSignalTitleText();
                RefreshSignalPage();
            }
        }
    }

    public void LocatePath(string path, bool selectDirectoryInTree = false)
    {
        var norm = ProjectMapGraphBuilder.NormalizeGitPath(path);
        if (string.IsNullOrEmpty(norm))
        {
            return;
        }

        // 展开所有祖先目录
        var segments = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var limit = selectDirectoryInTree ? segments.Length : Math.Max(0, segments.Length - 1);
        var acc = string.Empty;
        for (var i = 0; i < limit; i++)
        {
            acc = string.IsNullOrEmpty(acc) ? segments[i] : $"{acc}/{segments[i]}";
            _expandedDirs.Add(acc);
        }

        SelectedTreePath = norm;
        RebuildVisibleTreeRows();

        if (SelectedTreeRow is { } row)
        {
            ScrollToTreeRowRequested?.Invoke(row);
        }
    }

    public void ToggleDirectoryExpanded(ProjectTreeRowViewModel row)
    {
        if (!row.IsDirectory) return;
        if (!_expandedDirs.Add(row.Path))
        {
            _expandedDirs.Remove(row.Path);
        }

        RebuildVisibleTreeRows();
    }

    public void ActivateTreeRow(ProjectTreeRowViewModel row)
    {
        SelectedTreeRow = row;

        if (row.IsDirectory)
        {
            ToggleDirectoryExpanded(row);
            DirectoryLocateInMapRequested?.Invoke(row.Path);
        }
        else
        {
            FileOpenRequested?.Invoke(row.Path);
        }
    }

    public void ShowRelations(FileRelationsSummary summary)
    {
        RelationsSubjectTitle = summary.SubjectDisplayName;
        RelationsSubjectPath = string.IsNullOrEmpty(summary.SubjectPath) ? "/" : summary.SubjectPath;
        IsProjectLevelRelations = summary.IsProjectLevelFallback;

        OutgoingRelations.Clear();
        foreach (var entry in summary.Outgoing)
        {
            OutgoingRelations.Add(CreateRelationRow(entry, isOutgoing: true));
        }

        IncomingRelations.Clear();
        foreach (var entry in summary.Incoming)
        {
            IncomingRelations.Add(CreateRelationRow(entry, isOutgoing: false));
        }

        OutgoingHeader = AppLocalization.Format("Drawer_OutgoingHeader", OutgoingRelations.Count);
        IncomingHeader = summary.ReverseScanComplete
            ? AppLocalization.Format("Drawer_IncomingHeader", IncomingRelations.Count)
            : AppLocalization.Format("Drawer_IncomingHeaderDiscovered", IncomingRelations.Count);
        HasNoRelations = OutgoingRelations.Count == 0 && IncomingRelations.Count == 0;
    }

    public void ShowEdgeEvidence(DependencyEdge edge, string sourceName, string targetName, ProjectMapSnapshot snapshot)
    {
        CycleReturnId = null;
        ExitSignalView();
        LastEdge = edge.Id;
        _edgeId = edge.Id;
        EvidenceEdgeTitle = $"{sourceName} → {targetName}";
        _allEdgeEvidences = edge.Evidences;
        EvidenceTotalCount = _allEdgeEvidences.Count;
        EvidencePageIndex = _edgePages.GetValueOrDefault(edge.Id);
        RebuildEvidencePage();
        LoadUnresolvedAndCoverage(snapshot);
    }

    public void ClearEdgeEvidence(ProjectMapSnapshot? snapshot)
    {
        CycleReturnId = null;
        _edgeId = null;
        EvidenceEdgeTitle = string.Empty;
        _allEdgeEvidences = [];
        EvidenceTotalCount = 0;
        EvidencePageIndex = 0;
        RebuildEvidencePage();
        if (snapshot is not null)
        {
            LoadUnresolvedAndCoverage(snapshot);
        }
    }

    public void RequestOpenRelation(ProjectRelationRowViewModel row) => RelationClicked?.Invoke(row);
    public void RequestOpenEvidence(ProjectEvidenceRowViewModel row) => EvidenceClicked?.Invoke(row.Model);
    public void RequestOpenUnresolved(ProjectUnresolvedRowViewModel row) => UnresolvedClicked?.Invoke(row.Model);

    [RelayCommand]
    private void SwitchToDirectoryTab() => ActiveTab = ProjectDrawerTab.Directory;

    [RelayCommand]
    private void SwitchToRelationsTab() => ActiveTab = ProjectDrawerTab.Relations;

    [RelayCommand]
    private void SwitchToEvidenceTab() => ActiveTab = ProjectDrawerTab.Evidence;

    [RelayCommand]
    private void PrevEvidencePage()
    {
        if (EvidencePageIndex <= 0) return;
        EvidencePageIndex--;
        RebuildEvidencePage();
    }

    [RelayCommand]
    private void NextEvidencePage()
    {
        if (!CanNextEvidencePage) return;
        EvidencePageIndex++;
        RebuildEvidencePage();
    }

    [RelayCommand]
    private void RetryBuild() => RetryBuildRequested?.Invoke();

    [RelayCommand]
    private void CloseDrawer() => CloseRequested?.Invoke();

    public void RefreshLocalization()
    {
        RebuildSignalFilterOptions();
        OnPropertyChanged(nameof(RescanLabel));
        RefreshCoverage();
        RebuildUnresolvedRows();
        RefreshCycle();
        OutgoingHeader = AppLocalization.Format("Drawer_OutgoingHeader", OutgoingRelations.Count);
        IncomingHeader = AppLocalization.Format("Drawer_IncomingHeader", IncomingRelations.Count);
        UpdateUnresolvedHeader();
        RebuildEvidencePage();
        RebuildVisibleTreeRows();
        RebuildSignalCoverageText();
        if (SignalMode)
        {
            RebuildSignalTitleText();
            RefreshSignalPage();
        }
    }

    private void RefreshEmptyHeaders()
    {
        OutgoingHeader = AppLocalization.Format("Drawer_OutgoingHeader", 0);
        IncomingHeader = AppLocalization.Format("Drawer_IncomingHeader", 0);
        UnresolvedHeader = AppLocalization.Format("Drawer_UnresolvedHeader", 0);
    }

    private void LoadUnresolvedAndCoverage(ProjectMapSnapshot snapshot)
    {
        SelectedUnresolvedRow = null;
        _coverage = snapshot.Coverage;
        // 仅展示未解析总数与前 200 条代表明细（优先仓内未解析，其次外部）
        _unresolvedSource = snapshot.UnresolvedReferences
            .OrderByDescending(u => u.IsPendingInRepo)
            .ThenByDescending(u => u.Reason == UnresolvedReason.SyntaxErrorPartial)
            .ThenBy(u => u.SourceFile, StringComparer.Ordinal)
            .ThenBy(u => u.LineNumber)
            .Take(UnresolvedLimit)
            .ToArray();

        UnresolvedCount = snapshot.UnresolvedReferences.Count;
        // Count retained matches before the UI cap. The coverage summary separately
        // reports all affected files even when the pipeline omitted their details.
        SyntaxErrorUnresolvedCount = snapshot.UnresolvedReferences.Count(u => u.Reason == UnresolvedReason.SyntaxErrorPartial);
        if (!HasSyntaxErrorUnresolved) IsUnresolvedFilterSyntaxOnly = false;
        UpdateUnresolvedHeader();

        if (UnresolvedCount == 0) IsUnresolvedExpanded = false;
        RebuildUnresolvedRows();
        RefreshCoverage();
    }

    private void RebuildUnresolvedRows()
    {
        OnPropertyChanged(nameof(UnresolvedAllLabel));
        OnPropertyChanged(nameof(UnresolvedSyntaxLabel));
        SelectedUnresolvedRow = null;
        UnresolvedItems.Clear();
        foreach (var item in _unresolvedSource)
        {
            if (IsUnresolvedFilterSyntaxOnly && item.Reason != UnresolvedReason.SyntaxErrorPartial) continue;
            var reasonText = item.Reason switch
            {
                UnresolvedReason.External => AppLocalization.GetString("Unresolved_External"),
                UnresolvedReason.NotFound => AppLocalization.GetString("Unresolved_NotFound"),
                UnresolvedReason.Ambiguous => AppLocalization.GetString("Unresolved_Ambiguous"),
                UnresolvedReason.DynamicOrMacro => AppLocalization.GetString("Unresolved_DynamicOrMacro"),
                UnresolvedReason.ConditionalOrVariable => AppLocalization.GetString("Unresolved_ConditionalOrVariable"),
                UnresolvedReason.ConflictedIndex => AppLocalization.GetString("Unresolved_ConflictedIndex"),
                UnresolvedReason.SyntaxErrorPartial => AppLocalization.GetString("Unresolved_SyntaxErrorPartial"),
                UnresolvedReason.BudgetExceeded => AppLocalization.GetString("Unresolved_BudgetExceeded"),
                _ => item.Reason.ToString()
            };

            var candidatesText = item.Candidates is { Count: > 0 }
                ? string.Join(", ", item.Candidates.Take(4))
                : string.Empty;

            UnresolvedItems.Add(new ProjectUnresolvedRowViewModel(
                item,
                $"{item.SourceFile}:{item.LineNumber}",
                item.RawText,
                reasonText,
                item.Reason == UnresolvedReason.SyntaxErrorPartial ? AppLocalization.GetString("Map_SyntaxDetail") :
                    item.ReferenceKind == DependencyReferenceKind.CSharpUsingCandidate ? AppLocalization.GetString("Map_UsingNote") :
                    item.Detail ?? string.Empty,
                candidatesText,
                !string.IsNullOrEmpty(candidatesText)));
        }
    }

    private void RebuildEvidencePage()
    {
        SelectedEvidenceRow = null;
        SelectedUnresolvedRow = null;
        PagedEvidences.Clear();
        if (_allEdgeEvidences.Count == 0)
        {
            EvidencePageSummary = string.Empty;
            HasEvidencePagination = false;
            CanPrevEvidencePage = false;
            CanNextEvidencePage = false;
            return;
        }

        var totalPages = Math.Max(1, (_allEdgeEvidences.Count + EvidencePageSize - 1) / EvidencePageSize);
        EvidencePageIndex = Math.Clamp(EvidencePageIndex, 0, totalPages - 1);
        if (_edgeId is not null)
        {
            if (EvidencePageIndex == 0) _edgePages.Remove(_edgeId);
            else _edgePages[_edgeId] = EvidencePageIndex;
        }
        var skip = EvidencePageIndex * EvidencePageSize;
        var pageItems = _allEdgeEvidences.Skip(skip).Take(EvidencePageSize);

        foreach (var ev in pageItems)
        {
            var sideBadge = ev.Side == DiffSide.Left
                ? AppLocalization.GetString("Map_SideOld")
                : AppLocalization.GetString("Map_SideNew");
            var diffBadge = ev.DiffKind switch
            {
                DependencyDiffKind.Added => "+",
                DependencyDiffKind.Removed => "-",
                _ => string.Empty
            };
            var condText = ev.IsConditional
                ? (string.IsNullOrWhiteSpace(ev.ConditionExpression)
                    ? AppLocalization.GetString("Map_ConditionalTag")
                    : ev.ConditionExpression)
                : ev.IsTypeOnly ? "type-only" : string.Empty;
            var candDirs = ev.CandidateDirectories is { Count: > 0 }
                ? AppLocalization.Format("Drawer_CandidateDirs", string.Join(", ", ev.CandidateDirectories.Take(4)))
                : string.Empty;
            var kindBadge = FormatEvidenceKindBadge(ev);

            PagedEvidences.Add(new ProjectEvidenceRowViewModel(
                ev,
                ev.SourceFile,
                ev.LineNumber,
                $"L{ev.LineNumber}",
                ev.RawText,
                sideBadge,
                diffBadge,
                condText,
                candDirs,
                !string.IsNullOrEmpty(condText),
                !string.IsNullOrEmpty(candDirs),
                kindBadge,
                !string.IsNullOrEmpty(kindBadge)));
        }

        var from = skip + 1;
        var to = Math.Min(skip + EvidencePageSize, _allEdgeEvidences.Count);
        EvidencePageSummary = AppLocalization.Format("Drawer_EvidencePageSummary", from, to, _allEdgeEvidences.Count);
        HasEvidencePagination = totalPages > 1;
        CanPrevEvidencePage = EvidencePageIndex > 0;
        CanNextEvidencePage = EvidencePageIndex + 1 < totalPages;
    }

    private static string FormatEvidenceKindBadge(DependencyEvidence ev) => ev.Kind switch
    {
        DependencyReferenceKind.CppModuleImport => ev.IsReExport
            ? AppLocalization.GetString("Map_KindCppModuleReExport")
            : AppLocalization.GetString("Map_KindCppModuleImport"),
        DependencyReferenceKind.CppModulePartitionImport => ev.IsReExport
            ? AppLocalization.GetString("Map_KindCppPartitionReExport")
            : AppLocalization.GetString("Map_KindCppPartitionImport"),
        DependencyReferenceKind.CppHeaderUnitImport => ev.IsReExport
            ? AppLocalization.GetString("Map_KindCppHeaderUnitReExport")
            : AppLocalization.GetString("Map_KindCppHeaderUnit"),
        DependencyReferenceKind.CppModuleImplementationOf => AppLocalization.GetString("Map_KindCppModuleImpl"),
        _ => string.Empty
    };

    private static ProjectRelationRowViewModel CreateRelationRow(FileRelationEntry entry, bool isOutgoing)
    {
        var layerTag = entry.Layer == DependencyLayer.Candidate
            ? AppLocalization.GetString("Map_LayerCandidateShort")
            : entry.IsProjectLevelOnly
                ? AppLocalization.GetString("Drawer_ProjectLevelTag")
                : string.Empty;
        var diffTag = entry.DiffKind switch
        {
            DependencyDiffKind.Added => "+",
            DependencyDiffKind.Removed => "-",
            _ => string.Empty
        };
        var meta = string.Join(" · ", new[] { layerTag, diffTag, $"×{entry.EvidenceCount}" }.Where(s => !string.IsNullOrEmpty(s)));
        var changeBadge = entry.HasChanges
            ? entry.ChangeStatus switch
            {
                FileChangeStatus.Added => "A",
                FileChangeStatus.Deleted => "D",
                FileChangeStatus.Renamed => "R",
                FileChangeStatus.Untracked => "U",
                _ => "M"
            }
            : string.Empty;

        return new ProjectRelationRowViewModel(
            entry,
            entry.TargetDisplayName,
            entry.TargetPath,
            meta,
            changeBadge,
            entry.HasChanges,
            entry.Layer == DependencyLayer.Candidate,
            isOutgoing);
    }

    private void BuildDirectoryTreeIndex(IReadOnlyList<ProjectSnapshotFileEntry> files)
    {
        var root = new TreeDirNode();
        foreach (var entry in files)
        {
            if (entry.IsDeleted) continue;
            var norm = ProjectMapGraphBuilder.NormalizeGitPath(entry.Path);
            if (norm.Length == 0) continue;

            var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var curr = root;
            var acc = string.Empty;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var seg = parts[i];
                acc = string.IsNullOrEmpty(acc) ? seg : $"{acc}/{seg}";
                if (!curr.SubDirs.TryGetValue(seg, out var child))
                {
                    child = new TreeDirNode { Path = acc, Name = seg };
                    curr.SubDirs[seg] = child;
                }

                curr = child;
            }

            curr.Files.Add(norm);
        }

        ComputeDirStats(root);
        _treeRoot = root;
    }

    private (int Total, int Changed, int Reviewed) ComputeDirStats(TreeDirNode dir)
    {
        var total = 0;
        var changed = 0;
        var reviewed = 0;

        foreach (var sub in dir.SubDirs.Values)
        {
            var stats = ComputeDirStats(sub);
            total += stats.Total;
            changed += stats.Changed;
            reviewed += stats.Reviewed;
        }

        foreach (var file in dir.Files)
        {
            total++;
            if (_changedFiles.ContainsKey(file))
            {
                changed++;
                if (_reviewedFiles.TryGetValue(file, out var isRev) && isRev)
                {
                    reviewed++;
                }
            }
        }

        dir.TotalFiles = total;
        dir.ChangedFiles = changed;
        dir.ReviewedFiles = reviewed;
        return (total, changed, reviewed);
    }

    private void RebuildVisibleTreeRows()
    {
        // ListBox clears its selection during Reset. Keep the path until the new rows exist.
        SelectedTreeRow = null;
        TreeRows.Clear();
        AppendChildren(_treeRoot, depth: 0);
        SelectedTreeRow = TreeRows.FirstOrDefault(r => r.Path == SelectedTreePath);
    }

    private void AppendChildren(TreeDirNode dir, int depth)
    {
        foreach (var sub in dir.SubDirs.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var isExpanded = _expandedDirs.Contains(sub.Path);
            var hasChildren = sub.SubDirs.Count > 0 || sub.Files.Count > 0;
            var row = new ProjectTreeRowViewModel(
                sub.Path,
                sub.Name,
                depth,
                isDirectory: true,
                isExpanded,
                hasChildren,
                sub.TotalFiles,
                sub.ChangedFiles,
                sub.ReviewedFiles,
                sub.ChangedFiles > 0 ? FileChangeStatus.Modified : FileChangeStatus.Unchanged,
                isReviewed: sub.ChangedFiles > 0 && sub.ReviewedFiles >= sub.ChangedFiles)
            {
                Presentation = Present?.Invoke(new(ProjectMapNodeKind.Directory,sub.Path)),
                IsSelected = string.Equals(SelectedTreePath, sub.Path, StringComparison.Ordinal)
            };
            TreeRows.Add(row);

            if (isExpanded)
            {
                AppendChildren(sub, depth + 1);
            }
        }

        foreach (var file in dir.Files.OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
        {
            _changedFiles.TryGetValue(file, out var change);
            var isReviewed = _reviewedFiles.TryGetValue(file, out var rev) && rev;
            var row = new ProjectTreeRowViewModel(
                file,
                Path.GetFileName(file),
                depth,
                isDirectory: false,
                isExpanded: false,
                hasChildren: false,
                fileCount: 1,
                changedCount: change is not null ? 1 : 0,
                reviewedCount: isReviewed ? 1 : 0,
                changeStatus: change?.Status ?? FileChangeStatus.Unchanged,
                isReviewed: isReviewed)
            {
                Presentation = Present?.Invoke(new(ProjectMapNodeKind.File,file)),
                IsSelected = string.Equals(SelectedTreePath, file, StringComparison.Ordinal)
            };
            TreeRows.Add(row);
        }
    }

    private const int UnresolvedLimit = 200;
    private readonly Dictionary<string, int> _edgePages = new(StringComparer.Ordinal);
    private string? _edgeId;

    [ObservableProperty]
    private ProjectTreeRowViewModel? _selectedTreeRow;

    [ObservableProperty]
    private ProjectEvidenceRowViewModel? _selectedEvidenceRow;

    [ObservableProperty]
    private ProjectUnresolvedRowViewModel? _selectedUnresolvedRow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEvidenceEmptyHint))]
    [NotifyPropertyChangedFor(nameof(RescanLabel))]
    private bool _isMapLoading;

    public bool ShowEvidenceEmptyHint => !IsMapLoading && EvidenceTotalCount == 0 && EvidenceEdgeTitle.Length == 0;

    partial void OnSelectedTreeRowChanged(ProjectTreeRowViewModel? oldValue, ProjectTreeRowViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is null) return;
        SelectedTreePath = newValue.Path;
        newValue.IsSelected = true;
    }

    partial void OnSelectedEvidenceRowChanged(ProjectEvidenceRowViewModel? value)
    {
        if (value is not null) SelectedUnresolvedRow = null;
    }

    partial void OnSelectedUnresolvedRowChanged(ProjectUnresolvedRowViewModel? value)
    {
        if (value is not null) SelectedEvidenceRow = null;
    }

    private void UpdateUnresolvedHeader() =>
        UnresolvedHeader = UnresolvedCount > UnresolvedLimit
            ? AppLocalization.Format("Drawer_UnresolvedHeaderLimited", UnresolvedCount, UnresolvedLimit)
            : AppLocalization.Format("Drawer_UnresolvedHeader", UnresolvedCount);

    private enum SignalCoverageKind { None, Snapshot, Stale, Error }
    private enum SignalViewModeKind { None, NodeSignals, Chain }

    private SignalCoverageKind _signalCoverageKind;
    private int _signalExcludedCount;
    private bool _signalPartialCoverage;
    private SignalViewModeKind _signalViewKind;
    private SignalSubject _signalSubject;
    private SignalKind _signalKindFilter;
    private RiskKind _signalRiskFilter;
    private SignalRiskCounts _signalRiskCounts;
    private SignalEvidence[] _signalSourceEvidence = [];

    public Func<SignalSubject, SignalPresentation>? Present { get; set; }
    public event Action<SignalEvidence>? SignalJump;
    [ObservableProperty] private string _signalCoverage = "";
    [ObservableProperty] private string _signalTitle = "";
    [ObservableProperty] private string _signalPage = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSignalCategoryFilter))]
    [NotifyPropertyChangedFor(nameof(ShowCycleLink))]
    private bool _signalMode;
    [ObservableProperty] private IReadOnlyList<SignalRow> _signalRows = [];
    private SignalEvidence[] _allSignals = [];
    private int _signalOffset;

    public bool ShowSignalCategoryFilter => SignalMode && _signalViewKind == SignalViewModeKind.NodeSignals;

    private bool _syncingSignalFilter;
    private SignalFilterOption? _selectedSignalFilterOption;
    public IReadOnlyList<SignalFilterOption> SignalFilterOptions { get; private set; } = [];
    public string SelectedSignalFilterTip => SelectedSignalFilterOption?.Tip ?? string.Empty;

    public SignalFilterOption? SelectedSignalFilterOption
    {
        get => _selectedSignalFilterOption;
        set
        {
            if (_syncingSignalFilter || value is null || _signalViewKind != SignalViewModeKind.NodeSignals ||
                !SignalFilterOptions.Contains(value) || (value.Kind == _signalKindFilter && value.Risk == _signalRiskFilter))
                return;

            var leavingSummary = _signalKindFilter == ProjectSignalProjection.SummarySources;
            _signalKindFilter = value.Kind;
            _signalRiskFilter = value.Risk;
            SelectSignalFilter(value);
            ApplyFilteredNodeSignals(preserveOffset: false);
            if (leavingSummary)
            {
                // Avalonia still reads the old selected index while committing the selection.
                // Remove the ninth item only after that operation finishes.
                var previousOptions = SignalFilterOptions;
                Dispatcher.UIThread.Post(() =>
                {
                    if (SignalFilterOptions == previousOptions && _signalKindFilter != ProjectSignalProjection.SummarySources)
                        RebuildSignalFilterOptions();
                });
            }
        }
    }

    public void SetSignalCoverageStale()
    {
        _signalCoverageKind = SignalCoverageKind.Stale;
        RebuildSignalCoverageText();
    }

    public void SetSignalCoverageError()
    {
        _signalCoverageKind = SignalCoverageKind.Error;
        RebuildSignalCoverageText();
    }

    public bool TryGetChainSubject(out SignalSubject subject)
    {
        if (SignalMode && _signalViewKind == SignalViewModeKind.Chain)
        {
            subject = _signalSubject;
            return true;
        }
        subject = default;
        return false;
    }

    private void SetSignalCoverageFromIndex(SignalIndex? index)
    {
        if (index is null)
        {
            _signalCoverageKind = SignalCoverageKind.None;
            _signalExcludedCount = 0;
            _signalPartialCoverage = false;
        }
        else
        {
            _signalCoverageKind = SignalCoverageKind.Snapshot;
            _signalExcludedCount = index.Excluded;
            _signalPartialCoverage = index.Partial;
        }
        RebuildSignalCoverageText();
    }

    private void RebuildSignalCoverageText()
    {
        SignalCoverage = _signalCoverageKind switch
        {
            SignalCoverageKind.Snapshot => AppLocalization.Format("Signal_Excluded", _signalExcludedCount) +
                (_signalPartialCoverage ? " · " + AppLocalization.GetString("Signal_Partial") : ""),
            SignalCoverageKind.Stale => AppLocalization.GetString("Signal_Stale"),
            SignalCoverageKind.Error => AppLocalization.GetString("Signal_Error"),
            _ => ""
        };
    }

    private void RebuildSignalTitleText()
    {
        SignalTitle = _signalViewKind switch
        {
            SignalViewModeKind.NodeSignals => _signalSubject.Path +
                (_signalSubject.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    ? " · " + AppLocalization.GetString("Signal_Missing")
                    : ""),
            SignalViewModeKind.Chain => AppLocalization.GetString(
                _signalSubject.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    ? "Signal_Module" : "Signal_ChainTitle") + " · " + _signalSubject.Path,
            _ => ""
        };
    }

    private void NotifySignalFilterChanged()
    {
        OnPropertyChanged(nameof(ShowCycleLink));
        OnPropertyChanged(nameof(ShowSignalCategoryFilter));
        RebuildSignalFilterOptions();
    }

    private void SelectSignalFilter(SignalFilterOption option)
    {
        _selectedSignalFilterOption = option;
        OnPropertyChanged(nameof(SelectedSignalFilterOption));
        OnPropertyChanged(nameof(SelectedSignalFilterTip));
    }

    private void RebuildSignalFilterOptions()
    {
        static SignalFilterOption Option(SignalKind kind, string key, int? count = null, RiskKind risk = RiskKind.None)
        {
            var label = AppLocalization.GetString(key);
            if (count.HasValue) label = AppLocalization.Format("Signal_FilterCount", label, count.Value);
            var tip = AppLocalization.GetString(key == "Signal_Risk" ? "Signal_RiskAllTip" : key + "Tip");
            return new(kind, risk, label, tip);
        }

        List<SignalFilterOption> options =
        [
            Option(SignalKind.All, "Signal_All"),
            Option(SignalKind.Hub, "Signal_Hub"),
            Option(SignalKind.Entry, "Signal_Entry"),
            Option(SignalKind.Complexity, "Signal_Complexity"),
            Option(SignalKind.Risk, "Signal_Risk", _signalRiskCounts.Total),
            Option(SignalKind.Risk, "Signal_RiskConcurrency", _signalRiskCounts.Concurrency, RiskKind.Concurrency),
            Option(SignalKind.Risk, "Signal_RiskResource", _signalRiskCounts.Resource, RiskKind.Resource),
            Option(SignalKind.Risk, "Signal_RiskTransaction", _signalRiskCounts.Transaction, RiskKind.Transaction)
        ];
        if (_signalKindFilter == ProjectSignalProjection.SummarySources)
            options.Add(Option(ProjectSignalProjection.SummarySources, "Signal_Summary"));

        // Replacing ItemsSource can temporarily write a cleared selection back through the binding.
        _syncingSignalFilter = true;
        try
        {
            SignalFilterOptions = options;
            OnPropertyChanged(nameof(SignalFilterOptions));
            SelectSignalFilter(options.Single(o => o.Kind == _signalKindFilter && o.Risk == _signalRiskFilter));
        }
        finally
        {
            _syncingSignalFilter = false;
        }
    }

    private void ExitSignalView()
    {
        SignalMode = false;
        _signalViewKind = SignalViewModeKind.None;
        _signalKindFilter = SignalKind.All;
        _signalRiskFilter = RiskKind.None;
        _signalRiskCounts = default;
        NotifySignalFilterChanged();
    }

    private void ResetSignals()
    {
        _signalCoverageKind = SignalCoverageKind.None;
        _signalExcludedCount = 0;
        _signalPartialCoverage = false;
        _signalSourceEvidence = [];
        LastEdge = null;
        SignalRows = [];
        _allSignals = [];
        _signalOffset = 0;
        RefreshSignalPage();
        ExitSignalView();
        SignalTitle = SignalCoverage = "";
    }

    public void ShowSignals(SignalPresentation p, SignalKind kind, bool activateEvidenceTab = true,
        bool preserveOffset = false, RiskKind riskFilter = RiskKind.None)
    {
        _signalViewKind = SignalViewModeKind.NodeSignals;
        _signalSubject = p.Subject;
        _signalSourceEvidence = p.Signals.Evidence.ToArray();
        _signalRiskCounts = SignalEvidenceFilter.CountRisks(_signalSourceEvidence);
        _signalRiskFilter = kind == SignalKind.Risk ? riskFilter : RiskKind.None;
        _signalKindFilter = kind == SignalKind.Summary ? ProjectSignalProjection.SummarySources : kind;
        ApplyFilteredNodeSignals(preserveOffset);
        RebuildSignalTitleText();
        NotifySignalFilterChanged();
        SignalMode = true;
        if (activateEvidenceTab)
        {
            ActiveTab = ProjectDrawerTab.Evidence;
        }
    }

    private void ApplyFilteredNodeSignals(bool preserveOffset)
    {
        _allSignals = SignalEvidenceFilter.Filter(_signalSourceEvidence, _signalKindFilter, _signalRiskFilter);
        if (preserveOffset && _allSignals.Length > 0)
        {
            var maxOffset = ((_allSignals.Length - 1) / EvidencePageSize) * EvidencePageSize;
            _signalOffset = Math.Clamp(_signalOffset, 0, maxOffset);
        }
        else
        {
            _signalOffset = 0;
        }
        RefreshSignalPage();
    }

    private void RefreshSignalPage()
    {
        PreviousSignalCommand.NotifyCanExecuteChanged();
        NextSignalCommand.NotifyCanExecuteChanged();
        SignalRows = _allSignals.Skip(_signalOffset).Take(EvidencePageSize)
            .Select(e => new SignalRow(SignalPresentation.Describe(e), new RelayCommand(() => SignalJump?.Invoke(e), () => e.Line > 0))).ToArray();
        SignalPage = _allSignals.Length == 0 ? AppLocalization.GetString("Signal_Empty") :
            $"{_signalOffset+1}–{_signalOffset+SignalRows.Count} / {_allSignals.Length}";
    }

    public bool CanPreviousSignal => _signalOffset > 0;
    public bool CanNextSignal => _signalOffset + EvidencePageSize < _allSignals.Length;
    [RelayCommand(CanExecute = nameof(CanPreviousSignal))] private void PreviousSignal() { _signalOffset = Math.Max(0,_signalOffset-EvidencePageSize); RefreshSignalPage(); }
    [RelayCommand(CanExecute = nameof(CanNextSignal))] private void NextSignal() { if (_signalOffset+EvidencePageSize < _allSignals.Length) _signalOffset += EvidencePageSize; RefreshSignalPage(); }
    [ObservableProperty] private string? _lastEdge;
    public Action<string>? RestoreEdge { get; set; }
    [RelayCommand] private void ReturnEdge()
    {
        if (LastEdge != null) RestoreEdge?.Invoke(LastEdge);
    }


    public Action? ShowSelected { get; set; }
    public void ShowCurrentSignals() => ShowSelected?.Invoke();

    public void ShowChain(SignalSubject subject, IReadOnlyList<SignalEvidence> rows, bool activateEvidenceTab = true, bool preserveOffset = false)
    {
        _signalViewKind = SignalViewModeKind.Chain;
        _signalRiskFilter = RiskKind.None;
        _signalRiskCounts = default;
        _signalSubject = subject;
        _signalKindFilter = SignalKind.All;
        _signalSourceEvidence = rows.ToArray();
        _allSignals = _signalSourceEvidence;
        _signalOffset = preserveOffset ? Math.Min(_signalOffset, Math.Max(0, rows.Count - 1) / EvidencePageSize * EvidencePageSize) : 0;
        RebuildSignalTitleText();
        NotifySignalFilterChanged();
        RefreshSignalPage();
        SignalMode = true;
        if (activateEvidenceTab)
        {
            ActiveTab = ProjectDrawerTab.Evidence;
        }
    }

    private const int MemberPageSize = 8;
    private const int CycleEdgePageSize = 12;
    private ProjectMapCycleDetails? _cycle;
    private ProjectMapNode? _origin;
    private IReadOnlyList<DependencyEdge> _cyclePath = [];
    private DependencyEdge[] _cycleEdges = [];
    private int _memberOffset, _edgeOffset;
    public event Action<ProjectMapCycleDetails, string>? CycleMemberRequested;
    public event Action<ProjectMapCycleDetails, string, string>? CycleEdgeRequested;
    [ObservableProperty] private string? _cycleReturnId;
    [ObservableProperty] private string _cyclePathText = "";
    [ObservableProperty] private string _memberTitle = "";
    [ObservableProperty] private string _cycleEdgeTitle = "";
    [ObservableProperty] private IReadOnlyList<CycleRow> _cycleMembers = [];
    [ObservableProperty] private IReadOnlyList<CycleRow> _cycleDependencies = [];
    public bool PageMembers => HasPreviousMembers || HasNextMembers;
    public bool PageCycleEdges => HasPreviousEdges || HasNextEdges;
    public bool HasCycle => _origin != null;
    public bool ShowCycleLink => ShowSignalCategoryFilter && _origin is { } node &&
        _signalSubject == new SignalSubject(node.Kind, node.Path);

    public void SetCycle(ProjectMapCycleDetails? index, ProjectMapNode? node)
    {
        CycleReturnId = null;
        _origin = node != null && index?.IsInCycle(node.Id) == true ? node : null;
        _cycle = _origin == null ? null : index;
        _memberOffset = _edgeOffset = 0;
        _cyclePath = _cycle?.ShortestCycle(_origin!.Id) ?? [];
        _cycleEdges = _cycle == null ? [] : _cyclePath.Concat(_cycle.Edges(_origin!.Id))
            .DistinctBy(e => e.Id, StringComparer.Ordinal).ToArray();
        OnPropertyChanged(nameof(HasCycle));
        OnPropertyChanged(nameof(ShowCycleLink));
        RefreshCycle();
    }

    private void RefreshCycle()
    {
        if (_cycle is not { } index || _origin is not { } origin)
        {
            CycleMembers = CycleDependencies = [];
            CyclePathText = MemberTitle = CycleEdgeTitle = "";
            return;
        }
        var members = index.Members(origin.Id);
        var path = _cyclePath.Take(8).Select(e => index.Label(e.TargetNodeId)).Prepend(index.Label(origin.Id));
        CyclePathText = AppLocalization.Format("Drawer_CyclePath", _cyclePath.Count) + "\n" +
            string.Join(" → ", path) + (_cyclePath.Count > 8 ? " → …" : "");
        MemberTitle = AppLocalization.Format("Drawer_CycleMembers", members.Count);
        CycleEdgeTitle = AppLocalization.Format("Drawer_CycleEdges", _cycleEdges.Length);
        CycleMembers = members.Skip(_memberOffset).Take(MemberPageSize).Select(n =>
            new CycleRow(index.Label(n.Id), new RelayCommand(() => CycleMemberRequested?.Invoke(index, n.Id)))).ToArray();
        CycleDependencies = _cycleEdges.Skip(_edgeOffset).Take(CycleEdgePageSize).Select(e =>
            new CycleRow($"{index.Label(e.SourceNodeId)} → {index.Label(e.TargetNodeId)} ×{e.EvidenceCount}",
                new RelayCommand(() => CycleEdgeRequested?.Invoke(index, origin.Id, e.Id)))).ToArray();
        OnPropertyChanged(nameof(PageMembers));
        OnPropertyChanged(nameof(PageCycleEdges));
        PreviousMembersCommand.NotifyCanExecuteChanged();
        NextMembersCommand.NotifyCanExecuteChanged();
        PreviousCycleEdgesCommand.NotifyCanExecuteChanged();
        NextCycleEdgesCommand.NotifyCanExecuteChanged();
    }

    private bool HasPreviousMembers => _memberOffset > 0;
    private bool HasNextMembers => _cycle != null && _memberOffset + MemberPageSize < _cycle.Members(_origin!.Id).Count;
    private bool HasPreviousEdges => _edgeOffset > 0;
    private bool HasNextEdges => _edgeOffset + CycleEdgePageSize < _cycleEdges.Length;

    [RelayCommand(CanExecute = nameof(HasPreviousMembers))]
    private void PreviousMembers() { _memberOffset -= MemberPageSize; RefreshCycle(); }
    [RelayCommand(CanExecute = nameof(HasNextMembers))]
    private void NextMembers() { _memberOffset += MemberPageSize; RefreshCycle(); }
    [RelayCommand(CanExecute = nameof(HasPreviousEdges))]
    private void PreviousCycleEdges() { _edgeOffset -= CycleEdgePageSize; RefreshCycle(); }
    [RelayCommand(CanExecute = nameof(HasNextEdges))]
    private void NextCycleEdges() { _edgeOffset += CycleEdgePageSize; RefreshCycle(); }

    public event Action<string>? CycleReturnRequested;
    [RelayCommand]
    private void ReturnCycle()
    {
        if (CycleReturnId is { } id) CycleReturnRequested?.Invoke(id);
    }

    private MapCoverageReport? _coverage;
    private bool _rescanned;
    public string RescanLabel => AppLocalization.GetString(IsMapLoading ? "Map_Scanning" : "Map_Rescan");
    public bool HasUnresolved => UnresolvedCount > 0;
    [ObservableProperty] private bool _isUnresolvedExpanded;
    public event Action? ScrollToUnresolvedRequested;

    private UnresolvedReference[] _unresolvedSource = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyntaxErrorUnresolved))]
    [NotifyPropertyChangedFor(nameof(ShowUnresolvedFilterBar))]
    private int _syntaxErrorUnresolvedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnresolvedFilterAll))]
    private bool _isUnresolvedFilterSyntaxOnly;

    public bool HasSyntaxErrorUnresolved => SyntaxErrorUnresolvedCount > 0;
    public bool ShowUnresolvedFilterBar => HasSyntaxErrorUnresolved;
    public bool IsUnresolvedFilterAll => !IsUnresolvedFilterSyntaxOnly;
    public string UnresolvedAllLabel => AppLocalization.Format("Drawer_UnresolvedAll", UnresolvedCount);
    public string UnresolvedSyntaxLabel => AppLocalization.Format("Drawer_UnresolvedSyntax", SyntaxErrorUnresolvedCount);

    [RelayCommand] private void FilterUnresolvedAll() => SetUnresolvedFilter(false);
    [RelayCommand] private void FilterUnresolvedSyntaxOnly() => SetUnresolvedFilter(true);

    private void SetUnresolvedFilter(bool syntaxOnly)
    {
        var next = syntaxOnly && HasSyntaxErrorUnresolved;
        if (IsUnresolvedFilterSyntaxOnly == next) return;
        IsUnresolvedFilterSyntaxOnly = next;
        RebuildUnresolvedRows();
    }

    [RelayCommand]
    private void ShowUnresolved() => ShowUnresolved(preferSyntaxOnly: true);

    public void ShowUnresolved(bool preferSyntaxOnly)
    {
        if (!HasUnresolved) return;
        SetUnresolvedFilter(preferSyntaxOnly);
        ExitSignalView();
        ActiveTab = ProjectDrawerTab.Evidence;
        IsUnresolvedExpanded = true;
        ScrollToUnresolvedRequested?.Invoke();
    }

    public void ReportRescan()
    {
        _rescanned = true;
        RefreshCoverage();
    }

    private void RefreshCoverage()
    {
        HasPartialCoverage = _coverage?.Status == ProjectMapBuildStatus.Partial;
        PartialCoverageText = _coverage is null || (!_rescanned && _coverage.Status == ProjectMapBuildStatus.Complete)
            ? string.Empty : MapCoverageSummary.Format(_coverage, _rescanned);
    }
}

public sealed record CycleRow(string Label, IRelayCommand Open);

public sealed class SignalFilterOption(SignalKind kind, RiskKind risk, string label, string tip)
{
    public SignalKind Kind { get; } = kind;
    public RiskKind Risk { get; } = risk;
    public string Label { get; } = label;
    public string Tip { get; } = tip;
    public bool IsSubItem => Risk != RiskKind.None;
}
