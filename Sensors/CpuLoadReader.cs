using System.Runtime.InteropServices;
using TrayMonitor.Interop;

namespace TrayMonitor.Sensors;

/// <summary>Total CPU load from GetSystemTimes — no performance counters, no WMI, works on any Windows.</summary>
internal sealed class CpuLoadReader
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasBaseline;
    private double? _last;

    public void Prime()
    {
        if (NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _prevIdle = idle.ToUInt64();
            _prevKernel = kernel.ToUInt64();
            _prevUser = user.ToUInt64();
            _hasBaseline = true;
        }
    }

    public double? Read()
    {
        if (!NativeMethods.GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            return _last;
        }

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasBaseline)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasBaseline = true;
            return null;
        }

        ulong idleDelta = idle - _prevIdle;
        ulong kernelDelta = kernel - _prevKernel;
        ulong userDelta = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        // kernel time includes idle time
        ulong total = kernelDelta + userDelta;
        if (total == 0)
        {
            return _last;
        }

        ulong busy = total > idleDelta ? total - idleDelta : 0;
        double value = Math.Clamp(busy * 100.0 / total, 0.0, 100.0);
        _last = value;
        return value;
    }
}
