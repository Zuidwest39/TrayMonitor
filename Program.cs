using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using TrayMonitor.Interop;
using TrayMonitor.Sensors;

namespace TrayMonitor;

internal static class Program
{
    private const string MutexName = @"Local\TrayMonitor.SingleInstance.v1";
    private const string ShowEventName = @"Local\TrayMonitor.ShowPanel.v1";
    private const string ExitEventName = @"Local\TrayMonitor.ExitRequest.v1";

    [STAThread]
    private static void Main(string[] args)
    {
        if (HasFlag(args, "--probe"))
        {
            RunProbe(args);
            return;
        }

        // Scripting/diagnostics: configure autostart without starting the tray app.
        // With PawnIO installed this needs an elevated process (it registers a Task Scheduler logon task).
        if (GetOption(args, "--set-autostart") is string autostartMode)
        {
            bool enable = autostartMode.Equals("on", StringComparison.OrdinalIgnoreCase)
                || autostartMode.Equals("1", StringComparison.OrdinalIgnoreCase)
                || autostartMode.Equals("true", StringComparison.OrdinalIgnoreCase);
            bool disable = autostartMode.Equals("off", StringComparison.OrdinalIgnoreCase)
                || autostartMode.Equals("0", StringComparison.OrdinalIgnoreCase)
                || autostartMode.Equals("false", StringComparison.OrdinalIgnoreCase);
            Environment.ExitCode = (enable || disable) && Autostart.SetEnabled(enable) ? 0 : 2;
            return;
        }

        bool exitRequested = HasFlag(args, "--exit");
        bool alreadyElevatedLaunch = HasFlag(args, "--elevated");

        // PawnIO's device ACL allows only SYSTEM and Administrators. If PawnIO is installed and we are running
        // as a normal user, restart the tray app elevated (standard UAC prompt) so CPU temperature readings
        // work (Intel MSR / AMD SMN/SMU).
        // If the user cancels UAC or PawnIO is not installed, continue as a normal user; CPU temperature
        // is then unavailable and shown as "—" (all other metrics keep working).
        if (!exitRequested
            && !alreadyElevatedLaunch
            && !PawnIoNative.IsProcessElevated()
            && PawnIoNative.ProbeDeviceState() == PawnIoDeviceState.NeedsElevation
            && TryStartElevated(args))
        {
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running:
            //   --exit  -> ask it to shut down cleanly
            //   default -> ask it to show its panel
            string eventName = HasFlag(args, "--exit") ? ExitEventName : ShowEventName;
            try
            {
                using EventWaitHandle existing = EventWaitHandle.OpenExisting(eventName);
                existing.Set();
            }
            catch
            {
                // Existing instance might still be starting or already exiting; nothing else to do.
            }

            return;
        }

        if (exitRequested)
        {
            // No running instance to stop.
            return;
        }

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        using var exitRequestEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        bool autostart = HasFlag(args, "--autostart");
        var context = new TrayApplicationContext(showEvent, exitRequestEvent, autostart);
        try
        {
            Application.Run(context);
        }
        finally
        {
            context.DisposeResources();
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static bool TryStartElevated(string[] args)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = BuildElevatedArguments(args),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Normal,
            };
            using Process? process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED (UAC declined)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildElevatedArguments(string[] args)
    {
        var parts = new List<string>(args.Length + 1);
        foreach (string arg in args)
        {
            if (!string.Equals(arg, "--elevated", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(QuoteArgument(arg));
            }
        }

        parts.Add("--elevated");
        return string.Join(' ', parts);
    }

    private static string QuoteArgument(string arg)
    {
        if (arg.Length > 0 && !arg.Any(char.IsWhiteSpace) && !arg.Contains('"'))
        {
            return arg;
        }

        var builder = new StringBuilder();
        builder.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
            }
            else
            {
                builder.Append('\\', backslashes);
                backslashes = 0;
                builder.Append(c);
            }
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ --probe

    private static void RunProbe(string[] args)
    {
        int seconds = 4;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--probe", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                seconds = Math.Clamp(parsed, 1, 60);
                break;
            }
        }

        var lines = new List<string>();
        try
        {
            using var sensors = new SensorService(1000);
            sensors.Start();

            SensorSnapshot? previous = null;
            DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(150);
                SensorSnapshot snap = sensors.Current;
                if (ReferenceEquals(snap, previous) || snap.Timestamp == DateTime.MinValue)
                {
                    continue;
                }

                previous = snap;
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"[{snap.Timestamp:HH:mm:ss.fff}] CPU load={Format(snap.CpuLoadPercent, "F1")}% temp={Format(snap.CpuTempC, "F1")} C source={snap.CpuTempSource ?? "none"} | GPU load={Format(snap.GpuLoadPercent, "F1")}% temp={Format(snap.GpuTempC, "F1")} C fan={snap.GpuFanRpm?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} rpm source={snap.GpuTempSource ?? "none"} | RAM={Format(snap.MemoryLoadPercent, "F1")}% VRAM={Format(snap.VramLoadPercent, "F1")}%"));
            }

            SensorSnapshot final = sensors.Current;
            lines.Add(string.Empty);
            lines.Add("Summary:");
            lines.Add($"  CPU: {final.CpuName} | load {Format(final.CpuLoadPercent, "F1")}% | temp {Format(final.CpuTempC, "F1")} C ({final.CpuTempSource ?? "unavailable"})");
            lines.Add($"  GPU: {final.GpuName} | load {Format(final.GpuLoadPercent, "F1")}% | temp {Format(final.GpuTempC, "F1")} C ({final.GpuTempSource ?? "unavailable"}) | fan {final.GpuFanRpm?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} rpm");
            if (final.MemoryTotalBytes > 0)
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"  RAM: {final.MemoryUsedBytes / 1073741824.0:F1} / {final.MemoryTotalBytes / 1073741824.0:F1} GiB used ({Format(final.MemoryLoadPercent, "F1")}%)"));
            }
            else
            {
                lines.Add("  RAM: n/a");
            }

            if (final.VramTotalBytes > 0)
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"  VRAM: {final.VramUsedBytes / 1073741824.0:F1} / {final.VramTotalBytes / 1073741824.0:F1} GiB used ({Format(final.VramLoadPercent, "F1")}%)"));
            }
            else
            {
                lines.Add("  VRAM: n/a");
            }
        }
        catch (Exception ex)
        {
            lines.Add("Probe error: " + ex);
        }

        string report = string.Join(Environment.NewLine, lines) + Environment.NewLine;

        string? outPath = GetOption(args, "--out");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            try
            {
                File.WriteAllText(outPath, report, new UTF8Encoding(false));
            }
            catch
            {
                // ignore file errors; still try console output
            }
        }
        else
        {
            WriteProbeReport(report);
        }
    }

    private static void WriteProbeReport(string report)
    {
        // Report is ASCII-only, so it renders identically in any console code page.
        try
        {
            Stream stdout = Console.OpenStandardOutput();
            if (stdout != Stream.Null)
            {
                using var writer = new StreamWriter(stdout, Encoding.ASCII, 4096, leaveOpen: true) { AutoFlush = true };
                writer.Write(report);
                return;
            }
        }
        catch
        {
            // fall through to CONOUT$
        }

        try
        {
            NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS);
            using var console = new FileStream("CONOUT$", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(console, Encoding.ASCII) { AutoFlush = true };
            writer.Write(report);
        }
        catch
        {
            // No console available (e.g. launched from Explorer): pass --out <file> to get a report.
        }
    }

    private static string Format(double? value, string format) =>
        value is null || !double.IsFinite(value.Value)
            ? "n/a"
            : value.Value.ToString(format, CultureInfo.InvariantCulture);
}
