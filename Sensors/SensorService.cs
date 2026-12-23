namespace TrayMonitor.Sensors;

/// <summary>
/// Polls all readers on a background timer and publishes immutable snapshots.
/// The UI thread simply compares snapshot references and redraws when a new one arrives.
/// </summary>
internal sealed class SensorService : IDisposable
{
    private readonly CpuLoadReader _cpuLoad = new();
    private readonly GpuReader _gpu = new();
    private readonly CpuTemperatureReader _cpuTemp = new();
    private readonly MemoryLoadReader _memoryLoad = new();
    private readonly System.Threading.Timer _timer;
    private readonly string _cpuName;
    private SensorSnapshot _current;
    private int _intervalMs;
    private int _sampling;
    private bool _disposed;

    public SensorSnapshot Current => Volatile.Read(ref _current);

    public SensorService(int intervalMs = 1000)
    {
        _intervalMs = Math.Clamp(intervalMs, 500, 10_000);
        _cpuName = CpuInfo.GetName();
        _cpuLoad.Prime();
        _current = SensorSnapshot.CreateInitial(_cpuName, _gpu.Name);
        _timer = new System.Threading.Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        _timer.Change(250, _intervalMs);
    }

    public void SetInterval(int intervalMs)
    {
        int clamped = Math.Clamp(intervalMs, 500, 10_000);
        if (clamped == _intervalMs || _disposed)
        {
            return;
        }

        _intervalMs = clamped;
        try
        {
            _timer.Change(clamped, clamped);
        }
        catch (ObjectDisposedException)
        {
            // shutting down
        }
    }

    private void OnTimer(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _sampling, 1) != 0)
        {
            return;
        }

        try
        {
            PublishSample();
        }
        catch
        {
            // Never let a sensor failure kill the sampling timer.
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
        }
    }

    private void PublishSample()
    {
        double? cpuLoad = null;
        try
        {
            cpuLoad = _cpuLoad.Read();
        }
        catch
        {
            // keep null
        }

        CpuTempReading? cpuTemp = null;
        try
        {
            cpuTemp = _cpuTemp.Read();
        }
        catch
        {
            // keep null
        }

        GpuReading gpu = new(null, null, null, null, null, null, null);
        try
        {
            gpu = _gpu.Read();
        }
        catch
        {
            // keep empty reading
        }

        MemoryReading? memory = null;
        try
        {
            memory = _memoryLoad.Read();
        }
        catch
        {
            // keep null
        }

        var snapshot = new SensorSnapshot(
            Timestamp: DateTime.Now,
            CpuName: _cpuName,
            CpuLoadPercent: cpuLoad,
            CpuTempC: cpuTemp?.Celsius,
            CpuTempSource: cpuTemp?.Source,
            GpuName: _gpu.Name,
            GpuLoadPercent: gpu.LoadPercent,
            GpuTempC: gpu.TempC,
            GpuTempSource: gpu.TempSource,
            GpuFanRpm: gpu.FanRpm,
            MemoryLoadPercent: memory?.LoadPercent,
            MemoryUsedBytes: memory?.UsedBytes ?? 0,
            MemoryTotalBytes: memory?.TotalBytes ?? 0,
            VramLoadPercent: gpu.VramLoadPercent,
            VramUsedBytes: gpu.VramUsedBytes ?? 0,
            VramTotalBytes: gpu.VramTotalBytes ?? 0);

        Volatile.Write(ref _current, snapshot);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        using var waitHandle = new ManualResetEvent(false);
        if (_timer.Dispose(waitHandle))
        {
            // Wait for an in-flight callback, but never hang shutdown because of a slow sensor query.
            waitHandle.WaitOne(2000);
        }

        _gpu.Dispose();
        _cpuTemp.Dispose();
    }
}
