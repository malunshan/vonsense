using VonSense.Core.Models;
using VonSense.Git;
using Xunit;

namespace VonSense.Tests;

[Collection("Localization")]
public sealed class GitIntegrationTests : IDisposable
{
    private readonly string _repoDir;
    private readonly GitProcessRunner _runner = new();
    private readonly GitService _git = new();

    public GitIntegrationTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), "VonSense_GitInt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_repoDir);
    }

    [Fact]
    public async Task Streaming_CancellationAndReaderFailurePreserveOriginalException()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "large.txt"), new string('x', 1024 * 1024));
        (await _runner.RunAsync(_repoDir, ["add", "--", "large.txt"])).EnsureSuccess();
        string[] args = ["show", ":large.txt"];
        using var source = new CancellationTokenSource();
        var cancelled = _runner.RunStreamingAsync(_repoDir, args, async (reader, token) =>
        {
            await reader.BaseStream.ReadExactlyAsync(new byte[1], token);
            source.Cancel();
            return true;
        }, source.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(10)));

        var failure = new InvalidDataException("reader failed");
        var failed = _runner.RunStreamingAsync(_repoDir, args, (_, _) => throw failure, CancellationToken.None);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => failed.WaitAsync(TimeSpan.FromSeconds(10))));
    }

    [Fact]
    public async Task EndToEnd_LogRootCommitDiffHunkStageAndBlameShouldWork()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.name", "VonSense Tester"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.email", "tester@vonsense.local"])).EnsureSuccess();

        var filePath = Path.Combine(_repoDir, "sample.cs");
        var initialLines = Enumerable.Range(1, 20).Select(i => $"// line {i}").ToArray();
        await File.WriteAllTextAsync(filePath, string.Join('\n', initialLines) + "\n");

        await _git.StageFileAsync(_repoDir, new FileChangeItem("sample.cs", null, FileChangeStatus.Untracked, false));
        await _git.CommitAsync(_repoDir, "init: root commit");

        // 修改第 2 行和第 19 行，制造 2 个独立 Hunk
        initialLines[1] = "// line 2 edited";
        initialLines[18] = "// line 19 edited";
        await File.WriteAllTextAsync(filePath, string.Join('\n', initialLines) + "\n");

        var wt = await _git.GetWorkingTreeStatusAsync(_repoDir);
        Assert.Empty(wt.Staged);
        Assert.Single(wt.Unstaged);

        var diff = await _git.GetFileDiffAsync(_repoDir, new WorkingTreeTarget(false), wt.Unstaged[0]);
        Assert.Equal(2, diff.Hunks.Count);

        // 仅暂存第 1 个 Hunk
        await _git.StageHunkAsync(_repoDir, diff, diff.Hunks[0]);
        var afterStage = await _git.GetWorkingTreeStatusAsync(_repoDir);
        Assert.Single(afterStage.Staged);
        Assert.Single(afterStage.Unstaged);

        // 提交第 1 个 Hunk
        await _git.CommitAsync(_repoDir, "feat: edit line 2");

        var log = await _git.GetLogAsync(_repoDir);
        Assert.Equal(2, log.Count);
        Assert.Equal("feat: edit line 2", log[0].Subject);
        Assert.Equal("init: root commit", log[1].Subject);

        // 验证根提交文件列表与 Diff 可正常读取
        var rootFiles = await _git.GetCommitFilesAsync(_repoDir, log[1].Sha);
        Assert.Single(rootFiles);
        var rootDiff = await _git.GetFileDiffAsync(_repoDir, new SingleCommitTarget(log[1].Sha), rootFiles[0]);
        Assert.Single(rootDiff.Hunks);

        // 验证 Blame 跟随提交快照
        var blameLatest = await _git.GetBlameAsync(_repoDir, log[0].Sha, "sample.cs");
        Assert.Equal(20, blameLatest.Lines.Count);
        Assert.Equal(log[0].Sha, blameLatest.Lines[1].CommitSha);
        Assert.Equal(log[1].Sha, blameLatest.Lines[18].CommitSha);
    }

    [Fact]
    public async Task SearchTextAsync_ShouldFindMatchesInWorkingTreeUntrackedAndHistoryCommit()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.name", "VonSense Tester"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.email", "tester@vonsense.local"])).EnsureSuccess();

        await File.WriteAllTextAsync(Path.Combine(_repoDir, "engine.cpp"), "int x = ptr->Run(42);\n");
        await _git.StageFileAsync(_repoDir, new FileChangeItem("engine.cpp", null, FileChangeStatus.Untracked, false));
        await _git.CommitAsync(_repoDir, "init: engine");

        var log = await _git.GetLogAsync(_repoDir);
        var sha = log[0].Sha;

        // 工作区改动 engine.cpp 并新增未跟踪文件 notes.txt
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "engine.cpp"), "int y = 0;\n");
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "notes.txt"), "call ptr->Run(42) here\n");

        // 工作区搜索含特殊字符 -> 和 () 的字面量，应命中未跟踪文件 notes.txt
        var wtMatches = await _git.SearchTextAsync(_repoDir, "ptr->Run(42)");
        var wtHit = Assert.Single(wtMatches);
        Assert.Equal("notes.txt", wtHit.FilePath);
        Assert.Equal(1, wtHit.LineNumber);

        // 历史提交快照搜索应命中 engine.cpp，且路径不应含 <sha>: 前缀
        var histMatches = await _git.SearchTextAsync(_repoDir, "ptr->Run(42)", sha);
        var histHit = Assert.Single(histMatches);
        Assert.Equal("engine.cpp", histHit.FilePath);
        Assert.Equal(1, histHit.LineNumber);

        // 无匹配查询应正常返回空列表
        var emptyMatches = await _git.SearchTextAsync(_repoDir, "DEFINITELY_NOT_FOUND_XYZ");
        Assert.Empty(emptyMatches);
    }

    [Fact]
    public async Task Preview_ProbesBinaryAndPreservesUtf8AcrossProbeBoundary()
    {
        var file = new FileChangeItem("测试 file.txt", null, FileChangeStatus.Untracked, false);
        var path = Path.Combine(_repoDir, file.Path);
        await using (var stream = File.Create(path))
        {
            stream.SetLength(32 * 1024 * 1024);
        }

        var target = new WorkingTreeTarget();
        var binary = await _git.GetFilePreviewAsync(_repoDir, target, file);
        Assert.True(binary.Diff.IsBinary);
        Assert.Empty(binary.Diff.Hunks);
        var binarySource = await _git.GetFilePreviewAsync(_repoDir, target, file, sourceSide: DiffSide.Right);
        Assert.Equal(await _git.GetFileContentAsync(_repoDir, target, file.Path), binarySource.SourceContent);
        Assert.Empty(binary.NewLines);

        var text = new string('x', 8191) + "中文\r\nend";
        await File.WriteAllTextAsync(path, text);
        var preview = await _git.GetFilePreviewAsync(_repoDir, target, file);
        Assert.False(preview.Diff.IsBinary);
        var source = await _git.GetFilePreviewAsync(_repoDir, target, file, sourceSide: DiffSide.Right);
        Assert.Equal(text, source.SourceContent);
        Assert.Same(preview.Diff.Hunks[0].Lines[0].Text, preview.NewLines[0]);
        Assert.Empty(preview.OldLines);
        var lines = Assert.Single(preview.Diff.Hunks).Lines;
        Assert.EndsWith("中文", lines[0].Text);
        Assert.True(lines[0].HasCarriageReturn);
        Assert.True(lines[1].NoNewlineAtEndOfFile);
    }

    [Fact]
    public async Task Preview_TrackedBinarySkipsBothBlobs()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        var file = new FileChangeItem("data.bin", null, FileChangeStatus.Modified, false);
        var path = Path.Combine(_repoDir, file.Path);
        await File.WriteAllBytesAsync(path, [0, 1]);
        await _git.StageFileAsync(_repoDir, file);
        await File.WriteAllBytesAsync(path, [0, 2]);
        var preview = await _git.GetFilePreviewAsync(_repoDir, new WorkingTreeTarget(), file);
        Assert.True(preview.Diff.IsBinary);
        Assert.Empty(preview.OldLines);
        Assert.Empty(preview.NewLines);
    }

    [Fact]
    public async Task ReadMatches_PreservesFinalLineWithoutNewlineAndIgnoresIncompleteHeaders()
    {
        var matches = new List<TextSearchMatch>();
        using var input = new StringReader("HEAD:a\0" + "1\0first\nHEAD:b\0" + "2\0末行");
        Assert.False(await GitService.ReadMatchesAsync(input, "HEAD:", 3, matches, CancellationToken.None));
        Assert.Equal(2, matches.Count);
        Assert.Equal(new TextSearchMatch("b", 2, "末行"), matches[1]);
        using var incomplete = new StringReader("HEAD:c\0" + "3");
        Assert.False(await GitService.ReadMatchesAsync(incomplete, "HEAD:", 3, matches, CancellationToken.None));
        Assert.Equal(2, matches.Count);
    }

    [Fact]
    public async Task SearchTextAsync_StopsAtLimitAndHandlesLongLinesAndSpacedPaths()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        var path = OperatingSystem.IsWindows() ? "中文 a (1).txt" : "中文 a\n(1).txt";
        var line = "needle " + new string('文', 10000);
        await File.WriteAllLinesAsync(Path.Combine(_repoDir, path), Enumerable.Repeat(line, 50));
        var result = await _git.SearchTextAsync(_repoDir, "needle", maxResults: 2);
        Assert.Equal(2, result.Count);
        Assert.Equal(path, result[0].FilePath);
        Assert.Equal(2, result[1].LineNumber);
        Assert.Equal(line, result[1].LineText);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _git.SearchTextAsync(_repoDir, "needle", ct: cancelled.Token));
    }

    [Fact]
    public async Task Preview_FoldedContentKeepsSnapshotAndBothSidesOfWhitespaceOnlyEdits()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        var file = new FileChangeItem("目录 名.txt", null, FileChangeStatus.Modified, false);
        var path = Path.Combine(_repoDir, file.Path);
        var text = Enumerable.Range(1, 14000).Select(i => $"line {i}").ToArray();
        await File.WriteAllLinesAsync(path, text);
        await _git.StageFileAsync(_repoDir, file);
        text[5000] = "  line 5001";
        text[8999] = "新内容";
        await File.WriteAllLinesAsync(path, text);

        var preview = await _git.GetFilePreviewAsync(_repoDir, new WorkingTreeTarget(), file, ignoreWhitespace: true,
            allowDeferredContext: true);
        Assert.Null(preview.DeferredContext);
        await File.WriteAllTextAsync(path, "changed again");
        Assert.Single(preview.Diff.Hunks);
        Assert.Equal("line 5001", preview.OldLines[5000]);
        Assert.Equal("  line 5001", preview.NewLines[5000]);
        Assert.Equal("新内容", preview.NewLines[8999]);
        Assert.Equal("line 14000", preview.NewLines[13999]);
    }

    [Fact]
    public async Task Preview_ReusesWholeAdditionAndDeletionWithoutKeepingSource()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        var path = Path.Combine(_repoDir, "empty.txt");
        var file = new FileChangeItem("empty.txt", null, FileChangeStatus.Modified, false);
        await File.WriteAllTextAsync(path, "");
        await _git.StageFileAsync(_repoDir, file);
        await File.WriteAllTextAsync(path, "one\ntwo\n");
        var added = await _git.GetFilePreviewAsync(_repoDir, new WorkingTreeTarget(), file);
        Assert.Empty(added.SourceContent);
        Assert.Empty(added.OldLines);
        Assert.Same(added.Diff.Hunks[0].Lines[1].Text, added.NewLines[1]);

        await _git.StageFileAsync(_repoDir, file);
        await File.WriteAllTextAsync(path, "");
        var deleted = await _git.GetFilePreviewAsync(_repoDir, new WorkingTreeTarget(), file);
        Assert.Empty(deleted.NewLines);
        Assert.Same(deleted.Diff.Hunks[0].Lines[1].Text, deleted.OldLines[1]);
    }

    [Fact]
    public async Task Preview_StagedEntryUsesHeadAndIndexEvenWithUnstagedEdits()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        var path = Path.Combine(_repoDir, "sample.txt");
        await File.WriteAllTextAsync(path, "head\n");
        (await _runner.RunAsync(_repoDir, ["add", "--", "sample.txt"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["-c", "user.name=Tester", "-c", "user.email=test@local",
            "commit", "-m", "initial"])).EnsureSuccess();
        await File.WriteAllTextAsync(path, "index\n");
        (await _runner.RunAsync(_repoDir, ["add", "--", "sample.txt"])).EnsureSuccess();
        await File.WriteAllTextAsync(path, "worktree\n");

        var status = await _git.GetWorkingTreeStatusAsync(_repoDir);
        var staged = Assert.Single(status.Staged);
        Assert.Equal(staged.Path, Assert.Single(status.Unstaged).Path);
        var target = new WorkingTreeTarget(StagedOnly: false);
        var preview = await _git.GetFilePreviewAsync(_repoDir, target, staged);
        Assert.Equal(["head", ""], preview.OldLines);
        Assert.Equal(["index", ""], preview.NewLines);
        var left = await _git.GetFilePreviewAsync(_repoDir, target, staged, sourceSide: DiffSide.Left);
        var right = await _git.GetFilePreviewAsync(_repoDir, target, staged, sourceSide: DiffSide.Right);
        Assert.Equal("head\n", left.SourceContent);
        Assert.Equal("index\n", right.SourceContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_SmallFileSharesUnchangedRangesAcrossHunks(bool trailingNewline)
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        var file = new FileChangeItem("中文 a.cs", null, FileChangeStatus.Modified, false);
        var path = Path.Combine(_repoDir, file.Path);
        var lines = Enumerable.Range(1, 120).Select(i => $"line {i}").ToList();
        var original = string.Join('\n', lines) + "\n";
        await File.WriteAllTextAsync(path, original);
        await _git.StageFileAsync(_repoDir, file);
        lines.InsertRange(15, ["插入 1", "插入 2"]);
        lines.RemoveRange(74, 3);
        var current = string.Join('\n', lines) + (trailingNewline ? "\n" : "");
        await File.WriteAllTextAsync(path, current);
        var preview = await _git.GetFilePreviewAsync(_repoDir, new WorkingTreeTarget(), file, allowDeferredContext: true);
        Assert.Null(preview.DeferredContext);
        Assert.True(preview.Diff.Hunks.Count >= 2);
        Assert.Equal(original.Split('\n'), preview.OldLines);
        Assert.Equal(current.Split('\n'), preview.NewLines);
        Assert.Same(preview.Diff.Hunks[0].Lines.First(l => l.Kind == DiffLineKind.Added).Text, preview.NewLines[15]);
    }

    [Fact]
    public async Task Preview_DeferredContextReadsPinnedBlobAfterIndexAndWorktreeChange()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        var file = new FileChangeItem("中文 (1).cs", null, FileChangeStatus.Modified, false);
        var path = Path.Combine(_repoDir, file.Path);
        var lines = Enumerable.Range(1, 16000).Select(i => $"行 {i}").ToList();
        await File.WriteAllLinesAsync(path, lines);
        await _git.StageFileAsync(_repoDir, file);
        lines.InsertRange(12, ["新行 1", "新行 2"]);
        lines[8500] = "改变";
        await File.WriteAllLinesAsync(path, lines);
        var preview = await _git.GetFilePreviewAsync(_repoDir, new WorkingTreeTarget(), file, allowDeferredContext: true);
        Assert.Empty(preview.OldLines);
        Assert.Empty(preview.NewLines);
        var context = Assert.IsType<DeferredDiffContext>(preview.DeferredContext);
        Assert.Equal(16000, context.OldLineCount);
        Assert.Equal(16002, context.NewLineCount);
        await File.WriteAllTextAsync(path, "replaced");
        await _git.StageFileAsync(_repoDir, file);
        Assert.Equal(["行 1", "行 2"], await context.ReadOldLinesAsync(1, 2, default));
        Assert.Equal(["行 15999", "行 16000"], await context.ReadOldLinesAsync(15999, 2, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            context.ReadOldLinesAsync(8000, 20, new CancellationToken(true)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoDir))
        {
            ForceDeleteDirectory(_repoDir);
        }
    }

    private static void ForceDeleteDirectory(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    [Fact]
    public async Task NavigationLookup_SearchAndSymbolsUseIndexForUnstagedLeftAndStagedRight()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        const string path = "文件 example.cs";
        var fullPath = Path.Combine(_repoDir, path);
        await File.WriteAllTextAsync(fullPath, "public class OnlyInIndex {}");
        (await _runner.RunAsync(_repoDir, ["add", "--", path])).EnsureSuccess();
        await File.WriteAllTextAsync(fullPath, "public class OnlyOnDisk {}");
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "new.cs"), "public class Untracked {}");
        var staged = new WorkingTreeTarget(true);
        Assert.Equal(staged, await _git.GetLookupTargetAsync(_repoDir, new WorkingTreeTarget(), DiffSide.Left));
        Assert.Equal(staged, await _git.GetLookupTargetAsync(_repoDir, staged, DiffSide.Right));
        Assert.Equal(new SingleCommitTarget("HEAD"), await _git.GetLookupTargetAsync(_repoDir, staged, DiffSide.Left));
        Assert.Equal(path, Assert.Single(await _git.ListRepositoryFilesAsync(_repoDir, indexOnly: true)));
        Assert.Equal(path, Assert.Single(await _git.SearchTextAsync(_repoDir, "OnlyInIndex", indexOnly: true)).FilePath);
        Assert.Empty(await _git.SearchTextAsync(_repoDir, "OnlyOnDisk", indexOnly: true));
        var symbols = new VonSense.Intelligence.TreeSitterSymbolService(_git);
        Assert.NotEmpty(await symbols.SearchSymbolsAsync(_repoDir, staged, "OnlyInIndex"));
        Assert.Empty(await symbols.SearchSymbolsAsync(_repoDir, staged, "OnlyOnDisk"));
        Assert.NotEmpty(await symbols.SearchSymbolsAsync(_repoDir, new WorkingTreeTarget(), "OnlyOnDisk"));
    }
}
