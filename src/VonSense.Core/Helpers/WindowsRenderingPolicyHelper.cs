using System.Buffers.Binary;
using System.Runtime.InteropServices;
using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public enum WindowsRenderingPreference
{
    Auto,
    Software,
    Hardware,
    HighPerformanceGpu,
    PowerSavingGpu
}

public sealed record WindowsGraphicsAdapterInfo(
    ulong DedicatedVideoMemoryBytes,
    bool IsSoftwareDevice,
    bool IsHybridIntegrated,
    bool IsIndirectDisplay);

public static class WindowsRenderingPolicyHelper
{
    public const string RenderingModeEnvVar = "VONSENSE_RENDERING_MODE";

    // 只有显式 auto 才按主适配器决定是否改用软件渲染。
    public static WindowsRenderingPreference ResolvePreference(string? rawValue, bool hardwareAcceleration) =>
        ResolvePreference(rawValue, hardwareAcceleration
            ? WindowsRenderingModePreference.SystemDefault : WindowsRenderingModePreference.Software);

    public static WindowsRenderingPreference ResolvePreference(string? rawValue, WindowsRenderingModePreference saved)
    {
        var mode = ParseOverride(rawValue);
        if (mode != WindowsRenderingPreference.Auto ||
            string.Equals(rawValue?.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return mode;
        return saved switch
        {
            WindowsRenderingModePreference.Software => WindowsRenderingPreference.Software,
            WindowsRenderingModePreference.HighPerformanceGpu => WindowsRenderingPreference.HighPerformanceGpu,
            WindowsRenderingModePreference.PowerSavingGpu => WindowsRenderingPreference.PowerSavingGpu,
            _ => WindowsRenderingPreference.Hardware
        };
    }

    /// <summary>
    /// 专用显存低于 1 GiB 的主适配器通常为集成显卡（如 Intel UHD/Iris Xe 128 MiB、AMD APU 256~512 MiB）
    /// 或虚拟适配器；现代独立显卡专用显存通常 >= 2 GiB。
    /// </summary>
    public const ulong IntegratedDedicatedVideoMemoryThresholdBytes = 1024UL * 1024UL * 1024UL;

    public static WindowsRenderingPreference ParseOverride(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return WindowsRenderingPreference.Auto;
        }

        return rawValue.Trim().ToLowerInvariant() switch
        {
            "software" or "sw" or "cpu" => WindowsRenderingPreference.Software,
            "hardware" or "hw" or "gpu" or "angle" => WindowsRenderingPreference.Hardware,
            "high-performance" or "high_performance" => WindowsRenderingPreference.HighPerformanceGpu,
            "power-saving" or "power_saving" => WindowsRenderingPreference.PowerSavingGpu,
            _ => WindowsRenderingPreference.Auto
        };
    }

    public static bool ShouldUseSoftwareRendering(
        WindowsRenderingPreference preference,
        WindowsGraphicsAdapterInfo? primaryAdapter)
    {
        return preference switch
        {
            WindowsRenderingPreference.Software => true,
            WindowsRenderingPreference.Auto => primaryAdapter is not null && IsSharedMemoryOrVirtualAdapter(primaryAdapter),
            _ => false
        };
    }

    public static bool IsSharedMemoryOrVirtualAdapter(WindowsGraphicsAdapterInfo adapter)
    {
        return adapter.IsHybridIntegrated ||
               adapter.IsSoftwareDevice ||
               adapter.IsIndirectDisplay ||
               adapter.DedicatedVideoMemoryBytes < IntegratedDedicatedVideoMemoryThresholdBytes;
    }

    public static bool IsNativeX64(Architecture process, Architecture os) =>
        process == Architecture.X64 && os == Architecture.X64;

    public static bool IsRenderingAdapter(uint dxgiFlags, uint? adapterType)
    {
        const uint software = 2; // DXGI_ADAPTER_FLAG_REMOTE (1) 为保留位。
        const uint renderSupported = 1, softwareDevice = 1 << 2, indirectDisplay = 1 << 6;
        return (dxgiFlags & software) == 0 && (adapterType is not uint flags ||
            (flags & (renderSupported | softwareDevice | indirectDisplay)) == renderSupported);
    }

    public static int FindAdapterIndex(ulong luid, IReadOnlyList<byte[]?> deviceLuids)
    {
        for (var i = 0; i < deviceLuids.Count; i++)
        {
            if (deviceLuids[i] is { Length: 8 } bytes && BinaryPrimitives.ReadUInt64LittleEndian(bytes) == luid)
                return i;
        }
        return -1;
    }
}
