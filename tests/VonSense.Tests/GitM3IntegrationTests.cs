using System.Diagnostics;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using Xunit;

namespace VonSense.Tests;

[Collection("Localization")]
public sealed class GitM3IntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly GitService _git = new();

    public GitM3IntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"vonsense-gitm3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task CommitRangeTarget_AggregatesChangesAcrossMultipleCommits()
    {
        var repo = InitRepo("range-repo");
        WriteFile(repo, "a.txt", "v1\n");
        var c1 = CommitAll(repo, "c1");

        WriteFile(repo, "a.txt", "v2\n");
        WriteFile(repo, "b.txt", "new b\n");
        var c2 = CommitAll(repo, "c2");

        WriteFile(repo, "c.txt", "new c\n");
        var c3 = CommitAll(repo, "c3");

        var range = new CommitRangeTarget(c1, c3);
        var files = await _git.GetTargetFilesAsync(repo, range);

        Assert.Contains(files, f => f.Path == "a.txt" && f.Status == FileChangeStatus.Modified);
        Assert.Contains(files, f => f.Path == "b.txt" && f.Status == FileChangeStatus.Added);
        Assert.Contains(files, f => f.Path == "c.txt" && f.Status == FileChangeStatus.Added);

        var aItem = files.First(f => f.Path == "a.txt");
        var diff = await _git.GetFileDiffAsync(repo, range, aItem);
        Assert.NotEmpty(diff.Hunks);

        var left = await _git.GetFileContentAsync(repo, range, "a.txt", DiffSide.Left);
        var right = await _git.GetFileContentAsync(repo, range, "a.txt", DiffSide.Right);
        Assert.Contains("v1", left);
        Assert.Contains("v2", right);
    }

    [Fact]
    public async Task BranchCompareAndSwitch_SupportsThreeDotTwoDotAndSwitch()
    {
        var repo = InitRepo("branch-repo");
        WriteFile(repo, "base.txt", "base\n");
        CommitAll(repo, "init");

        var baseBranch = (await _git.GetWorkingTreeStatusAsync(repo)).CurrentBranch;
        RunGit(repo, "checkout", "-b", "feature/ui");
        WriteFile(repo, "feat.txt", "feature line\n");
        CommitAll(repo, "add feature");

        RunGit(repo, "checkout", baseBranch);
        WriteFile(repo, "main_only.txt", "main change\n");
        CommitAll(repo, "main progress");

        var branches = await _git.GetBranchesAsync(repo);
        Assert.Contains(branches, b => b.Name == baseBranch && b.IsCurrent);
        Assert.Contains(branches, b => b.Name == "feature/ui" && !b.IsCurrent);

        var threeDot = new BranchCompareTarget(baseBranch, "feature/ui", ThreeDot: true);
        var threeDotFiles = await _git.GetTargetFilesAsync(repo, threeDot);
        Assert.Single(threeDotFiles);
        Assert.Equal("feat.txt", threeDotFiles[0].Path);

        var twoDot = new BranchCompareTarget(baseBranch, "feature/ui", ThreeDot: false);
        var twoDotFiles = await _git.GetTargetFilesAsync(repo, twoDot);
        Assert.Contains(twoDotFiles, f => f.Path == "main_only.txt" && f.Status == FileChangeStatus.Deleted);
        Assert.Contains(twoDotFiles, f => f.Path == "feat.txt" && f.Status == FileChangeStatus.Added);

        await _git.SwitchBranchAsync(repo, "feature/ui");
        var statusAfter = await _git.GetWorkingTreeStatusAsync(repo);
        Assert.Equal("feature/ui", statusAfter.CurrentBranch);
    }

    [Fact]
    public async Task BinaryDiff_PreviewsOnlyTheSelectedSideAcrossWorktreeAndHistory()
    {
        var repo = InitRepo("mixed");
        var text = new string('x', 8191) + "中文";
        var file = new FileChangeItem("mixed.dat", null, FileChangeStatus.Modified, false);
        WriteFile(repo, file.Path, text);
        CommitAll(repo, "text");
        await File.WriteAllBytesAsync(Path.Combine(repo, file.Path), new byte[1024 * 1024]);
        await CheckAsync(new WorkingTreeTarget(), DiffSide.Left);
        var binary = CommitAll(repo, "binary");
        await CheckAsync(new SingleCommitTarget(binary), DiffSide.Left);
        WriteFile(repo, file.Path, text);
        await CheckAsync(new WorkingTreeTarget(), DiffSide.Right);
        var restored = CommitAll(repo, "text again");
        await CheckAsync(new SingleCommitTarget(restored), DiffSide.Right);

        async Task CheckAsync(ReviewTarget target, DiffSide textSide)
        {
            var source = await _git.GetFilePreviewAsync(repo, target, file, sourceSide: textSide);
            Assert.True(source.Diff.IsBinary);
            Assert.Equal(text, source.SourceContent);
            var binarySide = textSide == DiffSide.Left ? DiffSide.Right : DiffSide.Left;
            var other = await _git.GetFilePreviewAsync(repo, target, file, sourceSide: binarySide);
            Assert.Equal(AppLocalization.GetString("Git_BinaryPreviewUnavailable"), other.SourceContent);
        }
    }

    [Fact]
    public async Task StashPreview_ProbesUntrackedBinaryAndPreservesTextAcrossProbeBoundary()
    {
        var repo = InitRepo("stash-preview");
        WriteFile(repo, "tracked.txt", "original");
        CommitAll(repo, "init");
        var text = new string('a', 8191) + "跨界";
        WriteFile(repo, "new.txt", text);
        await File.WriteAllBytesAsync(Path.Combine(repo, "new.bin"), new byte[1024 * 1024]);
        await _git.CreateStashAsync(repo, "preview", includeUntracked: true);
        var target = new StashTarget("stash@{0}", "preview");
        var files = await _git.GetTargetFilesAsync(repo, target);
        var binary = await _git.GetFilePreviewAsync(repo, target, files.Single(f => f.Path == "new.bin"),
            sourceSide: DiffSide.Right);
        Assert.True(binary.Diff.IsBinary);
        Assert.Empty(binary.Diff.Hunks);
        Assert.Equal(AppLocalization.GetString("Git_BinaryPreviewUnavailable"), binary.SourceContent);
        var source = await _git.GetFilePreviewAsync(repo, target, files.Single(f => f.Path == "new.txt"),
            sourceSide: DiffSide.Right);
        Assert.Equal(text, source.SourceContent);
    }

    [Fact]
    public async Task StashLifecycle_IncludesUntrackedFilesAndApplyPopDrop()
    {
        var repo = InitRepo("stash-repo");
        WriteFile(repo, "tracked.txt", "original\n");
        CommitAll(repo, "init");

        WriteFile(repo, "tracked.txt", "modified\n");
        WriteFile(repo, "untracked.txt", "scratch content\n");

        await _git.CreateStashAsync(repo, "wip test stash", includeUntracked: true);
        var stashes = await _git.GetStashesAsync(repo);
        Assert.Single(stashes);
        Assert.Equal("stash@{0}", stashes[0].RefName);
        Assert.Contains("wip test stash", stashes[0].Message);

        var target = new StashTarget(stashes[0].RefName, stashes[0].Message);
        var files = await _git.GetTargetFilesAsync(repo, target);
        Assert.Contains(files, f => f.Path == "tracked.txt");
        Assert.Contains(files, f => f.Path == "untracked.txt" && f.Status == FileChangeStatus.Untracked);

        var untrackedItem = files.First(f => f.Path == "untracked.txt");
        var untrackedDiff = await _git.GetFileDiffAsync(repo, target, untrackedItem);
        Assert.NotEmpty(untrackedDiff.Hunks);
        var rightContent = await _git.GetFileContentAsync(repo, target, "untracked.txt", DiffSide.Right);
        Assert.Contains("scratch content", rightContent);

        await _git.ApplyStashAsync(repo, stashes[0]);
        Assert.True(File.Exists(Path.Combine(repo, "untracked.txt")));
        Assert.Single(await _git.GetStashesAsync(repo));

        await _git.DropStashAsync(repo, stashes[0]);
        Assert.Empty(await _git.GetStashesAsync(repo));

        await _git.CreateStashAsync(repo, "pop stash", includeUntracked: true);
        Assert.False(File.Exists(Path.Combine(repo, "untracked.txt")));
        await _git.PopStashAsync(repo, Assert.Single(await _git.GetStashesAsync(repo)));
        Assert.True(File.Exists(Path.Combine(repo, "untracked.txt")));
        Assert.Empty(await _git.GetStashesAsync(repo));
    }

    [Fact]
    public async Task Stash_ReusedSlotRejectsMutationsAndKeepsPreviewPinned()
    {
        var repo = InitRepo("reused-stash");
        WriteFile(repo, "file.txt", "base");
        CommitAll(repo, "initial");
        WriteFile(repo, "file.txt", "first");
        WriteFile(repo, "scratch.txt", "extra");
        await _git.CreateStashAsync(repo, "same name");
        var first = Assert.Single(await _git.GetStashesAsync(repo));
        Assert.Equal(RunGit(repo, "rev-parse", "refs/stash").Trim(), first.Sha);
        var target = new StashTarget(first.RefName, first.Message, first.Sha);

        WriteFile(repo, "file.txt", "second");
        RunGit(repo, "stash", "push", "-m", "same name");
        var current = await _git.GetStashesAsync(repo);
        Assert.Equal(first.RefName, current[0].RefName);
        Assert.NotEqual(first.Sha, current[0].Sha);
        Assert.Equal(first.Sha, current[1].Sha);
        Assert.Equal("first", await _git.GetFileContentAsync(repo, target, "file.txt"));
        var files = await _git.GetTargetFilesAsync(repo, target);
        var extra = files.Single(f => f.Path == "scratch.txt");
        Assert.Equal("extra", (await _git.GetFilePreviewAsync(repo, target, extra, sourceSide: DiffSide.Right)).SourceContent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _git.ApplyStashAsync(repo, first));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _git.PopStashAsync(repo, first));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _git.DropStashAsync(repo, first));
        Assert.Equal(current, await _git.GetStashesAsync(repo));
        Assert.Equal("base", File.ReadAllText(Path.Combine(repo, "file.txt")));
        await _git.DropStashAsync(repo, current[1]);
        Assert.Equal(current[0].Sha, Assert.Single(await _git.GetStashesAsync(repo)).Sha);
    }

    [Fact]
    public async Task Stash_PopConflictRetainsOriginalEntry()
    {
        var repo = InitRepo("stash-conflict");
        WriteFile(repo, "file.txt", "base\n");
        CommitAll(repo, "initial");
        WriteFile(repo, "file.txt", "stashed\n");
        await _git.CreateStashAsync(repo, "conflict");
        var stash = Assert.Single(await _git.GetStashesAsync(repo));
        WriteFile(repo, "file.txt", "other\n");
        CommitAll(repo, "conflicting edit");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _git.PopStashAsync(repo, stash));
        Assert.Equal(stash, Assert.Single(await _git.GetStashesAsync(repo)));
    }

    [Fact]
    public async Task Blame_ParsesPreviousCommitAndReblameParent()
    {
        var repo = InitRepo("blame-repo");
        WriteFile(repo, "logic.txt", "alpha = 1\nbeta = 2\n");
        var c1 = CommitAll(repo, "initial commit");

        WriteFile(repo, "logic.txt", "alpha = 99\nbeta = 2\n");
        CommitAll(repo, "update alpha");

        var headBlame = await _git.GetBlameAsync(repo, "HEAD", "logic.txt");
        Assert.Equal(2, headBlame.Lines.Count);
        var firstLine = headBlame.Lines[0];
        Assert.Equal(c1, firstLine.PreviousCommitSha);
        Assert.Equal("logic.txt", firstLine.PreviousFilePath);

        var parentBlame = await _git.GetBlameAsync(repo, firstLine.PreviousCommitSha, firstLine.PreviousFilePath!);
        Assert.Equal("alpha = 1", parentBlame.Lines[0].Content);
        Assert.Equal(c1, parentBlame.Lines[0].CommitSha);
    }

    [Fact]
    public async Task SubmoduleDiffSummary_ParsesPointerBumpAndInternalCommits()
    {
        var subRepo = InitRepo("sub-origin");
        WriteFile(subRepo, "lib.txt", "v1\n");
        var subC1 = CommitAll(subRepo, "sub init");

        var parentRepo = InitRepo("super-repo");
        WriteFile(parentRepo, "README.md", "root\n");
        CommitAll(parentRepo, "root init");

        RunGit(parentRepo, "-c", "protocol.file.allow=always", "submodule", "add", subRepo, "deps/sub");
        CommitAll(parentRepo, "add submodule");

        var subWorkDir = Path.Combine(parentRepo, "deps", "sub");
        RunGit(subWorkDir, "config", "user.name", "VonSense Tester");
        RunGit(subWorkDir, "config", "user.email", "tester@vonsense.local");
        WriteFile(subWorkDir, "lib.txt", "v2\n");
        var subC2 = CommitAll(subWorkDir, "sub feat");

        var status = await _git.GetWorkingTreeStatusAsync(parentRepo);
        var subChange = status.Unstaged.FirstOrDefault(f => f.Path == "deps/sub");
        Assert.NotNull(subChange);

        var summary = await _git.GetSubmoduleDiffSummaryAsync(
            parentRepo,
            new WorkingTreeTarget(StagedOnly: false),
            subChange!);
        var diff = await _git.GetFileDiffAsync(parentRepo, new WorkingTreeTarget(), subChange);
        var fromHeaders = await _git.GetSubmoduleDiffSummaryAsync(parentRepo,
            diff with { Status = FileChangeStatus.Modified });
        Assert.Equal(subC2, fromHeaders?.NewSha);
        Assert.Null(await _git.GetSubmoduleDiffSummaryAsync(parentRepo,
            diff with { Status = FileChangeStatus.Modified, RawFileHeaders = [] }));
        Assert.NotNull(summary);
        Assert.Equal(subC1, summary!.OldSha);
        Assert.Equal(subC2, summary.NewSha);
        Assert.NotNull(summary.Commits);
        Assert.Contains(summary.Commits!, c => c.Contains("sub feat", StringComparison.Ordinal));
    }

    private string InitRepo(string name)
    {
        var dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        RunGit(dir, "init", "-b", "main");
        RunGit(dir, "config", "user.name", "VonSense Tester");
        RunGit(dir, "config", "user.email", "tester@vonsense.local");
        return dir;
    }

    private static void WriteFile(string repo, string relPath, string content)
    {
        var full = Path.Combine(repo, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static string CommitAll(string repo, string message)
    {
        RunGit(repo, "add", "-A");
        RunGit(repo, "commit", "-m", message);
        return RunGit(repo, "rev-parse", "HEAD").Trim();
    }

    private static string RunGit(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        }

        return stdout;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }
}
