using System.Diagnostics;
using Microsoft.Win32;
using TrayMonitor.Sensors;

namespace TrayMonitor;

/// <summary>
/// Per-user autostart:
///   - without PawnIO (no elevation needed): HKCU\...\Run value "TrayMonitor";
///   - with PawnIO installed (the tray app runs elevated to read CPU temperature sensors): a Task Scheduler logon task for the
///     current user with highest privileges, so Windows starts it silently without a UAC prompt at logon.
/// </summary>
internal static class Autostart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TrayMonitor";
    private const string TaskName = "TrayMonitor";

    public static bool IsEnabled()
    {
        try
        {
            return IsRunEntryEnabled() || IsScheduledTaskRegistered();
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                bool pawnIoInstalled = PawnIoNative.ProbeDeviceState() != PawnIoDeviceState.NotInstalled;
                if (pawnIoInstalled)
                {
                    if (!PawnIoNative.IsProcessElevated() || !CreateLogonTask())
                    {
                        return false;
                    }

                    RemoveRunEntry();
                    return true;
                }

                if (!WriteRunEntry())
                {
                    return false;
                }

                DeleteLogonTaskIfPresent();
                return true;
            }

            bool runRemoved = RemoveRunEntry();
            bool taskRemoved = DeleteLogonTaskIfPresent();
            return runRemoved && taskRemoved;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// If autostart was previously configured through HKCU Run and PawnIO has since been installed,
    /// migrate the entry to a highest-privileges logon task while we are running elevated.
    /// </summary>
    public static void MigrateRunEntryToTask()
    {
        try
        {
            if (!PawnIoNative.IsProcessElevated()
                || PawnIoNative.ProbeDeviceState() == PawnIoDeviceState.NotInstalled
                || !IsRunEntryEnabled())
            {
                return;
            }

            if (CreateLogonTask())
            {
                RemoveRunEntry();
            }
        }
        catch
        {
            // Migration is best-effort; the Run entry keeps working (with a UAC prompt at logon).
        }
    }

    private static bool IsRunEntryEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
    }

    private static bool WriteRunEntry()
    {
        using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            return false;
        }

        string exePath = Application.ExecutablePath;
        key.SetValue(ValueName, $"\"{exePath}\" --autostart", RegistryValueKind.String);
        return true;
    }

    private static bool RemoveRunEntry()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            return true;
        }

        if (key.GetValue(ValueName) is not null)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }

        return true;
    }

    private static bool IsScheduledTaskRegistered()
    {
        return RunSchtasks("/Query", "/TN", TaskName) == 0;
    }

    private static bool CreateLogonTask()
    {
        // /SC ONLOGON + /RL HIGHEST: starts at this user's logon with an elevated token, no UAC prompt.
        string taskCommand = $"\"{Application.ExecutablePath}\" --autostart";
        int exitCode = RunSchtasks(
            "/Create",
            "/TN", TaskName,
            "/TR", taskCommand,
            "/SC", "ONLOGON",
            "/RL", "HIGHEST",
            "/F");
        return exitCode == 0;
    }

    private static bool DeleteLogonTaskIfPresent()
    {
        if (!IsScheduledTaskRegistered())
        {
            return true;
        }

        return RunSchtasks("/Delete", "/TN", TaskName, "/F") == 0;
    }

    // Use the absolute System32 path instead of a bare "schtasks.exe": the app can run elevated, so a file
    // named schtasks.exe in the application folder / PATH must never be able to intercept that call.
    private static string SchtasksPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");

    private static int RunSchtasks(params string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = SchtasksPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return -1;
            }

            // Drain both pipes asynchronously so a chatty (localized) schtasks cannot deadlock on a full pipe.
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return -1;
            }

            process.WaitForExit();
            _ = stdout.GetAwaiter().GetResult();
            _ = stderr.GetAwaiter().GetResult();
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
