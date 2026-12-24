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
}
