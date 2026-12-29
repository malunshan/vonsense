using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Platform;
using VonSense.Core.Models;
using VonSense.Core.Helpers;

namespace VonSense.App.Services;

/// <summary>
/// 轻量级 Windows 主显示适配器探测与渲染选项构造。
/// 使用 DXGI 原生 vtable 与 GDI32 D3DKMT 内核查询，不依赖内置 COM 互操作（兼容 Native AOT），
/// 且不会加载 D3D11 或任何用户态显卡驱动 DLL。
/// </summary>
internal static class Win32GraphicsHelper
{
    private const uint DxgiAdapterFlagSoftware = 2;
    private const uint KmtQaiTypeAdapterType = 15;
    private const uint AdapterTypeSoftwareDeviceBit = 1u << 2;
    private const uint AdapterTypeHybridIntegratedBit = 1u << 5;
    private const uint AdapterTypeIndirectDisplayBit = 1u << 6;

    private static readonly Guid IdxgiFactory1Iid = new("770aae78-f26f-4dba-a829-253c83d1b387");

    private static readonly Guid IdxgiFactory6Iid = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    private static readonly Guid IdxgiAdapter1Iid = new("29038f61-3839-4626-91fd-086879011a05");

    public static bool SupportsGpuPreference => OperatingSystem.IsWindows() &&
        WindowsRenderingPolicyHelper.IsNativeX64(RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture);

    public static Win32PlatformOptions? TryCreatePlatformOptions(WindowsRenderingModePreference saved)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var preference = WindowsRenderingPolicyHelper.ResolvePreference(
            Environment.GetEnvironmentVariable(WindowsRenderingPolicyHelper.RenderingModeEnvVar), saved);

        if (preference is WindowsRenderingPreference.HighPerformanceGpu or WindowsRenderingPreference.PowerSavingGpu)
        {
            // 不干预 ARM64 上 Avalonia 的 Adreno 兼容逻辑。
            if (!SupportsGpuPreference) return null;
            return new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
                GraphicsAdapterSelectionCallback = adapters => SelectAdapter(adapters, preference)
            };
        }

        WindowsGraphicsAdapterInfo? primaryAdapter = null;
        if (preference == WindowsRenderingPreference.Auto)
        {
            primaryAdapter = TryQueryPrimaryAdapter();
        }

        if (!WindowsRenderingPolicyHelper.ShouldUseSoftwareRendering(preference, primaryAdapter))
        {
            return null;
        }

        return new Win32PlatformOptions
        {
            RenderingMode = [Win32RenderingMode.Software]
        };
    }

    private static unsafe WindowsGraphicsAdapterInfo? TryQueryPrimaryAdapter()
    {
        nint factory = 0;
        nint adapter = 0;
        try
        {
            var iid = IdxgiFactory1Iid;
            if (CreateDXGIFactory1(&iid, &factory) != 0 || factory == 0)
            {
                return null;
            }

            // IDXGIFactory1::EnumAdapters1 位于 vtable 索引 12
            var factoryVtable = *(nint**)factory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)factoryVtable[12];
            if (enumAdapters1(factory, 0, &adapter) != 0 || adapter == 0)
            {
                return null;
            }

            // IDXGIAdapter1::GetDesc1 位于 vtable 索引 10
            var adapterVtable = *(nint**)adapter;
            var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)adapterVtable[10];
            DxgiAdapterDesc1 desc = default;
            if (getDesc1(adapter, &desc) != 0)
            {
                return null;
            }

            var isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
            var isHybridIntegrated = false;
            var isIndirectDisplay = false;

            if (TryQueryAdapterTypeFlags(desc.AdapterLuid, out var typeFlags))
            {
                isSoftware |= (typeFlags & AdapterTypeSoftwareDeviceBit) != 0;
                isHybridIntegrated = (typeFlags & AdapterTypeHybridIntegratedBit) != 0;
                isIndirectDisplay = (typeFlags & AdapterTypeIndirectDisplayBit) != 0;
            }

            return new WindowsGraphicsAdapterInfo(
                DedicatedVideoMemoryBytes: desc.DedicatedVideoMemory,
                IsSoftwareDevice: isSoftware,
                IsHybridIntegrated: isHybridIntegrated,
                IsIndirectDisplay: isIndirectDisplay);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseComPointer(adapter);
            ReleaseComPointer(factory);
        }
    }

    private static unsafe bool TryQueryAdapterTypeFlags(Luid adapterLuid, out uint flags)
    {
        flags = 0;
        var open = new D3dkmtOpenAdapterFromLuid { AdapterLuid = adapterLuid };
        if (D3DKMTOpenAdapterFromLuid(&open) != 0 || open.AdapterHandle == 0)
        {
            return false;
        }

        try
        {
            uint adapterType = 0;
            var query = new D3dkmtQueryAdapterInfo
            {
                AdapterHandle = open.AdapterHandle,
                Type = KmtQaiTypeAdapterType,
                PrivateDriverData = (nint)(&adapterType),
                PrivateDriverDataSize = sizeof(uint)
            };
            if (D3DKMTQueryAdapterInfo(&query) != 0)
            {
                return false;
            }

            flags = adapterType;
            return true;
        }
        finally
        {
            var close = new D3dkmtCloseAdapter { AdapterHandle = open.AdapterHandle };
            _ = D3DKMTCloseAdapter(&close);
        }
    }

    private static unsafe void ReleaseComPointer(nint comObject)
    {
        if (comObject == 0)
        {
            return;
        }

        // IUnknown::Release 位于 vtable 索引 2
        var vtable = *(nint**)comObject;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
        _ = release(comObject);
    }

    // 设备重建时重新枚举。DXGI 的偏好顺序与 Avalonia 列表顺序可能不同。
    private static unsafe int SelectAdapter(
        IReadOnlyList<PlatformGraphicsDeviceAdapterDescription> adapters, WindowsRenderingPreference preference)
    {
        nint factory = 0;
        try
        {
            if (adapters.Count == 0) return 0;
            var factoryId = IdxgiFactory6Iid;
            if (CreateDXGIFactory1(&factoryId, &factory) != 0 || factory == 0) return 0;

            var luids = adapters.Select(a => a.DeviceLuid).ToArray();
            var adapterId = IdxgiAdapter1Iid;
            // IDXGIFactory6::EnumAdapterByGpuPreference，HIGH_PERFORMANCE=2，MINIMUM_POWER=1。
            var enumerate = (delegate* unmanaged[Stdcall]<nint, uint, int, Guid*, nint*, int>)(*(nint**)factory)[29];
            var order = preference == WindowsRenderingPreference.HighPerformanceGpu ? 2 : 1;
            for (uint i = 0; ; i++)
            {
                nint adapter = 0;
                try
                {
                    // DXGI_ERROR_NOT_FOUND（枚举结束）与其他失败均回到默认索引。
                    if (enumerate(factory, i, order, &adapterId, &adapter) != 0 || adapter == 0) return 0;
                    var getDesc = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)(*(nint**)adapter)[10];
                    DxgiAdapterDesc1 desc = default;
                    if (getDesc(adapter, &desc) != 0) return 0;
                    uint? type = TryQueryAdapterTypeFlags(desc.AdapterLuid, out var flags) ? flags : null;
                    if (!WindowsRenderingPolicyHelper.IsRenderingAdapter(desc.Flags, type)) continue;

                    var luid = ((ulong)unchecked((uint)desc.AdapterLuid.HighPart) << 32) | desc.AdapterLuid.LowPart;
                    var index = WindowsRenderingPolicyHelper.FindAdapterIndex(luid, luids);
                    if (index >= 0) return index;
                }
                finally
                {
                    ReleaseComPointer(adapter);
                }
            }
        }
        catch
        {
            return 0;
        }
        finally
        {
            ReleaseComPointer(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtOpenAdapterFromLuid
    {
        public Luid AdapterLuid;
        public uint AdapterHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtCloseAdapter
    {
        public uint AdapterHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtQueryAdapterInfo
    {
        public uint AdapterHandle;
        public uint Type;
        public nint PrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dxgi.dll")]
    private static extern unsafe int CreateDXGIFactory1(Guid* riid, nint* ppFactory);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("gdi32.dll")]
    private static extern unsafe int D3DKMTOpenAdapterFromLuid(D3dkmtOpenAdapterFromLuid* pData);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("gdi32.dll")]
    private static extern unsafe int D3DKMTCloseAdapter(D3dkmtCloseAdapter* pData);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("gdi32.dll")]
    private static extern unsafe int D3DKMTQueryAdapterInfo(D3dkmtQueryAdapterInfo* pData);
}
