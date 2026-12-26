using System.Buffers.Binary;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TrayMonitor.Sensors;

internal enum CpuVendor
{
    Unknown,
    Intel,
    Amd,
}

internal sealed record CpuIdentity(string Name, CpuVendor Vendor, int Family, int Model);

internal static partial class CpuInfo
{
    /// <summary>Reads the marketing name plus vendor/family/model from CPUID.</summary>
    public static CpuIdentity GetIdentity()
    {
        ReadCpuid(out CpuVendor vendor, out int family, out int model);
        return new CpuIdentity(GetName(), vendor, family, model);
    }

    private static void ReadCpuid(out CpuVendor vendor, out int family, out int model)
    {
        vendor = CpuVendor.Unknown;
        family = 0;
        model = 0;

        try
        {
            if (X86Base.IsSupported)
            {
                var leaf0 = X86Base.CpuId(0, 0);
                Span<byte> vendorBytes = stackalloc byte[12];
                BinaryPrimitives.WriteInt32LittleEndian(vendorBytes[..4], leaf0.Ebx);
                BinaryPrimitives.WriteInt32LittleEndian(vendorBytes.Slice(4, 4), leaf0.Edx);
                BinaryPrimitives.WriteInt32LittleEndian(vendorBytes.Slice(8, 4), leaf0.Ecx);
                string vendorString = Encoding.ASCII.GetString(vendorBytes);

                var leaf1 = X86Base.CpuId(1, 0);
                uint eax = unchecked((uint)leaf1.Eax);
                int baseFamily = (int)((eax >> 8) & 0xFu);
                int baseModel = (int)((eax >> 4) & 0xFu);
                int extendedFamily = (int)((eax >> 20) & 0xFFu);
                int extendedModel = (int)((eax >> 16) & 0xFu);

                family = baseFamily == 0xF ? baseFamily + extendedFamily : baseFamily;
                model = baseFamily is 0x6 or 0xF ? (extendedModel << 4) | baseModel : baseModel;
                if (string.Equals(vendorString, "AuthenticAMD", StringComparison.Ordinal))
                {
                    vendor = CpuVendor.Amd;
                }
                else if (string.Equals(vendorString, "GenuineIntel", StringComparison.Ordinal))
                {
                    vendor = CpuVendor.Intel;
                }

                return;
            }
        }
        catch
        {
            // CPUID should always work on x64; fall through to the registry vendor.
        }

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? vendorString = key?.GetValue("VendorIdentifier") as string;
            if (string.Equals(vendorString, "AuthenticAMD", StringComparison.OrdinalIgnoreCase))
            {
                vendor = CpuVendor.Amd;
            }
            else if (string.Equals(vendorString, "GenuineIntel", StringComparison.OrdinalIgnoreCase))
            {
                vendor = CpuVendor.Intel;
            }
        }
        catch
        {
            // ignore
        }
    }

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

        return Loc.L("Процессор", "Processor");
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
