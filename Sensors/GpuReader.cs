using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using TrayMonitor.Interop;

namespace TrayMonitor.Sensors;

internal sealed record GpuReading(
    double? LoadPercent,
    double? TempC,
    int? FanRpm,
    string? TempSource,
    double? VramLoadPercent,
    ulong? VramUsedBytes,
    ulong? VramTotalBytes);

/// <summary>
/// GPU metrics using only Windows and the already-installed display driver:
///   - temperature / fan RPM: D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA) — the same WDDM interface
///     Task Manager uses, available since Windows 10 1709 with WDDM 2.4 drivers;
///   - load: PDH counter "\GPU Engine(*)\Utilization Percentage" aggregated per engine (max across engines,
///     sum across processes), matching Task Manager's GPU utilization;
///   - dedicated video memory: total from DXGI_ADAPTER_DESC1.DedicatedVideoMemory, usage from the PDH counter
///     "\GPU Adapter Memory(*)\Dedicated Usage" matched to our adapter by LUID.
/// No third-party libraries or drivers are loaded.
/// </summary>
internal sealed class GpuReader : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PerfResult
    {
        public double? TempC;
        public int? FanRpm;
    }

    private const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const int PerfDataBufferSize = 64;

    // "Radeon RX590" -> "Radeon RX 590", "GeForce GTX1660" -> "GeForce GTX 1660"
    private static readonly Regex SeriesDigitsRegex = new(
        @"\b(RX|GTX|RTX|GTS|GT|MX|HD)(\d{3,4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private uint _adapterHandle;
    private NativeMethods.LUID _luid;
    private bool _hasAdapter;
    private bool _disposed;
    private PdhQuery? _loadQuery;
    private PdhQuery? _vramQuery;
    private ulong _vramTotalBytes;

    public string Name { get; private set; } = "Видеокарта";

    public GpuReader()
    {
        try
        {
            Initialize();
        }
        catch
        {
            // Leave adapter unavailable; sampling will report "—" instead of crashing the app.
        }
    }

    private void Initialize()
    {
        var candidates = new List<(string DeviceName, string DeviceString, int Priority)>();
        var dd = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };

        for (uint i = 0; i < 32; i++)
        {
            dd.cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>();
            if (!NativeMethods.EnumDisplayDevicesW(null, i, ref dd, 0))
            {
                break;
            }

            if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) == 0 || string.IsNullOrWhiteSpace(dd.DeviceName))
            {
                continue;
            }

            int priority = (dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0 ? 0 : 1;
            candidates.Add((dd.DeviceName, dd.DeviceString ?? string.Empty, priority));
        }

        uint chosenHandle = 0;
        NativeMethods.LUID chosenLuid = default;
        string chosenName = string.Empty;
        bool chosenHasTemp = false;

        foreach (var candidate in candidates.OrderBy(c => c.Priority))
        {
            if (!TryOpenAdapter(candidate.DeviceName, out uint handle, out NativeMethods.LUID luid))
            {
                continue;
            }

            PerfResult? perf = QueryPerfData(handle);
            bool hasTemp = perf is { TempC: not null };

            if (chosenHandle == 0)
            {
                chosenHandle = handle;
                chosenLuid = luid;
                chosenName = candidate.DeviceString;
                chosenHasTemp = hasTemp;
                if (hasTemp)
                {
                    break;
                }
            }
            else if (!chosenHasTemp && hasTemp)
            {
                // Primary adapter exposed no sensors (e.g. virtual/basic display) — prefer a real GPU.
                CloseAdapter(chosenHandle);
                chosenHandle = handle;
                chosenLuid = luid;
                chosenName = candidate.DeviceString;
                chosenHasTemp = true;
                break;
            }
            else
            {
                CloseAdapter(handle);
            }
        }

        if (chosenHandle != 0)
        {
            _adapterHandle = chosenHandle;
            _luid = chosenLuid;
            _hasAdapter = true;
        }

        // DXGI knows the real GPU name (and dedicated VRAM size) even in an RDP session, where
        // EnumDisplayDevices only reports "Microsoft Remote Display Adapter". Fall back to the display
        // device string if DXGI is unavailable.
        DxgiAdapters.AdapterInfo dxgi = DxgiAdapters.GetPreferredAdapter(_hasAdapter ? _luid : null);
        if (!string.IsNullOrWhiteSpace(dxgi.Name))
        {
            Name = CleanGpuName(dxgi.Name);
        }
        else if (!string.IsNullOrWhiteSpace(chosenName))
        {
            Name = CleanGpuName(chosenName);
        }

        // In an RDP/indirect-display session the adapter opened from HDC can point at the virtual display
        // adapter, whose LUID differs from the physical GPU that owns the performance counters (and whose
        // perf-data forwarding may be unavailable). DXGI resolves the real hardware adapter and its LUID.
        // Re-open that physical adapter by LUID so D3DKMT sensors, GPU load and VRAM usage all refer to it.
        if (dxgi.Luid is { } physicalLuid)
        {
            bool sameAdapter = _hasAdapter
                && _luid.LowPart == physicalLuid.LowPart
                && _luid.HighPart == physicalLuid.HighPart;

            if (!sameAdapter)
            {
                if (TryOpenAdapterByLuid(physicalLuid, out uint physicalHandle))
                {
                    if (QueryPerfData(physicalHandle) is not null)
                    {
                        if (_hasAdapter)
                        {
                            CloseAdapter(_adapterHandle);
                        }

                        _adapterHandle = physicalHandle;
                        _luid = physicalLuid;
                        _hasAdapter = true;
                    }
                    else
                    {
                        CloseAdapter(physicalHandle);
                        // Keep the display adapter handle for sensors, but match counters to the physical GPU.
                        _luid = physicalLuid;
                    }
                }
                else
                {
                    _luid = physicalLuid;
                }
            }
        }

        _vramTotalBytes = dxgi.DedicatedVideoMemoryBytes;
        _loadQuery = PdhQuery.TryCreate(@"\GPU Engine(*)\Utilization Percentage");
        _vramQuery = PdhQuery.TryCreate(@"\GPU Adapter Memory(*)\Dedicated Usage");
    }

    private static string CleanGpuName(string name)
    {
        string cleaned = name.Trim();
        if (cleaned.Length == 0)
        {
            return "Видеокарта";
        }

        cleaned = SeriesDigitsRegex.Replace(cleaned, "$1 $2");
        return cleaned;
    }

    private static bool TryOpenAdapterByLuid(NativeMethods.LUID luid, out uint handle)
    {
        handle = 0;
        try
        {
            var open = new NativeMethods.D3DKMT_OPENADAPTERFROMLUID { AdapterLuid = luid };
            int status = NativeMethods.D3DKMTOpenAdapterFromLuid(ref open);
            if (status != 0 || open.hAdapter == 0)
            {
                return false;
            }

            handle = open.hAdapter;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryOpenAdapter(string deviceName, out uint handle, out NativeMethods.LUID luid)
    {
        handle = 0;
        luid = default;
        IntPtr hdc = IntPtr.Zero;
        try
        {
            hdc = NativeMethods.CreateDCW(deviceName, null, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return false;
            }

            var open = new NativeMethods.D3DKMT_OPENADAPTERFROMHDC { hDc = hdc };
            int status = NativeMethods.D3DKMTOpenAdapterFromHdc(ref open);
            if (status != 0 || open.hAdapter == 0)
            {
                return false;
            }

            handle = open.hAdapter;
            luid = open.AdapterLuid;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hdc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(hdc);
            }
        }
    }

    private static void CloseAdapter(uint handle)
    {
        if (handle == 0)
        {
            return;
        }

        try
        {
            var close = new NativeMethods.D3DKMT_CLOSEADAPTER { hAdapter = handle };
            NativeMethods.D3DKMTCloseAdapter(ref close);
        }
        catch
        {
            // ignore
        }
    }

    private static PerfResult? QueryPerfData(uint adapterHandle)
    {
        if (adapterHandle == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal(PerfDataBufferSize);
        try
        {
            Marshal.Copy(new byte[PerfDataBufferSize], 0, buffer, PerfDataBufferSize);
            var query = new NativeMethods.D3DKMT_QUERYADAPTERINFO
            {
                hAdapter = adapterHandle,
                Type = NativeMethods.KMTQAITYPE_ADAPTERPERFDATA,
                pPrivateDriverData = buffer,
                PrivateDriverDataSize = PerfDataBufferSize,
            };

            int status = NativeMethods.D3DKMTQueryAdapterInfo(ref query);
            if (status != 0)
            {
                return null;
            }

            var perf = Marshal.PtrToStructure<NativeMethods.D3DKMT_ADAPTER_PERFDATA>(buffer);

            // Temperature is documented in deci-Celsius. Some drivers leave the field zeroed.
            double? tempC = null;
            if (perf.Temperature is >= 50 and <= 1250)
            {
                tempC = perf.Temperature / 10.0;
            }

            int? fanRpm = perf.FanRPM is > 0 and <= 20_000 ? (int)perf.FanRPM : null;
            return new PerfResult { TempC = tempC, FanRpm = fanRpm };
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public GpuReading Read()
    {
        if (_disposed)
        {
            return new GpuReading(null, null, null, null, null, null, null);
        }

        double? tempC = null;
        int? fanRpm = null;
        string? source = null;

        if (_hasAdapter)
        {
            PerfResult? perf = QueryPerfData(_adapterHandle);
            if (perf is { } result)
            {
                tempC = result.TempC;
                fanRpm = result.FanRpm;
                if (tempC is not null)
                {
                    source = "D3DKMT";
                }
            }
        }

        double? load = ReadLoad();

        double? vramLoad = null;
        ulong? vramUsed = null;
        ulong? vramTotal = _vramTotalBytes > 0 ? _vramTotalBytes : null;
        double? usageBytes = ReadVramUsageBytes();
        if (usageBytes is not null)
        {
            ulong used = (ulong)Math.Max(0.0, Math.Round(usageBytes.Value));
            vramUsed = used;
            if (_vramTotalBytes > 0)
            {
                vramLoad = Math.Clamp(used * 100.0 / _vramTotalBytes, 0.0, 100.0);
            }
        }

        return new GpuReading(load, tempC, fanRpm, source, vramLoad, vramUsed, vramTotal);
    }

    /// <summary>Total dedicated video memory currently in use on our adapter, in bytes.</summary>
    private double? ReadVramUsageBytes()
    {
        PdhQuery? query = _vramQuery;
        if (query is null)
        {
            return null;
        }

        List<(string Instance, double Value)>? items = query.ReadArray();
        if (items is null)
        {
            return null;
        }

        if (items.Count == 0)
        {
            return 0.0;
        }

        double sum = 0.0;
        bool parsedAny = false;
        bool matchedOurAdapter = false;
        uint adapterHigh = unchecked((uint)_luid.HighPart);

        foreach (var (instance, value) in items)
        {
            if (!double.IsFinite(value) || value < 0)
            {
                continue;
            }

            // Instances look like "luid_0x00000000_0x00013BC6_phys_0".
            if (!TryParseAdapterLuid(instance, out uint high, out uint low))
            {
                continue;
            }

            parsedAny = true;
            if (!_hasAdapter || (high == adapterHigh && low == _luid.LowPart))
            {
                matchedOurAdapter = true;
                sum += value;
            }
        }

        if (!parsedAny)
        {
            // Unknown instance format in a future Windows build.
            return null;
        }

        if (_hasAdapter && !matchedOurAdapter)
        {
            // Counter omits an idle adapter -> zero dedicated usage.
            return 0.0;
        }

        return sum;
    }

    private static bool TryParseAdapterLuid(string instance, out uint luidHigh, out uint luidLow)
    {
        luidHigh = 0;
        luidLow = 0;

        int luidIndex = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (luidIndex < 0)
        {
            return false;
        }

        int start = luidIndex + "luid_".Length;
        if (start >= instance.Length)
        {
            return false;
        }

        string[] tokens = instance[start..].Split('_');
        if (tokens.Length < 2)
        {
            return false;
        }

        string highText = tokens[0];
        string lowText = tokens[1];
        if (!highText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || !lowText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return uint.TryParse(highText.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out luidHigh)
            && uint.TryParse(lowText.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out luidLow);
    }

    private double? ReadLoad()
    {
        PdhQuery? query = _loadQuery;
        if (query is null)
        {
            return null;
        }

        List<(string Instance, double Value)>? items = query.ReadArray();
        if (items is null)
        {
            return null;
        }

        if (items.Count == 0)
        {
            return 0.0;
        }

        var perEngine = new Dictionary<string, double>(StringComparer.Ordinal);
        bool parsedAnyInstance = false;
        bool matchedAnyInstance = false;
        double maxSingleItem = 0.0;

        foreach (var (instance, value) in items)
        {
            if (!double.IsFinite(value) || value <= 0)
            {
                continue;
            }

            if (value > maxSingleItem)
            {
                maxSingleItem = value;
            }

            if (!TryParseEngineKey(instance, out string engineKey, out uint luidHigh, out uint luidLow))
            {
                continue;
            }

            parsedAnyInstance = true;

            if (_hasAdapter)
            {
                uint adapterHigh = unchecked((uint)_luid.HighPart);
                if (luidHigh != adapterHigh || luidLow != _luid.LowPart)
                {
                    // Instance belongs to another adapter.
                    continue;
                }
            }

            matchedAnyInstance = true;
            perEngine.TryGetValue(engineKey, out double sum);
            perEngine[engineKey] = sum + value;
        }

        if (!parsedAnyInstance)
        {
            // Unknown instance format in a future Windows build: degrade to the busiest single item.
            return Math.Clamp(maxSingleItem, 0.0, 100.0);
        }

        if (_hasAdapter && !matchedAnyInstance)
        {
            // No active engines for our adapter means it is idle.
            return 0.0;
        }

        if (perEngine.Count == 0)
        {
            return 0.0;
        }

        double busiestEngine = 0.0;
        foreach (double value in perEngine.Values)
        {
            if (value > busiestEngine)
            {
                busiestEngine = value;
            }
        }

        return Math.Clamp(busiestEngine, 0.0, 100.0);
    }

    /// <summary>
    /// Parses a PDH GPU Engine instance such as
    /// "pid_11088_luid_0x00000000_0x00013BC6_phys_0_eng_0_engtype_3D".
    /// Returns the engine part after "luid_" as the grouping key and the LUID halves.
    /// In the instance name the first LUID half is the high part, the second is the low part.
    /// </summary>
    private static bool TryParseEngineKey(string instance, out string engineKey, out uint luidHigh, out uint luidLow)
    {
        engineKey = string.Empty;
        luidHigh = 0;
        luidLow = 0;

        int luidIndex = instance.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
        if (luidIndex < 0)
        {
            return false;
        }

        int start = luidIndex + "_luid_".Length;
        if (start >= instance.Length)
        {
            return false;
        }

        string enginePart = instance[start..];
        string[] tokens = enginePart.Split('_');
        if (tokens.Length < 2)
        {
            return false;
        }

        string highText = tokens[0];
        string lowText = tokens[1];
        if (!highText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || !lowText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!uint.TryParse(highText.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out luidHigh)
            || !uint.TryParse(lowText.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out luidLow))
        {
            return false;
        }

        engineKey = enginePart;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _loadQuery?.Dispose();
        _vramQuery?.Dispose();
        if (_hasAdapter)
        {
            CloseAdapter(_adapterHandle);
            _adapterHandle = 0;
            _hasAdapter = false;
        }
    }
}
