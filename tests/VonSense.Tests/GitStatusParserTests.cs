using VonSense.Core.Models;
using VonSense.Git.Parsers;
using Xunit;

namespace VonSense.Tests;

public class GitStatusParserTests
{
    [Fact]
    public void Parse_ShouldHandleBranchDualStateRenameUntrackedAndSubmodule()
    {
        var raw = string.Join('\0',
            "# branch.oid abc123",
            "# branch.head main",
            "# branch.upstream origin/main",
            "# branch.ab +2 -1",
            "1 MM N... 100644 100644 100644 aaa bbb src/中文 目录/Program.cs",
            "2 R. N... 100644 100644 100644 aaa bbb R100 src/NewName.cs",
            "src/OldName.cs",
            "1 .M S.M. 160000 160000 160000 ccc ccc libs/submod",
            "? untracked/笔记.txt",
            "");

        var numstat = new Dictionary<(string Path, bool IsStaged), (int Adds, int Dels)>
        {
            [("src/中文 目录/Program.cs", true)] = (5, 2),
            [("src/中文 目录/Program.cs", false)] = (3, 1),
            [("src/NewName.cs", true)] = (0, 0)
        };

        var status = GitStatusParser.Parse(raw, numstat);

        Assert.Equal("main", status.CurrentBranch);
        Assert.Equal("origin/main", status.UpstreamBranch);
        Assert.Equal(2, status.Ahead);
        Assert.Equal(1, status.Behind);

        Assert.Equal(2, status.Staged.Count);
        Assert.Contains(status.Staged, f => f.Path == "src/中文 目录/Program.cs" && f.Additions == 5 && f.Deletions == 2);
        Assert.Contains(status.Staged, f => f.Path == "src/NewName.cs" && f.OldPath == "src/OldName.cs" && f.Status == FileChangeStatus.Renamed);

        Assert.Equal(2, status.Unstaged.Count);
        Assert.Contains(status.Unstaged, f => f.Path == "src/中文 目录/Program.cs" && f.Additions == 3 && f.Deletions == 1);
        Assert.Contains(status.Unstaged, f => f.Path == "libs/submod" && f.Status == FileChangeStatus.Submodule);

        Assert.Single(status.Untracked);
        Assert.Equal("untracked/笔记.txt", status.Untracked[0].Path);
        Assert.Equal(FileChangeStatus.Untracked, status.Untracked[0].Status);
    }

    [Fact]
    public void UnmergedFileKeepsConflictStatus()
    {
        var status = GitStatusParser.Parse("u UU N... 100644 100644 100644 100644 aaa bbb ccc src/冲突 文件.py\0");
        var file = Assert.Single(status.Unstaged);
        Assert.Equal("src/冲突 文件.py", file.Path);
        Assert.Equal(FileChangeStatus.Conflicted, file.Status);
    }
}
