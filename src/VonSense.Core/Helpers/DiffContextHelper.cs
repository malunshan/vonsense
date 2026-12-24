using System.Collections;
using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class DiffContextHelper
{
    // 小文件保留一侧的语法输入。右侧从补丁和未修改的旧版行组成，不再读取工作区或索引。
    public static IReadOnlyList<string> ApplyHunks(IReadOnlyList<string> original, IReadOnlyList<DiffHunk> hunks,
        int newLineCount, bool endsWithNewline)
    {
        var segments = new List<Segment>();
        var oldIndex = 0;
        var newIndex = 0;
        foreach (var hunk in hunks)
        {
            if (hunk.OldStart - 1 > oldIndex)
                segments.Add(new Segment(newIndex, original, oldIndex));

            var changed = hunk.Lines.Where(l => l.NewLineNumber.HasValue).Select(l => l.Text).ToArray();
            if (changed.Length > 0)
                segments.Add(new Segment(hunk.NewStart - 1, changed, 0));

            oldIndex = hunk.OldStart - 1 + hunk.OldCount;
            newIndex = hunk.NewStart - 1 + hunk.NewCount;
        }
        if (newIndex < newLineCount)
            segments.Add(new Segment(newIndex, original, oldIndex));
        return new PatchedLines(segments, newLineCount, endsWithNewline);
    }

    private readonly record struct Segment(int Start, IReadOnlyList<string> Lines, int Offset);

    private sealed class PatchedLines(List<Segment> segments, int lineCount, bool endsWithNewline) : IReadOnlyList<string>
    {
        public int Count => lineCount + (endsWithNewline ? 1 : 0);
        public string this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                if (index == lineCount) return string.Empty;
                int first = 0, last = segments.Count - 1;
                while (first < last)
                {
                    var mid = first + (last - first + 1) / 2;
                    if (segments[mid].Start <= index) first = mid;
                    else last = mid - 1;
                }
                var part = segments[first];
                return part.Lines[part.Offset + index - part.Start];
            }
        }

        public IEnumerator<string> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // 每个片段的末行可以单独显示批注，不需要展开整段未变更的代码。
    public static IEnumerable<(int Offset, int Count, bool RevealLast)> SplitAtComments(
        int oldStart, int newStart, int count, IReadOnlyList<ReviewComment> comments)
    {
        if (count <= 0) yield break;

        if (comments.Count == 0)
        {
            yield return (0, count, false);
            yield break;
        }

        var boundaries = new SortedSet<int>();
        foreach (var comment in comments)
        {
            if (comment.Selection is { } selection)
            {
                foreach (var span in selection.Spans)
                {
                    var origin = span.Side == DiffSide.Left ? oldStart : newStart;
                    AddBoundary(span.StartLine - origin);
                    AddBoundary(span.EndLine - origin);
                }
                continue;
            }
            var start = comment.Side == DiffSide.Left ? oldStart : newStart;
            AddBoundary(comment.StartLine - start);
            AddBoundary(comment.EndLine - start);
        }

        int offset = 0;
        foreach (var index in boundaries)
        {
            yield return (offset, index - offset + 1, true);
            offset = index + 1;
        }
        if (offset < count) yield return (offset, count - offset, false);

        void AddBoundary(int index)
        {
            if (index >= 0 && index < count) boundaries.Add(index);
        }
    }
}
