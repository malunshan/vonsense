namespace VonSense.Core.Models;

public enum FileChangeStatus
{
    Added,
    Modified,
    Deleted,
    Renamed,
    Copied,
    Untracked,
    Submodule,
    Unchanged,
    Conflicted
}

public enum DiffLineKind
{
    Context,
    Added,
    Deleted
}

public enum DiffSide
{
    Left,
    Right
}

public sealed record InlineWordSpan(int Start, int Length);

public sealed record FileChangeItem(
    string Path,
    string? OldPath,
    FileChangeStatus Status,
    bool IsStaged,
    int Additions = 0,
    int Deletions = 0)
{
    public string DisplayName => System.IO.Path.GetFileName(Path);

    public string DirectoryPath
    {
        get
        {
            var dir = System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/');
            return string.IsNullOrEmpty(dir) ? string.Empty : dir;
        }
    }

    public string StatusBadge => Status switch
    {
        FileChangeStatus.Added => "A",
        FileChangeStatus.Modified => "M",
        FileChangeStatus.Deleted => "D",
        FileChangeStatus.Renamed => "R",
        FileChangeStatus.Copied => "C",
        FileChangeStatus.Untracked => "U",
        FileChangeStatus.Submodule => "S",
        FileChangeStatus.Conflicted => "!",
        _ => "?"
    };
}

public sealed record DiffLine(
    DiffLineKind Kind,
    int? OldLineNumber,
    int? NewLineNumber,
    string Text,
    bool NoNewlineAtEndOfFile,
    IReadOnlyList<InlineWordSpan> WordHighlights,
    bool HasCarriageReturn = false);

public sealed record DiffHunk(
    int Index,
    int OldStart,
    int OldCount,
    int NewStart,
    int NewCount,
    string Header,
    IReadOnlyList<DiffLine> Lines);

public sealed record FileDiff(
    string FilePath,
    string? OldFilePath,
    FileChangeStatus Status,
    bool IsBinary,
    bool IsStaged,
    IReadOnlyList<DiffHunk> Hunks,
    IReadOnlyList<string> RawFileHeaders);

public sealed record FilePreview(
    FileDiff Diff, string SourceContent, IReadOnlyList<string> OldLines, IReadOnlyList<string> NewLines,
    DeferredDiffContext? DeferredContext = null);

// 未忽略空白时，折叠区两侧内容相同。用旧版行号从补丁绑定的 Git 对象中取回。
public sealed record DeferredDiffContext(
    int OldLineCount, int NewLineCount, Func<int, int, CancellationToken, Task<string[]>> ReadOldLinesAsync)
{
    public IReadOnlyList<string> SyntaxPrefix { get; init; } = [];
}

public sealed record TextSearchMatch(
    string FilePath,
    int LineNumber,
    string LineText);
