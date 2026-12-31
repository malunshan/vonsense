using VonSense.Core.Models;

namespace VonSense.Core.Interfaces;

public interface IAppStorage
{
    Task InitializeAsync(CancellationToken ct = default);

    Task<IReadOnlyList<RecentRepoItem>> GetRecentReposAsync(CancellationToken ct = default);

    Task UpsertRecentRepoAsync(string path, string? displayName = null, CancellationToken ct = default);

    Task RemoveRecentRepoAsync(string path, CancellationToken ct = default);

    Task<AppSettings> GetSettingsAsync(CancellationToken ct = default);

    Task SaveSettingsAsync(AppSettings settings, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, bool>> GetFileReviewStatesAsync(
        string repoPath,
        string targetKey,
        CancellationToken ct = default);

    Task SetFileReviewedAsync(
        string repoPath,
        string targetKey,
        string filePath,
        bool isReviewed,
        CancellationToken ct = default);

    Task<IReadOnlyList<ReviewComment>> GetReviewCommentsAsync(
        string repoPath,
        string targetKey,
        string? filePath = null,
        CancellationToken ct = default);

    Task UpsertReviewCommentAsync(ReviewComment comment, CancellationToken ct = default);

    Task DeleteReviewCommentAsync(string commentId, CancellationToken ct = default);

    Task<WindowBoundsState?> GetWindowBoundsAsync(CancellationToken ct = default);

    Task SaveWindowBoundsAsync(WindowBoundsState bounds, CancellationToken ct = default);

    Task<IReadOnlyList<ProjectMark>> GetProjectMarksAsync(string repoPath, CancellationToken ct = default);
    Task<ProjectMark?> UpdateProjectMarkAsync(string repoPath, SignalSubject subject, ProjectMarkAction action, CancellationToken ct = default);

    Task<double> GetProjectDrawerWidthAsync(CancellationToken ct = default);
    Task SaveProjectDrawerWidthAsync(double width, CancellationToken ct = default);
}
