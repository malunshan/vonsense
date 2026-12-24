using System.Runtime.InteropServices;
using Avalonia;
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

    public static Win32PlatformOptions? TryCreatePlatformOptions(bool hardwareAcceleration)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var preference = WindowsRenderingPolicyHelper.ResolvePreference(
            Environment.GetEnvironmentVariable(WindowsRenderingPolicyHelper.RenderingModeEnvVar), hardwareAcceleration);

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
