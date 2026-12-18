using System.Text;
using System.Text.RegularExpressions;
using DiffPlex;
using VonSense.Core.Models;

namespace VonSense.Git.Parsers;

public static partial class GitDiffParser
{
    private static readonly Differ CharDiffer = new();

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@(.*)$")]
    private static partial Regex HunkHeaderRegex();

    public static FileDiff ParseSingleFile(string rawDiff, FileChangeItem file, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(rawDiff))
        {
            return new FileDiff(file.Path, file.OldPath, file.Status, false, file.IsStaged, [], []);
        }

        var rawLines = rawDiff.Split('\n');
        // 去掉由末尾换行产生的最后一个空串
        var lineCount = rawLines.Length;
        if (lineCount > 0 && rawLines[lineCount - 1].Length == 0)
        {
            lineCount--;
        }

        var headers = new List<string>();
        var hunks = new List<DiffHunk>();
        var isBinary = false;

        var inHunk = false;
        var currentHunkIndex = 0;
        var currentOldStart = 0;
        var currentOldCount = 0;
        var currentNewStart = 0;
        var currentNewCount = 0;
        var currentHunkHeader = string.Empty;
        var oldCursor = 0;
        var newCursor = 0;
        List<DiffLine>? currentLines = null;

        void FlushHunk()
        {
            if (currentLines is null)
            {
                return;
            }

            ApplyInlineWordHighlights(currentLines, ct);
            hunks.Add(new DiffHunk(
                currentHunkIndex++,
                currentOldStart,
                currentOldCount,
                currentNewStart,
                currentNewCount,
                currentHunkHeader,
                currentLines));
            currentLines = null;
        }

        for (var i = 0; i < lineCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rawLine = rawLines[i];
            var hasCr = rawLine.EndsWith('\r');
            var line = hasCr ? rawLine[..^1] : rawLine;

            if (!inHunk)
            {
                if (line.StartsWith("Binary files ", StringComparison.Ordinal) ||
                    line.StartsWith("GIT binary patch", StringComparison.Ordinal))
                {
                    isBinary = true;
                    continue;
                }

                var match = HunkHeaderRegex().Match(line);
                if (match.Success)
                {
                    inHunk = true;
                    currentOldStart = int.Parse(match.Groups[1].Value);
                    currentOldCount = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1;
                    currentNewStart = int.Parse(match.Groups[3].Value);
                    currentNewCount = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 1;
                    currentHunkHeader = line;
                    oldCursor = currentOldStart;
                    newCursor = currentNewStart;
                    currentLines = [];
                }
                else
                {
                    headers.Add(line);
                }

                continue;
            }

            var nextMatch = HunkHeaderRegex().Match(line);
            if (nextMatch.Success)
            {
                FlushHunk();
                currentOldStart = int.Parse(nextMatch.Groups[1].Value);
                currentOldCount = nextMatch.Groups[2].Success ? int.Parse(nextMatch.Groups[2].Value) : 1;
                currentNewStart = int.Parse(nextMatch.Groups[3].Value);
                currentNewCount = nextMatch.Groups[4].Success ? int.Parse(nextMatch.Groups[4].Value) : 1;
                currentHunkHeader = line;
                oldCursor = currentOldStart;
                newCursor = currentNewStart;
                currentLines = [];
                continue;
            }

            if (line.StartsWith(@"\ No newline at end of file", StringComparison.Ordinal))
            {
                if (currentLines is { Count: > 0 })
                {
                    var last = currentLines[^1];
                    currentLines[^1] = last with { NoNewlineAtEndOfFile = true };
                }

                continue;
            }

            if (line.Length == 0)
            {
                continue;
            }

            var prefix = line[0];
            var content = line[1..];
            switch (prefix)
            {
                case ' ':
                    currentLines!.Add(new DiffLine(DiffLineKind.Context, oldCursor++, newCursor++, content, false, [], hasCr));
                    break;
                case '-':
                    currentLines!.Add(new DiffLine(DiffLineKind.Deleted, oldCursor++, null, content, false, [], hasCr));
                    break;
                case '+':
                    currentLines!.Add(new DiffLine(DiffLineKind.Added, null, newCursor++, content, false, [], hasCr));
                    break;
            }
        }

        FlushHunk();
        return new FileDiff(file.Path, file.OldPath, file.Status, isBinary, file.IsStaged, hunks, headers);
    }

    public static FileDiff CreateSyntheticAddedDiff(string filePath, byte[] rawBytes)
    {
        if (IsLikelyBinary(rawBytes))
        {
            return new FileDiff(filePath, null, FileChangeStatus.Untracked, IsBinary: true, IsStaged: false, [], []);
        }

        var text = Encoding.UTF8.GetString(rawBytes);
        return CreateSyntheticAddedDiff(filePath, text, isBinary: false);
    }

    public static FileDiff CreateSyntheticAddedDiff(string filePath, string content, bool isBinary = false, CancellationToken ct = default)
    {
        if (isBinary)
        {
            return new FileDiff(filePath, null, FileChangeStatus.Untracked, IsBinary: true, IsStaged: false, [], []);
        }

        if (string.IsNullOrEmpty(content))
        {
            return new FileDiff(filePath, null, FileChangeStatus.Untracked, IsBinary: false, IsStaged: false, [], []);
        }

        var endsWithNewline = content.EndsWith('\n');
        var rawLines = content.Split('\n');
        var count = endsWithNewline ? rawLines.Length - 1 : rawLines.Length;

        var diffLines = new List<DiffLine>(count);
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var raw = rawLines[i];
            var hasCr = raw.EndsWith('\r');
            var lineText = hasCr ? raw[..^1] : raw;
            var noNewline = !endsWithNewline && i == count - 1;
            diffLines.Add(new DiffLine(DiffLineKind.Added, null, i + 1, lineText, noNewline, [], hasCr));
        }

        var hunk = new DiffHunk(0, 0, 0, 1, diffLines.Count, $"@@ -0,0 +1,{diffLines.Count} @@", diffLines);
        return new FileDiff(filePath, null, FileChangeStatus.Untracked, IsBinary: false, IsStaged: false, [hunk], []);
    }

    /// <summary>
    /// 构造仅包含单个 Hunk 的合法 Unified Patch，用于按块暂存、取消暂存或丢弃。
    /// </summary>
    public static string BuildHunkPatch(FileDiff fileDiff, DiffHunk hunk)
    {
        var sb = new StringBuilder();
        var oldPath = fileDiff.OldFilePath ?? fileDiff.FilePath;
        var newPath = fileDiff.FilePath;

        if (fileDiff.RawFileHeaders.Count > 0)
        {
            foreach (var h in fileDiff.RawFileHeaders)
            {
                sb.Append(h).Append('\n');
            }
        }
        else
        {
            sb.Append("diff --git a/").Append(oldPath).Append(" b/").Append(newPath).Append('\n');
            sb.Append("--- ").Append(fileDiff.Status == FileChangeStatus.Added ? "/dev/null" : $"a/{oldPath}").Append('\n');
            sb.Append("+++ ").Append(fileDiff.Status == FileChangeStatus.Deleted ? "/dev/null" : $"b/{newPath}").Append('\n');
        }

        sb.Append(hunk.Header).Append('\n');
        foreach (var line in hunk.Lines)
        {
            var prefix = line.Kind switch
            {
                DiffLineKind.Context => ' ',
                DiffLineKind.Deleted => '-',
                DiffLineKind.Added => '+',
                _ => ' '
            };
            sb.Append(prefix).Append(line.Text);
            if (line.HasCarriageReturn)
            {
                sb.Append('\r');
            }

            sb.Append('\n');
            if (line.NoNewlineAtEndOfFile)
            {
                sb.Append(@"\ No newline at end of file").Append('\n');
            }
        }

        return sb.ToString();
    }

    private static void ApplyInlineWordHighlights(List<DiffLine> lines, CancellationToken ct)
    {
        var i = 0;
        while (i < lines.Count)
        {
            if (lines[i].Kind != DiffLineKind.Deleted)
            {
                i++;
                continue;
            }

            var delStart = i;
            while (i < lines.Count && lines[i].Kind == DiffLineKind.Deleted)
            {
                i++;
            }

            var delEnd = i;
            var addStart = i;
            while (i < lines.Count && lines[i].Kind == DiffLineKind.Added)
            {
                i++;
            }

            var addEnd = i;
            var pairCount = Math.Min(delEnd - delStart, addEnd - addStart);
            for (var p = 0; p < pairCount; p++)
            {
                ct.ThrowIfCancellationRequested();
                var delLine = lines[delStart + p];
                var addLine = lines[addStart + p];
                if (delLine.Text.Length > 1000 || addLine.Text.Length > 1000)
                {
                    continue;
                }

                var diffResult = CharDiffer.CreateCharacterDiffs(
                    delLine.Text,
                    addLine.Text,
                    false);

                var delSpans = new List<InlineWordSpan>();
                var addSpans = new List<InlineWordSpan>();
                foreach (var block in diffResult.DiffBlocks)
                {
                    if (block.DeleteCountA > 0)
                    {
                        delSpans.Add(new InlineWordSpan(block.DeleteStartA, block.DeleteCountA));
                    }

                    if (block.InsertCountB > 0)
                    {
                        addSpans.Add(new InlineWordSpan(block.InsertStartB, block.InsertCountB));
                    }
                }

                if (delSpans.Count > 0)
                {
                    lines[delStart + p] = delLine with { WordHighlights = MergeAdjacentSpans(delSpans) };
                }

                if (addSpans.Count > 0)
                {
                    lines[addStart + p] = addLine with { WordHighlights = MergeAdjacentSpans(addSpans) };
                }
            }
        }
    }

    private static List<InlineWordSpan> MergeAdjacentSpans(List<InlineWordSpan> spans)
    {
        if (spans.Count <= 1)
        {
            return spans;
        }

        var merged = new List<InlineWordSpan>(spans.Count) { spans[0] };
        for (var i = 1; i < spans.Count; i++)
        {
            var prev = merged[^1];
            var curr = spans[i];
            if (prev.Start + prev.Length >= curr.Start)
            {
                var newEnd = Math.Max(prev.Start + prev.Length, curr.Start + curr.Length);
                merged[^1] = new InlineWordSpan(prev.Start, newEnd - prev.Start);
            }
            else
            {
                merged.Add(curr);
            }
        }

        return merged;
    }

    private static bool IsLikelyBinary(byte[] bytes)
    {
        var checkLen = Math.Min(bytes.Length, 8192);
        for (var i = 0; i < checkLen; i++)
        {
            if (bytes[i] == 0)
            {
                return true;
            }
        }

        return false;
    }
}
