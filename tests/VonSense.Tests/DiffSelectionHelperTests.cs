using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public sealed class DiffSelectionHelperTests
{
    [Fact]
    public void SingleLine_ForwardAndBackwardSelection_SlicesAndExtractsCleanly()
    {
        var lines = new DiffSelectableLine?[]
        {
            new(0, DiffSide.Right, 10, "var value = ComputeTotal(a, b);")
        };

        var forward = new DiffSelectionRange(
            new DiffSelectionPoint(0, 12),
            new DiffSelectionPoint(0, 24),
            DiffSide.Right);
        Assert.Equal((12, 24), DiffSelectionHelper.GetRowSelectionSlice(0, lines[0]!.Value.Text.Length, forward, DiffSide.Right, matchSide: true));
        Assert.Equal("ComputeTotal", DiffSelectionHelper.ExtractSelectedText(1, (r, _) => lines[r], forward, matchSide: true));

        var backward = new DiffSelectionRange(
            new DiffSelectionPoint(0, 24),
            new DiffSelectionPoint(0, 12),
            DiffSide.Right);
        Assert.Equal((12, 24), DiffSelectionHelper.GetRowSelectionSlice(0, lines[0]!.Value.Text.Length, backward, DiffSide.Right, matchSide: true));
        Assert.Equal("ComputeTotal", DiffSelectionHelper.ExtractSelectedText(1, (r, _) => lines[r], backward, matchSide: true));
        foreach (var selection in new[] { forward, backward })
        {
            var range = DiffSelectionHelper.ResolveCommentRange(1, (r, _) => lines[r], selection, true)!;
            Assert.Equal("ComputeTotal", range.Selection!.Text);
            Assert.Equal(new ReviewTextSpan(DiffSide.Right, 10, 12, 10, 24), Assert.Single(range.Selection.Spans));
            Assert.Same(range, range.WithLines(10, 10));
            Assert.Null(range.WithLines(10, 11).Selection);
        }
    }

    [Fact]
    public void SplitMode_MultiLineSelection_LocksToStartedColumnAndSkipsGhostCells()
    {
        DiffSelectableLine? Resolver(int row, DiffSide side) => (row, side) switch
        {
            (0, DiffSide.Left) => new DiffSelectableLine(0, DiffSide.Left, 1, "old_line_1();"),
            (0, DiffSide.Right) => new DiffSelectableLine(0, DiffSide.Right, 1, "new_line_1();"),
            (1, DiffSide.Left) => new DiffSelectableLine(1, DiffSide.Left, 2, "old_deleted_only();"),
            (1, DiffSide.Right) => null, // Right 侧为空占位行
            (2, DiffSide.Left) => new DiffSelectableLine(2, DiffSide.Left, 3, "old_line_3();"),
            (2, DiffSide.Right) => new DiffSelectableLine(2, DiffSide.Right, 2, "new_line_2();"),
            _ => null
        };

        var selection = new DiffSelectionRange(
            new DiffSelectionPoint(0, 4),
            new DiffSelectionPoint(2, 10),
            DiffSide.Right);

        // 左侧栏应完全不被选中
        Assert.Equal((0, 0), DiffSelectionHelper.GetRowSelectionSlice(0, 13, selection, DiffSide.Left, matchSide: true));
        Assert.Equal((0, 0), DiffSelectionHelper.GetRowSelectionSlice(2, 13, selection, DiffSide.Left, matchSide: true));

        // 右侧栏跨过 row 1 的空占位行并精确提取 row 0 尾部 + row 2 前部
        Assert.Equal((4, 13), DiffSelectionHelper.GetRowSelectionSlice(0, 13, selection, DiffSide.Right, matchSide: true));
        Assert.Equal((0, 10), DiffSelectionHelper.GetRowSelectionSlice(2, 13, selection, DiffSide.Right, matchSide: true));

        var extracted = DiffSelectionHelper.ExtractSelectedText(3, Resolver, selection, matchSide: true);
        Assert.Equal("line_1();\nnew_line_2", extracted);
        var range = DiffSelectionHelper.ResolveCommentRange(3, Resolver, selection, true)!;
        Assert.Equal(extracted, range.Selection!.Text);
        Assert.Equal(new ReviewTextSpan(DiffSide.Right, 1, 4, 2, 10), Assert.Single(range.Selection.Spans));
        var highlights = DiffSelectionHelper.ResolveCommentHighlights(range.Selection, [],
            ["new_line_1();", "new_line_2();"])!;
        Assert.Equal((4, 13), highlights[(DiffSide.Right, 1)]);
        Assert.Equal((0, 10), highlights[(DiffSide.Right, 2)]);
    }

    [Fact]
    public void UnifiedMode_SkipsNonCodeRowsAndTrailingZeroOffsetLine()
    {
        DiffSelectableLine? Resolver(int row, DiffSide side) => row switch
        {
            0 => null, // Hunk header
            1 => new DiffSelectableLine(1, DiffSide.Right, 42, "int a = 1;"),
            2 => null, // 行内批注或折叠条
            3 => new DiffSelectableLine(3, DiffSide.Right, 43, "int b = 2;"),
            4 => new DiffSelectableLine(4, DiffSide.Right, 44, "return a + b;"),
            _ => null
        };

        // 拖选从 row 1 偏移 4 到 row 4 偏移 0（即刚好选到第 3 行末尾换行）
        var sel = new DiffSelectionRange(
            new DiffSelectionPoint(1, 4),
            new DiffSelectionPoint(4, 0),
            DiffSide.Right);

        var text = DiffSelectionHelper.ExtractSelectedText(5, Resolver, sel, matchSide: false);
        Assert.Equal("a = 1;\nint b = 2;", text);

        var commentRange = DiffSelectionHelper.ResolveSelectedLineRange(5, Resolver, sel);
        Assert.Equal((42, 43, DiffSide.Right), commentRange);
        var range = DiffSelectionHelper.ResolveCommentRange(5, Resolver, sel, false)!;
        Assert.Equal(text, range.Selection!.Text);
        Assert.Equal(new ReviewTextSpan(DiffSide.Right, 42, 4, 43, 10), Assert.Single(range.Selection.Spans));
    }

    [Fact]
    public void UnifiedComment_PreservesBothVersionsAndSkipsHiddenLines()
    {
        DiffSelectableLine? Resolver(int row, DiffSide _) => row switch
        {
            0 => new(row, DiffSide.Left, 3, "旧值"),
            1 => new(row, DiffSide.Right, 1, "新值"),
            3 => new(row, DiffSide.Right, 5, "返回"),
            _ => null
        };
        var selection = new DiffSelectionRange(new(3, 1), new(0, 1), DiffSide.Right);
        var range = DiffSelectionHelper.ResolveCommentRange(4, Resolver, selection, false)!;
        Assert.Equal((1, 5, DiffSide.Right), (range.StartLine, range.EndLine, range.Side));
        Assert.Equal("值\n新值\n返", range.Selection!.Text);
        Assert.Equal(3, range.Selection.Spans.Count);
        string[] oldLines = ["", "", "旧值"];
        string[] newLines = ["新值", "hidden", "", "", "返回"];
        var highlights = DiffSelectionHelper.ResolveCommentHighlights(range.Selection, oldLines, newLines)!;
        Assert.Equal(3, highlights.Count);
        Assert.Equal((1, 2), highlights[(DiffSide.Left, 3)]);
        Assert.Equal((0, 2), highlights[(DiffSide.Right, 1)]);
        Assert.Equal((0, 1), highlights[(DiffSide.Right, 5)]);
        newLines[0] = "变化";
        Assert.Null(DiffSelectionHelper.ResolveCommentHighlights(range.Selection, oldLines, newLines));
        Assert.Null(DiffSelectionHelper.ResolveCommentHighlights(range.Selection, [], []));
    }

    [Fact]
    public void Comment_ClampsOffsetsAndKeepsEmptyLinesAndUtf16Columns()
    {
        string[] lines = ["🎵变量", "", "ok"];
        DiffSelectableLine? Resolver(int row, DiffSide side) => new(row, side, row + 1, lines[row]);
        var selection = new DiffSelectionRange(new(0, 2), new(2, int.MaxValue), DiffSide.Left);
        var range = DiffSelectionHelper.ResolveCommentRange(3, Resolver, selection, true)!;
        Assert.Equal("变量\n\nok", range.Selection!.Text);
        Assert.Equal(new ReviewTextSpan(DiffSide.Left, 1, 2, 3, 2), Assert.Single(range.Selection.Spans));
        Assert.NotNull(DiffSelectionHelper.ResolveCommentHighlights(range.Selection, lines, []));
        Assert.Null(DiffSelectionHelper.ResolveCommentRange(3, Resolver, selection with { Active = selection.Anchor }, true));
        Assert.Null(DiffSelectionHelper.ResolveCommentRange(0, Resolver, selection, true));
    }

    [Fact]
    public void FindWordBounds_SelectsIdentifierOperatorOrWhitespace()
    {
        var code = "foo_bar->Compute(x + y);";
        Assert.Equal((0, 7), DiffSelectionHelper.FindWordBounds(code, 3));
        Assert.Equal((7, 9), DiffSelectionHelper.FindWordBounds(code, 7));
        Assert.Equal((9, 16), DiffSelectionHelper.FindWordBounds(code, 12));

        var spaced = "int   value;";
        Assert.Equal((3, 6), DiffSelectionHelper.FindWordBounds(spaced, 4));
    }

    [Fact]
    public void ExcludeSelectionFromWordSpans_HandlesAllOverlapCasesAndReversedSelection()
    {
        var spans = new InlineWordSpan[]
        {
            new(2, 6),   // [2, 8)
            new(12, 8),  // [12, 20)
            new(25, 10)  // [25, 35) -> clamped to [25, 30) when textLength = 30
        };

        // 空选区 / 折叠选区：保留原区间并裁剪越界值
        Assert.Equal(
            [new InlineWordSpan(2, 6), new InlineWordSpan(12, 8), new InlineWordSpan(25, 5)],
            DiffSelectionHelper.ExcludeSelectionFromWordSpans(spans, textLength: 30, selectionStart: 5, selectionEnd: 5));

        // 选区完全覆盖单个高亮时将其完整排除
        Assert.Equal(
            [new InlineWordSpan(12, 8), new InlineWordSpan(25, 5)],
            DiffSelectionHelper.ExcludeSelectionFromWordSpans(spans, textLength: 30, selectionStart: 0, selectionEnd: 10));

        // 选区覆盖左端与右端时精确裁剪（从 4 到 16：左端剩 [2,4)，右端剩 [16,20)）
        Assert.Equal(
            [new InlineWordSpan(2, 2), new InlineWordSpan(16, 4), new InlineWordSpan(25, 5)],
            DiffSelectionHelper.ExcludeSelectionFromWordSpans(spans, textLength: 30, selectionStart: 4, selectionEnd: 16));

        // 选区位于高亮内部时拆分为左右两段（[12, 20) 被 [14, 17) 拆成 [12, 2) 与 [17, 3)）
        Assert.Equal(
            [new InlineWordSpan(2, 6), new InlineWordSpan(12, 2), new InlineWordSpan(17, 3), new InlineWordSpan(25, 5)],
            DiffSelectionHelper.ExcludeSelectionFromWordSpans(spans, textLength: 30, selectionStart: 14, selectionEnd: 17));

        // 反向选区（selectionStart > selectionEnd）与跨多段选区
        Assert.Equal(
            [new InlineWordSpan(2, 1), new InlineWordSpan(28, 2)],
            DiffSelectionHelper.ExcludeSelectionFromWordSpans(spans, textLength: 30, selectionStart: 28, selectionEnd: 3));

        // 边界情况：空列表或无效文本长度
        Assert.Empty(DiffSelectionHelper.ExcludeSelectionFromWordSpans([], textLength: 30, selectionStart: 0, selectionEnd: 5));
        Assert.Empty(DiffSelectionHelper.ExcludeSelectionFromWordSpans(spans, textLength: 0, selectionStart: 0, selectionEnd: 5));
    }
}
