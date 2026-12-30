using VonSense.Core.Helpers;
using VonSense.Core.Models;
using VonSense.Intelligence.Signals;
using Xunit;

namespace VonSense.Tests;

public sealed class ProjectEvidenceNavigationTests
{
    [Theory]
    [InlineData(ProjectMapSnapshotSideKind.Commit,"commit:abc")]
    [InlineData(ProjectMapSnapshotSideKind.Index,"working-tree:staged")]
    [InlineData(ProjectMapSnapshotSideKind.WorkingDisk,"working-tree:unstaged")]
    public void UsesSnapshot(ProjectMapSnapshotSideKind kind,string expected)
    {
        var key = new ProjectMapSnapshotKey("repo","target",ProjectMapSnapshotSideKind.Empty,null,kind,"abc");
        Assert.Equal(expected,ProjectEvidenceNavigation.Resolve(key).TargetKey);
    }
}
