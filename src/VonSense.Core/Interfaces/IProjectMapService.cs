using VonSense.Core.Models;

namespace VonSense.Core.Interfaces;

public sealed record ProjectMapBuildRequest(
    string RepoPath,
    ReviewTarget Target,
    long WorkingTreeGeneration = 0,
    string? FocusDirectory = null,
    IReadOnlyList<FileChangeItem>? ChangedFiles = null,
    IReadOnlyDictionary<string, bool>? ReviewedFiles = null,
    bool ForceRebuild = false,
    bool IncludeAllSignals = false);

public interface IProjectMapService : IDisposable
{
    ProjectMapSnapshot? ActiveSnapshot { get; }

    Task<ProjectMapSnapshot> BuildSnapshotAsync(
        ProjectMapBuildRequest request,
        CancellationToken ct = default);

    void InvalidateWorkingTree(string repoPath);

    void ReleaseRepository(string repoPath);

    void ClearActiveSnapshot();
}
