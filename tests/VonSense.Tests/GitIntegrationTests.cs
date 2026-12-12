using VonSense.Core.Models;
using VonSense.Git;
using Xunit;

namespace VonSense.Tests;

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
}
