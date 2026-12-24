namespace VonSense.Core.Helpers;

public enum WindowsRenderingPreference
{
    Auto,
    Software,
    Hardware
}

public sealed record WindowsGraphicsAdapterInfo(
    ulong DedicatedVideoMemoryBytes,
    bool IsSoftwareDevice,
    bool IsHybridIntegrated,
    bool IsIndirectDisplay);

/// <summary>
/// Windows 渲染后端选择策略：在集成显卡（UMA 共享系统内存）或虚拟/软件适配器上优先使用
/// 软件光栅化，避免 ANGLE/D3D11 驱动将大量 Write-Combined 显存池计入进程私有工作集；
/// 在独立显卡上保持硬件加速。
/// </summary>
public static class WindowsRenderingPolicyHelper
{
    public const string RenderingModeEnvVar = "VONSENSE_RENDERING_MODE";

    // 只有显式指定 auto 才探测显卡。未设置或拼写错误时遵循用户保存的开关。
    public static WindowsRenderingPreference ResolvePreference(string? rawValue, bool hardwareAcceleration)
    {
        var mode = ParseOverride(rawValue);
        if (mode != WindowsRenderingPreference.Auto ||
            string.Equals(rawValue?.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return mode;
        return hardwareAcceleration ? WindowsRenderingPreference.Hardware : WindowsRenderingPreference.Software;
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
            WindowsRenderingPreference.Hardware => false,
            _ => primaryAdapter is not null && IsSharedMemoryOrVirtualAdapter(primaryAdapter)
        };
    }

    public static bool IsSharedMemoryOrVirtualAdapter(WindowsGraphicsAdapterInfo adapter)
    {
        return adapter.IsHybridIntegrated ||
               adapter.IsSoftwareDevice ||
               adapter.IsIndirectDisplay ||
               adapter.DedicatedVideoMemoryBytes < IntegratedDedicatedVideoMemoryThresholdBytes;
    }
}
