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

/// <summary>Win32 access to the PawnIO device and its module execution interface.</summary>
internal static class PawnIoNative
{
    private const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint InvalidHandleValue32 = 0xFFFFFFFF;
    public static readonly IntPtr InvalidHandleValue = new(-1);

    private const uint PawnIoDeviceType = 41394u << 16;
    private const uint IoctlLoadBinary = PawnIoDeviceType | (0x821u << 2);
    private const uint IoctlExecuteFn = PawnIoDeviceType | (0x841u << 2);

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

    public static bool IsValidHandle(IntPtr handle) =>
        handle != IntPtr.Zero
        && handle != InvalidHandleValue
        && unchecked((uint)handle.ToInt64()) != InvalidHandleValue32;

    public static bool TryOpenDevice(out IntPtr handle)
    {
        handle = IntPtr.Zero;
        try
        {
            IntPtr opened = CreateFileW(
                DevicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            if (!IsValidHandle(opened))
            {
                if (opened != IntPtr.Zero && opened != InvalidHandleValue)
                {
                    CloseHandle(opened);
                }

                return false;
            }

            handle = opened;
            return true;
        }
        catch
        {
            handle = IntPtr.Zero;
            return false;
        }
    }

    public static void CloseDeviceHandle(IntPtr handle)
    {
        if (IsValidHandle(handle))
        {
            try { CloseHandle(handle); } catch { /* ignore */ }
        }
    }

    public static bool LoadModule(IntPtr handle, byte[] moduleBlob) =>
        DeviceIoControl(handle, IoctlLoadBinary, moduleBlob, moduleBlob.Length, null, 0, out _, IntPtr.Zero);

    public static bool ExecuteIoctl(IntPtr handle, byte[] inputBuffer, int inputSize, byte[] outputBuffer) =>
        DeviceIoControl(
            handle,
            IoctlExecuteFn,
            inputBuffer,
            inputSize,
            outputBuffer,
            outputBuffer.Length,
            out int bytesReturned,
            IntPtr.Zero)
        && bytesReturned >= outputBuffer.Length;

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

            if (IsValidHandle(handle))
            {
                CloseHandle(handle);
                return PawnIoDeviceState.Available;
            }

            if (handle != IntPtr.Zero && handle != InvalidHandleValue)
            {
                CloseHandle(handle);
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
}

/// <summary>
/// Owns one PawnIO device handle with an official module loaded into it and executes its functions.
/// A handle can have only one loaded module, so callers use one session per module.
/// </summary>
internal sealed class PawnIoModuleSession : IDisposable
{
    private const int FunctionNameLength = 32;
    private const int ArgumentSize = sizeof(ulong);
    private const long RetryIntervalMs = 30_000;

    private readonly string _moduleFileName;
    private readonly byte[] _outputBuffer = new byte[ArgumentSize];
    private byte[]? _moduleBlob;
    private byte[] _inputBuffer = new byte[FunctionNameLength + ArgumentSize];
    private IntPtr _deviceHandle = PawnIoNative.InvalidHandleValue;
    private long _nextAttemptTick;
    private bool _disposed;

    public PawnIoModuleSession(string moduleFileName)
    {
        _moduleFileName = moduleFileName;
        string modulePath = Path.Combine(AppContext.BaseDirectory, "PawnIo", moduleFileName);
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

    public bool IsOpen => _deviceHandle != PawnIoNative.InvalidHandleValue;

    /// <summary>
    /// Executes a module function. Every PawnIO function used by TrayMonitor takes 0..2 64-bit input
    /// arguments and returns one 64-bit output value.
    /// </summary>
    public bool TryExecute(string functionName, ReadOnlySpan<ulong> args, out ulong result)
    {
        result = 0;
        if (_disposed)
        {
            return false;
        }

        if (!IsOpen)
        {
            long now = Environment.TickCount64;
            if (now < _nextAttemptTick)
            {
                return false;
            }

            if (!TryOpenAndLoadModule())
            {
                _nextAttemptTick = now + RetryIntervalMs;
                return false;
            }
        }

        if (!ExecuteRaw(functionName, args, out result))
        {
            MarkFailure();
            return false;
        }

        return true;
    }

    /// <summary>Closes the device and schedules the next open attempt after the retry interval.</summary>
    public void MarkFailure()
    {
        CloseDevice();
        _nextAttemptTick = Environment.TickCount64 + RetryIntervalMs;
    }

    private bool TryOpenAndLoadModule()
    {
        if (_moduleBlob is null || _moduleBlob.Length == 0)
        {
            return false;
        }

        if (!PawnIoNative.TryOpenDevice(out IntPtr handle))
        {
            return false;
        }

        try
        {
            if (!PawnIoNative.LoadModule(handle, _moduleBlob))
            {
                PawnIoNative.CloseDeviceHandle(handle);
                return false;
            }

            _deviceHandle = handle;
            return true;
        }
        catch
        {
            PawnIoNative.CloseDeviceHandle(handle);
            return false;
        }
    }

    private bool ExecuteRaw(string functionName, ReadOnlySpan<ulong> args, out ulong result)
    {
        result = 0;
        if (!IsOpen || string.IsNullOrEmpty(functionName) || functionName.Length > FunctionNameLength)
        {
            return false;
        }

        int inputSize = FunctionNameLength + Math.Max(0, args.Length) * ArgumentSize;
        if (_inputBuffer.Length < inputSize)
        {
            _inputBuffer = new byte[inputSize];
        }

        Array.Clear(_inputBuffer, 0, inputSize);
        Encoding.ASCII.GetBytes(functionName, 0, functionName.Length, _inputBuffer, 0);
        for (int i = 0; i < args.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(
                _inputBuffer.AsSpan(FunctionNameLength + i * ArgumentSize, ArgumentSize),
                args[i]);
        }

        if (!PawnIoNative.ExecuteIoctl(_deviceHandle, _inputBuffer, inputSize, _outputBuffer))
        {
            return false;
        }

        result = BinaryPrimitives.ReadUInt64LittleEndian(_outputBuffer);
        return true;
    }

    private void CloseDevice()
    {
        PawnIoNative.CloseDeviceHandle(_deviceHandle);
        _deviceHandle = PawnIoNative.InvalidHandleValue;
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
