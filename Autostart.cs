using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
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
        // Task Scheduler XML instead of "schtasks /Create /SC ONLOGON /RL HIGHEST":
        //   - LogonTrigger for this user with a 10 s delay, so Explorer/taskbar is ready for tray icons;
        //   - ExecutionTimeLimit PT0S: the default 72 h limit would silently kill a permanently running tray app;
        //   - works on battery and does not stop when switching to battery;
        //   - starts the installed executable path (for example C:\Program Files\TrayMonitor\TrayMonitor.exe).
        string? xmlPath = null;
        try
        {
            string? sid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(sid))
            {
                return false;
            }

            string escapedSid = SecurityElement.Escape(sid);
            string escapedExe = SecurityElement.Escape(Application.ExecutablePath);
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo>\r\n" +
                "    <Description>TrayMonitor: start in the notification area at user logon</Description>\r\n" +
                "  </RegistrationInfo>\r\n" +
                "  <Principals>\r\n" +
                "    <Principal id=\"Author\">\r\n" +
                $"      <UserId>{escapedSid}</UserId>\r\n" +
                "      <LogonType>InteractiveToken</LogonType>\r\n" +
                "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                "    </Principal>\r\n" +
                "  </Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <IdleSettings>\r\n" +
                "      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n" +
                "      <RestartOnIdle>false</RestartOnIdle>\r\n" +
                "    </IdleSettings>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>false</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <WakeToRun>false</WakeToRun>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>7</Priority>\r\n" +
                "  </Settings>\r\n" +
                "  <Triggers>\r\n" +
                "    <LogonTrigger>\r\n" +
                "      <Enabled>true</Enabled>\r\n" +
                $"      <UserId>{escapedSid}</UserId>\r\n" +
                "      <Delay>PT10S</Delay>\r\n" +
                "    </LogonTrigger>\r\n" +
                "  </Triggers>\r\n" +
                "  <Actions Context=\"Author\">\r\n" +
                "    <Exec>\r\n" +
                $"      <Command>{escapedExe}</Command>\r\n" +
                "      <Arguments>--autostart</Arguments>\r\n" +
                "    </Exec>\r\n" +
                "  </Actions>\r\n" +
                "</Task>\r\n";

            xmlPath = Path.Combine(Path.GetTempPath(), $"TrayMonitor.task.{Guid.NewGuid():N}.xml");
            File.WriteAllText(xmlPath, xml, Encoding.Unicode);
            return RunSchtasks("/Create", "/TN", TaskName, "/XML", xmlPath, "/F") == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (xmlPath is not null)
            {
                try { File.Delete(xmlPath); } catch { /* ignore */ }
            }
        }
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
