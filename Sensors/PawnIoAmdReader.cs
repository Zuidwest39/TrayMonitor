namespace TrayMonitor.Sensors;

/// <summary>
/// Reads AMD CPU package temperature through PawnIO and official PawnIO.Modules:
///   - Family 0x0F (K8): AMDFamily0F.bin, THERMTRIP status (PCI config 0xE4) via ioctl_get_thermtrip;
///   - Family 0x10-0x16: AMDFamily10.bin, reported temperature (PCI misc 0xA4) via ioctl_read_miscctl,
///     or SMU temperature register 0xD8200CA4 via ioctl_read_smu on Family 15h models 60h-7Fh;
///   - Family 0x17-0x1A (Zen/Zen+/Zen2/Zen3/Zen4/Zen5): AMDFamily17.bin, Tctl via SMN 0x00059800
///     with ioctl_read_smn. For models where AMD offsets Tctl relative to Tdie, the offset is removed.
/// Only read-only IOCTLs are used. The frequency measurement IOCTL of AMDFamily10 is never called.
/// </summary>
internal sealed class PawnIoAmdReader : IDisposable
{
    private const uint SmnReportedTemp = 0x00059800;
    private const uint SmuReportedTempF15 = 0xD8200CA4;
    private const uint MiscReportedTemp = 0xA4;
    private const uint PciBusMutexTimeoutMs = 500;

    private static readonly Lazy<Mutex?> PciBusMutex = new(() =>
    {
        try
        {
            return new Mutex(false, @"Global\Access_PCI");
        }
        catch
        {
            try
            {
                return Mutex.OpenExisting(@"Global\Access_PCI");
            }
            catch
            {
                return null;
            }
        }
    });

    private enum AmdModule
    {
        None,
        Family0F,
        Family10,
        Family17,
    }

    private readonly AmdModule _module;
    private readonly int _family;
    private readonly int _model;
    private readonly string _cpuName;
    private readonly bool _usesSmuTempRegister;
    private readonly PawnIoModuleSession? _session;
    private bool _disposed;

    public string Source { get; }

    public PawnIoAmdReader(int family, int model, string cpuName)
    {
        _family = family;
        _model = model;
        _cpuName = cpuName;

        if (family == 0x0F)
        {
            _module = AmdModule.Family0F;
            _session = new PawnIoModuleSession("AMDFamily0F.bin");
            Source = "PawnIO AMD THERMTRIP";
        }
        else if (family is >= 0x10 and <= 0x16)
        {
            _module = AmdModule.Family10;
            _usesSmuTempRegister = family == 0x15 && ((model & 0xF0) is 0x60 or 0x70);
            _session = new PawnIoModuleSession("AMDFamily10.bin");
            Source = _usesSmuTempRegister ? "PawnIO AMD SMU" : "PawnIO AMD MISC";
        }
        else if (family is >= 0x17 and <= 0x1A)
        {
            _module = AmdModule.Family17;
            _session = new PawnIoModuleSession("AMDFamily17.bin");
            Source = "PawnIO AMD SMN";
        }
        else
        {
            _module = AmdModule.None;
            Source = "PawnIO";
        }
    }

    public double? ReadPackageTemperatureC()
    {
        if (_disposed || _session is null)
        {
            return null;
        }

        try
        {
            return _module switch
            {
                AmdModule.Family17 => ReadFamily17(),
                AmdModule.Family10 => ReadFamily10(),
                AmdModule.Family0F => ReadFamily0F(),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ Family 17h-1Ah (Zen)

    private double? ReadFamily17()
    {
        Span<ulong> args = stackalloc ulong[1];
        args[0] = SmnReportedTemp;
        if (!TryExecuteWithPciLock("ioctl_read_smn", args, out ulong result))
        {
            return null;
        }

        uint value = unchecked((uint)result);
        if (value == 0 || value == 0xFFFFFFFFu)
        {
            return null;
        }

        // CurTmp[31:21] is in 0.125 °C steps (125 m°C). Bit 19 (RangeSel) or TjSel == 11b
        // means the register reports the offset range: subtract 49 °C.
        double tctl = (value >> 21) * 125.0 / 1000.0;
        bool offsetRange = (value & 0x80000u) != 0 || (value & 0x30000u) == 0x30000u;
        if (offsetRange)
        {
            tctl -= 49.0;
        }

        // A few AMD models intentionally report Tctl higher than Tdie (for fan curves).
        // TrayMonitor shows the real die temperature (Tdie), matching Linux k10temp.
        double tdie = tctl - GetRyzenTdieOffset(_cpuName);
        return IsPlausible(tdie) ? tdie : null;
    }

    private static double GetRyzenTdieOffset(string cpuName)
    {
        if (cpuName.Contains("1600X", StringComparison.OrdinalIgnoreCase)
            || cpuName.Contains("1700X", StringComparison.OrdinalIgnoreCase)
            || cpuName.Contains("1800X", StringComparison.OrdinalIgnoreCase))
        {
            return 20.0;
        }

        if (cpuName.Contains("2700X", StringComparison.OrdinalIgnoreCase))
        {
            return 10.0;
        }

        if (cpuName.Contains("Threadripper 19", StringComparison.OrdinalIgnoreCase)
            || cpuName.Contains("Threadripper 29", StringComparison.OrdinalIgnoreCase))
        {
            return 27.0;
        }

        return 0.0;
    }

    // ------------------------------------------------------------------ Family 10h-16h

    private double? ReadFamily10()
    {
        uint value;
        if (_usesSmuTempRegister)
        {
            Span<ulong> smuArgs = stackalloc ulong[1];
            smuArgs[0] = SmuReportedTempF15;
            if (!TryExecuteWithPciLock("ioctl_read_smu", smuArgs, out ulong smuResult))
            {
                return null;
            }

            value = unchecked((uint)smuResult);
        }
        else
        {
            Span<ulong> miscArgs = stackalloc ulong[2];
            miscArgs[0] = 0;               // CPU index (socket 0)
            miscArgs[1] = MiscReportedTemp;
            if (!_session!.TryExecute("ioctl_read_miscctl", miscArgs, out ulong miscResult))
            {
                return null;
            }

            value = unchecked((uint)miscResult);
        }

        if (value == 0 || value == 0xFFFFFFFFu)
        {
            return null;
        }

        uint temperatureSelect = value & 0x30000u;

        // The indirect SMU register exposes live Tctl only with selector 00b.
        if (_usesSmuTempRegister && temperatureSelect != 0)
        {
            return null;
        }

        uint rawTemperature = value >> 21;
        bool hasTemperatureOffset = _family is 0x15 or 0x16 && temperatureSelect == 0x30000u;
        if (hasTemperatureOffset && _family == 0x15 && _model <= 0x0F)
        {
            // Family 15h models 00h-0Fh use CurTmp[10:2] in the offset range.
            rawTemperature &= 0x7FCu;
        }

        double temperature = rawTemperature / 8.0 - (hasTemperatureOffset ? 49.0 : 0.0);
        return IsPlausible(temperature) ? temperature : null;
    }

    // ------------------------------------------------------------------ Family 0Fh (K8)

    private double? ReadFamily0F()
    {
        // Offsets from OpenHardwareMonitor/LibreHardwareMonitor for K8 THERMTRIP status.
        double offset = -49.0;
        if (_model >= 0x69 && _model is not 0xC1 and not 0x6C and not 0x7C)
        {
            // AM2+ 65 nm parts report 21 °C higher.
            offset += 21.0;
        }

        double? hottest = null;
        Span<ulong> args = stackalloc ulong[2];
        args[0] = 0; // CPU index (socket 0)
        for (int core = 0; core < 2; core++)
        {
            args[1] = (ulong)core;
            if (!TryExecuteWithPciLock("ioctl_get_thermtrip", args, out ulong result))
            {
                continue;
            }

            uint value = unchecked((uint)result);
            if (value == 0 || value == 0xFFFFFFFFu)
            {
                continue;
            }

            double temperature = ((value >> 16) & 0xFFu) + offset;
            if (!IsPlausible(temperature))
            {
                continue;
            }

            if (hottest is null || temperature > hottest.Value)
            {
                hottest = temperature;
            }
        }

        return hottest;
    }

    private static bool IsPlausible(double celsius) =>
        double.IsFinite(celsius) && celsius is >= -20.0 and <= 150.0;

    private bool TryExecuteWithPciLock(string functionName, ReadOnlySpan<ulong> args, out ulong result)
    {
        result = 0;
        Mutex? mutex = PciBusMutex.Value;
        if (mutex is null)
        {
            return false;
        }

        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne((int)PciBusMutexTimeoutMs);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return false;
            }

            return _session!.TryExecute(functionName, args, out result);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { /* ignore */ }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session?.Dispose();
    }
}
