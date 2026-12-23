using System.Runtime.InteropServices;

namespace TrayMonitor.Sensors;

internal readonly record struct MemoryReading(double LoadPercent, ulong UsedBytes, ulong TotalBytes);

/// <summary>
/// Physical memory usage from GlobalMemoryStatusEx. "Used" is total physical RAM minus currently available RAM,
/// which is the same definition Task Manager uses for its memory percentage.
/// </summary>
internal sealed class MemoryLoadReader
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public MemoryReading? Read()
    {
        try
        {
            var status = new MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
            {
                return null;
            }

            ulong total = status.TotalPhys;
            ulong available = Math.Min(status.AvailPhys, total);
            ulong used = total - available;
            double percent = Math.Clamp(used * 100.0 / total, 0.0, 100.0);
            return new MemoryReading(percent, used, total);
        }
        catch
        {
            return null;
        }
    }
}
