using System.Runtime.InteropServices;

namespace MemZero.Services;

public sealed record GpuAdapterSnapshot(
    string Name,
    uint VendorId,
    string PdhLuidKey,
    ulong DedicatedTotalBytes,
    ulong SharedTotalBytes,
    ulong LocalBudgetBytes,
    ulong NonLocalBudgetBytes);

public static class DxgiAdapterTelemetry
{
    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public LUID AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_QUERY_VIDEO_MEMORY_INFO
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr pData);
        int GetParent(ref Guid riid, out IntPtr ppParent);
        int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        int MakeWindowAssociation(IntPtr hwnd, uint flags);
        int GetWindowAssociation(out IntPtr pHwnd);
        int CreateSwapChain(IntPtr pDevice, IntPtr pDesc, out IntPtr ppSwapChain);
        int CreateSoftwareAdapter(IntPtr module, out IntPtr ppAdapter);
        [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1? ppAdapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr pData);
        int GetParent(ref Guid riid, out IntPtr ppParent);
        int EnumOutputs(uint output, out IntPtr ppOutput);
        int GetDesc(IntPtr pDesc);
        int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }

    [ComImport, Guid("645967A4-1392-4310-A798-8053CE3E93FD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter3
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr pData);
        int GetParent(ref Guid riid, out IntPtr ppParent);
        int EnumOutputs(uint output, out IntPtr ppOutput);
        int GetDesc(IntPtr pDesc);
        int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
        int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
        int GetDesc2(IntPtr pDesc2);
        int RegisterHardwareContentProtectionTeardownStatusEvent(IntPtr hEvent, out uint cookie);
        void UnregisterHardwareContentProtectionTeardownStatus(uint cookie);
        [PreserveSig] int QueryVideoMemoryInfo(uint nodeIndex, uint segmentGroup, out DXGI_QUERY_VIDEO_MEMORY_INFO info);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1? ppFactory);

    public static List<GpuAdapterSnapshot> EnumerateHardwareGpus()
    {
        var list = new List<GpuAdapterSnapshot>();
        Guid iidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
        IDXGIFactory1? factory = null;

        try
        {
            if (CreateDXGIFactory1(ref iidFactory1, out factory) != 0 || factory == null)
                return list;

            for (uint i = 0; factory.EnumAdapters1(i, out var adapter1) == 0 && adapter1 != null; i++)
            {
                try
                {
                    if (adapter1.GetDesc1(out var desc) != 0) continue;
                    if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0) continue;

                    ulong localBudget = 0;
                    ulong nonLocalBudget = 0;
                    if (adapter1 is IDXGIAdapter3 adapter3)
                    {
                        if (adapter3.QueryVideoMemoryInfo(0, 0, out var localInfo) == 0)
                            localBudget = localInfo.Budget;
                        if (adapter3.QueryVideoMemoryInfo(0, 1, out var nonLocalInfo) == 0)
                            nonLocalBudget = nonLocalInfo.Budget;
                    }

                    string luidKey = $"luid_0x{desc.AdapterLuid.HighPart:X8}_0x{desc.AdapterLuid.LowPart:X8}";
                    list.Add(new GpuAdapterSnapshot(
                        desc.Description?.Trim() ?? "Hardware GPU",
                        desc.VendorId,
                        luidKey,
                        desc.DedicatedVideoMemory.ToUInt64(),
                        desc.SharedSystemMemory.ToUInt64(),
                        localBudget,
                        nonLocalBudget));
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter1);
                }
            }
        }
        catch { }
        finally
        {
            if (factory != null)
                Marshal.ReleaseComObject(factory);
        }

        return list;
    }
}
