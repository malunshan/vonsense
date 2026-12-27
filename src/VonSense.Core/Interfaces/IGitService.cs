using VonSense.Core.Models;

namespace VonSense.Core.Interfaces;

public interface IGitService
{
    void SetCustomGitPath(string? gitPath);

    Task<bool> IsGitRepositoryAsync(string path, CancellationToken ct = default);

    Task<string?> GetRepositoryRootAsync(string path, CancellationToken ct = default);

    Task<WorkingTreeStatus> GetWorkingTreeStatusAsync(string repoPath, CancellationToken ct = default);

    Task<IReadOnlyList<GitCommit>> GetLogAsync(
        string repoPath,
        int skip = 0,
        int take = 200,
        string? searchQuery = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<FileChangeItem>> GetCommitFilesAsync(
        string repoPath,
        string sha,
        CancellationToken ct = default);

    Task<FileDiff> GetFileDiffAsync(
        string repoPath,
        ReviewTarget target,
        FileChangeItem file,
        bool ignoreWhitespace = false,
        CancellationToken ct = default);

    // 仅无批注的 Diff 允许延迟加载。返回 DeferredContext 时预览不持有完整的 OldLines/NewLines。
    Task<FilePreview> GetFilePreviewAsync(
        string repoPath,
        ReviewTarget target,
        FileChangeItem file,
        bool ignoreWhitespace = false,
        DiffSide? sourceSide = null,
        CancellationToken ct = default,
        bool allowDeferredContext = false);

    Task<string> GetFileContentAsync(
        string repoPath,
        ReviewTarget target,
        string filePath,
        DiffSide side = DiffSide.Right,
        CancellationToken ct = default);

    Task<BlameDocument> GetBlameAsync(
        string repoPath,
        string? revision,
        string filePath,
        CancellationToken ct = default);

    Task StageFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default);

    Task UnstageFileAsync(string repoPath, string filePath, CancellationToken ct = default);

    Task DiscardFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default);

    Task StageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default);

    Task UnstageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default);

    Task DiscardHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default);

    Task CommitAsync(string repoPath, string message, bool amend = false, CancellationToken ct = default);

    Task<IReadOnlyList<string>> ListRepositoryFilesAsync(
        string repoPath,
        string? revision = null,
        CancellationToken ct = default,
        bool indexOnly = false);

    Task<IReadOnlyList<TextSearchMatch>> SearchTextAsync(
        string repoPath,
        string query,
        string? revision = null,
        int maxResults = 100,
        CancellationToken ct = default,
        bool indexOnly = false);

    Task<IReadOnlyList<FileChangeItem>> GetTargetFilesAsync(
        string repoPath,
        ReviewTarget target,
        CancellationToken ct = default);

    Task<IReadOnlyList<GitBranch>> GetBranchesAsync(
        string repoPath,
        CancellationToken ct = default);

    Task SwitchBranchAsync(
        string repoPath,
        string branchName,
        CancellationToken ct = default);

    Task<IReadOnlyList<GitStash>> GetStashesAsync(
        string repoPath,
        CancellationToken ct = default);

    Task CreateStashAsync(
        string repoPath,
        string? message = null,
        bool includeUntracked = true,
        CancellationToken ct = default);

    Task ApplyStashAsync(
        string repoPath,
        GitStash stash,
        CancellationToken ct = default);

    Task PopStashAsync(
        string repoPath,
        GitStash stash,
        CancellationToken ct = default);

    Task DropStashAsync(
        string repoPath,
        GitStash stash,
        CancellationToken ct = default);

    Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(
        string repoPath, FileDiff diff, CancellationToken ct = default);

    Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(
        string repoPath,
        ReviewTarget target,
        FileChangeItem file,
        CancellationToken ct = default);

    Task<ReviewTarget> GetLookupTargetAsync(string repoPath, ReviewTarget target, DiffSide side, CancellationToken ct = default);

    Task<ProjectMapSnapshotKey?> ResolveProjectMapSnapshotKeyAsync(
        string repoPath,
        ReviewTarget target,
        long workingTreeGeneration = 0,
        CancellationToken ct = default);

    Task<ProjectSnapshotFileListResult> ListSnapshotFilesAsync(
        string repoPath,
        ProjectMapSnapshotSideKind sideKind,
        string? revision,
        int maxEntries = 50_000,
        long maxBytes = 8 * 1024 * 1024,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, byte[]>> ReadBlobsBatchAsync(
        string repoPath,
        IReadOnlyList<string> objectIds,
        int maxFileBytes = 512 * 1024,
        long maxTotalBytes = 64 * 1024 * 1024,
        CancellationToken ct = default);
}
