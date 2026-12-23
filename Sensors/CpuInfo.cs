using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TrayMonitor.Sensors;

internal static partial class CpuInfo
{
    /// <summary>Reads the marketing name from the registry and tidies it up.</summary>
    public static string GetName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? raw = key?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                string name = raw.Trim();
                name = ParenthesesRegex().Replace(name, string.Empty);
                name = CpuWordRegex().Replace(name, string.Empty);
                name = ProcessorWordRegex().Replace(name, string.Empty);
                name = ClockRegex().Replace(name, string.Empty);
                name = WhitespaceRegex().Replace(name, " ").Trim();
                if (name.Length > 0)
                {
                    return name;
                }
            }
        }
        catch
        {
            // Registry is unavailable for some sandboxed processes; fall through to a generic label.
        }

        return "Процессор";
    }

    [GeneratedRegex(@"\((R|TM|tm|r)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ParenthesesRegex();

    [GeneratedRegex(@"\bCPU\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CpuWordRegex();

    [GeneratedRegex(@"\s+Processor\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProcessorWordRegex();

    [GeneratedRegex(@"\s+@\s*[\d.,]+\s*GHz.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClockRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
