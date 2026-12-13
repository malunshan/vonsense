using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public sealed class DiffContextHelperTests
{
    [Fact]
    public void SplitsOnRangeEndpointsAndMapsBothSidesToTheSameContext()
    {
        var comment = new ReviewComment("1", "repo", "target", "a.cs", 13, 15, DiffSide.Left,
            ReviewSeverity.Suggestion, "sample", default, default);
        var parts = DiffContextHelper.SplitAtComments(11, 20, 10,
        [
            comment,
            comment with { Side = DiffSide.Right, StartLine = 22, EndLine = 22 },
            comment with { StartLine = 10, EndLine = 11 },
            comment with { StartLine = 20, EndLine = 21 }
        ]);

        Assert.Equal([(0, 1, true), (1, 2, true), (3, 2, true), (5, 5, true)], parts.ToArray());
    }

    [Fact]
    public void SelectionAcrossCollapsedRows_SplitsAtEachVisibleSpan()
    {
        var selection = new ReviewTextSelection("a\nb\nc", [
            new(DiffSide.Left, 12, 0, 13, 1),
            new(DiffSide.Right, 26, 0, 26, 1)
        ]);
        var comment = new ReviewComment("1", "repo", "target", "a.cs", 26, 26, DiffSide.Right,
            ReviewSeverity.Question, "sample", default, default, selection);
        var parts = DiffContextHelper.SplitAtComments(11, 20, 10, [comment]);
        Assert.Equal([(0, 2, true), (2, 1, true), (3, 4, true), (7, 3, false)], parts.ToArray());
    }

    [Fact]
    public void LargeGapOnlyRevealsCommentedLines()
    {
        var comment = new ReviewComment("1", "repo", "target", "a.cs", 50000, 50000, DiffSide.Right,
            ReviewSeverity.Suggestion, "sample", default, default);
        Assert.Equal([(0, 50000, true), (50000, 50000, false)],
            DiffContextHelper.SplitAtComments(1, 1, 100000, [comment]).ToArray());
        Assert.Equal([(0, 100000, false)], DiffContextHelper.SplitAtComments(1, 1, 100000, []).ToArray());
        Assert.Empty(DiffContextHelper.SplitAtComments(1, 1, 0, [comment]));
    }
}
