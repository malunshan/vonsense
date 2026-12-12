namespace VonSense.Core.Models;

public sealed record BlameLine(
    int LineNumber,
    string CommitSha,
    string ShortSha,
    string Author,
    DateTimeOffset AuthorTime,
    string Summary,
    string OriginalFilePath,
    int OriginalLineNumber,
    string Content,
    int RecencyBucket,
    bool IsUncommitted,
    string? PreviousCommitSha = null,
    string? PreviousFilePath = null);

public sealed record BlameDocument(
    string RepoPath,
    string Revision,
    string FilePath,
    IReadOnlyList<BlameLine> Lines);

public sealed record BlameTrailEntry(
    string Revision,
    string FilePath,
    int FocusLine,
    string DisplayLabel);
