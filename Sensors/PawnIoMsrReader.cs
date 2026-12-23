using System.Runtime.InteropServices;

namespace TrayMonitor.Sensors;

/// <summary>
/// Reads Intel core temperatures directly from the CPU digital thermal sensors (DTS) through PawnIO.
///
/// How it works:
///   - PawnIO (https://pawnio.eu) is a separately installed, signed kernel driver that exposes a small device
///     IOCTL interface. TrayMonitor talks to it directly, without bundling PawnIO or PawnIOLib.
///   - The signed official module PawnIo\IntelMSR.bin (PawnIO.Modules, LGPL-2.1) is loaded into our own PawnIO
///     handle; TrayMonitor calls only its read-only "ioctl_read_msr" function for an allow-list of Intel MSRs.
///   - On each logical CPU (by temporarily setting thread affinity) we read:
///         MSR 0x1A2 IA32_TEMPERATURE_TARGET -> bits 23:16 = TjMax in °C
///         MSR 0x19C IA32_THERM_STATUS      -> bit 31 = reading valid, bits 22:16 = delta to TjMax
///     Temperature = TjMax - delta. The hottest core is reported.
/// If PawnIO is not installed or the module cannot be loaded, reading is skipped and retried at most every 30 s.
/// </summary>
internal sealed class PawnIoMsrReader : IDisposable
{
    private const uint MsrTemperatureTarget = 0x1A2; // IA32_TEMPERATURE_TARGET
    private const uint MsrThermStatus = 0x19C;       // IA32_THERM_STATUS

    private readonly int _cpuCount;
    private readonly PawnIoModuleSession _session = new("IntelMSR.bin");
    private bool _disposed;

    public PawnIoMsrReader()
    {
        _cpuCount = Math.Clamp(Environment.ProcessorCount, 1, 64);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    /// <summary>Returns the hottest core temperature in Celsius, or null if unavailable.</summary>
    public double? ReadMaxCoreTemperatureC()
    {
        if (_disposed)
        {
            return null;
        }

        double? hottest = ReadAllLogicalCpus();
        if (hottest is null)
        {
            // Device disappeared, driver was stopped, or reads stopped working; reopen later.
            _session.MarkFailure();
        }

        return hottest;
    }

    private double? ReadAllLogicalCpus()
    {
        double? hottest = null;
        IntPtr thread = GetCurrentThread();

        for (int cpu = 0; cpu < _cpuCount; cpu++)
        {
            UIntPtr previousAffinity = SetThreadAffinityMask(thread, (UIntPtr)(1UL << cpu));
            if (previousAffinity == UIntPtr.Zero)
            {
                continue;
            }

            try
            {
                if (!ReadMsr(MsrTemperatureTarget, out ulong target)
                    || !ReadMsr(MsrThermStatus, out ulong status))
                {
                    continue;
                }

                uint thermStatus = (uint)status;
                if ((thermStatus & 0x80000000u) == 0)
                {
                    // Bit 31 clear: reading is not valid (CPU is in a low-power state or doesn't report DTS).
                    continue;
                }

                int deltaToTjMax = (int)((thermStatus >> 16) & 0x7Fu);
                int tjMax = (int)((target >> 16) & 0xFFu);
                if (tjMax is < 50 or > 125)
                {
                    continue;
                }

                double temperature = tjMax - deltaToTjMax;
                if (temperature is < -20.0 or > 150.0)
                {
                    continue;
                }

                if (hottest is null || temperature > hottest.Value)
                {
                    hottest = temperature;
                }
            }
            finally
            {
                SetThreadAffinityMask(thread, previousAffinity);
            }
        }

        return hottest;
    }

    private bool ReadMsr(uint msr, out ulong value)
    {
        Span<ulong> args = stackalloc ulong[1];
        args[0] = msr;
        return _session.TryExecute("ioctl_read_msr", args, out value);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Dispose();
    }
}
