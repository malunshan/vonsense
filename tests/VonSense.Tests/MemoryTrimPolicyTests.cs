using VonSense.Core.Helpers;
using Xunit;

namespace VonSense.Tests;

public class MemoryTrimPolicyTests
{
    [Theory]
    [InlineData(true, 24, 0, 0, GCCollectionMode.Forced)]
    [InlineData(true, 127, 50, 100, GCCollectionMode.Forced)]
    [InlineData(true, 128, 50, 100, GCCollectionMode.Aggressive)]
    [InlineData(true, 24, 100, 100, GCCollectionMode.Aggressive)]
    [InlineData(false, 24, 0, 0, GCCollectionMode.Aggressive)]
    [InlineData(false, 24, 50, 100, GCCollectionMode.Aggressive)]
    [InlineData(false, 128, 101, 100, GCCollectionMode.Aggressive)]
    public void Select_AlwaysRequestsCollectionAfterClosingTabs(bool hasActiveTab, int heapMiB,
        long load, long threshold, GCCollectionMode expected)
    {
        var policy = MemoryTrimPolicy.Select(hasActiveTab, heapMiB * 1024L * 1024, load, threshold);
        Assert.Equal(expected, policy.Mode);
        Assert.Equal(!hasActiveTab, policy.DrainFinalizers);
    }

    [Fact]
    public void LastTab_UsesShorterDelayThanClosingAnIntermediateTab()
    {
        Assert.Equal(180, MemoryTrimPolicy.DelayMilliseconds(hasActiveTab: false));
        Assert.Equal(500, MemoryTrimPolicy.DelayMilliseconds(hasActiveTab: true));
    }

    [Theory]
    [InlineData(true, 24, 0, 0, GCCollectionMode.Forced)]
    [InlineData(true, 47, 50, 100, GCCollectionMode.Forced)]
    [InlineData(true, 48, 50, 100, GCCollectionMode.Aggressive)]
    [InlineData(true, 24, 100, 100, GCCollectionMode.Aggressive)]
    [InlineData(false, 24, 0, 0, GCCollectionMode.Aggressive)]
    public void Select_AfterRepoSwitch_DrainsFinalizersAndLowersCompactionThreshold(bool hasActiveTab, int heapMiB,
        long load, long threshold, GCCollectionMode expected)
    {
        var policy = MemoryTrimPolicy.Select(hasActiveTab, heapMiB * 1024L * 1024, load, threshold, repoSwitched: true);
        Assert.Equal(expected, policy.Mode);
        Assert.True(policy.DrainFinalizers);
    }
}
