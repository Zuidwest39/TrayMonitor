using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using TrayMonitor.Interop;
using TrayMonitor.Sensors;

namespace TrayMonitor.UI;

internal enum TrayBadgeKind
{
    CpuTemperature,
    GpuTemperature,
    MaxTemperature,
    CpuLoad,
    GpuLoad,
}

internal readonly record struct TrayBadge(string Text, Color Background, TrayBadgeKind Kind, double? Value);

internal static class TrayIconFactory
{
    public static TrayBadge ResolveBadge(TrayBadgeKind kind, SensorSnapshot snapshot)
    {
        double? value;
        Color background;

        switch (kind)
        {
            case TrayBadgeKind.CpuTemperature:
                value = snapshot.CpuTempC;
                background = Theme.CpuTempTrayColor(value);
                break;
            case TrayBadgeKind.GpuTemperature:
                value = snapshot.GpuTempC;
                background = Theme.GpuTempTrayColor(value);
                break;
            case TrayBadgeKind.MaxTemperature:
                value = MaxTemp(snapshot.CpuTempC, snapshot.GpuTempC);
                background = Theme.CpuTempTrayColor(value);
                break;
            case TrayBadgeKind.CpuLoad:
                value = snapshot.CpuLoadPercent;
                background = Theme.LoadTrayColor(value);
                break;
            case TrayBadgeKind.GpuLoad:
                value = snapshot.GpuLoadPercent;
                background = Theme.LoadTrayColor(value);
                break;
            default:
                value = null;
                background = Theme.TrayUnavailable;
                break;
        }

        string text;
        if (value is null || !double.IsFinite(value.Value))
        {
            text = "--";
        }
        else
        {
            int rounded = (int)Math.Round(Math.Clamp(value.Value, 0.0, 999.0), MidpointRounding.AwayFromZero);
            text = rounded.ToString(CultureInfo.InvariantCulture);
        }

        return new TrayBadge(text, background, kind, value);
    }

    private static double? MaxTemp(double? a, double? b)
    {
        if (a is null)
        {
            return b;
        }

        if (b is null)
        {
            return a;
        }

        return Math.Max(a.Value, b.Value);
    }

    public static Bitmap RenderBadgeBitmap(string text, Color background, int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        float inset = size >= 20 ? 1f : 0.5f;
        var rect = new RectangleF(inset, inset, size - inset * 2f, size - inset * 2f);
        float radius = size * 0.27f;
        using (GraphicsPath path = GdiHelpers.RoundedRect(rect, radius))
        {
            Color top = GdiHelpers.Blend(background, Color.White, 0.14f);
            Color bottom = GdiHelpers.Blend(background, Color.Black, 0.08f);
            using var brush = new LinearGradientBrush(
                new RectangleF(0, 0, size, Math.Max(1, size)),
                top,
                bottom,
                LinearGradientMode.Vertical);
            g.FillPath(brush, path);
        }

        float fontSize = text.Length switch
        {
            <= 1 => size * 0.72f,
            2 => text == "--" ? size * 0.56f : size * 0.60f,
            _ => size * 0.45f,
        };

        // GDI+ font size here is in pixels relative to the 96-DPI bitmap; the bitmap itself is rendered
        // at the shell's small-icon size, so the digits stay sharp at any display scaling.
        using var family = new FontFamily("Segoe UI");
        using var font = new Font(family, fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        using var textBrush = new SolidBrush(Color.White);
        using var shadowBrush = new SolidBrush(Color.FromArgb(50, 0, 0, 0));
        var textRect = new RectangleF(0, size * 0.01f, size, size);
        g.DrawString(text, font, shadowBrush, new RectangleF(0, size * 0.01f + Math.Max(0.5f, size * 0.035f), size, size), format);
        g.DrawString(text, font, textBrush, textRect, format);

        return bitmap;
    }

    /// <summary>Creates an owned Icon from a bitmap, freeing the temporary HICON.</summary>
    public static Icon CreateIcon(string text, Color background, int size)
    {
        using Bitmap bitmap = RenderBadgeBitmap(text, background, size);
        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }
}
