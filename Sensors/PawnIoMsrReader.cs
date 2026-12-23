using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace TrayMonitor.Sensors;

internal enum PawnIoDeviceState
{
    NotInstalled,
    NeedsElevation,
    Available,
}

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

    // IOCTL codes from PawnIO/include/pawnio_um.h (open-source PawnIO driver).
    private const uint PawnIoDeviceType = 41394u << 16;
    private const uint IoctlLoadBinary = PawnIoDeviceType | (0x821u << 2);
    private const uint IoctlExecuteFn = PawnIoDeviceType | (0x841u << 2);

    private const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
    private const string ExecuteFunctionName = "ioctl_read_msr";
    private const int FunctionNameLength = 32;
    private const long RetryIntervalMs = 30_000;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint InvalidHandleValue32 = 0xFFFFFFFF;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private readonly int _cpuCount;
    private readonly byte[] _executeInput = new byte[FunctionNameLength + sizeof(ulong)];
    private readonly byte[] _outputBuffer = new byte[sizeof(ulong)];

    private IntPtr _deviceHandle = InvalidHandleValue;
    private byte[]? _moduleBlob;
    private long _nextAttemptTick;
    private bool _disposed;

    public PawnIoMsrReader()
    {
        _cpuCount = Math.Clamp(Environment.ProcessorCount, 1, 64);
        string modulePath = Path.Combine(AppContext.BaseDirectory, "PawnIo", "IntelMSR.bin");
        try
        {
            if (File.Exists(modulePath))
            {
                _moduleBlob = File.ReadAllBytes(modulePath);
            }
        }
        catch
        {
            _moduleBlob = null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        byte[] lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    /// <summary>
    /// Checks whether the current process can use PawnIO. PawnIO's device security descriptor grants access
    /// only to SYSTEM and Administrators, so a normal user process gets ERROR_ACCESS_DENIED (5) when it exists.
    /// </summary>
    public static PawnIoDeviceState ProbeDeviceState()
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = CreateFileW(
                DevicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (handle != InvalidHandleValue && handle != IntPtr.Zero
                && unchecked((uint)handle.ToInt64()) != InvalidHandleValue32)
            {
                CloseHandle(handle);
                return PawnIoDeviceState.Available;
            }

            return Marshal.GetLastWin32Error() == 5 ? PawnIoDeviceState.NeedsElevation : PawnIoDeviceState.NotInstalled;
        }
        catch
        {
            return PawnIoDeviceState.NotInstalled;
        }
    }

    /// <summary>True when the current process token has the built-in Administrators role enabled.</summary>
    public static bool IsProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Returns the hottest core temperature in Celsius, or null if unavailable.</summary>
    public double? ReadMaxCoreTemperatureC()
    {
        if (_disposed)
        {
            return null;
        }

        if (_deviceHandle == InvalidHandleValue)
        {
            long now = Environment.TickCount64;
            if (now < _nextAttemptTick)
            {
                return null;
            }

            if (!TryOpenDeviceAndLoadModule())
            {
                _nextAttemptTick = now + RetryIntervalMs;
                return null;
            }
        }

        double? hottest = ReadAllLogicalCpus();
        if (hottest is null)
        {
            // Device disappeared, driver was stopped, or reads stopped working; reopen later.
            CloseDevice();
            _nextAttemptTick = Environment.TickCount64 + RetryIntervalMs;
        }

        return hottest;
    }

    private bool TryOpenDeviceAndLoadModule()
    {
        if (_moduleBlob is null || _moduleBlob.Length == 0)
        {
            // Module file is missing in this copy of the app; skip PawnIO and report no CPU temperature.
            return false;
        }

        IntPtr handle = CreateFileW(
            DevicePath,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle == InvalidHandleValue || handle == IntPtr.Zero
            || unchecked((uint)handle.ToInt64()) == InvalidHandleValue32)
        {
            return false;
        }

        try
        {
            if (!DeviceIoControl(handle, IoctlLoadBinary, _moduleBlob, _moduleBlob.Length, null, 0, out _, IntPtr.Zero))
            {
                CloseHandle(handle);
                return false;
            }

            // The function name lives in the first 32 bytes of every execute request; zero-padded.
            Array.Clear(_executeInput, 0, FunctionNameLength);
            Encoding.ASCII.GetBytes(ExecuteFunctionName, 0, ExecuteFunctionName.Length, _executeInput, 0);

            _deviceHandle = handle;
            return true;
        }
        catch
        {
            CloseHandle(handle);
            return false;
        }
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
        value = 0;
        if (_deviceHandle == InvalidHandleValue)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(_executeInput.AsSpan(FunctionNameLength, sizeof(ulong)), msr);

        if (!DeviceIoControl(
                _deviceHandle,
                IoctlExecuteFn,
                _executeInput,
                _executeInput.Length,
                _outputBuffer,
                _outputBuffer.Length,
                out int bytesReturned,
                IntPtr.Zero)
            || bytesReturned < sizeof(ulong))
        {
            return false;
        }

        value = BinaryPrimitives.ReadUInt64LittleEndian(_outputBuffer);
        return true;
    }

    private void CloseDevice()
    {
        if (_deviceHandle != InvalidHandleValue && _deviceHandle != IntPtr.Zero)
        {
            try { CloseHandle(_deviceHandle); } catch { /* ignore */ }
        }

        _deviceHandle = InvalidHandleValue;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseDevice();
        _moduleBlob = null;
    }
}
