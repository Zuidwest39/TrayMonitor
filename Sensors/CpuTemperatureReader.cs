namespace TrayMonitor.Sensors;

internal sealed record CpuTempReading(double Celsius, string Source);

/// <summary>
/// CPU temperature comes exclusively from PawnIO (signed driver + official modules):
///   - Intel: IntelMSR.bin, MSR 0x1A2 / 0x19C (hottest core);
///   - AMD: AMDFamily17.bin (SMN), AMDFamily10.bin (misc/SMU) or AMDFamily0F.bin (THERMTRIP),
///     selected by the CPU family reported by CPUID.
/// Returns null when PawnIO is not installed, the process is not elevated, the CPU is unsupported,
/// or the driver reports no valid reading.
/// </summary>
internal sealed class CpuTemperatureReader : IDisposable
{
    private readonly CpuIdentity _cpu;
    private readonly PawnIoMsrReader? _intel;
    private readonly PawnIoAmdReader? _amd;

    public CpuTemperatureReader()
    {
        _cpu = CpuInfo.GetIdentity();
        if (_cpu.Vendor == CpuVendor.Amd)
        {
            _amd = new PawnIoAmdReader(_cpu.Family, _cpu.Model, _cpu.Name);
        }
        else if (_cpu.Vendor == CpuVendor.Intel)
        {
            _intel = new PawnIoMsrReader();
        }
    }

    public CpuTempReading? Read()
    {
        if (_amd is not null)
        {
            double? amdCelsius = _amd.ReadPackageTemperatureC();
            return amdCelsius is null ? null : new CpuTempReading(amdCelsius.Value, _amd.Source);
        }

        double? celsius = _intel?.ReadMaxCoreTemperatureC();
        return celsius is null ? null : new CpuTempReading(celsius.Value, "PawnIO");
    }

    public void Dispose()
    {
        _intel?.Dispose();
        _amd?.Dispose();
    }
}
