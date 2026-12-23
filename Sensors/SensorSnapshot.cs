namespace TrayMonitor.Sensors;

/// <summary>Immutable snapshot of all metrics. Null means "not available right now".</summary>
internal sealed record SensorSnapshot(
    DateTime Timestamp,
    string CpuName,
    double? CpuLoadPercent,
    double? CpuTempC,
    string? CpuTempSource,
    string GpuName,
    double? GpuLoadPercent,
    double? GpuTempC,
    string? GpuTempSource,
    int? GpuFanRpm,
    double? MemoryLoadPercent,
    ulong MemoryUsedBytes,
    ulong MemoryTotalBytes,
    double? VramLoadPercent,
    ulong VramUsedBytes,
    ulong VramTotalBytes)
{
    public static SensorSnapshot CreateInitial(string cpuName, string gpuName) =>
        new(DateTime.MinValue, cpuName, null, null, null, gpuName, null, null, null, null, null, 0, 0, null, 0, 0);
}
