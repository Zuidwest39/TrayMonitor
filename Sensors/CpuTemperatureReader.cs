namespace TrayMonitor.Sensors;

internal sealed record CpuTempReading(double Celsius, string Source);

/// <summary>
/// CPU temperature comes exclusively from PawnIO (signed driver + official IntelMSR.bin module reading
/// the core digital thermal sensors via MSR 0x1A2 / 0x19C). This is the only source.
/// Returns null when PawnIO is not installed, the process is not elevated, the CPU is unsupported,
/// or the driver reports no valid reading.
/// </summary>
internal sealed class CpuTemperatureReader : IDisposable
{
    private readonly PawnIoMsrReader _pawnIo = new();

    public CpuTempReading? Read()
    {
        double? celsius = _pawnIo.ReadMaxCoreTemperatureC();
        return celsius is null ? null : new CpuTempReading(celsius.Value, "PawnIO");
    }

    public void Dispose()
    {
        _pawnIo.Dispose();
    }
}
