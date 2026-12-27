using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public sealed class TabNavigationHelperTests
{
    private static readonly WorkingTreeTarget Work = new();

    [Fact]
    public void Subtitles_UseShortestUniqueParentAndDisambiguateOnlySharedTargets()
    {
        var labels = TabNavigationHelper.Subtitles([
            ("src/util/A.cs", Work), ("test/util/A.cs", Work), ("lib/A.cs", Work),
            ("A.cs", Work), ("lib/B.cs", Work), ("lib/A.cs", new SingleCommitTarget("fedcba987"))
        ]);
        Assert.Equal("src/util", labels[0]);
        Assert.Equal("test/util", labels[1]);
        Assert.Equal("lib · " + Work.DisplayTitle, labels[2]);
        Assert.Equal("/", labels[3]);
        Assert.Empty(labels[4]);
        Assert.Equal("lib · fedcba9", labels[5]);
        var nested = TabNavigationHelper.Subtitles([("util/A", Work), ("src/util/A", Work)]);
        Assert.Equal(new[] { "/util", "src/util" }, nested);
        var samePrefix = TabNavigationHelper.Subtitles([
            ("A", new SingleCommitTarget("aaaaaaa1")), ("A", new SingleCommitTarget("aaaaaaa2"))]);
        Assert.NotEqual(samePrefix[0], samePrefix[1]);
    }

    [Fact]
    public void Mru_CyclesFrozenOrderUntilReleaseAndDoesNotPushPositionHistory()
    {
        var history = new NavigationHistory();
        var mru = new TabMru<string>();
        history.Push(new(Work, "A", CodeViewMode.Source, 70));
        history.Push(new(Work, "B", CodeViewMode.Diff, 30));
        mru.Activate("A");
        mru.Activate("B");
        mru.Activate("C");
        Assert.Equal("B", mru.Next("C", false));
        mru.Activate("B", true);
        Assert.Equal("A", mru.Next("B", false));
        mru.Activate("A", true);
        Assert.Equal("B", mru.Next("A", true));
        Assert.Equal("C", mru.Next("A", false));
        mru.EndCycle();
        Assert.Equal("B", mru.Next("A", false));
        mru.Remove("B");
        Assert.Equal("C", mru.Next("A", false));
        Assert.Equal("B", history.Current?.FilePath);
        Assert.Equal(70, history.GoBack()?.LineNumber);
        mru.Clear();
        Assert.Null(mru.Next("C", false));
    }

    [Theory]
    [InlineData(true, false, null, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, null, false)]
    public void Preview_ExplicitKeepAndExistingPermanentTabsWin(bool requested, bool keep, bool? previous, bool expected) =>
        Assert.Equal(expected, TabNavigationHelper.UsePreview(requested, keep, previous));

    [Theory]
    [InlineData(FileChangeStatus.Renamed, "from.cs")]
    [InlineData(FileChangeStatus.Untracked, null)]
    [InlineData(FileChangeStatus.Deleted, null)]
    public void Location_PreservesChangeAndSeparatesSnapshotsFromTabKeys(FileChangeStatus status, string? old)
    {
        var session = Guid.NewGuid();
        var change = new FileChangeItem("to.cs", old, status, false);
        var location = NavigationLocation.ForFile(session, Work, change, CodeViewMode.Source, 91, DiffSide.Left);
        Assert.Same(change, TabNavigationHelper.ResolveFile(location));
        Assert.Same(change, TabNavigationHelper.ResolveFile(location with { File = null }, change));
        Assert.Same(change, TabNavigationHelper.ResolveFile(location with
            { File = new("to.cs", null, FileChangeStatus.Unchanged, false) }, change));
        Assert.Equal(old ?? change.Path, location.Snapshot.OriginalPath);
        Assert.True(TabNavigationHelper.Matches(Work, change, location with { Side = DiffSide.Right }));
        Assert.False(TabNavigationHelper.Matches(new WorkingTreeTarget(true), change, location));
        Assert.False(TabNavigationHelper.Matches(Work, change, location with { FilePath = "other.cs" }));
        Assert.NotEqual(location.Snapshot, (location with { Side = DiffSide.Right }).Snapshot);
        Assert.NotEqual(location.Snapshot, (location with { RepositorySession = Guid.NewGuid() }).Snapshot);
        var parent = location with { ViewMode = CodeViewMode.Blame, Blame = new("123abc", "previous.cs", []) };
        Assert.Equal("previous.cs", parent.Snapshot.OriginalPath);
        Assert.NotEqual(parent.Snapshot, location.Snapshot);
        var history = new NavigationHistory();
        history.Push(location);
        history.Push(parent);
        Assert.Same(change, history.GoBack()?.File);
        Assert.Equal(parent, history.GoForward());
    }

    [Fact]
    public void Viewport_OnlyAnExplicitLineOverridesIndependentScrollAndCaret()
    {
        var anchor = new ReadingViewportAnchor(207, 4.5, 11, 1, 2);
        Assert.Same(anchor, TabNavigationHelper.SelectAnchor(null, anchor));
        Assert.Null(TabNavigationHelper.SelectAnchor(1, anchor));
        Assert.Null(TabNavigationHelper.SelectAnchor(305, anchor));
    }
}
