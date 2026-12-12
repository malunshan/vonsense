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
        bool matchSide)
    {
        if (selection is null || selection.IsEmpty || rowCount <= 0)
        {
            return string.Empty;
        }

        var (start, end) = selection.GetOrdered();
        var minRow = Math.Clamp(start.RowIndex, 0, rowCount - 1);
        var maxRow = Math.Clamp(end.RowIndex, 0, rowCount - 1);

        var chunks = new List<string>();
        for (var r = minRow; r <= maxRow; r++)
        {
            if (maxRow > minRow && r == end.RowIndex && end.CharOffset <= 0)
            {
                continue;
            }

            var resolved = lineResolver(r, selection.Side);
            if (resolved is null)
            {
                continue;
            }

            if (matchSide && resolved.Value.Side != selection.Side)
            {
                continue;
            }

            var text = resolved.Value.Text ?? string.Empty;
            if (start.RowIndex == end.RowIndex)
            {
                var s = Math.Clamp(start.CharOffset, 0, text.Length);
                var e = Math.Clamp(end.CharOffset, 0, text.Length);
                if (e > s)
                {
                    chunks.Add(text[s..e]);
                }
            }
            else if (r == start.RowIndex)
            {
                var s = Math.Clamp(start.CharOffset, 0, text.Length);
                chunks.Add(text[s..]);
            }
            else if (r == end.RowIndex)
            {
                var e = Math.Clamp(end.CharOffset, 0, text.Length);
                chunks.Add(text[..e]);
            }
            else
            {
                chunks.Add(text);
            }
        }

        return string.Join('\n', chunks);
    }

    public static (int StartLine, int EndLine, DiffSide Side)? ResolveSelectedLineRange(
        int rowCount,
        Func<int, DiffSide, DiffSelectableLine?> lineResolver,
        DiffSelectionRange? selection)
    {
        if (selection is null || selection.IsEmpty || rowCount <= 0)
        {
            return null;
        }

        var (start, end) = selection.GetOrdered();
        var minRow = Math.Clamp(start.RowIndex, 0, rowCount - 1);
        var maxRow = Math.Clamp(end.RowIndex, 0, rowCount - 1);

        int? minLine = null;
        int? maxLine = null;

        for (var r = minRow; r <= maxRow; r++)
        {
            if (maxRow > minRow && r == end.RowIndex && end.CharOffset <= 0)
            {
                continue;
            }

            var resolved = lineResolver(r, selection.Side);
            if (resolved is { LineNumber: > 0 } lineInfo)
            {
                var ln = lineInfo.LineNumber.Value;
                minLine = minLine is null ? ln : Math.Min(minLine.Value, ln);
                maxLine = maxLine is null ? ln : Math.Max(maxLine.Value, ln);
            }
        }

        return minLine is not null && maxLine is not null
            ? (minLine.Value, maxLine.Value, selection.Side)
            : null;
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
