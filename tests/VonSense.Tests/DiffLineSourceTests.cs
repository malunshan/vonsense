using System.Text;
using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public class DiffLineSourceTests
{
    [Theory]
    [InlineData(4999, true, true)]
    [InlineData(5000, false, true)]
    [InlineData(5000, true, false)]
    [InlineData(14000, false, false)]
    public async Task Preview_CountsRealLinesAndLimitsSnapshot(int count, bool lf, bool keep)
    {
        var content = string.Join("\r\n", Enumerable.Repeat("行", count)) + (lf ? "\r\n" : "");
        var preview = await DiffLineSource.ReadForPreviewAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));
        Assert.Equal(count, preview.LineCount);
        Assert.Equal(keep, preview.Snapshot is not null);
        Assert.Equal(keep ? 0 : DiffLineSource.MaxSyntaxLines, preview.SyntaxPrefix.Count);
        if (!keep) Assert.Equal("行", preview.SyntaxPrefix[^1]);
    }

    [Fact]
    public async Task Preview_SyntaxPrefixStopsBeforePartialUtf8LineAtByteLimit()
    {
        var content = "首行\r\n\n" + new string('界', 100000) + "\n结尾";
        var preview = await DiffLineSource.ReadForPreviewAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));
        Assert.Null(preview.Snapshot);
        Assert.Equal(4, preview.LineCount);
        Assert.Equal(["首行", ""], preview.SyntaxPrefix);
    }

    [Fact]
    public async Task Range_OnlyDecodesRequestedLinesIncludingSplitUtf8CrLfAndMissingFinalLf()
    {
        var first = new string('a', 65535) + "中";
        var second = new string('b', 131067);
        var content = first + "\n" + second + "\r\n\r\n末尾";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        Assert.Equal([first], await DiffLineSource.ReadRangeAsync(stream, 1, 1));
        Assert.True(stream.Position < stream.Length);
        stream.Position = 0;
        Assert.Equal([second, "", "末尾"], await DiffLineSource.ReadRangeAsync(stream, 2, 3));
        stream.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() => DiffLineSource.ReadRangeAsync(stream, 4, 2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DiffLineSource.ReadRangeAsync(stream, 1, 1, new CancellationToken(true)));
    }

    [Fact]
    public async Task Preview_HugeLineDoesNotRetainSnapshot()
    {
        var content = new string('x', 1024 * 1024) + "\n结尾";
        var preview = await DiffLineSource.ReadForPreviewAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));
        Assert.Null(preview.Snapshot);
        Assert.Empty(preview.SyntaxPrefix);
        Assert.Equal(2, preview.LineCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\r\n\r\nb\n")]
    [InlineData("中文🚲\nabc\r\nx")]
    [InlineData("\n\n")]
    public async Task Snapshot_PreservesOffsetsAndTrailingEmptyLine(string content)
    {
        var lines = await DiffLineSource.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));
        var expected = content.Length == 0 ? Array.Empty<string>() : content.Replace("\r\n", "\n").Split('\n');
        Assert.Equal(expected, lines);
    }

    [Fact]
    public async Task Snapshot_DecodesSplitUtf8AndCrLfAndSupportsRandomAccess()
    {
        var first = new string('a', 65535) + "中";
        var second = new string('b', 131067);
        var content = first + "\n" + second + "\r\n末尾";
        var lines = await DiffLineSource.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));
        Assert.Equal("末尾", lines[2]);
        Assert.Equal(first, lines[0]);
        Assert.Equal(second, lines[1]);
        Assert.Equal("末尾", lines[2]);
    }

    [Fact]
    public async Task Snapshot_HighlightsSelectionAcrossFoldedLines()
    {
        var content = string.Join('\n', Enumerable.Range(1, 12000).Select(i => $"line {i}"));
        var lines = await DiffLineSource.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));
        var selection = new ReviewTextSelection("9999\nline 10000", [new(DiffSide.Right, 9999, 5, 10000, 10)]);
        var highlights = DiffSelectionHelper.ResolveCommentHighlights(selection, [], lines);
        Assert.NotNull(highlights);
        Assert.Equal((5, 9), highlights[(DiffSide.Right, 9999)]);
        Assert.Equal((0, 10), highlights[(DiffSide.Right, 10000)]);
    }
}
