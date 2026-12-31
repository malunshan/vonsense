namespace VonSense.Core.Models;

public enum ProjectMapSnapshotSideKind
{
    Empty,
    Commit,
    Index,
    WorkingDisk
}

public sealed record ProjectMapSnapshotKey(
    string RepoPath,
    string TargetKey,
    ProjectMapSnapshotSideKind BaseKind,
    string? BaseRevision,
    ProjectMapSnapshotSideKind HeadKind,
    string? HeadRevision,
    long WorkingTreeGeneration = 0)
{
    public string CacheKey =>
        $"{RepoPath}|{TargetKey}|{BaseKind}:{BaseRevision ?? string.Empty}|{HeadKind}:{HeadRevision ?? string.Empty}|{WorkingTreeGeneration}";
}

public enum ProjectSnapshotListStatus
{
    Success,
    EmptyRepository,
    Truncated,
    Failed
}

public sealed record ProjectSnapshotFileEntry(
    string Path,
    string? BlobId,
    bool IsConflicted = false,
    bool IsDeleted = false,
    bool IsUntracked = false,
    long? SizeBytes = null);

public sealed record ProjectSnapshotFileListResult(
    ProjectSnapshotListStatus Status,
    IReadOnlyList<ProjectSnapshotFileEntry> Files,
    IReadOnlyList<string> ConflictedPaths,
    long TotalBytesRead = 0,
    string? ErrorMessage = null);

public enum ProjectMapNodeKind
{
    Module,
    Directory,
    File
}

public sealed record ProjectMapNode(
    string Id,
    string Path,
    string DisplayName,
    ProjectMapNodeKind Kind,
    int FileCount,
    string PrimaryLanguage,
    int ChangedFileCount,
    int ReviewedFileCount,
    FileChangeStatus ChangeStatus,
    bool IsDirectUpstreamCandidate = false,
    bool IsDirectDownstreamNeighbor = false,
    string? ManifestPath = null,
    IReadOnlyList<string>? ChildPaths = null)
{
    public bool HasChanges => ChangedFileCount > 0;
}

public enum DependencyLayer
{
    Verified,
    Candidate
}

public enum DependencyDiffKind
{
    Unchanged,
    Added,
    Removed
}

public enum DependencyReferenceKind
{
    ProjectReference,
    PackageFile,
    PackageWorkspace,
    CppInclude,
    JsTsImport,
    JsTsExportFrom,
    JsTsRequire,
    CSharpUsingCandidate,
    CppModuleImport,
    CppModulePartitionImport,
    CppHeaderUnitImport,
    CppModuleImplementationOf
}

public enum UnresolvedReason
{
    External,
    NotFound,
    Ambiguous,
    DynamicOrMacro,
    ConditionalOrVariable,
    ConflictedIndex,
    SyntaxErrorPartial,
    BudgetExceeded
}

public sealed record DependencyEvidence(
    string SourceFile,
    string? TargetFile,
    string SourceModuleId,
    string TargetModuleId,
    int LineNumber,
    string RawText,
    DiffSide Side,
    DependencyReferenceKind Kind,
    DependencyLayer Layer,
    DependencyDiffKind DiffKind = DependencyDiffKind.Unchanged,
    bool IsConditional = false,
    string? ConditionExpression = null,
    bool IsTypeOnly = false,
    bool IsProjectLevelOnly = false,
    IReadOnlyList<string>? CandidateDirectories = null,
    bool IsReExport = false);

public sealed record DependencyEdge(
    string Id,
    string SourceNodeId,
    string TargetNodeId,
    DependencyLayer Layer,
    DependencyDiffKind DiffKind,
    int EvidenceCount,
    int AddedCount,
    int RemovedCount,
    bool HasConditionalEvidence,
    IReadOnlyList<DependencyEvidence> Evidences);

public sealed record UnresolvedReference(
    string SourceFile,
    int LineNumber,
    string RawText,
    UnresolvedReason Reason,
    string? Detail = null,
    IReadOnlyList<string>? Candidates = null,
    DiffSide Side = DiffSide.Right,
    bool IsConditional = false,
    DependencyReferenceKind? ReferenceKind = null)
{
    public bool IsPendingInRepo => Reason != UnresolvedReason.External &&
        !(ReferenceKind == DependencyReferenceKind.CSharpUsingCandidate && Reason == UnresolvedReason.ConditionalOrVariable);
}

public enum ProjectMapBuildStatus
{
    Complete,
    Partial,
    Failed,
    UnsupportedTarget,
    EmptyRepository
}

public sealed record MapCoverageReport(
    ProjectMapBuildStatus Status,
    int ScannedFiles,
    int? TotalFiles,
    int ParsedDistinctContents,
    long TotalBytesRead,
    int CollectedDeclarations,
    bool ComparableDiffAvailable,
    bool ReverseScanComplete,
    IReadOnlyList<string> SkipReasons,
    string? ErrorMessage = null,
    bool HasPendingInRepoUnresolved = false)
{
    public int? EligibleFiles { get; init; }
    public int SyntaxErrorFileCount { get; init; }

    public bool CanShowNoDirectDependenciesMessage =>
        Status == ProjectMapBuildStatus.Complete && !HasPendingInRepoUnresolved;
}

public sealed record FileRelationEntry(
    string TargetPath,
    string TargetDisplayName,
    string TargetModuleId,
    DependencyLayer Layer,
    DependencyDiffKind DiffKind,
    bool IsProjectLevelOnly,
    bool HasChanges,
    FileChangeStatus ChangeStatus,
    int EvidenceCount,
    IReadOnlyList<DependencyEvidence> Evidences);

public sealed record FileRelationsSummary(
    string SubjectPath,
    string SubjectDisplayName,
    string ModuleId,
    bool IsProjectLevelFallback,
    bool ReverseScanComplete,
    IReadOnlyList<FileRelationEntry> Outgoing,
    IReadOnlyList<FileRelationEntry> Incoming);

public sealed record ProjectMapSnapshot(
    ProjectMapSnapshotKey? SnapshotKey,
    ReviewTarget Target,
    MapCoverageReport Coverage,
    IReadOnlyList<ProjectSnapshotFileEntry> AllFiles,
    IReadOnlyList<ProjectSnapshotFileEntry> BaseFiles,
    IReadOnlyDictionary<string, FileChangeItem> ChangedFiles,
    IReadOnlyDictionary<string, bool> ReviewedFiles,
    IReadOnlyList<ProjectMapNode> Modules,
    IReadOnlyDictionary<string, string> FileToModuleId,
    IReadOnlyList<DependencyEdge> Edges,
    IReadOnlyList<DependencyEvidence> FileEvidences,
    IReadOnlyList<UnresolvedReference> UnresolvedReferences,
    long EstimatedMemoryBytes = 0,
    bool HasManifestBoundaries = false,
    SignalIndex? Signals = null)
{
    public bool HasAnyChanges => ChangedFiles.Count > 0;

    public static ProjectMapSnapshot Unsupported(ReviewTarget target) => new(
        SnapshotKey: null,
        Target: target,
        Coverage: new MapCoverageReport(
            ProjectMapBuildStatus.UnsupportedTarget,
            ScannedFiles: 0,
            TotalFiles: 0,
            ParsedDistinctContents: 0,
            TotalBytesRead: 0,
            CollectedDeclarations: 0,
            ComparableDiffAvailable: false,
            ReverseScanComplete: false,
            SkipReasons: []),
        AllFiles: [],
        BaseFiles: [],
        ChangedFiles: new Dictionary<string, FileChangeItem>(StringComparer.Ordinal),
        ReviewedFiles: new Dictionary<string, bool>(StringComparer.Ordinal),
        Modules: [],
        FileToModuleId: new Dictionary<string, string>(StringComparer.Ordinal),
        Edges: [],
        FileEvidences: [],
        UnresolvedReferences: []);

    public static ProjectMapSnapshot EmptyRepo(ProjectMapSnapshotKey? key, ReviewTarget target) => new(
        SnapshotKey: key,
        Target: target,
        Coverage: new MapCoverageReport(
            ProjectMapBuildStatus.EmptyRepository,
            ScannedFiles: 0,
            TotalFiles: 0,
            ParsedDistinctContents: 0,
            TotalBytesRead: 0,
            CollectedDeclarations: 0,
            ComparableDiffAvailable: false,
            ReverseScanComplete: true,
            SkipReasons: []),
        AllFiles: [],
        BaseFiles: [],
        ChangedFiles: new Dictionary<string, FileChangeItem>(StringComparer.Ordinal),
        ReviewedFiles: new Dictionary<string, bool>(StringComparer.Ordinal),
        Modules: [],
        FileToModuleId: new Dictionary<string, string>(StringComparer.Ordinal),
        Edges: [],
        FileEvidences: [],
        UnresolvedReferences: []);

    public static ProjectMapSnapshot Failed(ProjectMapSnapshotKey? key, ReviewTarget target, string errorMessage) => new(
        SnapshotKey: key,
        Target: target,
        Coverage: new MapCoverageReport(
            ProjectMapBuildStatus.Failed,
            ScannedFiles: 0,
            TotalFiles: null,
            ParsedDistinctContents: 0,
            TotalBytesRead: 0,
            CollectedDeclarations: 0,
            ComparableDiffAvailable: false,
            ReverseScanComplete: false,
            SkipReasons: [],
            ErrorMessage: errorMessage),
        AllFiles: [],
        BaseFiles: [],
        ChangedFiles: new Dictionary<string, FileChangeItem>(StringComparer.Ordinal),
        ReviewedFiles: new Dictionary<string, bool>(StringComparer.Ordinal),
        Modules: [],
        FileToModuleId: new Dictionary<string, string>(StringComparer.Ordinal),
        Edges: [],
        FileEvidences: [],
        UnresolvedReferences: []);
}

public sealed record ProjectMapViewFilter(
    string ScopePath = "",
    bool FocusChangedOnly = false,
    bool DiffEdgesOnly = false,
    bool ShowCandidateLayer = false,
    int MaxCanvasNodes = 24,
    int MaxCanvasEdges = 48,
    int HardMaxCanvasNodes = 48,
    int HardMaxCanvasEdges = 96,
    SignalKind SignalFilter = SignalKind.All);

public sealed record ProjectMapViewGraph(
    string ScopePath,
    IReadOnlyList<ProjectMapNode> Nodes,
    IReadOnlyList<DependencyEdge> Edges,
    int TotalNodesBeforeLimit,
    int TotalEdgesBeforeLimit,
    bool WasCollapsedToLimit,
    bool ExceedsHardCanvasLimit,
    bool CanExpandToHardLimit);

public sealed record ProjectMapLayoutNode(
    ProjectMapNode Node,
    double X,
    double Y,
    double Width,
    double Height,
    int LayerIndex,
    int SccId,
    bool IsInCycle);

public sealed record ProjectMapLayoutEdge(
    DependencyEdge Edge,
    double StartX,
    double StartY,
    double Control1X,
    double Control1Y,
    double Control2X,
    double Control2Y,
    double EndX,
    double EndY,
    bool IsBackEdge);

public sealed record ProjectMapLayoutResult(
    IReadOnlyList<ProjectMapLayoutNode> Nodes,
    IReadOnlyList<ProjectMapLayoutEdge> Edges,
    double ContentWidth,
    double ContentHeight,
    int CycleCount);
