using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class DiffContextHelper
{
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
