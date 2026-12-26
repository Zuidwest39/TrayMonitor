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

    // Insert a space between a series prefix and digits, e.g. "Series1234" -> "Series 1234".
    private static readonly Regex SeriesDigitsRegex = new(
        @"\b(RX|GTX|RTX|GTS|GT|MX|HD)(\d{3,4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private uint _adapterHandle;
    private NativeMethods.LUID _luid;
    private bool _hasAdapter;
    private bool _hasLuid;
    private bool _disposed;
    private PdhQuery? _loadQuery;
    private PdhQuery? _vramQuery;
    private ulong _vramTotalBytes;

    public string Name { get; private set; } = Loc.L("Видеокарта", "Graphics card");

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
            _hasLuid = true;
        }

        // Enumerate DXGI adapters and PDH counter LUIDs first. In an RDP/indirect-display session DXGI
        // can list both the physical GPU and a duplicate indirect-display adapter with the same name/VRAM
        // but a different LUID. The HDC-opened adapter is the indirect one; its LUID has no PDH GPU
        // counters, so GPU load and VRAM usage would stay 0 even though D3DKMT temperature/RPM work.
        List<DxgiAdapters.AdapterInfo> dxgiAdapters = DxgiAdapters.GetAdapters();
        _loadQuery = PdhQuery.TryCreate(@"\GPU Engine(*)\Utilization Percentage");
        _vramQuery = PdhQuery.TryCreate(@"\GPU Adapter Memory(*)\Dedicated Usage");

        Dictionary<(uint High, uint Low), double> vramByLuid = ReadVramUsageByLuid(_vramQuery);
        HashSet<(uint High, uint Low)> engineLuids = ReadEngineLuids(_loadQuery);
        List<DxgiAdapters.AdapterInfo> hardware = dxgiAdapters
            .Where(a => !a.IsSoftware && a.Luid is not null)
            .ToList();

        DxgiAdapters.AdapterInfo? matchingDxgi = _hasLuid ? FindByLuid(hardware, _luid) : null;
        DxgiAdapters.AdapterInfo? target = null;

        if (matchingDxgi is { } match)
        {
            // Keep the display adapter while it owns PDH counters. Only when its LUID has no counter
            // evidence (RDP indirect display) look for a sibling physical adapter with the same identity
            // that does own the counters.
            target = match;
            if (!HasPdhEvidence(match, vramByLuid, engineLuids))
            {
                List<DxgiAdapters.AdapterInfo> matchingPdh = hardware
                    .Where(a => SameIdentity(a, match) && HasPdhEvidence(a, vramByLuid, engineLuids))
                    .ToList();
                if (matchingPdh.Count > 0)
                {
                    target = ChooseBestPdhCandidate(matchingPdh, vramByLuid, engineLuids);
                }
            }
        }
        else if (hardware.Count > 0)
        {
            List<DxgiAdapters.AdapterInfo> hardwareWithPdh = hardware
                .Where(a => HasPdhEvidence(a, vramByLuid, engineLuids))
                .ToList();
            target = hardwareWithPdh.Count > 0
                ? ChooseBestPdhCandidate(hardwareWithPdh, vramByLuid, engineLuids)
                : ChooseByDedicatedMemory(hardware);
        }

        if (target is { Luid: { } targetLuid } targetAdapter)
        {
            bool sameLuid = _hasLuid
                && _luid.LowPart == targetLuid.LowPart
                && _luid.HighPart == targetLuid.HighPart;
            if (!sameLuid || !_hasAdapter)
            {
                if (TryOpenAdapterByLuid(targetLuid, out uint targetHandle))
                {
                    if (QueryPerfData(targetHandle) is not null)
                    {
                        if (_hasAdapter)
                        {
                            CloseAdapter(_adapterHandle);
                        }

                        _adapterHandle = targetHandle;
                        _hasAdapter = true;
                    }
                    else
                    {
                        CloseAdapter(targetHandle);
                    }
                }

                _luid = targetLuid;
                _hasLuid = true;
            }

            if (!string.IsNullOrWhiteSpace(targetAdapter.Name))
            {
                Name = CleanGpuName(targetAdapter.Name);
            }

            _vramTotalBytes = targetAdapter.DedicatedVideoMemoryBytes;
        }
        else if (!string.IsNullOrWhiteSpace(chosenName))
        {
            Name = CleanGpuName(chosenName);
        }
    }

    private static bool SameIdentity(DxgiAdapters.AdapterInfo a, DxgiAdapters.AdapterInfo b) =>
        a.VendorId == b.VendorId
        && a.DeviceId == b.DeviceId
        && a.DedicatedVideoMemoryBytes == b.DedicatedVideoMemoryBytes
        && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    private static (uint High, uint Low) LuidKey(NativeMethods.LUID luid) =>
        (unchecked((uint)luid.HighPart), luid.LowPart);

    private static DxgiAdapters.AdapterInfo? FindByLuid(
        List<DxgiAdapters.AdapterInfo> adapters,
        NativeMethods.LUID luid)
    {
        foreach (DxgiAdapters.AdapterInfo adapter in adapters)
        {
            if (adapter.Luid is { } candidate && candidate.LowPart == luid.LowPart && candidate.HighPart == luid.HighPart)
            {
                return adapter;
            }
        }

        return null;
    }

    private static bool HasPdhEvidence(
        DxgiAdapters.AdapterInfo adapter,
        Dictionary<(uint High, uint Low), double> vramByLuid,
        HashSet<(uint High, uint Low)> engineLuids)
    {
        if (adapter.Luid is not { } luid)
        {
            return false;
        }

        var key = LuidKey(luid);
        bool hasVram = vramByLuid.TryGetValue(key, out double usage);
        return engineLuids.Contains(key) || (hasVram && usage > 0);
    }

    private static DxgiAdapters.AdapterInfo ChooseBestPdhCandidate(
        List<DxgiAdapters.AdapterInfo> candidates,
        Dictionary<(uint High, uint Low), double> vramByLuid,
        HashSet<(uint High, uint Low)> engineLuids)
    {
        DxgiAdapters.AdapterInfo best = candidates[0];
        int bestScore = -1;
        double bestUsage = -1;

        foreach (DxgiAdapters.AdapterInfo candidate in candidates)
        {
            if (candidate.Luid is not { } luid)
            {
                continue;
            }

            var key = LuidKey(luid);
            bool hasVram = vramByLuid.TryGetValue(key, out double usage);
            bool hasEngine = engineLuids.Contains(key);
            int score = (hasVram ? 2 : 0) + (hasEngine ? 2 : 0) + (hasVram && usage > 0 ? 1 : 0);
            if (score > bestScore || (score == bestScore && hasVram && usage > bestUsage))
            {
                best = candidate;
                bestScore = score;
                bestUsage = hasVram ? usage : -1;
            }
        }

        return best;
    }

    private static DxgiAdapters.AdapterInfo ChooseByDedicatedMemory(List<DxgiAdapters.AdapterInfo> adapters)
    {
        DxgiAdapters.AdapterInfo best = adapters[0];
        foreach (DxgiAdapters.AdapterInfo adapter in adapters)
        {
            if (adapter.DedicatedVideoMemoryBytes > best.DedicatedVideoMemoryBytes)
            {
                best = adapter;
            }
        }

        return best;
    }

    private static Dictionary<(uint High, uint Low), double> ReadVramUsageByLuid(PdhQuery? query)
    {
        var result = new Dictionary<(uint High, uint Low), double>();
        List<(string Instance, double Value)>? items = query?.ReadArray();
        if (items is null)
        {
            return result;
        }

        foreach (var (instance, value) in items)
        {
            if (!double.IsFinite(value) || value < 0)
            {
                continue;
            }

            if (TryParseAdapterLuid(instance, out uint high, out uint low))
            {
                var key = (high, low);
                result.TryGetValue(key, out double sum);
                result[key] = sum + value;
            }
        }

        return result;
    }

    private static HashSet<(uint High, uint Low)> ReadEngineLuids(PdhQuery? query)
    {
        var result = new HashSet<(uint High, uint Low)>();
        List<(string Instance, double Value)>? items = query?.ReadArray();
        if (items is null)
        {
            return result;
        }

        foreach (var (instance, _) in items)
        {
            if (TryParseEngineKey(instance, out _, out uint high, out uint low))
            {
                result.Add((high, low));
            }
        }

        return result;
    }

    private static string CleanGpuName(string name)
    {
        string cleaned = name.Trim();
        if (cleaned.Length == 0)
        {
            return Loc.L("Видеокарта", "Graphics card");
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

            // 0 is a valid reading (stopped fan / zero-RPM mode) and is shown as "нет вращения".
            // Only clearly out-of-range values are treated as unavailable (no chip).
            int? fanRpm = perf.FanRPM <= 20_000 ? (int)perf.FanRPM : null;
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
            if (!_hasLuid || (high == adapterHigh && low == _luid.LowPart))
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

        if (_hasLuid && !matchedOurAdapter)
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

            if (_hasLuid)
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

        if (_hasLuid && !matchedAnyInstance)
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

        _hasLuid = false;
    }
}
