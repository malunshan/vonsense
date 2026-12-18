using System.Text;
using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public class DiffLineSourceTests
{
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
