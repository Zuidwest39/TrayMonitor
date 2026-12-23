using System.Runtime.InteropServices;

namespace TrayMonitor.Interop;

/// <summary>
/// Minimal DXGI interop used only to obtain the real graphics adapter marketing name (DXGI_ADAPTER_DESC1).
/// In an RDP session EnumDisplayDevices reports "Microsoft Remote Display Adapter", while DXGI still lists
/// the physical GPU with its LUID, so the name can be matched to the D3DKMT adapter we read sensors from.
/// </summary>
internal static class DxgiAdapters
{
    [ComImport]
    [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr obj);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumAdapters(uint index, out IDXGIAdapter1 adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr hwnd, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr hwnd);
        [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport]
    [Guid("29038f61-3839-4626-91fd-086879011a05")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr obj);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
        [PreserveSig] int GetDesc(out DxgiAdapterDesc desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid name, out long umdVersion);
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;

        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;

        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 0x2;
    private const uint MICROSOFT_VENDOR_ID = 0x1414;

    internal readonly record struct AdapterInfo(string? Name, ulong DedicatedVideoMemoryBytes, NativeMethods.LUID? Luid);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 factory);

    /// <summary>
    /// Returns the DXGI description and dedicated video memory of the hardware adapter matching
    /// <paramref name="luid"/>; otherwise the hardware adapter with the most dedicated video memory.
    /// </summary>
    public static AdapterInfo GetPreferredAdapter(NativeMethods.LUID? luid)
    {
        IDXGIFactory1? factory = null;
        try
        {
            Guid factoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref factoryId, out factory) != 0 || factory is null)
            {
                return default;
            }

            AdapterInfo matchedHardware = default;
            AdapterInfo matchedAny = default;
            AdapterInfo bestHardware = default;
            ulong bestDedicatedMemory = 0;

            for (uint index = 0; index < 32; index++)
            {
                IDXGIAdapter1? adapter = null;
                try
                {
                    if (factory.EnumAdapters1(index, out adapter) != 0 || adapter is null)
                    {
                        break;
                    }

                    if (adapter.GetDesc1(out DxgiAdapterDesc1 desc) != 0 || string.IsNullOrWhiteSpace(desc.Description))
                    {
                        continue;
                    }

                    bool software = (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0 || desc.VendorId == MICROSOFT_VENDOR_ID;
                    ulong dedicated = software ? 0UL : desc.DedicatedVideoMemory.ToUInt64();
                    uint adapterLow = unchecked((uint)desc.AdapterLuid);
                    int adapterHigh = unchecked((int)(desc.AdapterLuid >> 32));
                    var info = new AdapterInfo(
                        desc.Description,
                        dedicated,
                        new NativeMethods.LUID { LowPart = adapterLow, HighPart = adapterHigh });

                    if (luid is { } wanted)
                    {
                        if (adapterLow == wanted.LowPart && adapterHigh == wanted.HighPart)
                        {
                            matchedAny = info;
                            if (!software)
                            {
                                matchedHardware = info;
                            }
                        }
                    }

                    if (!software && (bestHardware.Name is null || dedicated > bestDedicatedMemory))
                    {
                        bestHardware = info;
                        bestDedicatedMemory = dedicated;
                    }
                }
                catch
                {
                    // Ignore a broken adapter entry and keep enumerating.
                }
                finally
                {
                    if (adapter is not null)
                    {
                        try { Marshal.FinalReleaseComObject(adapter); } catch { /* ignore */ }
                    }
                }
            }

            if (matchedHardware.Name is not null)
            {
                return matchedHardware;
            }

            if (bestHardware.Name is not null)
            {
                return bestHardware;
            }

            return matchedAny;
        }
        catch
        {
            return default;
        }
        finally
        {
            if (factory is not null)
            {
                try { Marshal.FinalReleaseComObject(factory); } catch { /* ignore */ }
            }
        }
    }
}
