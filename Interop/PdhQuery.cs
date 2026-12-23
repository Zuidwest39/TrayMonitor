using System.Globalization;
using System.Runtime.InteropServices;

namespace TrayMonitor.Interop;

/// <summary>
/// Thin wrapper over the Windows Performance Data Helper (PDH) API.
/// Uses English counter names (PdhAddEnglishCounterW), so it works on localized Windows.
/// </summary>
internal sealed class PdhQuery : IDisposable
{
    public const uint PDH_FMT_DOUBLE = 0x00000200;
    public const uint PDH_FMT_NOCAP100 = 0x00008000;
    private const uint PDH_MORE_DATA = 0x800007D2;

    private IntPtr _query;
    private IntPtr _counter;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, out uint lpdwItemCount, IntPtr lpItemBuffer);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    public bool IsOpen => _query != IntPtr.Zero && _counter != IntPtr.Zero && !_disposed;

    /// <summary>Opens a query for a wildcard counter and takes the initial (baseline) sample.</summary>
    public static PdhQuery? TryCreate(string englishCounterPath)
    {
        IntPtr query = IntPtr.Zero;
        try
        {
            uint status = PdhOpenQueryW(null, IntPtr.Zero, out query);
            if (status != 0 || query == IntPtr.Zero)
            {
                return null;
            }

            status = PdhAddEnglishCounterW(query, englishCounterPath, IntPtr.Zero, out IntPtr counter);
            if (status != 0 || counter == IntPtr.Zero)
            {
                PdhCloseQuery(query);
                return null;
            }

            var result = new PdhQuery { _query = query, _counter = counter };
            if (PdhCollectQueryData(query) != 0)
            {
                result.Dispose();
                return null;
            }

            return result;
        }
        catch
        {
            if (query != IntPtr.Zero)
            {
                try { PdhCloseQuery(query); } catch { /* ignore */ }
            }

            return null;
        }
    }

    /// <summary>Collects a new sample and returns all formatted counter items, or null on failure.</summary>
    public List<(string Instance, double Value)>? ReadArray()
    {
        if (!IsOpen)
        {
            return null;
        }

        try
        {
            if (PdhCollectQueryData(_query) != 0)
            {
                return null;
            }

            uint format = PDH_FMT_DOUBLE | PDH_FMT_NOCAP100;
            uint bufferSize = 0;
            uint itemCount = 0;
            uint status = PdhGetFormattedCounterArrayW(_counter, format, ref bufferSize, out itemCount, IntPtr.Zero);
            if (status != PDH_MORE_DATA || bufferSize == 0 || itemCount == 0)
            {
                return itemCount == 0 && (status == 0 || status == PDH_MORE_DATA) ? new List<(string, double)>() : null;
            }

            for (int attempt = 0; attempt < 3; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
                try
                {
                    uint size = bufferSize;
                    status = PdhGetFormattedCounterArrayW(_counter, format, ref size, out itemCount, buffer);
                    if (status == PDH_MORE_DATA)
                    {
                        bufferSize = size;
                        continue;
                    }

                    if (status != 0)
                    {
                        return null;
                    }

                    var items = new List<(string, double)>((int)itemCount);
                    int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                    for (int i = 0; i < itemCount; i++)
                    {
                        IntPtr ptr = buffer + i * itemSize;
                        var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(ptr);
                        if (item.FmtValue.CStatus != 0)
                        {
                            continue;
                        }

                        string? name = Marshal.PtrToStringUni(item.szName);
                        if (!string.IsNullOrEmpty(name))
                        {
                            items.Add((name, item.FmtValue.DoubleValue));
                        }
                    }

                    return items;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IntPtr query = _query;
        _query = IntPtr.Zero;
        _counter = IntPtr.Zero;
        if (query != IntPtr.Zero)
        {
            try { PdhCloseQuery(query); } catch { /* ignore */ }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }
}
