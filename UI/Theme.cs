using System.Drawing.Drawing2D;

namespace TrayMonitor.UI;

internal static class Theme
{
    // Panel surfaces
    public static readonly Color Bg = Color.FromArgb(0x14, 0x19, 0x22);
    public static readonly Color BgBorder = Color.FromArgb(0x2A, 0x33, 0x42);
    public static readonly Color CardBg = Color.FromArgb(0x1B, 0x22, 0x2E);
    public static readonly Color CardBorder = Color.FromArgb(0x29, 0x34, 0x45);
    public static readonly Color Track = Color.FromArgb(0x2A, 0x35, 0x46);
    public static readonly Color ButtonHover = Color.FromArgb(0x23, 0x2D, 0x3C);
    public static readonly Color CalloutBg = Color.FromArgb(0x1E, 0x28, 0x36);
    public static readonly Color CalloutBorder = Color.FromArgb(0x33, 0x44, 0x5A);

    // Text
    public static readonly Color TextPrimary = Color.FromArgb(0xF1, 0xF5, 0xF9);
    public static readonly Color TextSecondary = Color.FromArgb(0x9A, 0xA8, 0xBA);
    public static readonly Color TextMuted = Color.FromArgb(0x70, 0x80, 0x96);
    public static readonly Color TextDash = Color.FromArgb(0x5D, 0x6C, 0x80);

    // Accents
    public static readonly Color AccentCpu = Color.FromArgb(0x38, 0xBD, 0xF8);
    public static readonly Color AccentGpu = Color.FromArgb(0xA7, 0x8B, 0xFA);
    public static readonly Color AccentMemory = Color.FromArgb(0x34, 0xD3, 0x99); // system RAM: emerald
    public static readonly Color AccentVram = Color.FromArgb(0xFB, 0x92, 0x3C);   // video memory: orange
    public static readonly Color Link = Color.FromArgb(0x60, 0xA5, 0xFA);
    public static readonly Color LinkHover = Color.FromArgb(0x93, 0xC5, 0xFD);
    public static readonly Color PrimaryButton = Color.FromArgb(0x25, 0x63, 0xEB);
    public static readonly Color PrimaryButtonHover = Color.FromArgb(0x3B, 0x82, 0xF6);

    // Severity
    public static readonly Color Warn = Color.FromArgb(0xFB, 0xBF, 0x24);
    public static readonly Color Hot = Color.FromArgb(0xF8, 0x71, 0x71);

    // Tray badge backgrounds
    public static readonly Color TrayTempNormal = Color.FromArgb(0x25, 0x63, 0xEB); // CPU temperature: blue
    public static readonly Color TrayGpuTempNormal = Color.FromArgb(0x7C, 0x3A, 0xED); // GPU temperature: violet
    public static readonly Color TrayLoadNormal = Color.FromArgb(0x0F, 0x76, 0x6E);
    public static readonly Color TrayWarn = Color.FromArgb(0xD9, 0x77, 0x06);
    public static readonly Color TrayHot = Color.FromArgb(0xDC, 0x26, 0x26);
    public static readonly Color TrayUnavailable = Color.FromArgb(0x47, 0x55, 0x69);

    // Context menu
    public static readonly Color MenuBg = Color.FromArgb(0x1A, 0x21, 0x2C);
    public static readonly Color MenuBorder = Color.FromArgb(0x33, 0x41, 0x55);
    public static readonly Color MenuHover = Color.FromArgb(0x27, 0x32, 0x44);
    public static readonly Color MenuSeparator = Color.FromArgb(0x2E, 0x3A, 0x4D);

    public const double TempWarnC = 70.0;
    public const double TempHotC = 85.0;

    public static Color TempColor(double? celsius)
    {
        if (celsius is null)
        {
            return TextDash;
        }

        if (celsius.Value >= TempHotC)
        {
            return Hot;
        }

        if (celsius.Value >= TempWarnC)
        {
            return Warn;
        }

        return TextPrimary;
    }

    public static Color LoadFillColor(double? loadPercent, Color accent)
    {
        if (loadPercent is >= 90.0)
        {
            return Hot;
        }

        return accent;
    }

    public static Color CpuTempTrayColor(double? celsius) =>
        TemperatureTrayColor(celsius, TrayTempNormal);

    public static Color GpuTempTrayColor(double? celsius) =>
        TemperatureTrayColor(celsius, TrayGpuTempNormal);

    private static Color TemperatureTrayColor(double? celsius, Color normalColor)
    {
        if (celsius is null)
        {
            return TrayUnavailable;
        }

        if (celsius.Value >= TempHotC)
        {
            return TrayHot;
        }

        if (celsius.Value >= TempWarnC)
        {
            return TrayWarn;
        }

        return normalColor;
    }

    public static Color LoadTrayColor(double? loadPercent)
    {
        if (loadPercent is null)
        {
            return TrayUnavailable;
        }

        if (loadPercent.Value >= 95.0)
        {
            return TrayHot;
        }

        if (loadPercent.Value >= 80.0)
        {
            return TrayWarn;
        }

        return TrayLoadNormal;
    }

    public static Font UiFont(float logicalPx, FontStyle style = FontStyle.Regular) =>
        new("Segoe UI", logicalPx * 72f / 96f, style, GraphicsUnit.Point);

    public static Font SemiFont(float logicalPx) =>
        new("Segoe UI Semibold", logicalPx * 72f / 96f, FontStyle.Regular, GraphicsUnit.Point);
}
