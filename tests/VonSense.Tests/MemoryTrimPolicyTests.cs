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

    [Theory]
    [InlineData(-13, 135, 6, 129)]
    [InlineData(47, 50, 1, 49)]
    [InlineData(127, 135, 6, 129)]
    [InlineData(60, 20, 2, 60)]
    [InlineData(-5, 0, 0, 0)]
    [InlineData(-2, 10, 12, 0)]
    public void EstimateHeapBytes_GuardsAgainstNegativeOrUnderestimatedTotalMemory(
        int totalMiB, int heapMiB, int fragmentedMiB, int expectedMiB)
    {
        const long MiB = 1024L * 1024;
        var estimated = MemoryTrimPolicy.EstimateHeapBytes(totalMiB * MiB, heapMiB * MiB, fragmentedMiB * MiB);
        Assert.Equal(expectedMiB * MiB, estimated);
    }

    [Fact]
    public void Select_WithEstimatedHeapBytes_PreservesAggressiveModeWhenTotalMemoryUnderestimates()
    {
        const long MiB = 1024L * 1024;
        var repoSwitchHeap = MemoryTrimPolicy.EstimateHeapBytes(47 * MiB, 50 * MiB, 1 * MiB);
        var repoSwitchPolicy = MemoryTrimPolicy.Select(true, repoSwitchHeap, 50, 100, repoSwitched: true);
        Assert.Equal(GCCollectionMode.Aggressive, repoSwitchPolicy.Mode);
        Assert.True(repoSwitchPolicy.DrainFinalizers);

        var tabCloseHeap = MemoryTrimPolicy.EstimateHeapBytes(-13 * MiB, 135 * MiB, 6 * MiB);
        var tabClosePolicy = MemoryTrimPolicy.Select(true, tabCloseHeap, 50, 100, repoSwitched: false);
        Assert.Equal(GCCollectionMode.Aggressive, tabClosePolicy.Mode);
        Assert.False(tabClosePolicy.DrainFinalizers);
    }
}
