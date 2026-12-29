using System.Runtime.InteropServices;
using VonSense.Core.Models;
using VonSense.Core.Helpers;
using Xunit;

namespace VonSense.Tests;

public sealed class WindowsRenderingPolicyHelperTests
{
    [Theory]
    [InlineData(null, false, WindowsRenderingPreference.Software)]
    [InlineData(null, true, WindowsRenderingPreference.Hardware)]
    [InlineData("invalid", false, WindowsRenderingPreference.Software)]
    [InlineData("gpu", false, WindowsRenderingPreference.Hardware)]
    [InlineData("sw", true, WindowsRenderingPreference.Software)]
    [InlineData(" AUTO ", false, WindowsRenderingPreference.Auto)]
    public void ResolvePreference_OverridesOnlyWithExplicitMode(string? value, bool enabled, WindowsRenderingPreference expected)
    {
        Assert.Equal(expected, WindowsRenderingPolicyHelper.ResolvePreference(value, enabled));
    }

    [Theory]
    [InlineData(null, WindowsRenderingPreference.Auto)]
    [InlineData("", WindowsRenderingPreference.Auto)]
    [InlineData("   ", WindowsRenderingPreference.Auto)]
    [InlineData("auto", WindowsRenderingPreference.Auto)]
    [InlineData("unknown", WindowsRenderingPreference.Auto)]
    [InlineData("software", WindowsRenderingPreference.Software)]
    [InlineData("SW", WindowsRenderingPreference.Software)]
    [InlineData("cpu", WindowsRenderingPreference.Software)]
    [InlineData("hardware", WindowsRenderingPreference.Hardware)]
    [InlineData("GPU", WindowsRenderingPreference.Hardware)]
    [InlineData("angle", WindowsRenderingPreference.Hardware)]
    public void ParseOverride_RecognizesExpectedModes(string? raw, WindowsRenderingPreference expected)
    {
        Assert.Equal(expected, WindowsRenderingPolicyHelper.ParseOverride(raw));
    }

    [Fact]
    public void AutoMode_UsesSoftwareForHybridIntegratedLaptopGpu()
    {
        // 双显卡笔记本集成显卡：即便 BIOS 分配了 2 GiB 专用显存，仍应判定为共享内存核显
        var hybridIntegrated = new WindowsGraphicsAdapterInfo(
            DedicatedVideoMemoryBytes: 2UL * 1024 * 1024 * 1024,
            IsSoftwareDevice: false,
            IsHybridIntegrated: true,
            IsIndirectDisplay: false);

        Assert.True(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Auto,
            hybridIntegrated));
    }

    [Fact]
    public void AutoMode_UsesSoftwareForLowDedicatedVramIntegratedGpu()
    {
        // 单核显轻薄本（如 Intel Iris Xe 128 MiB、AMD APU 284 MiB）
        var integrated = new WindowsGraphicsAdapterInfo(
            DedicatedVideoMemoryBytes: 284UL * 1024 * 1024,
            IsSoftwareDevice: false,
            IsHybridIntegrated: false,
            IsIndirectDisplay: false);

        Assert.True(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Auto,
            integrated));
    }

    [Fact]
    public void AutoMode_UsesSoftwareForSoftwareOrIndirectDisplayAdapter()
    {
        var softwareAdapter = new WindowsGraphicsAdapterInfo(0, true, false, false);
        var indirectAdapter = new WindowsGraphicsAdapterInfo(4UL * 1024 * 1024 * 1024, false, false, true);

        Assert.True(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Auto,
            softwareAdapter));
        Assert.True(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Auto,
            indirectAdapter));
    }

    [Fact]
    public void AutoMode_KeepsHardwareForDiscreteDesktopGpu()
    {
        var discrete = new WindowsGraphicsAdapterInfo(
            DedicatedVideoMemoryBytes: 8UL * 1024 * 1024 * 1024,
            IsSoftwareDevice: false,
            IsHybridIntegrated: false,
            IsIndirectDisplay: false);

        Assert.False(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Auto,
            discrete));
    }

    [Fact]
    public void AutoMode_FallsBackToHardwareWhenAdapterProbeUnavailable()
    {
        Assert.False(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Auto,
            null));
    }

    [Fact]
    public void ExplicitOverrides_TakePrecedenceOverAdapterDetection()
    {
        var discrete = new WindowsGraphicsAdapterInfo(8UL * 1024 * 1024 * 1024, false, false, false);
        var integrated = new WindowsGraphicsAdapterInfo(256UL * 1024 * 1024, false, true, false);

        Assert.True(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Software,
            discrete));
        Assert.False(WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(
            WindowsRenderingPreference.Hardware,
            integrated));
    }

    [Theory]
    [InlineData(" HIGH-PERFORMANCE ", WindowsRenderingPreference.HighPerformanceGpu)]
    [InlineData("high_performance", WindowsRenderingPreference.HighPerformanceGpu)]
    [InlineData("power-saving", WindowsRenderingPreference.PowerSavingGpu)]
    [InlineData("POWER_SAVING", WindowsRenderingPreference.PowerSavingGpu)]
    [InlineData("hw", WindowsRenderingPreference.Hardware)]
    [InlineData("angle", WindowsRenderingPreference.Hardware)]
    [InlineData("cpu", WindowsRenderingPreference.Software)]
    [InlineData(" auto ", WindowsRenderingPreference.Auto)]
    public void ExplicitOverrideWinsOverAllSavedModes(string raw, WindowsRenderingPreference expected)
    {
        Assert.Equal(expected, WindowsRenderingPolicyHelper.ParseOverride(raw));
        foreach (var saved in Enum.GetValues<WindowsRenderingModePreference>())
            Assert.Equal(expected, WindowsRenderingPolicyHelper.ResolvePreference(raw, saved));
    }

    [Theory]
    [InlineData(WindowsRenderingModePreference.SystemDefault, WindowsRenderingPreference.Hardware)]
    [InlineData(WindowsRenderingModePreference.HighPerformanceGpu, WindowsRenderingPreference.HighPerformanceGpu)]
    [InlineData(WindowsRenderingModePreference.PowerSavingGpu, WindowsRenderingPreference.PowerSavingGpu)]
    [InlineData(WindowsRenderingModePreference.Software, WindowsRenderingPreference.Software)]
    public void MissingOrInvalidOverridePreservesPreference(WindowsRenderingModePreference saved, WindowsRenderingPreference expected)
    {
        foreach (var raw in new[] { null, " ", "typo" })
            Assert.Equal(expected, WindowsRenderingPolicyHelper.ResolvePreference(raw, saved));
        Assert.Equal(saved == WindowsRenderingModePreference.Software,
            WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(expected, new(0, true, true, true)));
    }

    [Theory]
    [InlineData(Architecture.X64, Architecture.X64, true)]
    [InlineData(Architecture.X64, Architecture.Arm64, false)]
    [InlineData(Architecture.Arm64, Architecture.Arm64, false)]
    [InlineData(Architecture.X86, Architecture.X64, false)]
    public void OnlyNativeX64SupportsSelection(Architecture process, Architecture os, bool supported) =>
        Assert.Equal(supported, WindowsRenderingPolicyHelper.IsNativeX64(process, os));

    [Fact]
    public void AdapterFilterPreservesRenderOnlyAndIntegratedGpus()
    {
        Assert.True(WindowsRenderingPolicyHelper.IsRenderingAdapter(0, 0x232B));
        Assert.True(WindowsRenderingPolicyHelper.IsRenderingAdapter(0, 0x2313));
        Assert.True(WindowsRenderingPolicyHelper.IsRenderingAdapter(1, 1));
        Assert.True(WindowsRenderingPolicyHelper.IsRenderingAdapter(0, null));
        Assert.False(WindowsRenderingPolicyHelper.IsRenderingAdapter(2, null));
        Assert.False(WindowsRenderingPolicyHelper.IsRenderingAdapter(0, 0x105));
        Assert.False(WindowsRenderingPolicyHelper.IsRenderingAdapter(0, 0x343));
        Assert.False(WindowsRenderingPolicyHelper.IsRenderingAdapter(0, 2));
    }

    [Fact]
    public void MatchUsesExactLittleEndianLuidAndOriginalIndex()
    {
        byte[] integrated = [10, 49, 1, 0, 0, 0, 0, 0];
        byte[] discrete = [27, 81, 1, 0, 0, 0, 0, 128];
        byte[]?[] list = [integrated, null, discrete, [], discrete[..7], [.. discrete, 0]];
        Assert.Equal(2, WindowsRenderingPolicyHelper.FindAdapterIndex(0x800000000001511B, list));
        Assert.Equal(0, WindowsRenderingPolicyHelper.FindAdapterIndex(0x1310A, list));
        Assert.Equal(-1, WindowsRenderingPolicyHelper.FindAdapterIndex(0x800000000001511B, list[3..]));
        Assert.Equal(-1, WindowsRenderingPolicyHelper.FindAdapterIndex(0x1511B, list));
        Assert.Equal(-1, WindowsRenderingPolicyHelper.FindAdapterIndex(0, []));
    }
}
