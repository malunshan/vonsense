using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public readonly record struct DiffSelectionPoint(int RowIndex, int CharOffset);

public sealed record DiffSelectionRange(
    DiffSelectionPoint Anchor,
    DiffSelectionPoint Active,
    DiffSide Side)
{
    public bool IsEmpty => Anchor == Active;

    public (DiffSelectionPoint Start, DiffSelectionPoint End) GetOrdered()
    {
        if (Anchor.RowIndex < Active.RowIndex ||
            (Anchor.RowIndex == Active.RowIndex && Anchor.CharOffset <= Active.CharOffset))
        {
            return (Anchor, Active);
        }

        return (Active, Anchor);
    }
}

public readonly record struct DiffSelectableLine(
    int RowIndex,
    DiffSide Side,
    int? LineNumber,
    string Text);

/// <summary>
/// Diff 视图单行/跨多行文本选区计算与提取辅助类（支持 Split 分栏锁定及虚拟化行切片）。
/// </summary>
public static class DiffSelectionHelper
{
    public static (int Start, int End) GetRowSelectionSlice(
        int rowIndex,
        int textLength,
        DiffSelectionRange? selection,
        DiffSide rowSide,
        bool matchSide)
    {
        if (selection is null || selection.IsEmpty || textLength <= 0)
        {
            return (0, 0);
        }

        if (matchSide && rowSide != selection.Side)
        {
            return (0, 0);
        }

        var (start, end) = selection.GetOrdered();
        if (rowIndex < start.RowIndex || rowIndex > end.RowIndex)
        {
            return (0, 0);
        }

        if (start.RowIndex == end.RowIndex)
        {
            var s = Math.Clamp(start.CharOffset, 0, textLength);
            var e = Math.Clamp(end.CharOffset, 0, textLength);
            return s < e ? (s, e) : (0, 0);
        }

        if (rowIndex == start.RowIndex)
        {
            var s = Math.Clamp(start.CharOffset, 0, textLength);
            return s < textLength ? (s, textLength) : (0, 0);
        }

        if (rowIndex == end.RowIndex)
        {
            var e = Math.Clamp(end.CharOffset, 0, textLength);
            return e > 0 ? (0, e) : (0, 0);
        }

        return (0, textLength);
    }

    public static string ExtractSelectedText(
        int rowCount,
        Func<int, DiffSide, DiffSelectableLine?> lineResolver,
        DiffSelectionRange? selection,
        bool matchSide) =>
        string.Join('\n', SelectedSlices(rowCount, lineResolver, selection, matchSide)
            .Select(s => s.Line.Text[s.Start..s.End]));

    private static IEnumerable<(DiffSelectableLine Line, int Start, int End)> SelectedSlices(
        int rowCount,
        Func<int, DiffSide, DiffSelectableLine?> lineResolver,
        DiffSelectionRange? selection,
        bool matchSide)
    {
        if (selection is null || selection.IsEmpty || rowCount <= 0) yield break;

        var (start, end) = selection.GetOrdered();
        var lastRow = Math.Min(end.RowIndex, rowCount - 1);
        for (var row = Math.Max(start.RowIndex, 0); row <= lastRow; row++)
        {
            if (row == end.RowIndex && end.CharOffset <= 0) break;
            if (lineResolver(row, selection.Side) is not { } line ||
                (matchSide && line.Side != selection.Side)) continue;

            var length = line.Text.Length;
            var from = row == start.RowIndex ? Math.Clamp(start.CharOffset, 0, length) : 0;
            var to = row == end.RowIndex ? Math.Clamp(end.CharOffset, 0, length) : length;
            // 保留多行选区中的空行和换行。
            if (from < to || start.RowIndex != end.RowIndex) yield return (line, from, to);
        }
    }

    public static ReviewCommentRange? ResolveCommentRange(
        int rowCount,
        Func<int, DiffSide, DiffSelectableLine?> lineResolver,
        DiffSelectionRange? selection,
        bool matchSide)
    {
        var spans = new List<ReviewTextSpan>();
        var text = new System.Text.StringBuilder();
        foreach (var (line, start, end) in SelectedSlices(rowCount, lineResolver, selection, matchSide))
        {
            if (line.LineNumber is not > 0) continue;
            var number = line.LineNumber.Value;
            if (spans.Count > 0) text.Append('\n');
            text.Append(line.Text, start, end - start);
            if (spans.Count > 0 && spans[^1].Side == line.Side && spans[^1].EndLine + 1 == number)
            {
                spans[^1] = spans[^1] with { EndLine = number, EndColumn = end };
            }
            else
            {
                spans.Add(new ReviewTextSpan(line.Side, number, start, number, end));
            }
        }

        if (spans.Count == 0) return null;
        // 行内批注跟随选区最后一行。不同版本的行号不能直接取最小值和最大值。
        var last = spans[^1];
        var first = spans.First(s => s.Side == last.Side);
        return new ReviewCommentRange(first.StartLine, last.EndLine, last.Side,
            text.Length > 0 ? new ReviewTextSelection(text.ToString(), spans) : null);
    }

    public static (int StartLine, int EndLine, DiffSide Side)? ResolveSelectedLineRange(
        int rowCount,
        Func<int, DiffSide, DiffSelectableLine?> lineResolver,
        DiffSelectionRange? selection)
    {
        var range = ResolveCommentRange(rowCount, lineResolver, selection, matchSide: false);
        return range is null ? null : (range.StartLine, range.EndLine, range.Side);
    }

    // 工作区内容可能已改动。仅当选中的原文仍匹配时才恢复精确高亮。
    public static Dictionary<(DiffSide Side, int Line), (int Start, int End)>? ResolveCommentHighlights(
        ReviewTextSelection selection, IReadOnlyList<string> oldLines, IReadOnlyList<string> newLines)
    {
        var highlights = new Dictionary<(DiffSide, int), (int, int)>();
        var remaining = selection.Text.AsSpan();
        foreach (var span in selection.Spans)
        {
            var lines = span.Side == DiffSide.Left ? oldLines : newLines;
            if (span.StartLine < 1 || span.EndLine < span.StartLine || span.EndLine > lines.Count) return null;
            for (var i = span.StartLine; i <= span.EndLine; i++)
            {
                var line = lines[i - 1];
                var start = i == span.StartLine ? span.StartColumn : 0;
                var end = i == span.EndLine ? span.EndColumn : line.Length;
                if (start < 0 || end < start || end > line.Length) return null;
                if (highlights.Count > 0)
                {
                    if (remaining.IsEmpty || remaining[0] != '\n') return null;
                    remaining = remaining[1..];
                }
                if (!remaining.StartsWith(line.AsSpan(start, end - start), StringComparison.Ordinal)) return null;
                remaining = remaining[(end - start)..];
                highlights[(span.Side, i)] = (start, end);
            }
        }
        return remaining.IsEmpty ? highlights : null;
    }

    public static (int Start, int End) FindWordBounds(string text, int offset)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (0, 0);
        }

        var idx = Math.Clamp(offset, 0, text.Length - 1);
        if (IsIdentifierChar(text[idx]))
        {
            var s = idx;
            while (s > 0 && IsIdentifierChar(text[s - 1])) s--;
            var e = idx + 1;
            while (e < text.Length && IsIdentifierChar(text[e])) e++;
            return (s, e);
        }

        if (char.IsWhiteSpace(text[idx]))
        {
            var s = idx;
            while (s > 0 && char.IsWhiteSpace(text[s - 1])) s--;
            var e = idx + 1;
            while (e < text.Length && char.IsWhiteSpace(text[e])) e++;
            return (s, e);
        }

        var start = idx;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]) && !IsIdentifierChar(text[start - 1]))
        {
            start--;
        }

        var end = idx + 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && !IsIdentifierChar(text[end]))
        {
            end++;
        }

        return (start, end);
    }

    private static bool IsIdentifierChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    public static IReadOnlyList<InlineWordSpan> ExcludeSelectionFromWordSpans(
        IReadOnlyList<InlineWordSpan> wordSpans,
        int textLength,
        int selectionStart,
        int selectionEnd)
    {
        if (wordSpans.Count == 0 || textLength <= 0)
        {
            return [];
        }

        var selStart = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, textLength);
        var selEnd = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, textLength);
        var hasSelection = selEnd > selStart;

        var result = new List<InlineWordSpan>(wordSpans.Count);
        foreach (var span in wordSpans)
        {
            var start = Math.Clamp(span.Start, 0, textLength);
            var end = Math.Clamp(span.Start + span.Length, 0, textLength);
            if (end <= start)
            {
                continue;
            }

            if (!hasSelection || end <= selStart || start >= selEnd)
            {
                result.Add(new InlineWordSpan(start, end - start));
                continue;
            }

            if (start < selStart)
            {
                result.Add(new InlineWordSpan(start, selStart - start));
            }

            if (end > selEnd)
            {
                result.Add(new InlineWordSpan(selEnd, end - selEnd));
            }
        }

        return result;
    }
}
