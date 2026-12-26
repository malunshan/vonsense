namespace VonSense.Core.Models;

public sealed record GitCommit(
    string Sha,
    string ShortSha,
    IReadOnlyList<string> Parents,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthorDate,
    string Subject,
    string Body,
    IReadOnlyList<string> Decorations,
    int GraphColumn = 0,
    IReadOnlyList<int>? ActiveColumns = null);

public sealed record GitBranch(
    string Name,
    bool IsCurrent,
    bool IsRemote,
    string TipSha);

public sealed record WorkingTreeStatus(
    string CurrentBranch,
    string? UpstreamBranch,
    int Ahead,
    int Behind,
    IReadOnlyList<FileChangeItem> Staged,
    IReadOnlyList<FileChangeItem> Unstaged,
    IReadOnlyList<FileChangeItem> Untracked);

public sealed record GitStash(
    int Index,
    string RefName,
    string BranchName,
    string Message,
    DateTimeOffset CreatedAt,
    string Sha);

public sealed record SubmoduleDiffSummary(
    string Path,
    string? OldSha,
    string? NewSha,
    bool IsDirty,
    string SummaryText,
    IReadOnlyList<string>? Commits = null,
    bool IsInitialized = true)
{
    public string GetLocalizedSummaryText() =>
        Localization.AppLocalization.FormatSubmoduleSummary(OldSha, NewSha, IsDirty, IsInitialized);
}
