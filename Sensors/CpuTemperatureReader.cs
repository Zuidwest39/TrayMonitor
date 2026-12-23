using System.Globalization;
using System.Management;

namespace TrayMonitor.Sensors;

internal sealed record CpuTempReading(double Celsius, string Source);

/// <summary>
/// CPU temperature sources, in priority order (TrayMonitor itself never installs a driver):
///   1. PawnIO, if already installed — signed kernel driver + the bundled signed IntelMSR module read the CPU DTS;
///   2. Core Temp, if already running — its published read-only shared memory (Core Temp loads its own driver);
///   3. WMI namespaces exposed by LibreHardwareMonitor / OpenHardwareMonitor if they are already running;
///   4. ACPI thermal zones via root\WMI:MSAcpi_ThermalZoneTemperature (firmware dependent).
/// When no source exists, returns null. Failed WMI probes are retried at most once every 30 seconds.
/// </summary>
internal sealed class CpuTemperatureReader : IDisposable
{
    private enum Source
    {
        None,
        LibreHardwareMonitor,
        OpenHardwareMonitor,
        Acpi,
    }

    private const long ProbeIntervalMs = 30_000;
    private const string LhmNamespace = @"\\.\root\LibreHardwareMonitor";
    private const string OhmNamespace = @"\\.\root\OpenHardwareMonitor";
    private const string AcpiNamespace = @"\\.\root\WMI";

    private readonly PawnIoMsrReader _pawnIo = new();
    private Source _active = Source.None;
    private long _nextProbeTick;
    private bool _disposed;

    public CpuTempReading? Read(bool forceProbe = false)
    {
        if (_disposed)
        {
            return null;
        }

        // PawnIO gives direct access to the CPU's digital thermal sensors when the driver is installed.
        // If it is absent, the reader throttles reopen attempts itself and returns immediately.
        double? msrTemp = _pawnIo.ReadMaxCoreTemperatureC();
        if (msrTemp is not null)
        {
            return new CpuTempReading(msrTemp.Value, "PawnIO");
        }

        // Core Temp publishes temperature in shared memory whenever it is running. Opening a missing mapping
        // is very cheap, so check it on every sample: Core Temp may be started or closed at any time.
        double? coreTemp = CoreTempSharedMemory.TryReadCpuTemperatureC();
        if (coreTemp is not null)
        {
            return new CpuTempReading(coreTemp.Value, "Core Temp");
        }

        if (_active != Source.None)
        {
            CpuTempReading? current = Query(_active);
            if (current is not null)
            {
                return current;
            }

            // Source disappeared (e.g. monitoring app was closed or WMI namespace vanished).
            _active = Source.None;
            _nextProbeTick = 0;
        }

        long now = Environment.TickCount64;
        if (!forceProbe && now < _nextProbeTick)
        {
            return null;
        }

        foreach (Source source in new[] { Source.LibreHardwareMonitor, Source.OpenHardwareMonitor, Source.Acpi })
        {
            CpuTempReading? reading = Query(source);
            if (reading is not null)
            {
                _active = source;
                return reading;
            }
        }

        _nextProbeTick = now + ProbeIntervalMs;
        return null;
    }

    private static CpuTempReading? Query(Source source) => source switch
    {
        Source.LibreHardwareMonitor => QueryHardwareMonitor(LhmNamespace, "LibreHardwareMonitor"),
        Source.OpenHardwareMonitor => QueryHardwareMonitor(OhmNamespace, "OpenHardwareMonitor"),
        Source.Acpi => QueryAcpi(),
        _ => null,
    };

    private static CpuTempReading? QueryHardwareMonitor(string namespacePath, string sourceName)
    {
        try
        {
            var scope = new ManagementScope(namespacePath);
            var query = new ObjectQuery("SELECT Name, Identifier, SensorType, Value FROM Sensor");
            using var searcher = new ManagementObjectSearcher(scope, query);
            using ManagementObjectCollection results = searcher.Get();

            string? bestName = null;
            double bestScore = double.NegativeInfinity;
            double bestTemp = 0;

            foreach (ManagementBaseObject item in results)
            {
                using ManagementBaseObject sensor = item;
                if (!string.Equals(sensor["SensorType"] as string, "Temperature", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                object? rawValue = sensor["Value"];
                if (rawValue is null)
                {
                    continue;
                }

                double temp;
                try
                {
                    temp = Convert.ToDouble(rawValue, CultureInfo.InvariantCulture);
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(temp) || temp < 5 || temp > 125)
                {
                    continue;
                }

                string identifier = (sensor["Identifier"] as string ?? string.Empty).ToLowerInvariant();
                string name = (sensor["Name"] as string ?? string.Empty).ToLowerInvariant();

                bool looksLikeCpu = identifier.StartsWith("/intelcpu/", StringComparison.Ordinal)
                    || identifier.StartsWith("/amdcpu/", StringComparison.Ordinal)
                    || identifier.StartsWith("/cpu/", StringComparison.Ordinal);

                if (!looksLikeCpu)
                {
                    bool explicitCpuName = name.Contains("cpu package", StringComparison.Ordinal)
                        || name.Contains("cpu (tctl", StringComparison.Ordinal)
                        || name.Contains("cpu (tdie", StringComparison.Ordinal);
                    if (!explicitCpuName)
                    {
                        continue;
                    }
                }

                if (name.Contains("tjmax", StringComparison.Ordinal) || name.Contains("throttl", StringComparison.Ordinal))
                {
                    continue;
                }

                double score;
                if (name.Contains("package", StringComparison.Ordinal))
                {
                    score = 100;
                }
                else if (name.Contains("tctl", StringComparison.Ordinal) || name.Contains("tdie", StringComparison.Ordinal))
                {
                    score = 95;
                }
                else if (name.Contains("ccd", StringComparison.Ordinal))
                {
                    score = 85;
                }
                else if (name.Contains("core max", StringComparison.Ordinal) || name.Contains("max core", StringComparison.Ordinal))
                {
                    score = 78;
                }
                else if (name.Contains("cpu", StringComparison.Ordinal))
                {
                    score = 70;
                }
                else if (name.Contains("core", StringComparison.Ordinal))
                {
                    score = 50;
                }
                else if (name.Contains("average", StringComparison.Ordinal) || name.Contains("avg", StringComparison.Ordinal))
                {
                    score = 45;
                }
                else
                {
                    score = 20;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestName = name;
                    bestTemp = temp;
                }
            }

            return bestName is not null ? new CpuTempReading(bestTemp, sourceName) : null;
        }
        catch
        {
            // Namespace does not exist unless the corresponding monitoring app is running.
            return null;
        }
    }

    private static CpuTempReading? QueryAcpi()
    {
        try
        {
            var scope = new ManagementScope(AcpiNamespace);
            var query = new ObjectQuery("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using var searcher = new ManagementObjectSearcher(scope, query);
            using ManagementObjectCollection results = searcher.Get();

            double? best = null;
            foreach (ManagementBaseObject item in results)
            {
                using ManagementBaseObject zone = item;
                object? rawValue = zone["CurrentTemperature"];
                if (rawValue is null)
                {
                    continue;
                }

                double raw;
                try
                {
                    raw = Convert.ToDouble(rawValue, CultureInfo.InvariantCulture);
                }
                catch
                {
                    continue;
                }

                // ACPI reports tenths of Kelvin (e.g. 3012 => 301.2 K => 28.05 C).
                double celsius;
                if (raw >= 2000 && raw <= 4000)
                {
                    celsius = raw / 10.0 - 273.15;
                }
                else if (raw >= 5 && raw <= 120)
                {
                    // Some firmware exposes Celsius directly; accept it as a fallback.
                    celsius = raw;
                }
                else
                {
                    continue;
                }

                if (!double.IsFinite(celsius) || celsius < 5 || celsius > 115)
                {
                    continue;
                }

                if (best is null || celsius > best.Value)
                {
                    best = celsius;
                }
            }

            return best is { } value ? new CpuTempReading(value, "ACPI") : null;
        }
        catch
        {
            // "Not supported" on many desktop boards, or access denied without elevation.
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _pawnIo.Dispose();
    }
}
