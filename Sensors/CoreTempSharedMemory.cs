using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TrayMonitor.Sensors;

/// <summary>
/// Reads CPU temperature from the shared-memory block that Core Temp (alcpu.com) publishes for third-party apps.
/// Layout: CoreTempSharedDataEx v2 (4-byte packing). Core Temp itself uses its own kernel driver (ALSysIO64);
/// this reader only opens the already existing read-only mapping and never loads or talks to the driver.
/// </summary>
internal static class CoreTempSharedMemory
{
    // Mapping names: session-local Ex mapping exists whenever Core Temp is running; Global\ variants appear
    // when Core Temp's "shared memory (SNMP)" option is enabled. Legacy "CoreTempMappingObject" is v1.
    private static readonly string[] MappingNames =
    {
        "CoreTempMappingObjectEx",
        @"Global\CoreTempMappingObjectEx",
        "CoreTempMappingObject",
        @"Global\CoreTempMappingObject",
        @"Local\CoreTempMappingObjectEx",
    };

    private const uint FILE_MAP_READ = 0x0004;
    private const int SharedDataSize = 4740; // sizeof(CoreTempSharedDataEx): 3716 + 1024

    // Offsets inside CoreTempSharedDataEx
    private const int TjMaxOffset = 1024;       // unsigned int uiTjMax[128]
    private const int CoreCountOffset = 1536;   // unsigned int uiCoreCnt
    private const int CpuCountOffset = 1540;    // unsigned int uiCPUCnt
    private const int TempOffset = 1544;        // float fTemp[256]
    private const int FahrenheitOffset = 2684;  // unsigned char ucFahrenheit
    private const int DeltaOffset = 2685;       // unsigned char ucDeltaToTjMax

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Returns the hottest core temperature in Celsius, or null if Core Temp is not running
    /// or its shared memory does not contain a plausible reading.
    /// </summary>
    public static double? TryReadCpuTemperatureC()
    {
        byte[]? data = TryReadSharedBlock();
        return data is null ? null : ParseMaxTemperatureC(data);
    }

    private static byte[]? TryReadSharedBlock()
    {
        foreach (string name in MappingNames)
        {
            IntPtr handle = IntPtr.Zero;
            IntPtr view = IntPtr.Zero;
            try
            {
                handle = OpenFileMappingW(FILE_MAP_READ, false, name);
                if (handle == IntPtr.Zero)
                {
                    continue;
                }

                view = MapViewOfFile(handle, FILE_MAP_READ, 0, 0, (UIntPtr)SharedDataSize);
                if (view == IntPtr.Zero)
                {
                    continue;
                }

                var buffer = new byte[SharedDataSize];
                Marshal.Copy(view, buffer, 0, SharedDataSize);
                return buffer;
            }
            catch
            {
                // Try the next mapping name / simply report "no data".
            }
            finally
            {
                if (view != IntPtr.Zero)
                {
                    UnmapViewOfFile(view);
                }

                if (handle != IntPtr.Zero)
                {
                    CloseHandle(handle);
                }
            }
        }

        return null;
    }

    internal static double? ParseMaxTemperatureC(ReadOnlySpan<byte> data)
    {
        if (data.Length < SharedDataSize)
        {
            return null;
        }

        uint coresPerCpu = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(CoreCountOffset, 4));
        uint cpuCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(CpuCountOffset, 4));
        if (coresPerCpu == 0 || coresPerCpu > 256 || cpuCount == 0 || cpuCount > 128)
        {
            return null;
        }

        long total = (long)coresPerCpu * cpuCount;
        if (total > 256)
        {
            total = 256;
        }

        bool fahrenheit = data[FahrenheitOffset] != 0;
        bool deltaToTjMax = data[DeltaOffset] != 0;

        double? hottest = null;
        for (int i = 0; i < total; i++)
        {
            float raw = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(TempOffset + i * 4, 4));
            if (!float.IsFinite(raw))
            {
                continue;
            }

            double celsius;
            if (deltaToTjMax)
            {
                int cpuIndex = (int)(i / coresPerCpu);
                uint tjMax = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(TjMaxOffset + cpuIndex * 4, 4));
                if (tjMax == 0 || tjMax > 200)
                {
                    continue;
                }

                double value = tjMax - raw;
                celsius = fahrenheit ? (value - 32.0) * 5.0 / 9.0 : value;
            }
            else
            {
                celsius = fahrenheit ? (raw - 32.0) * 5.0 / 9.0 : raw;
            }

            // Ignore empty/unused slots and obviously broken values.
            if (!double.IsFinite(celsius) || celsius < -20.0 || celsius > 150.0)
            {
                continue;
            }

            if (hottest is null || celsius > hottest.Value)
            {
                hottest = celsius;
            }
        }

        return hottest;
    }
}
