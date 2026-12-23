using System.Drawing.Drawing2D;

namespace TrayMonitor.UI;

internal sealed class DarkColorTable : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => Theme.MenuBg;
    public override Color MenuBorder => Theme.MenuBorder;
    public override Color MenuItemBorder => Theme.MenuHover;
    public override Color MenuItemSelected => Theme.MenuHover;
    public override Color MenuItemSelectedGradientBegin => Theme.MenuHover;
    public override Color MenuItemSelectedGradientEnd => Theme.MenuHover;
    public override Color MenuItemPressedGradientBegin => Theme.MenuHover;
    public override Color MenuItemPressedGradientEnd => Theme.MenuHover;
    public override Color ImageMarginGradientBegin => Theme.MenuBg;
    public override Color ImageMarginGradientMiddle => Theme.MenuBg;
    public override Color ImageMarginGradientEnd => Theme.MenuBg;
    public override Color SeparatorDark => Theme.MenuSeparator;
    public override Color SeparatorLight => Theme.MenuBg;
    public override Color CheckBackground => Theme.MenuHover;
    public override Color CheckSelectedBackground => Theme.MenuHover;
    public override Color CheckPressedBackground => Theme.MenuHover;
}

internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new DarkColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(Theme.MenuBg);
        e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.ToolStrip.Size));
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is not ToolStripDropDown)
        {
            return;
        }

        using var pen = new Pen(Theme.MenuBorder);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled)
        {
            return;
        }

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(4f, 1.5f, e.Item.Width - 8f, e.Item.Height - 3f);
        using GraphicsPath path = GdiHelpers.RoundedRect(rect, 5f);
        using var brush = new SolidBrush(Theme.MenuHover);
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled
            ? Theme.TextMuted
            : (e.Item.Selected ? Color.White : Theme.TextPrimary);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(Theme.MenuSeparator);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

        Rectangle bounds = e.ImageRectangle;
        float cx;
        float cy;
        if (bounds.Width > 0 && bounds.Height > 0)
        {
            cx = bounds.X + bounds.Width / 2f;
            cy = bounds.Y + bounds.Height / 2f;
        }
        else
        {
            cx = 15f;
            cy = e.Item.Height / 2f;
        }

        if (Equals(e.Item.Tag, "radio"))
        {
            using var ringPen = new Pen(Theme.AccentCpu, 1.6f);
            e.Graphics.DrawEllipse(ringPen, cx - 5.2f, cy - 5.2f, 10.4f, 10.4f);
            using var dotBrush = new SolidBrush(Theme.AccentCpu);
            e.Graphics.FillEllipse(dotBrush, cx - 2.4f, cy - 2.4f, 4.8f, 4.8f);
            return;
        }

        using var pen = new Pen(Theme.AccentCpu, 1.9f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(cx - 4.5f, cy + 0.2f),
            new PointF(cx - 1.2f, cy + 3.6f),
            new PointF(cx + 4.8f, cy - 3.4f),
        });
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item?.Selected == true ? Color.White : Theme.TextSecondary;
        base.OnRenderArrow(e);
    }
}
