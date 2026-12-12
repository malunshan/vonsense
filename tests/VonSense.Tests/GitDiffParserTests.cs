using VonSense.Core.Models;
using VonSense.Git.Parsers;
using Xunit;

namespace VonSense.Tests;

public class GitDiffParserTests
{
    [Fact]
    public void ParseSingleFile_ShouldComputeHunksWordHighlightsAndBuildHunkPatch()
    {
        var rawDiff =
            "diff --git a/app.cs b/app.cs\n" +
            "index 1111111..2222222 100644\n" +
            "--- a/app.cs\n" +
            "+++ b/app.cs\n" +
            "@@ -1,3 +1,3 @@\n" +
            " var a = 1;\n" +
            "-var total = oldPrice + tax;\n" +
            "+var total = newPrice + tax;\n" +
            " return total;\n" +
            "@@ -10,2 +10,3 @@\n" +
            " void Done()\n" +
            " {\n" +
            "+    Log(\"ok\");\n" +
            "\\ No newline at end of file\n";

        var item = new FileChangeItem("app.cs", null, FileChangeStatus.Modified, IsStaged: false);
        var diff = GitDiffParser.ParseSingleFile(rawDiff, item);

        Assert.False(diff.IsBinary);
        Assert.Equal(2, diff.Hunks.Count);
        Assert.Equal(4, diff.RawFileHeaders.Count);

        var h0 = diff.Hunks[0];
        Assert.Equal(1, h0.OldStart);
        Assert.Equal(1, h0.NewStart);
        var delLine = h0.Lines[1];
        var addLine = h0.Lines[2];
        Assert.Equal(DiffLineKind.Deleted, delLine.Kind);
        Assert.Equal(DiffLineKind.Added, addLine.Kind);
        Assert.NotEmpty(delLine.WordHighlights);
        Assert.NotEmpty(addLine.WordHighlights);

        var h1 = diff.Hunks[1];
        Assert.True(h1.Lines[^1].NoNewlineAtEndOfFile);

        var patch = GitDiffParser.BuildHunkPatch(diff, h0);
        Assert.Contains("--- a/app.cs\n", patch);
        Assert.Contains("@@ -1,3 +1,3 @@\n", patch);
        Assert.DoesNotContain("Log(\"ok\")", patch);
    }

    [Fact]
    public void CreateSyntheticAddedDiff_ShouldDetectBinaryAndText()
    {
        var binary = GitDiffParser.CreateSyntheticAddedDiff("img.bin", new byte[] { 1, 2, 0, 4 });
        Assert.True(binary.IsBinary);

        var text = GitDiffParser.CreateSyntheticAddedDiff("new.txt", "line1\nline2\n");
        Assert.False(text.IsBinary);
        Assert.Single(text.Hunks);
        Assert.Equal(2, text.Hunks[0].Lines.Count);
    }
}
